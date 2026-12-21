using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 自己解凍書庫に MotW を保存できなかったことを、作った側に返す (#523)。
/// </summary>
/// <remarks>
/// exFAT などの代わりに、中のファイルの代替データストリームだけを書けなくしたフォルダーを使う (UI テストの KeepFiles と同じ)。
/// 自己解凍書庫は作るだけで、動かさない。
/// </remarks>
public sealed class SfxMarkTests : IDisposable
{
    private static readonly FileSystemAccessRule DenyMarks = new(
        WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteData,
        InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Deny);

    private readonly string _root = Directory.CreateTempSubdirectory("ExpzipSfxMark").FullName;

    public void Dispose()
    {
        foreach (var folder in Directory.EnumerateDirectories(_root))
        {
            AllowMarks(folder);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void MotWを保存できない場所ではそのことを返す()
    {
        var zip = MakeZip("ZoneId=3");
        var exe = Path.Combine(DenyMarksIn("nomark"), "pack.exe");

        Assert.True(SfxWriter.Create(zip, exe, TestContext.Current.CancellationToken));

        // 作るのは止めない
        Assert.True(File.Exists(exe));
        Assert.Null(MarkOfTheWeb.TryRead(exe));
    }

    [Fact]
    public void ふつうの場所ではMotWを付けて何も返さない()
    {
        var zip = MakeZip("ZoneId=3");
        var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "ok")).FullName, "pack.exe");

        Assert.False(SfxWriter.Create(zip, exe, TestContext.Current.CancellationToken));

        Assert.Contains("ZoneId=3", MarkOfTheWeb.TryRead(exe));
    }

    [Fact]
    public void 社内サイトなどの弱いMotWでは保存できなくても返さない()
    {
        var zip = MakeZip("ZoneId=1");
        var exe = Path.Combine(DenyMarksIn("weak"), "pack.exe");

        Assert.False(SfxWriter.Create(zip, exe, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void MotWの無い書庫では返さない()
    {
        var zip = MakeZip(zone: null);
        var exe = Path.Combine(DenyMarksIn("none"), "pack.exe");

        Assert.False(SfxWriter.Create(zip, exe, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(exe));
    }

    private string MakeZip(string? zone)
    {
        var zip = Path.Combine(_root, $"pack-{Guid.NewGuid():N}.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("a.txt").Open()))
        {
            writer.Write("A");
        }

        if (zone is not null)
        {
            File.WriteAllText(zip + ":Zone.Identifier", $"[ZoneTransfer]\r\n{zone}\r\n");
        }

        return zip;
    }

    /// <summary>中に作るファイルの代替データストリームだけを書けなくしたフォルダー。</summary>
    private string DenyMarksIn(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name));
        var rules = folder.GetAccessControl();
        rules.AddAccessRule(DenyMarks);
        folder.SetAccessControl(rules);
        return folder.FullName;
    }

    private static void AllowMarks(string folder)
    {
        // 中のファイルが受け継いだ分も、フォルダーから外すと一緒に外れる
        var info = new DirectoryInfo(folder);
        var rules = info.GetAccessControl();
        rules.RemoveAccessRuleSpecific(DenyMarks);
        info.SetAccessControl(rules);
    }
}
