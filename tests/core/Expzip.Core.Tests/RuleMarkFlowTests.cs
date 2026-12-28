using Expzip.Ai;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// ルールに合っていない印の流れ (<see cref="RuleMarkFlow"/>)。ツリーの印と説明、行の説明、要約に足す文、AI のメニュー。
/// </summary>
public sealed class RuleMarkFlowTests : IDisposable
{
    private static readonly ArchiveRule NoTmp = RuleSamples.Rule(RuleKind.ForbiddenExtension, ".tmp", description: "一時ファイルを入れない");

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipRuleMarkFlow");

    public void Dispose() => _work.Delete(recursive: true);

    private static ArchiveFolder Folder(ArchiveContents contents, string path)
    {
        var folder = contents.Root;
        foreach (var name in path.Split('/'))
        {
            folder = folder.Folders.Single(f => f.Name == name);
        }

        return folder;
    }

    private static string Item(string path) => Strings.RuleTreeBreakItem(path, "一時ファイルを入れない");

    private static string Tooltip(params string[] lines)
        => Strings.RuleTreeBreakDetail(Strings.RuleTreeBreakTooltip, string.Join(Environment.NewLine, lines));

    // ---- ツリーの印 ----

    [Fact]
    public void 深いところの違反を親にも伝える()
    {
        var contents = RuleSamples.Open(_work, "a/b/x.tmp", "a/ok.txt", "c/ok.txt");

        var found = RuleMarkFlow.MarkTree(contents.Root, RuleAudit.Run([NoTmp], contents), only: null);

        Assert.Equal([Item("a/b/x.tmp")], found);
        foreach (var folder in new[] { contents.Root, Folder(contents, "a"), Folder(contents, "a/b") })
        {
            Assert.True(folder.BreaksRules);
            Assert.Equal(Tooltip(Item("a/b/x.tmp")), folder.RuleTooltip);
        }

        Assert.False(Folder(contents, "c").BreaksRules);
        Assert.Null(Folder(contents, "c").RuleTooltip);
    }

    [Fact]
    public void フォルダーそのものの違反にも印を付ける()
    {
        var contents = RuleSamples.Open(_work, "bin/a.txt", "src/a.txt");
        var rule = RuleSamples.Rule(RuleKind.ForbiddenName, "bin");

        RuleMarkFlow.MarkTree(contents.Root, RuleAudit.Run([rule], contents), only: null);

        Assert.True(Folder(contents, "bin").BreaksRules);
        Assert.False(Folder(contents, "src").BreaksRules);
    }

    [Fact]
    public void 絞った印は付け直しても残る()
    {
        var contents = RuleSamples.Open(_work, "a/x.tmp", "b/y.tmp");
        var audit = RuleAudit.Run([NoTmp], contents);
        var only = new HashSet<string>(["A/X.TMP"], StringComparer.OrdinalIgnoreCase);

        // 言語の切り替えや当て直しでは、同じ絞りで付け直す
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal([Item("a/x.tmp")], RuleMarkFlow.MarkTree(contents.Root, audit, only));
            Assert.True(Folder(contents, "a").BreaksRules);
            Assert.False(Folder(contents, "b").BreaksRules);
        }

