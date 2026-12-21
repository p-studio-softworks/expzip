using System.IO.Compression;
using Expzip.Archives;
using Expzip.Inspection;

namespace Expzip.Tests;

/// <summary>
/// 名前の末尾の「.」と空白を Windows と同じく落としてから、実行されうる種類かを判定すること (#502)。
/// </summary>
/// <remarks>
/// 実行ファイルはディスクに作らない。書庫の中の名前として判定と検査だけを確かめる。
/// </remarks>
public sealed class RiskyFileTypesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ExpzipRisky").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("x.exe")]
    [InlineData("x.exe.")]
    [InlineData("x.exe ")]
    [InlineData("x.EXE. .")]
    [InlineData("x.EXE..")]
    [InlineData("x.lnk . ")]
    public void 末尾の点と空白を落とすと実行ファイルになる名前を実行ファイルと見なす(string name)
    {
        Assert.True(RiskyFileTypes.IsExecutable(name));
    }

    [Theory]
    [InlineData("x.application")]
    [InlineData("x.appref-ms")]
    [InlineData("x.xbap")]
    [InlineData("x.chm")]
    [InlineData("x.scf")]
    [InlineData("x.diagcab")]
    [InlineData("x.iso")]
    [InlineData("x.vhd")]
    [InlineData("x.vhdx")]
    [InlineData("x.settingcontent-ms")]
    [InlineData("x.appinstaller")]
    [InlineData("x.msix")]
    [InlineData("x.msixbundle")]
    [InlineData("x.appx")]
    [InlineData("x.appxbundle")]
    [InlineData("X.ISO.")]
    [InlineData("x.SettingContent-ms ")]
    public void 開くとアプリを入れたりスクリプトが動いたりする種類も実行ファイルと見なす(string name)
    {
        // #522
        Assert.True(RiskyFileTypes.IsExecutable(name));
    }

    [Theory]
    [InlineData("x.exe.", ".exe")]
    [InlineData("x.EXE. .", ".EXE")]
    [InlineData("a.txt.", ".txt")]
    [InlineData("readme", "")]
    [InlineData("readme. ", "")]
    public void 拡張子は末尾の点と空白を落としてから取る(string name, string expected)
    {
        Assert.Equal(expected, RiskyFileTypes.Extension(name));
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.txt.")]
    [InlineData("a.txt ")]
    [InlineData("readme")]
    [InlineData("readme.")]
    [InlineData("exe.")]
    [InlineData(". .")]
    [InlineData("x.exe.txt")]
    [InlineData("x.iso.txt")]
    [InlineData("x.application.json")]
    public void ふつうの名前の判定は変わらない(string name)
    {
        Assert.False(RiskyFileTypes.IsExecutable(name));
    }

    [Fact]
    public void 書庫の検査は末尾の点の付いた実行ファイルを落とした拡張子で報告する()
    {
        var archive = Path.Combine(_folder, "trailing.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var stream = zip.CreateEntry("setup.exe. .").Open())
        {
            stream.Write("DATA"u8);
        }

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        var report = ArchiveInspector.Inspect(contents, null);

        Assert.False(report.Cancelled);
        var finding = Assert.Single(report.Findings, f => f.Issue == InspectionIssue.ExecutableExtension);
        Assert.Equal(".exe", finding.Detail);
    }
}
