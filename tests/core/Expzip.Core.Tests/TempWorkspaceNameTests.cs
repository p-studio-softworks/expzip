using System.Text.RegularExpressions;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 一時置き場の名前を推測できないものにし、リンクになっている場所を使わない (#520)。
/// </summary>
public sealed class TempWorkspaceNameTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    [Fact]
    public void 置き場の名前はプロセス番号や時刻でなく推測できない名前にする()
    {
        var root = _place.PathOf("root");
        using var first = TempWorkspace.Create(root);
        using var second = TempWorkspace.Create(root);

        var name = Path.GetFileName(first.Directory);
        Assert.Matches(new Regex("^session-[0-9a-f]{32}$"), name);
        Assert.DoesNotContain(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), name[8..]);
        Assert.NotEqual(first.Directory, second.Directory, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void 親のフォルダーがジャンクションなら置き場を作らない()
    {
        var victim = _place.PathOf("victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "user data");
        var root = _place.PathOf("root-link");
        Assert.True(Junction.TryCreate(root, victim));

        Assert.Throws<IOException>(() => TempWorkspace.Create(root));

        // 指す先には何も作らない
        Assert.Equal("keep.txt", Path.GetFileName(Assert.Single(Directory.EnumerateFileSystemEntries(victim))));
    }

    [Fact]
    public void 書庫ごとの取り出し先に既にリンクがあれば使わない()
    {
        var victim = _place.PathOf("victim");
        Directory.CreateDirectory(victim);
        using var workspace = TempWorkspace.Create(_place.PathOf("root"));

        // 次に作るフォルダーの番号は、予約した番号の次になる
        var reserved = Path.GetFileName(workspace.ReserveScratchDirectory("x"));
        var next = int.Parse(reserved[..reserved.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) + 1;
        var planted = Path.Combine(workspace.Directory, $"{next:00}-sample");
        Assert.True(Junction.TryCreate(planted, victim));

        Assert.Throws<IOException>(() => workspace.DirectoryFor(Path.Combine(_place.Output, "sample.zip")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(victim));
    }

    [Fact]
    public void 一度だけ使うフォルダーに既にリンクがあれば使わない()
    {
        var victim = _place.PathOf("victim");
        Directory.CreateDirectory(victim);
        using var workspace = TempWorkspace.Create(_place.PathOf("root"));

        var reserved = Path.GetFileName(workspace.ReserveScratchDirectory("x"));
        var next = int.Parse(reserved[..reserved.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) + 1;
        Assert.True(Junction.TryCreate(Path.Combine(workspace.Directory, $"{next:00}-scratch"), victim));

        Assert.Throws<IOException>(() => workspace.CreateScratchDirectory("scratch"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(victim));
    }

    [Fact]
    public void ふつうの場所では取り出し先を作れて同じ書庫には同じ場所を返す()
    {
        using var workspace = TempWorkspace.Create(_place.PathOf("root"));
        var archive = Path.Combine(_place.Output, "sample.zip");

        var directory = workspace.DirectoryFor(archive);

        Assert.True(Directory.Exists(directory));
        Assert.Equal(directory, workspace.DirectoryFor(archive));
        Assert.True(Directory.Exists(workspace.CreateScratchDirectory("scratch")));
    }
}
