using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Tests;

/// <summary>
/// テストのための RAR4 (RAR 2.9〜4 の形) を組み立てる (#365)。中身は圧縮しない (格納)。パスワードを渡すと AES-128 で暗号化する。
/// </summary>
/// <remarks>
/// RAR を作るツールはライセンスの都合で使わない。見出しは rarlab.com の「RAR 4.x archive format」(technote) どおりに組み立て、
/// 鍵の作り方は UnRAR のソース (crypt3.cpp) の決まりどおりにする。パスワードは UTF-16LE のバイト列にして salt を付け、
/// 繰り返しの番号 (3 バイト) を足しながら 2 の 18 乗回 SHA-1 に通す。長いパスワードで列を書き換える癖もなぞる (<see cref="DeriveKey"/>)。
/// 作り方が UnRAR と同じことは、日本語と長いパスワードの見本を 7-Zip で展開して確かめた (#547)。
/// </remarks>
internal sealed class Rar4Sample
{
    private readonly MemoryStream _body = new();

    /// <summary>暗号化に使うパスワード。<see langword="null"/> なら暗号化しない。</summary>
    public string? Password { get; set; }

    /// <summary>鍵を作らずに、でたらめな暗号文を書く (回数の見積もりだけを確かめるとき)。</summary>
    public bool SkipKeyDerivation { get; set; }

    /// <summary>暗号文を書き換える (壊れた書庫の見本)。</summary>
    public Func<byte[], byte[]>? Tamper { get; set; }

    /// <summary>salt を書かない (SharpCompress が復号できない形の見本)。</summary>
    public bool NoSalt { get; set; }

    /// <summary>展開に要るバージョン。RAR 2.9 以降の AES は 29。</summary>
    public byte UnpackVersion { get; set; } = 29;

    private (byte[] Salt, byte[] Key, byte[] Iv)? _keys;

    /// <summary>ファイルを足す。</summary>
    public Rar4Sample File(string name, byte[] content)
    {
        var encrypted = Password is not null;
        var crc = new Crc32();
        crc.Update(content);

        byte[] packed = content;
        byte[]? salt = null;
        if (encrypted)
        {
            // 同じ書庫の項目は同じ salt にする (鍵を作る時間を抑える)。RAR も 1 回の操作では同じ salt を使う
            _keys ??= MakeKeys();
            salt = _keys.Value.Salt;
            var padded = new byte[(content.Length + 15) / 16 * 16];
            content.CopyTo(padded, 0);
            if (SkipKeyDerivation)
            {
                RandomNumberGenerator.Fill(padded);
                packed = padded;
            }
            else
            {
                using var aes = Aes.Create();
                aes.Key = _keys.Value.Key;
                packed = aes.EncryptCbc(padded, _keys.Value.Iv, PaddingMode.None);
            }

            packed = Tamper?.Invoke(packed) ?? packed;
        }

        var nameBytes = Encoding.ASCII.GetBytes(name);
        var flags = 0x8000 | (encrypted ? 0x04 : 0) | (salt is not null && !NoSalt ? 0x400 : 0);
        var header = new MemoryStream();
        header.WriteByte(0x74);
        Write16(header, flags);
        var size = 7 + 25 + nameBytes.Length + (salt is not null && !NoSalt ? 8 : 0);
        Write16(header, size);
        Write32(header, (uint)packed.Length);
        Write32(header, (uint)content.Length);
        header.WriteByte(2); // Windows
        Write32(header, (uint)crc.Value);
        Write32(header, 0x5A210000); // 日時
        header.WriteByte(UnpackVersion);
        header.WriteByte(0x30); // 格納
        Write16(header, nameBytes.Length);
        Write32(header, 0x20); // 属性
        header.Write(nameBytes);
        if (salt is not null && !NoSalt)
        {
            header.Write(salt);
        }

        WriteHeader(header.ToArray());
        _body.Write(packed);
        return this;
    }

