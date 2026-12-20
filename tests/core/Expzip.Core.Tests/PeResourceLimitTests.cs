using System.Buffers.Binary;
using System.Diagnostics;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 細工した exe / dll を開いても、部品を直すのに使うメモリが予算を超えないこと (#505)。
/// </summary>
public sealed class PeResourceLimitTests : IDisposable
{
    private const uint ResourceRva = 0x1000;
    private const int Bitmap = 2;
    private const int Icon = 3;
    private const int GroupIcon = 14;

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
    public void 同じ範囲を何度も指すビットマップは一度だけ直す()
    {
        // 1 MB のビットマップを 3,000 個の部品が指す。前は 3,000 個それぞれを直して 3 GB を使った
        const int count = 3000;
        var leaves = Enumerable.Range(1, count).Select(static n => new Leaf(Bitmap, n, 0, 0)).ToList();
        var exe = MakeExe(leaves, [Dib(1024 * 1024)]);

        var items = PeReader.ReadLayout(exe);

        var bitmaps = items.Where(static i => i.Path.StartsWith(".rsrc/BITMAP/", StringComparison.Ordinal)).ToList();
        Assert.Equal(count, bitmaps.Count);
        Assert.All(bitmaps, static b => Assert.EndsWith(".bmp", b.Path, StringComparison.Ordinal));
        Assert.Single(bitmaps.Select(static b => (object?)b.Content).Distinct(ReferenceEqualityComparer.Instance));
    }

    [Fact]
    public void 同じ絵を何度も指すアイコンの目録は予算を超えたら組み立てない()
    {
        // 目録の 65,535 件がすべて 1 MB の同じ絵を指す。組み立てると 64 GB になる
        const int entries = ushort.MaxValue;
        var group = new byte[6 + entries * 14];
        BinaryPrimitives.WriteUInt16LittleEndian(group.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(group.AsSpan(4), entries);
        for (var i = 0; i < entries; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(group.AsSpan(6 + i * 14 + 12), 1);
        }

        var exe = MakeExe([new Leaf(GroupIcon, 1, 0, 0), new Leaf(Icon, 1, 0, 1)], [group, new byte[1024 * 1024]]);

        var watch = Stopwatch.StartNew();
        var items = PeReader.ReadLayout(exe);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"読み終わるまで {watch.Elapsed}");
        Assert.DoesNotContain(items, static i => i.Path.EndsWith(".ico", StringComparison.Ordinal));

        // 目録はそのままの中身で出る。組み立てなかったので、絵も単独で出る
        var icons = items.Where(static i => i.Path.StartsWith(".rsrc/ICON/", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, icons.Count);
        Assert.All(icons, static i => Assert.Null(i.Content));
        Assert.Contains(icons, i => i.Length == group.Length);
    }

    [Fact]
    public void 予算を超えた部品はそのままの中身で出す()
    {
        // 100,000 バイトのビットマップ 3 個。1 個を直すと、読む分と直した結果で 200,014 バイトを使う
        const int size = 100_000;
        var data = new byte[size * 3];
        for (var i = 0; i < 3; i++)
        {
            Dib(size).CopyTo(data, i * size);
        }

        var resources = Enumerable.Range(0, 3)
            .Select(static i => new PeReader.Resource(
                new PeReader.ResourceKey(Bitmap, null), new PeReader.ResourceKey(i + 1, null), 0, (long)i * size, size))
            .ToList();

        using var stream = new MemoryStream(data, writable: false);
        var items = PeResources.Arrange(stream, resources, [], maxConverted: 64 * 1024 * 1024,
            maxConvertedTotal: 450_000, CancellationToken.None).ToList();

        Assert.Equal([".rsrc/BITMAP/1.bmp", ".rsrc/BITMAP/2.bmp", ".rsrc/BITMAP/3"], items.Select(static i => i.Path));
        Assert.NotNull(items[1].Content);
        Assert.Null(items[2].Content);
        Assert.Equal(2L * size, items[2].Offset);
    }

    /// <summary>部品の木の葉 1 個。<paramref name="Blob"/> は中身の番号。</summary>
    private sealed record Leaf(int Type, int Name, int Language, int Blob);

    /// <summary>頭の省かれたビットマップ (24 ビット、色の表なし)。</summary>
    private static byte[] Dib(int size)
    {
        var dib = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 24);
        return dib;
    }

    /// <summary>部品の木を入れた exe を作る。木は 種類 → 名前 → 言語 の 3 段。</summary>
    private string MakeExe(IReadOnlyList<Leaf> leaves, IReadOnlyList<byte[]> blobs)
    {
        var section = ResourceSection(leaves, blobs);
        var (image, _) = PeSample.Build([new PeSample.Section(".rsrc", ResourceRva, section)], ResourceRva);
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, image);
        return path;
    }

    private static byte[] ResourceSection(IReadOnlyList<Leaf> leaves, IReadOnlyList<byte[]> blobs)
    {
        var types = leaves.GroupBy(static l => l.Type).OrderBy(static g => g.Key)
            .Select(static t => (t.Key, Names: t.GroupBy(static l => l.Name).OrderBy(static g => g.Key).ToList()))
            .ToList();

        // 1 回目で位置を決める。段、葉の中身の置き場所 (16 バイト)、中身の順に並べる
        var at = 16 + types.Count * 8;
        var typeAt = new List<int>();
        foreach (var type in types)
        {
            typeAt.Add(at);
            at += 16 + type.Names.Count * 8;
        }

        var nameAt = new List<int>();
        foreach (var name in types.SelectMany(static t => t.Names))
        {
            nameAt.Add(at);
            at += 16 + name.Count() * 8;
        }

        var entryAt = at;
        at += leaves.Count * 16;

        var blobAt = new int[blobs.Count];
        for (var i = 0; i < blobs.Count; i++)
        {
            at = (at + 3) & ~3;
            blobAt[i] = at;
            at += blobs[i].Length;
        }

        var section = new byte[at];
        var entry = 0;
        var nameIndex = 0;

        WriteDirectory(0, types.Select((t, i) => (t.Key, (uint)typeAt[i] | 0x8000_0000)));
        for (var t = 0; t < types.Count; t++)
        {
            var names = types[t].Names;
            WriteDirectory(typeAt[t], names.Select((n, i) => (n.Key, (uint)nameAt[nameIndex + i] | 0x8000_0000)));

            foreach (var name in names)
            {
                var languages = new List<(int, uint)>();
                foreach (var leaf in name)
                {
                    var data = entryAt + entry * 16;
                    BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(data), ResourceRva + (uint)blobAt[leaf.Blob]);
                    BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(data + 4), (uint)blobs[leaf.Blob].Length);
                    languages.Add((leaf.Language, (uint)data));
                    entry++;
                }

                WriteDirectory(nameAt[nameIndex++], languages);
            }
        }

        for (var i = 0; i < blobs.Count; i++)
        {
            blobs[i].CopyTo(section, blobAt[i]);
        }

        return section;

        void WriteDirectory(int offset, IEnumerable<(int Id, uint Target)> items)
        {
            var list = items.ToList();
            BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(offset + 14), (ushort)list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(offset + 16 + i * 8), (uint)list[i].Id);
                BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(offset + 16 + i * 8 + 4), list[i].Target);
            }
        }
    }
}
