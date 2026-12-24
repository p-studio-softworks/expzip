using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 中の書庫の流れ (<see cref="NestFlow"/>)。初めから「名前を付けて保存」だけにするか、保存を押したときの行き先、
/// 親へ戻してよいか、親のタブを閉じたとき、タブを閉じるときに尋ねるか、終わるときに内側から順に戻すか。画面を偽物にして確かめる。
/// </summary>
public sealed class NestFlowTests : IDisposable
{
    private const string Parent = @"C:\Archives\parent.zip";

    private static readonly WriteTarget Editable = new(NamesAreDefault: true, IsEditable: true);

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipNestFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 開く (Open) ----

    [Fact]
    public void 親が書き換えられれば親へ上書きで保存できる()
    {
        var opening = NestFlow.Open(Parent, Entry(), Temp(), "docs", Editable, otherPassword: false);

        Assert.False(opening.Session.Orphaned);
        Assert.False(opening.Session.FromChosenNames);
        Assert.Equal(Parent, opening.Session.ArchivePath);
        Assert.Equal("docs", opening.Session.DestinationFolder);
    }

    [Fact]
    public void 親が書き換えられない書庫なら初めから名前を付けて保存だけにする()
    {
        // 上書きの保存は必ず失敗するので、押したあとやタブを閉じるときに断らない (#525)
        var opening = NestFlow.Open(Parent, Entry(), Temp(), "docs", new WriteTarget(true, IsEditable: false), otherPassword: false);

        Assert.True(opening.Session.Orphaned);
        Assert.Equal(Strings.NestParentReadOnly("inner.zip", "parent.zip"), opening.Notice);
    }

    [Fact]
    public void 親の書庫が開いていなければ初めから名前を付けて保存だけにする()
    {
        var opening = NestFlow.Open(Parent, Entry(), Temp(), "docs", null, otherPassword: false);

        Assert.True(opening.Session.Orphaned);
        Assert.False(opening.Session.FromChosenNames);
        Assert.Equal(Strings.NestParentReadOnly("inner.zip", "parent.zip"), opening.Notice);
    }

    [Fact]
    public void 名前の読み方を選び直した親から取り出したことを控える()
    {
        // 読み方が違うと、親の中の項目を名前で引き当てられない (#335)
        var opening = NestFlow.Open(Parent, Entry(), Temp(), "docs", new WriteTarget(NamesAreDefault: false, IsEditable: false), otherPassword: false);

        Assert.True(opening.Session.FromChosenNames);
        Assert.True(opening.Session.Orphaned);
    }

    [Fact]
    public void 親のほかの項目と別のパスワードで取り出したら初めから名前を付けて保存だけにする()
    {
        // 書き戻すと、この項目のパスワードが黙って変わる (#438)
        var opening = NestFlow.Open(Parent, Entry(), Temp(), "docs", Editable, otherPassword: true);

        Assert.True(opening.Session.Orphaned);
        Assert.Equal(Strings.NestOtherPassword("inner.zip", "parent.zip"), opening.Notice);
    }

    // ---- 保存を押したとき (Save、SaveAs) ----

    [Fact]
    public void 親のタブが閉じられていれば名前を付けて保存する()
    {
        var nest = Nest();
        nest.Orphan();
        Change(nest);

        var decision = NestFlow.Save(nest);

        Assert.Equal(NestSaveNext.SaveAs, decision.Next);
        Assert.Null(decision.Status);
    }

    [Fact]
    public void 書き換わっていなければ何もせずにステータスバーに出す()
    {
        var decision = NestFlow.Save(Nest());

        Assert.Equal(NestSaveNext.NoChanges, decision.Next);
        Assert.Equal(Strings.NestNoChanges, decision.Status);
    }

    [Fact]
    public void 書き換わっていれば親へ書き戻す()
    {
        var nest = Nest();
        Change(nest);

        Assert.Equal(NestSaveNext.Apply, NestFlow.Save(nest).Next);
        Assert.True(nest.HasPendingChanges);
    }

    [Fact]
    public void 書き戻せたら親の書庫の名前を添えて出す()
    {
        Assert.Equal(Strings.NestApplied("docs/inner.zip", "parent.zip"), NestFlow.AppliedStatus(Nest()));
    }

