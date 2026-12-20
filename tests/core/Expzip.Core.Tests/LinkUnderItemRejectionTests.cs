using System.IO.Compression;
using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;

namespace Expzip.Tests;

/// <summary>
/// リンク (フォルダー印付き・通常リンクの両方) の下にある項目を展開・開く・ドラッグ・新規書庫作成で拒否する (#402)。
/// 設計の確認 (#402 の係のノート) で挙がった攻撃見本を先に揃えて確かめる。
/// </summary>
public sealed class LinkUnderItemRejectionTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    private ExtractResult Extract(
        string archive, ArchiveFormat format, EntrySelection? selection = null, string? password = null,
        string? basePath = null, LinkOptions? links = null, string? output = null)
        => ArchiveExtractor.Extract(
            archive, format, NameReading.Default, selection, output ?? _place.Output,
            ExtractOverwrite.Only([]), null, CancellationToken.None,
            basePath: basePath, password: password, links: links);

    // ------------------------------------------------------------------ フォルダー印付きリンクの下の項目 (全形式)

    [Theory]
    [InlineData(null)]
    [InlineData("pass")]
    public void ZIPのフォルダー印付きリンクの下のファイルと空フォルダーを拒否する(string? password)
    {
        var zip = new ZipSample()
            .Add("dirlink/", [], 3, unchecked((int)0xA1FF0010))
            .File("dirlink/payload.txt", "EVIL")
            .Folder("dirlink/sub")
            .File("safe.txt", "OK")
            .Save(_place.PathOf("folderlink.zip"), password);

        var result = Extract(zip, ArchiveFormat.Zip, password: password);

        Assert.Equal("OK", File.ReadAllText(_place.In("safe.txt")));
        Assert.False(Path.Exists(_place.In("dirlink")));
        Assert.Contains(result.Failed, f => f.Name == "dirlink/" && f.Reason == Strings.LinkKindNotExtracted);
        Assert.Contains(result.RejectedItems(), r => r.Name == "dirlink/payload.txt" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name == "dirlink/sub/" && r.Reason == RejectReason.UnderLink);
    }

    [Fact]
    public void 七zのフォルダー印付きリンクの下の項目を拒否する()
    {
        var archive = new SevenZipSample()
            .Add("snl", [], 0x10 | SevenZipSample.ReparsePoint, folder: true)
            .File("snl/a.txt", "EVIL1")
            .Folder("snl/empty")
            .Add("unix", [], 0x10 | SevenZipSample.UnixSymlink, folder: true)
            .File("unix/b.txt", "EVIL2")
            .File("ok.txt", "OK")
            .Save(_place.PathOf("folderlink.7z"));

        var result = Extract(archive, ArchiveFormat.SevenZip);

        Assert.Equal("OK", File.ReadAllText(_place.In("ok.txt")));
        Assert.False(Path.Exists(_place.In("snl")));
        Assert.False(Path.Exists(_place.In("unix")));
        Assert.Contains(result.RejectedItems(), r => r.Name == "snl/a.txt" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name == "snl/empty" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name == "unix/b.txt" && r.Reason == RejectReason.UnderLink);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RAR5のフォルダー印付きリンクの下の項目を拒否する(bool solid)
    {
        var archive = new RarSample { ArchiveFlags = solid ? 0x4UL : 0 }
            .File("x/target.txt", "T")
            .File("dirlink", directory: true, redirect: (3, "x", true))
            .File("dirlink/payload.txt", "EVIL")
            .File("dirlink/sub", directory: true)
            .Save(_place.PathOf("folderlink.rar"));

        var result = Extract(archive, ArchiveFormat.Rar);

        Assert.Equal("T", File.ReadAllText(_place.In("x/target.txt")));
        Assert.False(Path.Exists(_place.In("dirlink")));
        Assert.Contains(result.Failed, f => f.Name == "dirlink" && f.Reason == Strings.LinkKindNotExtracted);
        Assert.Contains(result.RejectedItems(), r => r.Name.Replace('\\', '/') == "dirlink/payload.txt" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name.Replace('\\', '/') == "dirlink/sub" && r.Reason == RejectReason.UnderLink);
    }

    // ------------------------------------------------------------------ 通常リンクの下の項目・順序・正規化

    [Theory]
    [InlineData(nameof(ArchiveFormat.Zip), null)]
    [InlineData(nameof(ArchiveFormat.Zip), "pass")]
    [InlineData(nameof(ArchiveFormat.SevenZip), null)]
    [InlineData(nameof(ArchiveFormat.Tar), null)]
    [InlineData(nameof(ArchiveFormat.Rar), null)]
    public void 通常リンクが子項目より後ろにあっても配下を拒否する(string formatName, string? password)
    {
        var format = Enum.Parse<ArchiveFormat>(formatName);
        var path = _place.PathOf("after." + formatName.ToLowerInvariant());
        var archive = format switch
        {
            ArchiveFormat.Zip => new ZipSample()
                .File("l/payload.txt", "EVIL")
                .Folder("l/empty")
                .Symlink("l", "../../outside")
                .File("ok.txt", "OK")
                .Save(path, password),
            ArchiveFormat.SevenZip => new SevenZipSample()
                .File("l/payload.txt", "EVIL")
                .Folder("l/empty")
                .Symlink("l", "../../outside")
                .File("ok.txt", "OK")
                .Save(path),
            ArchiveFormat.Tar => new TarSample()
                .File("l/payload.txt", "EVIL")
                .Folder("l/empty")
                .Symlink("l", "../../outside")
                .File("ok.txt", "OK")
                .Save(path),
            _ => new RarSample()
                .File("l/payload.txt", "EVIL")
                .File("l/empty", directory: true)
                .File("l", redirect: (3, "../../outside", true))
                .File("ok.txt", "OK")
                .Save(path),
        };

        var result = Extract(archive, format, password: password);

        Assert.Equal("OK", File.ReadAllText(_place.In("ok.txt")));
        Assert.False(Path.Exists(_place.In("l")));
        Assert.Contains(result.RejectedItems(), r => r.Name.Replace('\\', '/') == "l/payload.txt" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name.Replace('\\', '/').TrimEnd('/') == "l/empty" && r.Reason == RejectReason.UnderLink);
    }

    [Theory]
    [InlineData("Link", "link/a.txt")]
    [InlineData("link", @"LINK\a.txt")]
    [InlineData("link/", "link/a.txt")]
    [InlineData("link.", "link/a.txt")]
    [InlineData("link ", "link/a.txt")]
    [InlineData("link", "link./a.txt")]
    [InlineData("link", "link /a.txt")]
    [InlineData("./a/link", "a/b/../link/x.txt")]
    [InlineData("link", "link/../x.txt")]
    [InlineData("caf\u00E9", "cafe\u0301/a.txt")]
    public void 大文字小文字差や区切りや末尾記号やdotdotですり抜けない(string linkName, string childName)
    {
        var zip = new ZipSample()
            .Symlink(linkName, "../../outside")
            .File(childName, "EVIL")
            .Save(_place.PathOf("norm.zip"));

        var result = Extract(zip, ArchiveFormat.Zip);

        Assert.Contains(result.RejectedItems(),
            r => r.Name.Replace('\\', '/') == childName.Replace('\\', '/') && r.Reason == RejectReason.UnderLink);
        Assert.Equal(0, result.Extracted);
    }

    [Fact]
    public void 入れ子のリンクも配下として拒否する()
    {
        var zip = new ZipSample()
            .File("a.txt", "A")
            .Symlink("l", "../../outside")
            .Symlink("l/inner", "../a.txt")
            .File("l/inner/deep.txt", "EVIL")
            .Save(_place.PathOf("nested-link.zip"));

        var result = Extract(zip, ArchiveFormat.Zip);

        Assert.Contains(result.RejectedItems(), r => r.Name == "l/inner" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(result.RejectedItems(), r => r.Name == "l/inner/deep.txt" && r.Reason == RejectReason.UnderLink);
        Assert.False(Path.Exists(_place.In("l")));
    }

    [Fact]
    public void 書庫外パスはUnderLinkより先にUnsafePathとして拒否する()
    {
        var zip = new ZipSample()
            .Symlink("l", "../../outside")
            .File("../l/escape.txt", "EVIL")
            .Save(_place.PathOf("priority.zip"));

        var result = Extract(zip, ArchiveFormat.Zip);

        var item = Assert.Single(result.RejectedItems());
        Assert.Equal("../l/escape.txt", item.Name);
        Assert.Equal(RejectReason.UnsafePath, item.Reason);
    }

    // ------------------------------------------------------------------ 圧縮 tar (2 パス巻き戻し) と壊れた tar

    [Theory]
    [InlineData("gz")]
    [InlineData("bz2")]
    [InlineData("zst")]
    public void 圧縮tarでも後ろにあるリンクの前の子項目を拒否する(string kind)
    {
        var rawTar = new TarSample()
            .File("l/payload.txt", "EVIL")
            .Symlink("l", "../../outside")
            .File("ok.txt", "OK")
            .Save(_place.PathOf("inner.tar"));
        var tarBytes = File.ReadAllBytes(rawTar);
        var compressed = _place.PathOf("compressed.tar." + kind);

        using (var output = File.Create(compressed))
        {
            using Stream compressor = kind switch
            {
                "gz" => new GZipStream(output, CompressionMode.Compress, leaveOpen: true),
                "bz2" => BZip2Stream.Create(output, SharpCompress.Compressors.CompressionMode.Compress, false, leaveOpen: true),
                _ => new CompressionStream(output, leaveOpen: true),
            };
            compressor.Write(tarBytes);
        }

        var result = Extract(compressed, ArchiveFormat.Tar);

        Assert.Equal("OK", File.ReadAllText(_place.In("ok.txt")));
        Assert.False(Path.Exists(_place.In("l")));
        Assert.Contains(result.RejectedItems(), r => r.Name == "l/payload.txt" && r.Reason == RejectReason.UnderLink);
    }

    [Fact]
    public void 途中で壊れたtarでも壊れる前までの正常ファイルは残しつつリンク配下は拒否する()
    {
        var fullTar = new TarSample()
            .File("ok.txt", "OK")
            .Symlink("l", "../../outside")
            .File("l/payload.txt", "EVIL")
            .File("tail.txt", new string('T', 4096))
            .Save(_place.PathOf("full.tar"));

        // tail.txt の途中で切る
        var bytes = File.ReadAllBytes(fullTar);
        var cut = _place.PathOf("cut.tar");
        File.WriteAllBytes(cut, bytes[..(bytes.Length - 2048)]);

        var result = Extract(cut, ArchiveFormat.Tar);

        Assert.Equal("OK", File.ReadAllText(_place.In("ok.txt")));
        Assert.False(Path.Exists(_place.In("l")));
        Assert.Contains(result.RejectedItems(), r => r.Name == "l/payload.txt" && r.Reason == RejectReason.UnderLink);
        Assert.NotEmpty(result.Failed);
    }

    // ------------------------------------------------------------------ 一部選択展開・ドラッグ・新規書庫作成・単体開き・検査

    [Fact]
    public void 一部選択展開でbasePathを取り除いても書庫内フルパスでリンク配下を拒否する()
    {
        var zip = new ZipSample()
            .Add("dirlink/", [], 3, unchecked((int)0xA1FF0010))
            .File("dirlink/a.txt", "EVIL")
            .Save(_place.PathOf("partial.zip"));

        var result = Extract(
            zip, ArchiveFormat.Zip,
            selection: new EntrySelection(["dirlink/a.txt"]),
            basePath: "dirlink");

        Assert.False(Path.Exists(_place.In("a.txt")));
        Assert.Contains(result.RejectedItems(), r => r.Name == "dirlink/a.txt" && r.Reason == RejectReason.UnderLink);
    }

    [Fact]
    public void 新規書庫作成とドラッグ向け設定でもリンク配下はRejectedに入り停止できる()
    {
        var zip = new ZipSample()
            .Add("dirlink/", [], 3, unchecked((int)0xA1FF0010))
            .File("dirlink/a.txt", "EVIL")
            .Save(_place.PathOf("drag-new.zip"));

        var dragResult = Extract(
            zip, ArchiveFormat.Zip,
            selection: new EntrySelection(["dirlink/a.txt"], ["dirlink/"]),
            links: new LinkOptions { Roots = ["dirlink"], JunctionsNotAllowed = true });
        var newArchiveResult = Extract(
            zip, ArchiveFormat.Zip,
            selection: new EntrySelection(["dirlink/a.txt"], ["dirlink/"]),
            links: new LinkOptions { Roots = ["dirlink"], Collect = true },
            output: Directory.CreateDirectory(_place.PathOf("out2")).FullName);

        Assert.Contains(dragResult.RejectedItems(), r => r.Name == "dirlink/a.txt" && r.Reason == RejectReason.UnderLink);
        Assert.Contains(newArchiveResult.RejectedItems(), r => r.Name == "dirlink/a.txt" && r.Reason == RejectReason.UnderLink);
    }

    [Fact]
    public void 一覧には出たまま上書き確認から除外され単体開き判定もリンク配下を検知する()
    {
        var zip = new ZipSample()
            .Add("dirlink/", [], 3, unchecked((int)0xA1FF0010))
            .File("dirlink/a.txt", "EVIL")
            .File("ok.txt", "OK")
            .Save(_place.PathOf("list-check.zip"));

        var contents = ArchiveReader.Open(zip, NameReading.Default, null, CancellationToken.None);

        // 一覧には現状どおり見える
        var dir = Assert.Single(contents.Root.Folders, f => f.Name == "dirlink");
        Assert.Single(dir.Files, f => f.Name == "a.txt");

        // 単体開き用の判定でリンク配下を検知
        var ancestors = LinkAncestors.FromSequence(contents.Sequence);
        Assert.True(ancestors.IsUnderLink("dirlink/a.txt"));
        Assert.False(ancestors.IsUnderLink("ok.txt"));

        // 上書き確認用の NamesIn からリンク配下項目が除外される
        var (files, folders) = EntrySelection.NamesIn(contents.Root, null, contents.Sequence);
        Assert.DoesNotContain("dirlink/a.txt", files);
        Assert.Contains("ok.txt", files);
        Assert.DoesNotContain("dirlink/sub/", folders);

        // 書庫検査 (LinkInspector) でも ZIP フォルダー印リンクと配下を検知
        var report = ArchiveInspector.Inspect(contents, null);
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.LinkUnverified && f.Target == "dirlink");
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.WriteThroughLink && f.Target == "dirlink/a.txt");
    }

    [Fact]
    public void 七zのフォルダー印リンクも書庫検査で検知する()
    {
        var archive = new SevenZipSample()
            .Add("snl", [], 0x10 | SevenZipSample.ReparsePoint, folder: true)
            .File("snl/a.txt", "EVIL")
            .Save(_place.PathOf("inspect-folderlink.7z"));

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        var report = ArchiveInspector.Inspect(contents, null);

        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.LinkUnverified && f.Target == "snl");
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.WriteThroughLink && f.Target == "snl/a.txt");
    }

    [Fact]
    public void 深い階層でもLinkAncestorsは線形で判定できる()
    {
        var ancestors = LinkAncestors.FromNames(["a/b"]);
        var deep = string.Join('/', Enumerable.Repeat("x", 5000)) + "/file.txt";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.False(ancestors.IsUnderLink(deep));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{clock.Elapsed.TotalMilliseconds:N0} ms");
    }
}
