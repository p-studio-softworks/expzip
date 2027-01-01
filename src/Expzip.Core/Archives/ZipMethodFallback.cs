using System.IO;
using System.IO.Compression;
using SharpCompress.Archives;

namespace Expzip.Archives;

/// <summary>
/// 標準の ZIP 実装が復号できない圧縮方式のエントリを、SharpCompress で読む (#66)。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="System.IO.Compression"/> が復号できるのは<b>格納・Deflate・Deflate64</b>
/// の3つだけで、7-Zip などが作る LZMA / PPMd / BZip2 方式の ZIP は
/// <see cref="ZipArchiveEntry.Open"/> の時点で例外になる。一覧は中央ディレクトリを
/// 読むだけなので方式に関わらず出てしまい、利用者からは「中身は見えているのに
/// 取り出せない」状態に見える。
/// </para>
/// <para>
/// ふだんの ZIP の道筋は変えない。標準の実装で開けなかったエントリだけをここへ回す。
/// ZIP の書き換えは「一部の差し替え」で作り込んであり (#38)、文字コード判定 (#13) や
/// MotW の扱いも標準側に寄せてあるため、丸ごと置き換える利点がないため。
/// </para>
/// <para>
/// 書庫を開き直すのは<b>実際に必要になったときだけ</b>。ふつうの ZIP では
/// SharpCompress を触らない。
/// </para>
/// </remarks>
/// <param name="archivePath">書庫のパス。</param>
/// <param name="names">名前の読み方 (#335)。標準の道と同じ名前で項目を引き当てるため、同じものを渡す。</param>
/// <param name="password">パスワード。</param>
internal sealed class ZipMethodFallback(string archivePath, NameReading names, string? password = null)
    : IDisposable
{
    private IArchive? _archive;
    private Dictionary<string, IArchiveEntry>? _entries;
    private List<IArchiveEntry>? _byIndex;
    private bool _unavailable;
    private Exception? _unreadable;

    /// <summary>
    /// まず標準の道で開き、扱えなかった場合だけ開き直す。
    /// </summary>
    /// <param name="entryName">書庫内でのエントリ名。</param>
    /// <param name="primary">標準の道で中身を開く手続き。</param>
    /// <remarks>
    /// 例外の型で絞らないのは、扱えない方式や鍵長に当たったときに何が飛んでくるかが
    /// ライブラリ任せのため。SharpZipLib は鍵長を受け付けないとき<b>素の
    /// <see cref="Exception"/></b> を投げ (#67)、標準の ZIP 実装は方式を扱えないとき
    /// <see cref="InvalidDataException"/> を投げる (#66)。型を並べて追いかけると
    /// 拾い漏れる。
    /// 開き直して読めなければ元の失敗をそのまま投げ直すので、取り違えても結果は変わらない。
    /// ただし、開き直しでパスワードが合わないと分かったときは <see cref="WrongPasswordException"/> を、
    /// 開き直しで中身が壊れていると分かったとき、または元の失敗がどの受け口も受けない型のときは
    /// <see cref="DamagedDataException"/> を投げる (#438)。どちらも <see cref="IOException"/> なので、呼ぶ側の受け口を変えずに済む。
    /// </remarks>
    /// <exception cref="WrongPasswordException">
    /// 項目ごとに別のパスワードが付いた書庫で、この項目に渡したパスワードが合わない場合 (#438)。
    /// </exception>
    public Stream Open(string entryName, Func<Stream> primary, int entryIndex = -1)
    {
        try
        {
            return primary();
        }
        catch (ZipEntryReader.AesOpenException ex)
        {
            // 書庫のファイルそのものを読めないときは、開き直さずに元の失敗を投げる
            if (ex.ArchiveUnreadable)
            {
                ex.Rethrow();
            }

            // SharpZipLib が読める AES の項目は、開き直して読ませない。SharpCompress は Deflate の終わりの後ろにデータが
            // 付いた項目で認証の値を確かめずに読み終えることがある (#452)。パスワードが違うかを見分けるためだけに開き直す。
            // 開き直しで開けたら、見出しの欄が食い違っているなど SharpZipLib が断った理由があるので、壊れているとする
            Recheck(entryName, out var wrongPassword, entryIndex);
            if (wrongPassword is not null)
            {
                throw new WrongPasswordException(wrongPassword);
            }

            throw new DamagedDataException(ex.InnerException ?? ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   and not OutOfMemoryException
                                   // AES の項目で認証の値を確かめる手立てが見つからなかった (#452)。開き直して確かめずに読むことはしない
                                   and not DamagedDataException)
        {
            var source = TryOpen(entryName, out var failure, entryIndex);
            if (source is not null)
            {
                return source;
            }

            if (failure is not null && IsWrongPassword(failure))
            {
                throw new WrongPasswordException(failure);
            }

            if (failure is not null)
            {
                throw new DamagedDataException(failure);
            }

            // SharpZipLib は鍵長を受け付けないとき素の Exception を投げる (#67)。そのまま投げ直すと、どの受け口も受けない
            if (ex.GetType() == typeof(Exception) || CancellableCopy.IsLibraryFailure(ex))
            {
                throw new DamagedDataException(ex);
            }

            // 開き直しても読めなければ、元の失敗として報告する
            throw;
        }
    }

    /// <summary>
    /// SharpZipLib で開けなかった AES の項目を開き直し、渡したパスワードで開けるか、合わないかを確かめる (#452)。
    /// </summary>
    /// <remarks>
    /// 開き直した流れは読まずにすぐ閉じ、中身は使わない。SharpCompress (0.51.0) は、Deflate の終わりの後ろにデータが付いた
    /// AES の項目で、認証の値を流れを閉じるときまで確かめないことがあるため。書庫を読み込めないときと、項目を引き当てられないとき
    /// (Info-ZIP の Unicode のパスの欄で、SharpCompress が別の名前で読んだときなど) は、どちらとも分からない。
    /// </remarks>
    /// <param name="entryName">書庫内でのエントリ名。</param>
    /// <param name="wrongPassword">パスワードが合わないと分かったときの、開き直しの失敗。ほかは <see langword="null"/>。</param>
    /// <returns>開き直しで開けたか (パスワードの確かめの値は合っている)。</returns>
    public bool Recheck(string entryName, out Exception? wrongPassword, int entryIndex = -1)
    {
        var outcome = RecheckDetailed(entryName, out var failure, entryIndex);
        wrongPassword = outcome == RecheckOutcome.WrongPassword ? failure : null;
        return outcome == RecheckOutcome.Opened;
    }

    /// <summary>
    /// SharpZipLib で開けなかった AES の項目を開き直し、開けたか・パスワード不一致か・見出し等の壊れか・
    /// 引き当てられないか・書庫自体を読めないかを区別して返す (#465)。
    /// </summary>
    /// <remarks>
    /// 開き直した流れは読まずにすぐ閉じ、中身は使わない。SharpCompress (0.51.0) は、閉じるときに残りを読んで認証の値を確かめるので、
    /// 開けたあとの失敗は、パスワードの確かめでは開けたものとして扱う (#547)。
    /// </remarks>
    public RecheckOutcome RecheckDetailed(string entryName, out Exception? failure, int entryIndex = -1)
    {
        failure = null;

        if (!TryLoad())
        {
            if (_unreadable is not null)
            {
                failure = _unreadable;
                return RecheckOutcome.ArchiveUnreadable;
            }

            return RecheckOutcome.Unavailable;
        }

        if (!TryResolve(entryName, entryIndex, out var entry))
        {
            return RecheckOutcome.Unavailable;
        }

        var opened = false;
        try
        {
            using (entry.OpenEntryStream())
            {
                opened = true;
            }

            return RecheckOutcome.Opened;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex.GetType() == typeof(IOException))
        {
            failure = ex;
            return RecheckOutcome.ArchiveUnreadable;
        }
        catch (Exception ex) when (opened && (ex is InvalidDataException or SharpCompress.Common.SharpCompressException
                                                  || CancellableCopy.IsLibraryFailure(ex)))
        {
            // 閉じるときに、認証の値が合わなかった。パスワードは合っていて、中身が壊れている
            return RecheckOutcome.Opened;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                   or NotSupportedException or InvalidDataException
                                   or SharpCompress.Common.SharpCompressException
                                   || CancellableCopy.IsLibraryFailure(ex))
        {
            failure = ex;
            return IsWrongPassword(ex) ? RecheckOutcome.WrongPassword : RecheckOutcome.Damaged;
        }
    }

    /// <summary>
    /// 指定したエントリの中身を読む流れを返す。扱えない場合は <see langword="null"/>。
    /// </summary>
    /// <param name="entryName">書庫内でのエントリ名。</param>
    /// <param name="failure">
    /// 開き直しを試みて、SharpCompress で読めなかった (パスワードが合わない、中身が壊れているなど) ときの例外 (#438)。
    /// 方式に対応していないなど、開き直す相手にならなかったときは <see langword="null"/>。
    /// </param>
    public Stream? TryOpen(string entryName, out Exception? failure, int entryIndex = -1)
    {
        failure = null;

        if (!TryLoad())
        {
            return null;
        }

        if (!TryResolve(entryName, entryIndex, out var entry))
        {
            return null;
        }

        try
        {
            return new TranslatedStream(entry.OpenEntryStream());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                   or NotSupportedException or InvalidDataException)
        {
            return null;
        }
        catch (Exception ex) when (ex is SharpCompress.Common.SharpCompressException || CancellableCopy.IsLibraryFailure(ex))
        {
            // パスワードが合わないときも、ここに来る (#438)。項目ごとに別のパスワードが付いた書庫では、
            // 先頭の項目でパスワードを確かめても、ほかの項目で合わないことがある
            failure = ex;
            return null;
        }
    }

    /// <summary>
    /// SharpCompress が AES の項目のパスワードが合わないときに投げる例外の文 (#438)。
    /// SharpCompress (0.51.0) には、これを表す型が無い。文が変わると、パスワードの違いが「壊れている」と出る
    /// (テストの <c>MixedPasswordTests</c> の AES の場合が落ちるので、そこで気付ける)。
    /// </summary>
    private const string AesBadPassword = "bad password";

    /// <summary>開き直しの失敗が、渡したパスワードが合わないことによるものか (#438)。</summary>
    /// <remarks>
    /// パスワードを渡していないときは、合わないのではなくパスワードが要るだけなので、当てはめない。
    /// </remarks>
    private bool IsWrongPassword(Exception failure)
        => !string.IsNullOrEmpty(password)
           && (failure is SharpCompress.Common.CryptographicException
               || failure is SharpCompress.Common.InvalidFormatException { Message: AesBadPassword });

    /// <summary>
    /// 読み取りの失敗を <see cref="InvalidDataException"/> に揃える包み (#66)。
    /// </summary>
    /// <remarks>
    /// SharpCompress は方式ごとに独自の例外を投げる (LZMA なら
    /// <c>DataErrorException</c> など)。呼ぶ側はどれも「読めなかった」として
    /// 同じに扱えばよいのに、型を並べて追いかけると新しい方式が増えるたびに
    /// 拾い漏れ、書庫1つで画面ごと落ちる。境目でここに揃えておく。
    /// </remarks>
    private sealed class TranslatedStream(Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private bool TryLoad()
    {
        if (_entries is not null)
        {
            return true;
        }

        if (_unavailable)
        {
            return false;
        }

        try
        {
            // 分割された書庫でも同じ道を通れるよう、流れにしてから渡す (#61)
            // ZIP として開く。中身で形式を決めさせると、先頭が 7z のファイルを 7z として読み、
            // 7z の見出しの確認を通らない (#294)。
            // 自己解凍書庫の先頭のプログラムは、ほかの部品と同じく隠す。隠さないと SharpCompress は
            // 別の位置を読み、検査とハッシュ値が展開と別の中身を見る。索引が 2 つある書庫は開かない (#396)
            _archive = SharpCompress.Archives.Zip.ZipArchive.OpenArchive(
                ZipPrefix.Open(archivePath), SharpArchiveAccess.Options(names, password));

            // 同じ名前のエントリが複数ある細工された書庫では、先に出てきたものを使う。
            // 標準の実装が一覧に出すのも先頭のエントリのため、見えているものと揃う。
            // また 0x7075 追加欄で SharpCompress が別名に読み替えても取り違えないよう、CDH 順の配列も持つ (#394)
            _entries = new Dictionary<string, IArchiveEntry>(StringComparer.Ordinal);
            _byIndex = [];

            foreach (var entry in _archive.Entries)
            {
                _byIndex.Add(entry);
                if (!entry.IsDirectory && entry.Key is { } key)
                {
                    _entries.TryAdd(key, entry);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex.GetType() == typeof(IOException))
        {
            // 書庫ファイルそのものを読めない (使用中・アクセス拒否など)。Unavailable と区別して保持する (#465)
            _unreadable = ex;
            _unavailable = true;
            _archive?.Dispose();
            _archive = null;
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
                                   or InvalidDataException or SharpCompress.Common.SharpCompressException
                                   || CancellableCopy.IsLibraryFailure(ex))
        {
            // 覚えておき、項目ごとに書庫を読み直さない。項目の多い書庫で、項目の数だけ読み直すことになるため (#438)
            _unavailable = true;
            _archive?.Dispose();
            _archive = null;
            _byIndex = null;
            return false;
        }
    }

    /// <summary>CDH 上の番号が渡されていれば番号で直接引き、無ければ名前で引く (#394)。</summary>
    private bool TryResolve(string entryName, int entryIndex, out IArchiveEntry entry)
    {
        if (entryIndex >= 0 && _byIndex is not null && entryIndex < _byIndex.Count)
        {
            var candidate = _byIndex[entryIndex];
            if (!candidate.IsDirectory)
            {
                entry = candidate;
                return true;
            }
        }

        return _entries!.TryGetValue(entryName, out entry!);
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _archive = null;
        _entries = null;
        _byIndex = null;
    }
}

/// <summary>SharpZipLib で開けなかった AES の項目を SharpCompress で開き直した結果 (#465)。</summary>
internal enum RecheckOutcome
{
    /// <summary>開けた (パスワードの確かめの値は合っている)。</summary>
    Opened,

    /// <summary>渡したパスワードが合わないと分かった。</summary>
    WrongPassword,

    /// <summary>項目は引き当てたが、見出しや形式の壊れなどで開けなかった。</summary>
    Damaged,

    /// <summary>書庫を読めない、または項目を引き当てられなかった。</summary>
    Unavailable,

    /// <summary>書庫ファイルそのものを読めなかった (使用中・アクセス拒否など)。</summary>
    ArchiveUnreadable,
}

/// <summary>項目に渡したパスワードが合わなかった (#438)。項目ごとに別のパスワードが付いた ZIP で起きる。</summary>
/// <remarks>
/// <see cref="DamagedDataException"/> と同じく <see cref="IOException"/> から派生させ、展開・検査・ハッシュ値・リンクの読みの
/// 今ある受け口にそのまま乗せる。HResult は既定のままなので、「上書きできなかった」(使用中など) とは取り違えない。
/// 文は固定にする。画面には <see cref="Expzip.Localization.Strings.Reason"/> で自前の文を出す。
/// </remarks>
internal sealed class WrongPasswordException(Exception inner)
    : IOException("The password is not correct.", inner);
