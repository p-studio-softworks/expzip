using Expzip.Ai;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// ルールの推定のウィンドウの流れ (<see cref="RuleLearnFlow"/>)。推定の結果を足す、適用する、消す、閉じる前に尋ねるか。
/// </summary>
/// <remarks>AI には何も送らない。推定の結果は組み立てて渡す。ルールのファイルはテストのフォルダーに置く。</remarks>
public sealed class RuleLearnFlowTests : IDisposable
{
    private static readonly string N = Environment.NewLine;

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipRuleLearnFlow");
    private readonly ArchiveContents _sample;

    public RuleLearnFlowTests() => _sample = RuleSamples.Open(_work, "README.md", "LICENSE", "src/a.cs");

    public void Dispose() => _work.Delete(recursive: true);

    private string RulesPath => Path.Combine(_work.FullName, "Expzip.rules.json");

    private RuleLearnFlow Open() => new(_sample, RuleStore.Load(RulesPath, keepCopy: true));

    private void Save(params RuleEntry[] entries)
        => Assert.Equal(RuleWriteResult.Done, RuleStore.TrySave(
            new RuleBook("model.zip", DateTimeOffset.Now, entries), RuleStore.Load(RulesPath, keepCopy: true)));

    private static RuleEstimate Estimate(params ArchiveRule[] rules) => new(rules, 0, [], string.Empty);

    // ---- 開いたとき ----

    [Fact]
    public void ルールのファイルが無ければ空で開き適用できない()
    {
        var flow = Open();

        Assert.Empty(flow.Rows);
        Assert.Equal(string.Empty, flow.LoadedMessage);
        Assert.False(flow.CannotApply);
        Assert.False(flow.CanApply);
        Assert.False(flow.AsksBeforeClosing);
        Assert.Null(flow.UnreadableWarning);
        Assert.Null(flow.CannotSendReason);
        Assert.Null(flow.CannotApplyReason);
    }

