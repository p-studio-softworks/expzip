using System.Buffers.Binary;
using System.IO;

namespace Expzip.Archives;

/// <summary>
/// xz の伸長を始める前に、すべてのブロックの辞書の大きさを確かめる (#514)。
/// </summary>
/// <remarks>
/// <para>
/// SharpCompress はブロックごとに、見出しに書かれた LZMA2 の辞書をそのまま確保する (最大 4 GB)。
/// 2 個目以降のブロックの見出しは、前のブロックを伸長しないと位置が分からない (見出しに圧縮後の大きさが無いことがある)。
/// そこで、末尾の索引からブロックの位置を求めて、見出しだけを読む。
/// </para>
/// <para>
/// 索引とブロックの並びが合わないものは壊れているとして断る。xz の決まりでは索引は必ずあり、
/// SharpCompress も最後に読む。いくつか繋げたもの (cat a.xz b.xz) と、間の 0 の詰め物にも対応する。
/// </para>
/// </remarks>
internal static class XzDictionary
{
    private const int StreamHeaderLength = 12;
    private const int StreamFooterLength = 12;
    private const byte Lzma2Filter = 0x21;

    private static ReadOnlySpan<byte> HeaderMagic => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    /// <summary>
    /// 今の位置から終わりまでの xz を確かめる。読む位置は元に戻す。読み取りと移動ができない流れは確かめない。
    /// </summary>
    /// <exception cref="ArchiveTooLargeException">辞書が上限を超えている場合。</exception>
    /// <exception cref="DamagedDataException">索引とブロックの並びが合わない場合。</exception>
    public static void Check(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return;
        }

        var start = stream.Position;
        try
        {
            Walk(stream, start);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            throw new DamagedDataException(ex);
        }
        finally
        {
            stream.Position = start;
        }
    }

    private static void Walk(Stream stream, long start)
    {
        var end = stream.Length;
        // ループの中で stackalloc すると、流れの数だけスタックが積み上がる。
        // 小さな流れを大量に繋いだファイルでスタックを溢れさせないよう、ここで 1 回だけ取る
        Span<byte> four = stackalloc byte[4];
        Span<byte> footer = stackalloc byte[StreamFooterLength];
        Span<byte> magic = stackalloc byte[6];

        // 後ろから 1 本ずつたどる
        while (end > start)
        {
            // 流れの後ろの詰め物 (0 が 4 バイト単位で並ぶ)
            if ((end - start) % 4 != 0)
            {
                throw new InvalidDataException();
            }

            stream.Position = end - 4;
            stream.ReadExactly(four);
            if (BinaryPrimitives.ReadUInt32LittleEndian(four) == 0)
            {
                end -= 4;
                continue;
            }

            if (end - start < StreamHeaderLength + StreamFooterLength)
            {
                throw new InvalidDataException();
            }

            stream.Position = end - StreamFooterLength;
            stream.ReadExactly(footer);
            if (footer[10] != (byte)'Y' || footer[11] != (byte)'Z')
            {
                throw new InvalidDataException();
            }

            var indexLength = ((long)BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) + 1) * 4;
            var indexStart = end - StreamFooterLength - indexLength;
            if (indexStart < start + StreamHeaderLength)
            {
                throw new InvalidDataException();
            }

            var blocks = ReadIndex(stream, indexStart, indexLength);

            var blocksLength = 0L;
            foreach (var unpadded in blocks)
            {
                blocksLength = checked(blocksLength + Pad(unpadded));
            }

            var streamStart = indexStart - blocksLength - StreamHeaderLength;
            if (streamStart < start)
            {
                throw new InvalidDataException();
            }

            stream.Position = streamStart;
            stream.ReadExactly(magic);
            if (!magic.SequenceEqual(HeaderMagic))
            {
                throw new InvalidDataException();
            }

            var position = streamStart + StreamHeaderLength;
            foreach (var unpadded in blocks)
            {
                CheckBlockHeader(stream, position, unpadded);
                position += Pad(unpadded);
            }

            end = streamStart;
        }
    }

    /// <summary>索引を読み、ブロックごとの詰め物を除いた大きさを返す。</summary>
    private static List<long> ReadIndex(Stream stream, long indexStart, long indexLength)
    {
        // 索引のほかに置き場所の無い大きさは、書庫の大きさで抑えられている。それでも配列を一度に作らない
        stream.Position = indexStart;
        var reader = new BoundedStream(stream, indexLength);

        if (reader.ReadByte() != 0)
        {
            throw new InvalidDataException();
        }

        var count = ReadNumber(reader);

        // 1 件は少なくとも 2 バイト。索引の長さより多くは無い
        if (count > (ulong)indexLength / 2)
        {
            throw new InvalidDataException();
        }

        // 件数は索引の長さで抑えてあるが、偽の大きな索引で最初から大きく取らせない。足りなければ List が広げる
        var blocks = new List<long>((int)Math.Min(count, 1024));
        for (var i = 0UL; i < count; i++)
        {
            var unpadded = ReadNumber(reader);
            ReadNumber(reader);

            // 見出し (最小 8 バイト) と CRC の欄を含むので 5 より小さいことは無い
            if (unpadded < 5 || unpadded > long.MaxValue / 2)
            {
                throw new InvalidDataException();
            }

            blocks.Add((long)unpadded);
        }

        return blocks;
    }

    /// <summary>ブロックの見出しを読み、LZMA2 の辞書の大きさを確かめる。</summary>
    private static void CheckBlockHeader(Stream stream, long position, long unpadded)
    {
        stream.Position = position;
        var first = stream.ReadByte();
        if (first <= 0)
        {
            throw new InvalidDataException();
        }

        var headerLength = (first + 1) * 4;
        if (headerLength > unpadded)
        {
            throw new InvalidDataException();
        }

        var header = new byte[headerLength - 1];
        stream.ReadExactly(header);
        var reader = new MemoryStream(header, 0, header.Length - 4);

        var flags = reader.ReadByte();
        if ((flags & 0x3C) != 0)
        {
            throw new InvalidDataException();
        }

        if ((flags & 0x40) != 0)
        {
            ReadNumber(reader);
        }

        if ((flags & 0x80) != 0)
        {
            ReadNumber(reader);
        }

        var filters = (flags & 0x03) + 1;
        for (var i = 0; i < filters; i++)
        {
            var id = ReadNumber(reader);
            var length = ReadNumber(reader);
            if (length > (ulong)(reader.Length - reader.Position))
            {
                throw new InvalidDataException();
            }

            var properties = new byte[(int)length];
            reader.ReadExactly(properties);

            if (id == Lzma2Filter && properties.Length >= 1)
            {
                ArchiveLimits.CheckDictionary(ArchiveLimits.Lzma2Dictionary(properties[0]));
            }
        }
    }

    private static long Pad(long unpadded) => checked((unpadded + 3) & ~3L);

    /// <summary>xz の可変長の数 (下位から 7 ビットずつ、最大 9 バイト)。</summary>
    private static ulong ReadNumber(Stream stream)
    {
        var value = 0UL;
        for (var i = 0; i < 9; i++)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                throw new EndOfStreamException();
            }

            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException();
    }
}
