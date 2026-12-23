using System.IO;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Archives;

/// <summary>
/// パスワード付きの 7z を読む (#365)。名前まで暗号化した書庫は、見出しも同じパスワードで復号して読む (#539)。
/// </summary>
/// <remarks>
/// <para>
/// 7z の AES は、パスワードが合っているかを確かめる値を持たない。違うパスワードで復号した中身は、伸長で失敗するか、
/// CRC が合わないことでしか分からない。書庫が壊れているときも同じように失敗するので、2 つを見分けない。
/// どちらも「パスワードが違うか、書庫が壊れています」と言い、覚えたパスワードを忘れて、次の操作で尋ね直す。
/// </para>
/// <para>
/// 見分けは例外の型で行う。例外の文は見ない。文はライブラリの版で変わり、英語の文を画面に出さないため。
/// </para>
/// </remarks>
internal static class SevenZipEncryption
{
    /// <summary>
    /// パスワードを確かめるときに伸長する量の上限。これを超えるファイルは最後まで読まず、確かめられなかったことにする。
    /// </summary>
    internal const int CheckReadLimit = 4 * 1024 * 1024;

    /// <summary>
    /// パスワードを尋ねる前に、尋ねても読めない書庫かを確かめる (#365)。鍵を作る繰り返しが多すぎる書庫など。
    /// </summary>
    /// <returns>読めない理由。尋ねてよければ <see langword="null"/>。書庫を読めないときも、尋ねたあとの確かめで知らせるので <see langword="null"/>。</returns>
    public static string? RefusalBeforeAsking(string path)
    {
        try
        {
            // 名前まで暗号化した書庫は、見出しの鍵の回数までを確かめる。本体の回数は、尋ねたあとの確かめで見る (#539)
            SharpArchiveAccess.CheckSevenZipContent(path, CancellationToken.None, decrypting: true);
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
    /// 暗号化されたフォルダー (まとめて圧縮する単位) のうち、伸長後がいちばん小さいものの先頭のファイルを、
    /// <see cref="CheckReadLimit"/> まで伸長する。<paramref name="scope"/> を渡すと、その中のファイルを含むフォルダーから選ぶ。
    /// 最後まで読めて CRC が合えば <see cref="PasswordCheck.Correct"/>。伸長で失敗したか CRC が合わなければ
    /// <see cref="PasswordCheck.Wrong"/> (書庫が壊れている場合も含む)。上限までに読み終わらないか、CRC が書かれていなければ
    /// <see cref="PasswordCheck.Unverified"/> で、使うが覚えない。
    /// </para>
    /// <para>
    /// 鍵を作る繰り返しが多すぎる書庫は、伸長を始める前に <see cref="PasswordCheck.Unreadable"/> で断る。
    /// </para>
    /// </remarks>
    /// <param name="path">書庫。</param>
    /// <param name="password">確かめるパスワード。</param>
    /// <param name="scope">これから読む項目。書庫全体なら <see langword="null"/>。</param>
    public static PasswordCheckResult CheckPassword(string path, string password, EntrySelection? scope)
    {
        SevenZipContent? content;
        try
        {
            // 名前まで暗号化した書庫は、見出しをこのパスワードで復号する (#539)
            content = SharpArchiveAccess.CheckSevenZipContent(path, CancellationToken.None, decrypting: true, password);
        }
        catch (WrongPasswordOrDamagedException)
        {
            // 暗号化された見出しを読めない。中身と同じく、パスワードの間違いと書庫の壊れを見分けられない (#539)
            return new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(ex));
        }

        // 7z ではない。開いたあとで差し替えられたとき
        if (content is null)
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(new InvalidDataException()));
        }

