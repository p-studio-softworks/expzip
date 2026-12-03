using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;

namespace Expzip.Tests;

/// <summary>
/// AES の項目は、読み終えたときに必ず認証の値を確かめる (#452)。
/// </summary>
/// <remarks>
/// SharpZipLib (1.4.2) は、暗号化された部分を最後まで読んだときにだけ認証の値を確かめる。Deflate の項目では、
/// Deflate が終わったところで読むのをやめるので、暗号化された部分が 4096 バイトのちょうど倍数だと最後まで読まない。
/// AE-2 は CRC の欄が 0 なので、直す前は、中身が変わっていても書き換えは正しい認証の値を付け直して書き直し、
/// 展開は変わった中身を書き出し、ハッシュ値と検査も気付かなかった。
/// </remarks>
public sealed class AesAuthenticationTests : IDisposable
{
    private const string Password = "one";

    /// <summary>暗号化された部分のうち、変えるバイトの位置。Deflate の格納のブロックの見出し (先頭の 5 バイト) を避ける。</summary>
    private const int TamperAt = 2000;

    /// <summary>AES の項目の、暗号化された部分のほかの大きさ (塩 16 バイト、確かめの値 2 バイト、認証の値 10 バイト)。</summary>
    private const int AesOverhead = 16 + 2 + 10;

    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    /// <summary>決まった種の乱数。圧縮できないので、Deflate は格納のブロックになり、大きさが決まる。</summary>
    private static byte[] Random(int size)
    {
        var bytes = new byte[size];
        new Random(452).NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// a.txt と big.bin を AES-256 で入れた書庫を作る。<paramref name="tamper"/> なら、big.bin の暗号化された部分の 1 バイトを変える。
    /// </summary>
    private string Build(string fileName, int size, bool deflate, bool tamper)
    {
        var path = _place.PathOf(fileName);
        using (var output = new ZipOutputStream(File.Create(path)) { Password = Password })
        {
            foreach (var (name, content) in new[] { ("a.txt", Encoding.UTF8.GetBytes("A content")), ("big.bin", Random(size)) })
            {
                output.PutNextEntry(new ZipEntry(name)
                {
                    CompressionMethod = deflate ? CompressionMethod.Deflated : CompressionMethod.Stored,
                    DateTime = new DateTime(2026, 1, 1),
                    AESKeySize = 256,
                });
                output.Write(content);
                output.CloseEntry();
            }
        }

        // 前提: AE-2 (CRC の欄が 0) で、暗号化された部分の大きさが思ったとおり
        long dataStart;
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path))
        {
            var entry = zip.GetEntry("big.bin");
            Assert.Equal(256, entry.AESKeySize);
            Assert.Equal(0, entry.Crc);
            if (deflate && size == 4091)
            {
                Assert.Equal(4096 + AesOverhead, entry.CompressedSize);
            }

            if (!deflate)
            {
                Assert.Equal(size + AesOverhead, entry.CompressedSize);
            }

            dataStart = DataStart(path, entry.Offset);
        }

        if (tamper)
        {
            var bytes = File.ReadAllBytes(path);
            bytes[dataStart + 16 + 2 + TamperAt] ^= 0x5A;
            File.WriteAllBytes(path, bytes);
        }

