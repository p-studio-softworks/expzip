using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Expzip.Archives;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;

namespace Expzip.Tests;

/// <summary>
/// 壊れた書庫で途中までのハッシュ値を出さないこと、正しい書庫では従来どおりハッシュ値が出ること (#363)。
/// </summary>
public sealed class HashIntegrityTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    private static (Dictionary<string, FileHashes> Hashes, List<(string Name, Exception Error)> Errors) ComputeAll(
        string archivePath, string? password = null, CancellationToken cancellationToken = default)
    {
        var contents = ArchiveReader.Open(archivePath, NameReading.Default, null, cancellationToken);
        var hashes = new Dictionary<string, FileHashes>(StringComparer.Ordinal);
        var errors = new List<(string Name, Exception Error)>();

        ArchiveContentReader.Visit(archivePath, contents, password, item =>
        {
            try
            {
                FileHashes computed;
                using (var stream = ArchiveContentReader.OpenChecked(item, cancellationToken))
                {
                    computed = FileHashes.Compute(stream, null, cancellationToken);
                }

                hashes[item.Name] = computed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add((item.Name, ex));
            }
        }, cancellationToken);

        return (hashes, errors);
    }

    // ------------------------------------------------------------------ CrcCheckedStream 単体

    [Fact]
    public void 読み終えた大きさが期待より少ないとDamagedDataExceptionになる()
    {
        // #363 の再現: 1,048,576 バイトのはずが 130,274 バイトで終わる (CRC 無しでも検知)
        var partial = new byte[130_274];
        using var inner = new MemoryStream(partial);
        using var checkedStream = new CrcCheckedStream(inner, expectedCrc: -1, expectedLength: 1_048_576);

        var ex = Assert.Throws<DamagedDataException>(() => FileHashes.Compute(checkedStream, null, CancellationToken.None));
        Assert.Equal(Strings.Reason(new DamagedDataException(new InvalidDataException())), Strings.Reason(ex));
    }

    [Fact]
    public void 期待より長いストリームは途中でDamagedDataExceptionになる()
    {
        var tooLong = new byte[4096];
        using var inner = new MemoryStream(tooLong);
        using var checkedStream = new CrcCheckedStream(inner, expectedCrc: -1, expectedLength: 100);

        Assert.Throws<DamagedDataException>(() => FileHashes.Compute(checkedStream, null, CancellationToken.None));
    }

    [Fact]
    public void CRCが合わないストリームはDamagedDataExceptionになる()
    {
        using var inner = new MemoryStream("abc"u8.ToArray());
        using var checkedStream = new CrcCheckedStream(inner, expectedCrc: 0x12345678, expectedLength: 3);

        Assert.Throws<DamagedDataException>(() => FileHashes.Compute(checkedStream, null, CancellationToken.None));
    }

    [Fact]
    public void キャンセル時にDisposeが例外を投げてもOperationCanceledExceptionを潰さない()
    {
        // セキュリティ設計確認 3-1
        using var cts = new CancellationTokenSource();
        var inner = new ThrowingOnDisposeStream(
            onRead: () => cts.Cancel(),
            disposeException: new InvalidDataException("broken tail on dispose"));

        Assert.Throws<OperationCanceledException>(() =>
        {
            using var checkedStream = new CrcCheckedStream(inner, expectedCrc: -1, expectedLength: 100, cts.Token);
            FileHashes.Compute(checkedStream, null, cts.Token);
        });
    }

    [Fact]
    public void WrongPasswordException時にDispose例外で上書きされない()
    {
        // セキュリティ設計確認 3-1
        var inner = new ThrowingOnDisposeStream(
            onRead: () => throw new WrongPasswordException(new InvalidDataException("bad password")),
            disposeException: new InvalidDataException("broken tail on dispose"));

        Assert.Throws<WrongPasswordException>(() =>
        {
            using var checkedStream = new CrcCheckedStream(inner, expectedCrc: -1, expectedLength: 100);
            FileHashes.Compute(checkedStream, null, CancellationToken.None);
        });
    }

    [Fact]
    public void 正常終了後のDispose失敗はDamagedDataExceptionとして検知する()
    {
        var inner = new ThrowingOnDisposeStream(
            onRead: null,
            disposeException: new InvalidDataException("trailer mismatch"),
            bytesToEmit: "abc"u8.ToArray());

        Assert.Throws<DamagedDataException>(() =>
        {
            using var checkedStream = new CrcCheckedStream(inner, expectedCrc: -1, expectedLength: 3);
            FileHashes.Compute(checkedStream, null, CancellationToken.None);
        });
    }

    private sealed class ThrowingOnDisposeStream(
        Action? onRead,
        Exception disposeException,
        byte[]? bytesToEmit = null) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytesToEmit?.Length ?? 100;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (bytesToEmit is not null)
            {
                if (_pos >= bytesToEmit.Length)
                {
                    return 0;
                }

                var take = Math.Min(count, bytesToEmit.Length - _pos);
                Array.Copy(bytesToEmit, _pos, buffer, offset, take);
                _pos += take;
                return take;
            }

            onRead?.Invoke();
            buffer[offset] = (byte)'x';
            _pos++;
            return 1;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                throw disposeException;
            }

            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ 各形式での破損検知と正常動作

    [Fact]
    public void 壊れた7zではハッシュを出さずDamagedDataExceptionになる()
    {
        // 中身を 1 バイト書き換えて CRC 不一致にする
        var path = new SevenZipSample()
            .File("data.bin", new string('A', 4096))
            .Save(_place.PathOf("crc-broken.7z"));

        var bytes = File.ReadAllBytes(path);
        // 7z StartHeader は 32 バイト。直後から packed データ
        bytes[40] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var (hashes, errors) = ComputeAll(path);

        Assert.Empty(hashes);
        var err = Assert.Single(errors);
        Assert.IsType<DamagedDataException>(err.Error);
    }

    [Fact]
    public void 途中で切れたtarはハッシュを出さずDamagedDataExceptionになる()
    {
        var full = new TarSample()
            .File("big.txt", new string('B', 4096))
            .Save(_place.PathOf("full.tar"));
        var cut = _place.PathOf("cut.tar");
        // 先頭 512 バイトヘッダー + 1024 バイトだけ残して切る (4096 バイト未満)
        var bytes = File.ReadAllBytes(full);
        File.WriteAllBytes(cut, bytes[..1536]);

        var (hashes, errors) = ComputeAll(cut);

        Assert.Empty(hashes);
        var err = Assert.Single(errors);
        Assert.IsType<DamagedDataException>(err.Error);
    }

    [Fact]
    public void CRC不一致とサイズ不一致のZIPはハッシュを出さずDamagedDataExceptionになる()
    {
        var path = new ZipSample()
            .File("a.txt", "abc")
            .Save(_place.PathOf("bad.zip"));

        // 格納された中身 "abc" を "abd" に書き換えて CRC 不一致にする
        var bytes = File.ReadAllBytes(path);
        var idx = bytes.AsSpan().IndexOf("a.txtabc"u8);
        Assert.True(idx >= 0);
        bytes[idx + 7] = (byte)'d';
        File.WriteAllBytes(path, bytes);

        var (hashes, errors) = ComputeAll(path);

        Assert.Empty(hashes);
        var err = Assert.Single(errors);
        Assert.IsType<DamagedDataException>(err.Error);
    }

    [Fact]
    public void 暗号化ZIPで中身が改ざんされているとハッシュを出さずDamagedDataExceptionになる()
    {
        var path = new ZipSample()
            .File("secret.txt", new string('S', 2048))
            .Save(_place.PathOf("aes-bad.zip"), password: "pass");

        var bytes = File.ReadAllBytes(path);
        // LFH の直後の暗号化データ領域の 1 バイトを反転
        var nameEnd = bytes.AsSpan().IndexOf("secret.txt"u8) + "secret.txt".Length;
        var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28));
        bytes[nameEnd + extraLen + 40] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var (hashes, errors) = ComputeAll(path, password: "pass");

        Assert.Empty(hashes);
        var err = Assert.Single(errors);
        Assert.IsType<DamagedDataException>(err.Error);
    }

    [Fact]
    public void 壊れたRARはハッシュを出さずDamagedDataExceptionになる()
    {
        var path = new RarSample()
            .File("a.txt", "abcdefg")
            .Save(_place.PathOf("bad.rar"));

        var bytes = File.ReadAllBytes(path);
        var idx = bytes.AsSpan().IndexOf("abcdefg"u8);
        Assert.True(idx >= 0);
        bytes[idx] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var (hashes, errors) = ComputeAll(path);

        Assert.Empty(hashes);
        var err = Assert.Single(errors);
        Assert.IsType<DamagedDataException>(err.Error);
    }

    [Theory]
    [InlineData("gz")]
    [InlineData("bz2")]
    [InlineData("zst")]
    public void 途中で切れた単体圧縮ファイルはDamagedDataExceptionになる(string kind)
    {
        var path = _place.PathOf("sample.bin." + kind);
        var payload = Encoding.UTF8.GetBytes(new string('Z', 8192));
        using (var output = File.Create(path))
        {
            using Stream compressor = kind switch
            {
                "gz" => new GZipStream(output, CompressionMode.Compress, leaveOpen: true),
                "bz2" => BZip2Stream.Create(output, SharpCompress.Compressors.CompressionMode.Compress, false, leaveOpen: true),
                _ => new CompressionStream(output, leaveOpen: true),
            };
            compressor.Write(payload);
        }

        // 先に正常状態で開き、そのあとファイルを途中で切り詰めて OpenChecked + Compute で検知することを確かめる
        var contents = ArchiveReader.Open(path, NameReading.Default, null, CancellationToken.None);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);

        var failed = false;
        ArchiveContentReader.Visit(path, contents, null, item =>
        {
            Assert.Throws<DamagedDataException>(() =>
            {
                using var stream = ArchiveContentReader.OpenChecked(item);
                FileHashes.Compute(stream, null, CancellationToken.None);
            });
            failed = true;
        }, CancellationToken.None);

        Assert.True(failed);
    }

    [Fact]
    public void 見出しが壊れたzstもハッシュを出さずDamagedDataExceptionになる()
    {
        // セキュリティ設計確認 3-2: 伸長の部品を開く段階や最初の読み出しで出る例外も、壊れたデータとしてそろえる
        var path = _place.PathOf("broken.bin.zst");
        using (var output = File.Create(path))
        {
            using var compressor = new CompressionStream(output, leaveOpen: true);
            compressor.Write(Encoding.UTF8.GetBytes(new string('Z', 8192)));
        }

        var contents = ArchiveReader.Open(path, NameReading.Default, null, CancellationToken.None);

        // zstd の識別の 4 バイトだけを残し、フレームの見出しから後ろを壊す
        byte[] broken = [0x28, 0xB5, 0x2F, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        File.WriteAllBytes(path, broken);

        var failed = false;
        ArchiveContentReader.Visit(path, contents, null, item =>
        {
            Assert.Throws<DamagedDataException>(() =>
            {
                using var stream = ArchiveContentReader.OpenChecked(item);
                FileHashes.Compute(stream, null, CancellationToken.None);
            });
            failed = true;
        }, CancellationToken.None);

        Assert.True(failed);
    }

    [Theory]
    [InlineData(nameof(ArchiveFormat.Zip), null)]
    [InlineData(nameof(ArchiveFormat.Zip), "pass")]
    [InlineData(nameof(ArchiveFormat.SevenZip), null)]
    [InlineData(nameof(ArchiveFormat.Tar), null)]
    [InlineData(nameof(ArchiveFormat.Rar), null)]
    public void 正しい各形式の書庫では従来どおりハッシュ値が出る(string formatName, string? password)
    {
        var format = Enum.Parse<ArchiveFormat>(formatName);
        var ext = format switch
        {
            ArchiveFormat.SevenZip => ".7z",
            ArchiveFormat.Tar => ".tar",
            ArchiveFormat.Rar => ".rar",
            _ => ".zip",
        };
        var path = _place.PathOf("good" + ext);
        var archive = format switch
        {
            ArchiveFormat.Zip => new ZipSample().File("abc.txt", "abc").Save(path, password),
            ArchiveFormat.SevenZip => new SevenZipSample().File("abc.txt", "abc").Save(path),
            ArchiveFormat.Tar => new TarSample().File("abc.txt", "abc").Save(path),
            _ => new RarSample().File("abc.txt", "abc").Save(path),
        };

        var (hashes, errors) = ComputeAll(archive, password);

        Assert.Empty(errors);
        var h = Assert.Single(hashes).Value;
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", h.Values[HashKind.Sha256]);
        Assert.Equal("352441C2", h.Values[HashKind.Crc32]);
    }
}
