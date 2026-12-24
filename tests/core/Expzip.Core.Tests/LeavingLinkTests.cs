using System.Diagnostics;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 展開先の中に前からあるリンクが、展開先の外へつながっていれば、展開の前に挙げる (#529)。
/// Windows ではリンクをジャンクションで作る (シンボリックリンクと違い、権限が要らない)。
/// Windows でないときは、シンボリックリンクで同じことを確かめる (#555)。
/// </summary>
public sealed class LeavingLinkTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ジャンクションは Windows だけ");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>展開先と、展開先の外のフォルダーを作る。</summary>
    private (string Destination, string Outside) Prepare()
    {
        var destination = _place.PathOf("dest");
        var outside = _place.PathOf("outside");
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(outside);
        return (destination, outside);
    }

    [Fact]
    public void 外へつながるジャンクションを通る項目があれば挙げる()
    {
        var (destination, outside) = Prepare();
        CreateJunction(Path.Combine(destination, "docs"), outside);

        var found = ArchiveExtractor.FindLinksLeaving(["docs/a.txt", "docs/sub/b.txt", "top.txt"], destination, null);

        var link = Assert.Single(found);
        Assert.Equal(Path.Combine(destination, "docs"), link.Link);
        Assert.Equal(outside, link.Target);
    }

    [Fact]
    public void ジャンクションを通らなければ挙げない()
    {
        var (destination, outside) = Prepare();
        CreateJunction(Path.Combine(destination, "docs"), outside);

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["top.txt", "other/a.txt", "docs"], destination, null));
    }

    [Fact]
    public void 展開先の中を指すジャンクションは挙げない()
    {
        var (destination, _) = Prepare();
        var real = Path.Combine(destination, "real");
        Directory.CreateDirectory(real);
        CreateJunction(Path.Combine(destination, "alias"), real);

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["alias/a.txt"], destination, null));
    }

    [Fact]
    public void 中を指すジャンクションの先から外へつながるものも挙げる()
    {
        var (destination, outside) = Prepare();
        var real = Path.Combine(destination, "real");
        Directory.CreateDirectory(real);
        CreateJunction(Path.Combine(real, "away"), outside);
        CreateJunction(Path.Combine(destination, "alias"), real);

        var found = ArchiveExtractor.FindLinksLeaving(["alias/away/a.txt"], destination, null);

        var link = Assert.Single(found);
        Assert.Equal(Path.Combine(destination, "alias", "away"), link.Link);
        Assert.Equal(outside, link.Target);
    }

    [Fact]
    public void 展開先そのものがジャンクションでも挙げない()
    {
        var (destination, _) = Prepare();
        var picked = _place.PathOf("picked");
        CreateJunction(picked, destination);
        Directory.CreateDirectory(Path.Combine(destination, "docs"));

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["docs/a.txt"], picked, null));
    }

    [Fact]
    public void 一部を展開するときは書き出し先で決める()
    {
        var (destination, outside) = Prepare();
        CreateJunction(Path.Combine(destination, "docs"), outside);

        // 「資料」を選んで展開すると、資料/docs/a.txt は展開先の docs/a.txt に書かれる
        var found = ArchiveExtractor.FindLinksLeaving(["資料/docs/a.txt"], destination, "資料");

        Assert.Equal(Path.Combine(destination, "docs"), Assert.Single(found).Link);
        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["資料/docs/a.txt"], destination, null));
    }

    [Fact]
    public void 中身の無いフォルダーの項目も見る()
    {
        var (destination, outside) = Prepare();
        CreateJunction(Path.Combine(destination, "docs"), outside);

        var found = ArchiveExtractor.FindLinksLeaving([], destination, null, folderNames: ["docs/new/"]);

        Assert.Equal(Path.Combine(destination, "docs"), Assert.Single(found).Link);
    }

    [Fact]
    public void 展開先が無ければ何も挙げない()
    {
        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["a/b.txt"], _place.PathOf("missing"), null));
    }

    // ここから下は Windows でないときだけ。シンボリックリンクで、上と同じ判定になることを確かめる (#555)

    private static void CreateSymlink(string link, string target)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows ではジャンクションで確かめる");
        Directory.CreateSymbolicLink(link, target);
    }

    /// <summary>実際の場所。macOS では一時フォルダーがリンクの先 (/private/var など) にあるので、比べるときに使う。</summary>
    private static string Real(string path) => DiskLinks.RealPathOf(path) ?? path;

    [Fact]
    public void 外へつながるシンボリックリンクを通る項目があれば挙げる()
    {
        var (destination, outside) = Prepare();
        CreateSymlink(Path.Combine(destination, "docs"), outside);

        var found = ArchiveExtractor.FindLinksLeaving(["docs/a.txt", "docs/sub/b.txt", "top.txt"], destination, null);

        var link = Assert.Single(found);
        Assert.Equal(Path.Combine(destination, "docs"), link.Link);
        Assert.Equal(Real(outside), link.Target);
    }

    [Fact]
    public void 相対パスで外へつながるシンボリックリンクも挙げる()
    {
        var (destination, outside) = Prepare();
        CreateSymlink(Path.Combine(destination, "docs"), "../outside");

        var link = Assert.Single(ArchiveExtractor.FindLinksLeaving(["docs/a.txt"], destination, null));
        Assert.Equal(Real(outside), link.Target);
    }

    [Fact]
    public void シンボリックリンクを通らなければ挙げない()
    {
        var (destination, outside) = Prepare();
        CreateSymlink(Path.Combine(destination, "docs"), outside);

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["top.txt", "other/a.txt", "docs"], destination, null));
    }

    [Fact]
    public void 展開先の中を指すシンボリックリンクは挙げない()
    {
        var (destination, _) = Prepare();
        Directory.CreateDirectory(Path.Combine(destination, "real"));
        CreateSymlink(Path.Combine(destination, "alias"), "real");

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["alias/a.txt"], destination, null));
    }

    [Fact]
    public void 中を指すシンボリックリンクの先から外へつながるものも挙げる()
    {
        var (destination, outside) = Prepare();
        var real = Path.Combine(destination, "real");
        Directory.CreateDirectory(real);
        CreateSymlink(Path.Combine(real, "away"), outside);
        CreateSymlink(Path.Combine(destination, "alias"), real);

        var link = Assert.Single(ArchiveExtractor.FindLinksLeaving(["alias/away/a.txt"], destination, null));
        Assert.Equal(Path.Combine(destination, "alias", "away"), link.Link);
        Assert.Equal(Real(outside), link.Target);
    }

    [Fact]
    public void リンクの先の上の階層へ戻る指す先は実際の場所で比べる()
    {
        // inner は展開先の外の deep/inner を指す。inner/.. は、文字の上では展開先そのものだが、実際には外の deep
        var (destination, _) = Prepare();
        var deep = Directory.CreateDirectory(_place.PathOf(Path.Combine("deep", "inner"))).FullName;
        CreateSymlink(Path.Combine(destination, "inner"), deep);
        CreateSymlink(Path.Combine(destination, "up"), "inner/..");

        var link = Assert.Single(ArchiveExtractor.FindLinksLeaving(["up/a.txt"], destination, null));
        Assert.Equal(Path.Combine(destination, "up"), link.Link);
        Assert.Equal(Real(_place.PathOf("deep")), link.Target);
    }

    [Fact]
    public void 展開先そのものがシンボリックリンクでも挙げない()
    {
        var (destination, _) = Prepare();
        var picked = _place.PathOf("picked");
        CreateSymlink(picked, destination);
        Directory.CreateDirectory(Path.Combine(destination, "docs"));

        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["docs/a.txt"], picked, null));
    }

    [Fact]
    public void 互いを指すシンボリックリンクでも止まる()
    {
        var (destination, _) = Prepare();
        CreateSymlink(Path.Combine(destination, "a"), "b");
        CreateSymlink(Path.Combine(destination, "b"), "a");

        // どこにもつながらないので挙げない。回り続けずに返ることを確かめる
        Assert.Empty(ArchiveExtractor.FindLinksLeaving(["a/x.txt"], destination, null));
        Assert.Null(DiskLinks.RealPathOf(Path.Combine(destination, "a")));
    }
}
