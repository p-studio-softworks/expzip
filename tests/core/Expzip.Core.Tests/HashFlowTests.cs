using System.Security.Cryptography;
using System.Text;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;

namespace Expzip.Tests;

/// <summary>
/// ハッシュ値の流れ (<see cref="HashFlow"/>、<see cref="HashReading"/>、<see cref="HashComputation"/>)。
/// 計算するファイルの集め方、1 個ずつ計算する繰り返し、失敗の理由、照らし合わせとコピーの文。
/// </summary>
public sealed class HashFlowTests : IDisposable
{
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipHashFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 集める (Collect) ----

    [Fact]
    public void フォルダーを選んだら中のファイルをすべて集める()
    {
        var contents = Open(MakeZip(("docs/a.txt", "A"), ("docs/sub/b.txt", "B"), ("c.txt", "C")));
        var docs = contents.Root.Folders.Single(f => f.Name == "docs");

        var entries = HashFlow.Collect([(null, docs)]);

        Assert.Equal(["docs/a.txt", "docs/sub/b.txt"], entries.Select(static e => e.FullPath));
    }

    [Fact]
    public void フォルダーとその中のファイルを一緒に選んでも重ねない()
    {
        // 検索の結果 (#215) では一緒に選べる
        var contents = Open(MakeZip(("docs/a.txt", "A"), ("docs/b.txt", "B")));
        var docs = contents.Root.Folders.Single(f => f.Name == "docs");
        var b = docs.Files.Single(f => f.Name == "b.txt");

        var entries = HashFlow.Collect([(b, null), (null, docs)]);

        Assert.Equal(["docs/b.txt", "docs/a.txt"], entries.Select(static e => e.FullPath));
    }

    [Fact]
    public void 何も選んでいなければ空()
    {
        Assert.Empty(HashFlow.Collect([]));
    }

    // ---- 失敗の見分けと理由 (IsReadFailure、Explain) ----

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public void 読めなかったことによる失敗を見分ける(Exception ex)
    {
        Assert.True(HashFlow.IsReadFailure(ex));
    }

    public static TheoryData<Exception> ReadFailures() =>
    [
        new IOException("x"),
        new InvalidDataException("x"),
        new UnauthorizedAccessException("x"),
        new OutOfMemoryException("x"),
        new ZipException("x"),
        new CryptographicException("x"),
        new InvalidOperationException("x"),
    ];

    [Fact]
    public void 中断は読めなかったことにしない()
    {
        Assert.False(HashFlow.IsReadFailure(new OperationCanceledException()));
    }

    [Fact]
    public void パスワードを渡さずに読んだ暗号の失敗はパスワードに対応していないと言う()
    {
        Assert.Equal(Strings.PasswordNotSupported, HashFlow.Explain(new CryptographicException("x")));
    }

    [Fact]
    public void ライブラリの英語の文は出さず壊れていると言う()
    {
        var damaged = Strings.Reason(new DamagedDataException(new InvalidDataException()));

        Assert.Equal(damaged, HashFlow.Explain(new ZipException("Bad header")));
        Assert.Equal(damaged, HashFlow.Explain(new InvalidOperationException("Library said something")));
    }

    [Fact]
    public void ほかの失敗はいつもの理由にする()
    {
        var ex = new IOException("x");

        Assert.Equal(Strings.Reason(ex), HashFlow.Explain(ex));
    }

    // ---- 一覧の行 (Rows) ----

    [Fact]
    public void 計算できたら種類ごとに1行ずつ出す()
    {
        var hashes = Hashes("abc");
        var target = new HashTarget("a.txt", 3);

        var rows = HashFlow.Rows(new HashResult(target, hashes, null));

        Assert.Equal(
            FileHashes.Kinds.Select(Strings.HashKindName),
            rows.Select(static r => r.Kind));
        Assert.All(rows, r => Assert.Equal("a.txt", r.Name));
        Assert.Equal(FileHashes.Kinds.Select(k => hashes.Values[k]), rows.Select(static r => r.Value));
    }

    [Fact]
    public void 読めなければ理由を1行出す()
    {
        var row = Assert.Single(HashFlow.Rows(new HashResult(new HashTarget("a.txt", 3), null, "読めない")));

        Assert.Equal("a.txt", row.Name);
        Assert.Equal("-", row.Kind);
        Assert.Equal(Strings.HashReadFailed("読めない"), row.Value);
    }

