using System.Text;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 1 個が壊れていても、後ろの無事なファイルは取り出せる (#547、SPEC 4.3)。
/// SharpCompress 0.51.0 は、読む途中で失敗した項目を閉じると読み手ごと止めるので、先頭から順に読む書庫で確かめる。
/// </summary>
public sealed class DamagedItemTests : IDisposable
{
    private static readonly (string Name, byte[] Data)[] First =
    [
        ("a.txt", Encoding.ASCII.GetBytes("first file")),
        ("b.bin", Random(5_000, 1)),
        ("c.txt", Encoding.ASCII.GetBytes("third file")),
    ];

    private static readonly (string Name, byte[] Data)[] Second =
    [
        ("d.txt", Encoding.ASCII.GetBytes("fourth file")),
        ("e.bin", Random(5_000, 2)),
    ];

    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    private string Output => Path.Combine(_root, "out");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void 七zの塊の途中の項目のCRCが合わなくても後ろの項目は取り出せる()
    {
        // 圧縮しない塊の b.bin の 1 バイトを変える。伸長は失敗せず、CRC だけが合わない
        var bytes = new SevenZipBuilder().Folder("copy", First).Folder("copy", Second).ToArray();
        bytes[32 + First[0].Data.Length + 100] ^= 0xFF;
        var archive = Save("crc.7z", bytes);

        AssertOnly(archive, ArchiveFormat.SevenZip, ["b.bin"], [First[0], First[2], .. Second]);
    }

    [Fact]
    public void 七zの塊の伸長に失敗しても次の塊は取り出せる()
    {
        // 1 つ目の Deflate の塊を、頭から壊す
        var bytes = new SevenZipBuilder().Folder("deflate", First).Folder("deflate", Second).ToArray();
        for (var i = 0; i < 16; i++)
        {
            bytes[32 + i] = 0xFF;
        }

        var archive = Save("deflate.7z", bytes);

        AssertOnly(archive, ArchiveFormat.SevenZip, ["a.txt", "b.bin", "c.txt"], Second);
    }

    [Theory]
    [InlineData("Rar.solid.rar", 16875)]
    [InlineData("Rar5.solid.rar", 13135)]
    public void まとめて圧縮したRARの途中の項目のCRCが合わなくても後ろの項目は取り出せる(string name, int offset)
    {
        // exe\test.exe の圧縮データの 1 バイトを変える。後ろの jpg\test.jpg の中身には影響しない場所
        var good = Path.Combine(AppContext.BaseDirectory, "Samples", "Rar", name);
        var bytes = File.ReadAllBytes(good);
        bytes[offset] ^= 0x55;
        var archive = Save(name, bytes);

        var whole = Path.Combine(_root, "whole");
        Assert.Empty(Extract(good, ArchiveFormat.Rar, whole).Failed);
        var expected = Directory.EnumerateFiles(whole, "*", SearchOption.AllDirectories)
            .Select(p => (Name: Path.GetRelativePath(whole, p), Data: File.ReadAllBytes(p)))
            .Where(static f => Path.GetFileName(f.Name) != "test.exe").ToArray();
        Assert.Equal(2, expected.Length);

        AssertOnly(archive, ArchiveFormat.Rar, [Path.Combine("exe", "test.exe")], expected);
    }

    [Fact]
    public void 途中で切れたtarは切れる前のファイルを一覧に出して取り出せる()
    {
        var full = new TarSample().File("a.txt", "first").File("big.txt", new string('B', 4096)).File("z.txt", "last")
            .Save(Path.Combine(_root, "full.tar"));

        // a.txt (512 + 512) と big.txt の見出し (512) のあと、中身の途中で切る
        var archive = Save("cut.tar", File.ReadAllBytes(full)[..2560]);

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        Assert.Equal(["a.txt", "big.txt"], contents.Root.Files.Select(static f => f.FullPath).Order());

        AssertOnly(archive, ArchiveFormat.Tar, ["big.txt"], [("a.txt", Encoding.ASCII.GetBytes("first"))]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 末尾の照合の値だけが壊れたtar_gzはファイルを取り出して壊れていると知らせる(bool cut)
    {
        var full = new TarSample().File("a.txt", "first").File("z.txt", "last").Save(Path.Combine(_root, "full.tar"));
        using var packed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(
                   packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(File.ReadAllBytes(full));
        }

        // 末尾の 8 バイトが CRC32 と大きさ
        var bytes = packed.ToArray();
        bytes[^8] ^= 0xFF;
        var archive = Save("sum.tar.gz", cut ? bytes[..^4] : bytes);

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        Assert.Equal(["a.txt", "z.txt"], contents.Root.Files.Select(static f => f.FullPath).Order());

        var result = Extract(archive, ArchiveFormat.Tar, Output);
        Assert.Equal(2, result.Extracted);
        Assert.Equal("sum.tar.gz", Assert.Single(result.Failed).Name);
        Assert.Equal("first", File.ReadAllText(Path.Combine(Output, "a.txt")));
        Assert.Equal("last", File.ReadAllText(Path.Combine(Output, "z.txt")));
    }

    /// <summary>圧縮したデータの途中が壊れた tar.gz は、読めたところまでの一覧を黙って出さずに、開くときに断る (#167)。</summary>
    [Fact]
    public void 圧縮したデータの途中が壊れたtar_gzは開けない()
    {
        var full = new TarSample().File("memo.txt", string.Concat(Enumerable.Repeat("hello ", 2000)))
            .Save(Path.Combine(_root, "full.tar"));
        int second;
        using var packed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(
                   packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            //見出しの 512 バイトで塊を区切り、その次の塊の頭を、あり得ない塊の種類 (3) にする
            var tar = File.ReadAllBytes(full);
            gzip.Write(tar, 0, 512);
            gzip.Flush();
            second = (int)packed.Length;
            gzip.Write(tar, 512, tar.Length - 512);
        }

        var bytes = packed.ToArray();
        bytes[second] = 0xFF;
        var archive = Save("middle.tar.gz", bytes);

        Assert.Throws<DamagedDataException>(
            () => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None));
    }

    [Fact]
    public void 最初の項目より前で切れたtarは開けない()
    {
        var full = new TarSample().File("a.txt", "first").Save(Path.Combine(_root, "full.tar"));
        var archive = Save("head.tar", File.ReadAllBytes(full)[..300]);

        Assert.ThrowsAny<Exception>(() => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None));
    }

    /// <summary>
    /// SharpCompress 0.51.0 は、途中に ZIP があるファイルも ZIP と見分ける。ZIP を入れた tar と 7z を、中の ZIP として読まない。
    /// </summary>
    [Theory]
    [InlineData("in.tar")]
    [InlineData("in.tar.gz")]
    [InlineData("in.tar.bz2")]
    [InlineData("in.7z")]
    public void ZIPを圧縮せずに入れた書庫は外側の書庫として読む(string name)
    {
        var files = new (string Name, byte[] Data)[] { ("inner.zip", Zip()), ("z.txt", Encoding.ASCII.GetBytes("last")) };
        var format = name.EndsWith(".7z", StringComparison.Ordinal) ? ArchiveFormat.SevenZip : ArchiveFormat.Tar;
        var archive = Save(name, format == ArchiveFormat.SevenZip
            ? new SevenZipBuilder().Folder("copy", files).ToArray()
            : Tar(files, Path.GetExtension(name)));

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        Assert.Equal(["inner.zip", "z.txt"], contents.Root.Files.Select(static f => f.FullPath).Order());

        AssertOnly(archive, format, [], files);
    }

    /// <summary>しるしが壊れた 7z は、見出しの確かめを通らないので、SharpCompress が読めても開かない。</summary>
    [Fact]
    public void しるしが壊れた7zは開かない()
    {
        var bytes = new SevenZipBuilder().Folder("copy", First).ToArray();
        bytes[4] ^= 0x55;
        var archive = Save("sign.7z", bytes);

        Assert.Throws<DamagedDataException>(() => SharpArchiveAccess.OpenSevenZip(archive));
        Assert.ThrowsAny<Exception>(() => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("junk.tar")]
    [InlineData("junk.7z")]
    public void 書庫でないファイルの途中にZIPがあっても開かない(string name)
    {
        var archive = Save(name, [.. Enumerable.Repeat((byte)'x', 700), .. Zip()]);

        Assert.ThrowsAny<Exception>(() => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None));
    }

    private static byte[] Zip()
    {
        using var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("memo.txt").Open();
            entry.Write("memo"u8);
        }

        return stream.ToArray();
    }

    private static byte[] Tar((string Name, byte[] Data)[] files, string extension)
    {
        var stream = new MemoryStream();
        using (Stream packed = extension switch
               {
                   ".gz" => new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.NoCompression),
                   ".bz2" => SharpCompress.Compressors.BZip2.BZip2Stream.Create(
                       stream, SharpCompress.Compressors.CompressionMode.Compress, decompressConcatenated: false),
                   _ => stream,
               })
        using (var tar = new System.Formats.Tar.TarWriter(packed, System.Formats.Tar.TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                tar.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data),
                });
            }
        }

        return stream.ToArray();
    }

    /// <summary>展開でもハッシュ値の読み方でも、壊れた項目だけが失敗し、残りは元と同じ中身になる。</summary>
    private void AssertOnly(
        string archive, ArchiveFormat format, string[] damaged, IReadOnlyCollection<(string Name, byte[] Data)> intact)
    {
        var result = Extract(archive, format, Output);

        Assert.Equal(damaged.Select(Slash).Order(), result.Failed.Select(static f => Slash(f.Name)).Order());
        Assert.All(result.Failed, static f => Assert.Equal(
            Strings.Reason(new DamagedDataException(new InvalidDataException())), f.Reason));
        Assert.Equal(
            intact.Select(static f => Slash(f.Name)).Order(),
            Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories)
                .Select(p => Slash(Path.GetRelativePath(Output, p))).Order());
        Assert.All(intact, f => Assert.Equal(f.Data, File.ReadAllBytes(Path.Combine(Output, f.Name))));

        var read = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var failed = new List<string>();
        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        ArchiveContentReader.Visit(archive, contents, null, item =>
        {
            try
            {
                using var stream = ArchiveContentReader.OpenChecked(item);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                read[Slash(item.Name)] = copy.ToArray();
            }
            catch (DamagedDataException)
            {
                failed.Add(Slash(item.Name));
            }
        }, CancellationToken.None);
        Assert.Equal(damaged.Select(Slash).Order(), failed.Order());
        Assert.Equal(intact.Count, read.Count);
        Assert.All(intact, f => Assert.Equal(f.Data, read[Slash(f.Name)]));
    }

    private static string Slash(string name) => name.Replace('\\', '/');

    private static ExtractResult Extract(string archive, ArchiveFormat format, string output)
    {
        Directory.CreateDirectory(output);
        return ArchiveExtractor.Extract(
            archive, format, NameReading.Default, null, output, false, null, CancellationToken.None);
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
