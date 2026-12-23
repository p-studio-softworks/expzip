using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 名前まで暗号化した 7z (#539)。見出しは Expzip が自分で復号し、CRC を確かめてから既存の確かめにかけ、SharpCompress に渡す。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class SevenZipHeaderEncryptionTests : IDisposable
{
    /// <summary>ログや文に紛れ込んでいないかを探す目印を含むパスワード。</summary>
    private const string Password = "pw-539-目印-Secret";

    private const string WrongPassword = "pw-539-違う-Secret";

    /// <summary>テストでは鍵を作る繰り返しを少なくして、速く走らせる。</summary>
    private const int FastPower = 6;

    /// <summary>7-Zip で作った見本のパスワード。</summary>
    private const string SamplePassword = "Pass123";

    private static readonly (string Name, byte[] Data)[] Files =
    [
        ("a.txt", Encoding.ASCII.GetBytes("first file in the encrypted folder")),
        ("dir/b.bin", Random(70_000, 1)),
    ];

    private readonly TraceLog _log = new();

    public SevenZipHeaderEncryptionTests()
    {
        Output = Directory.CreateDirectory(Path.Combine(_log.Root, "out")).FullName;
    }

    private string Output { get; }

    public void Dispose() => _log.Dispose();

    // ---- 7-Zip で作った見本 ----

    [Theory]
    [InlineData("he_lzma2.7z", SamplePassword)]
    [InlineData("he_emptyonly.7z", SamplePassword)]
    [InlineData("he_japanese.7z", "日本語パス")]
    public void 見本はパスワードを渡さないと形式つきでパスワードを求める(string name, string _)
    {
        var error = Assert.Throws<EncryptedHeaderException>(() => Open(Sample(name)));

        Assert.Equal(ArchiveFormat.SevenZip, error.PasswordFormat);
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(Sample(name), ArchiveFormat.SevenZip));
    }

    [Theory]
    [InlineData("he_lzma2.7z", SamplePassword)]
    [InlineData("he_emptyonly.7z", SamplePassword)]
    [InlineData("he_japanese.7z", "日本語パス")]
    public void 見本を正しいパスワードで開いて確かめて取り出せる(string name, string password)
    {
        var archive = Sample(name);

        var contents = Open(archive, password);
        Assert.True(contents.HeaderEncrypted);
        Assert.True(contents.RequiresPassword);

        Assert.Equal(PasswordCheck.Correct, Check(archive, password).Outcome);

        var result = Extract(archive, password);
        AssertOk(result);
        foreach (var (file, data) in SampleFiles(name))
        {
            var path = Path.Combine(Output, file);
            Assert.True(File.Exists(path), $"{file} ができていない");
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{file} の中身が違う");
        }
    }

    [Fact]
    public void 見本の一覧に名前が出る()
    {
        var contents = Open(Sample("he_lzma2.7z"), SamplePassword);

        var names = contents.Root.Files.Select(static f => f.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["a.txt", "empty.txt", "rand.bin"], names);
        Assert.Contains(contents.Root.Folders, static f => f.Name == "sub");
    }

    [Theory]
    [InlineData("he_lzma2.7z")]
    [InlineData("he_emptyonly.7z")]
    [InlineData("he_japanese.7z")]
    public void 見本を違うパスワードで開くとパスワードが違うか壊れていると言う(string name)
    {
        var archive = Sample(name);

        var error = Assert.Throws<WrongPasswordOrDamagedException>(() => Open(archive, WrongPassword));
        Assert.Equal(Strings.WrongPasswordOrDamaged, Strings.Reason(error));

        var check = Check(archive, WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);
    }

    [Fact]
    public void 見本を中身を読む道と検査で読める()
    {
        var archive = Sample("he_lzma2.7z");
        var contents = Open(archive, SamplePassword);
        var seen = new Dictionary<string, long>();

        ArchiveContentReader.Visit(archive, contents, SamplePassword, item =>
        {
            using var stream = ArchiveContentReader.OpenChecked(item);
            seen[item.Name] = stream.CopyToCount();
        }, CancellationToken.None);

        Assert.Equal(1002, seen["a.txt"]);
        Assert.Equal(5000, seen["rand.bin"]);

        var report = ArchiveInspector.Inspect(contents, SamplePassword);
        Assert.False(report.PasswordMismatch);
        Assert.DoesNotContain(report.Findings, f => f.Issue is InspectionIssue.Unreadable or InspectionIssue.CrcMismatch);
    }

    [Fact]
    public void 自己解凍の7zでも同じようにパスワードを求めて開ける()
    {
        var exe = Path.Combine(_log.Root, $"sfx-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(exe, [.. "MZ"u8, .. new byte[1000], .. File.ReadAllBytes(Sample("he_lzma2.7z"))]);

        Assert.Equal(ArchiveFormat.SevenZip, ArchiveFormats.Detect(exe));
        Assert.Equal(ArchiveFormat.SevenZip, Assert.Throws<EncryptedHeaderException>(() => Open(exe)).PasswordFormat);
        Assert.Throws<WrongPasswordOrDamagedException>(() => Open(exe, "wrong"));

        var contents = Open(exe, SamplePassword);
        Assert.True(contents.IsSelfExtracting);
        Assert.True(contents.HeaderEncrypted);
        Assert.Equal(PasswordCheck.Correct, Check(exe, SamplePassword).Outcome);
        AssertOk(Extract(exe, SamplePassword));
        Assert.Equal(5000, new FileInfo(Path.Combine(Output, "rand.bin")).Length);
    }

    // ---- 組み立てた書庫 ----

    [Fact]
    public void 組み立てた書庫を正しいパスワードで開いて取り出せる()
    {
        var archive = Build(new SevenZipBuilder { Password = Password, EncryptHeaderPower = FastPower });

        var contents = Open(archive, Password);
        Assert.True(contents.HeaderEncrypted);
        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);

        AssertOk(Extract(archive, Password));
        foreach (var (name, data) in Files)
        {
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Output, name))), name);
        }
    }

    [Fact]
    public void 見出しの伸長後の大きさを大きく書いた書庫は尋ねる前に断る()
    {
        // int の最大より大きい。伸長も鍵作りも始めない
        var archive = Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower, HeaderChain = "lzma-aes",
            HeaderUnpackSize = (ulong)int.MaxValue + 1, HeaderSkipKey = true,
        });

        Assert.Throws<DamagedDataException>(() => Open(archive));
        Assert.Throws<DamagedDataException>(() => Open(archive, Password));
    }

    [Fact]
    public void AESだけの見出しで暗号文より大きく書いた書庫は断る()
    {
        var archive = Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower, HeaderUnpackSize = 1_000_000, HeaderSkipKey = true,
        });

        Assert.Throws<DamagedDataException>(() => Open(archive));
    }

    [Fact]
    public void 見出しの伸長後の大きさを小さく書いた書庫は書いた大きさで止めて合わないと言う()
    {
        // 書いた大きさまでしか読まないので、CRC が合わない
        var length = 0;
        Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower,
            HeaderTamper = header =>
            {
                length = header.Length;
                return header;
            },
        });
        var archive = Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower, HeaderUnpackSize = (ulong)length - 5,
        });

        Assert.Throws<WrongPasswordOrDamagedException>(() => Open(archive, Password));
    }

    [Theory]
    [InlineData("copy-aes")]
    [InlineData("bcj-lzma-aes")]
    [InlineData("aes-aes")]
    public void 認めない部品の並びの見出しは壊れているとして尋ねる前に断る(string chain)
    {
        var archive = Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower, HeaderChain = chain, HeaderSkipKey = true,
        });

        Assert.Throws<DamagedDataException>(() => Open(archive));
        Assert.Throws<DamagedDataException>(() => Open(archive, Password));
    }

    [Theory]
    [InlineData(25)]
    [InlineData(0x3F)]
    public void 見出しの鍵の回数が上限を超える書庫は尋ねる前に断る(int power)
    {
        var archive = Build(new SevenZipBuilder { Password = Password, EncryptHeaderPower = power, HeaderSkipKey = true });
        var reason = Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation));

        var error = Assert.Throws<ArchiveTooLargeException>(() => Open(archive));
        Assert.Equal(ArchiveLimit.KeyDerivation, error.Limit);
        Assert.Equal(reason, ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));

        var check = Check(archive, Password);
        Assert.Equal(PasswordCheck.Unreadable, check.Outcome);
        Assert.Equal(reason, check.Reason);
    }

    [Fact]
    public void 見出しの鍵の回数も合計に数える()
    {
        // 本体は 2 の 24 乗の塊が 256 個で、合計がちょうど上限。見出しの鍵の分で超える
        var builder = new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower, SkipKeyDerivation = true,
        };
        for (var i = 0; i < 256; i++)
        {
            builder.Folder($"aes:{SevenZipHeader.MaxKeyPower}", [($"f{i}.bin", [(byte)i])]);
        }

        var archive = Build(builder, addFiles: false);

        var check = Check(archive, Password);
        Assert.Equal(PasswordCheck.Unreadable, check.Outcome);
        Assert.Equal(Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation)), check.Reason);
    }

    [Fact]
    public void 見出しのCRCが合わない書庫はパスワードが違うか壊れていると言う()
    {
        var archive = Build(new SevenZipBuilder { Password = Password, EncryptHeaderPower = FastPower, HeaderCrcXor = 1 });

        Assert.Throws<WrongPasswordOrDamagedException>(() => Open(archive, Password));

        var check = Check(archive, Password);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);
    }

    [Fact]
    public void 見出しのCRCが無い書庫は尋ねずに開かない()
    {
        var archive = Build(new SevenZipBuilder { Password = Password, EncryptHeaderPower = FastPower, HeaderCrc = false });

        var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive));
        Assert.Null(error.PasswordFormat);
        Assert.Equal(Strings.Reason(new EncryptedHeaderException(new InvalidDataException())), Strings.Reason(error));
        Assert.Throws<EncryptedHeaderException>(() => Open(archive, Password));
    }

    [Fact]
    public void 復号した見出しに別の場所の見出しがあれば断る()
    {
        // 平文の見出しと同じく、AdditionalStreamsInfo は認めない
        var archive = Build(new SevenZipBuilder
        {
            Password = Password, EncryptHeaderPower = FastPower,
            HeaderTamper = static header => [header[0], 0x03, .. header[1..]],
        });

        Assert.Throws<DamagedDataException>(() => Open(archive, Password));
        Assert.Equal(PasswordCheck.Unreadable, Check(archive, Password).Outcome);
    }

    [Fact]
    public void SharpCompressの項目と数か名前か暗号化が違えば壊れているとして断る()
    {
        var archive = Sample("he_lzma2.7z");
        var content = SharpArchiveAccess.CheckSevenZipContent(archive, CancellationToken.None, password: SamplePassword)!;
        using var opened = SharpArchiveAccess.OpenSevenZip(archive, SamplePassword);
        var entries = opened.Entries.ToList<SharpCompress.Common.IEntry>();

        // 同じなら通る
        SharpArchiveAccess.VerifySevenZip(entries, content);

        // 数が違う
        Assert.Throws<DamagedDataException>(() => SharpArchiveAccess.VerifySevenZip(entries.SkipLast(1).ToList(), content));

        // 名前が違う
        var renamed = content with { Names = [.. content.Names!.Select(static (n, i) => i == 0 ? n + "x" : n)] };
        Assert.Throws<DamagedDataException>(() => SharpArchiveAccess.VerifySevenZip(entries, renamed));

        // 暗号化が違う
        var plain = content with { Folders = [.. content.Folders.Select(static f => f with { Encrypted = false })] };
        Assert.Throws<DamagedDataException>(() => SharpArchiveAccess.VerifySevenZip(entries, plain));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)] // 塊の CRC が無ければ見つけられない (見つけたのが CRC によることの確かめ)
    public void CRCをフォルダー側にだけ持つ書庫も見出しの暗号化によらず照合する(bool encryptHeader, bool folderCrc)
    {
        // 塊ごとに 1 個のファイルで、CRC は塊の側にだけ書く (#321)。中身は格納して AES で暗号化するので、
        // 暗号文を書き換えても復号と伸長は失敗せず、合わないことは CRC でしか分からない。
        // パスワードはいちばん小さい塊 (a.txt) で確かめるので、書き換えた b.bin があっても合っているとする
        var archive = Build(
            new SevenZipBuilder
            {
                Password = Password,
                EncryptHeaderPower = encryptHeader ? FastPower : null,
                Crc = false,
                FolderCrc = folderCrc,
                Tamper = static data =>
                {
                    var copy = (byte[])data.Clone();
                    copy[100] ^= 0x5A;
                    return copy;
                },
            }
            .Folder($"aes:{FastPower}", [Files[0]])
            .Folder($"aes:{FastPower}", [Files[1]]),
            addFiles: false);

        var contents = Open(archive, Password);
        Assert.Equal(encryptHeader, contents.HeaderEncrypted);

        if (!folderCrc)
        {
            // CRC が無いので、確かめずに使い、書き換えた中身のまま書き出される
            Assert.Equal(PasswordCheck.Unverified, Check(archive, Password).Outcome);
            var written = Extract(archive, Password);
            Assert.Equal(2, written.Extracted);
            Assert.False(Files[1].Data.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Output, "dir", "b.bin"))));
            return;
        }

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);

        var result = Extract(archive, Password);
        Assert.Equal(1, result.Extracted);
        Assert.Contains(result.Failed, static f => f.Name.Contains("b.bin", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(Output, "a.txt")));
        Assert.False(File.Exists(Path.Combine(Output, "dir", "b.bin")));

        var report = ArchiveInspector.Inspect(contents, Password);
        Assert.Contains(report.Findings, static f => f.Target.Contains("b.bin", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Findings, static f => f.Target.Contains("a.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void パスワードは例外の文にもファイルの記録にも入らない()
    {
        var archive = Build(new SevenZipBuilder { Password = Password, EncryptHeaderPower = FastPower });
        var texts = new List<string>();

        foreach (var password in new[] { Password, WrongPassword })
        {
            texts.Add(Check(archive, password).Reason ?? string.Empty);
            try
            {
                var contents = Open(archive, password);
                var result = Extract(archive, password, overwrite: true);
                texts.AddRange(result.Failed.Select(f => f.Reason));
                var report = ArchiveInspector.Inspect(contents, password);
                texts.AddRange(report.Findings.Select(f => $"{f.Target} {f.Detail}"));
            }
            catch (Exception ex)
            {
                texts.Add(ex.ToString());
            }
        }

        texts.AddRange(_log.Events.Select(e => $"{e.What} {e.Path}"));

        Assert.Contains(texts, static t => t.Contains(nameof(WrongPasswordOrDamagedException), StringComparison.Ordinal));
        foreach (var text in texts)
        {
            Assert.DoesNotContain("目印", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Secret", text, StringComparison.Ordinal);
        }
    }

    // ---- ツール ----

    /// <summary>見本に入れたファイル。出どころは Samples\SevenZip\README.md。</summary>
    private static (string Name, byte[] Data)[] SampleFiles(string sample)
    {
        var a = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("hello 539 ", 100)) + "\r\n");
        var b = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("second file ", 200)) + "\r\n");
        var rand = Enumerable.Range(1, 5000).Select(static i => (byte)(i % 251)).ToArray();

        return sample switch
        {
            "he_lzma2.7z" => [("a.txt", a), (Path.Combine("sub", "b.txt"), b), ("empty.txt", []), ("rand.bin", rand)],
            "he_emptyonly.7z" => [("empty.txt", [])],
            _ => [("a.txt", a)],
        };
    }

    private string Build(SevenZipBuilder builder, bool addFiles = true)
    {
        if (addFiles)
        {
            builder.Folder($"aes:{FastPower}", Files).Empty("empty.txt").Directory("dir");
        }

        var path = Path.Combine(_log.Root, $"test-{Guid.NewGuid():N}.7z");
        File.WriteAllBytes(path, builder.ToArray());
        return path;
    }

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Samples", "SevenZip", name);

    private static ArchiveContents Open(string archive, string? password = null)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None, password);

    private static PasswordCheckResult Check(string archive, string password)
        => ArchivePasswords.Check(archive, ArchiveFormat.SevenZip, password, NameReading.Default, null);

    /// <summary>取り出す。ライブラリの中で止まらなくなったら落とす。</summary>
    private ExtractResult Extract(string archive, string password, ExtractOverwrite? overwrite = null)
    {
        var task = Task.Run(() => ArchiveExtractor.Extract(
            archive, ArchiveFormat.SevenZip, NameReading.Default, null, Output, overwrite ?? false, null,
            CancellationToken.None, password: password));
        Assert.True(task.Wait(TimeSpan.FromSeconds(60)), "取り出しが終わらない");
        return task.Result;
    }

    private static void AssertOk(ExtractResult result)
        => Assert.True(
            result.Failed.Count == 0 && result.Rejected.Count == 0 && !result.Cancelled,
            $"取り出した {result.Extracted} / 失敗 [{string.Join(", ", result.Failed.Select(f => $"{f.Name}: {f.Reason}"))}] / 断った [{string.Join(", ", result.Rejected)}]");

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}

/// <summary>テストの道具。</summary>
internal static class StreamCounting
{
    /// <summary>最後まで読んで、読んだバイト数を返す。</summary>
    public static long CopyToCount(this Stream stream)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        return total;
    }
}
