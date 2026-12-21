using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 装置を指す名前 (この Windows では NUL) を、展開先のパスのどの要素でも使わない (#517)。
/// 途中のフォルダー、リンクの名前、空のフォルダーの名前も含む。
/// </summary>
/// <remarks>
/// <c>\\?\</c> を付けて作ると、NUL という名前のフォルダーが実際にでき、ふつうのパスでは開けない (Windows 11 で確かめた)。
/// 確かめが効かなかったときに残らないよう、後片付けは <c>\\?\</c> を付けて消す。
/// </remarks>
public sealed class ReservedPathTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(@"\\?\" + _root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Output => Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;

    [Theory]
    [InlineData(@"C:\out\NUL\a.txt", true)]
    [InlineData(@"C:\out\NUL", true)]
    [InlineData(@"C:\out\a\NUL\b\c.txt", true)]
    [InlineData(@"\\server\share\NUL\a.txt", true)]
    [InlineData(@"C:\out\a\b.txt", false)]
    [InlineData(@"C:\out\NULL\a.txt", false)]
    [InlineData(@"C:\out\nul.dir\a.txt", false)]
    public void パスの途中の要素も装置の名前か確かめる(string path, bool reserved)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows だけの判定");

        Assert.Equal(reserved, ReservedNameException.IsAnyReserved(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 途中にNULのあるフォルダーは作らずに装置の名前だと言う(bool recordCreated)
    {
        // 作ったフォルダーを覚えるとき (リンクのある書庫) は、1 段ずつ \\?\ を付けて作る
        var overwrite = (ExtractOverwrite)false;
        overwrite.RecordCreated = recordCreated;
        var folder = Path.Combine(Output, "a", "NUL", "b");

        Assert.Throws<ReservedNameException>(() => overwrite.CreateFolder(folder));

        AssertNoReservedEntries();
        Assert.False(Directory.Exists(@"\\?\" + Path.Combine(Output, "a")), "手前のフォルダーも作らない");
    }

    [Fact]
    public void 途中にNULのあるファイルは書き出さずにほかのファイルは書き出す()
    {
        var archive = new ZipSample()
            .File("NUL/a.txt", "device")
            .File("dir/NUL/b.txt", "device")
            .File("ok.txt", "ok")
            .Save(Path.Combine(_root, "files.zip"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, Output, false, null, CancellationToken.None);

        Assert.Equal(1, result.Extracted);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(Output, "ok.txt")));
        Assert.Equal(2, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Localization.Strings.Reason(new ReservedNameException("x")), f.Reason));
        AssertNoReservedEntries();
    }

    [Fact]
    public void NULという名前とNULの下の空のフォルダーは作らない()
    {
        var archive = new TarSample()
            .Folder("NUL")
            .Folder("a/NUL")
            .Folder("NUL/b")
            .Folder("ok")
            .Save(Path.Combine(_root, "folders.tar"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Tar, NameReading.Default, null, Output, false, null, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(Output, "ok")));

        // 最後の要素が NUL のものは、前から書き出し先の外を指すものとして断っている (.NET がパスを \\.\NUL に読み替える)
        AssertNotPlaced(result, "NUL/");
        AssertNotPlaced(result, "a/NUL/");
        AssertReservedFailure(result, "NUL/b/");
        AssertNoReservedEntries();
    }

    [Theory]
    [InlineData("NUL", false)]
    [InlineData("NUL/link", true)]
    public void NULという名前のリンクとNULの下のリンクは置かない(string linkName, bool reservedReason)
    {
        var archive = new TarSample()
            .File("ok.txt", "ok")
            .Symlink(linkName, linkName.Contains('/') ? "../ok.txt" : "ok.txt")
            .Save(Path.Combine(_root, "links.tar"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Tar, NameReading.Default, null, Output, false, null, CancellationToken.None);

        Assert.Equal("ok", File.ReadAllText(Path.Combine(Output, "ok.txt")));
        if (reservedReason)
        {
            AssertReservedFailure(result, linkName);
        }
        else
        {
            AssertNotPlaced(result, linkName);
        }

        AssertNoReservedEntries();
    }

    private static void AssertNotPlaced(ExtractResult result, string name)
        => Assert.True(
            result.Rejected.Contains(name) || result.Failed.Any(f => f.Name == name),
            $"{name} を断っていない。断った [{string.Join(", ", result.Rejected)}] / 失敗 [{string.Join(", ", result.Failed.Select(f => $"{f.Name}: {f.Reason}"))}]");

    private static void AssertReservedFailure(ExtractResult result, string name)
        => Assert.True(
            result.Failed.Any(f => f.Name == name && f.Reason == Localization.Strings.Reason(new ReservedNameException("x"))),
            $"{name} を装置の名前として断っていない。断った [{string.Join(", ", result.Rejected)}] / 失敗 [{string.Join(", ", result.Failed.Select(f => $"{f.Name}: {f.Reason}"))}]");

    /// <summary>展開先に、装置の名前の要素を持つものが 1 個も無いこと。ふつうのパスでは見えないので \\?\ で数える。</summary>
    private void AssertNoReservedEntries()
    {
        var found = Directory.EnumerateFileSystemEntries(@"\\?\" + _root, "*", SearchOption.AllDirectories)
            .Where(e => ReservedNameException.IsAnyReserved(e[4..]))
            .ToList();
        Assert.Empty(found);
    }
}
