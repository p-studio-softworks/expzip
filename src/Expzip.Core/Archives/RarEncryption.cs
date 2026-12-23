using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Archives;

/// <summary>
/// パスワード付きの RAR を読む (#365)。名前まで暗号化した RAR5 は、見出しも同じパスワードで復号して読む (#539)。
/// 名前まで暗号化した RAR4 は、今までどおり開かない。
/// </summary>
/// <remarks>
/// <para>
/// 尋ね方と覚え方は ZIP と 7z と同じ (<see cref="ArchivePasswords"/>)。ここは RAR の確かめ方と、中身の照合を受け持つ。
/// </para>
/// <para>
/// <b>パスワードの確かめ</b>: RAR5 の暗号化の記録に確かめの値があれば、Expzip が自分で鍵を作って比べる。合わなければパスワードが違うと
/// 言い切れる。RAR4 と、確かめの値が無い RAR5 は、暗号化された項目を 1 個、上限まで伸長して照合の値で確かめる。
/// 合わないときは 7z と同じく、パスワードの間違いと書庫の壊れを見分けない。
/// </para>
/// <para>
/// <b>中身の照合</b>: SharpCompress は、暗号化された項目の CRC と BLAKE2 を確かめない (0.50.12 で確認)。違うパスワードや壊れた暗号文で
/// 復号した中身が、そのまま正しいものとして出てくる。そこで Expzip が読みながら計算し、読み終えたところで書庫の値と照らし合わせる。
/// RAR4 はふつうの CRC32。RAR5 は印 (HASHMAC) があれば、CRC32 と BLAKE2sp の値を、パスワードから作った鍵で HMAC-SHA256 に通して書いて
/// あるので、同じように変換してから比べる。合わなければ <see cref="WrongPasswordOrDamagedException"/> にし、展開ではそのファイルを残さない。
/// </para>
/// <para>
/// 見分けは例外の型と、Expzip が計算した値で行う。ライブラリの例外の文は見ない。パスワードは例外の文にもログにも入れない。
/// </para>
/// </remarks>
internal static class RarEncryption
{
    /// <summary>パスワードを確かめるときに伸長する量の上限。7z と同じ。</summary>
    internal const int CheckReadLimit = SevenZipEncryption.CheckReadLimit;

    /// <summary>書庫全体で鍵を作る繰り返しの回数の合計の上限。7z と同じ 2 の 32 乗。</summary>
    internal const long MaxKeyRounds = SevenZipHeader.MaxKeyRounds;

    /// <summary>SharpCompress が分割ファイルごとに覚えておく RAR5 の鍵の数 (Rar5KeyCache)。古いものから捨てる。</summary>
    private const int SharpCompressKeyCache = 4;

    /// <summary>
    /// 書庫を 1 回読み通すあいだに、パスワードから鍵を作る繰り返しの回数の見積もり (#365)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// RAR4 は、SharpCompress が暗号化されたファイルの部分を開くたびに 2 の 18 乗回の鍵作りをし、覚えない。1 回の繰り返しで
    /// (2 × パスワードの文字数 + 11) バイトを SHA-1 に通すので、パスワードが長いほど時間が延びる。そこで 7z の繰り返し (約 160 ナノ秒) に
    /// 直して数える (<see cref="Rar4KeyRounds"/>)。部分の数 × 2 の 14 乗 × (2 × 文字数 + 11)。
    /// </para>
    /// <para>
    /// RAR5 は、SharpCompress が分割ファイルごとに 4 組まで鍵を覚える (salt と回数で引き、古いものから捨てる)。見出しの順に同じ覚え方を
    /// なぞり、覚えていない組のたびに 2 の n 乗回を数える。ふつうの書庫は salt が 1 つなので、分割ファイルごとに 1 回になる。
    /// これに、Expzip が確かめの値と照合の鍵を作る分 (salt と回数の組ごとに 2 回の PBKDF2) を足す。
    /// </para>
    /// <para>
    /// 鍵は SharpCompress の中で作られ、その間は中断できない。読み始める前にこの見積もりで断る。
    /// </para>
    /// </remarks>
    /// <param name="layout">見出しから読んだ書庫。</param>
    /// <param name="passwordLength">パスワードの文字数。尋ねる前は、いちばん短い 1 を渡す。</param>
    public static long EstimateKeyRounds(RarLayout layout, int passwordLength)
    {
        var total = 0L;
        var own = new HashSet<string>(StringComparer.Ordinal);

        // 名前まで暗号化した RAR5 の見出しの鍵 (#539)。SharpCompress は分割ファイルごとに 1 回作る。Expzip は見出しを読み直すたびに、
        // 塩と回数の組ごとに、見出しを解く鍵を 1 回と、確かめの値を作る 2 回を作る
        var headerOwn = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in layout.HeaderKeyParts)
        {
            total = Add(total, 1L << part.Power);
            if (headerOwn.Add(Id(part)))
            {
                total = Add(total, (1L << part.Power) + (part.Check is null ? 0 : 2L << part.Power));
            }
        }

