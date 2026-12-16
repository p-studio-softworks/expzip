using System.Text;
using Expzip.Archives;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;

namespace Expzip.Tests;

/// <summary>
/// 追加で足すファイルを読めないとき (#450)。項目を書き始めたあとの失敗と、置き換える項目の失敗では、追加の全体を止めて
/// 元の書庫を残す。どちらでもない開く時点の失敗は、その 1 件だけの失敗にして続ける。
/// </summary>
/// <remarks>
/// 前は、パスワード付きの書庫で読む途中に失敗すると、途中で切れた項目が、それに合った CRC と認証の値を付けて入ったまま
/// 書庫が置き換わった。置き換えのときは、パスワードの有る無しによらず、古い項目を落としたまま置き換わった。
/// 読む途中の失敗は、足すファイルの一部の範囲を別のハンドルでロックして起こす (ReadFile が ERROR_LOCK_VIOLATION で失敗する)。
/// 圧縮するかを決めるために先頭の 64 KB を読むので、ロックはそれより後ろに置く。
/// </remarks>
[Collection(nameof(TraceCollection))]
public sealed class AddReadFailureTests
{
    /// <summary>追加の道。</summary>
    public enum Way
    {
        /// <summary>パスワード付きの書庫 (ZipEncryptedWriter)。</summary>
        Encrypted,

        /// <summary>パスワードの無い書庫の、並列の道 (ZipParallelWriter)。</summary>
        Parallel,

        /// <summary>パスワードの無い書庫の、SharpZipLib の道 (ZipArchiveWriter の後半)。</summary>
        Serial,
    }

    public static TheoryData<Way> Ways => [Way.Encrypted, Way.Parallel, Way.Serial];

    public static TheoryData<Way, bool> WaysAndReplace => new()
    {
        { Way.Encrypted, false },
        { Way.Encrypted, true },
        { Way.Parallel, true },
        { Way.Serial, false },
        { Way.Serial, true },
    };

    private const string Password = "one";

    private static string Archive(TraceLog log, Way way)
    {
        if (way != Way.Encrypted)
        {
            var path = TestArchives.Make(log, sharpZipLib: way == Way.Serial);
            if (way == Way.Serial)
            {
                // 並列の道が引き受けないことを先に確かめる。引き受けないときは何も書かずに戻る
                Assert.Null(ZipParallelWriter.TryAdd(
                    path, ZipArchiveWriter.BuildPlan([], ""), false, null, CancellationToken.None, archiveIsNew: false));
            }

            return path;
        }

        var encrypted = log.PathOf("enc.zip");
        using var output = new ZipOutputStream(File.Create(encrypted)) { Password = Password };
        foreach (var name in new[] { "a.txt", "b.txt" })
        {
            output.PutNextEntry(new ZipEntry(name) { AESKeySize = 256 });
            output.Write(Encoding.UTF8.GetBytes(name));
            output.CloseEntry();
        }

        return encrypted;
    }

    private static AddResult Add(Way way, string archive, IReadOnlyList<string> sources, bool replace)
        => way == Way.Encrypted
            ? ZipEncryptedWriter.Add(archive, sources, "", replace, Password, null, CancellationToken.None)
            : ZipArchiveWriter.Add(archive, sources, "", replace, null, CancellationToken.None);

