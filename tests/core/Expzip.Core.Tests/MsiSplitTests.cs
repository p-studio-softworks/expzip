using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 分割された MSI (<c>.msi.001</c>) は、開く時点で断る (#530)。
/// msi.dll にはファイルのパスしか渡せず、分割ファイルをつないで読めないため。
/// </summary>
public sealed class MsiSplitTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    /// <summary>見本の MSI を作り、2 個に分割する。返すのは 1 個目 (<c>.001</c>)。</summary>
    private string SplitMsi()
    {
        var folder = _place.PathOf("split");
        Directory.CreateDirectory(folder);
        var msi = MsiSample.Create(folder);
        var bytes = File.ReadAllBytes(msi);
        var half = bytes.Length / 2;
        File.WriteAllBytes(msi + ".001", bytes[..half]);
        File.WriteAllBytes(msi + ".002", bytes[half..]);
        File.Delete(msi);
        return msi + ".001";
    }

    [Fact]
    public void 分割されたMSIは開く時点で断る()
    {
        var first = SplitMsi();
        Assert.Equal(ArchiveFormat.Msi, ArchiveFormats.Detect(first, TestContext.Current.CancellationToken));

        var error = Assert.Throws<SplitMsiException>(
            () => ArchiveReader.Open(first, NameReading.Default, null, TestContext.Current.CancellationToken));

        // 壊れているとは言わない
        Assert.Equal(
            "分割された MSI には対応していません。分割ファイルを 1 つのファイルに結合してから開いてください。",
            Strings.Reason(error));
    }

    [Fact]
    public void 分割されたMSIは展開も断る()
    {
        var first = SplitMsi();
        var output = _place.PathOf("out");

        Assert.Throws<SplitMsiException>(() => ArchiveExtractor.Extract(
            first, ArchiveFormat.Msi, NameReading.Default, null, output, false, null, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any());
    }

    [Fact]
    public void 分割されたMSIの読むかもしれないファイルは挙げきれなかったものとして扱う()
    {
        var first = SplitMsi();

        var sources = ArchiveSources.Of(first, ArchiveFormat.Msi, TestContext.Current.CancellationToken);

        // 分割ファイルは挙げるが、表を読まないので、隣の CAB などは挙げきれない。MotW は弱い側に倒れない
        Assert.False(sources.Complete);
        Assert.Contains(first[..^4] + ".002", sources.Files);
    }

    [Fact]
    public void 分割していないMSIは今までどおり開ける()
    {
        var folder = _place.PathOf("whole");
        Directory.CreateDirectory(folder);
        var msi = MsiSample.Create(folder);

        var contents = ArchiveReader.Open(msi, NameReading.Default, null, TestContext.Current.CancellationToken);

        Assert.Equal(ArchiveFormat.Msi, contents.Format);
    }
}
