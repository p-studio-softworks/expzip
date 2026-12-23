using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// パスワード付きの RAR (中身だけを暗号化したもの) を読む (#365)。
/// RAR5 は確かめの値で間違いを言い切れる。RAR4 と、確かめの値の無いものは、7z と同じく間違いと壊れを見分けない。
/// SharpCompress は暗号化された項目の CRC と BLAKE2 を確かめないので、Expzip が照合して、合わない中身を残さないことも確かめる。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class RarPasswordTests : IDisposable
{
    /// <summary>ログや文に紛れ込んでいないかを探す目印を含むパスワード。</summary>
    private const string Password = "pw-365-目印-Secret";

    private const string WrongPassword = "pw-365-違う-Secret";

    /// <summary>RAR4 の見本のパスワード。RAR4 は ASCII のパスワードしか読めない (SharpCompress の都合。下のテストを参照)。</summary>
    private const string Rar4Password = "pw-365-Secret";

    private const string Rar4WrongPassword = "pw-365-Wrong";

    /// <summary>テストでは鍵を作る繰り返しを少なくして、速く走らせる。</summary>
    private const int FastPower = 4;

    /// <summary>SharpCompress のテスト用の書庫のパスワード。</summary>
    private const string SamplePassword = "test";

    private static readonly (string Name, byte[] Data)[] Files =
    [
        ("a.txt", Encoding.ASCII.GetBytes("first file in the encrypted archive")),
        ("b.bin", Random(70_000, 1)),
    ];

    private readonly TraceLog _log = new();

    public RarPasswordTests()
    {
        Output = Directory.CreateDirectory(Path.Combine(_log.Root, "out")).FullName;
    }

    private string Output { get; }

    public void Dispose() => _log.Dispose();

    // ---- SharpCompress のテスト用の書庫 ----

    [Theory]
    [InlineData("Rar.encrypted_filesOnly.rar")]
    [InlineData("Rar5.encrypted_filesOnly.rar")]
    public void 見本の書庫を正しいパスワードで確かめて取り出せる(string name)
    {
        var archive = Sample(name);

        Assert.Equal(PasswordCheck.Correct, Check(archive, SamplePassword).Outcome);

        var contents = Open(archive);
        Assert.True(contents.RequiresPassword);
        var result = Extract(archive, SamplePassword);
        AssertOk(result);
        Assert.Equal(contents.FileCount, result.Extracted);
    }

    [Fact]
    public void RAR5の見本は確かめの値で違うと言い切る()
    {
        var archive = Sample("Rar5.encrypted_filesOnly.rar");

        var check = Check(archive, "wrong");
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.False(check.MaybeDamaged);

        var result = Extract(archive, "wrong");
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.NotEmpty(result.Failed);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordItem, f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RAR5の見本は照合の鍵で変換したCRCを持つ()
    {
        using var session = RarAccess.Open(Sample("Rar5.encrypted_filesOnly.rar"), NameReading.Default, null, CancellationToken.None);

        Assert.All(session.Layout.Items.Where(static i => i.Crypt is not null && !i.IsDirectory), static i =>
        {
            Assert.True(i.Crypt!.HashMac);
            Assert.NotNull(i.Crypt.Check);
            Assert.Same(i.Crypt, i.Hash!.Mac);
        });
    }

    [Fact]
    public void RAR4の見本は違うパスワードだと違うか壊れていると言う()
    {
        var archive = Sample("Rar.encrypted_filesOnly.rar");

        var check = Check(archive, "wrong");
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);

        var result = Extract(archive, "wrong");
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.NotEmpty(result.Failed);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void BLAKE2spの値が見本の書庫と合う()
    {
        // 暗号化されていない書庫では SharpCompress も照合するが、Expzip の BLAKE2sp が同じ値を出すかを、書庫の値で直接確かめる
        using var session = RarAccess.Open(Sample("Rar5.crc_blake2.rar"), NameReading.Default, null, CancellationToken.None);
        var checkedCount = 0;
        for (var i = 0; i < session.Entries.Count; i++)
        {
            if (session.ItemAt(i).Hash?.Blake2 is not { } expected || session.Entries[i].IsDirectory)
            {
                continue;
            }

            var blake2 = new Blake2sp();
            using (var stream = session.Entries[i].OpenEntryStream())
            {
                var buffer = new byte[81920];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    blake2.Update(buffer.AsSpan(0, read));
                }
            }

            Assert.Equal(expected, blake2.Final());
            checkedCount++;
        }

        Assert.True(checkedCount > 0);
    }

    [Fact]
    public void 名前まで暗号化したRAR4は今までどおり開かない()
    {
        var archive = Sample("Rar.encrypted_filesAndHeader.rar");
        var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive));
        Assert.True(error.IsRar4);
        Assert.Null(error.PasswordFormat);
        Assert.Throws<EncryptedHeaderException>(
            () => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None, password: SamplePassword));

        var check = Check(archive, SamplePassword);
        Assert.Equal(PasswordCheck.Unreadable, check.Outcome);
        Assert.Equal(Strings.Reason(new EncryptedHeaderException(new InvalidDataException(), isRar4: true)), check.Reason);
        Assert.Contains("RAR4", check.Reason);
    }

    [Fact]
    public void 名前まで暗号化したRAR5はパスワードを求め同じパスワードで確かめられる()
    {
        var archive = Sample("Rar5.encrypted_filesAndHeader.rar");
        var error = Assert.Throws<EncryptedHeaderException>(() => Open(archive));
        Assert.Equal(ArchiveFormat.Rar, error.PasswordFormat);

        Assert.Equal(PasswordCheck.Correct, Check(archive, SamplePassword).Outcome);
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "wrong").Outcome);
    }

    // ---- RAR5 (組み立てた書庫) ----

    [Fact]
    public void RAR5で正しいパスワードなら元と同じ中身になる()
    {
        var archive = Build5(Files, Crypt());

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        var result = Extract(archive, Password);
        AssertOk(result);
        Assert.False(result.PasswordMismatch);
        AssertExtracted(Files);
    }

    [Fact]
    public void RAR5で違うパスワードなら違うと言い切り既にあるファイルを残す()
    {
        var archive = Build5(Files, Crypt());
        foreach (var (name, _) in Files)
        {
            File.WriteAllText(Path.Combine(Output, name), "USER DATA");
        }

        var check = Check(archive, WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.False(check.MaybeDamaged);
        Assert.Null(check.Reason);

        var result = Extract(archive, WrongPassword, overwrite: true);
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordItem, f.Reason));
        AssertUserData();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RAR5で暗号文が壊れていれば書き出さず既にあるファイルを残す(bool blake2)
    {
        // 確かめの値は合うので、パスワードは合っていると分かる。中身の照合で合わないので、壊れた中身を残さない
        var archive = Build5(Files, Crypt() with { Tamper = Flip, Blake2 = blake2 });
        foreach (var (name, _) in Files)
        {
            File.WriteAllText(Path.Combine(Output, name), "USER DATA");
        }

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);

        var result = Extract(archive, Password, overwrite: true);
        Assert.Equal(Files.Length, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        AssertUserData();
    }

    [Fact]
    public void RAR5で壊れた暗号文は新しいファイルとしても残さない()
    {
        var archive = Build5(Files, Crypt() with { Tamper = Flip });

        var result = Extract(archive, Password);

        Assert.NotEmpty(result.Failed);
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RAR5で照合の鍵を使わないCRCとBLAKE2も確かめる()
    {
        foreach (var blake2 in new[] { false, true })
        {
            var good = Build5(Files, Crypt() with { HashMac = false, Blake2 = blake2 });
            AssertOk(Extract(good, Password, overwrite: true));
            AssertExtracted(Files);

            var bad = Build5(Files, Crypt() with { HashMac = false, Blake2 = blake2, Tamper = Flip });
            var result = Extract(bad, Password, overwrite: true);
            Assert.Equal(Files.Length, result.Failed.Count);
        }
    }

    [Fact]
    public void RAR5で照合の鍵で変換したBLAKE2を確かめる()
    {
        var archive = Build5(Files, Crypt() with { Blake2 = true });

        AssertOk(Extract(archive, Password));
        AssertExtracted(Files);
    }

    [Fact]
    public void RAR5で確かめの値の検査の値が合わなければ中身を読んで確かめる()
    {
        // 確かめの値を信用しない。中身の照合で確かめる (間違いと壊れは見分けない)
        var archive = Build5(Files, Crypt() with { BadCheckSum = true });

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        var check = Check(archive, WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);

        AssertOk(Extract(archive, Password));
        AssertExtracted(Files);
    }

    [Fact]
    public void RAR5で選んだ項目で確かめる()
    {
        // 確かめの値の無い書庫で、大きい項目は上限を超えるので読むと確かめられない。選んだ小さい項目なら分かる
        var big = Random(RarEncryption.CheckReadLimit + 100_000, 3);
        var archive = Build5([("big.bin", big), ("c.bin", Random(500, 2))], Crypt() with { BadCheckSum = true });

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        var scope = new EntrySelection(new HashSet<string> { "big.bin" });
        Assert.Equal(PasswordCheck.Unverified, ArchivePasswords.Check(
            archive, ArchiveFormat.Rar, Password, NameReading.Default, scope).Outcome);
    }

    [Fact]
    public void 暗号化されていない項目はパスワードが違っても取り出せる()
    {
        var plain = new RarSample().File("plain.txt", "PLAIN");
        foreach (var (name, data) in Files)
        {
            plain.File(name, data, crypt: Crypt());
        }

        var archive = plain.Save(Path.Combine(_log.Root, $"mixed-{Guid.NewGuid():N}.rar"));

        var result = Extract(archive, WrongPassword);

        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.Equal("PLAIN", File.ReadAllText(Path.Combine(Output, "plain.txt")));
    }

    [Fact]
    public void 暗号化されていない書庫は合っていることにする()
    {
        var archive = new RarSample().File("a.txt", "A").Save(Path.Combine(_log.Root, "plain.rar"));

        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
    }

    [Fact]
    public void 長さが上限のパスワードで読める()
    {
        Assert.Equal(ArchivePasswords.MaxLength, ArchivePasswords.MaxLengthFor(ArchiveFormat.Rar));
        Assert.Null(ArchivePasswords.MaxLengthFor(ArchiveFormat.Zip));
        var longest = string.Concat(Enumerable.Repeat("パスワード", 25)) + "ab";
        Assert.Equal(ArchivePasswords.MaxLength, longest.Length);

        var archive = Build5(Files, new RarSampleCrypt(longest, FastPower));

        Assert.Equal(PasswordCheck.Correct, Check(archive, longest).Outcome);
        Assert.Equal(PasswordCheck.Wrong, Check(archive, longest[..^1]).Outcome);
        AssertOk(Extract(archive, longest));
        AssertExtracted(Files);
    }

    // ---- 中身を読む道 (検査とハッシュ値) ----

    [Fact]
    public void 中身を読む道で正しいパスワードなら元と同じ中身になる()
    {
        var archive = Build5(Files, Crypt());
        var seen = new Dictionary<string, byte[]>();

        ArchiveContentReader.Visit(archive, Open(archive), Password, item =>
        {
            Assert.True(item.Encrypted);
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
    public void 中身を読む道で壊れた暗号文ならパスワードが違うか壊れていると分かる()
    {
        var archive = Build5(Files, Crypt() with { Tamper = Flip });
        var failures = new List<Exception>();

        ArchiveContentReader.Visit(archive, Open(archive), Password, item =>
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

        Assert.Equal(Files.Length, failures.Count);
        Assert.All(failures, ex => Assert.IsType<WrongPasswordOrDamagedException>(ex));
    }

    [Fact]
    public void 検査で違うパスワードなら尋ね直す印を立てる()
    {
        var archive = Build5(Files, Crypt());

        var report = ArchiveInspector.Inspect(Open(archive), WrongPassword);

        Assert.True(report.PasswordMismatch);
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.Unreadable);
        Assert.DoesNotContain(report.Findings, f => f.Issue == InspectionIssue.CrcMismatch);
    }

    [Fact]
    public void 検査で正しいパスワードなら読めない項目は無い()
    {
        var archive = Build5(Files, Crypt());

        var report = ArchiveInspector.Inspect(Open(archive), Password);

        Assert.False(report.PasswordMismatch);
        Assert.DoesNotContain(report.Findings, f => f.Issue is InspectionIssue.Unreadable or InspectionIssue.CrcMismatch
                                                    or InspectionIssue.EncryptedNotChecked);
    }

    [Fact]
    public void 検査で壊れた暗号文なら読めない項目として報告する()
    {
        var archive = Build5(Files, Crypt() with { Tamper = Flip });

        var report = ArchiveInspector.Inspect(Open(archive), Password);

        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.Unreadable
                                              && f.Detail == Strings.WrongPasswordOrDamagedInspected);
    }

    // ---- RAR4 (組み立てた書庫) ----

    [Fact]
    public void RAR4で正しいパスワードなら元と同じ中身になる()
    {
        var archive = Build4(Files, Rar4Password);

        Assert.Equal(PasswordCheck.Correct, Check(archive, Rar4Password).Outcome);
        AssertOk(Extract(archive, Rar4Password));
        AssertExtracted(Files);
    }

    [Fact]
    public void RAR4で違うパスワードなら違うか壊れていると言い既にあるファイルを残す()
    {
        var archive = Build4(Files, Rar4Password);
        foreach (var (name, _) in Files)
        {
            File.WriteAllText(Path.Combine(Output, name), "USER DATA");
        }

        var check = Check(archive, Rar4WrongPassword);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);

        var result = Extract(archive, Rar4WrongPassword, overwrite: true);
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.Equal(Files.Length, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        AssertUserData();
    }

    [Fact]
    public void RAR4で暗号文が壊れていれば書き出さない()
    {
        var archive = Build4(Files, Rar4Password, b => b.Tamper = Flip);

        var result = Extract(archive, Rar4Password);

        Assert.Equal(Files.Length, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RAR4でsaltの無い項目は対応していないと言う()
    {
        // SharpCompress は salt が無いと復号せずに暗号文をそのまま出す。書き出す前に断る
        var archive = Build4(Files, Rar4Password, b => b.NoSalt = true);

        var result = Extract(archive, Rar4Password);

        Assert.All(result.Failed, f => Assert.Equal(
            Strings.Reason(new UnsupportedRarException(UnsupportedRar.Encryption)), f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
        Assert.Equal(PasswordCheck.Unverified, Check(archive, Rar4Password).Outcome);
    }

    [Fact]
    public void RAR4でパスワードを渡さなければ中身を書き出さない()
    {
        var archive = Build4(Files, Rar4Password);

        var result = ArchiveExtractor.Extract(archive, ArchiveFormat.Rar, NameReading.Default, null, Output,
            ExtractOverwrite.Only([]), null, CancellationToken.None);

        Assert.Equal(Files.Length, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Strings.PasswordNotSupported, f.Reason));
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    /// <summary>UTF-16 で 28 文字の英数字。RAR4 で UnRAR が鍵を作る途中に列を書き換えない、いちばん長いパスワード (#547)。</summary>
    private const string Rar4Ascii28 = "Abcdefghij0123456789KLMNOPQR";

    /// <summary>UTF-16 で 29 文字の英数字。RAR4 で UnRAR が鍵を作る途中に列を書き換え始める長さ (#547)。</summary>
    private const string Rar4Ascii29 = "Abcdefghij0123456789KLMNOPQRS";

    [Theory]
    [InlineData("パスワード")]
    [InlineData(Rar4Ascii29)]
    public void RAR4でASCII以外や29文字以上のパスワードは正しくても今は読めない(string password)
    {
        // RAR4 の鍵はパスワードを UTF-16LE で扱い、29 文字以上では UnRAR が鍵を作る途中に列を書き換える。SharpCompress 0.50.12 (CryptKey3) は
        // UTF-8 のバイト列を文字の番号で拾い、書き換えもなぞらないので、違う鍵になる。直ったら (#547) このテストが落ちるので、
        // そのときに仕様書と案内を見直す
        var archive = Build4(Files, password);

        var check = Check(archive, password);

        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        Assert.True(check.MaybeDamaged);
        Assert.True(check.Rar4UnsupportedPassword);
        Assert.Empty(Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RAR4で28文字の英数字のパスワードは読める()
    {
        var archive = Build4(Files, Rar4Ascii28);

        Assert.Equal(PasswordCheck.Correct, Check(archive, Rar4Ascii28).Outcome);
        var result = Extract(archive, Rar4Ascii28);
        Assert.Empty(result.Failed);
        foreach (var (name, data) in Files)
        {
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(Output, name)));
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(Rar4Ascii28, false)]
    [InlineData(Rar4Ascii29, true)]
    [InlineData("パスワード", true)]
    [InlineData("café", true)]
    public void RAR4で対応していないパスワードを見分ける(string password, bool unsupported)
        => Assert.Equal(unsupported, RarEncryption.IsRar4Unsupported(password));

    [Theory]
    [InlineData("パスワード")]
    [InlineData(Rar4Ascii29)]
    public void RAR4でASCII以外や29文字以上のパスワードが合わなければ対応していないと言う(string password)
    {
        // 確かめで尋ね直す文、展開とハッシュ値の理由、検査の理由のすべてで、パスワードの違いでなく対応していないと言う
        var archive = Build4(Files, password);
        foreach (var (name, _) in Files)
        {
            File.WriteAllText(Path.Combine(Output, name), "USER DATA");
        }

        var result = Extract(archive, password, overwrite: true);
        Assert.True(result.PasswordMismatch, Describe(result));
        Assert.Equal(Files.Length, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.Equal(Strings.Rar4UnsupportedPassword, f.Reason));
        AssertUserData();

        var failures = new List<Exception>();
        ArchiveContentReader.Visit(archive, Open(archive), password, item =>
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
        Assert.Equal(Files.Length, failures.Count);
        Assert.All(failures, ex => Assert.Equal(Strings.Rar4UnsupportedPassword, Strings.Reason(ex)));

        var report = ArchiveInspector.Inspect(Open(archive), password);
        Assert.True(report.PasswordMismatch);
        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.Unreadable
                                              && f.Detail == Strings.Rar4UnsupportedPasswordInspected);
        Assert.DoesNotContain(report.Findings, f => f.Detail == Strings.WrongPasswordOrDamagedInspected);
    }

    [Fact]
    public void 英数字だけの28文字までのパスワードやRAR5では今までの文のまま()
    {
        // RAR4 で ASCII だけの違うパスワード
        var rar4 = Build4(Files, Rar4Password);
        var check = Check(rar4, Rar4WrongPassword);
        Assert.False(check.Rar4UnsupportedPassword);
        Assert.All(Extract(rar4, Rar4WrongPassword).Failed, f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));

        // RAR4 で ASCII だけの正しいパスワードでも、暗号文が壊れていれば
        var damaged = Build4(Files, Rar4Password, b => b.Tamper = Flip);
        Assert.All(Extract(damaged, Rar4Password, overwrite: true).Failed,
            f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));

        // RAR5 は ASCII 以外の文字を含むパスワードを読める。違えば「パスワードが違います」、壊れていれば今までの文
        var rar5 = Build5(Files, new RarSampleCrypt("パスワード", FastPower) { BadCheckSum = true });
        Assert.Equal(PasswordCheck.Correct, Check(rar5, "パスワード").Outcome);
        var wrong5 = Check(rar5, "パスワート");
        Assert.Equal(PasswordCheck.Wrong, wrong5.Outcome);
        Assert.False(wrong5.Rar4UnsupportedPassword);
        var damaged5 = Build5(Files, new RarSampleCrypt("パスワード", FastPower) { Tamper = Flip });
        Assert.All(Extract(damaged5, "パスワード", overwrite: true).Failed,
            f => Assert.Equal(Strings.WrongPasswordOrDamaged, f.Reason));
    }

    // ---- 鍵を作る繰り返しの回数 ----

    [Theory]
    [InlineData(0)]
    [InlineData(RarHeader.MaxKeyPower)]
    public void 回数の端の値でも読める(int power)
    {
        var archive = Build5([Files[0]], new RarSampleCrypt(Password, power));

        Assert.Null(ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.Rar));
        Assert.Equal(PasswordCheck.Correct, Check(archive, Password).Outcome);
        AssertOk(Extract(archive, Password));
        AssertExtracted([Files[0]]);
    }

    [Theory]
    [InlineData(RarHeader.MaxKeyPower + 1)]
    [InlineData(255)]
    public void 回数が上限を超える項目は一覧を読む時点で断る(int power)
    {
        var archive = Build5([Files[0]], new RarSampleCrypt(Password, power) { SkipKeyDerivation = true });
        var reason = Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation));

        Assert.Throws<ArchiveTooLargeException>(() => Open(archive));
        Assert.Equal(reason, ArchivePasswords.RefusalBeforeAsking(archive, ArchiveFormat.Rar));
        var check = Check(archive, Password);
        Assert.Equal(PasswordCheck.Unreadable, check.Outcome);
        Assert.Equal(reason, check.Reason);
    }

    [Fact]
    public void RAR5で回数の合計が上限ちょうどまでなら断らず超えると尋ねる前に断る()
    {
        // salt と回数の組ごとに、SharpCompress が 1 回、Expzip が 2 回作る。2 の 24 乗回 × 3 × 85 組は 2 の 32 乗以下、86 組は超える
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(ManySalts(85), ArchiveFormat.Rar));
        Assert.Equal(
            Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation)),
            ArchivePasswords.RefusalBeforeAsking(ManySalts(86), ArchiveFormat.Rar));
    }

    [Fact]
    public void RAR5で同じsaltの項目は鍵を1回だけ数える()
    {
        var salt = Random(16, 9);
        var sample = new RarSample();
        for (var i = 0; i < 200; i++)
        {
            sample.File($"f{i}.bin", [(byte)i], crypt: new RarSampleCrypt(Password, RarHeader.MaxKeyPower)
            {
                Salt = salt,
                SkipKeyDerivation = true,
            });
        }

        var archive = sample.Save(Path.Combine(_log.Root, "same-salt.rar"));

        Assert.Equal(3L << RarHeader.MaxKeyPower,
            RarEncryption.EstimateKeyRounds(RarHeader.Read(archive, CancellationToken.None), Password.Length));
    }

    [Fact]
    public void RAR4の鍵作りはパスワードの長さで数える()
    {
        // 1 回の繰り返しで (2 × 文字数 + 11) バイトを SHA-1 に通す。1 バイトを 7z の 2 の 14 乗回と数える
        Assert.Equal(13L << 14, RarEncryption.Rar4KeyRounds(1));
        Assert.Equal(19L << 14, RarEncryption.Rar4KeyRounds(4));
        Assert.Equal(265L << 14, RarEncryption.Rar4KeyRounds(ArchivePasswords.MaxLength));

        // 上限までの部分の数。127 文字で 989 個、1 文字で 20,164 個
        Assert.Equal(989L, RarEncryption.MaxKeyRounds / RarEncryption.Rar4KeyRounds(ArchivePasswords.MaxLength));
        Assert.Equal(20_164L, RarEncryption.MaxKeyRounds / RarEncryption.Rar4KeyRounds(1));

        var layout = RarHeader.Read(ManyRar4(10), CancellationToken.None);
        Assert.Equal(10 * RarEncryption.Rar4KeyRounds(32), RarEncryption.EstimateKeyRounds(layout, 32));
    }

    [Fact]
    public void RAR4で1文字でも上限を超える書庫は尋ねる前に断る()
    {
        // 尋ねる前はパスワードの長さが分からないので、いちばん短い 1 文字で見積もる
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(ManyRar4(20_164), ArchiveFormat.Rar));
        Assert.Equal(
            Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation)),
            ArchivePasswords.RefusalBeforeAsking(ManyRar4(20_165), ArchiveFormat.Rar));
    }

    [Fact]
    public void RAR4で長いパスワードだと上限を超える書庫は確かめるときに断る()
    {
        var longest = new string('p', ArchivePasswords.MaxLength);
        var atLimit = ManyRar4(989);
        var over = ManyRar4(990);
        var reason = Strings.Reason(new ArchiveTooLargeException(ArchiveLimit.KeyDerivation));

        // 尋ねる前には断らない (短いパスワードなら読めるため)
        Assert.Null(ArchivePasswords.RefusalBeforeAsking(over, ArchiveFormat.Rar));

        // 127 文字では、989 個は鍵を作って確かめ (でたらめな暗号文なので合わない)、990 個は鍵を作る前に断る
        var check = Check(atLimit, longest);
        Assert.Equal(PasswordCheck.Wrong, check.Outcome);
        var refused = Check(over, longest);
        Assert.Equal(PasswordCheck.Unreadable, refused.Outcome);
        Assert.Equal(reason, refused.Reason);

        // 短いパスワードなら 990 個でも断らない
        Assert.Equal(PasswordCheck.Wrong, Check(over, Rar4Password).Outcome);

        // 展開も、鍵を作る前に同じ理由で止まる
        Assert.Throws<ArchiveTooLargeException>(
            () => RarAccess.Open(over, NameReading.Default, longest, CancellationToken.None));
    }

    [Fact]
    public void パスワードを渡さなければ回数の合計を確かめない()
    {
        // 一覧を読むだけなら鍵を作らないので、項目の多い書庫も開ける
        var archive = ManyRar4(20_165);

        var contents = Open(archive);

        Assert.True(contents.RequiresPassword);
        Assert.Equal(20_165, contents.FileCount);
    }

    // ---- パスワードが残らないこと ----

    [Fact]
    public void パスワードは結果の文にも例外の文にもファイルの記録にも入らない()
    {
        var archives = new[]
        {
            Build5(Files, Crypt()),
            Build5(Files, Crypt() with { Tamper = Flip }),
            Build5(Files, Crypt() with { BadCheckSum = true }),
        };
        var texts = new List<string>();

        foreach (var archive in archives)
        {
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
        }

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

    private static RarSampleCrypt Crypt() => new(Password, FastPower) { Salt = Random(16, 7) };

    private string Build5((string Name, byte[] Data)[] files, RarSampleCrypt crypt)
    {
        var sample = new RarSample();
        foreach (var (name, data) in files)
        {
            sample.File(name, data, crypt: crypt);
        }

        return sample.Save(Path.Combine(_log.Root, $"test-{Guid.NewGuid():N}.rar"));
    }

    private string Build4((string Name, byte[] Data)[] files, string password, Action<Rar4Sample>? configure = null)
    {
        var sample = new Rar4Sample { Password = password };
        configure?.Invoke(sample);
        foreach (var (name, data) in files)
        {
            sample.File(name, data);
        }

        return sample.Save(Path.Combine(_log.Root, $"test-{Guid.NewGuid():N}.rar"));
    }

    private string ManySalts(int count)
    {
        var sample = new RarSample();
        for (var i = 0; i < count; i++)
        {
            sample.File($"f{i}.bin", [(byte)i], crypt: new RarSampleCrypt(Password, RarHeader.MaxKeyPower)
            {
                SkipKeyDerivation = true,
            });
        }

        return sample.Save(Path.Combine(_log.Root, $"salts-{count}.rar"));
    }

    private string ManyRar4(int count)
    {
        var path = Path.Combine(_log.Root, $"rar4-{count}.rar");
        if (File.Exists(path))
        {
            return path;
        }

        var sample = new Rar4Sample { Password = Rar4Password, SkipKeyDerivation = true };
        for (var i = 0; i < count; i++)
        {
            sample.File($"f{i}.bin", [(byte)i]);
        }

        return sample.Save(path);
    }

    private static byte[] Flip(byte[] packed)
    {
        for (var i = 0; i < Math.Min(64, packed.Length); i++)
        {
            packed[i] ^= 0x5A;
        }

        return packed;
    }

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Samples", "Rar", name);

    private static ArchiveContents Open(string archive)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);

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

    private void AssertUserData()
    {
        foreach (var (name, _) in Files)
        {
            Assert.Equal("USER DATA", File.ReadAllText(Path.Combine(Output, name)));
        }

        Assert.Empty(Directory.EnumerateFiles(Output, "~*.tmp", SearchOption.AllDirectories));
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
