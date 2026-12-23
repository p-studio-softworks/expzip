using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Expzip.Archives;

/// <summary>RAR の項目のリンクの種類 (#336)。</summary>
internal enum RarLinkKind
{
    /// <summary>リンクではない。</summary>
    None,

    /// <summary>RAR5 の Unix のシンボリックリンク。</summary>
    UnixSymbolicLink,

    /// <summary>RAR5 の Windows のシンボリックリンク。</summary>
    WindowsSymbolicLink,

    /// <summary>RAR5 のジャンクション。</summary>
    Junction,

    /// <summary>RAR5 のハードリンク。指す先は同じ書庫の中のファイル。</summary>
    HardLink,

    /// <summary>RAR5 のファイルのコピー。同じ中身を 1 回だけ入れたもの。指す先は同じ書庫の中のファイル。</summary>
    FileCopy,

    /// <summary>RAR4 の Unix のシンボリックリンク。指す先は項目の中身 (伸長したデータ) にある。</summary>
    LegacyUnixSymbolicLink,
}

/// <summary>見出しから読んだ 1 個の項目 (#336)。分割で次の分割ファイルへ続くものは、最初の部分だけを数える。</summary>
/// <param name="Name">名前。RAR5 だけ読む (UTF-8)。RAR4 は SharpCompress の読んだ名前を使うので <see langword="null"/>。</param>
/// <param name="IsDirectory">フォルダーか。</param>
/// <param name="Link">リンクの種類。</param>
/// <param name="LinkTarget">指す先 (RAR5 のリダイレクト)。区切りは書庫に入っているまま。</param>
/// <param name="LinkToFolder">フォルダーを指すか (RAR5 のリダイレクトの印)。</param>
/// <param name="Encrypted">中身が暗号化されているか。</param>
/// <param name="SizeUnknown">展開後の大きさが書かれていないか (標準入力から作った書庫など)。SharpCompress はとても大きな値を返す。</param>
/// <param name="Crypt">暗号化の記録 (#365)。分割された項目は最初の部分のもの。暗号化されていなければ <see langword="null"/>。</param>
/// <param name="Hash">中身の照合の値 (#365)。分割された項目は最後の部分のもの。</param>
internal sealed record RarItem(
    string? Name, bool IsDirectory, RarLinkKind Link, string? LinkTarget, bool LinkToFolder, bool Encrypted,
    bool SizeUnknown = false, RarCrypt? Crypt = null, RarHash? Hash = null);

/// <summary>RAR の項目 1 個の、ある部分の暗号化の記録 (#365)。</summary>
/// <param name="IsRar5">RAR5 か。偽なら RAR 2.9〜4 の AES-128。</param>
/// <param name="Power">パスワードから鍵を作る繰り返しの回数 (2 の n 乗) の n。RAR4 は 18 で決まっている。</param>
/// <param name="Salt">salt。RAR4 で salt の書かれていないものは <see langword="null"/>。</param>
/// <param name="Check">
/// RAR5 のパスワードの確かめの値 (8 バイト)。書かれていないか、確かめの値そのものの検査の値が合わなければ <see langword="null"/>。
/// </param>
/// <param name="HashMac">RAR5 で、CRC と BLAKE2 の値を、パスワードから作った鍵で変換して書いてあるか。</param>
/// <param name="Supported">
/// SharpCompress が復号できる形か。RAR5 は確かめの値の印が無いと、SharpCompress は暗号化されていないものとして読む。
/// RAR4 は salt が無いものと、RAR 2.x までの方式を、SharpCompress は復号せずにそのまま読む。
/// </param>
internal sealed record RarCrypt(bool IsRar5, int Power, byte[]? Salt, byte[]? Check, bool HashMac, bool Supported);

/// <summary>RAR の項目の中身の照合の値 (#365)。分割された項目は最後の部分のもの。</summary>
/// <param name="Crc">CRC32。書かれていなければ <see langword="null"/>。</param>
/// <param name="Blake2">RAR5 の BLAKE2sp (32 バイト)。書かれていなければ <see langword="null"/>。</param>
/// <param name="Mac">値をパスワードから作った鍵で変換してあるとき、その鍵を作る記録 (最後の部分のもの)。</param>
internal sealed record RarHash(uint? Crc, byte[]? Blake2, RarCrypt? Mac);

/// <summary>RAR の見出しを先に読んだ結果 (#336)。</summary>
internal sealed class RarLayout
{
    /// <summary>RAR5 か。偽なら RAR 1.5〜4。</summary>
    public bool IsRar5 { get; init; }

    /// <summary>まとめて圧縮した (ソリッド) 書庫か。</summary>
    public bool IsSolid { get; init; }

    /// <summary>分割ファイル。最初のものから順に。</summary>
    public required IReadOnlyList<string> Volumes { get; init; }

    /// <summary>自己解凍の RAR のとき、本体が始まる位置。ふつうの RAR では 0。</summary>
    public long Offset { get; init; }

    /// <summary>項目。見出しの順。</summary>
    public required IReadOnlyList<RarItem> Items { get; init; }

    /// <summary>項目の中でいちばん大きい辞書の大きさ。</summary>
    public long MaxDictionary { get; init; }

    /// <summary>圧縮していない書庫のコメント。無いか、圧縮していて読めなければ <see langword="null"/>。</summary>
    public byte[]? Comment { get; init; }

    /// <summary>コメントが UTF-8 か (RAR5)。偽なら名前と同じ読み方で読む (RAR4)。</summary>
    public bool CommentIsUtf8 { get; init; }

    /// <summary>
    /// 分割ファイルごとの、暗号化されたファイルの部分の記録を見出しの順に並べたもの (#365)。分割された項目は部分ごとに数える。
    /// 鍵を作る回数の見積もりに使う。
    /// </summary>
    public IReadOnlyList<IReadOnlyList<RarCrypt>> KeyParts { get; init; } = [];

    /// <summary>
    /// 名前まで暗号化した RAR5 の、分割ファイルごとの暗号化の見出しの記録 (#539)。鍵を作る回数の見積もりに使う。
    /// 見出しが暗号化されていなければ空。
    /// </summary>
    public IReadOnlyList<RarCrypt> HeaderKeyParts { get; init; } = [];

    /// <summary>名前まで暗号化した RAR5 を、パスワードで復号して読んだか (#539)。</summary>
    public bool HeaderEncrypted => HeaderKeyParts.Count > 0;
}

