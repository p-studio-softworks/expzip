using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 項目を書庫の中の別のフォルダーへ移す流れ (#43、#260、#565)。
/// 動かせる先かを決め、移した先の重なりを確かめ、暗号化の有無で書き方を選び、結果と失敗の文を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。ドラッグの受け取り、パスワードの用意、作業中の扱い、進み具合と中断、元に戻すの記録、
/// 書き換えと読み直しを待つ (await) のは画面が受け持つ。
/// 重なりの確かめは、パスワードを用意したあとに行う。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
internal sealed class MoveFlow(PasswordMemory passwords)
{
    /// <summary>そのフォルダーへ動かせるか。1 個でも動かせない項目があれば、全体を動かさない。</summary>
    /// <param name="items">動かす項目。</param>
    /// <param name="target">移す先のフォルダー。</param>
    public static bool CanMoveTo(IReadOnlyList<MoveItem> items, ArchiveFolder target)
    {
        foreach (var item in items)
        {
            // 元と同じ場所へは動かせない
            var separator = item.Path.LastIndexOf('/');
            var parent = separator < 0 ? string.Empty : item.Path[..separator];
            if (string.Equals(parent, target.FullPath, StringComparison.Ordinal))
            {
                return false;
            }

            // 自分自身や自分の配下には入れられない
            if (item.IsFolder
                && (string.Equals(target.FullPath, item.Path, StringComparison.Ordinal)
                    || target.FullPath.StartsWith(item.Path + "/", StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 書庫の中のパスの付け替えを決める。移した先に同じ名前があると、どちらかが失われるので、先に断る。
    /// 動かす項目どうしに同じ名前があるとき (別々のフォルダーの <c>a/x.txt</c> と <c>b/x.txt</c> など) も、
    /// 移した先で 1 個に重なるので断る (#570)。
    /// </summary>
    /// <remarks>
    /// どちらも、移す先との重なり (<see cref="RenameFlow.TakenNames"/>) と同じく、フォルダーとファイルを分けず、
    /// 大文字と小文字の違いは同じ名前とみなす。両方あるときは、移す先との重なりの文を先に出す。
    /// </remarks>
    /// <param name="items">動かす項目。</param>
    /// <param name="target">移す先のフォルダー。</param>
    public static MovePlan Plan(IReadOnlyList<MoveItem> items, ArchiveFolder target)
    {
        var taken = RenameFlow.TakenNames(target);
        var conflicts = items.Where(item => taken.Contains(item.Name)).Select(static item => item.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sameNames = items.GroupBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1).Select(static group => group.First().Name).ToList();

        var messages = new List<string>(2);
        if (conflicts.Count > 0)
        {
            messages.Add(Strings.MoveConflict(NameList(conflicts)));
        }

        if (sameNames.Count > 0)
        {
            messages.Add(Strings.MoveSameNames(NameList(sameNames)));
        }

        if (messages.Count > 0)
        {
            return new MovePlan([], string.Join(Environment.NewLine + Environment.NewLine, messages));
        }

        return new MovePlan(
            items.Select(item => new PathChange(item.Path, RenameFlow.PathIn(target, item.Name), item.IsFolder)).ToList(),
            null);
    }

    /// <summary>ダイアログに並べる名前。5 個まで並べ、残りの数は言わない。</summary>
    private static string NameList(IEnumerable<string> names)
        => string.Join(Environment.NewLine, names.Take(5).Select(static name => "  " + name));

    /// <summary>
    /// 移す書き換えそのもの。パスワード付きの書庫では、同じパスワードで暗号化して入れ直す (#20)。
    /// 時間がかかるので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="changes">付け替えるパス (<see cref="MovePlan.Changes"/>)。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="progress">進み具合。</param>
    /// <param name="cancellationToken">中断。</param>
    public static RenameResult Write(
        string archivePath, IReadOnlyList<PathChange> changes, string? password,
        IProgress<int>? progress, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.Move(archivePath, changes, progress, cancellationToken)
            : ZipEncryptedWriter.Move(archivePath, changes, password, progress, cancellationToken);

    /// <summary>
    /// 移す書き換えで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.MoveFailed(Strings.Reason(ex));
    }

    /// <summary>移す書き換えの結果から、読み直すかと、ステータスバーに出す文を決める。</summary>
    /// <param name="result">書き換えの結果。</param>
    /// <param name="itemCount">動かした項目の数。フォルダーは中身を数えずに 1 個とする。</param>
    /// <param name="undoable">元に戻すための控えがあるか。</param>
    public static MoveOutcome Judge(RenameResult result, int itemCount, bool undoable)
    {
        if (result.Cancelled)
        {
            return new MoveOutcome(Reopen: false, Strings.MoveCancelled);
        }

        // うっかり落としたときに、戻せることに気付けるようにする (#260)。戻せないときは添えない (#565)
        var moved = Strings.MoveDone(itemCount);
        return new MoveOutcome(Reopen: true, undoable ? Strings.WithUndoHint(moved) : moved);
    }
}

/// <summary>書庫の中で動かす項目。</summary>
/// <param name="Path">書庫の中のパス。</param>
/// <param name="Name">項目の名前。</param>
/// <param name="IsFolder">フォルダーなら true。配下ごと動かす。</param>
internal sealed record MoveItem(string Path, string Name, bool IsFolder);

/// <summary>移動ですること。</summary>
/// <param name="Changes">書庫の中のパスの付け替え。断るときは空。</param>
/// <param name="Conflict">
/// 移す先に同じ名前があるか、動かす項目どうしに同じ名前があって断るときに、ダイアログに出す文。移せるなら <see langword="null"/>。
/// </param>
internal sealed record MovePlan(IReadOnlyList<PathChange> Changes, string? Conflict);

/// <summary>移動の結果から決めたこと。</summary>
/// <param name="Reopen">書庫が変わったので読み直すか。</param>
/// <param name="Status">ステータスバーに出す文。読み直すときは、読み直したあとに出す。</param>
internal sealed record MoveOutcome(bool Reopen, string Status);
