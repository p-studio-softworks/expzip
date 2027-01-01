using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 開いている書庫へ、ディスクのファイルやフォルダーを追加する流れ (#20、#366)。
/// 下見で書庫にある項目との重なりを探し、置き換えるかを尋ね、暗号化の有無で書き方を選び、失敗の文を決める。
/// 追加の結果の文は <see cref="AddMessages"/>、追加する項目どうしの同じ名前の断りは <see cref="SameNames.BeforeAdd"/> が作る。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることは <see cref="IUserPrompts"/> に頼む。
/// パスワードの用意、追加先のフォルダー、作業中の扱い、進み具合と中断、元に戻すの記録、
/// 下見と書き換えと読み直しを待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class AddFlow(PasswordMemory passwords, IUserPrompts prompts)
{
    /// <summary>
    /// 書庫にある項目のパス。ファイルとフォルダーを分けず、大文字と小文字の違いは同じ名前とみなす。
    /// </summary>
    /// <param name="root">書庫のいちばん上のフォルダー。</param>
    public static IReadOnlySet<string> PathsIn(ArchiveFolder root)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(root, paths);
        return paths;
    }

    /// <summary>
    /// 下見。追加しようとしている名前のうち、書庫に既にあるものを返す。
    /// フォルダーの中をたどり、時間がかかることがあるので、画面のスレッドでは呼ばない (#366)。
    /// </summary>
    /// <param name="existing">書庫にある項目のパス (<see cref="PathsIn"/>)。</param>
    /// <param name="sourcePaths">追加するファイルとフォルダー。</param>
    /// <param name="destinationFolder">書庫の中の追加先。</param>
    /// <param name="cancellationToken">中断。</param>
    /// <exception cref="OperationCanceledException">中断したとき。</exception>
    public static IReadOnlyList<string> FindConflicts(
        IReadOnlySet<string> existing, IReadOnlyList<string> sourcePaths, string destinationFolder,
        CancellationToken cancellationToken)
        => ZipArchiveWriter.PlanEntryNames(sourcePaths, destinationFolder, cancellationToken)
            .Where(name => existing.Contains(name.TrimEnd('/')))
            .ToList();

    /// <summary>
    /// 下見で見つかった重なりから、追加を進めるかと、置き換えるかを決める。重なりがある場合だけ尋ねる。無用な確認は挟まない。
    /// </summary>
    /// <param name="conflicts">書庫に既にある名前 (<see cref="FindConflicts"/>)。</param>
    public AddDecision Decide(IReadOnlyList<string> conflicts)
    {
        if (conflicts.Count == 0)
        {
            return new AddDecision(Proceed: true, ReplaceExisting: true);
        }

        var preview = string.Join(Environment.NewLine, conflicts.Take(5).Select(static c => "  " + c));
        var more = conflicts.Count > 5 ? Strings.More(conflicts.Count - 5) : string.Empty;
        var answer = prompts.Ask(
            Strings.ConfirmReplace(conflicts.Count, preview, more), PromptButtons.YesNoCancel, PromptIcon.Question);

        return new AddDecision(Proceed: answer != PromptAnswer.Cancel, ReplaceExisting: answer == PromptAnswer.Yes);
    }

    /// <summary>
    /// 追加の書き換えそのもの。パスワード付きの書庫では、足すものも同じパスワードで暗号化する (#20)。
    /// 時間がかかるので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="sourcePaths">追加するファイルとフォルダー。</param>
    /// <param name="destinationFolder">書庫の中の追加先。</param>
    /// <param name="replaceExisting">同じ名前の項目を置き換えるか。置き換えなければ、書庫にあるものを残す。</param>
    /// <param name="password">書庫のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="progress">進み具合。</param>
    /// <param name="cancellationToken">中断。</param>
    public static AddResult Write(
        string archivePath, IReadOnlyList<string> sourcePaths, string destinationFolder, bool replaceExisting,
        string? password, IProgress<AddProgress>? progress, CancellationToken cancellationToken)
        => password is null
            ? ZipArchiveWriter.Add(
                archivePath, sourcePaths, destinationFolder, replaceExisting, progress, cancellationToken)
            : ZipEncryptedWriter.Add(
                archivePath, sourcePaths, destinationFolder, replaceExisting, password, progress, cancellationToken);

    /// <summary>下見で例外が起きたときの知らせ。まだ書庫を書き換えていないので、覚えているパスワードは忘れない。</summary>
    /// <param name="ex">起きた例外。</param>
    public static string LookFailed(Exception ex) => Strings.AddFailed(Strings.Reason(ex));

    /// <summary>
    /// 追加の書き換えで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.AddFailed(Strings.Reason(ex));
    }

    private static void Collect(ArchiveFolder folder, HashSet<string> into)
    {
        foreach (var file in folder.Files)
        {
            into.Add(file.FullPath);
        }

        foreach (var child in folder.Folders)
        {
            into.Add(child.FullPath);
            Collect(child, into);
        }
    }
}

/// <summary>下見のあとに決めたこと。</summary>
/// <param name="Proceed">追加を進めるか。「キャンセル」なら進めない。</param>
/// <param name="ReplaceExisting">同じ名前の項目を置き換えるか。</param>
internal readonly record struct AddDecision(bool Proceed, bool ReplaceExisting);