    // ---- 照らし合わせ (Match) ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void 空なら何も出さない(string text)
    {
        var match = HashFlow.Match(text, [], running: false);

        Assert.Equal(HashMatchState.Empty, match.State);
        Assert.Equal(string.Empty, match.Message);
    }

    [Fact]
    public void 値が16進でなければそう言う()
    {
        var match = HashFlow.Match("xyz", [], running: false);

        Assert.Equal(HashMatchState.NotHex, match.State);
        Assert.Equal(Strings.HashNotHex, match.Message);
    }

    [Fact]
    public void 一致したら名前と種類を言う()
    {
        var a = (new HashTarget("a.txt", 3), Hashes("abc"));
        var b = (new HashTarget("b.txt", 3), Hashes("def"));

        var match = HashFlow.Match(b.Item2.Values[HashKind.Md5].ToUpperInvariant(), [a, b], running: false);

        Assert.Equal(HashMatchState.Matched, match.State);
        Assert.Same(b.Item1, match.Target);
        Assert.Equal(Strings.HashKindName(HashKind.Md5), match.KindName);
        Assert.Equal(Strings.HashMatched("b.txt", Strings.HashKindName(HashKind.Md5)), match.Message);
    }

    [Fact]
    public void 同じ値が何個もあれば先に計算したほうにする()
    {
        var a = (new HashTarget("a.txt", 3), Hashes("abc"));
        var b = (new HashTarget("b.txt", 3), Hashes("abc"));

        var match = HashFlow.Match(a.Item2.Values[HashKind.Sha256], [a, b], running: false);

        Assert.Same(a.Item1, match.Target);
    }

    [Fact]
    public void 計算中で一致するものが無ければまだと言う()
    {
        var match = HashFlow.Match("00112233", [(new HashTarget("a.txt", 3), Hashes("abc"))], running: true);

        Assert.Equal(HashMatchState.NoMatchYet, match.State);
        Assert.Equal(Strings.HashNoMatchYet, match.Message);
        Assert.Null(match.Target);
    }

    [Fact]
    public void 計算し終えて一致するものが無ければそう言う()
    {
        var match = HashFlow.Match("00112233", [(new HashTarget("a.txt", 3), Hashes("abc"))], running: false);

        Assert.Equal(HashMatchState.NoMatch, match.State);
        Assert.Equal(Strings.HashNoMatch, match.Message);
    }

    // ---- コピーする文 (CopyText) ----

    [Fact]
    public void 写す行が1行なら値だけを写す()
    {
        Assert.Equal("ABCDEF", HashFlow.CopyText([new HashRow("a.txt", "SHA-256", "ABCDEF")]));
    }

    [Fact]
    public void 何行もなら種類と値と名前を1行ずつ写す()
    {
        var text = HashFlow.CopyText(
        [
            new HashRow("a.txt", "SHA-256", "abc"),
            new HashRow("b.txt", "MD5", "def"),
        ]);

        Assert.Equal("SHA-256  abc  a.txt" + Environment.NewLine + "MD5  def  b.txt", text);
    }

    // ---- 1 個ずつ計算する (HashComputation) ----

    [Fact]
    public void 選んだファイルのあとで書庫ファイルそのものを計算する()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var b = new HashTarget("b.txt", 1);
        var computation = new HashComputation(archive, [a, b], (visit, _) =>
        {
            visit(a, () => Stream("A"));
            visit(b, () => Stream("B"));
        });
        var reports = new Recorder();

        RunAll(computation, reports);

