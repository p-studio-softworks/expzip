using System.IO;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 末尾が欠けた ZIP の書き直しの流れ (#217)。いつ尋ねるか、何と尋ねるか、書き直し先の名前、結果をどう知らせるかを決める。
/// </summary>
/// <remarks>
/// <para>
/// 画面に依存しない。書き直しそのものは <see cref="ZipSalvage"/> が行う。
/// 待つ所、作業中の扱い、進み具合と中断、ダイアログを出すこと、新しいタブで開くことは画面が受け持つ。
/// </para>
/// <para>
/// 出番は多くないので、メニューには置かず、開けなかったときと検査で切れていると分かったときだけ尋ねる。
/// 元の書庫は上書きせず、隣に別の名前で作る。救えなかったときの手掛かりを残すため。
/// </para>
/// </remarks>
internal static class SalvageFlow
{
    /// <summary>取り戻せなかったファイルを、報告に名前で挙げる数。</summary>
    public const int ShownLosses = 10;

    /// <summary>開けなかったときに、書き直しを尋ねるか。</summary>
    /// <remarks>
    /// 末尾が欠けた ZIP は、断るときに書き直しを提案する。頼まれていない読み直し (<paramref name="quiet"/>) と、
    /// 書庫の中の書庫では尋ねない。
    /// </remarks>
    /// <param name="ex">開けなかった理由。</param>
    /// <param name="path">開こうとした書庫。</param>
    /// <param name="quiet">頼まれていない読み直しか。</param>
    /// <param name="nested">書庫の中の書庫か。</param>
    public static bool OfferOnOpen(Exception ex, string path, bool quiet, bool nested)
        => ex is InvalidDataException && !quiet && !nested && ZipSalvage.LooksTruncated(path);

    /// <summary>開けなかったときに尋ねる文。開けなかったという断りも含む。</summary>
    public static string QuestionOnOpen(string path) => Strings.SalvageOfferOnOpen(path);

    /// <summary>検査で切れていると分かったときに尋ねる文。</summary>
    public static string QuestionAfterInspection => Strings.SalvageOfferAfterInspection;

    /// <summary>書き直しを始める。書き直し先の名前と、書き直している間のステータスバーの文を決める。</summary>
    /// <param name="path">末尾の欠けた書庫。</param>
    public static SalvagePlan Begin(string path)
    {
        var destination = ZipSalvage.SuggestPath(path, Strings.SalvageNameLabel);
        return new SalvagePlan(destination, Path.GetFileName(destination), Strings.Salvaging(Path.GetFileName(path)));
    }

    /// <summary>中断したときのステータスバーの文。</summary>
    public static string CancelledStatus => Strings.SalvageCancelled;

    /// <summary>書けなかったときのダイアログの文。</summary>
    public static string Failed(SalvagePlan plan, Exception ex) => Strings.CreateArchiveFailed(plan.Destination, Strings.Reason(ex));

    /// <summary>書き直しの結果をどう知らせるかを決める。</summary>
    /// <param name="plan">始めるときに決めたもの。</param>
    /// <param name="result">書き直しの結果。</param>
    public static SalvageOutcome Conclude(SalvagePlan plan, SalvageResult result)
    {
        if (result.Recovered == 0)
        {
            return new SalvageOutcome(SalvageConclusion.Nothing, Describe(Strings.SalvageNothing, result), plan.FileName, 0);
        }

        // 書き直した書庫は「正常に見えるが一部が欠けている」ものになる。失ったものはここで知らせる
        var complete = result.Lost.Count == 0 && result.ReachedEnd;
        return new SalvageOutcome(
            complete ? SalvageConclusion.Complete : SalvageConclusion.Partial,
            Describe(Strings.SalvageDone(plan.FileName, result.Recovered), result),
            plan.FileName,
            result.Recovered);
    }

    /// <summary>書き直しの報告に、取り戻せなかったファイルと、切れた所より後ろが分からないことを添える。</summary>
    public static string Describe(string headline, SalvageResult result)
    {
        var paragraphs = new List<string> { headline };

        if (result.Lost.Count > 0)
        {
            var lines = result.Lost.Take(ShownLosses)
                .Select(lost => Strings.FailureLine(
                    ArchiveTreeBuilder.Trim(lost.Name), Strings.SalvageLossReason(lost.Reason)));
            var more = result.Lost.Count > ShownLosses ? Strings.More(result.Lost.Count - ShownLosses) : string.Empty;

            paragraphs.Add(Strings.SalvageLostHeader + Environment.NewLine
                           + string.Join(Environment.NewLine, lines) + more);
        }

        if (!result.ReachedEnd)
        {
            paragraphs.Add(Strings.SalvageRestUnknown);
        }

        return string.Join(Environment.NewLine + Environment.NewLine, paragraphs);
    }
}

/// <summary>書き直しを始めるときに決めたもの。</summary>
/// <param name="Destination">書き直し先。元の書庫の隣の、まだ無い名前。</param>
/// <param name="FileName">書き直し先のファイル名。</param>
/// <param name="Status">書き直している間のステータスバーの文。</param>
internal sealed record SalvagePlan(string Destination, string FileName, string Status);

/// <summary>書き直しの結果の種類。</summary>
internal enum SalvageConclusion
{
    /// <summary>1 個も取り戻せなかった。何も作っていない。</summary>
    Nothing,

    /// <summary>全部取り戻せた。</summary>
    Complete,

    /// <summary>一部だけ取り戻せた。取り戻せなかったものがあるか、切れた所より後ろが分からない。</summary>
    Partial,
}

/// <summary>書き直しの結果の知らせ方。</summary>
/// <param name="Conclusion">結果の種類。</param>
/// <param name="Message">ダイアログに出す文。</param>
/// <param name="FileName">書き直し先のファイル名。</param>
/// <param name="Recovered">新しい書庫に入れたファイルの数。</param>
internal sealed record SalvageOutcome(SalvageConclusion Conclusion, string Message, string FileName, int Recovered)
{
    /// <summary>注意として出すか。全部取り戻せたときだけ、お知らせとして出す。</summary>
    public bool Warning => Conclusion != SalvageConclusion.Complete;

    /// <summary>書き直した書庫を開くか。1 個も取り戻せなければ何も作っていないので開かない。</summary>
    public bool Open => Conclusion != SalvageConclusion.Nothing;

    /// <summary>書き直した書庫を新しいタブで開けたときのステータスバーの文。開き終えてから作る。</summary>
    public string OpenedStatus() => Strings.SalvageDoneStatus(FileName, Recovered);
}
