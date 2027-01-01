using System.Buffers.Binary;
using System.Numerics;

namespace Expzip.Archives;

/// <summary>
/// BLAKE2sp (#365)。RAR5 の中身の照合の値の 1 つ。.NET に無いので、RFC 7693 の BLAKE2s と、BLAKE2 の参照実装の BLAKE2sp の決まりどおりに作る。
/// </summary>
/// <remarks>
/// 中身を 64 バイトずつ 8 本の BLAKE2s (葉) に順に配り、8 本の結果を 1 本の BLAKE2s (根) でまとめる。
/// SharpCompress も持っているが、外からは使えない。暗号化された RAR5 の項目は SharpCompress が照合しないので、Expzip が自分で計算する。
/// </remarks>
internal sealed class Blake2sp
{
    private const int Leaves = 8;

    private readonly Blake2s[] _leaves = new Blake2s[Leaves];

    private long _position;

    public Blake2sp()
    {
        for (var i = 0; i < Leaves; i++)
        {
            _leaves[i] = new Blake2s(nodeOffset: (uint)i, nodeDepth: 0, lastNode: i == Leaves - 1);
        }
    }

    /// <summary>中身を足す。</summary>
    public void Update(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var leaf = (int)(_position / Blake2s.BlockSize % Leaves);
            var take = Math.Min(Blake2s.BlockSize - (int)(_position % Blake2s.BlockSize), data.Length);
            _leaves[leaf].Update(data[..take]);
            _position += take;
            data = data[take..];
        }
    }

    /// <summary>結果 (32 バイト) を返す。</summary>
    public byte[] Final()
    {
        var root = new Blake2s(nodeOffset: 0, nodeDepth: 1, lastNode: true);
        Span<byte> digest = stackalloc byte[Blake2s.DigestSize];
        foreach (var leaf in _leaves)
        {
            leaf.Final(digest);
            root.Update(digest);
        }

        var result = new byte[Blake2s.DigestSize];
        root.Final(result);
        return result;
    }

    /// <summary>BLAKE2sp の葉と根に使う BLAKE2s。出力 32 バイト、鍵なし、扇の数 8、深さ 2、内側の長さ 32。</summary>
    private sealed class Blake2s
    {
        public const int BlockSize = 64;

        public const int DigestSize = 32;

        private static readonly uint[] Iv =
        [
            0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
        ];

        private static readonly byte[][] Sigma =
        [
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
            [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
            [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
            [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
            [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
            [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
            [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
            [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
            [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
            [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
        ];

        private readonly uint[] _h = new uint[8];

        private readonly byte[] _buffer = new byte[BlockSize];

        private readonly bool _lastNode;

        private int _length;

        private ulong _counter;

        public Blake2s(uint nodeOffset, int nodeDepth, bool lastNode)
        {
            Iv.CopyTo(_h, 0);

            // 設定の塊: 出力の長さ、鍵の長さ、扇の数、深さ / 葉の長さ / 節の位置 / 節の深さ、内側の長さ
            _h[0] ^= DigestSize | (0u << 8) | (8u << 16) | (2u << 24);
            _h[2] ^= nodeOffset;
            _h[3] ^= ((uint)nodeDepth << 16) | ((uint)DigestSize << 24);
            _lastNode = lastNode;
        }

        public void Update(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                // いっぱいの塊は、続きが来てから圧縮する。最後の塊は Final で印を付けて圧縮する
                if (_length == BlockSize)
                {
                    _counter += BlockSize;
                    Compress(final: false);
                    _length = 0;
                }

                var take = Math.Min(BlockSize - _length, data.Length);
                data[..take].CopyTo(_buffer.AsSpan(_length));
                _length += take;
                data = data[take..];
            }
        }

        public void Final(Span<byte> output)
        {
            _counter += (ulong)_length;
            _buffer.AsSpan(_length).Clear();
            Compress(final: true);
            for (var i = 0; i < 8; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output[(i * 4)..], _h[i]);
            }
        }

        private void Compress(bool final)
        {
            Span<uint> m = stackalloc uint[16];
            Span<uint> v = stackalloc uint[16];
            for (var i = 0; i < 16; i++)
            {
                m[i] = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(i * 4));
            }

            _h.CopyTo(v);
            Iv.CopyTo(v[8..]);
            v[12] ^= (uint)_counter;
            v[13] ^= (uint)(_counter >> 32);
            if (final)
            {
                v[14] = ~v[14];
                if (_lastNode)
                {
                    v[15] = ~v[15];
                }
            }

            foreach (var s in Sigma)
            {
                G(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
                G(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
                G(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
                G(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
                G(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
                G(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
                G(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
                G(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
            }

            for (var i = 0; i < 8; i++)
            {
                _h[i] ^= v[i] ^ v[i + 8];
            }
        }

        private static void G(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
        {
            v[a] += v[b] + x;
            v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
            v[c] += v[d];
            v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
            v[a] += v[b] + y;
            v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
            v[c] += v[d];
            v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
        }
    }
}
