using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Tests;

/// <summary>テストの RAR5 の暗号化の設定 (#365)。</summary>
/// <param name="Password">パスワード。</param>
/// <param name="Power">鍵を作る繰り返しの回数 (2 の n 乗) の n。</param>
internal sealed record RarSampleCrypt(string Password, int Power)
{
    /// <summary>確かめの値を書くか。RAR はいつも書く。</summary>
    public bool WithCheck { get; init; } = true;

    /// <summary>確かめの値の検査の値を壊すか。</summary>
    public bool BadCheckSum { get; init; }

    /// <summary>CRC と BLAKE2 を照合の鍵で変換して書くか (HASHMAC)。RAR はいつも書く。</summary>
    public bool HashMac { get; init; } = true;

    /// <summary>CRC32 の代わりに BLAKE2sp を書くか。</summary>
    public bool Blake2 { get; init; }

    /// <summary>salt。<see langword="null"/> なら項目ごとにでたらめな値。</summary>
    public byte[]? Salt { get; init; }

    /// <summary>鍵を作らずに、でたらめな暗号文を書く (回数の見積もりだけを確かめるとき)。</summary>
    public bool SkipKeyDerivation { get; init; }

    /// <summary>暗号文を書き換える (壊れた書庫の見本)。</summary>
    public Func<byte[], byte[]>? Tamper { get; init; }
}

/// <summary>テストの RAR5 の、見出しの暗号化の設定 (#539)。</summary>
/// <param name="Password">パスワード。</param>
/// <param name="Power">鍵を作る繰り返しの回数 (2 の n 乗) の n。</param>
internal sealed record RarSampleHeaderCrypt(string Password, int Power)
{
    /// <summary>確かめの値を書くか。RAR はいつも書く。</summary>
    public bool WithCheck { get; init; } = true;

    /// <summary>暗号の版。RAR5 の決まりでは 0 (AES-256) だけ。</summary>
    public int Version { get; init; }

    /// <summary>鍵を作らずに、でたらめな暗号文を書く (回数で、復号する前に断られる確かめに使う)。</summary>
    public bool SkipKeyDerivation { get; init; }

    /// <summary>暗号化する前の見出しを書き換える (CRC を合わなくするなど)。何番目の見出しかも渡す。</summary>
    public Func<int, byte[], byte[]>? TamperPlain { get; init; }

    /// <summary>暗号化した見出しを書き換える。何番目の見出しかも渡す。</summary>
    public Func<int, byte[], byte[]>? TamperCipher { get; init; }
}

/// <summary>
/// テストのための RAR5 を組み立てる (#336)。中身は圧縮しない (格納)。
/// </summary>
/// <remarks>
/// RAR を作るツールはライセンスの都合で使わない。攻撃の見本 (辞書の大きさ、見出しの数、リンク、名前) は、
/// RAR5 の決まり (rarlab.com の「RAR 5.0 archive format」) どおりに見出しをここで組み立てる。
/// </remarks>
internal sealed class RarSample
{
    /// <summary>しるしと書庫の見出しの後ろに並べるもの。見出しは、見出しを暗号化するときに暗号化する。</summary>
    private readonly List<(byte[] Bytes, bool IsHeader)> _parts = [];

    /// <summary>書庫の見出しの印 (ソリッドなど)。</summary>
    public ulong ArchiveFlags { get; set; }

    /// <summary>見出しを暗号化する (名前まで暗号化した書庫、#539)。</summary>
    public RarSampleHeaderCrypt? HeaderCrypt { get; set; }

    /// <summary>終わりの見出しで「続きの分割ファイルがある」とするか。</summary>
    public bool MoreVolumes { get; set; }

    /// <summary>ファイルを足す。</summary>
    /// <param name="name">名前 (区切りは /)。</param>
    /// <param name="content">中身。</param>
    /// <param name="dictionaryPower">辞書の大きさ (128 KB の 2 の n 乗倍) の n。</param>
    /// <param name="redirect">リンクにするなら、種類 (1 Unix、2 Windows、3 ジャンクション、4 ハードリンク、5 ファイルのコピー) と指す先。</param>
    /// <param name="directory">フォルダーか。</param>
    /// <param name="sizeUnknown">展開後の大きさを不明とするか (標準入力から作った書庫の形)。</param>
    /// <param name="crypt">暗号化するなら、その設定 (#365)。</param>
    public RarSample File(
        string name, string content = "", int dictionaryPower = 0, (int Type, string Target, bool ToFolder)? redirect = null,
        bool directory = false, int headerType = 2, bool sizeUnknown = false, RarSampleCrypt? crypt = null)
        => File(name, Encoding.UTF8.GetBytes(content), dictionaryPower, redirect, directory, headerType, sizeUnknown, crypt);