        foreach (var volume in layout.KeyParts)
        {
            var cache = new List<string>();
            foreach (var part in volume)
            {
                // 復号できない形は、SharpCompress が鍵を作らない
                if (!part.Supported)
                {
                    continue;
                }

                if (!part.IsRar5)
                {
                    total = Add(total, Rar4KeyRounds(passwordLength));
                    continue;
                }

                var id = Id(part);
                if (!cache.Contains(id))
                {
                    total = Add(total, 1L << part.Power);
                    if (cache.Count == SharpCompressKeyCache)
                    {
                        cache.RemoveAt(0);
                    }

                    cache.Add(id);
                }

                if (own.Add(id))
                {
                    total = Add(total, 2L << part.Power);
                }
            }
        }

        return total;

        static long Add(long total, long rounds) => total > long.MaxValue - rounds ? long.MaxValue : total + rounds;
    }

    /// <summary>
    /// RAR4 で、暗号化されたファイルの部分を 1 つ開くときの鍵作りを、7z の繰り返しの回数に直したもの (#365)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// SharpCompress (CryptKey3) は、(2 × 文字数 + 11) バイトの値を 2 の 18 乗回並べた列を SHA-1 に通す。時間は列の長さにほぼ比例する。
    /// 開発用の PC で、4 文字で約 46 ミリ秒、32 文字で約 182 ミリ秒、127 文字で約 622 ミリ秒 (1 バイトあたり 2 の 18 乗回で約 2.4 ミリ秒)。
    /// 7z の 1 回の繰り返しは約 160 ナノ秒なので、2 の 14 乗回で約 2.6 ミリ秒になる。そこで 1 バイトを 7z の 2 の 14 乗回と数える
    /// (少し多めに見積もる)。
    /// </para>
    /// <para>
    /// 合計の上限 (2 の 32 乗) までの部分の数は 2 の 18 乗 ÷ (2 × 文字数 + 11)。127 文字で 989 個 (約 10 分)、1 文字で 20,164 個 (約 10 分)。
    /// </para>
    /// </remarks>
    internal static long Rar4KeyRounds(int passwordLength) => (2L * Math.Max(1, passwordLength) + 11) << Rar4RoundsPerByte;

    /// <summary><see cref="Rar4KeyRounds"/> で、SHA-1 に通す 1 バイトを 7z の 2 の何乗回と数えるか。</summary>
    private const int Rar4RoundsPerByte = 14;

    /// <summary>
    /// 鍵を作る繰り返しの見積もりが上限を超えていれば止める (#365)。パスワードを渡して読む前に呼ぶ。
    /// </summary>
    /// <param name="layout">見出しから読んだ書庫。</param>
    /// <param name="passwordLength">パスワードの文字数。尋ねる前は、いちばん短い 1 を渡す。</param>
    /// <exception cref="ArchiveTooLargeException">見積もりが上限を超える場合。</exception>
    public static void CheckKeyRounds(RarLayout layout, int passwordLength)
    {
        if (EstimateKeyRounds(layout, passwordLength) > MaxKeyRounds)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
        }
    }

    /// <summary>
    /// パスワードを尋ねる前に、尋ねても読めない書庫かを確かめる (#365)。鍵を作る繰り返しが多すぎる書庫。
    /// </summary>
    /// <remarks>
    /// RAR4 はパスワードの長さで回数が変わるので、いちばん短い 1 文字で見積もる。1 文字でも超える書庫だけを、尋ねる前に断る。
    /// 入力されたパスワードで超えるときは、確かめるときに断る。
    /// </remarks>
    /// <returns>読めない理由。尋ねてよければ <see langword="null"/>。書庫を読めないときも、尋ねたあとの確かめで知らせるので <see langword="null"/>。</returns>
    public static string? RefusalBeforeAsking(string path)
    {
        try
        {
            CheckKeyRounds(RarHeader.Read(RarAccess.FirstVolume(path), CancellationToken.None), passwordLength: 1);
            return null;
        }
        catch (ArchiveTooLargeException ex)
        {
            return Strings.Reason(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>パスワードが合っているかを確かめる (#365)。</summary>
    /// <remarks>
    /// <para>
    /// 暗号化された項目 (<paramref name="scope"/> を渡すと、その中のものを先に見る) に RAR5 の確かめの値があれば、鍵を作って比べる。
    /// 合えば <see cref="PasswordCheck.Correct"/>、合わなければ <see cref="PasswordCheck.Wrong"/> で、パスワードが違うと言い切れる。
    /// </para>
    /// <para>
    /// 無ければ、項目を 1 個 <see cref="CheckReadLimit"/> まで伸長し、照合の値と比べる。まとめて圧縮した書庫では、前の項目も伸長するので、
    /// いちばん前の暗号化された項目を選び、前の分も合わせて上限までに収まるときだけ読む。それ以外の書庫では、いちばん小さい項目を選ぶ。
    /// 合わないか伸長で失敗すれば <see cref="PasswordCheck.Wrong"/> で、<see cref="PasswordCheckResult.MaybeDamaged"/> を立てる
    /// (書庫が壊れている場合も含む)。上限を超える、照合の値が無い、対応していない方式のときは <see cref="PasswordCheck.Unverified"/>。
    /// </para>
    /// <para>
    /// 鍵を作る繰り返しが多すぎる書庫は、鍵を作る前に <see cref="PasswordCheck.Unreadable"/> で断る。
    /// </para>
    /// </remarks>
    /// <param name="path">書庫。</param>
    /// <param name="password">確かめるパスワード。</param>
    /// <param name="names">名前の読み方 (#335)。選んだ項目を名前で引くのに使う。</param>
    /// <param name="scope">これから読む項目。書庫全体なら <see langword="null"/>。</param>
    public static PasswordCheckResult CheckPassword(string path, string password, NameReading names, EntrySelection? scope)
    {
        RarSession session;
        try
        {
            // 名前まで暗号化した RAR5 は、見出しをこのパスワードで復号する (#539)
            session = RarAccess.Open(path, names, password, CancellationToken.None);
        }
        catch (WrongPasswordException)
        {
            // 見出しの確かめの値が合わない。パスワードが違うと言い切れる (#539)
            return new PasswordCheckResult(PasswordCheck.Wrong);
        }
        catch (WrongPasswordOrDamagedException)
        {
            // 確かめの値の無い見出しで、CRC が合わない。間違いと壊れを見分けられない (#539)
            return new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);
        }
        catch (Exception ex) when (RarReader.Translate(ex) is { } translated)
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(translated));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(ex));
        }

        using (session)
        {
            var keys = new KeyRing(password);
            var items = session.Layout.Items;
            var candidates = Enumerable.Range(0, items.Count).Where(i => IsReadable(session, i)).ToList();

            // 中身のある暗号化されたファイルが無ければ、確かめるものが無い。復号できない形だけなら、確かめられない
            if (candidates.Count == 0)
            {
                return new PasswordCheckResult(items.Any(static i => i.Crypt is { Supported: false })
                    ? PasswordCheck.Unverified
                    : PasswordCheck.Correct);
            }

            var inScope = scope is null
                ? []
                : candidates.Where(i => session.Entries[i].Key is { } key && EntrySelection.WantsFile(scope, key)).ToList();
            var pool = inScope.Count > 0 ? inScope : candidates;

            // RAR5 の確かめの値があれば、それで言い切る
            if (pool.Select(i => items[i].Crypt!).FirstOrDefault(static c => c.Check is not null) is { } checkable)
            {
                return new PasswordCheckResult(keys.Matches(checkable) ? PasswordCheck.Correct : PasswordCheck.Wrong);
            }

            return ReadAndCompare(session, pool, keys);
        }
    }

    /// <summary>項目を上限まで伸長し、照合の値と比べる。</summary>
    private static PasswordCheckResult ReadAndCompare(RarSession session, List<int> pool, KeyRing keys)
    {
        var entries = session.Entries;
        var solid = session.Layout.IsSolid;
        var index = solid ? pool.Min() : pool.MinBy(i => entries[i].Size);

        // まとめて圧縮した書庫では、前の項目を全部伸長してから読む
        var before = solid
            ? Enumerable.Range(0, index).Where(i => !entries[i].IsDirectory).Sum(i => Math.Max(0, entries[i].Size))
            : 0;
        if (entries[index].Size > CheckReadLimit || before + entries[index].Size > CheckReadLimit)
        {
            return new PasswordCheckResult(PasswordCheck.Unverified);
        }

        var item = session.ItemAt(index);
        if (item.Hash is not { } hash || (hash.Crc is null && hash.Blake2 is null))
        {
            return new PasswordCheckResult(PasswordCheck.Unverified);
        }

        // 合わないとき、RAR4 で SharpCompress が正しく扱えないパスワードなら、尋ね直す文を変える
        var mismatch = new PasswordCheckResult(
            PasswordCheck.Wrong, MaybeDamaged: true, Rar4UnsupportedPassword: IsRar4Unsupported(item.Crypt, keys));

        try
        {
            if (solid)
            {
                using var reader = session.Archive.ExtractAllEntries();
                for (var at = 0; at <= index; at++)
                {
                    if (!reader.MoveToNextEntry())
                    {
                        return mismatch;
                    }
                }

                Drain(Opener(item, entries[index].Size, keys, reader.OpenEntryStream));
            }
            else
            {
                Drain(Opener(item, entries[index].Size, keys, entries[index].OpenEntryStream));
            }

            return new PasswordCheckResult(PasswordCheck.Correct);
        }
        catch (Exception ex) when (IsArchiveUnreadable(ex))
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(ex));
        }
        catch (Exception ex) when (ex is NotSupportedException or UnsupportedRarException)
        {
            // 対応していない方式。パスワードとは関係ないので、展開で理由を知らせる
            return new PasswordCheckResult(PasswordCheck.Unverified);
        }
        catch (WrongPasswordException)
        {
            return new PasswordCheckResult(PasswordCheck.Wrong);
        }
        catch (Exception ex) when (ex is WrongPasswordOrDamagedException || SevenZipEncryption.IsWrongOrDamaged(ex))
        {
            return mismatch;
        }

        static void Drain(Func<Stream> open)
        {
            using var stream = open();
            stream.CopyTo(Stream.Null, 81920);
        }
    }

    /// <summary>パスワードの確かめで読める項目か。暗号化されていて、復号できる形で、中身を持ち、大きさが書かれているもの。</summary>
    private static bool IsReadable(RarSession session, int index)
        => session.ItemAt(index) is { Crypt.Supported: true, IsDirectory: false, SizeUnknown: false } item
           && item.Link is RarLinkKind.None or RarLinkKind.LegacyUnixSymbolicLink
           && !session.Entries[index].IsDirectory;

    /// <summary>書庫のファイルそのものを読めない (ほかのプログラムが使用中など)。パスワードが違うとは言わない。</summary>
    private static bool IsArchiveUnreadable(Exception ex)
        => ex is UnauthorizedAccessException || ex.GetType() == typeof(IOException);

    /// <summary>
    /// パスワードを渡して、暗号化された項目の中身を開くもの (#365)。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>SharpCompress が復号できない形は、開かずに <see cref="UnsupportedRarException"/> にする</description></item>
    /// <item><description>RAR5 の確かめの値が合わなければ、開かずに <see cref="WrongPasswordException"/> にする (パスワードが違うと言い切れる)</description></item>
    /// <item><description>読みながら照合の値を計算し、読み終えたところで合わなければ <see cref="WrongPasswordOrDamagedException"/> にする</description></item>
    /// <item><description>伸長の失敗も <see cref="WrongPasswordOrDamagedException"/> にそろえる (7z と同じ)</description></item>
    /// </list>
    /// </remarks>
    /// <param name="item">見出しから読んだ項目。暗号化されていること。</param>
    /// <param name="size">展開後の大きさ。</param>
    /// <param name="keys">パスワードから作った鍵。</param>
    /// <param name="open">SharpCompress の中身を開くもの。</param>
    public static Func<Stream> Opener(RarItem item, long size, KeyRing keys, Func<Stream> open)
        => () =>
        {
            var crypt = item.Crypt ?? throw new InvalidOperationException("The RAR item is not encrypted.");
            if (!crypt.Supported)
            {
                throw new UnsupportedRarException(UnsupportedRar.Encryption);
            }

            if (crypt.Check is not null && !keys.Matches(crypt))
            {
                throw new WrongPasswordException(new CryptographicException());
            }

            var hash = item.Hash ?? new RarHash(null, null, null);
            var macKey = hash.Mac is { } mac ? keys.HashKey(mac) : null;
            return SevenZipEncryption.OpenWatched(
                () => new HashCheckedStream(open(), size, hash, macKey), IsRar4Unsupported(crypt, keys));
        };

    /// <summary>
    /// パスワードから作った鍵 (#365)。salt と回数の組ごとに 1 回だけ作り、1 回の操作のあいだだけ持つ。設定にもログにも残さない。
    /// </summary>
    /// <remarks>
    /// RAR5 の鍵は PBKDF2-HMAC-SHA256 の途中の値を使う (RAR 5.0 の書庫の決まり)。回数 N のところが AES の鍵、N + 16 のところが照合の鍵、
    /// N + 32 のところを 8 バイトに畳んだものが確かめの値。AES の鍵は SharpCompress が作るので、ここでは後ろの 2 つを作る。
    /// パスワードは UTF-8 のバイト列にする (RAR5 の決まり)。
    /// </remarks>
    internal sealed class KeyRing(string password)
    {
        private readonly Dictionary<string, (byte[] Check, byte[] HashKey)> _keys = new(StringComparer.Ordinal);

        /// <summary>
        /// SharpCompress (0.50.12) が RAR4 の鍵を正しく作れないパスワードか (#365、#547)。<see cref="IsRar4Unsupported(string)"/>。
        /// </summary>
        public bool Rar4Unsupported { get; } = IsRar4Unsupported(password);

        /// <summary>RAR5 の確かめの値が合うか。</summary>
        public bool Matches(RarCrypt crypt)
            => crypt.Check is { } check && CryptographicOperations.FixedTimeEquals(For(crypt).Check, check);

        /// <summary>RAR5 の照合の鍵。</summary>
        public byte[] HashKey(RarCrypt crypt) => For(crypt).HashKey;

        private (byte[] Check, byte[] HashKey) For(RarCrypt crypt)
        {
            if (!crypt.IsRar5 || crypt.Salt is not { } salt)
            {
                throw new InvalidOperationException("Only RAR5 keys are derived here.");
            }

            var id = Id(crypt);
            if (!_keys.TryGetValue(id, out var keys))
            {
                keys = Derive(password, salt, crypt.Power);
                _keys[id] = keys;
            }

            return keys;
        }
    }

    /// <summary>RAR5 の確かめの値と照合の鍵を作る (#365)。</summary>
    internal static (byte[] Check, byte[] HashKey) Derive(string password, byte[] salt, int power)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var iterations = 1 << power;
            var hashKey = Rfc2898DeriveBytes.Pbkdf2(bytes, salt, iterations + 16, HashAlgorithmName.SHA256, 32);
            var last = Rfc2898DeriveBytes.Pbkdf2(bytes, salt, iterations + 32, HashAlgorithmName.SHA256, 32);
            var check = new byte[8];
            for (var i = 0; i < last.Length; i++)
            {
                check[i % check.Length] ^= last[i];
            }

            CryptographicOperations.ZeroMemory(last);
            return (check, hashKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>RAR5 で、CRC32 の値を照合の鍵で変換する (RAR 5.0 の書庫の決まり)。</summary>
    internal static uint MacCrc(uint crc, byte[] hashKey)
    {
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, crc);
        var digest = HMACSHA256.HashData(hashKey, raw);
        var value = 0u;
        for (var i = 0; i < digest.Length; i++)
        {
            value ^= (uint)digest[i] << ((i & 3) * 8);
        }

        return value;
    }

    /// <summary>RAR5 で、BLAKE2sp の値を照合の鍵で変換する (RAR 5.0 の書庫の決まり)。</summary>
    internal static byte[] MacBlake2(byte[] digest, byte[] hashKey) => HMACSHA256.HashData(hashKey, digest);

    /// <summary>
    /// SharpCompress (0.50.12) が RAR4 の鍵を正しく作れないパスワードか (#365、#547)。ASCII 以外の文字を含むものと、29 文字以上のもの。
    /// </summary>
    /// <remarks>
    /// <para>
    /// RAR4 の鍵は、パスワードを UTF-16LE のバイト列にして作る (UnRAR の crypt3.cpp)。SharpCompress は UTF-8 のバイト列にしてから
    /// 文字の番号でバイトを拾うので、ASCII 以外の文字があると違う鍵になる。
    /// </para>
    /// <para>
    /// また UnRAR は、パスワードと salt (8 バイト) の列を SHA-1 に通すとき、64 バイトの区切りをまるごと列から読んだところに計算の途中の
    /// 値を書き戻し、次の繰り返しからは書き換わった列を通す (sha1.cpp の sha1_process_rar29)。列が 65 バイト以上、つまりパスワードが
    /// UTF-16 で 29 文字以上になると起きる。SharpCompress はこれをなぞらないので、英数字だけでも違う鍵になる。
    /// 7-Zip で展開して、28 文字と 29 文字の間で変わることを確かめた (#547)。
    /// </para>
    /// <para>SharpCompress が直ったら、これと理由の文を外す (#547)。</para>
    /// </remarks>
    internal static bool IsRar4Unsupported(string password)
        => password.Length >= Rar4RewriteLength || password.Any(static c => c > 0x7F);

    /// <summary>RAR4 で、UnRAR が鍵を作る途中に列を書き換え始めるパスワードの長さ (UTF-16 で数える、#547)。</summary>
    internal const int Rar4RewriteLength = 29;

    /// <summary>RAR4 の項目を、SharpCompress が正しく扱えないパスワードで読むか (#365、#547)。合わなかったときの理由の文を変える。</summary>
    private static bool IsRar4Unsupported(RarCrypt? crypt, KeyRing keys) => crypt is { IsRar5: false } && keys.Rar4Unsupported;

    private static string Id(RarCrypt crypt) => $"{crypt.Power}:{Convert.ToHexString(crypt.Salt ?? [])}";

    /// <summary>
    /// 読みながら照合の値を計算し、読み終えたところで書庫の値と比べる流れ (#365)。合わなければ <see cref="WrongPasswordOrDamagedException"/>。
    /// </summary>
    /// <remarks>
    /// 書かれた大きさを超えて読めたときも、読み終えて大きさが違うときも、合わないとする。BLAKE2sp があればそちらを使う (UnRAR と同じ)。
    /// どちらも無ければ、大きさだけを確かめる。
    /// </remarks>
    private sealed class HashCheckedStream(Stream inner, long size, RarHash hash, byte[]? macKey) : Stream
    {
        private readonly Crc32 _crc = new();

        private readonly Blake2sp? _blake2 = hash.Blake2 is null ? null : new Blake2sp();

        private long _read;

        private bool _done;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => size;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _read += read;
                if (_read > size)
                {
                    throw Mismatch();
                }

                if (_blake2 is not null)
                {
                    _blake2.Update(buffer.AsSpan(offset, read));
                }
                else
                {
                    _crc.Update(new ArraySegment<byte>(buffer, offset, read));
                }
            }
            else if (count > 0 && !_done)
            {
                _done = true;
                Verify();
            }

            return read;
        }

        private void Verify()
        {
            if (_read != size)
            {
                throw Mismatch();
            }

            if (hash.Blake2 is { } expected && _blake2 is not null)
            {
                var digest = _blake2.Final();
                if (macKey is not null)
                {
                    digest = MacBlake2(digest, macKey);
                }

                if (!digest.AsSpan().SequenceEqual(expected))
                {
                    throw Mismatch();
                }
            }
            else if (hash.Crc is { } crc)
            {
                var value = (uint)_crc.Value;
                if (macKey is not null)
                {
                    value = MacCrc(value, macKey);
                }

                if (value != crc)
                {
                    throw Mismatch();
                }
            }
        }

        private static WrongPasswordOrDamagedException Mismatch()
            => new(new InvalidDataException("RAR content does not match its hash."));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