        Assert.Equal(["a.txt", "b.txt", Strings.HashArchiveFile("x.zip")], reports.Finished.Select(static r => r.Target.Name));
        Assert.True(computation.IsArchive(reports.Finished[2].Target));
        Assert.Equal(Hashes("ARCHIVE").Values, reports.Finished[2].Hashes!.Values);
        Assert.Equal(Hashes("A").Values, reports.Finished[0].Hashes!.Values);
    }

    [Fact]
    public void 数えるのは選んだファイルだけ()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var computation = new HashComputation(archive, [a], (visit, _) => visit(a, () => Stream("A")));
        var reports = new Recorder();

        RunAll(computation, reports);

        Assert.Equal([0, 1], reports.Started);
        Assert.Equal(Strings.HashDone(1), computation.DoneHeadline());
        Assert.Equal(Strings.HashComputing(1, 1), computation.Computing(1));
    }

    [Fact]
    public void 選んだものが無ければ書庫ファイルだけを計算する()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var computation = new HashComputation(archive, [], null);
        var reports = new Recorder();

        Assert.False(computation.HasContents);
        RunAll(computation, reports);

        var result = Assert.Single(reports.Finished);
        Assert.True(computation.IsArchive(result.Target));
        Assert.Equal([0], reports.Started);
        Assert.Equal(Strings.HashArchiveDone, computation.DoneHeadline());
    }

    [Fact]
    public void 読めないものが1個あってもほかは計算する()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var b = new HashTarget("b.txt", 1);
        var computation = new HashComputation(archive, [a, b], (visit, _) =>
        {
            visit(a, static () => throw new IOException(Strings.MarkEncrypted));
            visit(b, () => Stream("B"));
        });
        var reports = new Recorder();

        RunAll(computation, reports);

        Assert.Null(reports.Finished[0].Hashes);
        Assert.Equal(Strings.Reason(new IOException(Strings.MarkEncrypted)), reports.Finished[0].Failure);
        Assert.NotNull(reports.Finished[1].Hashes);
        Assert.Equal([0, 1, 2], reports.Started);
    }

    [Fact]
    public void 流れを閉じたときの照合で失敗したら値を出さない()
    {
        // Dispose で CRC と大きさを照らし合わせる流れ (#363、#438)
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var computation = new HashComputation(archive, [a], (visit, _) =>
            visit(a, () => new FailOnDispose(Encoding.UTF8.GetBytes("A"))));
        var reports = new Recorder();

        RunAll(computation, reports);

        Assert.Null(reports.Finished[0].Hashes);
        Assert.Equal(Strings.Reason(new DamagedDataException(new InvalidDataException())), reports.Finished[0].Failure);
    }

    [Fact]
    public void 書庫そのものが途中から読めなければ書庫の名前で理由を出す()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var computation = new HashComputation(archive, [a], static (_, _) => throw new InvalidDataException("x"));
        var reports = new Recorder();

        RunAll(computation, reports);

        Assert.Equal("x.zip", reports.Finished[0].Target.Name);
        Assert.Equal(0, reports.Finished[0].Target.Length);
        Assert.False(computation.IsArchive(reports.Finished[0].Target));
        Assert.Equal(Strings.Reason(new InvalidDataException("x")), reports.Finished[0].Failure);
        Assert.True(computation.IsArchive(reports.Finished[1].Target));
    }

    [Fact]
    public void 中断したら止める()
    {
        var archive = MakeFile("x.zip", "ARCHIVE");
        var a = new HashTarget("a.txt", 1);
        var computation = new HashComputation(archive, [a], (visit, _) => visit(a, () => Stream("A")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => computation.ComputeContents(new Recorder().Reports, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => computation.ComputeArchive(new Recorder().Reports, cancellation.Token));
    }

    [Fact]
    public void 進み具合は選んだファイルと書庫ファイルの大きさの合計で割る()
    {
        var archive = MakeFile("x.zip", "0123456789");
        var computation = new HashComputation(archive, [new HashTarget("a.txt", 30), new HashTarget("b.txt", -1)], null);

        Assert.Equal(40, computation.Total);
        Assert.Equal(0.5, computation.Fraction(20));
        Assert.Equal(1, computation.Fraction(100));
        Assert.Equal(Strings.HashArchiveFile("x.zip"), computation.Archive.Name);
        Assert.Equal("x.zip", computation.ArchiveName);
    }

    [Fact]
    public void 何も読めない大きさでも0で割らない()
    {
        var computation = new HashComputation(Path.Combine(_work.FullName, "none.zip"), [], null);

        Assert.Equal(1, computation.Total);
    }

    // ---- 読みながら渡す (HashReading) ----

    [Fact]
    public void 選んだファイルだけを渡す()
    {
        var path = MakeZip(("a.txt", "A"), ("b.txt", "B"));
        var contents = Open(path);
        var a = contents.Root.Files.Single(f => f.Name == "a.txt");
        var reading = new HashReading(path, contents, null, [a]);

        var visited = VisitAll(reading);

        Assert.Equal([new HashTarget("a.txt", 1)], reading.Targets);
        var (name, hashes, _) = Assert.Single(visited);
        Assert.Equal("a.txt", name);
        Assert.Equal(Hashes("A").Values, hashes!.Values);
        Assert.False(reading.PasswordMismatch);
    }

    [Fact]
    public void パスワードが違えば読めなかったことを覚えて終わったあとで忘れる()
    {
        // #438
        var path = MakeEncryptedZip();
        var contents = Open(path);
        var reading = new HashReading(path, contents, "Wrong", contents.Root.Files.ToList());
        var memory = new PasswordMemory();
        memory.Remember(path, "Wrong");

        var visited = VisitAll(reading);

        Assert.All(visited, v => Assert.NotNull(v.Error));
        Assert.True(reading.PasswordMismatch);
        reading.Finish(memory);
        Assert.Null(memory.Get(path));
    }

    [Fact]
    public void パスワードが合えば忘れない()
    {
        var path = MakeEncryptedZip();
        var contents = Open(path);
        var reading = new HashReading(path, contents, Password, contents.Root.Files.ToList());
        var memory = new PasswordMemory();
        memory.Remember(path, Password);

        var visited = VisitAll(reading);

        Assert.Equal(Hashes("secret").Values, Assert.Single(visited).Hashes!.Values);
        Assert.False(reading.PasswordMismatch);
        reading.Finish(memory);
        Assert.Equal(Password, memory.Get(path));
    }

    [Fact]
    public void パスワードが無ければ暗号化されていると言って読まず忘れることもしない()
    {
        var path = MakeEncryptedZip();
        var contents = Open(path);
        var reading = new HashReading(path, contents, null, contents.Root.Files.ToList());

        var visited = VisitAll(reading);

        var error = Assert.IsType<IOException>(Assert.Single(visited).Error);
        Assert.Equal(Strings.MarkEncrypted, error.Message);
        Assert.False(reading.PasswordMismatch);
    }

    // ---- テスト用のツール ----

    private static void RunAll(HashComputation computation, Recorder reports)
    {
        computation.Start(reports.Reports);
        if (computation.HasContents)
        {
            computation.ComputeContents(reports.Reports, CancellationToken.None);
        }

        computation.ComputeArchive(reports.Reports, CancellationToken.None);
    }

    /// <summary>計算する側と同じく、開いて読み、閉じてから結果を残す。</summary>
    private static List<(string Name, FileHashes? Hashes, Exception? Error)> VisitAll(HashReading reading)
    {
        var visited = new List<(string, FileHashes?, Exception?)>();
        reading.Visit((target, open) =>
        {
            try
            {
                FileHashes hashes;
                using (var stream = open())
                {
                    hashes = FileHashes.Compute(stream, null, CancellationToken.None);
                }

                visited.Add((target.Name, hashes, null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                visited.Add((target.Name, null, ex));
            }
        }, CancellationToken.None);
        return visited;
    }

    private static FileHashes Hashes(string text) => FileHashes.Compute(Stream(text), null, CancellationToken.None);

    private static MemoryStream Stream(string text) => new(Encoding.UTF8.GetBytes(text));

    private static ArchiveContents Open(string path) => ArchiveReader.Open(path, NameReading.Default, null, CancellationToken.None);

    private string MakeFile(string name, string text)
    {
        var path = Path.Combine(_work.FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string MakeZip(params (string Name, string Text)[] files)
    {
        var path = Path.Combine(_work.FullName, $"{Guid.NewGuid():N}.zip");
        using var output = new ZipOutputStream(File.Create(path));
        foreach (var (name, text) in files)
        {
            output.PutNextEntry(new ZipEntry(name) { DateTime = new DateTime(2026, 1, 1) });
            output.Write(Encoding.UTF8.GetBytes(text));
            output.CloseEntry();
        }

        return path;
    }

    /// <summary>ZipCrypto で暗号化した secret.txt だけの ZIP。</summary>
    private string MakeEncryptedZip()
    {
        var path = Path.Combine(_work.FullName, $"{Guid.NewGuid():N}.zip");
        using var output = new ZipOutputStream(File.Create(path)) { Password = Password };
        output.PutNextEntry(new ZipEntry("secret.txt") { DateTime = new DateTime(2026, 1, 1) });
        output.Write(Encoding.UTF8.GetBytes("secret"));
        output.CloseEntry();
        return path;
    }

    /// <summary>その場で知らせを残す。<see cref="Progress{T}"/> と違い、後回しにしない。</summary>
    private sealed class Recorder
    {
        public Recorder() => Reports = new HashReports(
            new Sink<long>(static _ => { }), new Sink<int>(Started.Add), new Sink<HashResult>(Finished.Add));

        public HashReports Reports { get; }

        public List<int> Started { get; } = [];

        public List<HashResult> Finished { get; } = [];
    }

    private sealed class Sink<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>読み終えて閉じるときに、照合が合わなかったと言う流れ。</summary>
    private sealed class FailOnDispose(byte[] bytes) : MemoryStream(bytes)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                throw new DamagedDataException(new InvalidDataException("CRC"));
            }
        }
    }
}
