using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 展開の中止時に、どの形式でも OperationCanceledException を外へ投げず
/// ExtractResult.Cancelled == true で返すこと (進捗・警告の保持を含む) を確かめる (#445)。
/// </summary>
public sealed class ExtractCancellationTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    private static CancellationToken Cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        return cts.Token;
    }

    // ------------------------------------------------------------------ 最小のサンプル構築

    /// <summary>2 区画 (.sec1, .sec2) を持つ最小の PE (exe) を作る。</summary>
    private string MinimalPe(string name = "sample.exe")
    {
        var path = _place.PathOf(name);
        const int peOffset = 0x80;
        const int optionalSize = 0xE0; // PE32
        const int sectionCount = 2;
        const int raw1 = 0x200;
        const int raw2 = 0x400;
        var bytes = new byte[0x600];

        // DOS ヘッダー
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), peOffset);

        // PE 署名 + COFF
        "PE\0\0"u8.CopyTo(bytes.AsSpan(peOffset));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peOffset + 6), sectionCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peOffset + 20), optionalSize);

        // Optional ヘッダー (PE32)
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peOffset + 24), 0x10B);

        // 区画テーブル
        var table = peOffset + 24 + optionalSize;
        WriteSection(bytes.AsSpan(table, 40), ".sec1", 0x1000, 0x200, raw1);
        WriteSection(bytes.AsSpan(table + 40, 40), ".sec2", 0x2000, 0x200, raw2);

        Encoding.ASCII.GetBytes("SECTION-ONE").CopyTo(bytes, raw1);
        Encoding.ASCII.GetBytes("SECTION-TWO").CopyTo(bytes, raw2);

        File.WriteAllBytes(path, bytes);
        return path;

        static void WriteSection(Span<byte> entry, string secName, uint rva, uint size, uint rawPtr)
        {
            Encoding.ASCII.GetBytes(secName).CopyTo(entry[..8]);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], size);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], rva);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[16..], size);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], rawPtr);
        }
    }

    /// <summary>無圧縮 2 ファイル入りの最小 NSIS を作る。</summary>
    private string MinimalNsis(string name = "sample-nsis.exe")
    {
        var path = _place.PathOf(name);
        // 文字列プール: "\0a.txt\0b.txt\0" (ASCII)
        var pool = Encoding.ASCII.GetBytes("\0a.txt\0b.txt\0");
        const uint nameA = 1;
        const uint nameB = 7;

        var dataA = Encoding.ASCII.GetBytes("AAA");
        var dataB = Encoding.ASCII.GetBytes("BBB");

        // データ領域内のオフセット (各塊は 4 バイト長 + 中身)
        const uint offsetA = 0;
        var offsetB = (uint)(4 + dataA.Length);

        // ヘッダー構造: 4 バイトフラグ + 8*8 バイト位置表 + 2*28 バイト命令 + 文字列表
        const uint entriesAt = 4 + 8 * 8;
        const uint entryCount = 2;
        const uint stringsAt = entriesAt + entryCount * 28;
        var languagesAt = stringsAt + (uint)pool.Length;
        var header = new byte[languagesAt];

        // 位置表 (EntriesBlock=2, StringsBlock=3, LanguagesBlock=4)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4 + 2 * 8), entriesAt);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8 + 2 * 8), entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4 + 3 * 8), stringsAt);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4 + 4 * 8), languagesAt);

        // 命令 0: ExtractFile (20), arg1=nameA (at+8), arg2=offsetA (at+12)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)entriesAt), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)entriesAt + 8), nameA);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)entriesAt + 12), offsetA);

        // 命令 1: ExtractFile (20), arg1=nameB, arg2=offsetB
        var e2 = (int)entriesAt + 28;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(e2), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(e2 + 8), nameB);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(e2 + 12), offsetB);

        pool.CopyTo(header, (int)stringsAt);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        // 先頭ヘッダー (28 バイト): flags(4) + signature(16) + headerSize(4) + archiveSize(4)
        bw.Write(0u);
        bw.Write(new byte[]
        {
            0xEF, 0xBE, 0xAD, 0xDE,
            (byte)'N', (byte)'u', (byte)'l', (byte)'l',
            (byte)'s', (byte)'o', (byte)'f', (byte)'t',
            (byte)'I', (byte)'n', (byte)'s', (byte)'t',
        });
        bw.Write((uint)header.Length);
        bw.Write((uint)(28 + 4 + header.Length + 4 + dataA.Length + 4 + dataB.Length));

        // ヘッダー塊 (無圧縮: 最上位ビット 0)
        bw.Write((uint)header.Length);
        bw.Write(header);

        // ファイル塊 A, B (無圧縮)
        bw.Write((uint)dataA.Length);
        bw.Write(dataA);
        bw.Write((uint)dataB.Length);
        bw.Write(dataB);
        bw.Flush();

        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }

    private string MinimalGZip(string name = "sample.txt.gz")
    {
        var path = _place.PathOf(name);
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        gz.Write("HELLO-GZIP"u8);
        return path;
    }

    private string MinimalMsiExe(string name = "bundle-msi.exe")
    {
        var pe = MinimalPe("stub.exe");
        var msiDir = _place.PathOf("msi-src");
        Directory.CreateDirectory(msiDir);
        var msi = MsiSample.Create(msiDir);

        var path = _place.PathOf(name);
        using var outStream = File.Create(path);
        outStream.Write(File.ReadAllBytes(pe));
        outStream.Write(File.ReadAllBytes(msi));
        return path;
    }

    // ------------------------------------------------------------------ 1. 開始前キャンセル (全形式・直接呼び出し含む)

    [Fact]
    public void 展開開始前の中止で全形式が例外を投げずCancelledを返す()
    {
        var token = Cancelled();
        var outDir = _place.Output;

        // ZIP
        var zip = new ZipSample().File("a.txt", "A").Save(_place.PathOf("pre.zip"));
        AssertPreCancel(ArchiveExtractor.Extract(zip, ArchiveFormat.Zip, NameReading.Default, null, outDir, false, null, token));

        // 暗号化 ZIP
        var encZip = new ZipSample().File("a.txt", "A").Save(_place.PathOf("pre-enc.zip"), "pass");
        AssertPreCancel(ZipEncryption.Extract(encZip, NameReading.Default, "pass", null, outDir, false, null, token));

        // 7z (直接呼び出しで CheckSevenZipContent の例外漏れが無いかも検証)
        var seven = new SevenZipSample().File("a.txt", "A").Save(_place.PathOf("pre.7z"));
        AssertPreCancel(SharpArchiveExtractor.Extract(seven, ArchiveFormat.SevenZip, NameReading.Default, null, outDir, false, null, token));

        // tar
        var tar = new TarSample().File("a.txt", "A").Save(_place.PathOf("pre.tar"));
        AssertPreCancel(SharpArchiveExtractor.Extract(tar, ArchiveFormat.Tar, NameReading.Default, null, outDir, false, null, token));

        // RAR
        var rar = new RarSample().File("a.txt", "A").Save(_place.PathOf("pre.rar"));
        AssertPreCancel(RarExtractor.Extract(rar, NameReading.Default, null, outDir, false, null, token));

        // PE
        var pe = MinimalPe();
        AssertPreCancel(PeReader.Extract(pe, null, outDir, false, null, token));

        // NSIS
        var nsis = MinimalNsis();
        AssertPreCancel(NsisExtractor.Extract(nsis, null, outDir, false, null, token));

        // MsiExe
        var msiExe = MinimalMsiExe();
        AssertPreCancel(MsiExeReader.Extract(msiExe, null, outDir, false, null, token));

        // GZip (単体圧縮)
        var gz = MinimalGZip();
        AssertPreCancel(CompressedFile.Extract(gz, ArchiveFormat.GZip, null, outDir, false, null, token));

        // MSI & CAB
        var msiDir = _place.PathOf("msi-pre");
        Directory.CreateDirectory(msiDir);
        var msi = MsiSample.Create(msiDir);
        var cab = Path.Combine(msiDir, MsiSample.ExternalCab);
        AssertPreCancel(MsiReader.Extract(msi, null, outDir, false, null, token));
        AssertPreCancel(CabReader.Extract(cab, null, outDir, false, null, token));

        static void AssertPreCancel(ExtractResult result)
        {
            Assert.True(result.Cancelled);
            Assert.Equal(0, result.Extracted);
        }
    }

    // ------------------------------------------------------------------ 2. 空書庫・フォルダーのみ・リンクのみ・選択 0 件の中止

    [Fact]
    public void 空書庫やリンクのみ書庫や選択0件でも中止はCancelledになる()
    {
        var token = Cancelled();
        var emptySel = EntrySelection.From([], []);

        // 空 ZIP
        var emptyZip = _place.PathOf("empty.zip");
        using (var _ = ZipFile.Open(emptyZip, ZipArchiveMode.Create)) { }
        Assert.True(ArchiveExtractor.Extract(emptyZip, ArchiveFormat.Zip, NameReading.Default, null, _place.Output, false, null, token).Cancelled);

        // フォルダーのみ・リンクのみ ZIP / 暗号化 ZIP
        var linkZip = new ZipSample().Folder("d").Symlink("l", "d").Save(_place.PathOf("link-only.zip"));
        Assert.True(ArchiveExtractor.Extract(linkZip, ArchiveFormat.Zip, NameReading.Default, null, _place.Output, false, null, token).Cancelled);
        var linkEncZip = new ZipSample().Folder("d").Symlink("l", "d").Save(_place.PathOf("link-only-enc.zip"), "pass");
        Assert.True(ZipEncryption.Extract(linkEncZip, NameReading.Default, "pass", null, _place.Output, false, null, token).Cancelled);

        // リンクのみ・選択 0 件 7z
        var link7z = new SevenZipSample().Symlink("l", "x").Save(_place.PathOf("link-only.7z"));
        Assert.True(SharpArchiveExtractor.Extract(link7z, ArchiveFormat.SevenZip, NameReading.Default, null, _place.Output, false, null, token).Cancelled);
        Assert.True(SharpArchiveExtractor.Extract(link7z, ArchiveFormat.SevenZip, NameReading.Default, emptySel, _place.Output, false, null, token).Cancelled);

        // 空 tar・リンクのみ tar
        var emptyTar = new TarSample().Save(_place.PathOf("empty.tar"));
        Assert.True(SharpArchiveExtractor.Extract(emptyTar, ArchiveFormat.Tar, NameReading.Default, null, _place.Output, false, null, token).Cancelled);
        var linkTar = new TarSample().Symlink("l", "x").Save(_place.PathOf("link-only.tar"));
        Assert.True(SharpArchiveExtractor.Extract(linkTar, ArchiveFormat.Tar, NameReading.Default, null, _place.Output, false, null, token).Cancelled);

        // 空 RAR・選択 0 件単体圧縮
        var emptyRar = new RarSample().Save(_place.PathOf("empty.rar"));
        Assert.True(RarExtractor.Extract(emptyRar, NameReading.Default, null, _place.Output, false, null, token).Cancelled);

        var gz = MinimalGZip("zero.txt.gz");
        Assert.True(CompressedFile.Extract(gz, ArchiveFormat.GZip, new HashSet<string>(), _place.Output, false, null, token).Cancelled);
    }

    // ------------------------------------------------------------------ 3. 展開途中の中止 (Extracted と警告の保持)

    private sealed class SyncProgress(Action<ExtractProgress> onReport) : IProgress<ExtractProgress>
    {
        public void Report(ExtractProgress value) => onReport(value);
    }

    [Fact]
    public void 展開途中の中止で途中までの展開件数と警告を保持してCancelledを返す()
    {
        // ZIP (1 本実行になるよう 2 件目に同名衝突か順次で進捗を見て 1 件目で中止)
        {
            using var cts = new CancellationTokenSource();
            var zip = new ZipSample()
                .File("../evil.txt", "E")
                .File("a.txt", "AAA")
                .File("a.txt", "BBB") // 同名で 1 本実行にする
                .Save(_place.PathOf("mid.zip"));
            var result = ArchiveExtractor.Extract(
                zip, ArchiveFormat.Zip, NameReading.Default, null, _place.PathOf("out-zip"),
                overwrite: true,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
            Assert.Contains("../evil.txt", result.Rejected);
        }

        // 暗号化 ZIP
        {
            using var cts = new CancellationTokenSource();
            var zip = new ZipSample()
                .File("../evil.txt", "E")
                .File("a.txt", "AAA")
                .File("b.txt", "BBB")
                .Save(_place.PathOf("mid-enc.zip"), "pass");
            var result = ZipEncryption.Extract(
                zip, NameReading.Default, "pass", null, _place.PathOf("out-enc"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
            Assert.Contains("../evil.txt", result.Rejected);
        }

        // 7z (1 件目で中止、2 件目は展開しない)
        {
            using var cts = new CancellationTokenSource();
            var seven = new SevenZipSample()
                .File("../evil.txt", "E")
                .File("a.txt", "AAA")
                .File("b.txt", "BBB")
                .Save(_place.PathOf("mid.7z"));
            var result = SharpArchiveExtractor.Extract(
                seven, ArchiveFormat.SevenZip, NameReading.Default, null, _place.PathOf("out-7z"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
            Assert.Contains("../evil.txt", result.Rejected);
        }

        // tar (ファイル 1 件後に中止、後続ファイル・リンクは進めない)
        {
            using var cts = new CancellationTokenSource();
            var tar = new TarSample()
                .File("../evil.txt", "E")
                .File("a.txt", "AAA")
                .File("b.txt", "BBB")
                .Save(_place.PathOf("mid.tar"));
            var result = SharpArchiveExtractor.Extract(
                tar, ArchiveFormat.Tar, NameReading.Default, null, _place.PathOf("out-tar"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
            Assert.Contains("../evil.txt", result.Rejected);
        }

        // PE (1 区画展開後に中止)
        {
            using var cts = new CancellationTokenSource();
            var pe = MinimalPe("mid-pe.exe");
            var result = PeReader.Extract(
                pe, null, _place.PathOf("out-pe"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
        }

        // NSIS (1 ファイル展開後に中止)
        {
            using var cts = new CancellationTokenSource();
            var nsis = MinimalNsis("mid-nsis.exe");
            var result = NsisExtractor.Extract(
                nsis, null, _place.PathOf("out-nsis"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
        }

        // RAR (1 ファイル展開後に中止)
        {
            using var cts = new CancellationTokenSource();
            var rar = new RarSample()
                .File("../evil.txt", "E")
                .File("a.txt", "AAA")
                .File("b.txt", "BBB")
                .Save(_place.PathOf("mid.rar"));
            var result = RarExtractor.Extract(
                rar, NameReading.Default, null, _place.PathOf("out-rar"),
                overwrite: false,
                progress: new SyncProgress(_ => cts.Cancel()),
                cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Equal(1, result.Extracted);
            Assert.Contains(result.Rejected, static r => ArchivePath.Normalize(r) == "../evil.txt");
        }
    }

    [Fact]
    public void SevenZipでファイル展開後にリンク読み取り手前で中止してもCancelledになる()
    {
        using var cts = new CancellationTokenSource();
        var seven = new SevenZipSample()
            .File("a.txt", "AAA")
            .Symlink("l", "a.txt")
            .Save(_place.PathOf("mid-7z-link.7z"));

        var result = SharpArchiveExtractor.Extract(
            seven, ArchiveFormat.SevenZip, NameReading.Default, null, _place.PathOf("out-7z-link"),
            overwrite: false,
            progress: new SyncProgress(_ => cts.Cancel()),
            cancellationToken: cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(1, result.Extracted);
        Assert.Empty(result.LinkFailures);
    }

    [Fact]
    public void NsisExtractorのVisitはキャンセル時にOperationCanceledExceptionを投げる()
    {
        // 書庫検査 (ArchiveContentReader) 等が中止を受け取れるよう Visit 自体は例外で伝える (#445)
        var nsis = MinimalNsis("visit-nsis.exe");
        var layout = NsisReader.ReadLayout(nsis);
        Assert.Throws<OperationCanceledException>(() =>
            NsisExtractor.Visit(nsis, layout, layout.Files, static (_, _, _) => { }, Cancelled()));
    }
}
