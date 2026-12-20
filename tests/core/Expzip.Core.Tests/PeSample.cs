using System.Buffers.Binary;
using System.Text;

namespace Expzip.Tests;

/// <summary>
/// テストのための、いちばん小さな exe (PE 形式) を組み立てる (#503、#505、#506)。動かせる exe ではない。
/// </summary>
internal static class PeSample
{
    /// <summary>区画を置く位置の区切り。</summary>
    private const int FileAlignment = 0x200;

    /// <summary>区画 1 個。</summary>
    /// <param name="Name">名前 (8 バイトまで)。</param>
    /// <param name="Rva">読み込まれたときの位置。</param>
    /// <param name="Data">中身。</param>
    public sealed record Section(string Name, uint Rva, byte[] Data);

    /// <summary>exe を組み立てる。</summary>
    /// <param name="sections">区画。並べた順に置く。</param>
    /// <param name="resourceRva">部品の木の位置。0 なら部品なし。</param>
    /// <returns>exe の中身と、区画ごとのファイルの中の位置。</returns>
    public static (byte[] Image, int[] RawPointers) Build(IReadOnlyList<Section> sections, uint resourceRva = 0)
    {
        const int peAt = 0x40;
        const int optionalSize = 224;
        var tableAt = peAt + 24 + optionalSize;
        var dataAt = Align(tableAt + sections.Count * 40);

        var pointers = new int[sections.Count];
        var end = dataAt;
        for (var i = 0; i < sections.Count; i++)
        {
            pointers[i] = end;
            end += Align(sections[i].Data.Length);
        }

        var image = new byte[end];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), peAt);

        "PE\0\0"u8.CopyTo(image.AsSpan(peAt));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peAt + 4), 0x14C);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peAt + 6), (ushort)sections.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(peAt + 20), optionalSize);

        // 32 ビットの形。置き場所の表 (データディレクトリ) は 16 個
        var optional = image.AsSpan(peAt + 24, optionalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(optional, 0x10B);
        BinaryPrimitives.WriteUInt32LittleEndian(optional[92..], 16);
        if (resourceRva != 0)
        {
            var resource = sections.First(s => s.Rva == resourceRva);
            BinaryPrimitives.WriteUInt32LittleEndian(optional[(96 + 2 * 8)..], resourceRva);
            BinaryPrimitives.WriteUInt32LittleEndian(optional[(96 + 2 * 8 + 4)..], (uint)resource.Data.Length);
        }

        for (var i = 0; i < sections.Count; i++)
        {
            var entry = image.AsSpan(tableAt + i * 40, 40);
            Encoding.ASCII.GetBytes(sections[i].Name).CopyTo(entry);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)sections[i].Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], sections[i].Rva);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[16..], (uint)Align(sections[i].Data.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], (uint)pointers[i]);
            sections[i].Data.CopyTo(image, pointers[i]);
        }

        return (image, pointers);
    }

    private static int Align(int value) => (value + FileAlignment - 1) / FileAlignment * FileAlignment;
}
