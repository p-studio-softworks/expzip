using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>取り出しの結果を知らせる文の部品。展開の結果と、ドラッグなどで取り出せなかったものの一覧で同じ書き方にする。</summary>
internal static class ExtractMessages
{
    /// <summary>展開しなかった項目 (展開先の外 / リンクの下) を理由ごとに並べる (#402)。</summary>
    /// <param name="message">書き足す先。</param>
    /// <param name="result">取り出しの結果。</param>
    /// <param name="blankLineBefore">前に空の行を入れるか。</param>
    public static void AppendRejected(System.Text.StringBuilder message, ExtractResult result, bool blankLineBefore)
    {
        var items = result.RejectedItems();
        if (items.Count == 0)
        {
            return;
        }

        var outside = items.Where(static r => r.Reason == RejectReason.UnsafePath).Select(static r => r.Name).ToList();
        var underLink = items.Where(static r => r.Reason == RejectReason.UnderLink).Select(static r => r.Name).ToList();

        if (outside.Count > 0)
        {
            if (blankLineBefore)
            {
                message.AppendLine();
            }

            message.AppendLine(Strings.RejectedFilesLine(outside.Count));
            message.AppendLine(Strings.RejectedFilesDetail);
            foreach (var name in outside.Take(5))
            {
                message.AppendLine($"  {name}");
            }

            if (outside.Count > 5)
            {
                message.AppendLine("  " + Strings.More(outside.Count - 5).Trim());
            }
        }

        if (underLink.Count > 0)
        {
            if (blankLineBefore || outside.Count > 0)
            {
                message.AppendLine();
            }

            message.AppendLine(Strings.RejectedUnderLinkLine(underLink.Count));
            message.AppendLine(Strings.RejectedUnderLinkDetail);
            foreach (var name in underLink.Take(5))
            {
                message.AppendLine($"  {name}");
            }

            if (underLink.Count > 5)
            {
                message.AppendLine("  " + Strings.More(underLink.Count - 5).Trim());
            }
        }
    }

    /// <summary>取り出せなかったものの一覧。書き方は展開の結果 (<see cref="ExtractFlow.Summarize"/>) と揃える。</summary>
    /// <param name="result">取り出しの結果。</param>
    /// <param name="failures">並べる失敗した項目。省くと <see cref="ExtractResult.Failed"/> のすべて。ドラッグでは取り出さなかったリンクを除く (#427)。</param>
    public static string DescribeNotExtracted(ExtractResult result, IReadOnlyList<(string Name, string Reason)>? failures = null)
    {
        failures ??= result.Failed;
        var message = new System.Text.StringBuilder();

        AppendRejected(message, result, blankLineBefore: false);

        if (failures.Count > 0)
        {
            message.AppendLine(Strings.NotWrittenFilesLine(failures.Count));
            foreach (var (name, reason) in failures.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }

            if (failures.Count > 5)
            {
                message.AppendLine("  " + Strings.More(failures.Count - 5).Trim());
            }
        }

        return message.ToString().TrimEnd();
    }

    /// <summary>
    /// 同じ名前になって入らない項目の一覧 (#427、#435)。種類を添え、名前と種類の組で重なりを除く。
    /// </summary>
    /// <param name="result">取り出しの結果。</param>
    /// <param name="withSkipped">飛ばした項目も挙げるか。</param>
    public static List<string> CollidedItems(ExtractResult result, bool withSkipped)
        => (withSkipped ? result.SkippedItems() : [])
            .Concat(result.NotReplacedItems())
            .Select(static n => (Name: ArchiveTreeBuilder.Trim(n.Name), n.Kind))
            .Distinct()
            .Select(static n => Strings.ItemWithKind(n.Name, n.Kind))
            .ToList();
}
