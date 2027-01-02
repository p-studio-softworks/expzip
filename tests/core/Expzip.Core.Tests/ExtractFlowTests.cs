using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 展開の流れ (<see cref="ExtractFlow"/>)。展開先を尋ねて調べ、同じ名前とリンクを確かめて何を置き換えるかを決め、結果の知らせを作る。
/// 画面を偽物にして確かめる。置き換えてよいかはファイルの番号で比べるので、同じ名前のものは本物のファイルで作る。
/// </summary>
public sealed class ExtractFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipExtractFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 確かめて決める (Decide) ----

    [Fact]
    public void 同じ名前もリンクも無ければ尋ねずに何も置き換えない()
    {
        var (flow, prompts) = Make();
        var existing = Touch("a.txt");

        var plan = flow.Decide(_work.FullName, [], []);

        Assert.NotNull(plan);
        Assert.Equal(_work.FullName, plan.Destination);
        Assert.Empty(plan.Declined);
        Assert.False(plan.Overwrite.IsApproved(existing));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 外へつながるリンクがあれば初めにいいえを選んだ注意で尋ねる()
    {
        var (flow, prompts) = Make(PromptAnswer.No);
        var link = Path.Combine(_work.FullName, "out");

        Assert.Null(flow.Decide(_work.FullName, [], [new LeavingLink(link, @"D:\elsewhere")]));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.YesNo, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.No, asked.Default);
        Assert.Equal(
            Strings.ConfirmLinksLeaving(1, Strings.LinkLeavingLine("out", @"D:\elsewhere"), string.Empty), asked.Message);
    }

    [Fact]
    public void 外へつながるリンクがあってもはいなら続ける()
    {
        var (flow, _) = Make(PromptAnswer.Yes);
        var link = Path.Combine(_work.FullName, "out");

        Assert.NotNull(flow.Decide(_work.FullName, [], [new LeavingLink(link, null)]));
    }

    [Fact]
    public void 外へつながるリンクが六つ以上なら五つまで挙げて残りを数で言う()
    {
        var (flow, prompts) = Make(PromptAnswer.No);
        var links = Enumerable.Range(1, 7).Select(i => new LeavingLink(Path.Combine(_work.FullName, $"l{i}"), null)).ToList();

        flow.Decide(_work.FullName, [], links);

        var preview = string.Join(Environment.NewLine, Enumerable.Range(1, 5).Select(i => Strings.LinkLeavingLine($"l{i}", null)));
        Assert.Equal(Strings.ConfirmLinksLeaving(7, preview, Strings.More(2)), Assert.Single(prompts.Asked).Message);
    }

    [Fact]
    public void 同じ名前があれば初めにいいえを選んで尋ねはいなら挙げたものだけを置き換える()
    {
        var (flow, prompts) = Make(PromptAnswer.Yes);
        var a = Touch("a.txt");
        var other = Touch("other.txt");

        var plan = flow.Decide(_work.FullName, [Conflict("a.txt", a)], []);

        Assert.NotNull(plan);
        Assert.True(plan.Overwrite.IsApproved(a));
        Assert.False(plan.Overwrite.IsApproved(other));
        Assert.Empty(plan.Declined);

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.YesNoCancel, asked.Buttons);
        Assert.Equal(PromptIcon.Question, asked.Icon);
        Assert.Equal(PromptAnswer.No, asked.Default);
        Assert.Equal(Strings.ConfirmOverwrite(1, "  a.txt", string.Empty), asked.Message);
    }

    [Fact]
    public void 同じ名前がありいいえなら置き換えず断ったものとして控える()
    {
        var (flow, _) = Make(PromptAnswer.No);
        var a = Touch("a.txt");

        var plan = flow.Decide(_work.FullName, [Conflict("a.txt", a)], []);

        Assert.NotNull(plan);
        Assert.False(plan.Overwrite.IsApproved(a));
        Assert.Equal(new[] { "a.txt" }, plan.Declined);
    }

    [Fact]
    public void 同じ名前がありキャンセルなら展開しない()
    {
        var (flow, _) = Make(PromptAnswer.Cancel);
        var a = Touch("a.txt");

        Assert.Null(flow.Decide(_work.FullName, [Conflict("a.txt", a)], []));
    }

    [Fact]
    public void 置き換えられないものだけなら初めにはいを選んで残りを展開するかだけを尋ねる()
    {
        var (flow, prompts) = Make(PromptAnswer.Yes);
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "a.txt")).FullName;

        var plan = flow.Decide(_work.FullName, [Conflict("a.txt", folder, ExtractBlock.FolderInTheWay)], []);

        Assert.NotNull(plan);
        Assert.Empty(plan.Declined);
        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.YesNo, asked.Buttons);
        Assert.Equal(PromptIcon.Question, asked.Icon);
        Assert.Equal(PromptAnswer.Yes, asked.Default);
        Assert.Equal(
            Strings.ConfirmExtractWithBlocked(Strings.ConfirmOverwriteBlocked(1, "  a.txt", string.Empty)), asked.Message);
    }

    [Fact]
    public void 置き換えられないものだけでいいえなら展開しない()
    {
        var (flow, _) = Make(PromptAnswer.No);
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "a.txt")).FullName;

        Assert.Null(flow.Decide(_work.FullName, [Conflict("a.txt", folder, ExtractBlock.FolderInTheWay)], []));
    }

    [Fact]
    public void 置き換えられるものと置き換えられないものは同じ確認に分けて挙げる()
    {
        var (flow, prompts) = Make(PromptAnswer.No);
        var a = Touch("a.txt");
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "b.txt")).FullName;

        flow.Decide(_work.FullName, [Conflict("a.txt", a), Conflict("b.txt", folder, ExtractBlock.FolderInTheWay)], []);

        var question = Strings.ConfirmOverwrite(1, "  a.txt", string.Empty);
        var blocked = Strings.ConfirmOverwriteBlocked(1, "  b.txt", string.Empty);
        Assert.Equal(Strings.ConfirmOverwriteAndBlocked(question, blocked), Assert.Single(prompts.Asked).Message);
    }

    [Fact]
    public void 読み取り専用などのファイルは先に属性を添えて挙げる()
    {
        var (flow, prompts) = Make(PromptAnswer.No);
        var plain = Touch("plain.txt");
        var hidden = Touch("hidden.txt");

        flow.Decide(
            _work.FullName,
            [Conflict("plain.txt", plain), Conflict("hidden.txt", hidden, attributes: FileAttributes.Hidden)],
            []);

        var preview = "  hidden.txt" + Strings.AttributeTags(FileAttributes.Hidden) + Environment.NewLine
                      + "  plain.txt" + Strings.AttributeTags(FileAttributes.Normal);
        Assert.Equal(Strings.ConfirmOverwrite(2, preview, string.Empty), Assert.Single(prompts.Asked).Message);
    }

    // ---- 展開先を尋ねて調べる (ChooseDestination、Scan) ----

    [Fact]
    public void 展開先を題を添えて尋ねる()
    {
        var (flow, prompts) = Make();
        prompts.Folder = _work.FullName;

        Assert.Equal(_work.FullName, flow.ChooseDestination(Strings.ExtractAllTitle));

        Assert.Equal(new[] { Strings.ExtractAllTitle }, prompts.Titles);
    }

    [Fact]
    public void 展開先を選ばなければやめる()
    {
        var (flow, prompts) = Make();
        prompts.Folder = null;

        Assert.Null(flow.ChooseDestination(Strings.ExtractAllTitle));

        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 展開先に同じ名前があれば挙げて確かめる()
    {
        var (flow, prompts) = Make(PromptAnswer.Yes);
        var a = Touch("a.txt");

        var scan = ExtractFlow.Scan(Target(OpenSample()), _work.FullName);
        var plan = flow.Decide(_work.FullName, scan.Conflicts, scan.Leaving);

        var conflict = Assert.Single(scan.Conflicts);
        Assert.Equal("a.txt", conflict.Name);
        Assert.Empty(scan.Leaving);
        Assert.NotNull(plan);
        Assert.True(plan.Overwrite.IsApproved(a));
        Assert.Equal(Strings.ConfirmOverwrite(1, "  a.txt", string.Empty), Assert.Single(prompts.Asked).Message);
    }

    [Fact]
    public void 展開先に同じ名前が無ければ挙げない()
    {
        Touch("unrelated.txt");

        var scan = ExtractFlow.Scan(Target(OpenSample()), _work.FullName);

        Assert.Empty(scan.Conflicts);
        Assert.Empty(scan.Leaving);
    }

    [Fact]
    public void 選んだ項目だけを調べる()
    {
        Touch("a.txt");

        var scan = ExtractFlow.Scan(Target(OpenSample(), new EntrySelection(["b.txt"])), _work.FullName);

        Assert.Empty(scan.Conflicts);
    }

    [Fact]
    public void 展開先がまだ無ければ何も挙げない()
    {
        var scan = ExtractFlow.Scan(Target(OpenSample()), Path.Combine(_work.FullName, "new"));

        Assert.Empty(scan.Conflicts);
        Assert.Empty(scan.Leaving);
    }

    // ---- 展開のあと (Complete、Summarize) ----

    [Fact]
    public void パスワードが違う項目があれば忘れる()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, "secret");
        var flow = new ExtractFlow(memory, new FakePrompts());

        flow.Complete(Archive, Result(1) with { PasswordMismatch = true }, _work.FullName, Empty);

        Assert.Null(memory.Get(Archive));
    }

    [Fact]
    public void パスワードが違う項目が無ければ忘れない()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, "secret");
        var flow = new ExtractFlow(memory, new FakePrompts());

        flow.Complete(Archive, Result(1), _work.FullName, Empty);

        Assert.Equal("secret", memory.Get(Archive));
    }

    [Fact]
    public void 展開できたら数と展開先を知らせる()
    {
        var summary = ExtractFlow.Summarize(Result(3), @"D:\out", Empty);

        Assert.Equal(Strings.ExtractDone(3), summary.Status);
        Assert.Equal(PromptIcon.Information, summary.Icon);
        Assert.Equal(
            Lines(Strings.ExtractDestinationLine(@"D:\out"), string.Empty, Strings.ExtractedFilesLine(3)),
            summary.Message);
    }

    [Fact]
    public void 中身の無いフォルダーだけならフォルダーの数を知らせる()
    {
        var summary = ExtractFlow.Summarize(Result(0) with { CreatedFolders = 2 }, @"D:\out", Empty);

        Assert.Equal(Strings.ExtractFoldersDone(2), summary.Status);
        Assert.EndsWith(Strings.CreatedFoldersLine(2), summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 中断は警告にせず事実を伝える()
    {
        var summary = ExtractFlow.Summarize(Result(1) with { Cancelled = true }, @"D:\out", Empty);

        Assert.Equal(Strings.ExtractCancelledStatus(1), summary.Status);
        Assert.Equal(PromptIcon.Information, summary.Icon);
        Assert.StartsWith(
            Lines(Strings.ExtractCancelledLine1, Strings.ExtractCancelledLine2, Strings.ExtractCancelledLine3, string.Empty),
            summary.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void いいえと答えて飛ばしたものは数だけ知らせる()
    {
        var result = Result(1) with { Skipped = 1, SkippedNames = ["a.txt"] };

        var summary = ExtractFlow.Summarize(result, @"D:\out", new HashSet<string> { "a.txt" });

        Assert.Equal(PromptIcon.Information, summary.Icon);
        Assert.EndsWith(Strings.SkippedFilesLine(1), summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 確認に挙げずに飛ばしたものは名前を挙げて注意する()
    {
        var result = Result(1) with { Skipped = 1, SkippedNames = ["A~1.TXT"] };

        var summary = ExtractFlow.Summarize(result, @"D:\out", Empty);

        Assert.Equal(PromptIcon.Warning, summary.Icon);
        Assert.DoesNotContain(Strings.SkippedFilesLine(1), summary.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            Lines(Strings.UnconfirmedSkippedLine(1), Strings.UnconfirmedSkippedDetail, "  A~1.TXT"),
            summary.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MotWを残せなかったら注意する()
    {
        var summary = ExtractFlow.Summarize(Result(1) with { MarkLost = true }, @"D:\out", Empty);

        Assert.Equal(PromptIcon.Warning, summary.Icon);
        Assert.EndsWith(Strings.MarkNotSaved, summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 展開先の外へ書こうとした項目を挙げて注意する()
    {
        var summary = ExtractFlow.Summarize(Result(1) with { Rejected = [@"..\evil.txt"] }, @"D:\out", Empty);

        Assert.Equal(PromptIcon.Warning, summary.Icon);
        Assert.EndsWith(
            Lines(Strings.RejectedFilesLine(1), Strings.RejectedFilesDetail, @"  ..\evil.txt"),
            summary.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 置き換えられなかった項目と書けなかった項目を理由と一緒に挙げる()
    {
        var result = Result(0) with { NotReplaced = [("a.txt", "使用中")], Failed = [("b.txt", "壊れている")] };

        var summary = ExtractFlow.Summarize(result, @"D:\out", Empty);

        Assert.Equal(PromptIcon.Warning, summary.Icon);
        Assert.EndsWith(
            Lines(
                Strings.NotReplacedFilesLine(1), Strings.FailureLine("a.txt", "使用中"), string.Empty,
                Strings.NotWrittenFilesLine(1), Strings.FailureLine("b.txt", "壊れている")),
            summary.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void 書けなかった項目は五個まで挙げ残りは数で言う(int count)
    {
        var result = Result(0) with { Failed = [.. Enumerable.Range(1, count).Select(static i => ($"f{i}.txt", $"理由 {i}"))] };
        var listed = Lines([
            Strings.NotWrittenFilesLine(count),
            .. Enumerable.Range(1, 5).Select(static i => Strings.FailureLine($"f{i}.txt", $"理由 {i}")),
        ]) + (count > 5 ? Strings.More(count - 5) : string.Empty);

        Assert.EndsWith(listed, ExtractFlow.Summarize(result, @"D:\out", Empty).Message, StringComparison.Ordinal);

        // ドラッグと、選んだ項目から作る新しい書庫で使う、取り出せなかったものの一覧も同じ形にする
        Assert.Equal(listed, ExtractMessages.DescribeNotExtracted(result));
    }

    // ---- テスト用のツール ----

    private static readonly IReadOnlySet<string> Empty = new HashSet<string>();

    private static (ExtractFlow Flow, FakePrompts Prompts) Make(params PromptAnswer[] answers)
    {
        var prompts = new FakePrompts(answers);
        return (new ExtractFlow(new PasswordMemory(), prompts), prompts);
    }

    private static ExtractResult Result(int extracted) => new(extracted, 0, [], [], Cancelled: false);

    private static ExtractConflict Conflict(
        string name, string target, ExtractBlock? block = null, FileAttributes attributes = FileAttributes.Normal)
        => new(name, target, block, attributes);

    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    private static ExtractTarget Target(ArchiveContents contents, EntrySelection? selection = null)
        => new(contents.Root, contents.Sequence, selection, null);

    private string Touch(string name)
    {
        var path = Path.Combine(_work.FullName, name);
        File.WriteAllText(path, name);
        return path;
    }

    /// <summary>a.txt と b.txt の書庫を作業用のフォルダーの外 (隣) に作って開く。</summary>
    private ArchiveContents OpenSample()
    {
        var path = _work.FullName + ".zip";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "a.txt", "b.txt" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        }

        try
        {
            return ArchiveReader.Open(path, NameReading.Default);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>決めた順に答える画面。尋ねられたことを控える。</summary>
    private sealed class FakePrompts(params PromptAnswer[] answers) : IUserPrompts
    {
        private readonly Queue<PromptAnswer> _answers = new(answers);

        public List<(string Message, PromptButtons Buttons, PromptIcon Icon, PromptAnswer Default)> Asked { get; } = [];

        public List<string> Titles { get; } = [];

        public string? Folder { get; set; }

        public PromptAnswer Ask(string message, PromptButtons buttons, PromptIcon icon, PromptAnswer defaultAnswer)
        {
            Asked.Add((message, buttons, icon, defaultAnswer));
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public string? ChooseFolder(string title)
        {
            Titles.Add(title);
            return Folder;
        }
    }
}
