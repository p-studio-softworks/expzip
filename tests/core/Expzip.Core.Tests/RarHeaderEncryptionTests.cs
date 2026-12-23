using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 名前まで暗号化した RAR5 (#539)。見出しは Expzip が自分で復号し、見出しごとに CRC を確かめてから既存の確かめにかけ、
/// SharpCompress に渡す。RAR4 は今までどおり開かない。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class RarHeaderEncryptionTests : IDisposable
{
    /// <summary>ログや文に紛れ込んでいないかを探す目印を含むパスワード。</summary>
    private const string Password = "pw-539-目印-Secret";

    private const string WrongPassword = "pw-539-違う-Secret";

    /// <summary>テストでは鍵を作る繰り返しを少なくして、速く走らせる。</summary>
    private const int FastPower = 4;

    /// <summary>SharpCompress のテスト用の書庫のパスワード。</summary>
    private const string SamplePassword = "test";

    private static readonly (string Name, byte[] Data)[] Files =
    [
        ("a.txt", Encoding.ASCII.GetBytes("first file in the encrypted archive")),
        ("dir/b.bin", Random(70_000, 1)),
    ];

    private readonly TraceLog _log = new();

    public RarHeaderEncryptionTests()
    {
        Output = Directory.CreateDirectory(Path.Combine(_log.Root, "out")).FullName;
    }

    private string Output { get; }

    public void Dispose() => _log.Dispose();

    // ---- SharpCompress のテスト用の書庫 ----

    [Fact]
    public void 見本はパスワードを渡さないと形式つきでパスワードを求める()
    {
        var archive = Sample("Rar5.encrypted_filesAndHeader.rar");

        var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive));
        Assert.Equal(ArchiveFormat.Rar, error.PasswordFormat);
        Assert.False(error.IsRar4);
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.Rar));
    }

    [Fact]
    public void 見本を正しいパスワードで開いて確かめて取り出せる()
    {
        var archive = Sample("Rar5.encrypted_filesAndHeader.rar");

        var contents = Open(archive, SamplePassword);
        Assert.True(contents.HeaderEncrypted);
        Assert.True(contents.RequiresPassword);
        Assert.NotEmpty(contents.Root.Files.Concat(contents.Root.Folders.SelectMany(static f => f.Files)));

        Assert.Equal(PasswordCheck.Correct, Check(archive, SamplePassword).Outcome);

        var result = Extract(archive, SamplePassword);
        AssertOk(result);
        Assert.False(result.PasswordMismatch);
        Assert.True(result.Extracted > 0);
    }

    [Fact]
    public void 見本を違うパスワードで開くとパスワードが違うと言う()
    {
        var archive = Sample("Rar5.encrypted_filesAndHeader.rar");

        Assert.Throws<WrongPasswordException>(() => Open(archive, "wrong"));
        var check = Check(archive, "wrong");
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.False(check.MaybeDamaged);
    }

    [Fact]
    public void 見本を中身を読む道と検査で読める()
    {
        var archive = Sample("Rar5.encrypted_filesAndHeader.rar");
        var contents = Open(archive, SamplePassword);
        var seen = 0;

        ArchiveContentReader.Visit(archive, contents, SamplePassword, item =>
        {
            using var stream = ArchiveContentReader.OpenChecked(item);
            stream.CopyToCount();
            seen++;
        }, CancellationToken.None);

        Assert.True(seen > 0);

        var report = ArchiveInspector.Inspect(contents, SamplePassword);
        Assert.False(report.PasswordMismatch);
        Assert.DoesNotContain(report.Findings, f => f.Issue is InspectionIssue.Unreadable or InspectionIssue.CrcMismatch);
    }

    [Fact]
    public void 名前まで暗号化したRAR4はパスワードを渡しても古い形式だと言って開かない()
    {
        var archive = Sample("Rar.encrypted_filesAndHeader.rar");

        foreach (var password in new string?[] { null, SamplePassword })
        {
            var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive, password));
            Assert.True(error.IsRar4);
            Assert.Null(error.PasswordFormat);
            Assert.Contains("RAR4", Strings.Reason(error));
        }
    }

    // ---- 組み立てた書庫 ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 組み立てた書庫を正しいパスワードで開いて取り出せる(bool encryptFiles)
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, FastPower), encryptFiles);

        var contents = Open(archive, Password);
        Assert.True(contents.HeaderEncrypted);
        Assert.True(contents.RequiresPassword);
        Assert.Contains(contents.Root.Files, static f => f.Name == "a.txt");
        Assert.Contains(contents.Root.Folders, static f => f.Name == "dir");

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        var result = Extract(archive, Password);
        AssertOk(result);
        AssertExtracted(Files);
    }

    [Fact]
    public void 自己解凍のRAR5でも同じようにパスワードを求めて開ける()
    {
        var rar = File.ReadAllBytes(Build(new RarSampleHeaderCrypt(Password, FastPower), encryptFiles: true));
        var exe = Path.Combine(_log.Root, $"sfx-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(exe, [.. "MZ"u8, .. new byte[1000], .. rar]);

        Assert.Equal(ArchiveFormat.Rar, ArchiveFormats.Detect(exe));
        Assert.Equal(ArchiveFormat.Rar, Assert.Throws<EncryptedHeaderException>(() => Open(exe)).PasswordFormat);
        Assert.Throws<WrongPasswordException>(() => Open(exe, WrongPassword));

        var contents = Open(exe, Password);
        Assert.True(contents.IsSelfExtracting);
        Assert.True(contents.HeaderEncrypted);
        Assert.Equal(PasswordCheck.Correct, Check(exe, Password).Outcome);
        AssertOk(Extract(exe, Password));
        AssertExtracted(Files);
    }

    [Fact]
    public void 確かめの値が違えばパスワードが違うと言う()
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, FastPower));

        Assert.Throws<WrongPasswordException>(() => Open(archive, WrongPassword));
        var check = Check(archive, WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.False(check.MaybeDamaged);
    }

    [Fact]
    public void 確かめの値が無ければCRCが合わないときパスワードが違うか壊れていると言う()
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, FastPower) { WithCheck = false });

        Assert.Throws<WrongPasswordOrDamagedException>(() => Open(archive, WrongPassword));
        var check = Check(archive, WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);

        // 正しいパスワードなら開く
        Assert.True(Open(archive, Password).HeaderEncrypted);
    }

    [Theory]
    [InlineData(0)] // 書庫の見出し
    [InlineData(1)] // ファイルの見出し
    public void 確かめの値が合ったあとで見出しのCRCが合わなければ壊れていると言う(int index)
    {
        var plain = Build(new RarSampleHeaderCrypt(Password, FastPower)
        {
            TamperPlain = (i, header) => i == index ? Flip(header, 0) : header,
        });
        Assert.Throws<DamagedDataException>(() => Open(plain, Password));

        var cipher = Build(new RarSampleHeaderCrypt(Password, FastPower)
        {
            TamperCipher = (i, header) => i == index ? Flip(header, header.Length - 1) : header,
        });
        Assert.Throws<DamagedDataException>(() => Open(cipher, Password));
    }

    [Fact]
    public void 見出しの鍵の回数が上限を超える書庫は尋ねる前に断る()
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, RarHeader.MaxKeyPower + 1) { SkipKeyDerivation = true });

        foreach (var password in new string?[] { null, Password })
        {
            var error = Assert.Throws<ArchiveTooLargeException>(() => Open(archive, password));
            Assert.Equal(ArchiveLimit.KeyDerivation, error.Limit);
        }

        Assert.Equal(
            Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation)),
            ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.Rar));
    }

    [Fact]
    public void 見出しの鍵の回数も合計に数える()
    {
        // SharpCompress が分割ファイルごとに 1 回、Expzip が見出しを解く鍵を 1 回と確かめの値の 2 回を作る
        var plain = RarHeader.Read(Build(null), CancellationToken.None);
        var encrypted = RarHeader.Read(Build(new RarSampleHeaderCrypt(Password, FastPower)), CancellationToken.None, Password);

        Assert.Empty(plain.HeaderKeyParts);
        Assert.Single(encrypted.HeaderKeyParts);
        Assert.Equal(
            RarEncryption.EstimateKeyRounds(plain, 1) + (4L << FastPower),
            RarEncryption.EstimateKeyRounds(encrypted, 1));
    }

    [Fact]
    public void 暗号の版を知らない書庫は今までどおり開かない()
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, FastPower) { Version = 1 });

        foreach (var password in new string?[] { null, Password })
        {
            var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive, password));
            Assert.Null(error.PasswordFormat);
            Assert.False(error.IsRar4);
        }
    }

    [Fact]
    public void 暗号化した見出しの中の辞書が大きすぎる書庫は断る()
    {
        var sample = new RarSample { HeaderCrypt = new RarSampleHeaderCrypt(Password, FastPower) }
            .File("a.txt", "A", dictionaryPower: 15);
        var archive = sample.Save(Path.Combine(_log.Root, $"dict-{Guid.NewGuid():N}.rar"));

        var error = Assert.Throws<ArchiveTooLargeException>(() => Open(archive, Password));
        Assert.Equal(ArchiveLimit.Memory, error.Limit);
    }

    [Fact]
    public void 暗号化の見出しが先頭に無い書庫は壊れているとして断る()
    {
        // 平文の書庫の見出しのあとに、暗号化の見出しを置く
        var archive = new RarSample()
            .Raw(EncryptionHeaderBytes())
            .File("a.txt", "A")
            .Save(Path.Combine(_log.Root, $"late-{Guid.NewGuid():N}.rar"));

        Assert.Throws<DamagedDataException>(() => Open(archive, Password));
    }

    [Fact]
    public void 中身だけ暗号化した書庫は今までどおり見出しを暗号化していないとする()
    {
        var archive = Build(null, encryptFiles: true);

        var contents = Open(archive);
        Assert.False(contents.HeaderEncrypted);
        Assert.True(contents.RequiresPassword);
        Assert.Empty(RarHeader.Read(archive, CancellationToken.None).HeaderKeyParts);
    }

    [Fact]
    public void パスワードは例外の文にもファイルの記録にも入らない()
    {
        var archive = Build(new RarSampleHeaderCrypt(Password, FastPower) { WithCheck = false }, encryptFiles: true);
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

    private string Build(RarSampleHeaderCrypt? headerCrypt, bool encryptFiles = false)
    {
        var sample = new RarSample { HeaderCrypt = headerCrypt };
        var crypt = encryptFiles ? new RarSampleCrypt(Password, FastPower) { Salt = Random(16, 7) } : null;
        foreach (var (name, data) in Files)
        {
            sample.File(name, data, crypt: crypt);
        }

        return sample.Save(Path.Combine(_log.Root, $"test-{Guid.NewGuid():N}.rar"));
    }

    /// <summary>暗号化の見出し (種類 4) だけを、確かめの値なしで組み立てる。</summary>
    private static byte[] EncryptionHeaderBytes()
    {
        var path = Path.GetTempFileName();
        try
        {
            new RarSample { HeaderCrypt = new RarSampleHeaderCrypt(Password, FastPower) { WithCheck = false, SkipKeyDerivation = true } }
                .Save(path);
            var bytes = File.ReadAllBytes(path);

            // しるし (8 バイト) のあとの、CRC (4)、大きさ (1)、中身 (種類 4、印 0、版、印、回数、塩 16)
            return bytes.AsSpan(8, 4 + 1 + 21).ToArray();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Flip(byte[] bytes, int index)
    {
        var copy = (byte[])bytes.Clone();
        copy[index] ^= 0x5A;
        return copy;
    }

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Samples", "Rar", name);

    private static ArchiveContents Open(string archive, string? password = null)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None, password);

    private static PasswordCheckResult Check(string archive, string password)
        => ArchivePasswords.Check(archive, ArchiveFormat.Rar, password, NameReading.Default, null);

    /// <summary>取り出す。ライブラリの中で止まらなくなったら落とす。</summary>
    private ExtractResult Extract(string archive, string password, ExtractOverwrite? overwrite = null)
    {
        var task = Task.Run(() => ArchiveExtractor.Extract(
            archive, ArchiveFormat.Rar, NameReading.Default, null, Output, overwrite ?? false, null,
            CancellationToken.None, password: password));
        Assert.True(task.Wait(TimeSpan.FromSeconds(120)), "取り出しが終わらない");
        return task.Result;
    }

    private void AssertExtracted((string Name, byte[] Data)[] files)
    {
        foreach (var (name, data) in files)
        {
            var path = Path.Combine(Output, name);
            Assert.True(File.Exists(path), $"{name} ができていない");
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{name} の中身が違う");
        }
    }

    private static void AssertOk(ExtractResult result)
        => Assert.True(
            result.Failed.Count == 0 && result.Rejected.Count == 0 && !result.Cancelled,
            $"取り出した {result.Extracted} / 失敗 [{string.Join(", ", result.Failed.Select(f => $"{f.Name}: {f.Reason}"))}] / 断った [{string.Join(", ", result.Rejected)}] / mismatch {result.PasswordMismatch}");

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
