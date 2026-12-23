using Expzip.Archives;
using Expzip.Flows;

namespace Expzip.Tests;

/// <summary>
/// パスワードの流れ (<see cref="PasswordFlow"/>)。何を尋ね、いつ覚え、いつ忘れ、いつ断るか。
/// 画面と書庫の確かめを偽物にして、書庫のファイルを使わずに確かめる。
/// </summary>
public sealed class PasswordFlowTests
{
    private const string Archive = @"C:\Archives\secret.zip";
    private const string Right = "Kagi-2026";
    private const string Wrong = "kagi-2025";

    // ---- 取り出しや書き込みの前に用意する (Ensure) ----

    [Fact]
    public void 尋ねて合えば使い覚える()
    {
        var (flow, prompts, checks) = Make([Right]);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        var question = Assert.Single(prompts.Questions);
        Assert.Equal(new PasswordQuestion(Archive, Retry: false, MaybeDamaged: false, MaxLength: null), question);
        Assert.Equal(new[] { Right }, checks.Checked);
        Assert.Equal(Right, flow.Memory.Get(Archive));
    }

    [Fact]
    public void 違えば違うと言って尋ね直す()
    {
        var (flow, prompts, _) = Make([Wrong, Right]);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Equal(new[] { false, true }, prompts.Questions.Select(static q => q.Retry));
        Assert.All(prompts.Questions, static q => Assert.False(q.MaybeDamaged));
        Assert.Equal(Right, flow.Memory.Get(Archive));
    }

