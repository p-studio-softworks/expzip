using System.ComponentModel;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 書庫の書き換えがウイルス対策ソフトに止められたとき (#571)。元の書庫が残り、作業用ファイルが片づき、理由が伝わる。
/// </summary>
/// <remarks>
/// Windows のエラー 225 の例外を、<see cref="AtomicFile.Trace"/> の知らせを受けたところで投げて再現する。
/// 本物の検出やウイルスの見本は使わない。
/// </remarks>
[Collection(nameof(TraceCollection))]
public sealed class VirusBlockedTests
{
    private const string Password = "password";

    /// <summary>止める場面。書き切った直後と、名前を変える直前。</summary>
    public static TheoryData<string, string> Rewrites
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var operation in new[]
                     {
                         "add", "add-sharpziplib", "delete", "rename", "move", "folder",
                         "add-encrypted", "delete-encrypted", "move-encrypted", "folder-encrypted", "set-password",
                     })
            {
                data.Add(operation, "flush");
                data.Add(operation, "move");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Rewrites))]
    public void 書き換えを止められたら書庫は元のまま(string operation, string when)
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: operation == "add-sharpziplib");
        var source = log.PathOf("added.txt");
        File.WriteAllText(source, "added");
        var before = File.ReadAllBytes(archive);
        var files = Files(log);
        BlockAt(log, when);

        var ex = Assert.Throws<VirusBlockedException>(() => Rewrite(operation, archive, source));

        AssertReason(ex, archive);
        Assert.Equal(before, File.ReadAllBytes(archive));
        Assert.Equal(files, Files(log));

        // 止められなくなれば、同じ書庫をそのまま書き換えられる
        log.OnEvent = null;
        Rewrite(operation, archive, source);
        Assert.NotEqual(before, File.ReadAllBytes(archive));
    }

    [Theory]
    [InlineData("flush")]
    [InlineData("move")]
    public void 元に戻すのを止められても履歴は残る(string when)
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        var pending = history.Begin(archive, UndoKind.Delete, store);
        ZipArchiveWriter.Delete(archive, new HashSet<string> { "b.txt" }, [], CancellationToken.None);
        history.Complete(archive, pending);
        var before = File.ReadAllBytes(archive);
        var files = Files(log);
        BlockAt(log, when);

        var ex = Assert.Throws<VirusBlockedException>(() => history.Undo(archive, out _));

        AssertReason(ex, archive);
        Assert.Equal(before, File.ReadAllBytes(archive));
        Assert.Equal(files, Files(log));

        log.OnEvent = null;
        Assert.Equal(UndoOutcome.Restored, history.Undo(archive, out _));
        Assert.Contains("b.txt", TestArchives.Names(archive));
    }

    // 「書庫は元のまま」が合わないので、新しい書庫の作成では Windows の文のまま
    [Fact]
    public void 新しい書庫の作成では文を変えない()
    {
        using var log = new TraceLog();
        var source = log.PathOf("added.txt");
        File.WriteAllText(source, "added");
        BlockAt(log, "move");

        var ex = Assert.Throws<IOException>(() => ZipArchiveWriter.CreateWith(
            log.PathOf("new.zip"), [source], "", false, null, CancellationToken.None));

        Assert.Equal(ex.Message, Strings.Reason(ex));
    }

    [Fact]
    public void 書庫が変わっていれば元のままとは言わない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var blocked = Blocked(archive);

        var ex = Assert.Throws<IOException>(() => VirusBlockedException.Guard<bool>(archive, () =>
        {
            File.AppendAllText(archive, "changed");
            throw blocked;
        }));

        Assert.Same(blocked, ex);
    }

    // 書庫そのものが隔離されたとき
    [Fact]
    public void 書庫が無くなっていれば元のままとは言わない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var blocked = Blocked(archive);

        var ex = Assert.Throws<IOException>(() => VirusBlockedException.Guard<bool>(archive, () =>
        {
            File.Delete(archive);
            throw blocked;
        }));

        Assert.Same(blocked, ex);
    }

    // 共有違反。ほかのエラーは包まない
    [Fact]
    public void ほかのエラーの文は変えない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var sharing = new IOException("sharing", unchecked((int)0x80070020));

        var ex = Assert.Throws<IOException>(() => VirusBlockedException.Guard<bool>(archive, () => throw sharing));

        Assert.Same(sharing, ex);
    }

    private static void Rewrite(string operation, string archive, string source)
    {
        var b = new HashSet<string> { "b.txt" };
        PathChange[] moved = [new PathChange("b.txt", "docs/b.txt", false)];
        switch (operation)
        {
            case "add" or "add-sharpziplib":
                ZipArchiveWriter.Add(archive, [source], "", false, null, CancellationToken.None);
                break;
            case "delete":
                ZipArchiveWriter.Delete(archive, b, [], CancellationToken.None);
                break;
            case "rename":
                ZipArchiveWriter.Rename(archive, "b.txt", "c.txt", false, null, CancellationToken.None);
                break;
            case "move":
                ZipArchiveWriter.Move(archive, moved, null, CancellationToken.None);
                break;
            case "folder":
                ZipArchiveWriter.CreateFolder(archive, "new", CancellationToken.None);
                break;
            case "add-encrypted":
                ZipEncryptedWriter.Add(archive, [source], "", false, Password, null, CancellationToken.None);
                break;
            case "delete-encrypted":
                ZipEncryptedWriter.Delete(archive, b, [], Password, CancellationToken.None);
                break;
            case "move-encrypted":
                ZipEncryptedWriter.Move(archive, moved, Password, null, CancellationToken.None);
                break;
            case "folder-encrypted":
                ZipEncryptedWriter.CreateFolder(archive, "new", Password, CancellationToken.None);
                break;
            case "set-password":
                ZipEncryptedWriter.ChangePassword(archive, null, Password, null, CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    /// <summary>その知らせを受けたときに、Windows がファイルを開かせなかったときと同じ例外を投げる。</summary>
    private static void BlockAt(TraceLog log, string when)
        => log.OnEvent = (what, path) =>
        {
            if (what == when)
            {
                throw Blocked(path);
            }
        };

    /// <summary>.NET がエラー 225 で投げるものと同じ形。文の後ろにパスが付く。</summary>
    private static IOException Blocked(string path)
        => new($"{new Win32Exception(225).Message} : '{path}'", unchecked((int)0x800700E1));

    private static void AssertReason(VirusBlockedException ex, string archive)
    {
        var reason = Strings.Reason(ex);
        Assert.Equal(Strings.RewriteBlockedByAntivirus, reason);
        Assert.DoesNotContain(".tmp", reason);
        Assert.DoesNotContain(Path.GetDirectoryName(archive)!, reason);
    }

    private static List<string> Files(TraceLog log)
        => [.. Directory.EnumerateFiles(log.Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
}