        // 何も選ばずに適用したら、印は残さない
        Assert.Empty(RuleMarkFlow.MarkTree(contents.Root, audit, new HashSet<string>()));
        Assert.False(contents.Root.BreaksRules);
    }

    [Fact]
    public void 当てた結果を捨てたら印と説明を落とす()
    {
        var contents = RuleSamples.Open(_work, "a/x.tmp");
        RuleMarkFlow.MarkTree(contents.Root, RuleAudit.Run([NoTmp], contents), only: null);

        RuleMarkFlow.MarkTree(contents.Root, null, null);

        Assert.False(contents.Root.BreaksRules);
        Assert.False(Folder(contents, "a").BreaksRules);
        Assert.Null(Folder(contents, "a").RuleTooltip);
    }

    [Fact]
    public void 説明は上限で切って残りの数を書く()
    {
        var names = Enumerable.Range(0, RuleMarkFlow.TreeTipItems + 3).Select(static i => $"{i:00}.tmp").ToArray();
        var contents = RuleSamples.Open(_work, names);

        var found = RuleMarkFlow.MarkTree(contents.Root, RuleAudit.Run([NoTmp], contents), only: null);

        Assert.Equal(names.Length, found.Count);
        Assert.Equal(
            Tooltip([.. found.Take(RuleMarkFlow.TreeTipItems), Strings.RuleTreeBreakMore(3)]), contents.Root.RuleTooltip);
    }

    // ---- 行に添える説明 ----

    [Fact]
    public void 行には破っているルールを一行ずつ添える()
    {
        var plain = RuleSamples.Rule(RuleKind.ForbiddenName, "x.tmp", description: string.Empty);

        Assert.Null(RuleMarkFlow.DescribeBreaks(null));
        Assert.Null(RuleMarkFlow.DescribeBreaks([]));
        Assert.Equal(
            Strings.RuleBreaksTooltip($"一時ファイルを入れない{Environment.NewLine}{plain.KindText}: x.tmp"),
            RuleMarkFlow.DescribeBreaks([NoTmp, plain]));
    }

    // ---- 書庫の要約 ----

    [Fact]
    public void 要約には違反と調べられなかった数を足す()
    {
        var contents = RuleSamples.Open(_work, "x.tmp");
        var nowhere = RuleSamples.Rule(RuleKind.ForbiddenExtension, ".exe", where: "nowhere");

        Assert.Equal(string.Empty, RuleMarkFlow.DescribeAudit(null));
        Assert.Equal(string.Empty, RuleMarkFlow.DescribeAudit(RuleAudit.Run([RuleSamples.Required("x.tmp")], contents)));
        Assert.Equal(
            " / " + Strings.RuleAuditFound(1, 1) + " / " + Strings.RuleAuditSkippedShort(1, 3),
            RuleMarkFlow.DescribeAudit(RuleAudit.Run([NoTmp, RuleSamples.Required("NOTICE"), nowhere], contents)));
    }

    [Fact]
    public void 要約には時間切れの数も足す()
    {
        var contents = RuleSamples.Open(_work, "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", "ok1");
        var slow = RuleSamples.Rule(RuleKind.NamePattern, @"(ok\d|(x+x+)+y\2)");

        Assert.Equal(
            " / " + Strings.RuleAuditTimedOutShort(1), RuleMarkFlow.DescribeAudit(RuleAudit.Run([slow], contents)));
    }

    // ---- メニュー ----

    [Fact]
    public void 推定は接続先と書庫が揃えば押せる()
    {
        Assert.Equal(new RuleMenuItem(true, null), RuleMarkFlow.LearnItem(configured: true, archiveOpen: true));
        Assert.Equal(new RuleMenuItem(false, Strings.NoArchiveOpen), RuleMarkFlow.LearnItem(configured: true, archiveOpen: false));
        Assert.Equal(new RuleMenuItem(false, Strings.RuleNeedsAi), RuleMarkFlow.LearnItem(configured: false, archiveOpen: true));
        Assert.Equal(new RuleMenuItem(false, Strings.RuleNeedsAi), RuleMarkFlow.LearnItem(configured: false, archiveOpen: false));
    }

    [Fact]
    public void 検査はルールと書庫が揃えば押せる()
    {
        Assert.Equal(new RuleMenuItem(true, null), RuleMarkFlow.AuditItem(noRules: false, archiveOpen: true));
        Assert.Equal(new RuleMenuItem(false, Strings.NoArchiveOpen), RuleMarkFlow.AuditItem(noRules: false, archiveOpen: false));
        Assert.Equal(new RuleMenuItem(false, Strings.RuleNoneSaved), RuleMarkFlow.AuditItem(noRules: true, archiveOpen: true));
        Assert.Equal(new RuleMenuItem(false, Strings.RuleNoneSaved), RuleMarkFlow.AuditItem(noRules: true, archiveOpen: false));
    }
}
