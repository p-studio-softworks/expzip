using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 項目を書庫から削除する流れ (<see cref="DeleteFlow"/>)。確認の文、控えが無いときの再確認、
/// 暗号化の有無による書き方、結果と失敗の文。画面を偽物にし、書庫は本物で確かめる。
/// </summary>
public sealed class DeleteFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipDeleteFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 消すものと確認の文 (Plan) ----

    [Fact]
    public void 五個なら全部を挙げ残りの数は言わない()
    {
        var plan = DeleteFlow.Plan(Files(5));

        Assert.Equal(Strings.ConfirmDelete(5, Lines("f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt"), "", ""), plan.Question);
        Assert.Equal(["f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt"], plan.Files.Order());
        Assert.Empty(plan.Folders);
    }

    [Fact]
    public void 六個なら五個まで挙げ残りは数で言い全部を消す()
    {
        var plan = DeleteFlow.Plan(Files(6));

        Assert.Equal(
            Strings.ConfirmDelete(6, Lines("f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt"), Strings.More(1), ""), plan.Question);
        Assert.Equal(6, plan.Files.Count);
    }

    [Fact]
    public void フォルダーがあれば配下のファイルを全部数えて添える()
    {
        var root = Tree("docs/a.txt", "docs/sub/b.txt", "docs/sub/deep/c.txt", "top.txt");
        var docs = root.Folders.Single();

        var plan = DeleteFlow.Plan([new DeleteItem("docs", null, docs), new DeleteItem("top.txt", root.Files.Single(), null)]);

        // 選んだ数は 2 個、消えるファイルは配下の 3 個と合わせて 4 個
        Assert.Equal(Strings.ConfirmDelete(2, Lines("docs", "top.txt"), "", Strings.DeleteFolderDetail(4)), plan.Question);
        Assert.Equal(["docs"], plan.Folders);
        Assert.Equal(["top.txt"], plan.Files);
    }

    [Fact]
    public void 空のフォルダーでもフォルダーのことを添える()
        => Assert.Equal(
            Strings.ConfirmDelete(1, Lines("empty"), "", Strings.DeleteFolderDetail(0)),
            DeleteFlow.Plan([new DeleteItem("empty", null, new ArchiveFolder { Name = "empty", FullPath = "empty" })]).Question);

    [Fact]
    public void 消すファイルは書庫に書かれている名前で大文字と小文字を分けて指す()
    {
        var plan = DeleteFlow.Plan(
        [
            new DeleteItem("a.txt", new ArchiveEntry { FullPath = "docs/a.txt", SourceName = @"docs\a.txt", Name = "a.txt" }, null),
            new DeleteItem("A.txt", new ArchiveEntry { FullPath = "docs/A.txt", SourceName = @"docs\A.txt", Name = "A.txt" }, null),
        ]);

        Assert.Equal(2, plan.Files.Count);
        Assert.Contains(@"docs\a.txt", plan.Files);
        Assert.Contains(@"docs\A.txt", plan.Files);
    }

    // ---- 尋ねること (Confirm、ConfirmWithoutUndo) ----

    [Theory]
    [InlineData(PromptAnswer.Yes, true)]
    [InlineData(PromptAnswer.No, false)]
    [InlineData(PromptAnswer.None, false)]
    public void 初めにいいえを選んだ注意で確認しはいのときだけ消す(object answer, bool expected)
    {
        var (flow, prompts, _) = Make((PromptAnswer)answer);
        var plan = DeleteFlow.Plan(Files(1));

        Assert.Equal(expected, flow.Confirm(plan));
        Assert.Equal((plan.Question, PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No), Assert.Single(prompts.Asked));
    }

    [Theory]
    [InlineData(PromptAnswer.Yes, true)]
    [InlineData(PromptAnswer.No, false)]
    [InlineData(PromptAnswer.None, false)]
    public void 控えが無ければ初めにいいえを選んだ注意でもう一度尋ねる(object answer, bool expected)
    {
        var (flow, prompts, _) = Make((PromptAnswer)answer);

        Assert.Equal(expected, flow.ConfirmWithoutUndo(stopping: false));
        Assert.Equal(
            (Strings.ConfirmDeleteWithoutUndo, PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No), Assert.Single(prompts.Asked));
    }

    [Fact]
    public void 閉じる途中か中止のあとなら再確認は尋ねずにやめる()
    {
        var (flow, prompts, _) = Make();

        Assert.False(flow.ConfirmWithoutUndo(stopping: true));
        Assert.Empty(prompts.Asked);
    }

    // ---- 書き方 (Write) ----

    [Fact]
    public void パスワードの要らない書庫から選んだファイルとフォルダーの配下を消す()
    {
        var zip = Zip("plain.zip");

        var result = DeleteFlow.Write(zip, Plan(), null, CancellationToken.None);

        Assert.Equal(new DeleteResult(3, Cancelled: false), result);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal("keep.txt", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public void パスワード付きの書庫では残す項目を同じパスワードのまま残す()
    {
        var zip = Zip("locked.zip");
        Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));

        var result = DeleteFlow.Write(zip, Plan(), Password, CancellationToken.None);

        Assert.Equal(new DeleteResult(3, Cancelled: false), result);
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = Password };
        Assert.Equal(1, archive.Count);
        var entry = archive.GetEntry("keep.txt");
        Assert.True(entry.IsCrypted);
        using var reader = new StreamReader(archive.GetInputStream(entry));
        Assert.Equal("keep.txt", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 書き換える前に中止されていれば書庫を変えない(bool locked)
    {
        var zip = Zip("cancel.zip");
        if (locked)
        {
            Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));
        }

        var before = File.ReadAllBytes(zip);
        var result = DeleteFlow.Write(zip, Plan(), locked ? Password : null, new CancellationToken(canceled: true));

        Assert.True(result.Cancelled);
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    // ---- 結果と失敗の文 (Judge、Failed) ----

    [Fact]
    public void 控えがあれば戻せることを添える()
        => Assert.Equal(
            new DeleteOutcome(Strings.WithUndoHint(Strings.DeleteDone(3)), null),
            DeleteFlow.Judge(new DeleteResult(3, Cancelled: false), undoable: true));

    [Fact]
    public void 控えが無ければ戻せることを添えない()
        => Assert.Equal(
            new DeleteOutcome(Strings.DeleteDone(3), null),
            DeleteFlow.Judge(new DeleteResult(3, Cancelled: false), undoable: false));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 中断したらダイアログでも知らせ戻せることは添えない(bool undoable)
        => Assert.Equal(
            new DeleteOutcome(Strings.DeleteCancelled, Strings.DeleteCancelledDetail),
            DeleteFlow.Judge(new DeleteResult(0, Cancelled: true), undoable));

    [Fact]
    public void 失敗したら理由を知らせパスワードで読めなかったときだけ忘れる()
    {
        var (flow, _, memory) = Make();
        memory.Remember(Archive, Password);

        var disk = new IOException("disk");
        Assert.Equal(Strings.DeleteFailed(Strings.Reason(disk)), flow.Failed(Archive, disk));
        Assert.Equal(Password, memory.Get(Archive));

        var unread = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);
        Assert.Equal(Strings.DeleteFailed(Strings.Reason(unread)), flow.Failed(Archive, unread));
        Assert.False(memory.TryGet(Archive, out _));
    }

    // ---- 組み立て ----

    private static (DeleteFlow Flow, FakePrompts Prompts, PasswordMemory Passwords) Make(params PromptAnswer[] answers)
    {
        var passwords = new PasswordMemory();
        var prompts = new FakePrompts(answers);
        return (new DeleteFlow(passwords, prompts), prompts, passwords);
    }

    /// <summary>f1.txt から順に、ファイルだけの項目。</summary>
    private static List<DeleteItem> Files(int count)
        => [.. Tree([.. Enumerable.Range(1, count).Select(static i => $"f{i}.txt")]).Files
            .Select(static f => new DeleteItem(f.Name, f, null))];

    private static string Lines(params string[] names)
        => string.Join(Environment.NewLine, names.Select(static n => "  " + n));

    private static ArchiveFolder Tree(params string[] files)
    {
        var builder = new ArchiveTreeBuilder(Archive);
        foreach (var file in files)
        {
            builder.AddFile(file, 1, 1, compressedLengthKnown: true, default);
        }

        return builder.Build(Archive, ArchiveFormat.Zip).Root;
    }

    /// <summary>見本の書庫 (<see cref="Zip"/>) から、top.txt と docs を消す。</summary>
    private static DeletePlan Plan() => new(new HashSet<string>(StringComparer.Ordinal) { "top.txt" }, ["docs"], "");

    /// <summary>中身がその項目の名前と同じ書庫を作る。</summary>
    private string Zip(string name)
    {
        var path = Path.Combine(_work.FullName, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in new[] { "top.txt", "docs/a.txt", "docs/sub/b.txt", "keep.txt" })
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(entry);
        }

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
