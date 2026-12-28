using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// ドラッグで取り出す前のパスワードの流れ (<see cref="DragPasswordFlow"/>)。尋ねずに取り出せるか、
/// 受け渡しを止めたあとで何を尋ね、何を知らせるか。画面と書庫の確かめを偽物にして確かめる。
/// </summary>
public sealed class DragPasswordFlowTests
{
    private const string Archive = @"C:\Archives\secret.zip";
    private const string Right = "Kagi-2026";
    private const string Wrong = "kagi-2025";

    private static readonly EntrySelection Scope = new(["a.txt"]);

    // ---- 尋ねずに取り出せるか (Check) ----

    [Theory]
    [InlineData(nameof(ArchiveFormat.Zip), false)]
    [InlineData(nameof(ArchiveFormat.Tar), true)]
    public void パスワードの要らない書庫と扱えない形式は確かめずに取り出す(string format, bool requiresPassword)
    {
        var t = Make();

        var target = new PasswordTarget(Enum.Parse<ArchiveFormat>(format), NameReading.Default, requiresPassword);
        var check = t.Flow.Check(Archive, target, Right, Scope);

        Assert.Equal(new DragPasswordCheck(DragPasswordNext.Extract), check);
        Assert.Empty(t.Checks.Checked);
    }

    [Theory]
    [InlineData(nameof(PasswordCheck.Correct))]
    [InlineData(nameof(PasswordCheck.Unverified))]
    public void 覚えていたものが合うか確かめられなければそのまま使う(string outcome)
    {
        var t = Make();
        t.Checks.RightResult = new PasswordCheckResult(Enum.Parse<PasswordCheck>(outcome));

        var check = t.Flow.Check(Archive, Encrypted, Right, Scope);

        Assert.Equal(new DragPasswordCheck(DragPasswordNext.Extract, Password: Right), check);
        Assert.Equal(new[] { Right }, t.Checks.Checked);
        Assert.Same(Scope, t.Checks.LastScope);
    }

    [Fact]
    public void 覚えていなければ書庫を読まずに止めて尋ねる()
    {
        var t = Make();

        var check = t.Flow.Check(Archive, Encrypted, known: null, Scope);

        Assert.Equal(new DragPasswordCheck(DragPasswordNext.Ask), check);
        Assert.Empty(t.Checks.Checked);
    }

    [Fact]
    public void 合わなければ止めるが受け側が待っている間は忘れも尋ねもしない()
    {
        var t = Make();
        t.Memory.Remember(Archive, Wrong);

        var check = t.Flow.Check(Archive, Encrypted, Wrong, Scope);

        Assert.Equal(new DragPasswordCheck(DragPasswordNext.ForgetAndAsk), check);
        Assert.Equal(Wrong, t.Memory.Get(Archive));
        Assert.Empty(t.Prompts.Questions);
    }

    [Fact]
    public void 書庫を読めなければ止めるが受け側が待っている間は知らせない()
    {
        var t = Make();
        t.Checks.RightResult = new PasswordCheckResult(PasswordCheck.Unreadable, Reason: "使用中");

        var check = t.Flow.Check(Archive, Encrypted, Right, Scope);

        Assert.Equal(new DragPasswordCheck(DragPasswordNext.ShowUnreadable, Reason: "使用中"), check);
        Assert.Empty(t.Prompts.Unreadable);
    }

    // ---- 受け渡しを止めたあと (AfterStopped) ----

    [Fact]
    public void 尋ねて合えば覚えてもう一度ドラッグするよう案内する()
    {
        var t = Make(Right);

        Assert.Equal(Strings.DragPasswordConfirmed, After(t, DragPasswordNext.Ask));

        Assert.Equal(Right, t.Memory.Get(Archive));
        Assert.Same(Scope, t.Checks.LastScope);
    }