/// <summary>RAR の見出しを、SharpCompress に渡す前に自分で読む (#336)。</summary>
/// <remarks>
/// <para>
/// SharpCompress の RAR を読む処理は、見出しに書かれた辞書の大きさをそのまま確保し (RAR5 は最大 4 GB)、
/// 分割の途中が欠けていても黙ってそこで読むのをやめる。リンクの種類も外に見せない。受け取った書庫を開いただけで
/// メモリーを使い切ったり、欠けた中身を正しいものとして見せたりしないよう、先に次を確かめる (#294 の 7z と同じ考え方)。
/// </para>
/// <list type="bullet">
/// <item><description>項目の数 (一覧に使うメモリー)</description></item>
/// <item><description>辞書の大きさ (すべての分割ファイルのすべての項目)</description></item>
/// <item><description>名前まで暗号化した書庫か</description></item>
/// <item><description>分割の最後まで揃っているか</description></item>
/// <item><description>リンクの種類と指す先、フォルダーを指すか</description></item>
/// <item><description>暗号化の記録 (鍵を作る繰り返しの回数、salt、パスワードの確かめの値) と、中身の照合の値 (#365)</description></item>
/// </list>
/// <para>
/// 読むのは見出しだけで、中身は読み飛ばす。見出しの CRC が合わないもの、長さが書庫を超えるものは壊れているとする。
/// </para>
/// <para>
/// 名前まで暗号化した RAR5 (#539) は、暗号化の見出しの塩・回数・確かめの値を読み、パスワードを渡されたら Expzip が後ろの見出しを
/// 復号して、同じ確かめをすべてかける。確かめの値があれば先に照らし、合わなければパスワードが違うと言い切る
/// (<see cref="WrongPasswordException"/>)。無ければ、CRC が合わないときに、間違いと壊れを見分けずに
/// <see cref="WrongPasswordOrDamagedException"/> にする。パスワードを渡されなければ、形式を付けた <see cref="EncryptedHeaderException"/>
/// で知らせ、画面が尋ねる。RAR4 と、暗号の版を知らない RAR5 は、今までどおり開かない。
/// </para>
/// </remarks>
internal static class RarHeader
{
    /// <summary>RAR5 のしるし。</summary>
    private static ReadOnlySpan<byte> Rar5Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    /// <summary>RAR 1.5〜4 のしるし。</summary>
    private static ReadOnlySpan<byte> Rar4Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];

    /// <summary>自己解凍の RAR で、しるしを探す範囲。7z と同じ。</summary>
    private const int SearchLimit = 4 * 1024 * 1024;

    /// <summary>RAR5 の見出し 1 個の大きさの上限 (RAR5 の決まりでは 2 MB)。</summary>
    private const int MaxRar5HeaderSize = 2 * 1024 * 1024;

    /// <summary>
    /// 自己解凍の RAR で、本体の始まりかを確かめる見出しの長さの上限。RAR4 の見出しはもともと 64 KB まで。
    /// RAR5 の最初の見出し (書庫の見出し) もふつうは数十バイトで、これを超えるものは本体の始まりと見ない。
    /// </summary>
    private const int MaxProbeHeaderSize = 64 * 1024 + 16;

    /// <summary>自己解凍の RAR で、しるしの並びを確かめる数の上限。本物の自己解凍書庫の頭にこれほど並ぶことは無い。</summary>
    private const int MaxSignatureCandidates = 1024;

    /// <summary>たどる分割ファイルの数の上限。</summary>
    private const int MaxVolumes = 65536;

    /// <summary>
    /// 辞書の大きさの上限 (#336 で決めた)。1 GB、かつ PC のメモリーの 4 分の 1 まで。ほかの形式と同じ値 (#514)。
    /// </summary>
    public static long DictionaryLimit => ArchiveLimits.DictionaryLimit;

    /// <summary>RAR のしるしで始まるか。読む位置は変えない。</summary>
    public static bool StartsWithSignature(Stream stream)
    {
        Span<byte> head = stackalloc byte[8];
        var start = stream.Position;
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = start;
        return (read >= 8 && head.SequenceEqual(Rar5Signature)) || (read >= 7 && head[..7].SequenceEqual(Rar4Signature));
    }

    /// <summary>
    /// 自己解凍の RAR (exe) の中で、RAR の本体が始まる位置。見つからなければ -1。
    /// </summary>
    /// <remarks>しるしの後ろの最初の見出しの CRC が合うものだけを数える。プログラムの中にたまたま同じ並びがあることがある。</remarks>
    public static long FindOffset(string path)
    {
        try
        {
            using var stream = ArchiveFile.OpenRead(path);
            var window = (int)Math.Min(stream.Length, SearchLimit);
            var buffer = new byte[window];
            stream.ReadExactly(buffer);

            // しるしは 7 バイトの並びで、共通の頭は 6 バイト ("Rar!\x1A\x07")。頭を IndexOf でまとめて探す
            var candidates = 0;
            for (var at = 0; at + 7 <= window;)
            {
                var found = buffer.AsSpan(at, window - at).IndexOf(Rar4Signature[..6]);
                if (found < 0)
                {
                    break;
                }

                at += found;
                var span = buffer.AsSpan(at, window - at);
                var rar5 = span.Length >= 8 && span[..8].SequenceEqual(Rar5Signature);
                var rar4 = !rar5 && span.Length >= 7 && span[..7].SequenceEqual(Rar4Signature);
                if (rar5 || rar4)
                {
                    // 細工した exe でしるしを並べられても時間がかからないよう、確かめる数に上限を付ける
                    if (++candidates > MaxSignatureCandidates)
                    {
                        break;
                    }

                    if (FirstHeaderIsValid(buffer, at + (rar5 ? 8 : 7), window, rar5))
                    {
                        return at;
                    }
                }

                at++;
            }

            return -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return -1;
        }
    }

    /// <summary>
    /// しるしの直後の見出しが正しいか。読み込み済みの頭の部分だけで確かめ、見出しは <see cref="MaxProbeHeaderSize"/> までしか読まない
    /// (しるしのたびにファイルを読み直したり、大きな見出しの CRC を計算し直したりしない)。
    /// </summary>
    private static bool FirstHeaderIsValid(byte[] buffer, int position, int window, bool rar5)
    {
        try
        {
            using var stream = new MemoryStream(
                buffer, position, Math.Min(window - position, MaxProbeHeaderSize), writable: false);
            var reader = new HeaderReader(stream, CancellationToken.None);
            // RAR4 は、しるしの直後が書庫の見出し (0x73) で、その CRC が合うものだけ。CRC を確かめない種類の見出しでは、
            // たまたま同じ並びを含むだけの exe を RAR と見てしまう
            return rar5
                ? reader.TryReadRar5Header() is not null
                : reader.TryReadRar4Header() is { Type: 0x73 };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>
    /// 見出しを読んで確かめる。
    /// </summary>
    /// <param name="firstVolume">最初の分割ファイル (分割していなければ書庫そのもの)。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="password">名前まで暗号化した RAR5 で、見出しの復号に使うパスワード (#539)。</param>
    /// <exception cref="DamagedDataException">見出しが壊れている場合。</exception>
    /// <exception cref="ArchiveTooLargeException">
    /// 項目が多すぎる、辞書が大きすぎる場合。パスワードから鍵を作る繰り返しの回数が上限を超える項目がある場合も (#365)。
    /// </exception>
    /// <exception cref="EncryptedHeaderException">
    /// 名前まで暗号化した書庫の場合。RAR5 でパスワードを渡されていなければ <see cref="EncryptedHeaderException.PasswordFormat"/> が立つ (#539)。
    /// </exception>
    /// <exception cref="WrongPasswordException">名前まで暗号化した RAR5 で、確かめの値がパスワードに合わない場合 (#539)。</exception>
    /// <exception cref="WrongPasswordOrDamagedException">
    /// 名前まで暗号化した RAR5 で、確かめの値が無く、復号した見出しの CRC が合わない場合 (#539)。
    /// </exception>
    /// <exception cref="MissingVolumeException">分割の途中が欠けている場合。</exception>
    public static RarLayout Read(string firstVolume, CancellationToken cancellationToken, string? password = null)
    {
        var keys = new HeaderKeys(password);
        try
        {
            return Read(firstVolume, keys, cancellationToken);
        }
        finally
        {
            keys.Clear();
        }
    }

    private static RarLayout Read(string firstVolume, HeaderKeys keys, CancellationToken cancellationToken)
    {
        var volumes = new List<string> { firstVolume };
        var items = new List<RarItem>();
        var keyParts = new List<IReadOnlyList<RarCrypt>>();
        long maxDictionary = 0;
        long nameBytes = 0;
        byte[]? comment = null;
        var rar5 = false;
        var solid = false;
        var offset = 0L;

        for (var index = 0; ; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var volume = volumes[index];

            using var stream = ArchiveFile.OpenRead(volume);
            if (index == 0 && !StartsWithSignature(stream))
            {
                // 自己解凍の RAR。分割した自己解凍の RAR は扱わない (続きの名前の決まりが分からない)
                offset = FindOffset(volume);
                if (offset < 0)
                {
                    throw new DamagedDataException(new InvalidDataException("RAR signature not found."));
                }
            }

            stream.Position = index == 0 ? offset : 0;
            var reader = new HeaderReader(stream, cancellationToken) { Keys = keys };
            var parts = new List<RarCrypt>();
            keyParts.Add(parts);
            var result = reader.ReadVolume(items, parts, ref maxDictionary, ref nameBytes, ref comment);

            if (index == 0)
            {
                rar5 = result.IsRar5;
                solid = result.Solid;
            }
            else if (result.IsRar5 != rar5)
            {
                throw new DamagedDataException(new InvalidDataException("RAR volumes differ in version."));
            }

            // 尋ねても開けないもの。RAR4 と、暗号の版を知らない RAR5 (#539)
            if (result.EncryptedHeaders)
            {
                throw new EncryptedHeaderException(
                    new InvalidDataException("RAR headers are encrypted."), isRar4: !result.IsRar5);
            }

            // 名前まで暗号化した RAR5 は、どの分割ファイルも暗号化の見出しで始まる。混ざっていれば読み違えている
            if (index > 0 && keys.Parts.Count > 0 && keys.Parts.Count != index + 1)
            {
                throw new DamagedDataException(new InvalidDataException("RAR volumes differ in header encryption."));
            }

            CheckBudget(items.Count, nameBytes);

            if (maxDictionary > DictionaryLimit)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.Memory);
            }

            if (!result.MoreVolumes)
            {
                break;
            }

            if (offset > 0)
            {
                throw new UnsupportedRarException(UnsupportedRar.SplitSelfExtracting);
            }

            var next = RarVolumes.NextVolume(firstVolume, index + 1, result.IsRar5 || result.NewNaming);
            if (next is null)
            {
                // 続きの分割ファイルの名前の決まりに当たらない名前
                throw new UnsupportedRarException(UnsupportedRar.UnknownVolumeNaming);
            }

            if (!File.Exists(next))
            {
                throw new MissingVolumeException(next);
            }

            if (volumes.Count >= MaxVolumes)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.Entries);
            }

            volumes.Add(next);
        }

        return new RarLayout
        {
            IsRar5 = rar5,
            IsSolid = solid,
            Volumes = volumes,
            Offset = offset,
            Items = items,
            MaxDictionary = maxDictionary,
            Comment = comment,
            CommentIsUtf8 = rar5,
            KeyParts = keyParts,
            HeaderKeyParts = [.. keys.Parts],
        };
    }

    /// <summary>
    /// 名前まで暗号化した RAR5 の見出しの鍵 (#539)。1 回の <see cref="Read(string, CancellationToken, string?)"/> のあいだだけ持ち、
    /// 終えたら消す。分割ファイルが同じ塩と回数なら、鍵は 1 回だけ作る。
    /// </summary>
    private sealed class HeaderKeys(string? password)
    {
        public string? Password => password;

        /// <summary>確かめの値を作る。</summary>
        public RarEncryption.KeyRing? Ring { get; } = password is null ? null : new RarEncryption.KeyRing(password);

        /// <summary>塩と回数の組ごとの、見出しを解く鍵。</summary>
        public Dictionary<string, byte[]> AesKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>分割ファイルごとの暗号化の見出しの記録。</summary>
        public List<RarCrypt> Parts { get; } = [];

        /// <summary>ここまでに数えた、鍵を作る繰り返しの回数。</summary>
        public long Rounds { get; set; }

        public void Clear()
        {
            foreach (var key in AesKeys.Values)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }

            AesKeys.Clear();
        }
    }

    /// <summary>
    /// パスワードから鍵を作る繰り返しの回数 (2 の n 乗) の n の上限 (#365)。RAR5 の決まりと同じで、SharpCompress もこれより大きい値を
    /// 受け付けない。
    /// </summary>
    internal const int MaxKeyPower = 24;

    /// <summary>RAR4 の鍵を作る繰り返しの回数 (2 の 18 乗) の n。書庫には書かれず、決まっている。</summary>
    internal const int Rar4KeyPower = 18;

    /// <summary>一覧に使うメモリーの見積もりが上限を超えていれば止める。</summary>
    private static void CheckBudget(int count, long nameBytes)
    {
        if ((long)count * ArchiveLimits.BytesPerEntry + nameBytes * 2 > ArchiveLimits.MemoryBudget)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.Entries);
        }
    }

    /// <summary>1 個の分割ファイルを読んだ結果。</summary>
    private readonly record struct VolumeResult(bool IsRar5, bool Solid, bool EncryptedHeaders, bool MoreVolumes, bool NewNaming);

    /// <summary>見出しを順に読む。</summary>
    private sealed class HeaderReader(Stream stream, CancellationToken cancellationToken)
    {
        private readonly long _length = stream.Length;

        /// <summary>名前まで暗号化した RAR5 の、暗号化の見出しより後ろの見出しを解く鍵 (#539)。</summary>
        private byte[]? _headerKey;

        /// <summary>見出しを解くパスワードを、確かめの値で確かめてあるか (#539)。</summary>
        private bool _headerChecked;

        /// <summary>名前まで暗号化した RAR5 の見出しの鍵 (#539)。自己解凍の RAR の本体を探すときは無い。</summary>
        public HeaderKeys? Keys { get; init; }

        /// <summary>しるしから始まる 1 個の分割ファイルを読む。</summary>
        /// <param name="items">項目を足す先。</param>
        /// <param name="keyParts">暗号化されたファイルの部分の記録を足す先 (#365)。</param>
        public VolumeResult ReadVolume(
            List<RarItem> items, List<RarCrypt> keyParts, ref long maxDictionary, ref long nameBytes, ref byte[]? comment)
        {
            Span<byte> head = stackalloc byte[8];
            stream.ReadExactly(head[..7]);
            if (head[..7].SequenceEqual(Rar4Signature))
            {
                return ReadRar4(items, keyParts, ref maxDictionary, ref nameBytes, ref comment);
            }

            stream.ReadExactly(head[7..]);
            if (head.SequenceEqual(Rar5Signature))
            {
                return ReadRar5(items, keyParts, ref maxDictionary, ref nameBytes, ref comment);
            }

            // RAR 1.4 以前 (しるし RE~^) は扱わない
            if (head[..4].SequenceEqual("RE~^"u8))
            {
                throw new UnsupportedRarException(UnsupportedRar.TooOld);
            }

            throw new DamagedDataException(new InvalidDataException("Unsupported RAR signature."));
        }

        // ---------------------------------------------------------------- RAR5

        /// <summary>RAR5 の見出し 1 個の生のデータ。種類から後ろ (CRC と長さは除く)。</summary>
        public sealed record Rar5Header(byte[] Data, int Type, ulong Flags, ulong DataSize, int Body, int ExtraStart, int ExtraLength);

        /// <summary>RAR5 の見出しを 1 個読む。終わりなら <see langword="null"/>。</summary>
        public Rar5Header? TryReadRar5Header()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Position >= _length)
            {
                return null;
            }

            var (all, sizeLength) = _headerKey is null ? ReadPlainRar5Header() : ReadEncryptedRar5Header(_headerKey);
            var data = all[sizeLength..];
            var at = 0;
            var type = (int)ReadVint(data, ref at);
            var flags = ReadVint(data, ref at);
            var extraLength = (flags & 0x1) != 0 ? ReadVint(data, ref at) : 0;
            var dataSize = (flags & 0x2) != 0 ? ReadVint(data, ref at) : 0;

            if (extraLength > (ulong)data.Length)
            {
                throw Damaged("RAR5 extra area is too long.");
            }

            var extraStart = data.Length - (int)extraLength;
            if (extraStart < at)
            {
                throw Damaged("RAR5 extra area overlaps the header.");
            }

            return new Rar5Header(data, type, flags, dataSize, at, extraStart, (int)extraLength);
        }

        /// <summary>暗号化されていない見出しを読む。長さ (vint) から後ろと、長さのバイト数を返す。CRC を確かめる。</summary>
        private (byte[] All, int SizeLength) ReadPlainRar5Header()
        {
            Span<byte> crcBytes = stackalloc byte[4];
            stream.ReadExactly(crcBytes);
            var expected = BinaryPrimitives.ReadUInt32LittleEndian(crcBytes);

            // 長さ (vint) は CRC の対象に入る
            var sizeStart = stream.Position;
            var size = ReadStreamVint();
            if (size == 0 || size > MaxRar5HeaderSize || stream.Position + (long)size > _length)
            {
                throw Damaged("RAR5 header size is invalid.");
            }

            var sizeLength = (int)(stream.Position - sizeStart);
            var all = new byte[sizeLength + (int)size];
            stream.Position = sizeStart;
            stream.ReadExactly(all);

            if (Crc(all) != expected)
            {
                throw Damaged("RAR5 header CRC mismatch.");
            }

            return (all, sizeLength);
        }

        /// <summary>
        /// 暗号化された見出しを 1 個読む (#539)。16 バイトの初期化ベクトルの後ろに、CRC から始まる見出しを AES-256 (CBC) で
        /// 暗号化したものが、16 バイトの倍数に埋めて並ぶ (RAR 5.0 の書庫の決まり)。
        /// </summary>
        /// <remarks>
        /// 先頭の 16 バイトを解いて長さを読み、残りを解いて CRC を確かめる。長さがおかしいとき、書庫を超えるとき、CRC が合わないときは、
        /// 確かめの値でパスワードを確かめてあれば壊れているとし、確かめていなければ間違いと壊れを見分けない。
        /// 見出しの後ろのデータは、見出しの暗号化の外にある (ファイルの中身は、そのファイルの暗号化の記録で暗号化されている)。
        /// </remarks>
        private (byte[] All, int SizeLength) ReadEncryptedRar5Header(byte[] key)
        {
            const int block = 16;
            if (_length - stream.Position < block * 2)
            {
                throw HeaderMismatch("RAR5 encrypted header is truncated.");
            }

            var iv = new byte[block];
            stream.ReadExactly(iv);
            var first = new byte[block];
            stream.ReadExactly(first);

            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            var plainFirst = aes.DecryptCbc(first, iv, System.Security.Cryptography.PaddingMode.None);

            var expected = BinaryPrimitives.ReadUInt32LittleEndian(plainFirst);

            // 長さ (vint) は、先頭の 16 バイトの中に収まる (2 MB までなら 3 バイト)
            ulong size = 0;
            var sizeLength = 0;
            for (var shift = 0; ; shift += 7)
            {
                if (4 + sizeLength >= block || shift >= 70)
                {
                    throw HeaderMismatch("RAR5 encrypted header size is invalid.");
                }

                var b = plainFirst[4 + sizeLength++];
                size |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    break;
                }
            }

            var total = 4L + sizeLength + (long)Math.Min(size, (ulong)int.MaxValue);
            var padded = (total + block - 1) / block * block;
            if (size == 0 || size > MaxRar5HeaderSize || padded - block > _length - stream.Position)
            {
                throw HeaderMismatch("RAR5 encrypted header size is invalid.");
            }

            var plain = new byte[padded];
            plainFirst.CopyTo(plain, 0);
            if (padded > block)
            {
                var rest = new byte[padded - block];
                stream.ReadExactly(rest);
                aes.DecryptCbc(rest, first, plain.AsSpan(block), System.Security.Cryptography.PaddingMode.None);
            }

            var all = plain.AsSpan(4, sizeLength + (int)size).ToArray();
            if (Crc(all) != expected)
            {
                throw HeaderMismatch("RAR5 header CRC mismatch.");
            }

            return (all, sizeLength);
        }

        /// <summary>
        /// 暗号化された見出しが読めない (#539)。確かめの値でパスワードを確かめてあれば壊れている。確かめていなければ、間違いと壊れを
        /// 見分けない。
        /// </summary>
        private Exception HeaderMismatch(string message)
            => _headerChecked
                ? Damaged(message)
                : new WrongPasswordOrDamagedException(new InvalidDataException(message));

        /// <summary>
        /// 暗号化の見出しを読む (#539)。版、印、回数 (1 バイト)、塩 (16 バイト)、印があれば確かめの値 (8 バイト) とその検査の値
        /// (SHA-256 の頭 4 バイト)。版が 0 (AES-256) でなければ <see langword="null"/>。
        /// </summary>
        /// <exception cref="ArchiveTooLargeException">回数が上限を超える場合。</exception>
        private static RarCrypt? ParseRar5HeaderCrypt(Rar5Header header)
        {
            var data = header.Data;
            var at = header.Body;
            var end = header.ExtraStart;
            var version = ReadVint(data, ref at);
            var flags = ReadVint(data, ref at);

            if (version != 0)
            {
                return null;
            }

            if (at + 1 + 16 > end)
            {
                throw Damaged("RAR5 archive encryption header is too short.");
            }

            var power = data[at++];
            var salt = data.AsSpan(at, 16).ToArray();
            at += 16;

            if (power > MaxKeyPower)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
            }

            byte[]? check = null;
            if ((flags & 0x1) != 0)
            {
                if (at + 8 + 4 > end)
                {
                    throw Damaged("RAR5 password check is too short.");
                }

                var value = data.AsSpan(at, 8);
                if (System.Security.Cryptography.SHA256.HashData(value).AsSpan(0, 4).SequenceEqual(data.AsSpan(at + 8, 4)))
                {
                    check = value.ToArray();
                }
            }

            return new RarCrypt(IsRar5: true, power, salt, check, HashMac: false, Supported: true);
        }

        /// <summary>
        /// 暗号化の見出しのあとの見出しを解く用意をする (#539)。
        /// </summary>
        /// <remarks>
        /// 鍵を作る前に、回数を数える。分割ファイルごとに SharpCompress が 1 回作り、Expzip は塩と回数の組ごとに、見出しを解く鍵を 1 回と、
        /// 確かめの値があれば確かめの値を作る 2 回 (<see cref="RarEncryption.Derive"/>) を作る。パスワードが無ければここで知らせる。
        /// 確かめの値があれば、鍵を作る前に照らし、合わなければパスワードが違うと言い切る。
        /// </remarks>
        private void StartEncryptedHeaders(RarCrypt crypt)
        {
            var keys = Keys ?? throw Damaged("RAR5 headers are encrypted.");
            var id = $"{crypt.Power}:{Convert.ToHexString(crypt.Salt!)}";
            var known = keys.AesKeys.ContainsKey(id) || keys.Parts.Any(p => $"{p.Power}:{Convert.ToHexString(p.Salt!)}" == id);

            var rounds = 1L << crypt.Power;
            if (!known)
            {
                rounds += (1L << crypt.Power) + (crypt.Check is null ? 0 : 2L << crypt.Power);
            }

            keys.Rounds += rounds;
            if (keys.Rounds > RarEncryption.MaxKeyRounds)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
            }

            keys.Parts.Add(crypt);

            if (keys.Password is not { } password)
            {
                throw new EncryptedHeaderException(new InvalidDataException("RAR headers are encrypted."), ArchiveFormat.Rar);
            }

            if (crypt.Check is not null && !keys.Ring!.Matches(crypt))
            {
                throw new WrongPasswordException(new System.Security.Cryptography.CryptographicException());
            }

            if (!keys.AesKeys.TryGetValue(id, out var key))
            {
                var bytes = Encoding.UTF8.GetBytes(password);
                try
                {
                    key = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
                        bytes, crypt.Salt!, 1 << crypt.Power, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
                }
                finally
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                }

                keys.AesKeys[id] = key;
            }

            _headerKey = key;
            _headerChecked = crypt.Check is not null;
        }

        private VolumeResult ReadRar5(
            List<RarItem> items, List<RarCrypt> keyParts, ref long maxDictionary, ref long nameBytes, ref byte[]? comment)
        {
            var solid = false;
            var more = false;
            var sawEnd = false;
            var lastSplitAfter = false;
            var headers = 0;

            while (TryReadRar5Header() is { } header)
            {
                headers++;
                switch (header.Type)
                {
                    case 1: // 書庫の見出し
                    {
                        var at = header.Body;
                        var archiveFlags = ReadVint(header.Data, ref at);
                        solid = (archiveFlags & 0x4) != 0;
                        break;
                    }

                    case 2: // ファイル
                    case 3: // サービス (コメント、NTFS の代替データストリーム、アクセス権など)
                    {
                        var file = ParseRar5File(header);
                        if (header.Type == 3)
                        {
                            // 項目としては出さない (SharpCompress も出さない)。圧縮していないコメントだけを読む
                            if (file.Name == "CMT" && file.Method == 0 && !file.Encrypted && comment is null
                                && header.DataSize <= MaxCommentBytes)
                            {
                                comment = ReadData((int)header.DataSize);
                                continue;
                            }

                            SkipData(header.DataSize);
                            continue;
                        }

                        // 照合の値は、分割された項目では最後の部分のものを使う。ほかの部分の CRC は、その部分の圧縮データのもの (#365)
                        var hash = new RarHash(file.Crc, file.Blake2, file.Crypt is { HashMac: true } mac ? mac : null);
                        if (file.Crypt is { } crypt && !file.IsDirectory)
                        {
                            keyParts.Add(crypt);
                        }

                        // 前の分割ファイルから続く部分は、最初の部分で数えてある
                        if (!file.SplitBefore)
                        {
                            items.Add(new RarItem(
                                file.Name, file.IsDirectory, file.Link, file.LinkTarget, file.LinkToFolder, file.Encrypted,
                                file.SizeUnknown, file.Crypt, hash));
                            nameBytes += file.Name.Length;
                        }
                        else if (!file.SplitAfter && items.Count > 0)
                        {
                            items[^1] = items[^1] with { Hash = hash };
                        }

                        if (!file.IsDirectory)
                        {
                            maxDictionary = Math.Max(maxDictionary, file.Dictionary);
                        }

                        lastSplitAfter = file.SplitAfter;
                        SkipData(header.DataSize);
                        break;
                    }

                    case 4: // 暗号化の見出し。これより後ろは暗号化されている
                    {
                        // 暗号の版を知らないもの、2 回目の暗号化の見出しは、今までどおり開かない (#539)
                        if (_headerKey is not null || ParseRar5HeaderCrypt(header) is not { } crypt)
                        {
                            return new VolumeResult(true, solid, EncryptedHeaders: true, MoreVolumes: false, NewNaming: true);
                        }

                        // 暗号化の見出しは、しるしの直後に置く決まり。前に暗号化されていない見出しがあれば読み違えている
                        if (headers > 1)
                        {
                            throw Damaged("RAR5 archive encryption header is not first.");
                        }

                        StartEncryptedHeaders(crypt);
                        break;
                    }

                    case 5: // 書庫の終わり
                    {
                        var at = header.Body;
                        more = (ReadVint(header.Data, ref at) & 0x1) != 0;
                        sawEnd = true;
                        break;
                    }

                    default:
                        SkipData(header.DataSize);
                        break;
                }

                if (sawEnd)
                {
                    break;
                }
            }

            return new VolumeResult(true, solid, false, more || (!sawEnd && lastSplitAfter), NewNaming: true);
        }

        /// <summary>RAR5 のファイルとサービスの見出しの中身。</summary>
        private readonly record struct Rar5File(
            string Name, bool IsDirectory, bool Encrypted, int Method, long Dictionary, bool SplitBefore, bool SplitAfter,
            RarLinkKind Link, string? LinkTarget, bool LinkToFolder, bool SizeUnknown,
            RarCrypt? Crypt, uint? Crc, byte[]? Blake2);

        private static Rar5File ParseRar5File(Rar5Header header)
        {
            var data = header.Data;
            var at = header.Body;
            var fileFlags = ReadVint(data, ref at);
            ReadVint(data, ref at); // 展開後の大きさ
            ReadVint(data, ref at); // 属性
            if ((fileFlags & 0x2) != 0)
            {
                at += 4; // 更新日時
            }

            uint? crc = null;
            if ((fileFlags & 0x4) != 0)
            {
                if (at < 0 || at + 4 > header.ExtraStart)
                {
                    throw Damaged("RAR5 file header is too short.");
                }

                crc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)); // CRC32
                at += 4;
            }

            var compression = ReadVint(data, ref at);
            ReadVint(data, ref at); // 作った OS
            var nameLength = ReadVint(data, ref at);
            if (at < 0 || (ulong)at + nameLength > (ulong)header.ExtraStart)
            {
                throw Damaged("RAR5 file name is too long.");
            }

            var name = Encoding.UTF8.GetString(data, at, (int)nameLength);
            var isDirectory = (fileFlags & 0x1) != 0;

            // 辞書の大きさ: ビット 10〜14 で 128 KB の 2 の n 乗倍、ビット 15〜19 で 32 分の何倍かを足す (RAR 7)
            var power = (int)((compression >> 10) & 0x1F);
            var fraction = (long)((compression >> 15) & 0x1F);
            var dictionary = power >= 40 ? long.MaxValue : (128L * 1024) << power;
            if (dictionary != long.MaxValue)
            {
                dictionary += dictionary / 32 * fraction;
            }

            var method = (int)((compression >> 7) & 0x7);
            var encrypted = false;
            RarCrypt? crypt = null;
            byte[]? blake2 = null;
            var link = RarLinkKind.None;
            string? target = null;
            var toFolder = false;

            // 拡張の並び: 大きさ (vint)、種類 (vint)、中身
            var extra = header.ExtraStart;
            var end = header.ExtraStart + header.ExtraLength;
            while (extra < end)
            {
                var recordSize = ReadVint(data, ref extra);
                var recordStart = extra;
                if (recordSize == 0 || (ulong)recordStart + recordSize > (ulong)end)
                {
                    throw Damaged("RAR5 extra record is invalid.");
                }

                var recordEnd = recordStart + (int)recordSize;
                var recordType = ReadVint(data, ref extra);
                switch (recordType)
                {
                    case 1: // 暗号化
                        encrypted = true;
                        crypt = ReadRar5Crypt(data, extra, recordEnd);
                        break;

                    case 2: // 照合の値。種類 0 が BLAKE2sp (32 バイト)
                        if (ReadVint(data, ref extra) == 0 && extra + 32 <= recordEnd)
                        {
                            blake2 = data.AsSpan(extra, 32).ToArray();
                        }

                        break;

                    case 5: // リダイレクト (リンク)
                    {
                        var redirect = ReadVint(data, ref extra);
                        var redirectFlags = ReadVint(data, ref extra);
                        var targetLength = ReadVint(data, ref extra);
                        if ((ulong)extra + targetLength > (ulong)recordEnd)
                        {
                            throw Damaged("RAR5 link target is too long.");
                        }

                        target = Encoding.UTF8.GetString(data, extra, (int)targetLength);
                        toFolder = (redirectFlags & 0x1) != 0;
                        link = redirect switch
                        {
                            1 => RarLinkKind.UnixSymbolicLink,
                            2 => RarLinkKind.WindowsSymbolicLink,
                            3 => RarLinkKind.Junction,
                            4 => RarLinkKind.HardLink,
                            5 => RarLinkKind.FileCopy,
                            _ => throw Damaged("RAR5 link type is unknown."),
                        };
                        break;
                    }
                }

                extra = recordEnd;
            }

            return new Rar5File(
                name, isDirectory, encrypted, method, dictionary,
                SplitBefore: (header.Flags & 0x8) != 0, SplitAfter: (header.Flags & 0x10) != 0,
                link, target, toFolder, SizeUnknown: (fileFlags & 0x8) != 0,
                crypt, crc, blake2);
        }

        /// <summary>
        /// RAR5 の暗号化の記録を読む (#365)。版、印、回数 (1 バイト)、salt (16 バイト)、IV (16 バイト)、
        /// 印があれば確かめの値 (8 バイト) とその検査の値 (SHA-256 の頭 4 バイト)。
        /// </summary>
        /// <exception cref="ArchiveTooLargeException">回数が上限を超える場合。SharpCompress は一覧を読む時点で失敗する。</exception>
        private static RarCrypt ReadRar5Crypt(byte[] data, int at, int end)
        {
            ReadVint(data, ref at); // 版
            var flags = ReadVint(data, ref at);
            if (at + 1 + 16 + 16 > end)
            {
                throw Damaged("RAR5 encryption record is too short.");
            }

            var power = data[at++];
            var salt = data.AsSpan(at, 16).ToArray();
            at += 16 + 16;

            if (power > MaxKeyPower)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
            }

            var hasCheck = (flags & 0x1) != 0;
            byte[]? check = null;
            var supported = false;
            if (hasCheck)
            {
                if (at + 8 + 4 > end)
                {
                    throw Damaged("RAR5 password check is too short.");
                }

                var value = data.AsSpan(at, 8);
                var sum = data.AsSpan(at + 8, 4);

                // SharpCompress は、確かめの値がすべて 0 のものを暗号化されていないとして読む
                supported = value.ContainsAnyExcept((byte)0);
                if (System.Security.Cryptography.SHA256.HashData(value).AsSpan(0, 4).SequenceEqual(sum))
                {
                    check = value.ToArray();
                }
            }

            return new RarCrypt(
                IsRar5: true, power, salt, check, HashMac: (flags & 0x2) != 0, supported);
        }

        // ---------------------------------------------------------------- RAR4

        /// <summary>RAR4 の見出し 1 個。</summary>
        public sealed record Rar4Header(int Type, int Flags, byte[] Data, long DataSize);

        /// <summary>RAR4 の見出しを 1 個読む。終わりなら <see langword="null"/>。</summary>
        public Rar4Header? TryReadRar4Header()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Position + 7 > _length)
            {
                return null;
            }

            Span<byte> fixedPart = stackalloc byte[7];
            stream.ReadExactly(fixedPart);
            var crc = BinaryPrimitives.ReadUInt16LittleEndian(fixedPart);
            var type = fixedPart[2];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(fixedPart[3..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(fixedPart[5..]);

            if (size < 7 || stream.Position - 7 + size > _length)
            {
                throw Damaged("RAR4 header size is invalid.");
            }

            var rest = new byte[size - 7];
            stream.ReadExactly(rest);

            // CRC は種類から後ろ全体の下位 16 ビット。古い書庫の終わりの見出しなどは合わないことがあるので、
            // 書庫の見出し (自己解凍の RAR で本体の始まりを見分けるのに使う) とファイルの見出しだけ確かめる
            if (type is 0x73 or 0x74)
            {
                var all = new byte[size - 2];
                fixedPart[2..].CopyTo(all);
                rest.CopyTo(all, 5);
                if ((Crc(all) & 0xFFFF) != crc)
                {
                    throw Damaged("RAR4 header CRC mismatch.");
                }
            }

            long dataSize = 0;
            if (type == 0x74 || type == 0x7A)
            {
                if (rest.Length < 4)
                {
                    throw Damaged("RAR4 file header is too short.");
                }

                dataSize = BinaryPrimitives.ReadUInt32LittleEndian(rest);
                if ((flags & 0x100) != 0 && rest.Length >= 29)
                {
                    dataSize |= (long)BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan(25)) << 32;
                }
            }
            else if ((flags & 0x8000) != 0 && rest.Length >= 4)
            {
                dataSize = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            }

            return new Rar4Header(type, flags, rest, dataSize);
        }

        private VolumeResult ReadRar4(
            List<RarItem> items, List<RarCrypt> keyParts, ref long maxDictionary, ref long nameBytes, ref byte[]? comment)
        {
            var solid = false;
            var more = false;
            var sawEnd = false;
            var lastSplitAfter = false;
            var newNaming = false;

            while (TryReadRar4Header() is { } header)
            {
                switch (header.Type)
                {
                    case 0x73: // 書庫の見出し
                        solid = (header.Flags & 0x0008) != 0;
                        newNaming = (header.Flags & 0x0010) != 0;
                        if ((header.Flags & 0x0080) != 0)
                        {
                            return new VolumeResult(false, solid, EncryptedHeaders: true, MoreVolumes: false, newNaming);
                        }

                        break;

                    case 0x74: // ファイル
                    {
                        var data = header.Data;
                        if (data.Length < 25)
                        {
                            throw Damaged("RAR4 file header is too short.");
                        }

                        var host = data[8];
                        var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(19));
                        var attributes = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(21));
                        var nameStart = (header.Flags & 0x100) != 0 ? 33 : 25;
                        if (nameStart + nameSize > data.Length)
                        {
                            throw Damaged("RAR4 file name is too long.");
                        }

                        var isDirectory = (header.Flags & 0xE0) == 0xE0;
                        var splitBefore = (header.Flags & 0x01) != 0;
                        var splitAfter = (header.Flags & 0x02) != 0;

                        // Unix で作った書庫で、属性の上位が S_IFLNK ならシンボリックリンク。指す先は中身にある
                        var link = host == 3 && (attributes & 0xF000) == 0xA000 ? RarLinkKind.LegacyUnixSymbolicLink : RarLinkKind.None;

                        // 暗号化 (#365)。salt は名前の後ろに 8 バイト。SharpCompress が復号するのは salt のある AES (RAR 2.9 以降) だけ。
                        // RAR 2.x までの方式 (展開に要るバージョンが 1.3、1.5、2.0、2.6) は復号せずにそのまま読む
                        var encrypted = (header.Flags & 0x04) != 0;
                        RarCrypt? crypt = null;
                        if (encrypted)
                        {
                            var saltAt = nameStart + nameSize;
                            var salt = (header.Flags & 0x400) != 0 && saltAt + 8 <= data.Length
                                ? data.AsSpan(saltAt, 8).ToArray()
                                : null;
                            var version = data[17];
                            crypt = new RarCrypt(
                                IsRar5: false, Rar4KeyPower, salt, Check: null, HashMac: false,
                                Supported: salt is not null && version is not (13 or 15 or 20 or 26));
                            if (!isDirectory)
                            {
                                keyParts.Add(crypt);
                            }
                        }

                        // CRC は、分割された項目では最後の部分のものが中身全体の CRC
                        var hash = new RarHash(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(9)), null, null);

                        if (!splitBefore)
                        {
                            // 展開後の大きさが不明なものは、下位 (と大きい書庫では上位) がすべて 1 (UnRAR と同じ見方)
                            var sizeUnknown = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) == uint.MaxValue
                                && ((header.Flags & 0x100) == 0 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(29)) == uint.MaxValue);
                            items.Add(new RarItem(null, isDirectory, link, null, false, encrypted, sizeUnknown, crypt, hash));
                            nameBytes += nameSize;
                        }
                        else if (!splitAfter && items.Count > 0)
                        {
                            items[^1] = items[^1] with { Hash = hash };
                        }

                        // RAR4 以前の辞書は最大 4 MB
                        if (!isDirectory)
                        {
                            maxDictionary = Math.Max(maxDictionary, 64L * 1024 << ((header.Flags >> 5) & 0x7));
                        }

                        lastSplitAfter = splitAfter;
                        SkipData(header.DataSize);
                        break;
                    }

                    case 0x7A: // サービス (コメント、アクセス権、NTFS の代替データストリームなど)
                    {
                        var data = header.Data;
                        if (data.Length >= 25)
                        {
                            var method = data[18];
                            var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(19));
                            var nameStart = (header.Flags & 0x100) != 0 ? 33 : 25;
                            var isComment = nameStart + nameSize <= data.Length && nameSize == 3
                                            && data.AsSpan(nameStart, 3).SequenceEqual("CMT"u8);

                            // 圧縮していないコメントだけを読む (0x30 が格納)
                            if (isComment && method == 0x30 && (header.Flags & 0x04) == 0 && comment is null
                                && header.DataSize <= MaxCommentBytes)
                            {
                                comment = ReadData((int)header.DataSize);
                                break;
                            }
                        }

                        SkipData(header.DataSize);
                        break;
                    }

                    case 0x7B: // 書庫の終わり
                        more = (header.Flags & 0x0001) != 0;
                        sawEnd = true;
                        break;

                    default:
                        SkipData(header.DataSize);
                        break;
                }

                if (sawEnd)
                {
                    break;
                }
            }

            return new VolumeResult(false, solid, false, more || (!sawEnd && lastSplitAfter), newNaming);
        }

        // ---------------------------------------------------------------- 共通

        private void SkipData(ulong size) => SkipData(size > long.MaxValue ? long.MaxValue : (long)size);

        private void SkipData(long size)
        {
            if (size < 0 || stream.Position + size > _length || stream.Position + size < 0)
            {
                throw Damaged("RAR data runs past the end.");
            }

            stream.Position += size;
        }

        private byte[] ReadData(int size)
        {
            if (stream.Position + size > _length)
            {
                throw Damaged("RAR data runs past the end.");
            }

            var data = new byte[size];
            stream.ReadExactly(data);
            return data;
        }

        private ulong ReadStreamVint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                var b = stream.ReadByte();
                if (b < 0)
                {
                    throw new EndOfStreamException();
                }

                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }

            throw Damaged("RAR5 number is too long.");
        }
    }

    /// <summary>RAR5 の数 (vint)。7 ビットずつ、上のビットが続きの印。10 バイトまで。</summary>
    private static ulong ReadVint(byte[] data, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; shift < 70; shift += 7)
        {
            if (at >= data.Length)
            {
                throw Damaged("RAR5 header ends in a number.");
            }

            var b = data[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw Damaged("RAR5 number is too long.");
    }

    private static DamagedDataException Damaged(string message) => new(new InvalidDataException(message));

    private static uint Crc(byte[] data)
    {
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(data);
        return (uint)crc.Value;
    }

    /// <summary>読む書庫のコメントの大きさの上限。ZIP のコメントの上限 (64 KB) と同じ。</summary>
    internal const int MaxCommentBytes = 65535;
}

