using Expzip.Flows;
using Expzip.Localization;
using Expzip.Speed;

namespace Expzip.Tests;

/// <summary>
/// ベンチマークの結果の見せ方 (<see cref="SpeedReport"/>)。見積もりの表、測った条件、コピーする文。
/// </summary>
public sealed class SpeedReportTests
{
    private const long Measured = 100L << 20;

    // ---- 大きさと種類の並び ----

    [Fact]
    public void 見積もりは100MBから1TBまでの5つの大きさで出す()
    {
        Assert.Equal([100L << 20, 1L << 30, 10L << 30, 100L << 30, 1L << 40], SpeedReport.Sizes);
    }

    [Fact]
    public void 種類は文書と写真や動画と小さいファイルの順に並べる()
    {
        Assert.Equal([SpeedKind.Documents, SpeedKind.Media, SpeedKind.SmallFiles], SpeedReport.Kinds);
    }

    // ---- 表の行 (SpeedEstimateRow、SpeedTimeCell) ----

    [Fact]
    public void 表は大きさの順に1行ずつ()
    {
        var rows = SpeedReport.Rows(Result());

        Assert.Equal(SpeedReport.Sizes.Select(Strings.SpeedSize), rows.Select(static r => r.Size));
    }

    [Fact]
    public void マスには圧縮と展開の時間とそれぞれの評価を入れる()
    {
        var row = SpeedEstimateRow.Of(Result(), Measured);

        var cell = row.SmallFiles;
        Assert.Equal(Strings.SpeedCompressLabel, cell.CompressLabel);
        Assert.Equal(new RatedText(Strings.SpeedDuration(TimeSpan.FromSeconds(20)), SpeedRating.Comfortable), cell.Compress);
        Assert.Equal(Strings.SpeedExtractLabel, cell.ExtractLabel);
        Assert.Equal(new RatedText(Strings.SpeedDuration(TimeSpan.FromSeconds(700)), SpeedRating.Slow), cell.Extract);
        Assert.Equal(Strings.SpeedCell(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(700)), cell.Plain);
    }

    [Fact]
    public void 評価はいちばん遅い時間でなく平均で決める()
    {
        // 小さいファイル多数の展開だけが遅い (#272)。平均は (10 + 10 + 360) / 3 秒で、やや遅い
        var row = SpeedEstimateRow.Of(Result(), Measured);

        Assert.Equal(new RatedText(Strings.SpeedRatingName(SpeedRating.SomewhatSlow), SpeedRating.SomewhatSlow), row.Rating);
    }

    [Fact]
    public void 行の名前は支援技術が読む形にする()
    {
        var row = SpeedEstimateRow.Of(Result(), Measured);

        Assert.Equal(
            Strings.SpeedRowName(
                Strings.SpeedSize(Measured), row.Documents.Plain, row.Media.Plain, row.SmallFiles.Plain, row.Rating.Text),
            row.RowName);
    }

    [Fact]
    public void 測っていない種類のマスは横棒にして評価を付けない()
    {
        var result = Result();
        result.Kinds.RemoveAll(static k => k.Kind != SpeedKind.Documents);

        var row = SpeedEstimateRow.Of(result, Measured);

        Assert.Equal(new SpeedTimeCell(string.Empty, new RatedText("-", null), string.Empty, new RatedText(string.Empty, null)), row.Media);
        Assert.Equal("-", row.Media.Plain);
        Assert.Equal("-", row.SmallFiles.Plain);

        // 評価は測った種類だけで決める
        Assert.Equal(new RatedText(Strings.SpeedRatingName(SpeedRating.Comfortable), SpeedRating.Comfortable), row.Rating);
    }

    [Fact]
    public void 何も測っていなければ評価も横棒にする()
    {
        var result = Result();
        result.Kinds.Clear();

        var row = SpeedEstimateRow.Of(result, Measured);

        Assert.Equal(new RatedText("-", null), row.Rating);
    }

    // ---- 測った条件 (ConditionLines) ----

