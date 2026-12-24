using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 書庫の中の書庫を専用のタブで開き、書き換えた結果を親の書庫へ戻す流れ (#30、#335、#438、#525)。
/// 初めから「名前を付けて保存」だけにするか、保存を押したときにどこへ保存するか、タブを閉じるときに尋ねるか、
/// 親のタブを閉じたときにどのタブを上書き保存できなくするか、終わるときにどの順で戻すかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることと知らせることは <see cref="IUserPrompts"/> に頼む。
/// 親へ書き込むのは <see cref="WriteBackFlow"/> と同じ道で、外のアプリで編集したファイルの書き戻しと変わらない。
/// タブを開く、閉じる、読み直す、保存先を選ぶダイアログ、待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class NestFlow(IUserPrompts prompts)
{
    /// <summary>中の書庫を開く前に、親の書庫との繋がりを作る。</summary>
    /// <remarks>
    /// <para>
    /// 親の書庫のほかの項目と別のパスワードで取り出した書庫は、親へ上書きで保存させない (#438)。
    /// 書き戻しは親の書庫全体を 1 つのパスワードで作り直すので、この項目のパスワードが黙って変わるため。
    /// 親のタブを閉じたときと同じく、「名前を付けて保存」だけにする。
    /// </para>
    /// <para>
    /// 親が書き換えられない書庫 (7z などの形式、自己解凍、分割、名前の読み方を選び直したもの) なら、
    /// 上書きの保存は必ず失敗する (#525)。先に「保存」を出して、押したあとやタブを閉じるときに断らないよう、
    /// 開いた時点で「名前を付けて保存」だけにする。
    /// </para>
    /// </remarks>
    /// <param name="parentPath">親の書庫。</param>
    /// <param name="entry">親の書庫の中の、中の書庫の項目。</param>
    /// <param name="target">中の書庫を取り出した一時ファイル。</param>
    /// <param name="destinationFolder">親の書庫の中で書き戻す先のフォルダー。</param>
    /// <param name="parent">親の書庫のタブで分かっていること。親の書庫を開いていなければ <see langword="null"/>。</param>
    /// <param name="otherPassword">親の書庫のほかの項目と別のパスワードで取り出したか (#438)。</param>
    public static NestOpening Open(
        string parentPath, ArchiveEntry entry, string target, string destinationFolder, WriteTarget? parent, bool otherPassword)
    {
        var nest = new NestSession(parentPath, entry, target, destinationFolder)
        {
            FromChosenNames = parent is { NamesAreDefault: false },
        };

        var parentReadOnly = parent is not { IsEditable: true };

        if (otherPassword || parentReadOnly)
        {
            nest.Orphan();
        }

        var notice = parentReadOnly
            ? Strings.NestParentReadOnly(entry.Name, Path.GetFileName(parentPath))
            : Strings.NestOtherPassword(entry.Name, Path.GetFileName(parentPath));

        return new NestOpening(nest, notice);
    }

    /// <summary>保存を押したときの行き先を決める (#30)。</summary>
    /// <remarks>
    /// 親のタブが閉じられていると上書き保存はできない。別のファイルとして残す。
    /// 書き換わったかどうかは、その場でファイルを見て決める。
    /// </remarks>
    /// <param name="nest">保存する中の書庫。</param>
    public static NestSaveDecision Save(NestSession nest)
    {
        if (nest.Orphaned)
        {
            return new NestSaveDecision(NestSaveNext.SaveAs, null);
        }

        nest.DetectChange();

        return nest.HasPendingChanges
            ? new NestSaveDecision(NestSaveNext.Apply, null)
            : new NestSaveDecision(NestSaveNext.NoChanges, Strings.NestNoChanges);
    }

    /// <summary>親の書庫へ書き戻せたときにステータスバーに出す文。</summary>
    /// <param name="nest">書き戻した中の書庫。</param>
    public static string AppliedStatus(NestSession nest)
        => Strings.NestApplied(nest.EntryPath, Path.GetFileName(nest.ArchivePath));

    /// <summary>「名前を付けて保存」で初めに開くフォルダー。親の書庫の隣。決められなければ <see langword="null"/>。</summary>
    /// <param name="nest">保存する中の書庫。</param>
    public static string? SaveAsFolder(NestSession nest)
    {
        var directory = Path.GetDirectoryName(nest.ArchivePath);
        return string.IsNullOrEmpty(directory) ? null : directory;
    }

    /// <summary>中の書庫を、別のファイルとして保存する (#30)。</summary>
    /// <remarks>
    /// 親のタブが閉じられていると上書き保存はできない。取り出した一時ファイルは
    /// アプリを終えると消えるため、残す手立てとしてこれだけは出しておく。
    /// 失敗しても、上書きを選んだ元のファイルは残る (#320)。
    /// </remarks>
    /// <param name="nest">保存する中の書庫。</param>
    /// <param name="fileName">保存先。</param>
    public static NestSavedAs SaveAs(NestSession nest, string fileName)
    {
        try
        {
            AtomicFile.Copy(nest.TempPath, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            return new NestSavedAs(null, Strings.NestSaveAsFailed(fileName, Strings.Reason(ex)));
        }

        // 書き出した先は親書庫ではないため、未反映のままにしておく理由が無い
        nest.MarkApplied();
        return new NestSavedAs(Strings.NestSavedAs(fileName), null);
    }

    /// <summary>
    /// 中の書庫を親の書庫へ書き戻してよいかを確かめる (#30、#335)。だめなら理由を知らせて false を返す。
    /// </summary>
    /// <remarks>
    /// 親のタブが閉じられていると、パスワードが要るかどうかも分からないまま書き込むことになる。
    /// 名前の読み方を選び直した親へは書き戻さない。読み方が違うと、中の書庫を名前で引き当てられずに別の項目を足してしまう。
    /// </remarks>
    /// <param name="nest">書き戻す中の書庫。</param>
    /// <param name="parent">親の書庫のタブで分かっていること。親のタブが閉じられていれば <see langword="null"/>。</param>
    public bool CanApply(NestSession nest, WriteTarget? parent)
    {
        if (parent is not { } target)
        {
            prompts.Ask(Strings.NestParentClosed(Path.GetFileName(nest.ArchivePath)), PromptButtons.Ok, PromptIcon.Warning);
            return false;
        }

        if (nest.FromChosenNames || !target.NamesAreDefault)
        {
            prompts.Ask(Strings.NamesChosenReadOnly, PromptButtons.Ok, PromptIcon.Information);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 閉じた書庫を親にしているタブを、上書き保存できないようにする (#30)。
    /// </summary>
    /// <param name="tabs">開いているタブ。</param>
    /// <param name="closedPath">閉じた書庫。</param>
    /// <returns>ステータスバーに出す知らせ。対象が無ければ <see langword="null"/>。</returns>
    public static string? MarkOrphans(IEnumerable<OpenTab> tabs, string closedPath)
    {
        string? notice = null;

        foreach (var other in tabs)
        {
            if (other.Nest is not { Orphaned: false } nest
                || !string.Equals(nest.ArchivePath, closedPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            nest.Orphan();
            notice = Strings.NestOrphaned(Path.GetFileName(other.FilePath), Path.GetFileName(closedPath));
        }

        return notice;
    }

    /// <summary>中の書庫のタブを閉じる前に、親へ書き戻していない変更があれば、戻すかを尋ねる (#30)。</summary>
    /// <remarks>
    /// 親のタブが閉じられている場合は尋ねない。戻す先が無いのに尋ねても応えられない (仕様書 4.3節)。
    /// </remarks>
    /// <param name="nest">閉じるタブの、親の書庫との繋がり。ふつうに開いたタブでは <see langword="null"/>。</param>
    public NestCloseNext AskOnClose(NestSession? nest)
    {
        if (nest is not { Orphaned: false })
        {
            return NestCloseNext.Close;
        }

        nest.DetectChange();

        if (!nest.HasPendingChanges)
        {
            return NestCloseNext.Close;
        }

        var answer = prompts.Ask(
            Strings.ConfirmApplyNest(nest.EntryPath, Path.GetFileName(nest.ArchivePath)),
            PromptButtons.YesNoCancel, PromptIcon.Question, PromptAnswer.Yes);

        return answer switch
        {
            PromptAnswer.Cancel => NestCloseNext.Cancel,
            PromptAnswer.Yes => NestCloseNext.Apply,
            _ => NestCloseNext.Close,
        };
    }

    /// <summary>まだ親へ戻していない中の書庫のうち、いちばん内側のもの (#30)。</summary>
    /// <remarks>
    /// 中の書庫のタブは必ず親のタブより後に開かれるため、後ろから探せば
    /// 内側から順に見つかる。内側から戻さないと、外側へ戻す中身が古くなる。
    /// 中の書庫を親へ戻すと、その親の一時ファイルも変わる。何段でも上まで順に戻すので、
    /// 一覧を作り置きせず、戻すたびに呼び直す。
    /// </remarks>
    /// <param name="tabNests">開いているタブの、親の書庫との繋がり。タブの順。ふつうに開いたタブは <see langword="null"/>。</param>
    public static NestSession? InnermostPending(IReadOnlyList<NestSession?> tabNests)
    {
        for (var i = tabNests.Count - 1; i >= 0; i--)
        {
            if (tabNests[i] is not { Orphaned: false } nest)
            {
                continue;
            }

            nest.DetectChange();

            if (nest.HasPendingChanges)
            {
                return nest;
            }
        }

        return null;
    }
}

/// <summary>中の書庫を開く前に作ったもの。</summary>
/// <param name="Session">親の書庫との繋がり。</param>
/// <param name="Notice">
/// 初めから「名前を付けて保存」だけにしたときに、開いたあとでステータスバーに出す知らせ。
/// 出すのは、開いたあとで <see cref="NestSession.Orphaned"/> が立っているときだけ。
/// </param>
internal sealed record NestOpening(NestSession Session, string Notice);

/// <summary>保存を押したときの行き先。</summary>
internal enum NestSaveNext
{
    /// <summary>「名前を付けて保存」で別のファイルとして残す。</summary>
    SaveAs,

    /// <summary>書き換わっていないので、何もしない。</summary>
    NoChanges,

    /// <summary>親の書庫へ書き戻す。</summary>
    Apply,
}

/// <summary>保存を押したときに決めたこと。</summary>
/// <param name="Next">行き先。</param>
/// <param name="Status">ステータスバーに出す文。出さなければ <see langword="null"/>。</param>
internal sealed record NestSaveDecision(NestSaveNext Next, string? Status);

/// <summary>「名前を付けて保存」の結果。</summary>
/// <param name="Status">保存できたときにステータスバーに出す文。保存できなければ <see langword="null"/>。</param>
/// <param name="Failure">保存できなかったときにダイアログに出す文。保存できたら <see langword="null"/>。</param>
internal sealed record NestSavedAs(string? Status, string? Failure);

/// <summary>中の書庫のタブを閉じる前に決めたこと。</summary>
internal enum NestCloseNext
{
    /// <summary>そのまま閉じる。</summary>
    Close,

    /// <summary>閉じない。</summary>
    Cancel,

    /// <summary>親の書庫へ書き戻してから閉じる。書き戻せなければ閉じない。</summary>
    Apply,
}