    [Fact]
    public void 名前を付けて保存は親の書庫の隣から始める()
    {
        Assert.Equal(@"C:\Archives", NestFlow.SaveAsFolder(Nest()));
    }

    [Fact]
    public void 名前を付けて保存したら写しを作り反映したことにする()
    {
        var nest = Nest();
        Change(nest);
        Assert.True(nest.DetectChange());
        var target = Path.Combine(_work.FullName, "saved.zip");

        var saved = NestFlow.SaveAs(nest, target);

        Assert.Null(saved.Failure);
        Assert.Equal(Strings.NestSavedAs(target), saved.Status);
        Assert.Equal(File.ReadAllText(nest.TempPath), File.ReadAllText(target));
        Assert.False(nest.HasPendingChanges);
    }

    [Fact]
    public void 名前を付けて保存できなければ理由を出し反映していないままにする()
    {
        var nest = Nest();
        Change(nest);
        Assert.True(nest.DetectChange());
        var target = Path.Combine(_work.FullName, "missing", "saved.zip");

        var saved = NestFlow.SaveAs(nest, target);

        Assert.Null(saved.Status);
        Assert.NotNull(saved.Failure);
        Assert.StartsWith(Strings.NestSaveAsFailed(target, string.Empty).TrimEnd(), saved.Failure);
        Assert.True(nest.HasPendingChanges);
    }

    // ---- 親へ戻してよいか (CanApply) ----

    [Fact]
    public void 親のタブが開いていて名前の読み方が同じなら尋ねずに戻す()
    {
        var (flow, prompts) = Make();

        Assert.True(flow.CanApply(Nest(), Editable));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 親のタブが閉じられていれば注意を出して戻さない()
    {
        var (flow, prompts) = Make(PromptAnswer.Ok);

        Assert.False(flow.CanApply(Nest(), null));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.NestParentClosed("parent.zip"), asked.Message);
        Assert.Equal(PromptButtons.Ok, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.None, asked.Default);
    }

