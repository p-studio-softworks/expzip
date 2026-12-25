using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 末尾が欠けた ZIP の書き直しの流れ (<see cref="SalvageFlow"/>)。いつ尋ねるか、何と尋ねるか、書き直し先の名前、結果の知らせ方。
/// </summary>
public sealed class SalvageFlowTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipSalvageFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 開けなかったときに尋ねるか (OfferOnOpen) ----

    [Fact]
    public void 末尾が欠けたZIPを開けなかったら尋ねる()
    {
        var path = MakeTruncatedZip();

        Assert.True(SalvageFlow.OfferOnOpen(new InvalidDataException(), path, quiet: false, nested: false));
    }

    [Fact]
    public void 頼まれていない読み直しでは尋ねない()
    {
        var path = MakeTruncatedZip();

        Assert.False(SalvageFlow.OfferOnOpen(new InvalidDataException(), path, quiet: true, nested: false));
    }

    [Fact]
    public void 書庫の中の書庫では尋ねない()
    {
        var path = MakeTruncatedZip();

        Assert.False(SalvageFlow.OfferOnOpen(new InvalidDataException(), path, quiet: false, nested: true));
    }

    [Fact]
    public void 読めないデータ以外の失敗では尋ねない()
    {
        var path = MakeTruncatedZip();

        Assert.False(SalvageFlow.OfferOnOpen(new IOException(), path, quiet: false, nested: false));
        Assert.False(SalvageFlow.OfferOnOpen(new UnauthorizedAccessException(), path, quiet: false, nested: false));
    }

    [Fact]
    public void 欠けていないZIPでは尋ねない()
    {
        var path = Path.Combine(_work.FullName, "whole.zip");
        MakeZip(path);

        Assert.False(SalvageFlow.OfferOnOpen(new InvalidDataException(), path, quiet: false, nested: false));
    }

    [Fact]
    public void 先頭がZIPでなければ尋ねない()
    {
        var path = Path.Combine(_work.FullName, "other.zip");
        File.WriteAllText(path, "not a zip");

        Assert.False(SalvageFlow.OfferOnOpen(new InvalidDataException(), path, quiet: false, nested: false));
    }

    // ---- 尋ねる文 ----

    [Fact]
    public void 開けなかったときと検査のあとで尋ねる文を分ける()
    {
        Assert.Equal(Strings.SalvageOfferOnOpen(@"C:\a\cut.zip"), SalvageFlow.QuestionOnOpen(@"C:\a\cut.zip"));
        Assert.Equal(Strings.SalvageOfferAfterInspection, SalvageFlow.QuestionAfterInspection);
    }

    // ---- 始める (Begin) ----

    [Fact]
    public void 書き直し先は元の書庫の隣に名前を添えて作る()
    {
        var path = MakeTruncatedZip();

        var plan = SalvageFlow.Begin(path);

        Assert.Equal(Path.Combine(_work.FullName, $"cut ({Strings.SalvageNameLabel}).zip"), plan.Destination);
        Assert.Equal($"cut ({Strings.SalvageNameLabel}).zip", plan.FileName);
        Assert.Equal(Strings.Salvaging("cut.zip"), plan.Status);
    }

    [Fact]
    public void 書き直し先の名前が既にあれば番号を付ける()
    {
        var path = MakeTruncatedZip();
        File.WriteAllText(Path.Combine(_work.FullName, $"cut ({Strings.SalvageNameLabel}).zip"), "x");

        var plan = SalvageFlow.Begin(path);

        Assert.Equal($"cut ({Strings.SalvageNameLabel} 2).zip", plan.FileName);
    }

    [Fact]
    public void 中断と失敗の文()
    {
        var plan = new SalvagePlan(@"C:\a\cut (修復).zip", "cut (修復).zip", "status");
        var ex = new IOException("disk full");

        Assert.Equal(Strings.SalvageCancelled, SalvageFlow.CancelledStatus);
        Assert.Equal(Strings.CreateArchiveFailed(@"C:\a\cut (修復).zip", Strings.Reason(ex)), SalvageFlow.Failed(plan, ex));
    }

    // ---- 結果の知らせ方 (Conclude) ----

    [Fact]
    public void 取り戻せたものが無ければ注意として知らせて開かない()
    {
        var result = new SalvageResult(0, [new SalvageLost("a.txt", SalvageLoss.Cut)], ReachedEnd: false);

        var outcome = SalvageFlow.Conclude(Plan(), result);

        Assert.Equal(SalvageConclusion.Nothing, outcome.Conclusion);
        Assert.True(outcome.Warning);
        Assert.False(outcome.Open);
        Assert.Equal(SalvageFlow.Describe(Strings.SalvageNothing, result), outcome.Message);
    }

    [Fact]
    public void 全部取り戻せたらお知らせとして知らせて開く()
    {
        var result = new SalvageResult(3, [], ReachedEnd: true);

        var outcome = SalvageFlow.Conclude(Plan(), result);

        Assert.Equal(SalvageConclusion.Complete, outcome.Conclusion);
        Assert.False(outcome.Warning);
        Assert.True(outcome.Open);
        Assert.Equal(Strings.SalvageDone("cut (修復).zip", 3), outcome.Message);
        Assert.Equal(Strings.SalvageDoneStatus("cut (修復).zip", 3), outcome.OpenedStatus());
    }

    [Fact]
    public void 取り戻せなかったものがあれば注意として知らせて開く()
    {
        var result = new SalvageResult(2, [new SalvageLost("b.txt", SalvageLoss.Damaged)], ReachedEnd: true);

        var outcome = SalvageFlow.Conclude(Plan(), result);

        Assert.Equal(SalvageConclusion.Partial, outcome.Conclusion);
        Assert.True(outcome.Warning);
        Assert.True(outcome.Open);
        Assert.Equal(SalvageFlow.Describe(Strings.SalvageDone("cut (修復).zip", 2), result), outcome.Message);
    }

    [Fact]
    public void 切れた所より後ろが分からなければ一部だけとして知らせる()
    {
        var result = new SalvageResult(2, [], ReachedEnd: false);

        var outcome = SalvageFlow.Conclude(Plan(), result);

        Assert.Equal(SalvageConclusion.Partial, outcome.Conclusion);
        Assert.True(outcome.Warning);
        Assert.Equal(
            Strings.SalvageDone("cut (修復).zip", 2) + Environment.NewLine + Environment.NewLine + Strings.SalvageRestUnknown,
            outcome.Message);
    }

    // ---- 報告の文 (Describe) ----

    [Fact]
    public void 取り戻せなかったファイルを理由と並べる()
    {
        var result = new SalvageResult(
            1, [new SalvageLost("a.txt", SalvageLoss.Cut), new SalvageLost("dir/b.txt", SalvageLoss.Encrypted)], ReachedEnd: true);

        var text = SalvageFlow.Describe("見出し", result);

        Assert.Equal(
            "見出し" + Environment.NewLine + Environment.NewLine
            + Strings.SalvageLostHeader + Environment.NewLine
            + Strings.FailureLine("a.txt", Strings.SalvageLossReason(SalvageLoss.Cut)) + Environment.NewLine
            + Strings.FailureLine("dir/b.txt", Strings.SalvageLossReason(SalvageLoss.Encrypted)),
            text);
    }

    [Fact]
    public void 取り戻せなかったファイルは10個まで挙げて残りは数で言う()
    {
        var lost = Enumerable.Range(1, 12).Select(i => new SalvageLost($"f{i}.txt", SalvageLoss.Damaged)).ToList();

        var text = SalvageFlow.Describe("見出し", new SalvageResult(1, lost, ReachedEnd: false));

        var lines = string.Join(
            Environment.NewLine,
            lost.Take(10).Select(l => Strings.FailureLine(l.Name, Strings.SalvageLossReason(l.Reason))));
        Assert.Equal(
            "見出し" + Environment.NewLine + Environment.NewLine
            + Strings.SalvageLostHeader + Environment.NewLine + lines + Strings.More(2)
            + Environment.NewLine + Environment.NewLine + Strings.SalvageRestUnknown,
            text);
        Assert.DoesNotContain("f11.txt", text);
    }

    [Fact]
    public void ちょうど10個なら残りの数を言わない()
    {
        var lost = Enumerable.Range(1, 10).Select(i => new SalvageLost($"f{i}.txt", SalvageLoss.Damaged)).ToList();

        var text = SalvageFlow.Describe("見出し", new SalvageResult(1, lost, ReachedEnd: true));

        Assert.EndsWith(Strings.FailureLine("f10.txt", Strings.SalvageLossReason(SalvageLoss.Damaged)), text);
    }

    [Fact]
    public void 名前は一覧と同じ形に整える()
    {
        var text = SalvageFlow.Describe("見出し", new SalvageResult(1, [new SalvageLost("/dir/a.txt", SalvageLoss.Damaged)], true));

        Assert.Contains(Strings.FailureLine(ArchiveTreeBuilder.Trim("/dir/a.txt"), Strings.SalvageLossReason(SalvageLoss.Damaged)), text);
    }

    // ---- テスト用のツール ----

    private static SalvagePlan Plan() => new(@"C:\a\cut (修復).zip", "cut (修復).zip", "status");

    private static void MakeZip(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { "a.txt", "b.txt" })
        {
            using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.NoCompression).Open());
            writer.Write(new string('x', 1000));
        }
    }

    /// <summary>a.txt と b.txt の ZIP を作り、後ろ半分 (一覧を含む) を切り落とす。</summary>
    private string MakeTruncatedZip()
    {
        var path = Path.Combine(_work.FullName, "cut.zip");
        MakeZip(path);

        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
        return path;
    }
}
