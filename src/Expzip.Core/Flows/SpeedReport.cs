using System.Text;
using Expzip.Localization;
using Expzip.Speed;

namespace Expzip.Flows;

/// <summary>
/// ベンチマークの結果の見せ方 (#269、#271、#272、#279)。見積もりの表、測った条件、コピーする文を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。色は持たず、評価 (<see cref="SpeedRating"/>) で渡す。色の名前にするのは画面が受け持つ。
/// 測る場所の選択、ボタンの状態、進み具合、クリップボードも画面が受け持つ。
/// </remarks>
internal static class SpeedReport
{
    /// <summary>見積もりを出す中身の大きさ。100 MB から 1 TB まで。</summary>
    public static IReadOnlyList<long> Sizes { get; } =
        [100L << 20, 1L << 30, 10L << 30, 100L << 30, 1L << 40];

    /// <summary>表の列に並べる種類。</summary>
    public static IReadOnlyList<SpeedKind> Kinds { get; } = [SpeedKind.Documents, SpeedKind.Media, SpeedKind.SmallFiles];

    /// <summary>見積もりの表。<see cref="Sizes"/> の順に 1 行ずつ。</summary>
    public static IReadOnlyList<SpeedEstimateRow> Rows(SpeedResult result)
        => Sizes.Select(size => SpeedEstimateRow.Of(result, size)).ToList();

    /// <summary>測った条件。分からないものは出さない。</summary>
    public static IEnumerable<string> ConditionLines(SpeedResult result)
    {
        yield return Strings.SpeedMeasuredAt(result.MeasuredAt);
        yield return Strings.SpeedMachine(result.MachineName);
        yield return Strings.SpeedCpu(result.Cpu, result.Cores);
        yield return Strings.SpeedMemory(result.MemoryBytes);
        yield return Strings.SpeedStorage(result.Storage, result.Location);

        if (result.OnBattery is { } onBattery)
        {
            yield return Strings.SpeedPower(onBattery);
        }

        yield return Strings.SpeedDisk(result.DiskReadBytesPerSecond, result.DiskWriteBytesPerSecond);
    }

    /// <summary>コピーする文。測った条件、表、注意、総合スコアの順。</summary>
    /// <remarks>表は列をタブで区切る。表計算ソフトに貼れば、そのまま列に分かれる。</remarks>
    public static string CopyText(SpeedResult result)
    {
        var text = new StringBuilder();
        text.AppendLine(Strings.SpeedCopyHeading);
        foreach (var line in ConditionLines(result))
        {
            text.AppendLine(line);
        }

        text.AppendLine();
        text.AppendLine(string.Join('\t',
            new[] { Strings.SpeedColumnSize }
                .Concat(Kinds.Select(Strings.SpeedKindName))
                .Append(Strings.SpeedColumnRating)));
        foreach (var size in Sizes)
        {
            var row = SpeedEstimateRow.Of(result, size);
            text.AppendLine(string.Join('\t',
                row.Size, row.Documents.Plain, row.Media.Plain, row.SmallFiles.Plain, row.Rating.Text));
        }

        text.AppendLine();
        text.AppendLine(Strings.SpeedNote);

        if (result.Score() is { } score)
        {
            text.AppendLine();
            text.AppendLine(Strings.SpeedScoreLine(score));
            text.AppendLine(Strings.SpeedScoreNote);
        }

        return text.ToString();
    }
}

/// <summary>
/// 見積もりの表の 1 行 (#269)。評価は、行の時間の平均で決める (#272)。
/// </summary>
/// <remarks>
/// いちばん遅い時間で決めていたときは、小さいファイル多数の展開 1 つだけで行が「遅い」になり、厳しすぎた。
/// 平均は、圧縮と展開を種類ごとに 1 回ずつ行ったときの、1 回あたりの待ち時間になる。
/// </remarks>
internal sealed record SpeedEstimateRow(
    string Size, SpeedTimeCell Documents, SpeedTimeCell Media, SpeedTimeCell SmallFiles, RatedText Rating, string RowName)
{
    public static SpeedEstimateRow Of(SpeedResult result, long bytes)
    {
        var times = SpeedReport.Kinds.Select(kind => result.Estimate(kind, bytes)).ToList();
        var cells = times.Select(SpeedTimeCell.Of).ToList();
        var size = Strings.SpeedSize(bytes);

        var measured = times.OfType<(TimeSpan Compress, TimeSpan Extract)>().ToList();
        var rating = new RatedText("-", null);
        if (measured.Count > 0)
        {
            var average = SpeedRatings.Of(TimeSpan.FromSeconds(
                measured.Average(static t => (t.Compress.TotalSeconds + t.Extract.TotalSeconds) / 2)));
            rating = new RatedText(Strings.SpeedRatingName(average), average);
        }

        return new SpeedEstimateRow(size, cells[0], cells[1], cells[2], rating,
            Strings.SpeedRowName(size, cells[0].Plain, cells[1].Plain, cells[2].Plain, rating.Text));
    }
}

/// <summary>表の 1 マス。圧縮と展開の時間に、それぞれの評価を添える。</summary>
internal sealed record SpeedTimeCell(string CompressLabel, RatedText Compress, string ExtractLabel, RatedText Extract)
{
    /// <summary>評価を添えない形。コピーと、支援技術が読む行の名前に使う。</summary>
    public string Plain { get; init; } = "-";

    public static SpeedTimeCell Of((TimeSpan Compress, TimeSpan Extract)? time)
    {
        if (time is not { } t)
        {
            return new SpeedTimeCell(string.Empty, new RatedText("-", null), string.Empty, new RatedText(string.Empty, null));
        }

        return new SpeedTimeCell(
            Strings.SpeedCompressLabel,
            new RatedText(Strings.SpeedDuration(t.Compress), SpeedRatings.Of(t.Compress)),
            Strings.SpeedExtractLabel,
            new RatedText(Strings.SpeedDuration(t.Extract), SpeedRatings.Of(t.Extract)))
        {
            Plain = Strings.SpeedCell(t.Compress, t.Extract),
        };
    }
}

/// <summary>評価を添えた字。色は持たない。画面が評価から色の名前を決める。</summary>
/// <param name="Text">出す字。</param>
/// <param name="Rating">評価。評価しないものは <see langword="null"/>。</param>
internal sealed record RatedText(string Text, SpeedRating? Rating);