        try
        {
            using var archive = SharpArchiveAccess.OpenSevenZip(path, password, content);
            var entries = archive.Entries.ToList();
            if (entries.Count != content.FileCrcs.Length)
            {
                return new PasswordCheckResult(
                    PasswordCheck.Unreadable, Strings.Reason(new DamagedDataException(new InvalidDataException())));
            }

            var candidates = Enumerable.Range(0, entries.Count)
                .Where(i => content.FileFolders[i] is var folder and >= 0
                            && folder < content.Folders.Count && content.Folders[folder].Encrypted
                            && !entries[i].IsDirectory)
                .ToList();

            // 中身のある暗号化されたファイルが無ければ、確かめるものが無い
            if (candidates.Count == 0)
            {
                return new PasswordCheckResult(PasswordCheck.Correct);
            }

            var inScope = scope is null
                ? []
                : candidates.Where(i => entries[i].Key is { } key && EntrySelection.WantsFile(scope, key)).ToList();
            var pool = inScope.Count > 0 ? inScope : candidates;

            // 伸長後がいちばん小さいフォルダー。その先頭のファイルなら、前のファイルを伸長せずに読める
            var folder = pool.Select(i => content.FileFolders[i])
                .Distinct()
                .MinBy(f => content.Folders[f].UnpackSize);
            var first = Array.IndexOf(content.FileFolders, folder);

            var entry = entries[first];
            var expected = SharpArchiveAccess.SevenZipCrc(entry, SharpArchiveAccess.FolderCrcsByName(archive, content));

            return Read(entry, expected);
        }
        catch (Exception ex) when (IsArchiveUnreadable(ex))
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(ex));
        }
        catch (SharpCompress.Common.CryptographicException ex)
        {
            // 一覧を読むだけで出るのは、名前まで暗号化された書庫 (SharpArchiveReader と同じ)
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(new EncryptedHeaderException(ex)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                                       || CancellableCopy.IsLibraryFailure(ex))
        {
            // 書庫を開く途中の失敗。パスワードはまだ使っていない。ライブラリの英語の文は、壊れているとして出す
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(
                CancellableCopy.IsLibraryFailure(ex) ? new DamagedDataException(ex) : ex));
        }
    }

    /// <summary>ファイルを上限まで伸長し、CRC と照らし合わせる。</summary>
    private static PasswordCheckResult Read(SharpCompress.Archives.IArchiveEntry entry, long expectedCrc)
    {
        var crc = new Crc32();
        var buffer = new byte[81920];
        long total = 0;

        try
        {
            using var stream = entry.OpenEntryStream();

            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > CheckReadLimit)
                {
                    return new PasswordCheckResult(PasswordCheck.Unverified);
                }

                crc.Update(new ArraySegment<byte>(buffer, 0, read));
            }
        }
        catch (Exception ex) when (IsArchiveUnreadable(ex))
        {
            return new PasswordCheckResult(PasswordCheck.Unreadable, Strings.Reason(ex));
        }
        catch (NotSupportedException)
        {
            // 対応していない方式。パスワードとは関係ないので、展開で理由を知らせる
            return new PasswordCheckResult(PasswordCheck.Unverified);
        }
        catch (Exception ex) when (IsWrongOrDamaged(ex))
        {
            return new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);
        }

        if (total != entry.Size)
        {
            return new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);
        }

        if (expectedCrc < 0)
        {
            return new PasswordCheckResult(PasswordCheck.Unverified);
        }

        return crc.Value == expectedCrc
            ? new PasswordCheckResult(PasswordCheck.Correct)
            : new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);
    }

    /// <summary>書庫のファイルそのものを読めない (ほかのプログラムが使用中など)。パスワードが違うとは言わない。</summary>
    private static bool IsArchiveUnreadable(Exception ex)
        => ex is UnauthorizedAccessException || ex.GetType() == typeof(IOException);

    /// <summary>
    /// パスワードを渡して暗号化された中身を読んだときの失敗のうち、パスワードの間違いか書庫の壊れによるもの (#365)。
    /// </summary>
    /// <remarks>
    /// 違うパスワードで復号した中身を伸長すると、SharpCompress の独自の例外のほか、範囲外や暗号の例外
    /// (<see cref="SharpCompress.Common.CryptographicException"/>、<see cref="System.Security.Cryptography.CryptographicException"/>)
    /// も出る。どれも同じに扱う。書庫を読めない、中断、メモリー不足、対応していない方式、上限で断ったものは入れない。
    /// RAR で、パスワードが違うと言い切れたもの (<see cref="WrongPasswordException"/>) と、復号できない形 (<see cref="UnsupportedRarException"/>) も入れない。
    /// </remarks>
    public static bool IsWrongOrDamaged(Exception ex)
        => ex is not (OperationCanceledException or OutOfMemoryException or UnauthorizedAccessException
               or NotSupportedException or ArchiveTooLargeException or WrongPasswordOrDamagedException
               or WrongPasswordException or UnsupportedRarException)
           && ex.GetType() != typeof(IOException);

    /// <summary>
    /// 暗号化された中身を読む流れを開く。パスワードの間違いか壊れで失敗したら <see cref="WrongPasswordOrDamagedException"/> にそろえる (#365)。
    /// 7z と RAR で使う。
    /// </summary>
    /// <param name="open">中身を開くもの。</param>
    /// <param name="rar4UnsupportedPassword">
    /// RAR4 の項目を、SharpCompress が正しく扱えないパスワード (ASCII 以外の文字を含むものか、29 文字以上のもの) で読むか。失敗をすべて
    /// <see cref="WrongPasswordOrDamagedException.Rar4UnsupportedPassword"/> の付いたものにする (#365、#547)。
    /// </param>
    public static Stream OpenWatched(Func<Stream> open, bool rar4UnsupportedPassword = false)
    {
        try
        {
            return new WatchedStream(open(), rar4UnsupportedPassword);
        }
        catch (Exception ex) when (IsWrongOrDamaged(ex) || ex is WrongPasswordOrDamagedException)
        {
            throw Relabel(ex, rar4UnsupportedPassword);
        }
    }

    /// <summary>失敗を <see cref="WrongPasswordOrDamagedException"/> にそろえる。既にそうなっていれば、RAR4 の印だけを足す。</summary>
    private static WrongPasswordOrDamagedException Relabel(Exception ex, bool rar4UnsupportedPassword)
        => ex is WrongPasswordOrDamagedException wrong
            ? wrong.Rar4UnsupportedPassword || !rar4UnsupportedPassword
                ? wrong
                : new WrongPasswordOrDamagedException(wrong.InnerException ?? wrong, rar4UnsupportedPassword: true)
            : new WrongPasswordOrDamagedException(ex, rar4UnsupportedPassword);

    /// <summary>読んでいる途中と閉じるときの失敗を、<see cref="WrongPasswordOrDamagedException"/> にそろえる流れ。</summary>
    private sealed class WatchedStream(Stream inner, bool rar4UnsupportedPassword) : Stream
    {
        private bool _failed;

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
            catch (Exception ex) when (IsWrongOrDamaged(ex) || ex is WrongPasswordOrDamagedException)
            {
                _failed = true;
                throw Relabel(ex, rar4UnsupportedPassword);
            }
        }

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
                try
                {
                    inner.Dispose();
                }
                catch (Exception ex) when (IsWrongOrDamaged(ex) || ex is WrongPasswordOrDamagedException)
                {
                    // 読む途中で失敗していれば、その例外を上書きしない
                    if (!_failed)
                    {
                        throw Relabel(ex, rar4UnsupportedPassword);
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// パスワードを渡して暗号化された中身を読めなかった (#365)。パスワードの間違いと書庫の壊れを見分けられないとき (7z と RAR) に使う。
/// </summary>
/// <remarks>文は固定にする。パスワードも元の例外の文も入れない。</remarks>
/// <param name="inner">元の例外。</param>
/// <param name="rar4UnsupportedPassword">
/// RAR4 の項目を、SharpCompress が正しく扱えないパスワード (ASCII 以外の文字を含むものか、29 文字以上のもの) で読んだか (#365、#547)。
/// 正しいパスワードでも合わないので、理由の文を変える。
/// </param>
internal sealed class WrongPasswordOrDamagedException(Exception inner, bool rar4UnsupportedPassword = false)
    : IOException("The password is not correct, or the archive is damaged.", inner)
{
    /// <summary>RAR4 の項目を、SharpCompress が正しく扱えないパスワードで読んだか (#365、#547)。</summary>
    public bool Rar4UnsupportedPassword => rar4UnsupportedPassword;
}
