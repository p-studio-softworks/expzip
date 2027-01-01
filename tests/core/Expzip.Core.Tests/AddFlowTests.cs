using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 開いている書庫へ追加する流れ (<see cref="AddFlow"/>)。下見で探す重なり、重なりの答え、
/// 暗号化の有無による書き方、失敗の文。画面を偽物にし、書庫と追加するファイルは本物で確かめる。
/// </summary>
public sealed class AddFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipAddFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 下見 (PathsIn、FindConflicts) ----

    [Fact]
    public void 書庫にあるファイルとフォルダーのパスを集める()
    {
        var paths = AddFlow.PathsIn(Tree("top.txt", "docs/a.txt", "docs/sub/b.txt"));

        Assert.Equal(["docs", "docs/a.txt", "docs/sub", "docs/sub/b.txt", "top.txt"], paths.Order(StringComparer.Ordinal));
        Assert.Contains("DOCS/A.TXT", paths);
    }

    [Fact]
    public void 追加先のフォルダーにある同じ名前だけを返す()
    {
        var existing = AddFlow.PathsIn(Tree("a.txt", "docs/b.txt"));
        string[] sources = [Source("A.TXT", "a"), Source("b.txt", "b")];

        Assert.Equal(["A.TXT"], AddFlow.FindConflicts(existing, sources, "", CancellationToken.None));
        Assert.Equal(["docs/b.txt"], AddFlow.FindConflicts(existing, sources, "docs", CancellationToken.None));
        Assert.Empty(AddFlow.FindConflicts(existing, sources, "other", CancellationToken.None));
    }

    [Fact]
    public void フォルダーは中のファイルの重なりを返す()
    {
        Source(@"docs\a.txt", "a");
        Source(@"docs\new.txt", "new");
        var existing = AddFlow.PathsIn(Tree("docs/a.txt", "docs/keep.txt"));

        Assert.Equal(
            ["docs/a.txt"],
            AddFlow.FindConflicts(existing, [Path.Combine(_work.FullName, "docs")], "", CancellationToken.None));
    }

    [Fact]
    public void 空のフォルダーは末尾の区切りを除いて比べる()
    {
        var empty = _work.CreateSubdirectory("empty").FullName;

        Assert.Equal(
            ["empty/"], AddFlow.FindConflicts(AddFlow.PathsIn(Tree("empty/a.txt")), [empty], "", CancellationToken.None));
    }

    [Fact]
    public void 下見は中止できる()
        => Assert.Throws<OperationCanceledException>(() => AddFlow.FindConflicts(
            AddFlow.PathsIn(Tree("a.txt")), [Source("a.txt", "a")], "", new CancellationToken(canceled: true)));

    // ---- 重なりの答え (Decide) ----

    [Fact]
    public void 重なりが無ければ尋ねずに進める()
    {
        var (flow, prompts, _) = Make();

        Assert.Equal(new AddDecision(Proceed: true, ReplaceExisting: true), flow.Decide([]));
        Assert.Empty(prompts.Asked);
    }

    [Theory]
    [InlineData(PromptAnswer.Yes, true, true)]
    [InlineData(PromptAnswer.No, true, false)] // 書庫にあるものを残して、ほかを追加する
    [InlineData(PromptAnswer.Cancel, false, false)]
    public void はいは置き換えいいえは残しキャンセルは追加しない(object answer, bool proceed, bool replace)
    {
        var (flow, prompts, _) = Make((PromptAnswer)answer);

        Assert.Equal(new AddDecision(proceed, replace), flow.Decide(["a.txt"]));
        Assert.Equal(
            (Strings.ConfirmReplace(1, "  a.txt", ""), PromptButtons.YesNoCancel, PromptIcon.Question, PromptAnswer.None),
            Assert.Single(prompts.Asked));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void 重なりは五個まで挙げ残りは数で言う(int count)
    {
        var (flow, prompts, _) = Make(PromptAnswer.Cancel);
        var names = Enumerable.Range(1, count).Select(static i => $"f{i}.txt").ToList();

        flow.Decide(names);

        var preview = string.Join(Environment.NewLine, names.Take(5).Select(static n => "  " + n));
        Assert.Equal(
            Strings.ConfirmReplace(count, preview, count > 5 ? Strings.More(1) : ""), Assert.Single(prompts.Asked).Message);
    }

    // ---- 書き方 (Write) ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void パスワードの要らない書庫では答えのとおりに置き換えるか残す(bool replace)
    {
        var zip = Zip("plain.zip");

        var result = Write(zip, replace, null);

        Assert.Equal((1, replace ? 1 : 0, replace ? 0 : 1), (result.Added, result.Replaced, result.Skipped));
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(["docs/a.txt", "docs/b.txt"], archive.Entries.Select(static e => e.FullName).Order());
        using var reader = new StreamReader(archive.GetEntry("docs/a.txt")!.Open());
        Assert.Equal(replace ? "new" : "old", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void パスワード付きの書庫では足すものも同じパスワードで暗号化する(bool replace)
    {
        var zip = Zip("locked.zip");
        Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));

        var result = Write(zip, replace, Password);

        Assert.Equal((1, replace ? 1 : 0, replace ? 0 : 1), (result.Added, result.Replaced, result.Skipped));
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = Password };
        Assert.All(["docs/a.txt", "docs/b.txt"], name => Assert.True(archive.GetEntry(name).IsCrypted));
        using var reader = new StreamReader(archive.GetInputStream(archive.GetEntry("docs/a.txt")));
        Assert.Equal(replace ? "new" : "old", reader.ReadToEnd());
    }

    // ---- 失敗の文 (LookFailed、Failed) ----

    [Fact]
    public void 下見の失敗も書き換えの失敗と同じ文で知らせる()
    {
        var ex = new UnauthorizedAccessException("denied");

        Assert.Equal(Strings.AddFailed(Strings.Reason(ex)), AddFlow.LookFailed(ex));
    }

    [Fact]
    public void 失敗したら理由を知らせパスワードで読めなかったときだけ忘れる()
    {
        var (flow, _, memory) = Make();
        memory.Remember(Archive, Password);

        var disk = new IOException("disk");
        Assert.Equal(Strings.AddFailed(Strings.Reason(disk)), flow.Failed(Archive, disk));
        Assert.Equal(Password, memory.Get(Archive));

        var unread = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);
        Assert.Equal(Strings.AddFailed(Strings.Reason(unread)), flow.Failed(Archive, unread));
        Assert.False(memory.TryGet(Archive, out _));
    }

    // ---- 組み立て ----

    private static (AddFlow Flow, FakePrompts Prompts, PasswordMemory Passwords) Make(params PromptAnswer[] answers)
    {
        var passwords = new PasswordMemory();
        var prompts = new FakePrompts(answers);
        return (new AddFlow(passwords, prompts), prompts, passwords);
    }

    /// <summary>見本の書庫の docs へ、書庫にもある a.txt と、無い b.txt を追加する。</summary>
    private AddResult Write(string zip, bool replace, string? password)
        => AddFlow.Write(
            zip, [Source("a.txt", "new"), Source("b.txt", "b")], "docs", replace, password, null, CancellationToken.None);

    private string Source(string name, string content)
    {
        var path = Path.Combine(_work.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static ArchiveFolder Tree(params string[] files)
    {
        var builder = new ArchiveTreeBuilder(Archive);
        foreach (var file in files)
        {
            builder.AddFile(file, 1, 1, compressedLengthKnown: true, default);
        }

        return builder.Build(Archive, ArchiveFormat.Zip).Root;
    }

    /// <summary>docs/a.txt だけが入った書庫を作る。</summary>
    private string Zip(string name)
    {
        var path = Path.Combine(_work.FullName, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("docs/a.txt").Open());
        writer.Write("old");
        return path;
    }

    /// <summary>決めた順に答える画面。尋ねられたことを控える。</summary>
    private sealed class FakePrompts(params PromptAnswer[] answers) : IUserPrompts
    {
        private readonly Queue<PromptAnswer> _answers = new(answers);

        public List<(string Message, PromptButtons Buttons, PromptIcon Icon, PromptAnswer Default)> Asked { get; } = [];

        public PromptAnswer Ask(string message, PromptButtons buttons, PromptIcon icon, PromptAnswer defaultAnswer)
        {
            Asked.Add((message, buttons, icon, defaultAnswer));
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public string? ChooseFolder(string title) => throw new InvalidOperationException("フォルダーは選ばない");
    }
}
