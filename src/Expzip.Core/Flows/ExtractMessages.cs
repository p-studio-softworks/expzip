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
}
