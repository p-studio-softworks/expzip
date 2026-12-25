using System.IO;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ハッシュ値の流れ (#259、#265、#283、#363、#438)。計算するファイルを集め、失敗の理由を決め、
/// 照らし合わせとコピーの文を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。中身を読みながら渡すのは <see cref="HashReading"/>、1 個ずつ計算するのは <see cref="HashComputation"/>。
/// 一覧、色と印、選択、クリップボード、中断のきっかけは画面が受け持つ。
/// </remarks>
internal static class HashFlow
{
    /// <summary>選んだフォルダーとファイルから、計算するファイルを集める。フォルダーなら中のファイルすべて。</summary>
    /// <param name="selected">選んだ行。ファイルなら <c>Entry</c>、フォルダーなら <c>Folder</c> を持つ。</param>
    /// <returns>選んだ順に並べ、重なりを除いたもの。</returns>
    public static List<ArchiveEntry> Collect(IEnumerable<(ArchiveEntry? Entry, ArchiveFolder? Folder)> selected)
    {
        var entries = new List<ArchiveEntry>();
        foreach (var (entry, folder) in selected)
        {
            if (entry is not null)
            {
                entries.Add(entry);
            }
            else if (folder is not null)
            {
                AddEntriesRecursively(folder, entries);
            }
        }

        // 検索の結果 (#215) では、フォルダーとその中のファイルを一緒に選べる
        return entries.Distinct().ToList();
    }

    private static void AddEntriesRecursively(ArchiveFolder folder, List<ArchiveEntry> entries)
    {
        entries.AddRange(folder.Files);

        foreach (var child in folder.Folders)
        {
            AddEntriesRecursively(child, entries);
        }
    }

    /// <summary>読めなかったことによる失敗か。読み方ごとに投げる例外が違う。</summary>
    public static bool IsReadFailure(Exception ex)
        => ArchiveContentReader.IsReadFailure(ex) || CancellableCopy.IsLibraryFailure(ex)
            || ex is UnauthorizedAccessException
                or ICSharpCode.SharpZipLib.SharpZipBaseException or SharpCompress.Common.SharpCompressException
                or OutOfMemoryException;

    /// <summary>読み取り失敗の理由を日本語の案内へ揃える (#363)。ライブラリの英語の文を画面へ出さない。</summary>
    /// <remarks>
    /// パスワードを渡した 7z と RAR の失敗は <see cref="WrongPasswordOrDamagedException"/> で来て、<see cref="Strings.Reason"/> が
    /// 「パスワードが違うか、書庫が壊れています」と言う (#365)。RAR5 で確かめの値が合わないものは <see cref="WrongPasswordException"/> で来る。
    /// 暗号の例外のまま来るのは、パスワードを渡さずに読んだときだけ。
    /// </remarks>
    public static string Explain(Exception ex) => ex switch
    {
        System.Security.Cryptography.CryptographicException or SharpCompress.Common.CryptographicException
            => Strings.PasswordNotSupported,
        ICSharpCode.SharpZipLib.SharpZipBaseException
            => Strings.Reason(new DamagedDataException(ex)),
        _ when CancellableCopy.IsLibraryFailure(ex)
            => Strings.Reason(new DamagedDataException(ex)),
        _ => Strings.Reason(ex),
    };

    /// <summary>1 個の結果を、一覧に出す行にする。計算できたら種類ごとに 1 行、読めなければ理由を 1 行。</summary>
    public static IReadOnlyList<HashRow> Rows(HashResult result)
    {
        if (result.Hashes is { } hashes)
        {
            return FileHashes.Kinds
                .Select(kind => new HashRow(result.Target.Name, Strings.HashKindName(kind), hashes.Values[kind]))
                .ToList();
        }

        return [new HashRow(result.Target.Name, "-", Strings.HashReadFailed(result.Failure!))];
    }

    /// <summary>照らし合わせる欄の値と一致するものを探す。</summary>
    /// <param name="text">照らし合わせる欄の文字。</param>
    /// <param name="done">計算できたもの。計算した順。</param>
    /// <param name="running">まだ計算中か。</param>
    public static HashMatch Match(string text, IEnumerable<(HashTarget Target, FileHashes Hashes)> done, bool running)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new HashMatch(HashMatchState.Empty, string.Empty);
        }

        if (FileHashes.Normalize(text) is not { } value)
        {
            return new HashMatch(HashMatchState.NotHex, Strings.HashNotHex);
        }

        foreach (var (target, hashes) in done)
        {
            if (hashes.Match(value) is not { } kind)
            {
                continue;
            }

            var name = Strings.HashKindName(kind);
            return new HashMatch(HashMatchState.Matched, Strings.HashMatched(target.Name, name), target, name);
        }

        return running
            ? new HashMatch(HashMatchState.NoMatchYet, Strings.HashNoMatchYet)
            : new HashMatch(HashMatchState.NoMatch, Strings.HashNoMatch);
    }

    /// <summary>
    /// 選んだ行から写す文を作る。1 行なら値だけ、何行もなら「種類 値 名前」を 1 行ずつ。
    /// </summary>
    /// <remarks>1 行のときに値だけにするのは、そのまま検索欄や照らし合わせに貼れるようにするため。</remarks>
    /// <param name="rows">選んだ行。一覧の順。1 行以上。</param>
    public static string CopyText(IReadOnlyList<HashRow> rows)
        => rows.Count == 1
            ? rows[0].Value
            : string.Join(Environment.NewLine, rows.Select(static r => $"{r.Kind}  {r.Value}  {r.Name}"));
}

