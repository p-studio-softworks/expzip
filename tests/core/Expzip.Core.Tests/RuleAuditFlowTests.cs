using Expzip.Ai;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// ルールの検査結果のウィンドウの流れ (<see cref="RuleAuditFlow"/>)。見出しと断り、行の組み立て、「修正する」の印、適用のあとの文。
/// </summary>
public sealed class RuleAuditFlowTests : IDisposable
{
    private const string Slow = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

    private static readonly ArchiveRule NoTmp = RuleSamples.Rule(RuleKind.ForbiddenExtension, ".tmp", description: "一時ファイルを入れない");
    private static readonly ArchiveRule NeedsNotice = RuleSamples.Required("NOTICE", "NOTICE がある");

    /// <summary>当てはまる場所が無いルール。</summary>
    private static readonly ArchiveRule Nowhere = RuleSamples.Rule(RuleKind.ForbiddenExtension, ".exe", where: "nowhere");

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipRuleAuditFlow");

    public void Dispose() => _work.Delete(recursive: true);

    private RuleAudit Audit(string[] names, params ArchiveRule[] rules)
        => RuleAudit.Run(rules, RuleSamples.Open(_work, names), "model.zip", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

    private static RuleAuditFlow Show(RuleAudit audit, IEnumerable<string>? marks = null)
    {
        var flow = new RuleAuditFlow(audit, "a.zip", marks);
        flow.BuildRows();
        return flow;
    }

    private static string[] Sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];

    // ---- 要約 ----