    [Fact]
    public void 保存されたルールを使う使わないの選びごと並べる()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true), new RuleEntry(RuleSamples.Required("LICENSE"), false));

        var flow = Open();

        Assert.Equal([("README.md", true), ("LICENSE", false)], flow.Rows.Select(static r => (r.Value, r.Enabled)));
        Assert.Equal(Strings.RuleLoaded(2, "model.zip"), flow.LoadedMessage);
        Assert.True(flow.CanApply);
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void ファイルを読めなければ警告を出し適用も推定もできない()
    {
        File.WriteAllText(RulesPath, "{ broken");

        var flow = Open();
        flow.Add(Estimate(RuleSamples.Required("README.md")));

        Assert.True(flow.CannotApply);
        Assert.False(flow.CanApply);
        Assert.Contains(RulesPath, flow.UnreadableWarning, StringComparison.Ordinal);
        Assert.Equal(Strings.RuleSendUnreadable, flow.CannotSendReason);
        Assert.Equal(Strings.RuleApplyUnreadable, flow.CannotApplyReason);

        // 適用できないので、変えたものがあっても閉じる前に尋ねない
        Assert.False(flow.AsksBeforeClosing);
        Assert.Equal(new RuleApplyOutcome(false, Strings.RuleNotAppliedUnreadable), flow.Apply());
        Assert.Equal("{ broken", File.ReadAllText(RulesPath));
    }

    [Fact]
    public void 写しを残せなければ一覧は出して適用と推定を止める()
    {
        var loaded = new RuleLoad(RulesPath, fingerprint: null)
        {
            Book = new RuleBook("model.zip", DateTimeOffset.Now, [new RuleEntry(RuleSamples.Required("README.md"), true)]),
            Dropped = 1,
        };

        var flow = new RuleLearnFlow(_sample, loaded);

        Assert.Single(flow.Rows);
        Assert.Equal(Strings.RuleLoaded(1, "model.zip") + N + Strings.RuleRowsDropped(1, null), flow.LoadedMessage);
        Assert.Null(flow.UnreadableWarning);
        Assert.False(flow.CanApply);
        Assert.Equal(Strings.RuleSendNoCopy, flow.CannotSendReason);
        Assert.Equal(Strings.RuleApplyNoCopy, flow.CannotApplyReason);
        Assert.Equal(new RuleApplyOutcome(false, Strings.RuleNotAppliedNoCopy), flow.Apply());
    }

    [Fact]
    public void 読み込みの知らせは推定のあとにも続けて出す()
    {
        var flow = new RuleLearnFlow(_sample, new RuleLoad(RulesPath, fingerprint: null)
        {
            Dropped = 2, UnknownDiscarded = true, DroppedKeptPath = @"C:\kept.json",
        });
        var notices = Strings.RuleRowsDropped(2, @"C:\kept.json") + N + Strings.RuleUnknownDiscarded(@"C:\kept.json", withCopyLine: false);

        Assert.Equal(notices, flow.LoadedMessage);
        Assert.Equal(
            Strings.RuleFound(1) + N + notices, flow.Add(Estimate(RuleSamples.Required("README.md"))));
    }

    // ---- 推定の結果を足す ----

    [Fact]
    public void 新しいルールは使わない状態で足す()
    {
        var flow = Open();

        var message = flow.Add(Estimate(RuleSamples.Required("README.md"), RuleSamples.Required("LICENSE")));

        Assert.Equal(Strings.RuleFound(2), message);
        Assert.Equal(2, flow.Rows.Count);
        Assert.All(flow.Rows, static row => Assert.False(row.Enabled));
        Assert.All(flow.Rows, static row => Assert.True(row.CanUse));
        Assert.True(flow.CanApply);
        Assert.True(flow.AsksBeforeClosing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 同じルールは説明だけ入れ替え使う使わないの選びは変えない(bool enabled)
    {
        Save(new RuleEntry(RuleSamples.Required("README.md", "古い説明"), enabled));
        var flow = Open();
        var row = flow.Rows[0];

        var message = flow.Add(Estimate(RuleSamples.Required("readme.md", "新しい説明")));

        Assert.Same(row, Assert.Single(flow.Rows));
        Assert.Equal("新しい説明", row.Description);
        Assert.Equal("README.md", row.Value);
        Assert.Equal(enabled, row.Enabled);
        Assert.Equal(Strings.RuleFound(1) + Strings.RuleAlreadyHad, message);
    }

    [Fact]
    public void 人が書いた説明は推定で変えない()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md", "自分の説明", RuleSource.Hand), true));
        var flow = Open();

        flow.Add(Estimate(RuleSamples.Required("README.md", "AI の説明")));

        var row = Assert.Single(flow.Rows);
        Assert.Equal("自分の説明", row.Description);
        Assert.Equal(RuleSource.Hand, row.Rule.Source);
        Assert.True(row.Enabled);
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 補ったルールは数えた場所の数も入れ替える()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md", source: RuleSource.Filled) with { Places = 2 }, true));
        var flow = Open();

        flow.Add(Estimate(RuleSamples.Required("README.md", source: RuleSource.Filled) with { Places = 5 }));

        Assert.Equal(Strings.RuleFilledSaw(5), Assert.Single(flow.Rows).Evidence);
    }

    [Fact]
    public void 種類と対象と値と場所のどれかが違えば別のルール()
    {
        var rule = RuleSamples.Rule(RuleKind.RequiredEntry, "a", where: "src");

        Assert.True(RuleLearnFlow.Same(rule, RuleSamples.Rule(RuleKind.RequiredEntry, "A", description: "別", where: "SRC")));
        Assert.False(RuleLearnFlow.Same(rule, RuleSamples.Rule(RuleKind.ForbiddenName, "a", where: "src")));
        Assert.False(RuleLearnFlow.Same(rule, RuleSamples.Rule(RuleKind.RequiredEntry, "a", RuleScope.Root, where: "src")));
        Assert.False(RuleLearnFlow.Same(rule, RuleSamples.Rule(RuleKind.RequiredEntry, "b", where: "src")));
        Assert.False(RuleLearnFlow.Same(rule, RuleSamples.Rule(RuleKind.RequiredEntry, "a", where: "lib")));
    }

    [Fact]
    public void お手本が破っていた候補は使えない行で並べ当てる先が無い候補は数だけ言う()
    {
        var broken = RuleSamples.Required("NOTICE");
        var flow = Open();
        var estimate = new RuleEstimate(
            [], 3,
            [new RuleDrop(broken, DropReason.Broken), new RuleDrop(RuleSamples.Required("x"), DropReason.NothingToCheck)],
            string.Empty);

        var message = flow.Add(estimate);
        flow.Add(estimate);

        var row = Assert.Single(flow.Rows);
        Assert.Same(broken, row.Rule);
        Assert.False(row.CanUse);
        Assert.Equal(Strings.RuleDropBroken, row.Verdict);
        Assert.Equal(Strings.RuleNoneFound + N + Strings.RuleDropped(1, 1, 3), message);

        // 使えるようにはできず、適用するものにも数えない
        row.Enabled = true;
        Assert.False(row.Enabled);
        Assert.False(flow.CanApply);
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void 補った数はAIが挙げた数と別の行で言う()
    {
        var message = Open().Add(Estimate(
            RuleSamples.Required("README.md"), RuleSamples.Required("LICENSE", source: RuleSource.Filled) with { Places = 2 }));

        Assert.Equal(Strings.RuleFound(2) + N + Strings.RuleFilledCount(1), message);
    }

    [Fact]
    public void 尋ねられなければ一覧を変えずに理由を返す()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true));
        var flow = Open();

        Assert.Equal("理由", flow.Add(new RuleEstimate([], 0, [], "理由")));
        Assert.Single(flow.Rows);
        Assert.False(flow.AsksBeforeClosing);
    }

    // ---- 使用の切り替えと削除 ----

    [Fact]
    public void 一つでも外れていれば全部入れ全部入っていれば全部外す()
    {
        var flow = Open();
        flow.Add(Estimate(RuleSamples.Required("README.md"), RuleSamples.Required("LICENSE")));
        flow.Add(new RuleEstimate([], 0, [new RuleDrop(RuleSamples.Required("NOTICE"), DropReason.Broken)], string.Empty));
        flow.Rows[0].Enabled = true;

        flow.ToggleAll();
        Assert.Equal([true, true, false], flow.Rows.Select(static r => r.Enabled));

        flow.ToggleAll();
        Assert.Equal([false, false, false], flow.Rows.Select(static r => r.Enabled));
    }

    [Fact]
    public void 削除しても適用するまでファイルは変わらない()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true));
        var before = File.ReadAllBytes(RulesPath);
        var flow = Open();

        Assert.Equal(Strings.RuleRemoved(1), flow.Remove([flow.Rows[0]]));

        Assert.Empty(flow.Rows);
        Assert.Equal(before, File.ReadAllBytes(RulesPath));
        Assert.True(flow.AsksBeforeClosing);

        // 行が無くても、ファイルがあれば「ルールを無くす」ことを適用できる
        Assert.True(flow.CanApply);
        Assert.Equal(new RuleApplyOutcome(true, Strings.RuleCleared), flow.Apply());
        Assert.False(File.Exists(RulesPath));
        Assert.Equal(0, flow.SavedCount);
        Assert.False(flow.AsksBeforeClosing);
        Assert.False(flow.CanApply);
    }

    // ---- 適用 ----

    [Fact]
    public void 適用すると外したものも印を付けて残し採らなかった候補は残さない()
    {
        var flow = Open();
        flow.Add(new RuleEstimate(
            [RuleSamples.Required("README.md"), RuleSamples.Required("LICENSE")], 0,
            [new RuleDrop(RuleSamples.Required("NOTICE"), DropReason.Broken)], string.Empty));
        flow.Rows[0].Enabled = true;

        Assert.Equal(new RuleApplyOutcome(true, Strings.RuleApplied(2, 1)), flow.Apply());

        Assert.Equal(1, flow.SavedCount);
        Assert.False(flow.AsksBeforeClosing);
        var book = RuleStore.Load(RulesPath, keepCopy: false).Book!;
        Assert.Equal(Path.GetFileName(_sample.FilePath), book.LearnedFrom);
        Assert.Equal([("README.md", true), ("LICENSE", false)], book.Rules.Select(static r => (r.Rule.Value, r.Enabled)));
    }

    [Fact]
    public void 知らない項目は推定で説明が変わっても適用で書き戻す()
    {
        File.WriteAllText(RulesPath, """
            { "Version": 2, "LearnedFrom": "a.zip", "FutureHead": 1, "Rules": [
              { "Kind": "required_entry", "Scope": "all", "Value": "README.md", "Description": "古い", "Evidence": "e", "Source": "ai", "Enabled": true, "FutureRow": 2 } ] }
            """);
        var flow = Open();
        flow.Add(Estimate(RuleSamples.Required("README.md", "新しい")));

        Assert.True(flow.Apply().Applied);

        var text = File.ReadAllText(RulesPath);
        Assert.Contains("\"FutureHead\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"FutureRow\": 2", text, StringComparison.Ordinal);
        Assert.Contains("新しい", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 開いたあとにファイルが変わっていたら適用せず閉じるときも尋ねない()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true));
        var flow = Open();
        flow.Rows[0].Enabled = false;
        Assert.True(flow.AsksBeforeClosing);
        Save(new RuleEntry(RuleSamples.Required("LICENSE"), true));
        var outside = File.ReadAllBytes(RulesPath);

        Assert.Equal(new RuleApplyOutcome(false, Strings.RuleChangedOutside), flow.Apply());

        Assert.Equal(outside, File.ReadAllBytes(RulesPath));
        Assert.Equal(0, flow.SavedCount);
        Assert.False(flow.AsksBeforeClosing);
    }

    [Fact]
    public void ほかで開かれていて確かめられなければあとで適用し直せる()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true));
        var flow = Open();
        flow.Rows[0].Enabled = false;

        using (new FileStream(RulesPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(new RuleApplyOutcome(false, Strings.RuleApplyBusy), flow.Apply());
        }

        Assert.True(flow.AsksBeforeClosing);
        Assert.True(flow.Apply().Applied);
    }

    [Fact]
    public void 付けて外して元に戻しただけなら閉じる前に尋ねない()
    {
        Save(new RuleEntry(RuleSamples.Required("README.md"), true));
        var flow = Open();

        flow.Rows[0].Enabled = false;
        Assert.True(flow.AsksBeforeClosing);
        flow.Rows[0].Enabled = true;
        Assert.False(flow.AsksBeforeClosing);
    }

    // ---- 送る前の説明 ----

    [Fact]
    public void 送る前にどこへどれだけ送るかを書く()
    {
        var digest = ArchiveDigest.Build(_sample);

        var text = RuleLearnFlow.DescribeSending(new AiOptions("http://192.0.2.10:8080/v1", "model", string.Empty), digest);

        Assert.Equal(
            Strings.RulePrivacyShort + N + Strings.RuleDestination("192.0.2.10:8080", "model", unencrypted: true) + N
                + Strings.RulePayload(
                    digest.Bytes, digest.ByCount, ArchiveDigest.TotalLimit, digest.BySize,
                    ArchiveDigest.MaxBytes / 1024, digest.TooLong, ArchiveDigest.MaxNameBytes),
            text);
    }

    // ---- この書庫に当てるとどうなるか (RuleRow.Judge) ----

    [Theory]
    [InlineData("README.md", "", nameof(Strings.RuleHolds))]
    [InlineData("NOTICE", "", nameof(Strings.RuleMissing))]
    [InlineData("README.md", "nowhere", nameof(Strings.RuleNothingToCheck))]
    public void 必ずあるというルールを当てた結果を言う(string name, string where, string expected)
        => Assert.Equal(
            typeof(Strings).GetProperty(expected)!.GetValue(null),
            RuleRow.Judge(RuleSamples.Rule(RuleKind.RequiredEntry, name, where: where), _sample));

    [Fact]
    public void 違反があれば件数を言う()
        => Assert.Equal(Strings.RuleBreaks(1), RuleRow.Judge(RuleSamples.Rule(RuleKind.ForbiddenExtension, ".cs"), _sample));
}
