using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 書庫の中のファイルを取り出して編集したものを、書庫へ書き戻す流れ (#16、#30、#442、#463)。
/// 外のアプリで編集したファイルの書き戻しも、中の書庫の保存も、ここを通る。
/// 取り出したファイルを見張るかを決め、保存されたら書き戻してよいかを確かめて尋ね、
/// 暗号化の有無で書き方を選び、古い名前の項目を消し、失敗したときの文を作る。
/// 終わるときに、書き戻していない編集をどうするかも尋ねる。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることと知らせることは <see cref="IUserPrompts"/> に頼む。
/// 保存されたかの見張り、書き戻す前の読み直し、パスワードの用意、作業中の扱い、元に戻すの記録、進み具合と中断、書き込みを待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class WriteBackFlow(PasswordMemory passwords, IUserPrompts prompts)
{
    /// <summary>取り出して外のアプリで開いたファイルを、保存されるまで見張るかを決める。</summary>
    /// <param name="name">開いたファイルの名前。</param>
    /// <param name="format">書庫の形式。</param>
    /// <param name="isEditable">書き換えられる書庫か。</param>
    /// <param name="otherPassword">書庫のほかの項目と別のパスワードで取り出したか。</param>
    public static WatchDecision DecideWatch(string name, ArchiveFormat format, bool isEditable, bool otherPassword)
    {
        // 書き戻せない形式では見張らない。尋ねても応えられない (#19)
        if (!isEditable)
        {
            return new WatchDecision(Watch: false, Strings.OpenedReadOnly(name, ArchiveFormats.DisplayName(format)));
        }

        // 書庫のほかの項目と別のパスワードで取り出したものは見張らない (#438)
        if (otherPassword)
        {
            return new WatchDecision(Watch: false, Strings.OpenedOtherPassword(name));
        }

        return new WatchDecision(Watch: true, Strings.OpenedWatching(name));
    }

    /// <summary>
    /// 保存された編集を、書庫に反映するかを尋ねる (#16)。
    /// 書き戻せるかを先に確かめ、書き戻せなければ理由だけを知らせて尋ねない (#463)。
    /// </summary>
    /// <param name="session">保存された編集。</param>
    /// <param name="open">書き戻す先の書庫のタブ。開いていなければ <see langword="null"/>。</param>
    /// <returns>反映するなら true。</returns>
    public bool ConfirmApply(EditSession session, WriteTarget? open)
        => CanWriteBack(session, open)
            && prompts.Ask(
                Strings.ConfirmApplyEdit(session.EntryPath), PromptButtons.YesNo, PromptIcon.Question, PromptAnswer.Yes)
                == PromptAnswer.Yes;

    /// <summary>
    /// 書き戻す先の書庫のタブが開いていて書き換えられるかを確かめる (#463)。
    /// タブが閉じられている、名前の読み方を選び直している、または読み取りのみなら、理由を知らせて false を返す。
    /// </summary>
    /// <param name="session">書き戻す編集。</param>
    /// <param name="open">書き戻す先の書庫のタブ。開いていなければ <see langword="null"/>。</param>
    public bool CanWriteBack(EditSession session, WriteTarget? open)
    {
        if (open is not { } target)
        {
            prompts.Ask(
                Strings.ApplyEditArchiveClosed(session.EntryPath, Path.GetFileName(session.ArchivePath)),
                PromptButtons.Ok, PromptIcon.Warning);
            return false;
        }

        if (!target.NamesAreDefault)
        {
            prompts.Ask(Strings.NamesChosenReadOnly, PromptButtons.Ok, PromptIcon.Information);
            return false;
        }

        if (!target.IsEditable)
        {
            prompts.Ask(
                Strings.ApplyEditReadOnly(session.EntryPath, Path.GetFileName(session.ArchivePath)),
                PromptButtons.Ok, PromptIcon.Warning);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 書き戻しの書き換えそのもの。追加と同じ経路を通す。パスワード付きの書庫では、同じパスワードで暗号化して入れる (#20)。
    /// 時間がかかるので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <remarks>
    /// 取り出したときのパスをそのまま使っているので、追加先フォルダを指定すれば元のエントリを置き換える形になる。
    /// </remarks>
    /// <param name="session">書き戻す編集。</param>
    /// <param name="password">書き戻す先の書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="progress">進み具合。</param>
    /// <param name="cancellationToken">中断。</param>
    public static AddResult Write(
        EditSession session, string? password, IProgress<AddProgress>? progress, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.Add(
                session.ArchivePath, [session.TempPath], session.DestinationFolder,
                replaceExisting: true, progress, cancellationToken)
            : ZipEncryptedWriter.Add(
                session.ArchivePath, [session.TempPath], session.DestinationFolder,
                replaceExisting: true, password, progress, cancellationToken);

    /// <summary>
    /// 書き戻しの書き換えで例外が起きたときの知らせ。書き換えで読めずに止まったなら、覚えているパスワードを忘れる。
    /// </summary>
    /// <param name="session">書き戻す編集。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(EditSession session, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, session.ArchivePath);

        // 書庫に読めない項目 (パスワードが合わない、壊れている、方式に対応していない) があると、
        // 何度反映しても同じところで止まる。編集した内容を別に残すよう案内する (#442)
        var reason = Strings.Reason(ex);
        if (ex is RewriteReadException)
        {
            reason += Environment.NewLine + Environment.NewLine
                + (session is NestSession ? Strings.NestSaveAsInstead : Strings.ApplyEditKeepElsewhere);
        }

        return Strings.ApplyEditFailed(session.EntryPath, reason);
    }

    /// <summary>書き戻しの書き換えの結果から、書き戻せたかを決める。</summary>
    /// <param name="session">書き戻す編集。</param>
    /// <param name="result">書き換えの結果。</param>
    public static WriteBackOutcome Judge(EditSession session, AddResult result)
    {
        if (result.Cancelled)
        {
            return new WriteBackOutcome(Strings.ApplyEditCancelled, null);
        }

        if (result.Failed.Count > 0)
        {
            return new WriteBackOutcome(null, Strings.ApplyEditFailed(session.EntryPath, result.Failed[0].Reason));
        }

        return new WriteBackOutcome(null, null);
    }

    /// <summary>
    /// 書き戻したあとで消す、古い名前の項目。消さなくてよければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 書き戻したエントリ名は区切りを `/` に正規化した形になる。DOS時代の
    /// ツールが書いた `\` 区切りの書庫では元のエントリが別物として残るため、
    /// その場合だけ消しておく。放っておくと同じファイルが二重に見える。
    /// </remarks>
    /// <param name="session">書き戻した編集。</param>
    public static string? StaleName(EditSession session)
    {
        var written = session.DestinationFolder.Length == 0
            ? session.Name
            : session.DestinationFolder + "/" + session.Name;

        return string.Equals(written, session.SourceName, StringComparison.Ordinal) ? null : session.SourceName;
    }

    /// <summary>古い名前の項目を消す。時間がかかるので、画面のスレッドでは呼ばない。消せなくても知らせない。</summary>
    /// <param name="archivePath">書き戻した書庫。</param>
    /// <param name="stale">古い名前の項目 (<see cref="StaleName"/>)。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    public static void DeleteStale(string archivePath, string stale, string? password)
    {
        try
        {
            if (password is null)
            {
                ZipArchiveWriter.Delete(
                    archivePath, new HashSet<string>(StringComparer.Ordinal) { stale }, [], CancellationToken.None);
            }
            else
            {
                ZipEncryptedWriter.Delete(
                    archivePath, new HashSet<string>(StringComparer.Ordinal) { stale }, [], password, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidDataException or ArgumentException
                                   or NotSupportedException or NotImplementedException)
        {
            // 消せなくても書き戻し自体は済んでいる。二重に見えるだけで中身は無事
        }
    }

    /// <summary>
    /// まだ書庫に反映していない編集があれば、終わる前に尋ねる (#16)。中の書庫は、親のタブが開いているものだけを尋ねる (#30)。
    /// </summary>
    /// <remarks>
    /// 中の書庫が書き換わったかどうかは、その場で見れば分かる。書き換えたのは
    /// Expzip 自身なので、外のアプリのように見張り続ける必要がない (#30)。
    /// </remarks>
    /// <param name="tabNests">開いているタブの、親の書庫との繋がり。タブの順。ふつうに開いたタブは <see langword="null"/>。</param>
    /// <param name="edits">外のアプリで編集しているファイル。</param>
    public PendingDecision ConfirmPending(IEnumerable<NestSession?> tabNests, IEnumerable<EditSession> edits)
    {
        var nests = new List<NestSession>();

        foreach (var tabNest in tabNests)
        {
            if (tabNest is { Orphaned: false } nest)
            {
                nest.DetectChange();

                if (nest.HasPendingChanges)
                {
                    nests.Add(nest);
                }
            }
        }

        var pending = edits.Where(static s => s.HasPendingChanges).ToList();

        if (pending.Count == 0 && nests.Count == 0)
        {
            return new PendingDecision(PendingNext.Close, []);
        }

        var names = string.Join(
            Environment.NewLine,
            pending.Select(static s => Strings.Bullet + s.EntryPath)
                .Concat(nests.Select(static n => Strings.Bullet + n.EntryPath)));
        var answer = prompts.Ask(
            Strings.ConfirmPendingEdits(names), PromptButtons.YesNoCancel, PromptIcon.Warning, PromptAnswer.Yes);

        if (answer == PromptAnswer.Cancel)
        {
            return new PendingDecision(PendingNext.Stay, []);
        }

        if (answer == PromptAnswer.No)
        {
            // 破棄して閉じる。以降は聞き直さない
            foreach (var session in pending.Concat<EditSession>(nests))
            {
                session.MarkApplied();
            }

            return new PendingDecision(PendingNext.Close, []);
        }

        // 反映してから閉じる。中の書庫は、外のアプリで編集したものを書き戻したあとで、内側から順に戻す (NestFlow.InnermostPending)
        return new PendingDecision(PendingNext.Apply, pending);
    }
}

/// <summary>書き戻す先の書庫の、開いているタブで分かっていること。</summary>
/// <param name="NamesAreDefault">名前の読み方を選び直していないか (#335)。</param>
/// <param name="IsEditable">書き換えられる書庫か。</param>
internal readonly record struct WriteTarget(bool NamesAreDefault, bool IsEditable)
{
    /// <summary>開いている書庫の中身から作る。</summary>
    /// <param name="contents">開いている書庫の中身。</param>
    public static WriteTarget From(ArchiveContents contents) => new(contents.Names.IsDefault, contents.IsEditable);
}

/// <summary>取り出したファイルを開いたときに決めたこと。</summary>
/// <param name="Watch">保存されるまで見張るか。</param>
/// <param name="Status">開けたときにステータスバーに出す文。</param>
internal readonly record struct WatchDecision(bool Watch, string Status);

/// <summary>書き戻しの書き換えの結果から決めたこと。</summary>
/// <param name="CancelledStatus">中断したときにステータスバーに出す文。中断していなければ <see langword="null"/>。</param>
/// <param name="Failure">書き戻せなかったときにダイアログに出す文。書き戻せたら <see langword="null"/>。</param>
internal sealed record WriteBackOutcome(string? CancelledStatus, string? Failure)
{
    /// <summary>書き戻せたか。</summary>
    public bool Written => CancelledStatus is null && Failure is null;
}

/// <summary>終わる前に、書き戻していない編集をどうするか。</summary>
internal enum PendingNext
{
    /// <summary>そのまま閉じる。書き戻していない編集が無いか、破棄すると答えた。</summary>
    Close,

    /// <summary>閉じない。</summary>
    Stay,

    /// <summary>書き戻してから閉じる。</summary>
    Apply,
}

/// <summary>終わる前に決めたこと。</summary>
/// <param name="Next">すること。</param>
/// <param name="Pending">書き戻す、外のアプリで編集したファイル。中の書庫は入れない。</param>
internal sealed record PendingDecision(PendingNext Next, IReadOnlyList<EditSession> Pending);
