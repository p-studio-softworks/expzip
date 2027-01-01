using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 項目を書庫から削除する流れ (#260、#565)。
/// 何を消すかと確認の文を決め、控えが無いときはもう一度尋ね、暗号化の有無で書き方を選び、結果と失敗の文を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることは <see cref="IUserPrompts"/> に頼む。
/// パスワードの用意、作業中の扱い、中断、元に戻すの記録、結果を出すこと、書き換えと読み直しを待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class DeleteFlow(PasswordMemory passwords, IUserPrompts prompts)
{
    /// <summary>消すものと、確認の文を決める。消すものを取り違えないよう、何がいくつ消えるかを示す。</summary>
    /// <param name="items">選んだ項目。一覧の順。</param>
    public static DeletePlan Plan(IReadOnlyList<DeleteItem> items)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var folders = new List<string>();
        var affected = 0;

        foreach (var item in items)
        {
            if (item.Entry is not null)
            {
                files.Add(item.Entry.SourceName);
                affected++;
            }
            else if (item.Folder is not null)
            {
                folders.Add(item.Folder.FullPath);
                affected += CountFilesUnder(item.Folder);
            }
        }

        var preview = string.Join(Environment.NewLine, items.Take(5).Select(static i => "  " + i.Name));
        var more = items.Count > 5 ? Strings.More(items.Count - 5) : string.Empty;
        var detail = folders.Count > 0 ? Strings.DeleteFolderDetail(affected) : string.Empty;

        return new DeletePlan(files, folders, Strings.ConfirmDelete(items.Count, preview, more, detail));
    }

    /// <summary>
    /// 削除してよいかを尋ねる。削除は Ctrl+Z で戻せる (#260)。
    /// 戻せないときは、書き換える前にもう一度尋ねる (<see cref="ConfirmWithoutUndo"/>)。
    /// </summary>
    /// <param name="plan">消すものと確認の文。</param>
    public bool Confirm(DeletePlan plan)
        => prompts.Ask(plan.Question, PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No) == PromptAnswer.Yes;

    /// <summary>
    /// 元に戻せない削除を続けるかを尋ねる (#565)。ウィンドウを閉じる要求や中止が既に来ていれば、尋ねずにやめる。
    /// </summary>
    /// <remarks>
    /// 書庫を取っておけなかった (大きすぎてコピーできないなど) ときに、書き換える前に呼ぶ。
    /// 最初の確認では戻せる前提で尋ねているため。
    /// </remarks>
    /// <param name="stopping">ウィンドウを閉じる要求か中止が来ているか。</param>
    public bool ConfirmWithoutUndo(bool stopping)
        => !stopping
            && prompts.Ask(
                Strings.ConfirmDeleteWithoutUndo, PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No) == PromptAnswer.Yes;

    /// <summary>
    /// 削除の書き換えそのもの。パスワード付きの書庫では、残す項目を同じパスワードで暗号化して入れ直す (#20)。
    /// 時間がかかるので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="plan">消すもの。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="cancellationToken">中断。</param>
    public static DeleteResult Write(
        string archivePath, DeletePlan plan, string? password, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.Delete(archivePath, plan.Files, plan.Folders, cancellationToken)
            : ZipEncryptedWriter.Delete(archivePath, plan.Files, plan.Folders, password, cancellationToken);

    /// <summary>
    /// 削除の書き換えで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.DeleteFailed(Strings.Reason(ex));
    }

    /// <summary>削除の書き換えの結果から、ステータスバーとダイアログに出す文を決める。</summary>
    /// <param name="result">書き換えの結果。</param>
    /// <param name="undoable">元に戻すための控えがあるか。</param>
    public static DeleteOutcome Judge(DeleteResult result, bool undoable)
    {
        if (result.Cancelled)
        {
            return new DeleteOutcome(Strings.DeleteCancelled, Strings.DeleteCancelledDetail);
        }

        // うっかり消したときに、戻せることに気付けるようにする (#260)。戻せないときは添えない (#565)
        var deleted = Strings.DeleteDone(result.Deleted);
        return new DeleteOutcome(undoable ? Strings.WithUndoHint(deleted) : deleted, null);
    }

    private static int CountFilesUnder(ArchiveFolder folder)
        => folder.Files.Count + folder.Folders.Sum(CountFilesUnder);
}

/// <summary>削除のために選んだ項目。</summary>
/// <param name="Name">一覧に出ている名前。</param>
/// <param name="Entry">ファイル。フォルダーなら <see langword="null"/>。</param>
/// <param name="Folder">フォルダー。配下ごと消す。</param>
internal sealed record DeleteItem(string Name, ArchiveEntry? Entry, ArchiveFolder? Folder);

/// <summary>削除ですること。</summary>
/// <param name="Files">消すファイルの、書庫に書かれている名前。</param>
/// <param name="Folders">消すフォルダーの、書庫の中のパス。</param>
/// <param name="Question">確認の文。</param>
internal sealed record DeletePlan(IReadOnlySet<string> Files, IReadOnlyList<string> Folders, string Question);

/// <summary>削除の結果から決めたこと。</summary>
/// <param name="Status">ステータスバーに出す文。削除できたら、読み直したあとにも出し直す。</param>
/// <param name="CancelledDetail">中断したときにダイアログに出す文。削除できたら <see langword="null"/>。</param>
internal sealed record DeleteOutcome(string Status, string? CancelledDetail);