        return path;
    }

    /// <summary>ローカルの見出しのあと、項目のデータが始まる位置。</summary>
    private static long DataStart(string path, long localHeader)
    {
        var bytes = File.ReadAllBytes(path);
        var at = (int)localHeader;
        Assert.Equal(0x04034B50, BitConverter.ToInt32(bytes, at));
        return at + 30 + BitConverter.ToUInt16(bytes, at + 26) + BitConverter.ToUInt16(bytes, at + 28);
    }

    private static ArchiveContents Open(string archive)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);

    private ExtractResult Extract(string archive)
        => ArchiveExtractor.Extract(archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            false, progress: null, cancellationToken: CancellationToken.None, password: Password);

    /// <summary>ハッシュ値のウィンドウと同じ読み方で big.bin を読み、出た例外を返す。</summary>
    private static Exception? Hash(string archive, out string? sha256)
    {
        Exception? failure = null;
        string? hash = null;
        ArchiveContentReader.Visit(archive, Open(archive), Password, item =>
        {
            if (item.Name != "big.bin")
            {
                return;
            }

            try
            {
                using var stream = new CrcCheckedStream(item.Open(), item.ExpectedCrc);
                hash = FileHashes.Compute(stream, null, CancellationToken.None).Values[HashKind.Sha256];
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        sha256 = hash;
        return failure;
    }

    /// <summary>直す前に気付かなかった形と、今までも止まっていた形。</summary>
    public static TheoryData<int, bool> Tampered => new()
    {
        // 暗号化された部分がちょうど 4096 バイト。直す前は気付かなかった
        { 4091, true },
        // 4096 の倍数でない。直す前も止まった
        { 9001, true },
        // 格納の AES の項目。読み終えたときに SharpZipLib が確かめる
        { 4096, false },
    };

    // ------------------------------------------------------------------ 攻撃の見本

    [Theory]
    [MemberData(nameof(Tampered))]
    public void 中身が変わっていれば書き換えを止めて元の書庫を残す(int size, bool deflate)
    {
        var archive = Build("tampered.zip", size, deflate, tamper: true);

        var delete = RewritePasswordTests.Refused(archive, () => ZipEncryptedWriter.Delete(
            archive, new HashSet<string>(StringComparer.Ordinal) { "a.txt" }, [], Password, CancellationToken.None));
        // パスワードは合っているので、パスワードではなく壊れていると言う
        Assert.Equal(("big.bin", RewriteReadFailure.Damaged), (delete.EntryName, delete.Kind));
        Assert.Equal(Strings.RewriteUnreadable(RewriteReadFailure.Damaged, "big.bin"), Strings.Reason(delete));
        // 違うパスワードが確かめの値を偶然通ったときも同じ知らせになるので、覚えたパスワードは忘れる
        Assert.True(delete.ForgetsPassword);

        var change = RewritePasswordTests.Refused(archive,
            () => ZipEncryptedWriter.ChangePassword(archive, Password, "new", null, CancellationToken.None));
        Assert.Equal(("big.bin", RewriteReadFailure.Damaged), (change.EntryName, change.Kind));
    }

    [Theory]
    [MemberData(nameof(Tampered))]
    public void 中身が変わっていれば展開で失敗にしてファイルを残さない(int size, bool deflate)
    {
        var archive = Build("tampered.zip", size, deflate, tamper: true);

        var result = Extract(archive);

        Assert.Equal("big.bin", Assert.Single(result.Failed).Name);
        Assert.False(File.Exists(_place.In("big.bin")));
        Assert.Equal("A content", File.ReadAllText(_place.In("a.txt")));

        // 今までの 9001 バイトの場合と同じく、パスワードの違いも疑う (覚えたパスワードを忘れる)
        Assert.True(result.PasswordMismatch);
    }

    [Theory]
    [MemberData(nameof(Tampered))]
    public void 中身が変わっていればハッシュ値を出さない(int size, bool deflate)
    {
        var archive = Build("tampered.zip", size, deflate, tamper: true);

        Assert.NotNull(Hash(archive, out var sha256));
        Assert.Null(sha256);
    }

    [Theory]
    [MemberData(nameof(Tampered))]
    public void 中身が変わっていれば検査で読めなかった項目にする(int size, bool deflate)
    {
        var archive = Build("tampered.zip", size, deflate, tamper: true);

        var report = ArchiveInspector.Inspect(Open(archive), Password);

        var unreadable = Assert.Single(report.Findings, static f => f.Issue == InspectionIssue.Unreadable);
        Assert.Equal("big.bin", unreadable.Target);
    }

    /// <summary>
    /// Deflate (<paramref name="bzip2"/> なら BZip2) の終わりの後ろに 100 KB のデータが付いた AES の項目 big.bin を作る
    /// (読み捨ての先読みより長い)。格納で書いてから、AES の拡張の欄の方式を Deflate か BZip2 に、元の大きさを
    /// 解いた大きさに書き換える。認証の値は暗号化された部分だけにかかるので、書き換えても正しいまま。
    /// </summary>
    /// <remarks>
    /// <paramref name="tamper"/> で変えるのは、Deflate なら中身 (格納のブロック) の 1 バイト、BZip2 なら後ろのデータの 1 バイト。
    /// BZip2 は自分の CRC を持つので、中身を変えると SharpZipLib のほうで止まり、読み捨てを確かめられない。
    /// </remarks>
    private string Trailing(string fileName, bool tamper, bool bzip2 = false)
    {
        var content = Random(3000);
        using var compressed = new MemoryStream();
        if (bzip2)
        {
            using var bz = new ICSharpCode.SharpZipLib.BZip2.BZip2OutputStream(compressed) { IsStreamOwner = false };
            bz.Write(content);
        }
        else
        {
            using var deflate = new System.IO.Compression.DeflateStream(
                compressed, System.IO.Compression.CompressionLevel.NoCompression, leaveOpen: true);
            deflate.Write(content);
        }

        var trailing = new byte[100_000];
        new Random(4520).NextBytes(trailing);
        var plain = compressed.ToArray().Concat(trailing).ToArray();
        var tamperAt = bzip2 ? (int)compressed.Length + 5000 : TamperAt;

        var path = _place.PathOf(fileName);
        // 書き換える欄を少なくするため、Zip64 の欄を付けない
        using (var output = new ZipOutputStream(File.Create(path)) { Password = Password, UseZip64 = UseZip64.Off })
        {
            output.PutNextEntry(new ZipEntry("big.bin")
            {
                CompressionMethod = CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
                AESKeySize = 256,
                Size = plain.Length,
            });
            output.Write(plain);
            output.CloseEntry();
        }

        var bytes = File.ReadAllBytes(path);

        // AES の拡張の欄 (0x9901、7 バイト): 版 (2)、"AE"、強さ (1)、方式 (2)
        var patched = 0;
        for (var i = 0; i + 11 <= bytes.Length; i++)
        {
            if (bytes[i] == 0x01 && bytes[i + 1] == 0x99 && bytes[i + 2] == 0x07 && bytes[i + 3] == 0x00
                && bytes[i + 6] == (byte)'A' && bytes[i + 7] == (byte)'E' && BitConverter.ToUInt16(bytes, i + 9) == 0)
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i + 9, 2), (ushort)(bzip2 ? 12 : 8));
                patched++;
            }
        }

        Assert.Equal(2, patched);
        Assert.Equal(0x04034B50, BitConverter.ToInt32(bytes, 0));
        BitConverter.TryWriteBytes(bytes.AsSpan(22, 4), content.Length);
        var central = IndexOf(bytes, [0x50, 0x4B, 0x01, 0x02]);
        BitConverter.TryWriteBytes(bytes.AsSpan(central + 24, 4), content.Length);

        // データの後ろの記述子 (署名、CRC、圧縮後の大きさ、元の大きさ) があれば、そちらも
        if ((BitConverter.ToUInt16(bytes, 6) & 0x08) != 0)
        {
            var dataEnd = 30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28)
                          + BitConverter.ToInt32(bytes, central + 20);
            Assert.Equal(0x08074B50, BitConverter.ToInt32(bytes, dataEnd));
            BitConverter.TryWriteBytes(bytes.AsSpan(dataEnd + 12, 4), content.Length);
        }

        if (tamper)
        {
            bytes[30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28) + 16 + 2 + tamperAt] ^= 0x5A;
        }

        File.WriteAllBytes(path, bytes);

        // 前提: SharpZipLib は Deflate か BZip2 の項目として読み、変えていなければ元の中身になる。
        // BZip2 で後ろのデータを変えたものは、SharpZipLib をそのまま使うと止まらずに読めてしまう (#452 の穴)
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = Password };
        var entry = zip.GetEntry("big.bin");
        Assert.Equal(bzip2 ? CompressionMethod.BZip2 : CompressionMethod.Deflated, entry.CompressionMethod);
        Assert.Equal(0, entry.Crc);
        if (!tamper || bzip2)
        {
            using var stream = zip.GetInputStream(entry);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(content, copy.ToArray());
        }

        return path;
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var i = 0; i <= data.Length - pattern.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        return -1;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 圧縮の終わりの後ろに長いデータが付いた項目も中身が変わっていれば止める(bool bzip2)
    {
        var archive = Trailing("trailing.zip", tamper: true, bzip2);

        var result = Extract(archive);
        Assert.Equal("big.bin", Assert.Single(result.Failed).Name);
        Assert.False(File.Exists(_place.In("big.bin")));

        Assert.NotNull(Hash(archive, out _));

        var report = ArchiveInspector.Inspect(Open(archive), Password);
        Assert.Equal("big.bin", Assert.Single(report.Findings, static f => f.Issue == InspectionIssue.Unreadable).Target);

        // BZip2 の項目がある書庫は、SharpZipLib が BZip2 を書けず、中身を読む前に書き換えが止まる。読む側の確かめは通らない
        if (bzip2)
        {
            return;
        }

        var ex = RewritePasswordTests.Refused(archive,
            () => ZipEncryptedWriter.ChangePassword(archive, Password, "new", null, CancellationToken.None));
        Assert.Equal("big.bin", ex.EntryName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 圧縮の終わりの後ろに長いデータが付いた項目も変えていなければ読める(bool bzip2)
    {
        var archive = Trailing("trailing.zip", tamper: false, bzip2);

        var result = Extract(archive);
        Assert.Empty(result.Failed);
        Assert.Equal(Random(3000), File.ReadAllBytes(_place.In("big.bin")));
        Assert.Null(Hash(archive, out _));
    }

    /// <summary>
    /// big.bin (書庫の先頭の項目) のローカルの見出しの「展開に要る版」を 3.0 にする。
    /// SharpZipLib (1.4.2) は開くときに 2.1 から 4.4 の版を断り (<c>TestLocalHeader</c>)、SharpCompress は開ける。
    /// 認証の値はこの欄にかからない。
    /// </summary>
    private static void MismatchLocalVersion(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0x04034B50, BitConverter.ToInt32(bytes, 0));
        bytes[4] = 30;
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>
    /// SharpZipLib で開けなかった項目は SharpCompress で開き直す (#66)。見出しを細工すれば AES-256 の項目もそちらへ回せるが、
    /// SharpCompress (0.50.8) は、Deflate の終わりの後ろにデータが付いた項目で、認証の値を確かめずに読み終える。
    /// そこで、SharpZipLib が読める AES の項目は開き直して読ませず、壊れた項目にする。中身を変えていなくても同じ。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharpZipLibで開けないAESの項目はSharpCompressで読まない(bool tamper)
    {
        var archive = Trailing("trailing.zip", tamper);
        MismatchLocalVersion(archive);

        // 前提: SharpZipLib は開けず、SharpCompress は開ける (直す前はこちらで読んでいた)
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = Password })
        {
            Assert.ThrowsAny<Exception>(() => zip.GetInputStream(zip.GetEntry("big.bin")).Dispose());
        }

        using (var fallback = new ZipMethodFallback(archive, NameReading.Default, Password))
        {
            using var opened = fallback.TryOpen("big.bin", out var failure);
            Assert.Null(failure);
            Assert.NotNull(opened);
        }

        var result = Extract(archive);
        var failed = Assert.Single(result.Failed);
        Assert.Equal("big.bin", failed.Name);
        Assert.Equal(Strings.Reason(new DamagedDataException(new InvalidDataException())), failed.Reason);
        Assert.False(File.Exists(_place.In("big.bin")));

        Assert.NotNull(Hash(archive, out var sha256));
        Assert.Null(sha256);

        var report = ArchiveInspector.Inspect(Open(archive), Password);
        Assert.Equal("big.bin", Assert.Single(report.Findings, static f => f.Issue == InspectionIssue.Unreadable).Target);
    }

    /// <summary>
    /// SharpZipLib が開くときに書庫のファイルそのものを読めなかった (型がちょうど IOException) ときも、開き直して読まない。
    /// 元の失敗をそのまま投げ、書き換えではパスワードを忘れさせない (読む側の失敗にしない)。
    /// </summary>
    [Fact]
    public void 書庫のファイルを読めないときはAESの項目を開き直さずに元の失敗を投げる()
    {
        var archive = Build("plain.zip", 4091, deflate: true, tamper: false);
        using var fallback = new ZipMethodFallback(archive, NameReading.Default, Password);
        var original = new IOException("The network path is not available.");

        var thrown = Assert.Throws<IOException>(() => fallback.Open("big.bin",
            () => throw new ZipEntryReader.AesOpenException(original)));
        Assert.Same(original, thrown);

        var denied = new UnauthorizedAccessException();
        Assert.Same(denied, Assert.Throws<UnauthorizedAccessException>(() => fallback.Open("big.bin",
            () => throw new ZipEntryReader.AesOpenException(denied))));
    }

    /// <summary>開き直しをやめても、AES の項目のパスワードの違いは、今までどおり開き直しで見分ける (#438)。</summary>
    [Fact]
    public void AESの項目のパスワードが違えば今までどおりパスワードの違いにする()
    {
        var archive = Build("plain.zip", 4091, deflate: true, tamper: false);
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = "wrong" };
        using var fallback = new ZipMethodFallback(archive, NameReading.Default, "wrong");
        var entry = zip.GetEntry("big.bin");

        Assert.Throws<WrongPasswordException>(
            () => fallback.Open(entry.Name, () => ZipEntryReader.Open(zip, entry, CancellationToken.None)));
    }

    // ------------------------------------------------------------------ SharpZipLib の作りに頼っているところ

    /// <summary>SharpZipLib を上げて、展開の流れから <c>ZipAESStream</c> を見つけられなくなったら、ここで気付く。</summary>
    [Fact]
    public void Deflateの流れの中のAESの流れを見つけられる()
    {
        var archive = Build("plain.zip", 4091, deflate: true, tamper: false);
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = Password };
        using var stream = zip.GetInputStream(zip.GetEntry("big.bin"));

        Assert.NotNull(ZipEntryReader.FindAesStream(stream));
    }

    [Fact]
    public void AESの流れを見つけられなければ開き直さずに止める()
    {
        var archive = Build("plain.zip", 4091, deflate: true, tamper: false);
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = Password };
        var entry = zip.GetEntry("big.bin");

        // 見つからない流れ (SharpZipLib の作りが変わったときの代わり)
        var unknown = new MemoryStream([1, 2, 3]);
        Assert.Throws<DamagedDataException>(
            () => ZipEntryReader.Authenticated(unknown, entry, CancellationToken.None));
        Assert.False(unknown.CanRead);

        // SharpCompress で開き直して、確かめずに読むことはしない
        using var fallback = new ZipMethodFallback(archive, NameReading.Default, Password);
        Assert.Throws<DamagedDataException>(() => fallback.Open("big.bin",
            () => ZipEntryReader.Authenticated(new MemoryStream([1, 2, 3]), entry, CancellationToken.None)));

        // 暗号化されていない項目と、AES でない項目は包まない
        var a = zip.GetEntry("a.txt");
        a.AESKeySize = 0;
        var plain = new MemoryStream();
        Assert.Same(plain, ZipEntryReader.Authenticated(plain, a, CancellationToken.None));
    }

    [Fact]
    public void 読み捨ての途中で中止できる()
    {
        var archive = Trailing("trailing.zip", tamper: false);
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = Password };
        using var cancel = new CancellationTokenSource();
        using var stream = ZipEntryReader.Open(zip, zip.GetEntry("big.bin"), cancel.Token);

        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, 1024)) > 0 && total + read < 3000)
        {
            total += read;
        }

        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
        {
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        });
    }

    // ------------------------------------------------------------------ 今までどおり

    [Theory]
    [MemberData(nameof(Tampered))]
    public void 変えていない書庫は今までどおり扱える(int size, bool deflate)
    {
        var archive = Build("plain.zip", size, deflate, tamper: false);
        var content = Random(size);

        var result = Extract(archive);
        Assert.Empty(result.Failed);
        Assert.False(result.PasswordMismatch);
        Assert.Equal(content, File.ReadAllBytes(_place.In("big.bin")));

        Assert.Null(Hash(archive, out var sha256));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), sha256, ignoreCase: true);

        var report = ArchiveInspector.Inspect(Open(archive), Password);
        Assert.DoesNotContain(report.Findings, static f => f.Issue == InspectionIssue.Unreadable);

        ZipEncryptedWriter.Delete(archive, new HashSet<string>(StringComparer.Ordinal) { "a.txt" }, [], Password,
            CancellationToken.None);
        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = Password };
        var entry = Assert.Single(zip.Cast<ZipEntry>());
        using var stream = zip.GetInputStream(entry);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.Equal(content, copy.ToArray());
    }
}
