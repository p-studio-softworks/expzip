using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// パスワード付きの 7z (中身だけを暗号化したもの) を読む (#365)。
/// 7z の AES はパスワードが合っているかを確かめる値を持たないので、間違いと壊れは同じ答えになる。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class SevenZipPasswordTests : IDisposable
{
    /// <summary>ログや文に紛れ込んでいないかを探す目印を含むパスワード。</summary>
    private const string Password = "pw-365-目印-Secret";

    private const string WrongPassword = "pw-365-違う-Secret";

    /// <summary>テストでは鍵を作る繰り返しを少なくして、速く走らせる。</summary>
    private const int FastPower = 6;

    private static readonly (string Name, byte[] Data)[] Files =
    [
        ("a.txt", Encoding.ASCII.GetBytes("first file in the encrypted folder")),
        ("b.bin", Random(70_000, 1)),
    ];

    private static readonly (string Name, byte[] Data)[] Others =
    [
        ("c.bin", Random(500, 2)),
    ];

    private readonly TraceLog _log = new();

    public SevenZipPasswordTests()
    {
        Output = Directory.CreateDirectory(Path.Combine(_log.Root, "out")).FullName;
    }

    private string Output { get; }

    public void Dispose() => _log.Dispose();

    // ---- 確かめ ----

    [Fact]
    public void 正しいパスワードは合っていると確かめる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
    }

    [Fact]
    public void 違うパスワードは違うと確かめる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));

        var result = Check(archive, WrongPassword);

        Assert.Equal(PasswordCheck.Wrong, result.Outcome);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void 暗号文が壊れていると違うと確かめる()
    {
        // 間違いと壊れは見分けられない。どちらも尋ね直す
        var archive = Build(b =>
        {
            b.Folder($"aes:{FastPower}", Files);
            b.Tamper = Flip;
        });

        Assert.Equal(PasswordCheck.Wrong, Check(archive, Password).Outcome);
    }

    [Fact]
    public void CRCが無いと確かめられないことにする()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files), crc: false);

        Assert.Equal(PasswordCheck.Unverified, Check(archive, Password).Outcome);
    }

    [Fact]
    public void いちばん小さい暗号化された塊で確かめる()
    {
        // 大きい塊は上限を超えるので、読むと確かめられない。小さい塊を選べば合っていると分かる
        var big = Random(SevenZipEncryption.CheckReadLimit + 100_000, 3);
        var archive = Build(b => b
            .Folder($"aes:{FastPower}", [("big.bin", big)])
            .Folder($"aes:{FastPower}", Others));

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
    }

    [Fact]
    public void 選んだ項目の塊で確かめる()
    {
        var archive = Build(b => b
            .Folder($"aes:{FastPower}", Files)
            .Folder($"aes:{FastPower}", Others));

        var scope = new EntrySelection(new HashSet<string> { "c.bin" });

        Assert.Equal(PasswordCheck.Correct, ArchivePasswords.Check(
            archive, ArchiveFormat.SevenZip, Password, NameReading.Default, scope).Outcome);
    }

    [Fact]
    public void 暗号化されていない書庫は合っていることにする()
    {
        var archive = Build(b => b.Folder("copy", Files));

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
    }

    [Fact]
    public void 長さが上限のパスワードで読める()
    {
        Assert.Equal(127, ArchivePasswords.MaxLength);
        Assert.Equal(ArchivePasswords.MaxLength, ArchivePasswords.MaxLengthFor(ArchiveFormat.SevenZip));
        var longest = string.Concat(Enumerable.Repeat("パスワード", 25)) + "ab";
        Assert.Equal(ArchivePasswords.MaxLength, longest.Length);

        var archive = Build(b => b.Folder($"aes:{FastPower}", Files), password: longest);

        Assert.Equal(PasswordCheck.Correct, Check(archive, longest).Outcome);
        Assert.Equal(PasswordCheck.Wrong, Check(archive, longest[..^1]).Outcome);

        var result = Extract(archive, longest);
        AssertOk(result);
        AssertExtracted(Files);
    }

    // ---- 7-Zip で作った見本 ----

    [Theory]
    [InlineData("7Zip.LZMA.Aes.7z")]
    [InlineData("7Zip.LZMA2.Aes.7z")]
    public void 見本の書庫を正しいパスワードで取り出せる(string name)
    {
        var archive = Sample(name);

        Assert.Equal(PasswordCheck.Correct, Check(archive, "testpassword").Outcome);

        var result = Extract(archive, "testpassword");
        AssertOk(result);
        Assert.True(result.Extracted > 0);
    }

    [Theory]
    [InlineData("7Zip.LZMA.Aes.7z")]
    [InlineData("7Zip.LZMA2.Aes.7z")]
    public void 見本の書庫を違うパスワードで取り出すとパスワードが違うか壊れていると言う(string name)
    {
        var archive = Sample(name);

        Assert.Equal(PasswordCheck.Wrong, Check(archive, WrongPassword).Outcome);

        var result = Extract(archive, WrongPassword);
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.NotEmpty(result.Failed);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void 見本の書庫の一覧はパスワード付きと分かる()
    {
        var contents = ArchiveReader.Open(Sample("7Zip.LZMA2.Aes.7z"), NameReading.Default, null, CancellationToken.None);

        Assert.True(contents.RequiresPassword);
    }

    // ---- 取り出し ----

    [Fact]
    public void 正しいパスワードで取り出すと元と同じ中身になる()
    {
        var archive = Build(b => b
            .Folder($"aes:{FastPower}", Files)
            .Folder("copy", Others));

        var result = Extract(archive, Password);

        AssertOk(result);
        Assert.False(result.PasswordMismatch);
        AssertExtracted([.. Files, .. Others]);
    }

    [Fact]
    public void 違うパスワードで取り出すと既にあるファイルを残して尋ね直す印を立てる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));
        foreach (var (name, _) in Files)
        {
            File.WriteAllText(Path.Combine(Output, name), "USER DATA");
        }

        var result = Extract(archive, WrongPassword, overwrite: true);

        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.NotEmpty(result.Failed);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        foreach (var (name, _) in Files)
        {
            Assert.Equal("USER DATA", File.ReadAllText(Path.Combine(Output, name)));
        }

        Assert.Empty(Directory.EnumerateFiles(Output, "~*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void 壊れた暗号文を取り出すと違うパスワードと同じに言う()
    {
        var archive = Build(b =>
        {
            b.Folder($"aes:{FastPower}", Files);
            b.Tamper = Flip;
        });

        var result = Extract(archive, Password);

        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.NotEmpty(result.Failed);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
    }

    [Fact]
    public void 暗号化されていない塊はパスワードが違っても取り出せる()
    {
        var archive = Build(b => b
            .Folder("copy", Others)
            .Folder($"aes:{FastPower}", Files));

        var result = Extract(archive, WrongPassword);

        Assert.True(result.PasswordMismatch, Describe(result));
        AssertExtracted(Others);
    }

    // ---- 中身を読む道 (検査とハッシュ値) ----

    [Fact]
    public void 中身を読む道で正しいパスワードなら元と同じ中身になる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));
        var seen = new Dictionary<string, byte[]>();

        ArchiveContentReader.Visit(archive, Open(archive), Password, item =>
        {
            Assert.True(item.Encrypted);
            Assert.True(item.CannotTellDamage);
            using var stream = ArchiveContentReader.OpenChecked(item);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            seen[item.Name] = copy.ToArray();
        }, CancellationToken.None);

        foreach (var (name, data) in Files)
        {
            Assert.True(data.AsSpan().SequenceEqual(seen[name]), name);
        }
    }

    [Fact]
    public void 中身を読む道で違うパスワードならパスワードが違うか壊れていると分かる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));
        var failures = new List<Exception>();

        try
        {
            ArchiveContentReader.Visit(archive, Open(archive), WrongPassword, item =>
            {
                try
                {
                    using var stream = ArchiveContentReader.OpenChecked(item);
                    stream.CopyTo(Stream.Null);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }, CancellationToken.None);
        }
        catch (WrongPasswordOrDamagedException ex)
        {
            failures.Add(ex);
        }

        Assert.NotEmpty(failures);
        Assert.All(failures, ex => Assert.IsType<WrongPasswordOrDamagedException>(ex));
        Assert.All(failures, ex => Assert.Equal(Strings.WrongPasswordOrDamaged, Strings.Reason(ex)));
    }

    [Fact]
    public void 検査で違うパスワードならパスワードが違うか壊れていると報告して尋ね直す印を立てる()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));

        var report = ArchiveInspector.Inspect(Open(archive), WrongPassword);

        Assert.True(report.PasswordMismatch);
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.Unreadable
                                              && f.Detail == Strings.WrongPasswordOrDamagedInspected);
        Assert.DoesNotContain(report.Findings, f => f.Issue == InspectionIssue.CrcMismatch);
    }

    [Fact]
    public void 検査で正しいパスワードなら読めない項目は無い()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));

        var report = ArchiveInspector.Inspect(Open(archive), Password);

        Assert.False(report.PasswordMismatch);
        Assert.DoesNotContain(report.Findings, f => f.Issue is InspectionIssue.Unreadable or InspectionIssue.CrcMismatch
                                                    or InspectionIssue.EncryptedNotChecked);
    }

    // ---- 鍵を作る繰り返しの回数 ----

    [Theory]
    [InlineData(0)]
    [InlineData(0x3F)]
    public void 回数の端の値でも読める(int power)
    {
        // 0 は 1 回、0x3F は鍵をそのまま書く形
        var archive = Build(b => b.Folder($"aes:{power}", Files));

        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));
        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        AssertOk(Extract(archive, Password));
        AssertExtracted(Files);
    }

    [Fact]
    public void 回数が上限の塊は尋ねる前に断らない()
    {
        // 2 の 24 乗。鍵は作らず、見積もりだけを確かめる
        var archive = Build(b => b.Folder($"aes:{SevenZipHeader.MaxKeyPower}", Files), skipKey: true);

        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));
    }

    [Theory]
    [InlineData(25)]
    [InlineData(40)]
    [InlineData(62)]
    public void 回数が上限を超える塊は尋ねる前に断る(int power)
    {
        var archive = Build(b => b.Folder($"aes:{power}", Files), skipKey: true);
        var reason = Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation));

        Assert.Equal(reason, ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));

        var check = Check(archive, Password);
        Assert.Equal(PasswordCheck.Unreadable, check.Outcome);
        Assert.Equal(reason, check.Reason);

        // 取り出しでも、伸長を始める前に断る。ほかの上限と同じく例外で知らせ、画面が理由を出す
        var failure = Assert.Throws<AggregateException>(() => Extract(archive, Password));
        var tooLarge = Assert.IsType<ArchiveTooLargeException>(failure.InnerException);
        Assert.Equal(ArchiveLimit.KeyDerivation, tooLarge.Limit);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Output));
    }

    [Fact]
    public void 回数の合計が上限ちょうどなら断らない()
    {
        // 2 の 24 乗の塊が 256 個で、合計 2 の 32 乗
        var archive = Build(b => ManyFolders(b, SevenZipHeader.MaxKeyPower, 256), skipKey: true);

        Assert.Equal(SevenZipHeader.MaxKeyRounds, 256L << SevenZipHeader.MaxKeyPower);
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));
    }

    [Fact]
    public void 回数の合計が上限を超えると尋ねる前に断る()
    {
        var archive = Build(b => ManyFolders(b, SevenZipHeader.MaxKeyPower, 257), skipKey: true);

        Assert.Equal(
            Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation)),
            ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));
    }

    [Fact]
    public void 既定の回数なら塊が多くても断らない()
    {
        // 7-Zip は 2 の 19 乗で作る。まとめずに 4,096 個のファイルを入れた書庫
        var archive = Build(b => ManyFolders(b, 19, 4096), skipKey: true);

        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.SevenZip));
    }

    [Fact]
    public void パスワードを渡さなければ回数を確かめない()
    {
        // 一覧を読むだけなら鍵を作らないので、回数の多い書庫も開ける
        var archive = Build(b => b.Folder("aes:30", Files), skipKey: true);

        var contents = Open(archive);

        Assert.True(contents.RequiresPassword);
        Assert.NotNull(SharpArchiveAccess.CheckSevenZipContent(archive, CancellationToken.None));
    }

    // ---- 名前まで暗号化した書庫 ----

    [Fact]
    public void 名前まで暗号化した書庫はパスワードを求め同じパスワードで確かめられる()
    {
        // 詳しい確かめは SevenZipHeaderEncryptionTests (#539)
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files), headerPower: FastPower);

        var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive));
        Assert.Equal(ArchiveFormat.SevenZip, error.PasswordFormat);
        Assert.Throws<EncryptedHeaderException>(
            () => SharpArchiveAccess.CheckSevenZipContent(archive, CancellationToken.None, decrypting: true));

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        Assert.Equal(PasswordCheck.Wrong, Check(archive, WrongPassword).Outcome);
    }

    // ---- パスワードが残らないこと ----

    [Fact]
    public void パスワードは結果の文にも例外の文にもファイルの記録にも入らない()
    {
        var archive = Build(b => b.Folder($"aes:{FastPower}", Files));
        var texts = new List<string>();

        foreach (var password in new[] { Password, WrongPassword })
        {
            texts.Add(Check(archive, password).Reason ?? string.Empty);
            var result = Extract(archive, password, overwrite: true);
            texts.AddRange(result.Failed.Select(f => f.Reason));
            texts.AddRange(result.Rejected);

            var report = ArchiveInspector.Inspect(Open(archive), password);
            texts.AddRange(report.Findings.Select(f => $"{f.Target} {f.Detail}"));

            try
            {
                ArchiveContentReader.Visit(archive, Open(archive), password, item =>
                {
                    try
                    {
                        using var stream = ArchiveContentReader.OpenChecked(item);
                        stream.CopyTo(Stream.Null);
                    }
                    catch (Exception ex)
                    {
                        texts.Add(ex.ToString());
                    }
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                texts.Add(ex.ToString());
            }
        }

        // 間違いか壊れを表す例外の文は固定
        texts.Add(new WrongPasswordOrDamagedException(new InvalidDataException()).ToString());
        texts.AddRange(_log.Events.Select(e => $"{e.What} {e.Path}"));

        Assert.NotEmpty(_log.Events);
        foreach (var text in texts)
        {
            Assert.DoesNotContain("目印", text, StringComparison.Ordinal);
            Assert.DoesNotContain("違う-Secret", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Secret", text, StringComparison.Ordinal);
        }
    }

    // ---- ツール ----

    private static void ManyFolders(SevenZipBuilder builder, int power, int count)
    {
        for (var i = 0; i < count; i++)
        {
            builder.Folder($"aes:{power}", [($"f{i}.bin", [(byte)i])]);
        }
    }

    private static byte[] Flip(byte[] packed)
    {
        for (var i = 0; i < Math.Min(64, packed.Length); i++)
        {
            packed[i] ^= 0x5A;
        }

        return packed;
    }

    private string Build(
        Action<SevenZipBuilder> configure, bool crc = true, string password = Password, bool skipKey = false,
        int? headerPower = null)
    {
        var builder = new SevenZipBuilder
        {
            Crc = crc,
            Password = password,
            SkipKeyDerivation = skipKey,
            EncryptHeaderPower = headerPower,
        };
        configure(builder);
        var path = Path.Combine(_log.Root, $"test-{Guid.NewGuid():N}.7z");
        File.WriteAllBytes(path, builder.ToArray());
        return path;
    }

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Samples", "SevenZip", name);

    private static ArchiveContents Open(string archive)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);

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

    private void AssertExtracted((string Name, byte[] Data)[] files)
    {
        foreach (var (name, data) in files)
        {
            var path = Path.Combine(Output, name);
            Assert.True(File.Exists(path), $"{name} ができていない");
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{name} の中身が違う");
        }

        Assert.Empty(Directory.EnumerateFiles(Output, "~*.tmp", SearchOption.AllDirectories));
    }

    private static void AssertOk(ExtractResult result)
        => Assert.True(result.Failed.Count == 0 && result.Rejected.Count == 0 && !result.Cancelled, Describe(result));

    private static string Describe(ExtractResult result)
        => $"取り出した {result.Extracted} / 失敗 [{string.Join(", ", result.Failed.Select(f => $"{f.Name}: {f.Reason}"))}] / 断った [{string.Join(", ", result.Rejected)}] / mismatch {result.PasswordMismatch}";

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