    /// <summary>書庫を書き出す。</summary>
    public string Save(string path)
    {
        using var output = System.IO.File.Create(path);
        output.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00]);

        var main = new MemoryStream();
        main.WriteByte(0x73);
        Write16(main, 0);
        Write16(main, 13);
        main.Write(new byte[6]);
        output.Write(WithCrc(main.ToArray()));

        output.Write(_body.ToArray());

        var end = new MemoryStream();
        end.WriteByte(0x7B);
        Write16(end, 0x4000);
        Write16(end, 7);
        output.Write(WithCrc(end.ToArray()));
        return path;
    }

    /// <summary>UnRAR と同じ作り方で、AES-128 の鍵と IV を作る。</summary>
    /// <remarks>
    /// UnRAR は、パスワードと salt の列を SHA-1 に通すとき、64 バイトの区切りをまるごと列から読んだところに、計算の途中の値を書き戻す
    /// (sha1.cpp の sha1_process_rar29)。次の繰り返しからは書き換わった列を通すので、列が 65 バイト以上 (パスワードが 29 文字以上) になると、
    /// ふつうの SHA-1 に同じ列を通し続けたときと鍵が変わる。7-Zip も同じことをする (RarAes.cpp の UpdatePswDataSha1)。
    /// </remarks>
    internal static (byte[] Key, byte[] Iv) DeriveKey(string password, byte[] salt)
    {
        const int Rounds = 1 << 18;
        var raw = Encoding.Unicode.GetBytes(password).Concat(salt).ToArray();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var iv = new byte[16];
        Span<byte> number = stackalloc byte[3];
        Span<byte> digest = stackalloc byte[20];
        long position = 0;
        for (var i = 0; i < Rounds; i++)
        {
            sha.AppendData(raw);
            RewriteBlocks(raw, position);
            position += raw.Length + 3;
            number[0] = (byte)i;
            number[1] = (byte)(i >> 8);
            number[2] = (byte)(i >> 16);
            sha.AppendData(number);
            if (i % (Rounds / 16) == 0)
            {
                sha.GetCurrentHash(digest);
                iv[i / (Rounds / 16)] = digest[19];
            }
        }

        sha.GetHashAndReset(digest);
        var key = new byte[16];
        for (var i = 0; i < 4; i++)
        {
            var word = BinaryPrimitives.ReadUInt32BigEndian(digest[(i * 4)..]);
            for (var j = 0; j < 4; j++)
            {
                key[(i * 4) + j] = (byte)(word >> (j * 8));
            }
        }

        return (key, iv);
    }

    /// <summary>
    /// UnRAR の sha1_process_rar29 が、列を SHA-1 に通したあとに書き戻すところをなぞる。
    /// </summary>
    /// <remarks>
    /// それまでに通したバイト数 (<paramref name="position"/>) の端数を j とすると、初めの 64 − j バイトは SHA-1 の中の 64 バイトの置き場で
    /// 区切りを埋めるのに使われ、書き戻されない。その後ろで 64 バイトがまるごと列に収まる区切りごとに、16 個の 32 ビットの値を
    /// ビッグエンディアンで読んで 80 個まで広げ、最後の 16 個をリトルエンディアンで同じ場所に書く。端数が 0 のときも、初めの 64 バイトは
    /// 置き場を通るので書き戻されない。
    /// </remarks>
    private static void RewriteBlocks(byte[] raw, long position)
    {
        var offset = 64 - (int)(position & 63);
        Span<uint> words = stackalloc uint[80];
        for (; offset + 64 <= raw.Length; offset += 64)
        {
            var block = raw.AsSpan(offset, 64);
            for (var k = 0; k < 16; k++)
            {
                words[k] = BinaryPrimitives.ReadUInt32BigEndian(block[(k * 4)..]);
            }

            for (var k = 16; k < 80; k++)
            {
                words[k] = uint.RotateLeft(words[k - 3] ^ words[k - 8] ^ words[k - 14] ^ words[k - 16], 1);
            }

            for (var k = 0; k < 16; k++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(block[(k * 4)..], words[64 + k]);
            }
        }
    }

    private (byte[] Salt, byte[] Key, byte[] Iv) MakeKeys()
    {
        var salt = RandomNumberGenerator.GetBytes(8);
        if (SkipKeyDerivation)
        {
            return (salt, new byte[16], new byte[16]);
        }

        var (key, iv) = DeriveKey(Password!, salt);
        return (salt, key, iv);
    }

    private void WriteHeader(byte[] withoutCrc) => _body.Write(WithCrc(withoutCrc));

    /// <summary>種類から後ろの CRC32 の下位 16 ビットを頭に付ける。</summary>
    private static byte[] WithCrc(byte[] withoutCrc)
    {
        var crc = new Crc32();
        crc.Update(withoutCrc);
        var result = new byte[withoutCrc.Length + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(result, (ushort)crc.Value);
        withoutCrc.CopyTo(result, 2);
        return result;
    }

    private static void Write16(Stream stream, int value)
    {
        stream.WriteByte((byte)value);
        stream.WriteByte((byte)(value >> 8));
    }

    private static void Write32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}