/// <summary>扱わない RAR の種類 (#336)。</summary>
internal enum UnsupportedRar
{
    /// <summary>分割した自己解凍の RAR。</summary>
    SplitSelfExtracting,

    /// <summary>続きの分割ファイルの名前の決まりに当たらない名前の、分割した RAR。</summary>
    UnknownVolumeNaming,

    /// <summary>RAR 1.4 以前の書庫。</summary>
    TooOld,

    /// <summary>
    /// SharpCompress が復号できない形で暗号化された項目 (#365)。RAR 2.x までの方式、salt の無い RAR4 の AES。
    /// </summary>
    Encryption,
}

/// <summary>扱わない種類の RAR (#336)。壊れているのではないので、壊れているとは言わない。</summary>
internal sealed class UnsupportedRarException(UnsupportedRar kind) : IOException($"Unsupported RAR: {kind}")
{
    /// <summary>どの種類か。</summary>
    public UnsupportedRar Kind { get; } = kind;
}

/// <summary>分割した RAR の途中の分割ファイルが無い (#336)。</summary>
/// <param name="missing">見つからなかった分割ファイルのパス。</param>
internal sealed class MissingVolumeException(string missing)
    : IOException($"RAR volume not found: {missing}")
{
    /// <summary>見つからなかった分割ファイルのパス。</summary>
    public string Missing { get; } = missing;
}
