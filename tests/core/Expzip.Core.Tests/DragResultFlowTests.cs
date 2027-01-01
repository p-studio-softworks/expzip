using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// ドラッグで取り出した結果の流れ (<see cref="DragResultFlow"/>)。落とした先へ渡すか、当てはまることが
/// いくつもあるときに何を知らせるかの優先順、ステータスバーとダイアログの文。
/// </summary>
public sealed class DragResultFlowTests
{
    private const long Megabyte = 1024L * 1024L;

    private static readonly ExtractResult Done = new(1, 0, [], [], Cancelled: false);
    private static readonly DragLimit Limit = new(3000, 500 * Megabyte);

    // ---- 上限 (CheckLimit、Exceeded) ----

    [Theory]
    [InlineData(3000, 500 * Megabyte, false)] // ちょうど上限なら渡せる
    [InlineData(3001, 0, true)]
    [InlineData(1, (500 * Megabyte) + 1, true)]
    public void 数か大きさが上限を超えたら取り出す前に止めて知らせる(int count, long bytes, bool stops)
    {
        var report = DragResultFlow.CheckLimit(Limit, count, bytes);

        Assert.Equal(
            stops
                ? new DragReport(DragNext.Stop, null, new DragNotice(
                    Strings.DragTooLarge(3000, 500, count, bytes / Megabyte), PromptIcon.Information))
                : null,
            report);
    }

    [Theory]
    [InlineData(1, 501)] // 書庫に小さく書かれていても、上限を 1 MB 超えた大きさで知らせる
    [InlineData(800, 800)]
    public void 途中で上限を超えたら上限より大きい大きさで知らせる(long megabytes, long reported)
        => Assert.Equal(
            new DragReport(DragNext.Stop, null, new DragNotice(
                Strings.DragTooLarge(3000, 500, 2, reported), PromptIcon.Information)),
            DragResultFlow.Exceeded(Limit, 2, megabytes * Megabyte));

    // ---- 取り出しの失敗 (NoTempFolder、Failed) ----

    [Fact]
    public void 一時フォルダーを作れなければステータスバーを戻して注意を出す()
        => Assert.Equal(
            new DragReport(DragNext.StopAndReset, null, new DragNotice(
                Strings.DragExtractFailed(Strings.TempUnavailable), PromptIcon.Warning)),
            DragResultFlow.NoTempFolder());

    [Fact]
    public void 例外で止まったらステータスバーを戻して理由を出す()
    {
        var ex = new IOException("disk");

        Assert.Equal(
            new DragReport(DragNext.StopAndReset, null, new DragNotice(
                Strings.DragExtractFailed(Strings.Reason(ex)), PromptIcon.Warning)),
            DragResultFlow.Failed(ex));
    }

    // ---- 結果の優先順 (Judge) ----

    [Fact]
    public void うまくいけば知らせずに渡す()
        => Assert.Equal(new DragReport(DragNext.Deliver, null, null), DragResultFlow.Judge(Done));

    [Fact]
    public void 取り出さなかったリンクだけでは止めない()
    {
        // LinkFailures は Failed にも入っている
        var extracted = Done with { Failed = [("link", "外")], LinkFailures = [("link", "外")] };

        Assert.Equal(DragNext.Deliver, DragResultFlow.Judge(extracted).Next);
    }

    [Fact]
    public void 中止の例外で止まったらステータスバーだけに出す()
        => Assert.Equal(new DragReport(DragNext.Cancelled, Strings.DragCancelled, null), DragResultFlow.Judge(null));

    [Fact]
    public void 中止したらほかの問題があってもステータスバーだけに出す()
        => Assert.Equal(
            new DragReport(DragNext.Cancelled, Strings.DragCancelled, null),
            DragResultFlow.Judge(Everything with { Cancelled = true }));

    [Fact]
    public void 同じ名前と取り出せない項目が両方あれば同じ名前のほうを知らせる()
        => Assert.Equal(
            new DragReport(DragNext.Stop, Strings.DragCannotStart, new DragNotice(
                Strings.DragSameTarget(
                    "  " + Strings.ItemWithKind("a.txt", ItemKind.File) + Environment.NewLine
                    + "  " + Strings.ItemWithKind("docs", ItemKind.Folder), ""),
                PromptIcon.Warning)),
            DragResultFlow.Judge(Everything));

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void 同じ名前は五個まで挙げ残りは数で言う(int count)
    {
        var names = Enumerable.Range(1, count).Select(static i => $"f{i}.txt").ToList();
        var preview = string.Join(
            Environment.NewLine, names.Take(5).Select(static n => "  " + Strings.ItemWithKind(n, ItemKind.File)));

        Assert.Equal(
            Strings.DragSameTarget(preview, count > 5 ? Strings.More(1) : ""),
            DragResultFlow.Judge(Done with { SkippedNames = names }).Notice?.Message);
    }

