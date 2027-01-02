using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 書庫の中の項目の名前を変える流れ (#15、#215、#282) と、新しいフォルダーを作る流れ (#50)。
/// 入力された名前を確かめ、空いている名前を選び、暗号化の有無で書き方を選び、結果と失敗の文、読み直したあとに見る場所を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。名前の入力欄、パスワードの用意、作業中の扱い、進み具合と中断、元に戻すの記録、
/// 書き換えと読み直しを待つ (await) のは画面が受け持つ。
/// 名前の確かめは、パスワードを用意する前に行う。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
internal sealed class RenameFlow(PasswordMemory passwords)
{
    /// <summary>入力された名前から、名前を変えるかを決める。</summary>
    /// <param name="target">名前を変える項目。</param>
    /// <param name="text">入力されたもの。</param>
    /// <param name="currentFolder">いま見ているフォルダー。</param>
    public static RenameDecision Decide(RenameTarget target, string text, ArchiveFolder currentFolder)
    {
        var newName = text.Trim();
        if (newName.Length == 0 || string.Equals(newName, target.Name, StringComparison.Ordinal))
        {
            return new RenameDecision(null, null);
        }

        if (Problem(target, newName) is { } problem)
        {
            return new RenameDecision(null, problem);
        }

        var isFolder = target.Folder is not null;
        var oldPath = isFolder ? target.Folder!.FullPath : target.Entry!.FullPath;

        // いま見ているフォルダーではなく、項目が入っているフォルダー。検索の結果 (#215) では違う
        var newPath = PathIn(target.Parent, newName);

        // いま見ているフォルダーそのもの (ツリーで書き換えたとき、#282) なら、新しい名前のフォルダーを見る
        var restore = ReferenceEquals(target.Folder, currentFolder) ? newPath : currentFolder.FullPath;

        return new RenameDecision(
            new RenamePlan(new PathChange(oldPath, newPath, isFolder), isFolder && restore.Length == 0 ? null : restore),
            null);
    }

    /// <summary>入力された名前が書庫内で使えない理由。使えるなら <see langword="null"/>。</summary>
    private static string? Problem(RenameTarget target, string newName)
    {
        // 区切り文字を許すと、名前の変更のつもりが移動になってしまう
        if (newName.IndexOfAny(['/', '\\']) >= 0)
        {
            return Strings.RenameSeparatorNotAllowed;
        }

        if (newName is "." or "..")
        {
            return Strings.RenameReservedName;
        }

        // 書庫に入れられても、展開した先で作れない名前にはしない
        var invalid = newName.IndexOfAny(Path.GetInvalidFileNameChars());
        if (invalid >= 0)
        {
            return Strings.RenameInvalidCharacter(newName[invalid]);
        }

        // 同じフォルダに同じ名前があると、展開時にどちらかが失われる
        return TakenNames(target.Parent, target.Folder, target.Entry).Contains(newName)
            ? Strings.RenameDuplicate(newName)
            : null;
    }

    /// <summary>
    /// フォルダーの直下で使われている名前。フォルダーとファイルを分けず、大文字と小文字の違いは同じ名前とみなす。
    /// </summary>
    /// <param name="folder">見るフォルダー。</param>
    /// <param name="exceptFolder">数えないフォルダー。名前を変える項目自身。</param>
    /// <param name="exceptEntry">数えないファイル。名前を変える項目自身。</param>
    public static IReadOnlySet<string> TakenNames(
        ArchiveFolder folder, ArchiveFolder? exceptFolder = null, ArchiveEntry? exceptEntry = null)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in folder.Folders)
        {
            if (!ReferenceEquals(child, exceptFolder))
            {
                taken.Add(child.Name);
            }
        }

        foreach (var file in folder.Files)
        {
            if (!ReferenceEquals(file, exceptEntry))
            {
                taken.Add(file.Name);
            }
        }

        return taken;
    }

    /// <summary>フォルダーの直下に置いたときの、書庫の中のパス。</summary>
    /// <param name="folder">置くフォルダー。</param>
    /// <param name="name">項目の名前。</param>
    public static string PathIn(ArchiveFolder folder, string name)
        => folder.FullPath.Length == 0 ? name : folder.FullPath + "/" + name;

    /// <summary>
    /// 名前を変える書き換えそのもの。パスワード付きの書庫では、同じパスワードで暗号化して入れ直す (#20)。
    /// 時間がかかるので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="change">変える名前 (<see cref="RenamePlan.Change"/>)。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="progress">進み具合。</param>
    /// <param name="cancellationToken">中断。</param>
    public static RenameResult Write(
        string archivePath, PathChange change, string? password, IProgress<int>? progress, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.Rename(
                archivePath, change.OldPath, change.NewPath, change.IsFolder, progress, cancellationToken)
            : ZipEncryptedWriter.Move(archivePath, [change], password, progress, cancellationToken);

    /// <summary>
    /// 名前を変える書き換えで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.RenameFailed(Strings.Reason(ex));
    }

    /// <summary>名前を変える書き換えの結果から、読み直すかと、ステータスバーに出す文を決める。</summary>
    /// <param name="result">書き換えの結果。</param>
    public static RenameOutcome Judge(RenameResult result)
        => result.Cancelled
            ? new RenameOutcome(Reopen: false, Strings.RenameCancelled)
            : new RenameOutcome(Reopen: true, Strings.RenameDone(result.Renamed));

    /// <summary>
    /// 新しいフォルダーの名前と置き場 (#50)。
    /// エクスプローラーと同じく、同じ名前が既にあれば番号を付けて避ける。
    /// </summary>
    /// <param name="parent">作るフォルダーを入れるフォルダー。</param>
    public static NewFolderPlan PlanFolder(ArchiveFolder parent)
    {
        var taken = TakenNames(parent);
        var name = Strings.NewFolderName;
        for (var number = 2; taken.Contains(name); number++)
        {
            name = $"{Strings.NewFolderName} ({number})";
        }

        return new NewFolderPlan(name, PathIn(parent, name));
    }

    /// <summary>空のフォルダーを作る書き換えそのもの。時間がかかるので、画面のスレッドでは呼ばない。</summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="path">作るフォルダーの、書庫の中のパス (<see cref="NewFolderPlan.Path"/>)。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="cancellationToken">中断用。中断したら書庫は元のまま。</param>
    public static FolderCreation CreateFolder(
        string archivePath, string path, string? password, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.CreateFolder(archivePath, path, cancellationToken)
            : ZipEncryptedWriter.CreateFolder(archivePath, path, password, cancellationToken);

    /// <summary>
    /// フォルダーを作る書き換えで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string CreateFolderFailed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.CreateFolderFailed(Strings.Reason(ex));
    }
}