    [Fact]
    public void 尋ねて取り消したら中止したと案内する()
    {
        var t = Make([null]);

        Assert.Equal(Strings.DragCancelled, After(t, DragPasswordNext.Ask));

        Assert.Single(t.Prompts.Questions);
        Assert.False(t.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 合わなかったものは忘れて違うとは言わずに尋ねる()
    {
        var t = Make(Right);
        t.Memory.Remember(Archive, Wrong);

        Assert.Equal(Strings.DragPasswordConfirmed, After(t, DragPasswordNext.ForgetAndAsk));

        Assert.False(Assert.Single(t.Prompts.Questions).Retry);
        Assert.Equal(new[] { Right }, t.Checks.Checked);
        Assert.Equal(Right, t.Memory.Get(Archive));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void 閉じる途中か尋ねられないときも忘れるが尋ねない(bool closing, bool canAsk)
    {
        var t = Make();
        t.Memory.Remember(Archive, Wrong);

        Assert.Null(After(t, DragPasswordNext.ForgetAndAsk, closing, canAsk));

        Assert.Empty(t.Prompts.Questions);
        Assert.False(t.Memory.TryGet(Archive, out _));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void 覚えていないときも閉じる途中か尋ねられなければ尋ねない(bool closing, bool canAsk)
    {
        var t = Make();

        Assert.Null(After(t, DragPasswordNext.Ask, closing, canAsk));

        Assert.Empty(t.Prompts.Questions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 読めなかったことは尋ねられないときも知らせて忘れない(bool canAsk)
    {
        var t = Make();
        t.Memory.Remember(Archive, Right);

        Assert.Null(After(t, DragPasswordNext.ShowUnreadable, canAsk: canAsk, reason: "使用中"));

        Assert.Equal(new string?[] { "使用中" }, t.Prompts.Unreadable);
        Assert.Equal(Right, t.Memory.Get(Archive));
        Assert.Empty(t.Prompts.Questions);
    }

    [Fact]
    public void 閉じる途中なら読めなかったことを知らせない()
    {
        var t = Make();

        Assert.Null(After(t, DragPasswordNext.ShowUnreadable, closing: true, reason: "使用中"));

        Assert.Empty(t.Prompts.Unreadable);
    }

    [Fact]
    public void 尋ねる間にタブが無くなっていれば尋ねずに中止したと案内する()
    {
        var t = Make();

        Assert.Equal(
            Strings.DragCancelled,
            t.Flow.AfterStopped(
                new DragPasswordCheck(DragPasswordNext.Ask), Archive, open: null, Scope, closing: false, canAsk: true));

        Assert.Empty(t.Prompts.Questions);
    }

    [Fact]
    public void 取り出せるときは何もしない()
    {
        var t = Make();
        t.Memory.Remember(Archive, Right);

        Assert.Null(After(t, DragPasswordNext.Extract));

        Assert.Empty(t.Prompts.Questions);
        Assert.Equal(Right, t.Memory.Get(Archive));
    }

    private static PasswordTarget Encrypted => new(ArchiveFormat.Zip, NameReading.Default, RequiresPassword: true);

    private static string? After(
        Parts t, DragPasswordNext next, bool closing = false, bool canAsk = true, string? reason = null)
        => t.Flow.AfterStopped(new DragPasswordCheck(next, Reason: reason), Archive, Encrypted, Scope, closing, canAsk);

    private static Parts Make(params string?[] answers)
    {
        var memory = new PasswordMemory();
        var prompts = new FakePrompts(answers);
        var checks = new FakeChecks();
        return new Parts(new DragPasswordFlow(new PasswordFlow(memory, prompts, checks), prompts, checks), memory, prompts, checks);
    }

    private sealed record Parts(DragPasswordFlow Flow, PasswordMemory Memory, FakePrompts Prompts, FakeChecks Checks);

    /// <summary>決めた順に答える画面。尋ねられたことと知らせたことを控える。</summary>
    private sealed class FakePrompts(string?[] answers) : IPasswordPrompts
    {
        private readonly Queue<string?> _answers = new(answers);

        public List<PasswordQuestion> Questions { get; } = [];

        public List<string?> Unreadable { get; } = [];

        public string? AskPassword(PasswordQuestion question)
        {
            Questions.Add(question);
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public void ShowRefused(string refusal) => Assert.Fail("尋ねずに断った");

        public void ShowUnreadable(string? reason) => Unreadable.Add(reason);
    }

    /// <summary><see cref="Right"/> だけが合う確かめ。</summary>
    private sealed class FakeChecks : IPasswordChecks
    {
        public PasswordCheckResult RightResult { get; set; } = new(PasswordCheck.Correct);

        public List<string> Checked { get; } = [];

        public EntrySelection? LastScope { get; private set; }

        public string? RefusalBeforeAsking(string archivePath, ArchiveFormat format) => null;

        public PasswordCheckResult Check(
            string archivePath, ArchiveFormat format, string password, NameReading names, EntrySelection? scope)
        {
            Checked.Add(password);
            LastScope = scope;
            return password == Right ? RightResult : new PasswordCheckResult(PasswordCheck.Wrong);
        }
    }
}