    /// <summary>中身をバイト列で渡してファイルを足す。</summary>
    public RarSample File(
        string name, byte[] data, int dictionaryPower = 0, (int Type, string Target, bool ToFolder)? redirect = null,
        bool directory = false, int headerType = 2, bool sizeUnknown = false, RarSampleCrypt? crypt = null)
    {
        var body = new MemoryStream();
        var crc = new Crc32();
        crc.Update(data);

        // 暗号化 (#365)。RAR 5.0 の書庫の決まりどおり、PBKDF2-HMAC-SHA256 の回数 N で AES-256 の鍵、N + 16 で照合の鍵、
        // N + 32 を 8 バイトに畳んで確かめの値を作る
        var packed = data;
        byte[]? hashKey = null;
        var extra = new MemoryStream();
        if (crypt is not null)
        {
            var salt = crypt.Salt ?? RandomNumberGenerator.GetBytes(16);
            var iv = RandomNumberGenerator.GetBytes(16);
            var padded = new byte[(data.Length + 15) / 16 * 16];
            data.CopyTo(padded, 0);
            byte[] check;
            if (crypt.SkipKeyDerivation)
            {
                RandomNumberGenerator.Fill(padded);
                packed = padded;
                check = RandomNumberGenerator.GetBytes(8);
                hashKey = new byte[32];
            }
            else
            {
                var password = Encoding.UTF8.GetBytes(crypt.Password);
                var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1 << crypt.Power, HashAlgorithmName.SHA256, 32);
                (check, hashKey) = Archives.RarEncryption.Derive(crypt.Password, salt, crypt.Power);
                using var aes = Aes.Create();
                aes.Key = key;
                packed = aes.EncryptCbc(padded, iv, PaddingMode.None);
            }

            packed = crypt.Tamper?.Invoke(packed) ?? packed;

            var record = new MemoryStream();
            Vint(record, 1);
            Vint(record, 0); // 版
            Vint(record, (crypt.WithCheck ? 0x1UL : 0) | (crypt.HashMac ? 0x2UL : 0));
            record.WriteByte((byte)crypt.Power);
            record.Write(salt);
            record.Write(iv);
            if (crypt.WithCheck)
            {
                record.Write(check);
                var sum = SHA256.HashData(check).AsSpan(0, 4).ToArray();
                if (crypt.BadCheckSum)
                {
                    sum[0] ^= 0xFF;
                }

                record.Write(sum);
            }

            Vint(extra, (ulong)record.Length);
            extra.Write(record.ToArray());
        }

        var macKey = crypt is { HashMac: true } ? hashKey : null;
        if (crypt is { Blake2: true })
        {
            var blake2 = new Archives.Blake2sp();
            blake2.Update(data);
            var digest = blake2.Final();
            if (macKey is not null)
            {
                digest = Archives.RarEncryption.MacBlake2(digest, macKey);
            }

            var record = new MemoryStream();
            Vint(record, 2);
            Vint(record, 0); // BLAKE2sp
            record.Write(digest);
            Vint(extra, (ulong)record.Length);
            extra.Write(record.ToArray());
        }

        var withCrc = crypt is not { Blake2: true };
        var fileFlags = (withCrc ? 0x4UL : 0) | (directory ? 0x1UL : 0) | (sizeUnknown ? 0x8UL : 0);
        Vint(body, fileFlags);
        Vint(body, (ulong)data.Length);
        Vint(body, directory ? 0x10UL : 0x20UL); // 属性
        if (withCrc)
        {
            var value = (uint)crc.Value;
            body.Write(BitConverter.GetBytes(macKey is null ? value : Archives.RarEncryption.MacCrc(value, macKey)));
        }

        Vint(body, (ulong)dictionaryPower << 10); // 格納 (方式 0)
        Vint(body, 0); // Windows
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Vint(body, (ulong)nameBytes.Length);
        body.Write(nameBytes);

        if (redirect is { } r)
        {
            var record = new MemoryStream();
            Vint(record, 5);
            Vint(record, (ulong)r.Type);
            Vint(record, r.ToFolder ? 1UL : 0);
            var target = Encoding.UTF8.GetBytes(r.Target);
            Vint(record, (ulong)target.Length);
            record.Write(target);
            Vint(extra, (ulong)record.Length);
            extra.Write(record.ToArray());
        }

