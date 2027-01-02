using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 書庫に追加した結果を知らせる文 (#366)。開いている書庫への追加と、新しい書庫を作るときの両方で使う。
/// </summary>
/// <remarks>
/// 画面に依存しない。ステータスバーとダイアログに出すのは画面が受け持つ。
/// </remarks>
internal static class AddMessages
{
    /// <summary>追加の結果から、ステータスバーに出す文と、ダイアログに出す文を作る。</summary>
    /// <remarks>
    /// うまくいった場合はステータスバーだけにする。ファイルを放り込むたびに
    /// ダイアログを閉じさせるのは邪魔でしかない。伝えることがある場合だけ出す。
    /// </remarks>
    /// <param name="result">追加の結果。</param>
    public static AddReport Summarize(AddResult result)
    {
        if (result.Cancelled)
        {
            return new AddReport(Strings.AddCancelled, Strings.AddCancelledDetail, PromptIcon.Information);
        }

        var status = Strings.AddDone(result.Added + result.Replaced);
        var outside = OutsideLinks(result);
        if (result.Failed.Count == 0 && result.Skipped == 0 && outside is null)
        {
            return new AddReport(status, null, PromptIcon.Information);
        }

        var message = new System.Text.StringBuilder();
        message.AppendLine(Strings.AddedFilesLine(result.Added));

        if (result.Replaced > 0)
        {
            message.AppendLine(Strings.ReplacedFilesLine(result.Replaced));
        }

        if (result.Skipped > 0)
        {
            message.AppendLine(Strings.KeptFilesLine(result.Skipped));
        }

        if (result.Failed.Count > 0)
        {
            message.AppendLine();
            message.AppendLine(Strings.FailedFilesLine(result.Failed.Count));
            foreach (var (name, reason) in result.Failed.Take(5))
            {
                // 使用中などの理由には、足すファイルのパスが入っている。同じパスを 2 回出さない (#572)
                message.AppendLine(reason.Contains(name, StringComparison.OrdinalIgnoreCase)
                    ? "  " + reason
                    : Strings.FailureLine(name, reason));
            }

            if (result.Failed.Count > 5)
            {
                message.AppendLine(Strings.More(result.Failed.Count - 5).TrimStart('\r', '\n'));
            }
        }

        if (outside is not null)
        {
            message.AppendLine();
            message.Append(outside);
        }

        return new AddReport(
            status, message.ToString().TrimEnd(),
            result.Failed.Count > 0 ? PromptIcon.Warning : PromptIcon.Information);
    }

    /// <summary>
    /// 外を指すリンクの知らせ (#366)。外を指すリンクは、指す先のパス (ユーザー名などが入ることがある) がそのまま書庫に入っている。
    /// 名前を挙げて知らせる。無ければ <see langword="null"/>。
    /// </summary>
    /// <param name="result">追加の結果。</param>
    public static string? OutsideLinks(AddResult result)
    {
        var outside = result.Links.Where(static l => l.Outside).ToList();
        if (outside.Count == 0)
        {
            return null;
        }

        var message = new System.Text.StringBuilder();
        message.AppendLine(Strings.LinksAddedLine(result.Links.Count));
        message.AppendLine(Strings.OutsideLinksLine(outside.Count));
        foreach (var link in outside.Take(5))
        {
            message.AppendLine(Strings.LinkLine(link.Name, link.Target));
        }

        if (outside.Count > 5)
        {
            message.AppendLine(Strings.More(outside.Count - 5).TrimStart('\r', '\n'));
        }

        return message.ToString().TrimEnd();
    }
}

/// <summary>追加の結果の知らせ。</summary>
/// <param name="Status">ステータスバーに出す文。</param>
/// <param name="Dialog">ダイアログに出す文。出さなくてよければ <see langword="null"/>。</param>
/// <param name="Icon">ダイアログに添える印。</param>
internal sealed record AddReport(string Status, string? Dialog, PromptIcon Icon);
