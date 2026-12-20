using System.Buffers.Binary;
using System.Diagnostics;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 細工した MSI が入った exe を開いても、割り当て表を辿り続けず、すぐに止まること (#503)。
/// </summary>
public sealed class MsiExeLimitTests : IDisposable
{
    private const uint Free = 0xFFFFFFFF;
    private const uint EndOfChain = 0xFFFFFFFE;
    private const int SectorSize = 512;

    private static readonly byte[] Signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static readonly byte[] MsiClsid =
        [0x84, 0x10, 0x0C, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 消せないものは一時フォルダーに残るだけ
        }
    }

    [Fact]
    public void 割り当て表が同じ区画を二度指すと壊れているとして止める()
    {
        // 割り当て表の区画として、区画 1 を 2 回書く
        var exe = MakeExe(Msi(fatCount: 2, difat: EndOfChain, headerFat: [1, 1], sectors: 2));

        Assert.Throws<InvalidDataException>(() => MsiExeReader.Find(exe));
        Assert.False(MsiExeReader.IsMsiExe(exe));
    }

    [Fact]
    public void 割り当て表の続きの鎖が輪になっていると壊れているとして止める()
    {
        // 鎖の区画 2 が自分を指す。中身は空なので、前は同じ区画を 10 万回読み直していた
        var sectors = new byte[3][];
        sectors[2] = new byte[SectorSize];
        sectors[2].AsSpan().Fill(0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(sectors[2].AsSpan(SectorSize - 4), 2);

        var exe = MakeExe(Msi(fatCount: 2, difat: 2, headerFat: [1], sectors: 3, contents: sectors));

        var watch = Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => MsiExeReader.Find(exe));
        Assert.False(MsiExeReader.IsMsiExe(exe));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"止まるまで {watch.Elapsed}");
    }

    [Fact]
    public void 割り当て表がファイルに収まらない数なら読む前に断る()
    {
        var msi = Msi(fatCount: 1_000_000, difat: EndOfChain, headerFat: [1], sectors: 2);
        using var stream = new CountingStream(msi);

        var length = MsiExeReader.MsiLength(stream, 0, new MsiExeReader.ReadBudget(long.MaxValue), CancellationToken.None);

        Assert.Null(length);
        Assert.Equal(512, stream.BytesRead);
    }

    [Fact]
    public void しるしが並んでいても見出しを読む量の上限で止める()
    {
        // 見出しだけを 3 MiB 並べる。見出し 1 個ごとに、見出しと次の見出し (根の項目の区画として読む) の 2 個分を読む
        var header = Msi(fatCount: 1, difat: EndOfChain, headerFat: [Free], sectors: 0);
        var overlay = new byte[3 * 1024 * 1024];
        for (var at = 0; at + header.Length <= overlay.Length; at += header.Length)
        {
            header.CopyTo(overlay, at);
        }

        var exe = MakeExe(overlay);

        var watch = Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => MsiExeReader.Find(exe));
        Assert.Equal(ArchiveFormat.Pe, ArchiveFormats.Detect(exe));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"止まるまで {watch.Elapsed}");
    }

    [Fact]
    public void 正しい形の_MSI_は今までどおり見つける()
    {
        // 割り当て表は区画 1。区画 0 (根の項目) と区画 1 (割り当て表) が使われている
        var sectors = new byte[2][];
        sectors[1] = new byte[SectorSize];
        sectors[1].AsSpan().Fill(0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(sectors[1], EndOfChain);
        BinaryPrimitives.WriteUInt32LittleEndian(sectors[1].AsSpan(4), 0xFFFFFFFD);

        var msi = Msi(fatCount: 1, difat: EndOfChain, headerFat: [1], sectors: 2, contents: sectors);
        var exe = MakeExe([.. msi, .. new byte[1000]]);

        var found = Assert.Single(MsiExeReader.Find(exe));
        Assert.Equal(512 + 2 * SectorSize, found.Length);
        Assert.Equal(ArchiveFormat.MsiExe, ArchiveFormats.Detect(exe));
    }

    [Fact]
    public void 中身を見ている間も中断できる()
    {
        var exe = MakeExe(new byte[1024]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveFormats.Detect(exe, cancellation.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => MsiExeReader.Find(exe, cancellationToken: cancellation.Token));
    }

    /// <summary>OLE 複合ファイルの見出しと区画。区画 0 は根の項目で、種類の番号は MSI 本体。</summary>
    private static byte[] Msi(uint fatCount, uint difat, uint[] headerFat, int sectors, byte[]?[]? contents = null)
    {
        var data = new byte[512 + sectors * SectorSize];
        Signature.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x1E), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x2C), fatCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x30), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x44), difat);
        for (var i = 0; i < 109; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x4C + i * 4), i < headerFat.Length ? headerFat[i] : Free);
        }

        if (sectors > 0)
        {
            MsiClsid.CopyTo(data, 512 + 0x50);
        }

        for (var i = 1; i < sectors; i++)
        {
            contents?[i]?.CopyTo(data, 512 + i * SectorSize);
        }

        return data;
    }

    /// <summary>exe の後ろに付け足して、MSI が入った exe の形にする。</summary>
    private string MakeExe(byte[] overlay)
    {
        var (image, _) = PeSample.Build([new PeSample.Section(".text", 0x1000, new byte[16])]);
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, [.. image, .. overlay]);
        return path;
    }

    /// <summary>読んだ量を数える流れ。</summary>
    /// <remarks>
    /// MemoryStream を継ぐと、Span で読んでも配列で読む関数を通るので、そこだけで数える。
    /// </remarks>
    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }
    }
}