    [Fact]
    public void 測った条件を並べる()
    {
        var result = Result();

        Assert.Equal(
            [
                Strings.SpeedMeasuredAt(result.MeasuredAt),
                Strings.SpeedMachine("PC-1"),
                Strings.SpeedCpu("CPU-X", 8),
                Strings.SpeedMemory(16L << 30),
                Strings.SpeedStorage(StorageKind.Ssd, string.Empty),
                Strings.SpeedPower(false),
                Strings.SpeedDisk(0, 0),
            ],
            SpeedReport.ConditionLines(result));
    }

    [Fact]
    public void 電源が分からなければ出さない()
    {
        var result = Result();
        result.OnBattery = null;

        Assert.DoesNotContain(Strings.SpeedPower(false), SpeedReport.ConditionLines(result));
        Assert.DoesNotContain(Strings.SpeedPower(true), SpeedReport.ConditionLines(result));
        Assert.Equal(6, SpeedReport.ConditionLines(result).Count());
    }

    // ---- コピーする文 (CopyText) ----

    [Fact]
    public void 条件と表と注意を写し表は列をタブで区切る()
    {
        // 総合スコアは、測っていない種類があると出ない
        var result = Result();
        result.Kinds.RemoveAll(static k => k.Kind == SpeedKind.Media);
        Assert.Null(result.Score());

        var expected = new List<string> { Strings.SpeedCopyHeading };
        expected.AddRange(SpeedReport.ConditionLines(result));
        expected.Add(string.Empty);
        expected.Add(string.Join('\t',
            Strings.SpeedColumnSize,
            Strings.SpeedKindName(SpeedKind.Documents),
            Strings.SpeedKindName(SpeedKind.Media),
            Strings.SpeedKindName(SpeedKind.SmallFiles),
            Strings.SpeedColumnRating));
        foreach (var size in SpeedReport.Sizes)
        {
            var row = SpeedEstimateRow.Of(result, size);
            expected.Add($"{row.Size}\t{row.Documents.Plain}\t-\t{row.SmallFiles.Plain}\t{row.Rating.Text}");
        }

        expected.Add(string.Empty);
        expected.Add(Strings.SpeedNote);

        Assert.Equal(string.Join(Environment.NewLine, expected) + Environment.NewLine, SpeedReport.CopyText(result));
    }

    [Fact]
    public void 総合スコアがあれば最後に添える()
    {
        // 基準の PC と同じ値なら 1,000
        var result = Result();
        result.Kinds = SpeedScore.Baseline.Kinds;
        result.DiskReadBytesPerSecond = SpeedScore.Baseline.DiskReadBytesPerSecond;
        result.DiskWriteBytesPerSecond = SpeedScore.Baseline.DiskWriteBytesPerSecond;

        var text = SpeedReport.CopyText(result);

        Assert.EndsWith(
            Strings.SpeedNote + Environment.NewLine
            + Environment.NewLine
            + Strings.SpeedScoreLine(1000) + Environment.NewLine
            + Strings.SpeedScoreNote + Environment.NewLine,
            text);
    }

    // ---- テスト用のツール ----

    /// <summary>
    /// 100 MB を試した結果。ディスクの速さは測れていないので、見積もりは試した時間に比例する。
    /// 文書と写真や動画は圧縮も展開も 10 秒、小さいファイルは圧縮 20 秒、展開 700 秒。
    /// </summary>
    private static SpeedResult Result() => new()
    {
        MeasuredAt = new DateTime(2026, 12, 1, 9, 30, 0),
        MachineName = "PC-1",
        Cpu = "CPU-X",
        Cores = 8,
        MemoryBytes = 16L << 30,
        Storage = StorageKind.Ssd,
        OnBattery = false,
        Kinds =
        [
            Kind(SpeedKind.Documents, 10, 10),
            Kind(SpeedKind.Media, 10, 10),
            Kind(SpeedKind.SmallFiles, 20, 700),
        ],
    };

    private static SpeedKindResult Kind(SpeedKind kind, double compress, double extract) => new()
    {
        Kind = kind, ContentBytes = Measured, FileCount = 10, ArchiveBytes = Measured / 2,
        CompressSeconds = compress, ExtractSeconds = extract,
    };
}