/// <summary>名前を変える項目。フォルダーかファイルのどちらか。</summary>
/// <param name="Name">今の名前。</param>
/// <param name="Parent">項目が入っているフォルダー。</param>
/// <param name="Folder">フォルダーなら、そのフォルダー。ファイルなら <see langword="null"/>。</param>
/// <param name="Entry">ファイルなら、そのファイル。フォルダーなら <see langword="null"/>。</param>
internal readonly record struct RenameTarget(string Name, ArchiveFolder Parent, ArchiveFolder? Folder, ArchiveEntry? Entry);

/// <summary>入力された名前から決めたこと。どちらも <see langword="null"/> なら、変えるものが無いので何もしない。</summary>
/// <param name="Plan">名前を変えるなら、すること。</param>
/// <param name="Problem">使えない名前なら、ダイアログに出す理由。</param>
internal sealed record RenameDecision(RenamePlan? Plan, string? Problem);

/// <summary>名前の変更ですること。</summary>
/// <param name="Change">書庫の中のパスの付け替え。</param>
/// <param name="Restore">読み直したあとに見るフォルダーのパス。<see langword="null"/> なら書庫のいちばん上。</param>
internal sealed record RenamePlan(PathChange Change, string? Restore);

/// <summary>名前の変更の結果から決めたこと。</summary>
/// <param name="Reopen">書庫が変わったので読み直すか。</param>
/// <param name="Status">ステータスバーに出す文。読み直すときは、読み直したあとに出す。</param>
internal sealed record RenameOutcome(bool Reopen, string Status);

/// <summary>新しいフォルダーの作り方。</summary>
/// <param name="Name">付ける名前。</param>
/// <param name="Path">書庫の中のパス。</param>
internal sealed record NewFolderPlan(string Name, string Path);
