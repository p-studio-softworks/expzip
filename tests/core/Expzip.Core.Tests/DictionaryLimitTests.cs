using System.Buffers.Binary;
using System.Text;
using Expzip.Archives;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Tests;

/// <summary>
/// 伸長に使う辞書の大きさの上限 (#514)。7z の見出しと RAR だけでなく、7z の本体、xz、NSIS でも伸長の前に断る。
/// </summary>
public sealed class DictionaryLimitTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string PathOf(string name) => Path.Combine(_root, name);

    // ------------------------------------------------------------------ 7z の本体

    [Theory]
    [InlineData("lzma2:40")] // 4 GB - 1
    [InlineData("lzma2:38")] // 3 GB
    [InlineData("lzma:2147483648")] // 2 GB
    public void 本体の辞書が大きすぎる7zは中身を読む前に断る(string method)
    {
        var archive = Build7z(method);

        var error = Assert.Throws<ArchiveTooLargeException>(
            () => SharpArchiveAccess.CheckSevenZipContent(archive, CancellationToken.None));
        Assert.Equal(ArchiveLimit.Memory, error.Limit);
    }

    [Fact]
    public void 本体の辞書が大きすぎる7zは何も書き出さずにメモリーが足りないと言う()
    {
        // 見出しの上限 (#294) と同じく、取り出しの全体を断る。理由は画面で「メモリーが足りません」になる
        var archive = Build7z("lzma2:40");
        var output = Directory.CreateDirectory(PathOf("out")).FullName;

        var error = Assert.Throws<ArchiveTooLargeException>(() => ArchiveExtractor.Extract(
            archive, ArchiveFormat.SevenZip, NameReading.Default, null, output, false, null, CancellationToken.None));

        Assert.Equal(ArchiveLimit.Memory, error.Limit);
        var reason = Localization.Strings.Reason(error);
        Assert.True(reason.Contains("メモリー", StringComparison.Ordinal) || reason.Contains("memory", StringComparison.Ordinal), reason);
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
    }

    [Fact]
    public void 本体の辞書が大きくても一覧は開ける()
    {
        // 一覧は本体を伸長しないので断らない。読むときにだけ確かめる
        var contents = ArchiveReader.Open(Build7z("lzma2:40"), NameReading.Default);

        Assert.Single(contents.Root.Files);
    }

    private string Build7z(string method)
    {
        var builder = new SevenZipBuilder { Crc = false };
        builder.Folder(method, [("a.txt", Encoding.ASCII.GetBytes("AAAA"))]);
        var path = PathOf($"{Guid.NewGuid():N}.7z");
        File.WriteAllBytes(path, builder.ToArray());
        return path;
    }

    // ------------------------------------------------------------------ xz

    [Fact]
    public void 辞書が上限より小さいxzはそのまま読める()
    {
        var data = Encoding.ASCII.GetBytes("hello, xz");
        var path = WriteXz(XzSample.Stream((12, data)));

        Assert.Equal(data, ReadXz(path));
    }

    [Fact]
    public void ブロックが2個のxzと繋げたxzも読める()
    {
        var a = Encoding.ASCII.GetBytes("first block");
        var b = Encoding.ASCII.GetBytes("second block!");
        var c = Encoding.ASCII.GetBytes("next stream");
        var path = WriteXz([.. XzSample.Stream((12, a), (12, b)), .. new byte[8], .. XzSample.Stream((12, c))]);

        var read = ReadXz(path);

        // SharpCompress が 2 本目の流れまで読むかによらず、1 本目は読める
        Assert.StartsWith(Encoding.ASCII.GetString([.. a, .. b]), Encoding.ASCII.GetString(read), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(38)]
    public void 後ろのブロックの辞書が大きすぎるxzは伸長する前に断る(byte property)
    {
        var path = WriteXz(XzSample.Stream((12, "AAAA"u8.ToArray()), (property, "BBBB"u8.ToArray())));

        var error = Assert.Throws<ArchiveTooLargeException>(() => CompressedFile.OpenContent(path, ArchiveFormat.Xz).Dispose());
        Assert.Equal(ArchiveLimit.Memory, error.Limit);
    }

    [Fact]
    public void 繋げた後ろの流れの辞書が大きすぎるxzも断る()
    {
        var path = WriteXz([.. XzSample.Stream((12, "AAAA"u8.ToArray())), .. XzSample.Stream((40, "BBBB"u8.ToArray()))]);

        Assert.Throws<ArchiveTooLargeException>(() => CompressedFile.OpenContent(path, ArchiveFormat.Xz).Dispose());
    }

    [Fact]
    public void 空の流れを大量に繋げたxzでもスタックを溢れさせずに最初の流れまでたどる()
    {
        // 空の流れは 1 本 32 バイト。ループの中で stackalloc していたころは、1 本ごとに
        // 22 バイトずつスタックが積み上がり、20 万本で 1 MB のスタックを超えて落ちていた
        var empty = XzSample.Stream();
        var many = new byte[empty.Length * 200_000];
        for (var offset = 0; offset < many.Length; offset += empty.Length)
        {
            empty.CopyTo(many, offset);
        }

        var path = WriteXz([.. XzSample.Stream((40, "AAAA"u8.ToArray())), .. many]);

        Assert.Throws<ArchiveTooLargeException>(() => CompressedFile.OpenContent(path, ArchiveFormat.Xz).Dispose());
    }

    [Fact]
    public void 辞書が大きすぎるtar_xzは読む前に断る()
    {
        var path = WriteXz(XzSample.Stream((40, new byte[1024])), "tar.xz");
        using var file = File.OpenRead(path);

        Assert.Throws<ArchiveTooLargeException>(() => SharpArchiveAccess.OpenTarReader(file, NameReading.Default).Dispose());
    }

    [Fact]
    public void tar_exeで作ったtar_xzは前と同じに読める()
    {
        // 本物のツールの索引とブロックの並びで、確かめが通ること
        var source = Directory.CreateDirectory(PathOf("src")).FullName;
        var text = string.Join('\n', Enumerable.Range(0, 3000).Select(i => $"line {i}: the quick brown fox"));
        File.WriteAllText(Path.Combine(source, "a.txt"), text);
        var archive = PathOf("real.tar.xz");
        var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
        {
            WorkingDirectory = source,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-cJf", archive, "a.txt" })
        {
            info.ArgumentList.Add(arg);
        }

        using (var process = System.Diagnostics.Process.Start(info)!)
        {
            Assert.True(process.WaitForExit(60_000), "tar.exe が終わらない");
            Assert.Equal(0, process.ExitCode);
        }

        var contents = ArchiveReader.Open(archive, NameReading.Default);

        Assert.Equal("a.txt", Assert.Single(contents.Root.Files).Name);
    }

    [Fact]
    public void 索引が合わないxzは壊れているとして断る()
    {
        var bytes = XzSample.Stream((12, "AAAA"u8.ToArray()));

        // 索引の件数を 2 件にする (ブロックは 1 個)
        bytes[^(12 + 8 - 1)] = 2;
        var path = WriteXz(bytes);

        Assert.Throws<DamagedDataException>(() => CompressedFile.OpenContent(path, ArchiveFormat.Xz).Dispose());
    }

    [Fact]
    public void 索引の件数が大きく偽られていても最初から大きなメモリーを取らない()
    {
        // 件数 400 万件 (1 件 2 バイトとして索引の長さに収まる)。中身は 0 なので、1 件目で壊れているとわかる。
        // 前は件数のぶん (8 バイト × 400 万 = 32 MB) を、読み始める前に取っていた
        const int count = 4_000_000;
        var indexLength = (2 * count) + 8;
        var bytes = new byte[12 + indexLength + 12];
        HeaderMagicTo(bytes);
        bytes[12] = 0x00;
        var position = 13;
        for (var value = (uint)count; ; value >>= 7)
        {
            if (value < 0x80)
            {
                bytes[position] = (byte)value;
                break;
            }

            bytes[position++] = (byte)(value | 0x80);
        }

        var footer = bytes.AsSpan(12 + indexLength);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..], (uint)((indexLength / 4) - 1));
        footer[10] = (byte)'Y';
        footer[11] = (byte)'Z';

        using var stream = new MemoryStream(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();

        Assert.Throws<DamagedDataException>(() => XzDictionary.Check(stream));

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"{allocated:N0} バイトを取った");
    }

    private static void HeaderMagicTo(byte[] bytes)
        => new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0x00, 0x00 }.CopyTo(bytes, 0);

    private string WriteXz(byte[] bytes, string extension = "xz")
    {
        var path = PathOf($"{Guid.NewGuid():N}.{extension}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] ReadXz(string path)
    {
        using var content = CompressedFile.OpenContent(path, ArchiveFormat.Xz);
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        return copy.ToArray();
    }

    // ------------------------------------------------------------------ NSIS

    [Fact]
    public void まとめ圧縮の辞書が大きすぎるNSISは伸長する前に断る()
    {
        var path = PathOf("solid.exe");
        using (var bw = new BinaryWriter(File.Create(path)))
        {
            bw.Write(0u);
            bw.Write(new byte[]
            {
                0xEF, 0xBE, 0xAD, 0xDE, (byte)'N', (byte)'u', (byte)'l', (byte)'l',
                (byte)'s', (byte)'o', (byte)'f', (byte)'t', (byte)'I', (byte)'n', (byte)'s', (byte)'t',
            });
            bw.Write(256u);
            bw.Write(0u);

            // LZMA の設定。辞書 2 GB
            bw.Write(new byte[] { 0x5D, 0x00, 0x00, 0x00, 0x80 });

            // 無圧縮のヘッダーとしては筋が通らない並び (0 で埋めると、空のヘッダーとして読めてしまう)
            bw.Write(Enumerable.Repeat((byte)0xFF, 512).ToArray());
        }

        var error = Assert.Throws<ArchiveTooLargeException>(() => NsisReader.ReadLayout(path));
        Assert.Equal(ArchiveLimit.Memory, error.Limit);
    }

    /// <summary>
    /// テストのための xz。LZMA2 の無圧縮の塊だけで作る。確かめの値は持たない。
    /// </summary>
    private static class XzSample
    {
        /// <summary>1 本の流れを作る。ブロックごとに、LZMA2 の設定の 1 バイトと中身を渡す。</summary>
        public static byte[] Stream(params (byte Property, byte[] Data)[] blocks)
        {
            var output = new MemoryStream();

            // 流れの見出し: しるし、旗 (確かめの値なし)、旗の CRC
            output.Write([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]);
            byte[] flags = [0x00, 0x00];
            output.Write(flags);
            output.Write(Crc(flags));

            var records = new List<(long Unpadded, long Size)>();
            foreach (var (property, data) in blocks)
            {
                // ブロックの見出し: 大きさ、旗 (フィルター 1 個)、LZMA2、設定の長さ、設定、詰め物、CRC
                byte[] header = [0x02, 0x00, 0x21, 0x01, property, 0x00, 0x00, 0x00];
                output.Write(header);
                output.Write(Crc(header));

                // LZMA2: 無圧縮の塊 (辞書を初期化)、終わりの印
                var packed = new MemoryStream();
                packed.WriteByte(0x01);
                packed.WriteByte((byte)((data.Length - 1) >> 8));
                packed.WriteByte((byte)(data.Length - 1));
                packed.Write(data);
                packed.WriteByte(0x00);
                output.Write(packed.ToArray());

                var unpadded = header.Length + 4 + packed.Length;
                output.Write(new byte[(4 - (unpadded % 4)) % 4]);
                records.Add((unpadded, data.Length));
            }

            // 索引
            var index = new MemoryStream();
            index.WriteByte(0x00);
            Number(index, (ulong)records.Count);
            foreach (var (unpadded, size) in records)
            {
                Number(index, (ulong)unpadded);
                Number(index, (ulong)size);
            }

            index.Write(new byte[(4 - (index.Length % 4)) % 4]);
            var indexBytes = index.ToArray();
            output.Write(indexBytes);
            output.Write(Crc(indexBytes));

            // 流れの終わり: CRC、索引の大きさ、旗、しるし
            var backward = new byte[6];
            BinaryPrimitives.WriteUInt32LittleEndian(backward, (uint)(((indexBytes.Length + 4) / 4) - 1));
            output.Write(Crc(backward));
            output.Write(backward);
            output.Write("YZ"u8);

            return output.ToArray();
        }

        private static byte[] Crc(byte[] data)
        {
            var crc = new Crc32();
            crc.Update(data);
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)crc.Value);
            return bytes;
        }

        private static void Number(Stream stream, ulong value)
        {
            while (value >= 0x80)
            {
                stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }

            stream.WriteByte((byte)value);
        }
    }
}
