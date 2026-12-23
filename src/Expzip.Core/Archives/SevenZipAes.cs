using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Expzip.Archives;

/// <summary>
/// 7z の AES-256 を Expzip が自分で解く (#539)。名前まで暗号化した書庫の見出しを、SharpCompress に渡す前に確かめるのに使う。
/// </summary>
/// <remarks>
/// <para>
/// 鍵は、塩 (salt) とパスワード (UTF-16LE) と 8 バイトの数を、2 の n 乗回続けて SHA-256 に通して作る (7-Zip の決まり)。
/// 暗号は CBC で、埋め草 (padding) は無い。暗号文は 16 バイトの倍数になる。
/// </para>
/// <para>
/// パスワードと鍵は、ログにも例外の文にも入れない。作った鍵は使い終えたら消す。
/// </para>
/// </remarks>
internal static class SevenZipAes
{
    /// <summary>AES のブロックの大きさ。</summary>
    public const int BlockSize = 16;

    /// <summary>AES の部品の設定。</summary>
    /// <param name="Power">鍵を作る繰り返しの回数 (2 の n 乗) の n。</param>
    /// <param name="Salt">塩。無ければ空。</param>
    /// <param name="Iv">初期化ベクトル。足りない分は 0 で埋めて 16 バイトにしてある。</param>
    public sealed record Settings(int Power, byte[] Salt, byte[] Iv);

    /// <summary>
    /// AES の部品の設定を読む。7-Zip と同じ読み方で、長さが合わないものは読めないとする。
    /// </summary>
    /// <remarks>
    /// 1 バイト目の下位 6 ビットが n、上位 2 ビットが塩と初期化ベクトルの有無。どちらかがあれば、2 バイト目の上位 4 ビットと
    /// 下位 4 ビットに、それぞれの長さから 1 を引いた値が入る。どちらも 16 バイトまで。設定が無いものは読めないとする
    /// (SharpCompress が読めずに止まる)。
    /// </remarks>
    /// <returns>設定。読めなければ <see langword="null"/>。</returns>
    public static Settings? Parse(byte[] properties)
    {
        if (properties.Length == 0)
        {
            return null;
        }

        var first = properties[0];
        var power = first & 0x3F;

        if ((first & 0xC0) == 0)
        {
            return properties.Length == 1 ? new Settings(power, [], new byte[BlockSize]) : null;
        }

        if (properties.Length < 2)
        {
            return null;
        }

        var second = properties[1];
        var saltSize = ((first >> 7) & 1) + (second >> 4);
        var ivSize = ((first >> 6) & 1) + (second & 0x0F);

        if (saltSize > BlockSize || ivSize > BlockSize || properties.Length != 2 + saltSize + ivSize)
        {
            return null;
        }

        var iv = new byte[BlockSize];
        properties.AsSpan(2 + saltSize, ivSize).CopyTo(iv);
        return new Settings(power, properties.AsSpan(2, saltSize).ToArray(), iv);
    }

    /// <summary>
    /// パスワードから鍵を作る。繰り返しのあいだも中断できる。
    /// </summary>
    /// <remarks>
    /// 塩・パスワード・数の並びを、まとめて何回分かずつ SHA-256 に通す。1 回ずつ通すより呼び出しが少なくて速い。
    /// 鍵をそのまま書く形 (n が 0x3F) は、呼ぶ側が先に断る。
    /// </remarks>
    /// <param name="password">パスワード。</param>
    /// <param name="settings">AES の部品の設定。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <returns>32 バイトの鍵。使い終えたら呼ぶ側が消す。</returns>
    public static byte[] DeriveKey(string password, Settings settings, CancellationToken cancellationToken)
    {
        if (settings.Power > SevenZipHeader.MaxKeyPower)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
        }

        var pass = Encoding.Unicode.GetBytes(password);
        var unit = settings.Salt.Length + pass.Length + 8;
        var perChunk = Math.Max(1, 64 * 1024 / unit);
        var chunk = new byte[perChunk * unit];

        // 塩とパスワードは、どの回でも同じ位置に置く。数だけを書き換える
        for (var i = 0; i < perChunk; i++)
        {
            settings.Salt.CopyTo(chunk, i * unit);
            pass.CopyTo(chunk, (i * unit) + settings.Salt.Length);
        }

        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var rounds = 1L << settings.Power;
            var round = 0L;

            while (round < rounds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var count = (int)Math.Min(perChunk, rounds - round);
                for (var i = 0; i < count; i++)
                {
                    BitConverter.TryWriteBytes(chunk.AsSpan((i * unit) + settings.Salt.Length + pass.Length, 8), round + i);
                }

                sha.AppendData(chunk, 0, count * unit);
                round += count;
            }

            return sha.GetHashAndReset();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pass);
            CryptographicOperations.ZeroMemory(chunk);
        }
    }

    /// <summary>
    /// 暗号文を復号しながら読む流れ。暗号文が 16 バイトの倍数で終わらなければ、途中で切れているとする。
    /// </summary>
    /// <param name="inner">暗号文。読む範囲で切ってあること。</param>
    /// <param name="key">鍵。この流れを閉じるときに消さないので、呼ぶ側が消す。</param>
    /// <param name="iv">初期化ベクトル (16 バイト)。</param>
    public sealed class DecryptStream(Stream inner, byte[] key, byte[] iv) : Stream
    {
        private readonly Aes _aes = CreateAes(key);

        private readonly byte[] _cipher = new byte[64 * 1024];

        private readonly byte[] _plain = new byte[64 * 1024];

        private readonly byte[] _iv = (byte[])iv.Clone();

        private int _start;

        private int _end;

        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (_start == _end && !Fill())
            {
                return 0;
            }

            var length = Math.Min(buffer.Length, _end - _start);
            _plain.AsSpan(_start, length).CopyTo(buffer);
            _start += length;
            _position += length;
            return length;
        }

        /// <summary>暗号文を読めるだけ読んで復号する。終わりなら偽。</summary>
        private bool Fill()
        {
            var read = inner.ReadAtLeast(_cipher, _cipher.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                return false;
            }

            if (read % BlockSize != 0)
            {
                throw new EndOfStreamException();
            }

            _aes.DecryptCbc(_cipher.AsSpan(0, read), _iv, _plain.AsSpan(0, read), PaddingMode.None);
            _cipher.AsSpan(read - BlockSize, BlockSize).CopyTo(_iv);
            _start = 0;
            _end = read;
            return true;
        }

        private static Aes CreateAes(byte[] key)
        {
            var aes = Aes.Create();
            aes.Key = key;
            return aes;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(_plain);
            }

            base.Dispose(disposing);
        }
    }
}