    [Fact]
    public void 壊れとパスワードの間違いを見分けられなければ尋ね直すときに壊れている見込みも言う()
    {
        // 7z は長さを限る (#365)
        var (flow, prompts, checks) = Make([Wrong, Right]);
        checks.WrongResult = new PasswordCheckResult(PasswordCheck.Wrong, MaybeDamaged: true);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.SevenZip, NameReading.Default));

        Assert.Equal(
            new[]
            {
                new PasswordQuestion(Archive, Retry: false, MaybeDamaged: false, MaxLength: ArchivePasswords.MaxLength),
                new PasswordQuestion(Archive, Retry: true, MaybeDamaged: true, MaxLength: ArchivePasswords.MaxLength),
            },
            prompts.Questions);
    }

    [Fact]
    public void RAR4で扱えないパスワードなら尋ね直すときに対応していないと言う()
    {
        var (flow, prompts, checks) = Make([Wrong, Right]);
        checks.WrongResult = new PasswordCheckResult(PasswordCheck.Wrong, Rar4UnsupportedPassword: true);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Rar, NameReading.Default));

        Assert.Equal(new[] { false, true }, prompts.Questions.Select(static q => q.Rar4Unsupported));
    }

    [Fact]
    public void 取り消したら使わず覚えない()
    {
        var (flow, prompts, checks) = Make([null]);

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Single(prompts.Questions);
        Assert.Empty(checks.Checked);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 違ったあとに取り消しても覚えない()
    {
        var (flow, prompts, _) = Make([Wrong, null]);

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Equal(2, prompts.Questions.Count);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 確かめられなければ使うが覚えない()
    {
        var (flow, _, checks) = Make([Right]);
        checks.RightResult = new PasswordCheckResult(PasswordCheck.Unverified);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 書庫を読めなければ理由を知らせて使わない()
    {
        var (flow, prompts, checks) = Make([Right]);
        checks.RightResult = new PasswordCheckResult(PasswordCheck.Unreadable, Reason: "使用中");

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Equal(new string?[] { "使用中" }, prompts.Unreadable);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 覚えていて合えば尋ねない()
    {
        var (flow, prompts, checks) = Make([]);
        flow.Memory.Remember(Archive, Right);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Empty(prompts.Questions);
        Assert.Equal(new[] { Right }, checks.Checked);
    }

    [Fact]
    public void 覚えていて確かめられなくても尋ねずに使う()
    {
        var (flow, prompts, checks) = Make([]);
        checks.RightResult = new PasswordCheckResult(PasswordCheck.Unverified);
        flow.Memory.Remember(Archive, Right);

        Assert.Equal(Right, flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Empty(prompts.Questions);
        Assert.Equal(Right, flow.Memory.Get(Archive));
    }

    [Fact]
    public void 覚えていたものが合わなければ忘れて違うとは言わずに尋ねる()
    {
        // 打ったのは今ではないので、「違います」とは言わない (#438)
        var (flow, prompts, _) = Make([null]);
        flow.Memory.Remember(Archive, Wrong);

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        var question = Assert.Single(prompts.Questions);
        Assert.False(question.Retry);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 覚えていたもので読めなければ理由を知らせて忘れない()
    {
        var (flow, prompts, checks) = Make([]);
        checks.RightResult = new PasswordCheckResult(PasswordCheck.Unreadable, Reason: "使用中");
        flow.Memory.Remember(Archive, Right);

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default));

        Assert.Empty(prompts.Questions);
        Assert.Equal(new string?[] { "使用中" }, prompts.Unreadable);
        Assert.Equal(Right, flow.Memory.Get(Archive));
    }

    [Fact]
    public void 尋ねても読めない書庫は尋ねずに理由を知らせる()
    {
        var (flow, prompts, checks) = Make([Right]);
        checks.Refusal = "繰り返しが多すぎる";

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.SevenZip, NameReading.Default));

        Assert.Empty(prompts.Questions);
        Assert.Equal(new[] { "繰り返しが多すぎる" }, prompts.Refused);
    }

    [Fact]
    public void 覚えていたものが合わなくても尋ねても読めない書庫なら尋ねない()
    {
        var (flow, prompts, checks) = Make([Right]);
        checks.Refusal = "繰り返しが多すぎる";
        flow.Memory.Remember(Archive, Wrong);

        Assert.Null(flow.Ensure(Archive, ArchiveFormat.SevenZip, NameReading.Default));

        Assert.Empty(prompts.Questions);
        Assert.Equal(new[] { "繰り返しが多すぎる" }, prompts.Refused);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 読む項目の範囲で確かめる()
    {
        var (flow, _, checks) = Make([Right]);
        var scope = new EntrySelection(["a.txt"]);

        flow.Ensure(Archive, ArchiveFormat.Zip, NameReading.Default, scope);

        Assert.Same(scope, checks.LastScope);
    }

    // ---- 開いている書庫で引く (TryGet) ----

    [Fact]
    public void 開いていない書庫では引かない()
    {
        var (flow, prompts, _) = Make([Right]);
        flow.Memory.Remember(Archive, Right);

        Assert.False(flow.TryGet(Archive, null, null, out var password));

        Assert.Null(password);
        Assert.Empty(prompts.Questions);
    }

    [Fact]
    public void パスワードの要らない書庫では尋ねない()
    {
        var (flow, prompts, _) = Make([Right]);

        Assert.True(flow.TryGet(Archive, Target(ArchiveFormat.Zip, requiresPassword: false), null, out var password));

        Assert.Null(password);
        Assert.Empty(prompts.Questions);
    }

    [Fact]
    public void 暗号化された項目がまだ無い書庫では決めたパスワードを確かめずに使う()
    {
        // 「新規作成」で決めたもの
        var (flow, prompts, checks) = Make([]);
        flow.Memory.Remember(Archive, Right);

        Assert.True(flow.TryGet(Archive, Target(ArchiveFormat.Zip, requiresPassword: false), null, out var password));

        Assert.Equal(Right, password);
        Assert.Empty(prompts.Questions);
        Assert.Empty(checks.Checked);
    }

    [Fact]
    public void パスワードを扱えない形式では尋ねない()
    {
        var (flow, prompts, _) = Make([Right]);

        Assert.True(flow.TryGet(Archive, Target(ArchiveFormat.Tar, requiresPassword: true), null, out var password));

        Assert.Null(password);
        Assert.Empty(prompts.Questions);
    }

    [Fact]
    public void パスワードの要る書庫では用意する()
    {
        var (flow, prompts, _) = Make([Right]);

        Assert.True(flow.TryGet(Archive, Target(ArchiveFormat.SevenZip, requiresPassword: true), null, out var password));

        Assert.Equal(Right, password);
        Assert.Equal(ArchivePasswords.MaxLength, Assert.Single(prompts.Questions).MaxLength);
    }

    [Fact]
    public void 取り消したら引けない()
    {
        var (flow, _, _) = Make([null]);

        Assert.False(flow.TryGet(Archive, Target(ArchiveFormat.Zip, requiresPassword: true), null, out var password));

        Assert.Null(password);
    }

    // ---- 名前まで暗号化した書庫を開く (BeginOpen、#539) ----

    [Fact]
    public async Task 名前を暗号化していない書庫は尋ねずに開く()
    {
        var (flow, prompts, _) = Make([Right]);
        var reader = new FakeReader(passwordFormat: null);

        var opened = await Open(flow, reader.Read);

        Assert.Equal("中身", opened.Value);
        Assert.Null(opened.Password);
        Assert.False(opened.Cancelled);
        Assert.Empty(prompts.Questions);
        Assert.Equal(new string?[] { null }, reader.Attempts);
    }

    [Fact]
    public async Task 名前まで暗号化した書庫は尋ねて開くが覚えるのは呼ぶ側()
    {
        var (flow, prompts, _) = Make([Right]);
        var reader = new FakeReader(ArchiveFormat.SevenZip);

        var opened = await Open(flow, reader.Read);

        Assert.Equal("中身", opened.Value);
        Assert.Equal(Right, opened.Password);
        Assert.Equal(new string?[] { null, Right }, reader.Attempts);
        Assert.Equal(
            new PasswordQuestion(Archive, Retry: false, MaybeDamaged: false, MaxLength: ArchivePasswords.MaxLength),
            Assert.Single(prompts.Questions));

        // 画面に出すと決めたあとで、呼ぶ側が覚える
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public async Task 開くときに違えば違うと言って尋ね直す()
    {
        var (flow, prompts, _) = Make([Wrong, Right]);
        var reader = new FakeReader(ArchiveFormat.Rar);

        var opened = await Open(flow, reader.Read);

        Assert.Equal(Right, opened.Password);
        Assert.Equal(new string?[] { null, Wrong, Right }, reader.Attempts);
        Assert.Equal(new[] { false, true }, prompts.Questions.Select(static q => q.Retry));
        Assert.All(prompts.Questions, static q => Assert.False(q.MaybeDamaged));
    }

    [Fact]
    public async Task 開くときに壊れとパスワードの間違いを見分けられなければ壊れている見込みも言う()
    {
        var (flow, prompts, _) = Make([Wrong, Right]);
        var reader = new FakeReader(ArchiveFormat.SevenZip) { WrongMaybeDamaged = true };

        await Open(flow, reader.Read);

        Assert.Equal(new[] { false, true }, prompts.Questions.Select(static q => q.MaybeDamaged));
    }

    [Fact]
    public async Task 開くときに取り消したら開かない()
    {
        var (flow, _, _) = Make([Wrong, null]);
        var reader = new FakeReader(ArchiveFormat.SevenZip);

        var opened = await Open(flow, reader.Read);

        Assert.True(opened.Cancelled);
        Assert.Null(opened.Value);
        Assert.Null(opened.Password);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public async Task 覚えていれば尋ねずにそれで開く()
    {
        // 外で書き換えられたときの読み直しなど
        var (flow, prompts, _) = Make([]);
        flow.Memory.Remember(Archive, Right);
        var reader = new FakeReader(ArchiveFormat.SevenZip);

        var opened = await Open(flow, reader.Read);

        Assert.Equal(Right, opened.Password);
        Assert.Equal(new string?[] { null, Right }, reader.Attempts);
        Assert.Empty(prompts.Questions);
    }

    [Fact]
    public async Task 開くときに覚えていたものが合わなければ忘れて違うとは言わずに尋ねる()
    {
        var (flow, prompts, _) = Make([Right]);
        flow.Memory.Remember(Archive, Wrong);
        var reader = new FakeReader(ArchiveFormat.SevenZip);

        var opened = await Open(flow, reader.Read);

        Assert.Equal(Right, opened.Password);
        Assert.Equal(new string?[] { null, Wrong, Right }, reader.Attempts);
        Assert.False(Assert.Single(prompts.Questions).Retry);
        Assert.False(flow.Memory.TryGet(Archive, out _));
    }

    [Fact]
    public async Task 開くときに覚えていたものが合わず次も違えば違うと言う()
    {
        var (flow, prompts, _) = Make([Wrong, Right]);
        flow.Memory.Remember(Archive, Wrong);
        var reader = new FakeReader(ArchiveFormat.SevenZip);

        await Open(flow, reader.Read);

        Assert.Equal(new[] { false, true }, prompts.Questions.Select(static q => q.Retry));
    }

    [Fact]
    public async Task 尋ねても開けない名前まで暗号化した書庫は例外のまま返す()
    {
        // RAR4 など、形式が添えられていないもの
        var (flow, prompts, _) = Make([Right]);

        await Assert.ThrowsAsync<EncryptedHeaderException>(() => Open(
            flow, _ => throw new EncryptedHeaderException(new IOException("見出し"), passwordFormat: null, isRar4: true)));

        Assert.Empty(prompts.Questions);
    }

    [Fact]
    public async Task パスワードと関係のない失敗は例外のまま返す()
    {
        var (flow, prompts, _) = Make([Right]);
        var reader = new FakeReader(ArchiveFormat.SevenZip) { FailWith = new InvalidDataException("壊れている") };

        await Assert.ThrowsAsync<InvalidDataException>(() => Open(flow, reader.Read));

        Assert.Single(prompts.Questions);
    }

    [Fact]
    public void パスワードを渡したあとの見出しの断りは受けない()
    {
        var (flow, _, _) = Make([Right]);
        var opening = flow.BeginOpen(Archive);
        var header = new EncryptedHeaderException(new IOException("見出し"), ArchiveFormat.SevenZip);

        Assert.True(opening.Handles(header));
        Assert.True(opening.Next(header));

        Assert.Equal(Right, opening.Password);
        Assert.False(opening.Handles(header));
        Assert.True(opening.Handles(new WrongPasswordException(new IOException("違う"))));
    }

    [Fact]
    public void パスワードを渡す前の違うという失敗は受けない()
    {
        var (flow, _, _) = Make([]);
        var opening = flow.BeginOpen(Archive);

        Assert.False(opening.Handles(new WrongPasswordException(new IOException("違う"))));
        Assert.False(opening.Handles(new IOException("使用中")));
    }

    // ---- 覚える仕組み (PasswordMemory) ----

    [Fact]
    public void 書庫のパスは大文字と小文字を区別しない()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Right);

        Assert.Equal(Right, memory.Get(Archive.ToUpperInvariant()));

        memory.Forget(Archive.ToLowerInvariant());
        Assert.Null(memory.Get(Archive));
    }

    [Fact]
    public void パスワードを外したら忘れる()
    {
        var memory = new PasswordMemory();
        memory.Replace(Archive, Right);
        Assert.Equal(Right, memory.Get(Archive));

        memory.Replace(Archive, null);
        Assert.False(memory.TryGet(Archive, out _));
    }

    [Fact]
    public void パスワードが違う項目があったときだけ忘れる()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Right);

        memory.ForgetIf(false, Archive);
        Assert.Equal(Right, memory.Get(Archive));

        memory.ForgetIf(true, Archive);
        Assert.Null(memory.Get(Archive));
    }

    [Theory]
    [InlineData(nameof(RewriteReadFailure.Password), true, true)]
    [InlineData(nameof(RewriteReadFailure.Damaged), true, true)]
    [InlineData(nameof(RewriteReadFailure.Damaged), false, false)]
    [InlineData(nameof(RewriteReadFailure.Unsupported), true, false)]
    public void 書き換えで読めずに止まったときはパスワードのせいかもしれないときだけ忘れる(
        string failure, bool encrypted, bool forgets)
    {
        var kind = Enum.Parse<RewriteReadFailure>(failure);
        var memory = new PasswordMemory();
        memory.Remember(Archive, Right);

        memory.ForgetAfterRewrite(new RewriteReadException("a.txt", kind, new IOException(), encrypted), Archive);

        Assert.Equal(forgets, memory.Get(Archive) is null);
    }

    [Fact]
    public void 書き換えと関係のない失敗では忘れない()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Right);

        memory.ForgetAfterRewrite(new IOException("使用中"), Archive);

        Assert.Equal(Right, memory.Get(Archive));
    }

    [Fact]
    public void 文にパスワードを出さない()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Right);

        Assert.DoesNotContain(Right, memory.ToString(), StringComparison.Ordinal);
    }

    // ---- 偽物 ----

    /// <summary>画面と同じ形で開く。読むのを待ち、失敗したら流れに次を尋ねる。</summary>
    private static async Task<Opened> Open(PasswordFlow flow, Func<string?, Task<string>> read)
    {
        var opening = flow.BeginOpen(Archive);
        while (true)
        {
            Exception failed;
            try
            {
                var value = await read(opening.Password);
                return new Opened(value, opening.Password, Cancelled: false);
            }
            catch (Exception ex) when (opening.Handles(ex))
            {
                failed = ex;
            }

            if (!opening.Next(failed))
            {
                return new Opened(null, opening.Password, Cancelled: true);
            }
        }
    }

    private sealed record Opened(string? Value, string? Password, bool Cancelled);

    private static (PasswordFlow Flow, FakePrompts Prompts, FakeChecks Checks) Make(string?[] answers)
    {
        var prompts = new FakePrompts(answers);
        var checks = new FakeChecks();
        return (new PasswordFlow(new PasswordMemory(), prompts, checks), prompts, checks);
    }

    private static PasswordTarget Target(ArchiveFormat format, bool requiresPassword)
        => new(format, NameReading.Default, requiresPassword);

    /// <summary>決めた順に答える画面。尋ねられたことと知らせたことを控える。</summary>
    private sealed class FakePrompts(string?[] answers) : IPasswordPrompts
    {
        private readonly Queue<string?> _answers = new(answers);

        public List<PasswordQuestion> Questions { get; } = [];

        public List<string> Refused { get; } = [];

        public List<string?> Unreadable { get; } = [];

        public string? AskPassword(PasswordQuestion question)
        {
            Questions.Add(question);
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public void ShowRefused(string refusal) => Refused.Add(refusal);

        public void ShowUnreadable(string? reason) => Unreadable.Add(reason);
    }

    /// <summary><see cref="Right"/> だけが合う確かめ。</summary>
    private sealed class FakeChecks : IPasswordChecks
    {
        public PasswordCheckResult RightResult { get; set; } = new(PasswordCheck.Correct);

        public PasswordCheckResult WrongResult { get; set; } = new(PasswordCheck.Wrong);

        public string? Refusal { get; set; }

        public List<string> Checked { get; } = [];

        public EntrySelection? LastScope { get; private set; }

        public string? RefusalBeforeAsking(string archivePath, ArchiveFormat format) => Refusal;

        public PasswordCheckResult Check(
            string archivePath, ArchiveFormat format, string password, NameReading names, EntrySelection? scope)
        {
            Checked.Add(password);
            LastScope = scope;
            return password == Right ? RightResult : WrongResult;
        }
    }

    /// <summary>
    /// 書庫を読む処理の偽物。<paramref name="passwordFormat"/> があれば名前まで暗号化した書庫として振る舞い、
    /// パスワードが無ければ形式を添えて断り、<see cref="Right"/> でだけ開く。
    /// </summary>
    private sealed class FakeReader(ArchiveFormat? passwordFormat)
    {
        public List<string?> Attempts { get; } = [];

        public bool WrongMaybeDamaged { get; init; }

        public Exception? FailWith { get; init; }

        public async Task<string> Read(string? password)
        {
            Attempts.Add(password);

            // 画面では別のスレッドで読む。await を挟んでも流れが変わらないことを確かめる
            await Task.Yield();

            if (passwordFormat is not { } format)
            {
                return "中身";
            }

            if (password is null)
            {
                throw new EncryptedHeaderException(new IOException("見出し"), format);
            }

            if (FailWith is not null)
            {
                throw FailWith;
            }

            if (password != Right)
            {
                throw WrongMaybeDamaged
                    ? new WrongPasswordOrDamagedException(new IOException("違う"))
                    : new WrongPasswordException(new IOException("違う"));
            }

            return "中身";
        }
    }
}