    [Fact]
    public void 名前の読み方を選び直した親から取り出したものは知らせて戻さない()
    {
        var (flow, prompts) = Make(PromptAnswer.Ok);
        var nest = new NestSession(Parent, Entry(), Temp(), "docs") { FromChosenNames = true };

        Assert.False(flow.CanApply(nest, Editable));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.NamesChosenReadOnly, asked.Message);
        Assert.Equal(PromptIcon.Information, asked.Icon);
    }

    [Fact]
    public void 親のタブで名前の読み方を選び直していたら知らせて戻さない()
    {
        // 開いたあとで、親のタブの読み方を選び直したとき (#335)
        var (flow, prompts) = Make(PromptAnswer.Ok);

        Assert.False(flow.CanApply(Nest(), new WriteTarget(NamesAreDefault: false, IsEditable: false)));
        Assert.Equal(Strings.NamesChosenReadOnly, Assert.Single(prompts.Asked).Message);
    }

    // ---- 親のタブを閉じたとき (MarkOrphans) ----

    [Fact]
    public void 閉じた書庫を親にしているタブだけを上書き保存できなくする()
    {
        var child = Nest();
        var other = new NestSession(@"C:\Archives\other.zip", Entry(), Temp(), "docs");
        var childPath = Path.Combine(TempWorkspace.Root, "1", "inner.zip");
        OpenTab[] tabs = [new(Parent, null), new(childPath, child), new(@"C:\x\y.zip", other)];

        var notice = NestFlow.MarkOrphans(tabs, Parent.ToUpperInvariant());

        Assert.True(child.Orphaned);
        Assert.False(other.Orphaned);
        Assert.Equal(Strings.NestOrphaned("inner.zip", Path.GetFileName(Parent.ToUpperInvariant())), notice);
    }

    [Fact]
    public void 閉じた書庫を親にしているタブが無ければ知らせない()
    {
        var other = new NestSession(@"C:\Archives\other.zip", Entry(), Temp(), "docs");

        Assert.Null(NestFlow.MarkOrphans([new OpenTab(Parent, null), new OpenTab(@"C:\x\y.zip", other)], Parent));
        Assert.False(other.Orphaned);
    }

    [Fact]
    public void 既に上書き保存できないタブは知らせ直さない()
    {
        var child = Nest();
        child.Orphan();

        Assert.Null(NestFlow.MarkOrphans([new OpenTab(@"C:\t\inner.zip", child)], Parent));
    }

    // ---- タブを閉じるとき (AskOnClose) ----

    [Fact]
    public void ふつうに開いたタブは尋ねずに閉じる()
    {
        var (flow, prompts) = Make();

        Assert.Equal(NestCloseNext.Close, flow.AskOnClose(null));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 書き換わっていなければ尋ねずに閉じる()
    {
        var (flow, prompts) = Make();

        Assert.Equal(NestCloseNext.Close, flow.AskOnClose(Nest()));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 親のタブが閉じられていれば書き換わっていても尋ねない()
    {
        var (flow, prompts) = Make();
        var nest = Nest();
        nest.Orphan();
        Change(nest);

        Assert.Equal(NestCloseNext.Close, flow.AskOnClose(nest));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 書き換わっていれば初めにはいを選んで親へ戻すかを尋ねる()
    {
        var (flow, prompts) = Make(PromptAnswer.Yes);
        var nest = Nest();
        Change(nest);

        Assert.Equal(NestCloseNext.Apply, flow.AskOnClose(nest));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.ConfirmApplyNest("docs/inner.zip", "parent.zip"), asked.Message);
        Assert.Equal(PromptButtons.YesNoCancel, asked.Buttons);
        Assert.Equal(PromptIcon.Question, asked.Icon);
        Assert.Equal(PromptAnswer.Yes, asked.Default);
    }

    [Fact]
    public void いいえなら戻さずに閉じる()
    {
        var (flow, _) = Make(PromptAnswer.No);
        var nest = Nest();
        Change(nest);

        Assert.Equal(NestCloseNext.Close, flow.AskOnClose(nest));
    }

    [Fact]
    public void キャンセルなら閉じない()
    {
        var (flow, _) = Make(PromptAnswer.Cancel);
        var nest = Nest();
        Change(nest);

        Assert.Equal(NestCloseNext.Cancel, flow.AskOnClose(nest));
    }

    // ---- 内側から順に戻す (InnermostPending) ----

    [Fact]
    public void まだ戻していない中の書庫のうちタブの後ろのものから戻す()
    {
        var outer = Nest();
        var inner = Nest();
        Change(outer);
        Change(inner);

        Assert.Same(inner, NestFlow.InnermostPending([null, outer, inner]));
    }

    [Fact]
    public void 書き換わっていないものと親のタブが閉じられたものは飛ばす()
    {
        var outer = Nest();
        var orphan = Nest();
        var quiet = Nest();
        Change(outer);
        orphan.Orphan();
        Change(orphan);

        Assert.Same(outer, NestFlow.InnermostPending([outer, orphan, quiet]));
    }

    [Fact]
    public void 戻すものが無ければ無い()
    {
        Assert.Null(NestFlow.InnermostPending([null, Nest()]));
    }

    // ---- 部品 ----

    private static (NestFlow Flow, FakePrompts Prompts) Make(params PromptAnswer[] answers)
    {
        var prompts = new FakePrompts(answers);
        return (new NestFlow(prompts), prompts);
    }

    private NestSession Nest() => new(Parent, Entry(), Temp(), "docs");

    private static ArchiveEntry Entry()
        => new() { FullPath = "docs/inner.zip", SourceName = "docs/inner.zip", Name = "inner.zip" };

    /// <summary>取り出した一時ファイルの代わり。名前が重ならないよう、毎回新しいフォルダーに作る。</summary>
    private string Temp()
    {
        var path = Path.Combine(_work.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName, "inner.zip");
        File.WriteAllText(path, "zip");
        return path;
    }

    /// <summary>中の書庫の一時ファイルを書き換える。書き換わったかは大きさと更新日時で見るため、大きさも変える。</summary>
    private static void Change(NestSession nest)
    {
        File.WriteAllText(nest.TempPath, "changed!");
        File.SetLastWriteTimeUtc(nest.TempPath, DateTime.UtcNow.AddMinutes(1));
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