    private static List<string> Names(Way way, string archive)
    {
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = way == Way.Encrypted ? Password : null };
        return [.. zip.Cast<ZipEntry>().Select(static e => e.Name)];
    }

    /// <summary>足すファイルを置くフォルダー。書庫と別のフォルダーにして、作業用のファイルの残りを数えやすくする。</summary>
    private static string Source(TraceLog log, string name, int size)
    {
        var folder = Directory.CreateDirectory(log.PathOf("src")).FullName;
        var path = Path.Combine(folder, name);
        var data = new byte[size];
        new Random(450).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary><paramref name="from"/> から後ろを、別のハンドルでロックする。読む途中で失敗させる。</summary>
    private static FileStream LockTail(string path, long from)
    {
        var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        holder.Lock(from, holder.Length - from);
        return holder;
    }

    /// <summary>ほかのプログラムが共有を許さずに開いている形にする。開く時点で失敗させる。</summary>
    private static FileStream Busy(string path)
        => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <summary>追加が止まり、書庫がバイト単位で元のままで、作業用のファイルも残らないことを確かめる。</summary>
    private static AddSourceReadException Refused(string archive, Action add)
    {
        var folder = Path.GetDirectoryName(archive)!;
        var before = File.ReadAllBytes(archive);
        var files = Directory.GetFiles(folder).Order().ToList();

        var ex = Assert.Throws<AddSourceReadException>(add);

        Assert.Equal(before, File.ReadAllBytes(archive));
        Assert.Equal(files, Directory.GetFiles(folder).Order().ToList());
        return ex;
    }

    // ------------------------------------------------------------------ 読む途中の失敗

    [Theory]
    [MemberData(nameof(WaysAndReplace))]
    public void 読む途中で失敗したら全体を止めて元の書庫を残す(Way way, bool replace)
    {
        // 直す前は、パスワード付きなら途中で切れた項目が入り、並列の道の置き換えなら古い a.txt を失った
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, replace ? "a.txt" : "new.txt", 300_000);

        using var holder = LockTail(source, 200_000);
        var ex = Refused(archive, () => Add(way, archive, [source], replace));

        Assert.Equal(source, ex.SourcePath);

        // どのファイルかを理由に出す。パスワードとは関係ないので、パスワードを忘れさせる型ではない
        var reason = Strings.Reason(ex);
        Assert.Contains(source, reason);
        Assert.DoesNotContain("A file to add", reason);
    }

    [Fact]
    public void 並列の道で置き換えでなければ読む途中の失敗はその1件だけにする()
    {
        // 読み切ってから書くので、途中で切れた項目は入らない
        using var log = new TraceLog();
        var archive = Archive(log, Way.Parallel);
        var source = Source(log, "new.txt", 300_000);
        var other = Source(log, "other.txt", 1_000);

        AddResult result;
        using (LockTail(source, 200_000))
        {
            result = Add(Way.Parallel, archive, [source, other], replace: false);
        }

        Assert.Equal(1, result.Added);
        Assert.Equal(source, Assert.Single(result.Failed).Item1);
        Assert.Equal(["a.txt", "b.txt", "other.txt"], Names(Way.Parallel, archive));
    }

    [Fact]
    public void 並列の道で大きな格納のファイルを読む途中で失敗したら全体を止める()
    {
        // 16 MB を超える圧縮しないファイルは、写しを作らずに書き込みながら読む
        using var log = new TraceLog();
        var archive = Archive(log, Way.Parallel);
        var source = Source(log, "big.bin", 17 * 1024 * 1024);

        // 1 個ずつ書く道へ回っても止まるので、並列の道を直接呼んで、並列の道で止まることを確かめる
        using var holder = LockTail(source, 8 * 1024 * 1024);
        var ex = Refused(archive, () => ZipParallelWriter.TryAdd(
            archive, ZipArchiveWriter.BuildPlan([source], ""), false, null, CancellationToken.None, archiveIsNew: false));

        Assert.Equal(source, ex.SourcePath);
    }

    // ------------------------------------------------------------------ 開く時点の失敗

    [Theory]
    [MemberData(nameof(Ways))]
    public void 置き換えるファイルを開けなければ全体を止めて古い項目を残す(Way way)
    {
        // 直す前は、どの道でも古い a.txt を落としたまま書庫が置き換わった
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, "a.txt", 1_000);
        var other = Source(log, "other.txt", 1_000);

        using var holder = Busy(source);
        var ex = Refused(archive, () => Add(way, archive, [source, other], replace: true));

        Assert.Equal(source, ex.SourcePath);

        // 開く時点の理由には既にパスが入っているので、パスを 2 回出さない
        var reason = Strings.Reason(ex);
        Assert.Equal(reason.IndexOf(source, StringComparison.OrdinalIgnoreCase), reason.LastIndexOf(source, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void 置き換えでなければ開けないファイルはその1件だけにする(Way way)
    {
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, "new.txt", 1_000);
        var other = Source(log, "other.txt", 1_000);

        AddResult result;
        using (Busy(source))
        {
            result = Add(way, archive, [source, other], replace: false);
        }

        Assert.Equal(1, result.Added);
        var (name, reason) = Assert.Single(result.Failed);
        Assert.Equal(source, name);

        // 英語の例外の文のまま出さない (前は並列の道で出ていた)
        Assert.DoesNotContain("The process cannot access", reason);
        Assert.Equal(["a.txt", "b.txt", "other.txt"], Names(way, archive).Where(static n => n != "odd.bin"));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void 置き換えで読めればこれまでどおり置き換える(Way way)
    {
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, "a.txt", 1_000);

        var result = Add(way, archive, [source], replace: true);

        Assert.Equal(1, result.Replaced);
        Assert.Empty(result.Failed);
        Assert.Equal(1, Names(way, archive).Count(static n => n == "a.txt"));
    }

    // ------------------------------------------------------------------ 読込中のファイル切り詰めと伸長 (#454)

    [Theory]
    [MemberData(nameof(WaysAndReplace))]
    public void 読込中にファイルが短くなったら全体を止めて元の書庫を残す(Way way, bool replace)
    {
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, replace ? "a.txt" : "new.txt", 300_000);
        var truncated = false;

        using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        AddSourceStream.OnReadForTest = (path, _) =>
        {
            if (!truncated && string.Equals(path, source, StringComparison.OrdinalIgnoreCase))
            {
                truncated = true;
                writer.SetLength(10_000);
            }
        };

        try
        {
            var ex = Refused(archive, () => Add(way, archive, [source], replace));
            Assert.Equal(source, ex.SourcePath);
            Assert.IsType<FileShrunkWhileReadingException>(ex.InnerException);

            var reason = Strings.Reason(ex);
            Assert.Contains(source, reason);
            Assert.Contains("短くなりました", reason);
            Assert.DoesNotContain("shorter", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AddSourceStream.OnReadForTest = null;
        }
    }

    [Fact]
    public void 並列の道で置き換えでなければ読込中の切り詰めはその1件だけにする()
    {
        using var log = new TraceLog();
        var archive = Archive(log, Way.Parallel);
        var source = Source(log, "new.txt", 300_000);
        var other = Source(log, "other.txt", 1_000);
        var truncated = false;

        using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        AddSourceStream.OnReadForTest = (path, _) =>
        {
            if (!truncated && string.Equals(path, source, StringComparison.OrdinalIgnoreCase))
            {
                truncated = true;
                writer.SetLength(10_000);
            }
        };

        AddResult result;
        try
        {
            result = Add(Way.Parallel, archive, [source, other], replace: false);
        }
        finally
        {
            AddSourceStream.OnReadForTest = null;
        }

        Assert.Equal(1, result.Added);
        var (name, reason) = Assert.Single(result.Failed);
        Assert.Equal(source, name);
        Assert.Contains("短くなりました", reason);
        Assert.DoesNotContain(source, reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["a.txt", "b.txt", "other.txt"], Names(Way.Parallel, archive));
    }

    [Fact]
    public void 並列の道で大きな格納のファイルが読込中に短くなったら全体を止める()
    {
        // 16 MB を超える圧縮しないファイルは項目を書き始めてから読むため、新規追加でも全体を止める
        using var log = new TraceLog();
        var archive = Archive(log, Way.Parallel);
        var source = Source(log, "big.bin", 17 * 1024 * 1024);
        var truncated = false;

        using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        AddSourceStream.OnReadForTest = (path, _) =>
        {
            if (!truncated && string.Equals(path, source, StringComparison.OrdinalIgnoreCase))
            {
                truncated = true;
                writer.SetLength(100_000);
            }
        };

        try
        {
            var ex = Refused(archive, () => ZipParallelWriter.TryAdd(
                archive, ZipArchiveWriter.BuildPlan([source], ""), false, null, CancellationToken.None, archiveIsNew: false));
            Assert.Equal(source, ex.SourcePath);
            Assert.IsType<FileShrunkWhileReadingException>(ex.InnerException);
        }
        finally
        {
            AddSourceStream.OnReadForTest = null;
        }
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void 読込中にファイルが大きくなったときは止めずに追加できる(Way way)
    {
        using var log = new TraceLog();
        var archive = Archive(log, way);
        var source = Source(log, "growing.log", 200_000);
        var appended = false;

        using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        AddSourceStream.OnReadForTest = (path, _) =>
        {
            if (!appended && string.Equals(path, source, StringComparison.OrdinalIgnoreCase))
            {
                appended = true;
                writer.Seek(0, SeekOrigin.End);
                writer.Write(Encoding.UTF8.GetBytes(new string('G', 50_000)));
                writer.Flush();
            }
        };

        AddResult result;
        try
        {
            result = Add(way, archive, [source], replace: false);
        }
        finally
        {
            AddSourceStream.OnReadForTest = null;
        }

        Assert.True(appended);
        Assert.Equal(1, result.Added);
        Assert.Empty(result.Failed);
        Assert.Contains("growing.log", Names(way, archive));
    }

    [Fact]
    public void AddSourceStreamは0バイトを許しLengthとPositionの失敗も包む()
    {
        using var empty = new AddSourceStream(new MemoryStream([]), "empty.txt", CancellationToken.None);
        Assert.Equal(0, empty.Read(new byte[16], 0, 16));
        Assert.Equal(0, empty.Read(new byte[16].AsSpan()));

        // Length / Position の失敗も AddSourceReadException に包む
        using var broken = new AddSourceStream(new FailingMetaStream(), "meta.txt", CancellationToken.None);
        Assert.Throws<AddSourceReadException>(() => _ = broken.Length);
        Assert.Throws<AddSourceReadException>(() => _ = broken.Position);
    }

    private sealed class FailingMetaStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new IOException("length failed");
        public override long Position
        {
            get => throw new IOException("position failed");
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
