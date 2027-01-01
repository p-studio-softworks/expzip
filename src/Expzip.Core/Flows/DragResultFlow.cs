using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ドラッグで取り出した結果から、落とした先へ渡すかと、何を知らせるかを決める流れ (#367、#427、#435、#494、#523)。
/// 取り出す前のパスワードの流れは <see cref="DragPasswordFlow"/>。
/// </summary>
/// <remarks>
/// 画面に依存しない。取り出しは画面のスレッドの外で動くので、状態を持たず、渡された値だけで決める。
/// 知らせることも、ここではしない。画面のスレッドに戻って <see cref="DragReport"/> のとおりに出すこと、
/// 一時フォルダーの後始末、閉じる要求の扱い、覚えているパスワードを忘れることは画面が受け持つ。
/// </remarks>
internal static class DragResultFlow
{
    /// <summary>
    /// 落とした先を待たせたまま取り出すときの上限を、取り出す前に確かめる (#494)。
    /// </summary>
    /// <param name="limit">上限。</param>
    /// <param name="count">選んだ項目の数。</param>
    /// <param name="bytes">書庫に書かれている、選んだ項目の大きさの合計。</param>
    /// <returns>超えていれば、渡さずに知らせること。超えていなければ <see langword="null"/>。</returns>
    public static DragReport? CheckLimit(DragLimit limit, int count, long bytes)
        => count > limit.Files || bytes > limit.Bytes ? TooLarge(limit, count, bytes) : null;

    /// <summary>
    /// 取り出している途中で上限を超えたときの知らせ (#494)。書庫に書かれている大きさが偽りのことがあるので、
    /// 少なくとも上限を 1 MB 超えた大きさとして知らせる。
    /// </summary>
    /// <param name="limit">上限。</param>
    /// <param name="count">選んだ項目の数。</param>
    /// <param name="bytes">書庫に書かれている、選んだ項目の大きさの合計。</param>
    public static DragReport Exceeded(DragLimit limit, int count, long bytes)
        => TooLarge(limit, count, Math.Max(bytes, limit.Bytes + Megabyte));

    /// <summary>取り出す一時フォルダーを作れなかったときの知らせ。</summary>
    public static DragReport NoTempFolder() => ExtractFailed(Strings.TempUnavailable);

    /// <summary>取り出しが例外で止まったときの知らせ。</summary>
    /// <param name="ex">起きた例外。</param>
    public static DragReport Failed(Exception ex) => ExtractFailed(Strings.Reason(ex));

    /// <summary>取り出しの結果から、落とした先へ渡すかを決める。</summary>
    /// <remarks>
    /// 上から順に見て、初めに当たったものだけを知らせる。同じ名前になる項目と取り出せない項目が両方あれば、同じ名前のほうを知らせる。
    /// 取り出さなかったリンクでは止めない (#427)。渡せるものが残らなかったときは <see cref="NothingToDeliver"/> で知らせる。
    /// </remarks>
    /// <param name="extracted">取り出しの結果。中止の例外で止まったなら <see langword="null"/>。</param>
    public static DragReport Judge(ExtractResult? extracted)
    {
        if (extracted is null || extracted.Cancelled)
        {
            return new DragReport(DragNext.Cancelled, Strings.DragCancelled, null);
        }

        // 毎回新しい空の一時フォルダーなので、飛ばした項目も上書きできなかった項目も、書庫の中の同名の衝突 (#427、#435)
        var collided = ExtractMessages.CollidedItems(extracted, withSkipped: true);
        if (collided.Count > 0)
        {
            var preview = string.Join(Environment.NewLine, collided.Take(5).Select(static n => "  " + n));
            var more = collided.Count > 5 ? Strings.More(collided.Count - 5) : string.Empty;
            return CannotStart(new DragNotice(Strings.DragSameTarget(preview, more), PromptIcon.Warning));
        }

        var failures = extracted.FailedExceptLinks();
        if (extracted.Rejected.Count > 0 || failures.Count > 0)
        {
            return CannotStart(new DragNotice(
                Strings.DragNotExtracted(ExtractMessages.DescribeNotExtracted(extracted, failures)), PromptIcon.Warning));
        }

        return new DragReport(DragNext.Deliver, null, null);
    }

    /// <summary>
    /// 取り出せたのに、落とした先へ渡せるものが残らなかったときの知らせ。取り出さなかったリンクだけを選んだときなど (#367)。
    /// </summary>
    /// <param name="extracted">取り出しの結果。</param>
    public static DragReport NothingToDeliver(ExtractResult extracted)
        => CannotStart(LinksNotice(extracted, arrived: false));

    /// <summary>落とした先へ渡したあとに知らせること。リンクのこと (#367)、MotW を保存できなかったこと (#523) の順。</summary>
    /// <remarks>
    /// MotW は、ほかの取り出しと同じく、取り出しは止めずに落とされたあとで 1 回だけ知らせる。
    /// 一時フォルダーのファイルに付かなければ、落とした先にも付かない。
    /// </remarks>
    /// <param name="extracted">取り出しの結果。</param>
    /// <param name="count">渡した項目の数。</param>
    /// <param name="accepted">落とした先が受け取ったか。受け取らなければ、中止と同じ扱いにする。</param>
    public static DragArrival Arrived(ExtractResult extracted, int count, bool accepted)
    {
        if (!accepted)
        {
            return new DragArrival(Strings.DragCancelled, []);
        }

        var notices = new List<DragNotice>(2);
        if (LinksNotice(extracted, arrived: true) is { } links)
        {
            notices.Add(links);
        }

        if (extracted.MarkLost)
        {
            notices.Add(new DragNotice(Strings.DragMarkNotSaved, PromptIcon.Warning));
        }

        return new DragArrival(Strings.DragExtracted(count), notices);
    }

    private const long Megabyte = 1024L * 1024L;

    private static DragReport TooLarge(DragLimit limit, int count, long bytes)
        => new(
            DragNext.Stop, null,
            new DragNotice(
                Strings.DragTooLarge(limit.Files, limit.Bytes / Megabyte, count, bytes / Megabyte), PromptIcon.Information));

    private static DragReport ExtractFailed(string reason)
        => new(DragNext.StopAndReset, null, new DragNotice(Strings.DragExtractFailed(reason), PromptIcon.Warning));

    private static DragReport CannotStart(DragNotice? notice) => new(DragNext.Stop, Strings.DragCannotStart, notice);

    /// <summary>
    /// リンクについての知らせ (#367)。取り出さなかったリンクと、落とした先でリンクではなくなっているかもしれないリンクの名前を挙げ、
    /// 「展開」を案内する。挙げるものが無ければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// ドラッグを始める前には出さない。ドラッグはボタンを押したまま動かしている間に始まるので、
    /// その前にウィンドウを出すとドラッグが途切れる。エクスプローラーが返すコピーか移動かは、
    /// 別のドライブへの移動やエクスプローラー以外へ落としたときに当てにならないので、どちらでも知らせる。
    /// </remarks>
    /// <param name="extracted">取り出しの結果。</param>
    /// <param name="arrived">落とされたか。落とされていなければ、取り出さなかったものだけを挙げる。</param>
    private static DragNotice? LinksNotice(ExtractResult extracted, bool arrived)
    {
        var notTaken = extracted.LinkFailures.Select(static f => $"{ArchiveTreeBuilder.Trim(f.Name)}: {f.Reason}").ToList();
        var created = arrived ? extracted.CreatedLinks.Select(ArchiveTreeBuilder.Trim).ToList() : [];
        return notTaken.Count == 0 && created.Count == 0
            ? null
            : new DragNotice(Strings.DragLinksNotice(List(notTaken), List(created)), PromptIcon.Information);

        static string List(IReadOnlyList<string> lines)
            => string.Join(Environment.NewLine, lines.Take(5).Select(static l => "  " + l))
               + (lines.Count > 5 ? Environment.NewLine + Strings.More(lines.Count - 5) : string.Empty);
    }
}

/// <summary>落とした先を待たせたまま取り出すときの上限 (#494)。</summary>
/// <param name="Files">項目の数。</param>
/// <param name="Bytes">大きさの合計。</param>
internal readonly record struct DragLimit(int Files, long Bytes);

/// <summary>取り出しのあとにすること。</summary>
internal enum DragNext
{
    /// <summary>落とした先へ渡す。知らせることは無い。</summary>
    Deliver,

    /// <summary>渡さない。中止したので、ステータスバーに出すだけにする。</summary>
    Cancelled,

    /// <summary>渡さずに知らせる。閉じる途中なら何も出さない。</summary>
    Stop,

    /// <summary>渡さず、ステータスバーをふだんの文に戻してから知らせる。閉じる途中なら何も出さない。</summary>
    StopAndReset,
}

/// <summary>取り出しの結果から決めたこと。</summary>
/// <param name="Next">次にすること。</param>
/// <param name="Status">
/// ステータスバーに出す文。ほかの処理の最中や、別の書庫を見ているときは出さない。変えなければ <see langword="null"/>。
/// </param>
/// <param name="Notice">ダイアログに出すこと。出さなければ <see langword="null"/>。</param>
internal sealed record DragReport(DragNext Next, string? Status, DragNotice? Notice);

/// <summary>落とした先へ渡したあとに知らせること。</summary>
/// <param name="Status">ステータスバーに出す文。</param>
/// <param name="Notices">ダイアログに、この順で出すこと。受け取られなかったときは空。</param>
internal sealed record DragArrival(string Status, IReadOnlyList<DragNotice> Notices);

/// <summary>ドラッグのダイアログ 1 つ。</summary>
/// <param name="Message">文。</param>
/// <param name="Icon">添える印。</param>
internal sealed record DragNotice(string Message, PromptIcon Icon);