    public static TheoryData<string> NotExtractedKinds => ["rejected", "failed", "both"];

    [Theory]
    [MemberData(nameof(NotExtractedKinds))]
    public void 取り出せない項目があればリンクを除いて挙げる(string kind)
    {
        var extracted = Done with
        {
            Rejected = kind is "failed" ? [] : ["../evil.txt"],
            Failed = kind is "rejected" ? [("link", "外")] : [("bad.txt", "壊れている"), ("link", "外")],
            LinkFailures = [("link", "外")],
        };

        var expected = ExtractMessages.DescribeNotExtracted(extracted, extracted.FailedExceptLinks());
        Assert.DoesNotContain("link", expected);
        Assert.Equal(
            new DragReport(DragNext.Stop, Strings.DragCannotStart, new DragNotice(
                Strings.DragNotExtracted(expected), PromptIcon.Warning)),
            DragResultFlow.Judge(extracted));
    }

    // ---- 渡せるものが残らない (NothingToDeliver) ----

    [Fact]
    public void 渡せるものが無ければ取り出さなかったリンクだけを挙げる()
    {
        var extracted = Done with { LinkFailures = [("docs/link/", "外")], CreatedLinks = ["made"] };

        Assert.Equal(
            new DragReport(DragNext.Stop, Strings.DragCannotStart, new DragNotice(
                Strings.DragLinksNotice("  docs/link: 外", ""), PromptIcon.Information)),
            DragResultFlow.NothingToDeliver(extracted));
    }

    [Fact]
    public void 渡せるものも挙げるリンクも無ければステータスバーだけに出す()
        => Assert.Equal(
            new DragReport(DragNext.Stop, Strings.DragCannotStart, null), DragResultFlow.NothingToDeliver(Done));

    // ---- 渡したあと (Arrived) ----

    [Fact]
    public void 受け取られたら数だけを言う()
    {
        var arrival = DragResultFlow.Arrived(Done, 3, accepted: true);

        Assert.Equal(Strings.DragExtracted(3), arrival.Status);
        Assert.Empty(arrival.Notices);
    }

    [Fact]
    public void 受け取られなければ中止と言いほかは知らせない()
    {
        var arrival = DragResultFlow.Arrived(
            Done with { LinkFailures = [("link", "外")], MarkLost = true }, 3, accepted: false);

        Assert.Equal(Strings.DragCancelled, arrival.Status);
        Assert.Empty(arrival.Notices);
    }

    [Fact]
    public void リンクのことを先にMotWを保存できなかったことを後に知らせる()
    {
        var extracted = Done with { LinkFailures = [("out", "外")], CreatedLinks = ["docs/made/"], MarkLost = true };

        Assert.Equal(
            [
                new DragNotice(Strings.DragLinksNotice("  out: 外", "  docs/made"), PromptIcon.Information),
                new DragNotice(Strings.DragMarkNotSaved, PromptIcon.Warning),
            ],
            DragResultFlow.Arrived(extracted, 1, accepted: true).Notices);
    }

    [Fact]
    public void リンクは五個まで挙げ一行空けて残りを数で言う()
    {
        var names = Enumerable.Range(1, 6).Select(static i => $"l{i}").ToList();
        var listed = string.Join(Environment.NewLine, names.Take(5).Select(static n => "  " + n));

        // 残りの数の文は改行から始まるので、ここでは空行が 1 つ入る
        var expected = listed + Environment.NewLine + Strings.More(1);
        Assert.StartsWith(Environment.NewLine, Strings.More(1));
        Assert.Equal(
            Strings.DragLinksNotice("", expected),
            Assert.Single(DragResultFlow.Arrived(Done with { CreatedLinks = names }, 6, accepted: true).Notices).Message);
    }

    // ---- 組み立て ----

    /// <summary>同じ名前になった項目、安全でない名前の項目、壊れた項目、取り出さなかったリンクが全部ある結果。</summary>
    private static ExtractResult Everything => Done with
    {
        SkippedNames = ["a.txt"],
        NotReplaced = [("docs/", "同じ名前")],
        NotReplacedKinds = [ItemKind.Folder],
        Rejected = ["../evil.txt"],
        Failed = [("bad.txt", "壊れている"), ("link", "外")],
        LinkFailures = [("link", "外")],
    };
}