/// <summary>
/// 選んだファイルの中身を、書庫を読みながら 1 個ずつ渡す (#265)。読み方は書庫検査と同じ (<see cref="ArchiveContentReader"/>)。
/// </summary>
/// <remarks>
/// 暗号化された項目を読めなかったら覚えておき、終わったあとで覚えたパスワードを忘れる (#438)。
/// 読み終えたときに大きさと CRC を照らし合わせる。壊れた書庫や違うパスワードで途中までのハッシュ値が出ないようにする (#363、#438)。
/// </remarks>
internal sealed class HashReading
{
    private readonly string _archivePath;
    private readonly ArchiveContents _contents;
    private readonly string? _password;
    private readonly HashSet<string> _wanted;

    /// <param name="archivePath">書庫ファイル。</param>
    /// <param name="contents">開いたときに読んだ一覧。</param>
    /// <param name="password">パスワード。要らなければ <see langword="null"/>。</param>
    /// <param name="entries">計算するファイル (<see cref="HashFlow.Collect"/> で集めたもの)。</param>
    public HashReading(string archivePath, ArchiveContents contents, string? password, IReadOnlyList<ArchiveEntry> entries)
    {
        _archivePath = archivePath;
        _contents = contents;
        _password = password;
        Targets = entries.Select(static entry => new HashTarget(entry.FullPath, entry.Length)).ToList();
        _wanted = Targets.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>計算するファイル。数と大きさを進み具合に使う。</summary>
    public IReadOnlyList<HashTarget> Targets { get; }

    /// <summary>暗号化された項目を読めなかったか (#438)。</summary>
    public bool PasswordMismatch { get; private set; }

    /// <summary>中身を 1 個ずつ渡す。<see cref="HashSource"/> として渡す。</summary>
    public void Visit(Action<HashTarget, Func<Stream>> visit, CancellationToken token)
    {
        try
        {
            ArchiveContentReader.Visit(_archivePath, _contents, _password, item =>
            {
                if (!_wanted.Contains(item.Name))
                {
                    return;
                }

                visit(new HashTarget(item.Name, item.Size), item.Locked
                    ? static () => throw new IOException(Strings.MarkEncrypted)
                    : () => new MismatchWatch(Open(item, token), item.Encrypted, () => PasswordMismatch = true));
            }, token);
        }
        catch (WrongPasswordOrDamagedException)
        {
            // パスワードを渡した 7z と RAR の塊を読み進められない (#365)。理由はハッシュ値のウィンドウが出す
            PasswordMismatch = true;
            throw;
        }
    }

    /// <summary>終わったら、暗号化された項目を読めなかったときは覚えたパスワードを忘れる (#438)。次の操作で尋ね直す。</summary>
    public void Finish(PasswordMemory passwords) => passwords.ForgetIf(PasswordMismatch, _archivePath);

    // 読み終えたときに大きさと CRC を照らし合わせる。壊れた書庫や違うパスワードで途中までのハッシュ値が出ないようにする (#363、#438)
    private Stream Open(ContentItem item, CancellationToken token)
    {
        try
        {
            return ArchiveContentReader.OpenChecked(item, token);
        }
        catch (Exception ex) when (item.Encrypted && ex is not OperationCanceledException)
        {
            PasswordMismatch = true;
            throw;
        }
    }

    /// <summary>暗号化された項目の読み取りの失敗を見張る流れ (#438)。失敗したら知らせて、そのまま投げ直す。</summary>
    private sealed class MismatchWatch(Stream inner, bool watch, Action failed) : Stream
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
            catch (Exception ex) when (watch && ex is not OperationCanceledException)
            {
                failed();
                throw;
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
                catch (Exception ex) when (watch && ex is not OperationCanceledException)
                {
                    failed();
                    throw;
                }
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// ハッシュ値を 1 個ずつ計算する (#259、#265、#283)。選んだファイルのあとに、書庫ファイルそのものを計算する。
/// </summary>
/// <remarks>
/// <para>
/// 1 個読めなくても、ほかは計算する。結果は 1 個ずつ <see cref="HashReports"/> で渡す。
/// </para>
/// <para>
/// 書庫ファイルの値は書庫を全部読まないと出ず、大きな書庫では時間がかかるので最後にする (#283)。
/// 裏で動かすこと、待つこと、見出しを出すことは画面が受け持つ。
/// </para>
/// </remarks>
internal sealed class HashComputation
{
    private readonly string _archivePath;
    private readonly HashSource? _source;

    private int _count;

    /// <param name="archivePath">書庫ファイル。名前を出し、ファイルそのものの値も計算する。</param>
    /// <param name="targets">書庫の中で計算するファイル。数と大きさを進み具合に使う。</param>
    /// <param name="source">
    /// 書庫の中で計算するファイルの中身を渡すもの。<see langword="null"/> なら書庫ファイルだけを計算する。
    /// </param>
    public HashComputation(string archivePath, IReadOnlyList<HashTarget> targets, HashSource? source)
    {
        _archivePath = archivePath;
        _source = source;
        ArchiveName = Path.GetFileName(archivePath);
        Archive = new HashTarget(Strings.HashArchiveFile(ArchiveName), FileStamp.Read(archivePath).Length);
        Targets = targets;
        Total = Math.Max(1, targets.Append(Archive).Sum(static t => Math.Max(0, t.Length)));
    }

    /// <summary>書庫ファイルの名前。</summary>
    public string ArchiveName { get; }

    /// <summary>書庫ファイルそのもの。選んだファイルと混ぜず、別の欄に出す (#283)。</summary>
    public HashTarget Archive { get; }

    /// <summary>書庫の中で計算するファイル。</summary>
    public IReadOnlyList<HashTarget> Targets { get; }

    /// <summary>読む量の合計。進み具合に使う。</summary>
    public long Total { get; }

    /// <summary>書庫の中で計算するファイルがあるか。</summary>
    public bool HasContents => _source is not null;

    /// <summary>書庫ファイルそのものか。</summary>
    public bool IsArchive(HashTarget target) => ReferenceEquals(target, Archive);

    /// <summary>読んだ量から、進み具合 (0 から 1) を出す。</summary>
    public double Fraction(long read) => Math.Min(1, (double)read / Total);

    /// <summary>計算中の見出し。</summary>
    /// <param name="done">計算し終えた、選んだファイルの数。</param>
    public string Computing(int done) => Strings.HashComputing(done, Targets.Count);

    /// <summary>
    /// 終わったときの見出し。数えるのは選んだファイルだけ。書庫ファイルまで数えると、選んだより多く計算したように見える。
    /// </summary>
    public string DoneHeadline() => Targets.Count > 0 ? Strings.HashDone(Targets.Count) : Strings.HashArchiveDone;

    /// <summary>始める。計算し終えた数を 0 にして知らせる。</summary>
    public void Start(HashReports reports)
    {
        _count = 0;
        reports.Started.Report(0);
    }

    /// <summary>書庫の中の選んだファイルを計算する。</summary>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public void ComputeContents(HashReports reports, CancellationToken token)
    {
        if (_source is not { } source)
        {
            return;
        }

        try
        {
            source((target, open) => Visit(target, open, reports, token), token);
        }
        catch (Exception ex) when (HashFlow.IsReadFailure(ex))
        {
            // 書庫そのものが途中から読めない (7z の塊の復号に失敗したなど)。どのファイルとは言えない
            reports.Finished.Report(new HashResult(new HashTarget(ArchiveName, 0), null, HashFlow.Explain(ex)));
        }
    }

    /// <summary>書庫ファイルそのものを計算する。ダウンロードした書庫を、配布元の値と照らし合わせる用途 (#283)。</summary>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public void ComputeArchive(HashReports reports, CancellationToken token)
        => Visit(Archive, () => new FileStream(_archivePath, FileMode.Open, FileAccess.Read, FileShare.Read), reports, token);

    private void Visit(HashTarget target, Func<Stream> open, HashReports reports, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        try
        {
            // Dispose 時に CRC と大きさの照合が走る流れ (#363、#438) があるため、閉じてから結果を出す
            FileHashes hashes;
            using (var stream = open())
            {
                hashes = FileHashes.Compute(stream, reports.Read.Report, token);
            }

            reports.Finished.Report(new HashResult(target, hashes, null));
        }
        catch (Exception ex) when (HashFlow.IsReadFailure(ex))
        {
            // 1 個読めなくても、ほかは計算する
            reports.Finished.Report(new HashResult(target, null, HashFlow.Explain(ex)));
        }

        if (!IsArchive(target))
        {
            reports.Started.Report(++_count);
        }
    }
}

/// <summary>ハッシュ値を計算するファイル (#259)。</summary>
/// <param name="Name">一覧に出す名前。書庫の中のパス、または書庫の名前。</param>
/// <param name="Length">大きさ。進み具合に使う。分からなければ 0。</param>
internal sealed record HashTarget(string Name, long Length);

/// <summary>
/// 計算するファイルの中身を、1 個ずつ渡す (#265)。渡す順は読み方に任せる (7z は書庫の順にしか読めない)。
/// </summary>
/// <param name="visit">
/// 1 個ごとに呼ぶ。2 番目は中身を読む流れを開く。流れは呼び出しの中で閉じる。
/// 読めないものは、開くと例外を投げる流れで渡す。
/// </param>
/// <param name="cancellationToken">中断用。</param>
internal delegate void HashSource(Action<HashTarget, Func<Stream>> visit, CancellationToken cancellationToken);

/// <summary>1 個の結果。</summary>
/// <param name="Target">計算したファイル。</param>
/// <param name="Hashes">ハッシュ値。読めなければ <see langword="null"/>。</param>
/// <param name="Failure">読めなかった理由。読めたら <see langword="null"/>。</param>
internal readonly record struct HashResult(HashTarget Target, FileHashes? Hashes, string? Failure);

/// <summary>計算の知らせ先。画面へ渡すときは <see cref="Progress{T}"/> を使う。</summary>
/// <param name="Read">読んだバイト数。</param>
/// <param name="Started">計算し終えた、選んだファイルの数。</param>
/// <param name="Finished">1 個の結果。</param>
internal sealed record HashReports(IProgress<long> Read, IProgress<int> Started, IProgress<HashResult> Finished);

/// <summary>ハッシュ値の一覧に出す 1 行 (#259)。</summary>
internal sealed class HashRow(string name, string kind, string value)
{
    public string Name { get; } = name;

    public string Kind { get; } = kind;

    public string Value { get; } = value;

    /// <summary>支援技術が読むこの行の名前 (#109)。</summary>
    public string RowName => Strings.HashRowName(Name, Kind, Value);
}

/// <summary>照らし合わせの結果の種類。</summary>
internal enum HashMatchState
{
    /// <summary>欄が空。何も出さない。</summary>
    Empty,

    /// <summary>16 進の値でない。</summary>
    NotHex,

    /// <summary>一致するものがある。</summary>
    Matched,

    /// <summary>一致するものがまだ無いが、計算中。</summary>
    NoMatchYet,

    /// <summary>計算し終えて、一致するものが無い。</summary>
    NoMatch,
}

/// <summary>照らし合わせの結果。</summary>
/// <param name="State">種類。画面はこれで色と印を決める。</param>
/// <param name="Message">出す文。</param>
/// <param name="Target">一致したファイル。一致しなければ <see langword="null"/>。</param>
/// <param name="KindName">一致した種類の名前 (一覧の「種類」の列と同じ文字)。一致しなければ <see langword="null"/>。</param>
internal sealed record HashMatch(HashMatchState State, string Message, HashTarget? Target = null, string? KindName = null);
