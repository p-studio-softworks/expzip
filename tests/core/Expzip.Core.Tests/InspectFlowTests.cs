using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 検査の流れ (<see cref="InspectFlow"/>)。始める前にパスワードを用意するか、いつ忘れるか、結果をどう知らせるか。
/// パスワードを尋ねる画面と確かめを偽物にして確かめる。
/// </summary>
public sealed class InspectFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string Right = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipInspectFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 始める前 (Begin) ----

    [Fact]
    public void パスワード付きの書庫では先に尋ねて使う()
    {
        var (flow, prompts) = Make([Right]);

        var start = flow.Begin(Target(requiresPassword: true));

        Assert.True(start.Proceed);
        Assert.Equal(Right, start.Password);
        Assert.Equal(1, prompts.Asked);
    }

    [Fact]
    public void パスワードを取り消してもパスワードなしで検査を続ける()
    {
        // 名前や索引で分かることはパスワードなしでも調べられる (#56)
        var (flow, _) = Make([null]);

        var start = flow.Begin(Target(requiresPassword: true));

        Assert.True(start.Proceed);
        Assert.Null(start.Password);
    }

    [Fact]
    public void 名前まで暗号化した書庫でパスワードを取り消したら検査しない()
    {
        var (flow, _) = Make([null]);

        var start = flow.Begin(Target(requiresPassword: true, headerEncrypted: true));

        Assert.False(start.Proceed);
    }

    [Fact]
    public void 名前まで暗号化した書庫でもパスワードがあれば検査する()
    {
        var (flow, _) = Make([Right]);

        var start = flow.Begin(Target(requiresPassword: true, headerEncrypted: true));

        Assert.True(start.Proceed);
        Assert.Equal(Right, start.Password);
    }

    [Fact]
    public void パスワードの要らない書庫では尋ねず覚えているものを使う()
    {
        // 「新規作成」で決めたもの
        var (flow, prompts) = Make([]);
        flow.Passwords.Memory.Remember(Archive, Right);

        var start = flow.Begin(Target(requiresPassword: false));

        Assert.True(start.Proceed);
        Assert.Equal(Right, start.Password);
        Assert.Equal(0, prompts.Asked);
    }

    [Fact]
    public void パスワードを扱えない形式では尋ねない()
    {
        var (flow, prompts) = Make([]);

        var start = flow.Begin(Target(requiresPassword: true, format: ArchiveFormat.Tar));

        Assert.True(start.Proceed);
        Assert.Null(start.Password);
        Assert.Equal(0, prompts.Asked);
    }

    [Fact]
    public void パスワードは確かめ方を選ぶ形式で確かめる()
    {
        var (flow, prompts) = Make([Right]);

        flow.Begin(Target(requiresPassword: true) with { CheckFormat = ArchiveFormat.SevenZip });

        Assert.Equal(ArchivePasswords.MaxLength, prompts.LastMaxLength);
    }

    // ---- 終えたら (Inspected) ----

    [Fact]
    public void パスワードが違う項目があれば忘れる()
    {
        var (flow, _) = Make([]);
        flow.Passwords.Memory.Remember(Archive, Right);

        flow.Flow.Inspected(Archive, Report(mismatch: true));

        Assert.Null(flow.Passwords.Memory.Get(Archive));
    }

    [Fact]
    public void パスワードが違う項目が無ければ忘れない()
    {
        var (flow, _) = Make([]);
        flow.Passwords.Memory.Remember(Archive, Right);

        flow.Flow.Inspected(Archive, Report());

        Assert.Equal(Right, flow.Passwords.Memory.Get(Archive));
    }

    // ---- 知らせ方 (Conclude) ----

    [Fact]
    public void 中断したら途中までの結果は出さず中断したことだけを知らせる()
    {
        var outcome = InspectFlow.Conclude(
            Report(cancelled: true, findings: [new InspectionFinding(InspectionIssue.Truncated, "a.txt")]), Archive, nested: false);

        Assert.Equal(Strings.InspectCancelledStatus, outcome.Status);
        Assert.Equal(Strings.InspectCancelledMessage, outcome.CancelledMessage);
        Assert.False(outcome.OfferSalvage);
    }

    [Fact]
    public void 問題が無ければそう知らせる()
    {
        var outcome = InspectFlow.Conclude(Report(), Archive, nested: false);

        Assert.Equal(Strings.InspectClean, outcome.Status);
        Assert.Null(outcome.CancelledMessage);
        Assert.False(outcome.OfferSalvage);
    }

    [Fact]
    public void 見つかった数を知らせる()
    {
        var outcome = InspectFlow.Conclude(
            Report(new InspectionFinding(InspectionIssue.CrcMismatch, "a.txt"), new InspectionFinding(InspectionIssue.EscapingPath, "b.txt")),
            Archive,
            nested: false);

        Assert.Equal(Strings.InspectFound(2), outcome.Status);
    }

    [Fact]
    public void 末尾が欠けたZIPなら書き直しを提案する()
    {
        var path = MakeTruncatedZip();

        var outcome = InspectFlow.Conclude(Report(new InspectionFinding(InspectionIssue.Truncated, "a.txt")), path, nested: false);

        Assert.True(outcome.OfferSalvage);
    }

    [Fact]
    public void 書庫の中の書庫では書き直しを提案しない()
    {
        var path = MakeTruncatedZip();

        var outcome = InspectFlow.Conclude(Report(new InspectionFinding(InspectionIssue.Truncated, "a.txt")), path, nested: true);

        Assert.False(outcome.OfferSalvage);
    }

    [Fact]
    public void 切れているという事柄が無ければ書き直しを提案しない()
    {
        var path = MakeTruncatedZip();

        var outcome = InspectFlow.Conclude(Report(new InspectionFinding(InspectionIssue.CrcMismatch, "a.txt")), path, nested: false);

        Assert.False(outcome.OfferSalvage);
    }

    // ---- テスト用のツール ----

    private static (Pair Flow, FakePasswordPrompts Prompts) Make(string?[] answers)
    {
        var prompts = new FakePasswordPrompts(answers);
        var passwords = new PasswordFlow(new PasswordMemory(), prompts, new FakeChecks());
        return (new Pair(new InspectFlow(passwords), passwords), prompts);
    }

    private static InspectTarget Target(
        bool requiresPassword, bool headerEncrypted = false, ArchiveFormat format = ArchiveFormat.Zip)
        => new(Archive, format, requiresPassword, headerEncrypted, ArchiveFormat.Zip, NameReading.Default);

    private static InspectionReport Report(params InspectionFinding[] findings) => Report(false, false, findings);

    private static InspectionReport Report(bool cancelled = false, bool mismatch = false, params InspectionFinding[] findings)
        => new() { ArchivePath = Archive, Findings = findings, Cancelled = cancelled, PasswordMismatch = mismatch };

    /// <summary>a.txt と b.txt の ZIP を作り、後ろ半分 (一覧を含む) を切り落とす。</summary>
    private string MakeTruncatedZip()
    {
        var path = Path.Combine(_work.FullName, "cut.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "a.txt", "b.txt" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.NoCompression).Open());
                writer.Write(new string('x', 1000));
            }
        }

        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
        return path;
    }

    private sealed record Pair(InspectFlow Flow, PasswordFlow Passwords)
    {
        public InspectStart Begin(InspectTarget target) => Flow.Begin(target);
    }

    /// <summary>決めた順に答える画面。</summary>
    private sealed class FakePasswordPrompts(string?[] answers) : IPasswordPrompts
    {
        private readonly Queue<string?> _answers = new(answers);

        public int Asked { get; private set; }

        public int? LastMaxLength { get; private set; }

        public string? AskPassword(PasswordQuestion question)
        {
            Asked++;
            LastMaxLength = question.MaxLength;
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public void ShowRefused(string refusal) => Assert.Fail("断る場面ではない");

        public void ShowUnreadable(string? reason) => Assert.Fail("読めない場面ではない");
    }

    /// <summary><see cref="Right"/> だけが合う確かめ。</summary>
    private sealed class FakeChecks : IPasswordChecks
    {
        public string? RefusalBeforeAsking(string archivePath, ArchiveFormat format) => null;

        public PasswordCheckResult Check(
            string archivePath, ArchiveFormat format, string password, NameReading names, EntrySelection? scope)
            => new(password == Right ? PasswordCheck.Correct : PasswordCheck.Wrong);
    }
}