    [Fact]
    public void 合っていないものがあれば件数を見出しに出す()
    {
        var flow = Show(Audit(["a.tmp", "b.tmp"], NoTmp, NeedsNotice));

        Assert.False(flow.Clean);
        Assert.Equal(Strings.RuleAuditFound(2, 1), flow.Headline);
        Assert.Equal(string.Empty, flow.Notice);
        Assert.Equal(string.Empty, flow.TrimmedNotice);
        Assert.Equal(
            Strings.RuleAuditSource(2, "model.zip", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)), flow.Source);
    }

    [Fact]
    public void 調べられなかったものと時間切れを見出しの下で断る()
    {
        var slow = RuleSamples.Rule(RuleKind.NamePattern, @"(ok\d|(x+x+)+y\2)");
        var flow = Show(Audit(["ok1", Slow], Nowhere, slow));

        Assert.True(flow.Clean);
        Assert.Equal(Strings.RuleAuditClean, flow.Headline);
        Assert.Equal(Strings.RuleAuditSkipped(1, 2) + Environment.NewLine + Strings.RuleAuditTimedOut(1), flow.Notice);
        Assert.Equal(
            [RuleAuditRowKind.Clean, RuleAuditRowKind.NoPlace, RuleAuditRowKind.PartlyChecked],
            flow.Rows.Select(static r => r.Kind));
        Assert.All(flow.Rows, static r => Assert.False(r.CanHandle));
    }

    // ---- 行 ----

    [Fact]
    public void 無いものを先に_違反は名前の順_調べられなかったものは最後に並べる()
    {
        var flow = Show(Audit(["b.tmp", "C.tmp", "a.tmp"], Nowhere, NoTmp, NeedsNotice));

        Assert.Equal(["NOTICE", "a.tmp", "b.tmp", "C.tmp", Nowhere.WhereText], flow.Rows.Select(static r => r.Target));
        Assert.Equal(
            [RuleAuditRowKind.Missing, RuleAuditRowKind.Broken, RuleAuditRowKind.Broken, RuleAuditRowKind.Broken, RuleAuditRowKind.NoPlace],
            flow.Rows.Select(static r => r.Kind));
        Assert.Equal([true, true, true, true, false], flow.Rows.Select(static r => r.CanHandle));

        // 飛べるのは、指させる項目のある行だけ
        Assert.Equal([null, "a.tmp", "b.tmp", "C.tmp", null], flow.Rows.Select(static r => r.Path));
        Assert.Equal(Strings.FindingRowName(NoTmp.KindText, "a.tmp", "一時ファイルを入れない"), flow.Rows[1].RowName);
    }

    [Fact]
    public void 一つの項目が破っているルールは一行にまとめる()
    {
        var noName = RuleSamples.Rule(RuleKind.ForbiddenName, "a.tmp", description: string.Empty);
        var flow = Show(Audit(["a.tmp"], NoTmp, noName));

        var row = Assert.Single(flow.Rows);
        Assert.Equal(NoTmp.KindText, row.KindText);
        Assert.Equal($"一時ファイルを入れない / {noName.KindText}: a.tmp", row.Message);
    }

    [Fact]
    public void 五百件を超えたら切って残りの数を断る()
    {
        var names = Enumerable.Range(0, 503).Select(static i => $"{i:000}.tmp").ToArray();
        var flow = Show(Audit(names, NoTmp, NeedsNotice, Nowhere));

        // 無いもの 1 件も上限に数える。調べられなかったものは上限のあとに足す
        Assert.Equal(RuleAuditFlow.MaxRows + 1, flow.Rows.Count);
        Assert.Equal(RuleAuditFlow.MaxRows, flow.Rows.Count(static r => r.CanHandle));
        Assert.Equal(Strings.RuleAuditTrimmed(4), flow.TrimmedNotice);
        Assert.Equal(Strings.RuleAuditFound(503, 1), flow.Headline);

        // 並べなかったものも印に入れる。入れないと、そのまま適用したときに印が消える
        Assert.Equal(504, flow.Handled.Count);
        Assert.Contains("502.tmp", flow.Handled);
    }

    [Fact]
    public void ちょうど五百件なら断らない()
    {
        var names = Enumerable.Range(0, RuleAuditFlow.MaxRows).Select(static i => $"{i:000}.tmp").ToArray();
        var flow = Show(Audit(names, NoTmp));

        Assert.Equal(RuleAuditFlow.MaxRows, flow.Rows.Count);
        Assert.Equal(string.Empty, flow.TrimmedNotice);
    }

    // ---- 「修正する」の印の初めの状態 ----

    [Fact]
    public void 本体が印を絞っていなければ全部にチェックを入れて始める()
    {
        var flow = Show(Audit(["a.tmp", "b.tmp"], NoTmp, NeedsNotice));

        Assert.All(flow.Rows, static r => Assert.True(r.Handled));
        Assert.Equal(["NOTICE", "a.tmp", "b.tmp"], Sorted(flow.Handled));
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 本体が印を絞っていればそれだけにチェックを入れて始める()
    {
        var flow = Show(Audit(["a.tmp", "b.tmp"], NoTmp), ["B.TMP"]);

        Assert.Equal([false, true], flow.Rows.Select(static r => r.Handled));
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 何も選ばずに絞ってあれば空で始める()
    {
        var flow = Show(Audit(["a.tmp"], NoTmp), []);

        Assert.False(Assert.Single(flow.Rows).Handled);
        Assert.False(flow.AsksBeforeClosing);
    }

    // ---- 変更があるか ----

    [Fact]
    public void 印を変えれば閉じる前に尋ね元に戻せば尋ねない()
    {
        var flow = Show(Audit(["a.tmp", "b.tmp"], NoTmp));

        flow.Rows[0].Handled = false;
        Assert.True(flow.AsksBeforeClosing);
        Assert.Equal(["b.tmp"], flow.Handled);

        flow.Rows[0].Handled = true;
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 言語を切り替えて行を作り直しても付けた印は残る()
    {
        var flow = Show(Audit(["a.tmp", "b.tmp"], NoTmp));
        flow.Rows[0].Handled = false;

        flow.BuildRows();

        Assert.Equal([false, true], flow.Rows.Select(static r => r.Handled));
        Assert.True(flow.AsksBeforeClosing);
        Assert.Null(flow.ConcludeRecheck());
    }

    // ---- 適用のあと ----

    private RuleAuditFlow Recheck(string[] marks, string[] before, string[] after)
    {
        var flow = Show(Audit(before, NoTmp), marks);
        flow.BeginRecheck();
        flow.Show(Audit(after, NoTmp), "a.zip", marks, reopen: false);
        flow.BuildRows();
        return flow;
    }

    [Fact]
    public void 印を付けただけなら付けた数を言い絞った印が残る()
    {
        var flow = Recheck(["a.tmp"], ["a.tmp", "b.tmp"], ["a.tmp", "b.tmp"]);

        Assert.Equal(Strings.RuleAuditAppliedMarks(1), flow.ConcludeRecheck());
        Assert.Equal(["a.tmp"], flow.Handled);
        Assert.Equal([true, false], flow.Rows.Select(static r => r.Handled));
        Assert.False(flow.AsksBeforeClosing);

        // 言うのは 1 回だけ
        Assert.Null(flow.ConcludeRecheck());
    }

    [Fact]
    public void 印を付けたものが全部直っていればそう言って印を忘れる()
    {
        var flow = Recheck(["a.tmp"], ["a.tmp", "b.tmp"], ["b.tmp"]);

        Assert.Equal(Strings.RuleDoneAll, flow.ConcludeRecheck());
        Assert.Empty(flow.Handled);
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 一部が直っていなければ残りの数を言う()
    {
        var flow = Recheck(["a.tmp", "b.tmp"], ["a.tmp", "b.tmp"], ["b.tmp", "c.txt"]);

        Assert.Equal(Strings.RuleDoneLeft(1), flow.ConcludeRecheck());
        Assert.Equal(["b.tmp"], flow.Handled);
    }

    [Fact]
    public void 何も選ばずに適用したら印を外したと言う()
    {
        var flow = Recheck([], ["a.tmp"], ["a.tmp"]);

        Assert.Equal(Strings.RuleAuditAppliedNone, flow.ConcludeRecheck());
    }

    // ---- 並べきれないとき (500 件を超える違反) の適用のあと ----

    private static string[] Many(int count) => [.. Enumerable.Range(0, count).Select(static i => $"{i:000}.tmp")];

    /// <summary>適用して、当て直した結果を出す。本体の印は、適用したときのものになる。</summary>
    private static string? Apply(RuleAuditFlow flow, RuleAudit after)
    {
        string[] marks = [.. flow.Handled];
        flow.BeginRecheck();
        flow.Show(after, "a.zip", marks, reopen: false);
        flow.BuildRows();
        return flow.ConcludeRecheck();
    }

    [Fact]
    public void 並べきれなくても何も直さずに適用したら印が全部残る()
    {
        // 違反 503 件と、無いもの 1 件。4 件は並ばない
        var audit = Audit(Many(503), NoTmp, NeedsNotice);
        var flow = Show(audit);

        // 2 回続けて適用しても、並べていないものの印が消えない
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(Strings.RuleAuditAppliedMarks(504), Apply(flow, audit));
            Assert.Equal(504, flow.Handled.Count);
            Assert.Contains("502.tmp", flow.Handled);
            Assert.Contains("NOTICE", flow.Handled);
            Assert.False(flow.AsksBeforeClosing);
        }
    }

    [Fact]
    public void 並べていないものだけが直ったら残りの数を言う()
    {
        var flow = Show(Audit(Many(503), NoTmp));
        Assert.DoesNotContain(flow.Rows, static r => r.Target == "502.tmp");

        // 並べていなかった 501.tmp と 502.tmp が直った。500.tmp はまだ並ばないまま残っている
        var told = Apply(flow, Audit(Many(501), NoTmp));

        Assert.Equal(Strings.RuleDoneLeft(501), told);
        Assert.Equal(501, flow.Handled.Count);
        Assert.Contains("500.tmp", flow.Handled);
        Assert.DoesNotContain("501.tmp", flow.Handled);
        Assert.DoesNotContain("502.tmp", flow.Handled);
    }

    [Fact]
    public void 直ったかは大文字と小文字を区別せずに確かめる()
    {
        var flow = Show(Audit(["a.tmp"], NoTmp, NeedsNotice), ["A.TMP", "notice"]);

        Assert.Equal(Strings.RuleAuditAppliedMarks(2), Apply(flow, Audit(["a.tmp"], NoTmp, NeedsNotice)));
        Assert.Equal(2, flow.Handled.Count);
    }

    // ---- 差し替え ----

    [Fact]
    public void 当て直しではチェックを残し開き直しと別の書庫では取り直す()
    {
        var audit = Audit(["a.tmp", "b.tmp"], NoTmp);
        var flow = Show(audit, ["a.tmp"]);
        flow.Rows[1].Handled = true;

        flow.Show(audit, "A.ZIP", ["a.tmp"], reopen: false);
        Assert.Equal(["a.tmp", "b.tmp"], Sorted(flow.Handled));

        flow.Show(audit, "A.ZIP", ["a.tmp"], reopen: true);
        Assert.Equal(["a.tmp"], flow.Handled);

        flow.Show(audit, "other.zip", null, reopen: false);
        flow.BuildRows();
        Assert.Equal("other.zip", flow.ArchivePath);
        Assert.Equal(["a.tmp", "b.tmp"], Sorted(flow.Handled));
    }
}
