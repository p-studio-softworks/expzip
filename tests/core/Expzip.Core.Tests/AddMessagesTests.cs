using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 書庫に追加した結果を知らせる文 (<see cref="AddMessages"/>)。
/// ダイアログを出すとき、並べる数、外を指すリンク。
/// </summary>
public sealed class AddMessagesTests
{
    [Fact]
    public void 中断したら書庫の変更が無いことを知らせる()
        => Assert.Equal(
            new AddReport(Strings.AddCancelled, Strings.AddCancelledDetail, PromptIcon.Information),
            AddMessages.Summarize(Result(added: 2, failed: Failures(1)) with { Cancelled = true }));

    [Fact]
    public void うまくいけばステータスバーだけにする()
        => Assert.Equal(
            new AddReport(Strings.AddDone(5), null, PromptIcon.Information),
            AddMessages.Summarize(Result(added: 2, replaced: 3)));

    [Fact]
    public void 残したファイルがあればダイアログでも知らせる()
        => Assert.Equal(
            new AddReport(
                Strings.AddDone(3),
                Lines(Strings.AddedFilesLine(1), Strings.ReplacedFilesLine(2), Strings.KeptFilesLine(4)),
                PromptIcon.Information),
            AddMessages.Summarize(Result(added: 1, replaced: 2, skipped: 4)));

    [Fact]
    public void 置き換えも残したものも無ければその行を出さない()
    {
        var report = AddMessages.Summarize(Result(added: 0, failed: Failures(1)));

        Assert.Equal(Strings.AddDone(0), report.Status);
        Assert.Equal(
            Lines(Strings.AddedFilesLine(0), "", Strings.FailedFilesLine(1), Strings.FailureLine("f1.txt", "理由 1")),
            report.Dialog);
        Assert.Equal(PromptIcon.Warning, report.Icon);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void 追加できなかった項目は五個まで並べ残りは数で言う(int count)
        => Assert.Equal(
            Lines([
                Strings.AddedFilesLine(1), "", Strings.FailedFilesLine(count),
                .. Enumerable.Range(1, 5).Select(static i => Strings.FailureLine($"f{i}.txt", $"理由 {i}")),
                .. count > 5 ? [Strings.More(count - 5).TrimStart('\r', '\n')] : Array.Empty<string>(),
            ]),
            AddMessages.Summarize(Result(added: 1, failed: Failures(count))).Dialog);

    [Theory]
    [InlineData(@"C:\in\busy.txt")]
    [InlineData(@"c:\IN\Busy.txt")]
    public void 理由にパスが入っていれば理由だけを出す(string inReason)
    {
        // 使用中やアクセス権の理由には、足すファイルのパスが入っている (#572)
        var reason = $"{inReason} は、ほかのプログラムが使用中のためアクセスできません。";

        Assert.Equal(
            Lines(Strings.AddedFilesLine(1), "", Strings.FailedFilesLine(2), "  " + reason, Strings.FailureLine(@"C:\in\link", "理由")),
            AddMessages.Summarize(Result(added: 1, failed: [(@"C:\in\busy.txt", reason), (@"C:\in\link", "理由")])).Dialog);
    }

    [Fact]
    public void 中を指すリンクだけなら知らせない()
    {
        var result = Result(added: 1) with { Links = [new AddedLink("in", "a.txt", Outside: false)] };

        Assert.Null(AddMessages.OutsideLinks(result));
        Assert.Null(AddMessages.Summarize(result).Dialog);
    }

    [Fact]
    public void 外を指すリンクは五個までなら全部並べる()
    {
        var result = Result(added: 1) with { Links = [new AddedLink("in", "a.txt", Outside: false), .. Outside(5)] };
        var links = Lines([Strings.LinksAddedLine(6), Strings.OutsideLinksLine(5), .. OutsideLines()]);

        Assert.Equal(links, AddMessages.OutsideLinks(result));
        Assert.Equal(
            new AddReport(Strings.AddDone(1), Lines(Strings.AddedFilesLine(1), "", links), PromptIcon.Information),
            AddMessages.Summarize(result));
    }

    [Fact]
    public void 外を指すリンクが六個なら残りの数を添える()
        => Assert.Equal(
            Lines([
                Strings.LinksAddedLine(6), Strings.OutsideLinksLine(6), .. OutsideLines(),
                Strings.More(1).TrimStart('\r', '\n'),
            ]),
            AddMessages.OutsideLinks(Result(added: 1) with { Links = Outside(6) }));

    [Fact]
    public void 失敗とリンクの両方があれば失敗を先に書いて注意の印にする()
    {
        var result = Result(added: 1, failed: Failures(1)) with { Links = Outside(1) };

        Assert.Equal(
            new AddReport(
                Strings.AddDone(1),
                Lines(
                    Strings.AddedFilesLine(1), "", Strings.FailedFilesLine(1), Strings.FailureLine("f1.txt", "理由 1"), "",
                    Strings.LinksAddedLine(1), Strings.OutsideLinksLine(1), Strings.LinkLine("l1", @"C:\out\1")),
                PromptIcon.Warning),
            AddMessages.Summarize(result));
    }

    private static AddResult Result(
        int added, int replaced = 0, int skipped = 0, IReadOnlyList<(string Name, string Reason)>? failed = null)
        => new(added, replaced, skipped, failed ?? [], Cancelled: false);

    private static List<(string Name, string Reason)> Failures(int count)
        => Enumerable.Range(1, count).Select(static i => ($"f{i}.txt", $"理由 {i}")).ToList();

    private static List<AddedLink> Outside(int count)
        => Enumerable.Range(1, count).Select(static i => new AddedLink($"l{i}", $@"C:\out\{i}", Outside: true)).ToList();

    private static IEnumerable<string> OutsideLines()
        => Enumerable.Range(1, 5).Select(static i => Strings.LinkLine($"l{i}", $@"C:\out\{i}"));

    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);
}