        var hasExtra = extra.Length > 0;
        WriteHeader(headerType, (hasExtra ? 0x1UL : 0) | 0x2UL, body.ToArray(), extra.ToArray(), (ulong)packed.Length);
        _parts.Add((packed, false));
        return this;
    }

    /// <summary>種類と中身をそのまま書いた見出しを足す (壊れた見出しの見本)。見出しを暗号化するときも、暗号化しない。</summary>
    public RarSample Raw(byte[] bytes)
    {
        _parts.Add((bytes, false));
        return this;
    }

    /// <summary>書庫を書き出す。</summary>
    public string Save(string path)
    {
        using var output = System.IO.File.Create(path);
        output.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);

        // 見出しの暗号化 (#539)。暗号化の見出しは、しるしの直後に暗号化せずに置き、後ろの見出しをすべて暗号化する
        byte[]? key = null;
        if (HeaderCrypt is { } crypt)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var check = crypt.SkipKeyDerivation
                ? RandomNumberGenerator.GetBytes(8)
                : Archives.RarEncryption.Derive(crypt.Password, salt, crypt.Power).Check;
            key = crypt.SkipKeyDerivation
                ? new byte[32]
                : Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(crypt.Password), salt, 1 << crypt.Power, HashAlgorithmName.SHA256, 32);

            var body = new MemoryStream();
            Vint(body, (ulong)crypt.Version);
            Vint(body, crypt.WithCheck ? 1UL : 0);
            body.WriteByte((byte)crypt.Power);
            body.Write(salt);
            if (crypt.WithCheck)
            {
                body.Write(check);
                body.Write(SHA256.HashData(check).AsSpan(0, 4));
            }

            output.Write(Header(4, 0, body.ToArray(), [], 0));
        }

        var index = 0;
        void WriteHeaderBytes(byte[] header)
        {
            if (key is null || HeaderCrypt is not { } crypt)
            {
                output.Write(header);
                return;
            }

            var plain = crypt.TamperPlain?.Invoke(index, header) ?? header;
            var padded = new byte[(plain.Length + 15) / 16 * 16];
            plain.CopyTo(padded, 0);
            var iv = RandomNumberGenerator.GetBytes(16);
            using var aes = Aes.Create();
            aes.Key = key;
            var cipher = aes.EncryptCbc(padded, iv, PaddingMode.None);
            cipher = crypt.TamperCipher?.Invoke(index, cipher) ?? cipher;
            output.Write(iv);
            output.Write(cipher);
            index++;
        }

        var main = new MemoryStream();
        Vint(main, ArchiveFlags);
        WriteHeaderBytes(Header(1, 0, main.ToArray(), [], 0));

        foreach (var (bytes, isHeader) in _parts)
        {
            if (isHeader)
            {
                WriteHeaderBytes(bytes);
            }
            else
            {
                output.Write(bytes);
            }
        }

        var end = new MemoryStream();
        Vint(end, MoreVolumes ? 1UL : 0);
        WriteHeaderBytes(Header(5, 0, end.ToArray(), [], 0));
        return path;
    }

    private void WriteHeader(int type, ulong flags, byte[] body, byte[] extra, ulong dataSize)
        => _parts.Add((Header(type, flags, body, extra, dataSize), true));

    /// <summary>CRC32、大きさ (vint)、種類、印、[拡張の大きさ]、[データの大きさ]、中身、拡張。</summary>
    private static byte[] Header(int type, ulong flags, byte[] body, byte[] extra, ulong dataSize)
    {
        var inner = new MemoryStream();
        Vint(inner, (ulong)type);
        Vint(inner, flags);
        if ((flags & 0x1) != 0)
        {
            Vint(inner, (ulong)extra.Length);
        }

        if ((flags & 0x2) != 0)
        {
            Vint(inner, dataSize);
        }

        inner.Write(body);
        inner.Write(extra);

        var withSize = new MemoryStream();
        Vint(withSize, (ulong)inner.Length);
        withSize.Write(inner.ToArray());

        var crc = new Crc32();
        crc.Update(withSize.ToArray());

        var result = new MemoryStream();
        result.Write(BitConverter.GetBytes((uint)crc.Value));
        result.Write(withSize.ToArray());
        return result.ToArray();
    }

    private static void Vint(Stream stream, ulong value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            stream.WriteByte(value != 0 ? (byte)(b | 0x80) : b);
        }
        while (value != 0);
    }
}
