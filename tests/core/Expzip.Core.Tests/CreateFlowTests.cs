using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 新しい書庫を作る流れ (<see cref="CreateFlow"/>)。名前と保存先の案、選んだ項目を取り出した結果から作るか止めるか、
/// 一時的な名前の書庫に入れたあとで置き換えるか。画面を偽物にして確かめる。
/// </summary>
public sealed class CreateFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string NewArchive = @"C:\Archives\nested.zip";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipCreateFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 名前の案 (SuggestName) ----

    [Fact]
    public void 落としたファイルが一つなら拡張子を除いた名前にする()
    {
        var file = Touch("report.v2.txt");

        Assert.Equal("report.v2.zip", CreateFlow.SuggestName([file]));
    }

    [Fact]
    public void 落としたフォルダーが一つならピリオドも含めた名前にする()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "photos.2026")).FullName;

        Assert.Equal("photos.2026.zip", CreateFlow.SuggestName([folder]));
    }

    [Fact]
    public void 落としたものが複数なら入っていたフォルダーの名前にする()
    {
        var a = Touch("a.txt");
        var b = Touch("b.txt");

        Assert.Equal(_work.Name + ".zip", CreateFlow.SuggestName([a, b]));
    }

    [Fact]
    public void 落としたドライブのように名前が無ければ案を出さない()
    {
        Assert.Null(CreateFlow.SuggestName([@"C:\", @"D:\"]));
    }

    [Fact]
    public void 選んだファイルが一つなら拡張子を除いた名前にする()
    {
        Assert.Equal("memo.zip", CreateFlow.SuggestName([Item("docs/memo.txt")], null, Archive));
    }

    [Fact]
    public void 選んだフォルダーが一つならピリオドも含めた名前にする()
    {
        var folder = Folder("v1.2");

        Assert.Equal("v1.2.zip", CreateFlow.SuggestName([new NewArchiveItem("v1.2", "v1.2", folder)], null, Archive));
    }

    [Fact]
    public void 複数を選んだらいまのフォルダーの名前にする()
    {
        var root = Folder(string.Empty);
        var current = new ArchiveFolder { Name = "images", FullPath = "images", Parent = root };

        Assert.Equal("images.zip", CreateFlow.SuggestName([Item("images/a.png"), Item("images/b.png")], current, Archive));
    }

    [Fact]
    public void いちばん上で複数を選んだら書庫の名前にする()
    {
        var root = Folder(string.Empty);

        Assert.Equal("sample.zip", CreateFlow.SuggestName([Item("a.png"), Item("b.png")], root, Archive));
    }

    // ---- 同じ名前を避ける (AvoidExistingName) ----

    [Fact]
    public void 保存先に同じ名前が無ければそのまま使う()
    {
        Assert.Equal("new.zip", CreateFlow.AvoidExistingName(_work.FullName, "new.zip"));
    }

    [Fact]
    public void 保存先に同じ名前があれば空いている番号を付ける()
    {
        Touch("sample.zip");
        Touch("sample (2).zip");

        Assert.Equal("sample (3).zip", CreateFlow.AvoidExistingName(_work.FullName, "sample.zip"));
    }

    // ---- 保存先の初めの案 (OutermostArchiveDirectory) ----

    [Fact]
    public void ふつうに開いた書庫なら隣にする()
    {
        Assert.Equal(@"C:\Archives", CreateFlow.OutermostArchiveDirectory(Archive, null, [new OpenTab(Archive, null)]));
    }

    [Fact]
    public void 中の書庫なら親をたどっていちばん外の書庫の隣にする()
    {
        var middle = Path.Combine(TempWorkspace.Root, "1", "middle.zip");
        var inner = Path.Combine(TempWorkspace.Root, "2", "inner.zip");
        var middleNest = Nest(Archive, middle);
        var innerNest = Nest(middle, inner);
        OpenTab[] tabs = [new(Archive, null), new(middle, middleNest), new(inner, innerNest)];

        Assert.Equal(@"C:\Archives", CreateFlow.OutermostArchiveDirectory(inner, innerNest, tabs));
    }

    [Fact]
    public void 親のタブが閉じられてたどりきれず一時ファイルの置き場に着いたら案を出さない()
    {
        var middle = Path.Combine(TempWorkspace.Root, "1", "middle.zip");
        var inner = Path.Combine(TempWorkspace.Root, "2", "inner.zip");
        var innerNest = Nest(middle, inner);

        Assert.Null(CreateFlow.OutermostArchiveDirectory(inner, innerNest, [new OpenTab(inner, innerNest)]));
    }

    [Fact]
    public void 繋がりが輪になってもタブの数で止まる()
    {
        var a = Path.Combine(TempWorkspace.Root, "1", "a.zip");
        var b = Path.Combine(TempWorkspace.Root, "2", "b.zip");
        var aNest = Nest(b, a);
        var bNest = Nest(a, b);

        Assert.Null(CreateFlow.OutermostArchiveDirectory(a, aNest, [new OpenTab(a, aNest), new OpenTab(b, bNest)]));
    }

    // ---- 取り出した結果 (Taken) ----

    [Fact]
    public void 取り出せたら作り続ける()
    {
        var (flow, _, _) = Make();

        Assert.True(flow.Taken(Archive, Result(), NewArchive).Proceed);
    }

    [Fact]
    public void 中断したらステータスバーに出して止める()
    {
        var (flow, _, _) = Make();

        var check = flow.Taken(Archive, Result() with { Cancelled = true }, NewArchive);

        Assert.False(check.Proceed);
        Assert.Equal(Strings.ExtractOneCancelled, check.CancelledStatus);
        Assert.Null(check.Failure);
    }

    [Fact]
    public void 取り出せない項目があれば作ろうとした書庫の名前を見出しにして止める()
    {
        // 取り出し元の書庫の名前を出すと、その書庫が作れなかったように読める (#437)
        var (flow, _, _) = Make();
        var result = Result() with { Failed = [("a.txt", "読めません")] };

        var check = flow.Taken(Archive, result, NewArchive);

        Assert.Null(check.CancelledStatus);
        Assert.Equal(Strings.CreateArchiveFailed("nested.zip", ExtractMessages.DescribeNotExtracted(result)), check.Failure);
    }

    [Fact]
    public void 拒否した項目があっても止める()
    {
        var (flow, _, _) = Make();
        var result = Result() with { Rejected = ["../evil.txt"] };

        Assert.Equal(
            Strings.CreateArchiveFailed("nested.zip", ExtractMessages.DescribeNotExtracted(result)),
            flow.Taken(Archive, result, NewArchive).Failure);
    }

    [Fact]
    public void 同じ名前になる項目があれば種類を添えて挙げて止める()
    {
        // 理由は一時ファイルの置き場のことなので出さない (#427)
        var (flow, _, _) = Make();
        var result = Result(skipped: ["a"]) with
        {
            SkippedKinds = [ItemKind.Folder],
            NotReplaced = [("b.txt", "使用中")],
        };

        var preview = string.Join(
            Environment.NewLine,
            "  " + Strings.ItemWithKind("a", ItemKind.Folder),
            "  " + Strings.ItemWithKind("b.txt", ItemKind.File));

        Assert.Equal(
            Strings.CreateArchiveFailed("nested.zip", Strings.SameTargetNotCopied(2, preview, string.Empty)),
            flow.Taken(Archive, result, NewArchive).Failure);
    }

    [Fact]
    public void 同じ名前になる項目が六つ以上なら五つまで挙げて残りを数で言う()
    {
        var (flow, _, _) = Make();
        var names = Enumerable.Range(1, 7).Select(i => $"f{i}.txt").ToList();
        var result = Result(skipped: names);

        var preview = string.Join(
            Environment.NewLine, names.Take(5).Select(n => "  " + Strings.ItemWithKind(n, ItemKind.File)));

        Assert.Equal(
            Strings.CreateArchiveFailed("nested.zip", Strings.SameTargetNotCopied(7, preview, Strings.More(2))),
            flow.Taken(Archive, result, NewArchive).Failure);
    }

    [Fact]
    public void パスワードが違う項目があれば忘れる()
    {
        var (flow, _, passwords) = Make();
        passwords.Remember(Archive, "Kagi-2026");

        flow.Taken(Archive, Result() with { PasswordMismatch = true }, NewArchive);

        Assert.Null(passwords.Get(Archive));
    }

    [Fact]
    public void パスワードが合っていれば覚えたままにする()
    {
        var (flow, _, passwords) = Make();
        passwords.Remember(Archive, "Kagi-2026");

        flow.Taken(Archive, Result(), NewArchive);

        Assert.Equal("Kagi-2026", passwords.Get(Archive));
    }

    [Fact]
    public void 取り出しで例外が起きたら作ろうとした書庫の名前で理由を出す()
    {
        var ex = new IOException("disk");

        Assert.Equal(Strings.CreateArchiveFailed("nested.zip", Strings.Reason(ex)), CreateFlow.TakeFailed(NewArchive, ex));
    }

    // ---- 取り出したもの (TakenPaths、CreateFolderTree、CarryLinks) ----

    [Fact]
    public void 新しい書庫に入れるのは取り出せた選んだ項目そのもの()
    {
        var a = Touch("a.txt");
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "docs")).FullName;

        // 取り出し先の外を指すもの、取り出せなかったものは入れない
        Assert.Equal(
            new[] { a, folder },
            CreateFlow.TakenPaths(["a.txt", "docs", "../outside.txt", "missing.txt"], _work.FullName));
    }

    [Fact]
    public void 選んだフォルダーの下のフォルダーをすべて作る()
    {
        var root = Folder("docs");
        var child = new ArchiveFolder { Name = "img", FullPath = "docs/img", Parent = root };
        root.Folders.Add(child);
        child.Folders.Add(new ArchiveFolder { Name = "empty", FullPath = "docs/img/empty", Parent = child });

        CreateFlow.CreateFolderTree(root, _work.FullName);

        Assert.True(Directory.Exists(Path.Combine(_work.FullName, "docs", "img", "empty")));
    }

    [Fact]
    public void 取り出し先の外を指すフォルダーは作らない()
    {
        var outside = new ArchiveFolder { Name = "..", FullPath = "../escape" };

        CreateFlow.CreateFolderTree(outside, _work.FullName);

        Assert.False(Directory.Exists(Path.Combine(_work.Parent!.FullName, "escape")));
    }

    [Fact]
    public void リンクには選んだ項目の名前から下の名前を付ける()
    {
        // 選んだ項目は新しい書庫のいちばん上に来る (#367)
        CollectedLink[] links =
        [
            new("docs/img/link", "../a.png", false),
            new("other/link", "x", false),
        ];

        var carried = Assert.Single(CreateFlow.CarryLinks(links, ["docs/img"], _work.FullName));

        Assert.Equal("img/link", carried.EntryName);
        Assert.Equal("../a.png", carried.Target);
        Assert.Equal(Path.Combine(_work.FullName, "img", "link"), carried.SourcePath);
    }

    // ---- 入れないもの (Exclusions) ----

    [Fact]
    public void 作っている書庫と一時的な名前の書庫は入れない()
    {
        Assert.Equal(
            new[] { "temp", NewArchive },
            CreateFlow.Exclusions(NewArchive, "temp", [@"C:\Archives"]));
    }

    [Fact]
    public void 落としたファイルそのものを保存先に選んだらそれは入れる()
    {
        Assert.Equal(
            new[] { "temp" },
            CreateFlow.Exclusions(NewArchive, "temp", [NewArchive.ToUpperInvariant()]));
    }

    // ---- 置き換えるか (Decide) ----

    [Fact]
    public void 全部を追加できたら尋ねずに置き換える()
    {
        var (flow, prompts, _) = Make();

        var decision = flow.Decide(Added(2), NewArchive, []);

        Assert.Equal(BuildNext.Replace, decision.Next);
        Assert.False(decision.Asked);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 中断したら追加の結果を知らせて止める()
    {
        var (flow, prompts, _) = Make();

        Assert.Equal(BuildNext.ShowResult, flow.Decide(Added(1) with { Cancelled = true }, NewArchive, []).Next);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 一つも追加できなかったら追加の結果を知らせて止める()
    {
        var (flow, _, _) = Make();

        Assert.Equal(BuildNext.ShowResult, flow.Decide(Added(0, "a.txt"), NewArchive, []).Next);
    }

    [Fact]
    public void 一部を追加できず保存先に同じ名前が無ければ尋ねずに置き換える()
    {
        var (flow, prompts, _) = Make();
        var path = Path.Combine(_work.FullName, "new.zip");

        var decision = flow.Decide(Added(1, "a.txt"), path, []);

        Assert.Equal(BuildNext.Replace, decision.Next);
        Assert.False(decision.Asked);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 一部を追加できず保存先に同じ名前があれば初めにいいえを選んだ注意で尋ねる()
    {
        var (flow, prompts, _) = Make(PromptAnswer.No);
        var path = Touch("new.zip");

        var decision = flow.Decide(Added(1, "a.txt", "b.txt"), path, []);

        Assert.Equal(BuildNext.Stop, decision.Next);
        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.YesNo, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.No, asked.Default);
        Assert.Equal(
            Strings.ConfirmReplaceWithFailures("new.zip", 2, "  a.txt" + Environment.NewLine + "  b.txt", string.Empty),
            asked.Message);
    }

    [Fact]
    public void 置き換えるかにはいと答えたら置き換え尋ねたことを控える()
    {
        var (flow, _, _) = Make(PromptAnswer.Yes);
        var path = Touch("new.zip");

        var decision = flow.Decide(Added(1, "a.txt"), path, []);

        Assert.Equal(BuildNext.Replace, decision.Next);
        Assert.True(decision.Asked);
    }

    [Fact]
    public void 追加できなかったものが六つ以上なら五つまで挙げて残りを数で言う()
    {
        var (flow, prompts, _) = Make(PromptAnswer.No);
        var path = Touch("new.zip");
        var names = Enumerable.Range(1, 7).Select(i => $"f{i}").ToArray();

        flow.Decide(Added(1, names), path, []);

        var preview = string.Join(Environment.NewLine, names.Take(5).Select(n => "  " + n));
        Assert.Equal(
            Strings.ConfirmReplaceWithFailures("new.zip", 7, preview, Strings.More(2)),
            Assert.Single(prompts.Asked).Message);
    }

    [Fact]
    public void 作っている間に同じ書庫をタブで開いていたら知らせて置き換えない()
    {
        var (flow, prompts, _) = Make(PromptAnswer.Ok);

        var decision = flow.Decide(Added(1), NewArchive, [NewArchive.ToUpperInvariant()]);

        Assert.Equal(BuildNext.Stop, decision.Next);
        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.Ok, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.None, asked.Default);
        Assert.Equal(Strings.CannotReplaceOpenArchive("nested.zip"), asked.Message);
    }

    [Fact]
    public void 置き換えるかを尋ねてからタブを見る()
    {
        var (flow, prompts, _) = Make(PromptAnswer.Yes, PromptAnswer.Ok);
        var path = Touch("new.zip");
        var looked = false;

        IEnumerable<string> Open()
        {
            // 尋ねている間にタブが開かれることがあるので、尋ねたあとで見る
            Assert.Single(prompts.Asked);
            looked = true;
            yield return path;
        }

        var decision = flow.Decide(Added(1, "a.txt"), path, Open());

        Assert.True(looked);
        Assert.Equal(BuildNext.Stop, decision.Next);
        Assert.True(decision.Asked);
        Assert.Equal(2, prompts.Asked.Count);
    }

    // ---- 部品 ----

    private (CreateFlow Flow, FakePrompts Prompts, PasswordMemory Passwords) Make(params PromptAnswer[] answers)
    {
        var passwords = new PasswordMemory();
        var prompts = new FakePrompts(answers);
        return (new CreateFlow(passwords, prompts), prompts, passwords);
    }

    private static ExtractResult Result(IReadOnlyList<string>? skipped = null)
        => new(1, skipped?.Count ?? 0, [], [], Cancelled: false, SkippedNames: skipped);

    private static AddResult Added(int added, params string[] failed)
        => new(added, 0, 0, failed.Select(static n => (n, "理由")).ToList(), Cancelled: false);

    private static NewArchiveItem Item(string fullPath)
        => new(fullPath[(fullPath.LastIndexOf('/') + 1)..], fullPath, null);

    private static ArchiveFolder Folder(string fullPath)
        => new() { Name = fullPath, FullPath = fullPath };

    private static NestSession Nest(string parentPath, string tempPath)
        => new(parentPath, new ArchiveEntry { FullPath = "x.zip", SourceName = "x.zip", Name = "x.zip" }, tempPath, string.Empty);

    private string Touch(string name)
    {
        var path = Path.Combine(_work.FullName, name);
        File.WriteAllText(path, name);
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
