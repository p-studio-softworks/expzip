using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 新しい書庫を作る流れ (#156、#207、#320、#367、#427、#437)。名前と保存先の案を出し、選んだ項目を取り出した結果を見て作るか止めるかを決め、
/// 一時的な名前の書庫に入れたあとで置き換えるかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることと知らせることは <see cref="IUserPrompts"/> に頼む。
/// 保存先を選ぶダイアログ、待っている間の表示、進み具合と中断、取り出しと書き込みを待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class CreateFlow(PasswordMemory passwords, IUserPrompts prompts)
{
    /// <summary>
    /// 落とされたものから作る書庫の名前 (#156)。1 個ならその名前、
    /// 複数ならそれらが入っていたフォルダーの名前にする。
    /// </summary>
    /// <param name="paths">落とされたもの。</param>
    /// <returns>名前の案。名前が無ければ <see langword="null"/> で、既定の名前にする。</returns>
    public static string? SuggestName(IReadOnlyList<string> paths)
    {
        var first = paths[0];

        var name = paths.Count > 1
            ? Path.GetFileName(Path.GetDirectoryName(first))
            : Directory.Exists(first)
                // フォルダーの名前の「.」は拡張子ではないので、そのまま使う
                ? Path.GetFileName(first)
                : Path.GetFileNameWithoutExtension(first);

        // ドライブをそのまま落とした場合など、名前が無ければ既定の名前にする
        return string.IsNullOrEmpty(name) ? null : name + ".zip";
    }

    /// <summary>
    /// 選んだものから作る書庫の名前 (#207)。決め方は落としたとき (#156) と同じで、
    /// 1 個ならその名前、複数ならいまのフォルダーの名前、いちばん上なら書庫の名前にする。
    /// </summary>
    /// <param name="items">選んだ項目。</param>
    /// <param name="currentFolder">いま見ているフォルダー。</param>
    /// <param name="archivePath">選んだ項目が入っている書庫。</param>
    /// <returns>名前の案。名前が無ければ <see langword="null"/> で、既定の名前にする。</returns>
    public static string? SuggestName(IReadOnlyList<NewArchiveItem> items, ArchiveFolder? currentFolder, string archivePath)
    {
        var name = items.Count > 1
            ? currentFolder is { Parent: not null } folder
                ? folder.Name
                : Path.GetFileNameWithoutExtension(archivePath)
            : items[0].Folder is not null
                // フォルダーの名前の「.」は拡張子ではないので、そのまま使う
                ? items[0].Name
                : Path.GetFileNameWithoutExtension(items[0].Name);

        return string.IsNullOrEmpty(name) ? null : name + ".zip";
    }

    /// <summary>
    /// 保存先に同じ名前があれば、エクスプローラーと同じく「 (2)」を付けた名前にする (#207)。
    /// </summary>
    /// <remarks>
    /// 元の書庫の隣に作るので、名前の案が元の書庫そのものと重なることがある
    /// (いちばん上で複数選んだとき)。そのまま出すと、うっかり置き換えを選ばせることになる。
    /// </remarks>
    /// <param name="directory">保存先。</param>
    /// <param name="fileName">名前の案。</param>
    public static string AvoidExistingName(string directory, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var candidate = fileName;

        for (var number = 2; number < 1000 && File.Exists(Path.Combine(directory, candidate)); number++)
        {
            candidate = $"{stem} ({number}){extension}";
        }

        return candidate;
    }

    /// <summary>
    /// 新しい書庫の保存先の初めの案 (#207)。元の書庫の隣にする。
    /// </summary>
    /// <remarks>
    /// 中の書庫のタブでは、親をたどっていちばん外の書庫の隣にする。中の書庫そのものは
    /// 一時ファイルの置き場にあり、そこへ作ると終了時に消えるため。親のタブが先に閉じられて
    /// たどりきれないときは、ダイアログに任せる。
    /// </remarks>
    /// <param name="path">元の書庫。</param>
    /// <param name="nest">元の書庫が中の書庫なら、親の書庫との繋がり。</param>
    /// <param name="tabs">開いているタブ。</param>
    /// <returns>保存先の案。決められなければ <see langword="null"/>。</returns>
    public static string? OutermostArchiveDirectory(string path, NestSession? nest, IReadOnlyList<OpenTab> tabs)
    {
        // 親は必ずタブの中にあるので、タブの数より深くはならない。数えておくのは、
        // 思わぬ繋がりで輪になったときに抜けられるようにするため
        for (var depth = 0; nest is not null && depth < tabs.Count; depth++)
        {
            path = nest.ArchivePath;
            var parentPath = path;
            nest = tabs.FirstOrDefault(
                t => string.Equals(t.FilePath, parentPath, StringComparison.OrdinalIgnoreCase)).Nest;
        }

        var directory = Path.GetDirectoryName(path);
        var temp = Path.TrimEndingDirectorySeparator(TempWorkspace.Root) + Path.DirectorySeparatorChar;
        return directory is null || (directory + Path.DirectorySeparatorChar).StartsWith(
            temp, StringComparison.OrdinalIgnoreCase)
            ? null
            : directory;
    }

    /// <summary>
    /// 選んだ項目を取り出したあと。パスワードが違う項目があれば忘れ (#438)、新しい書庫を作るか止めるかを決める。
    /// </summary>
    /// <remarks>
    /// 取り出せないものが 1 個でもあれば、書庫は作らない。欠けた書庫が黙ってできるより、
    /// 何が取り出せなかったかを伝えて止めるほうがよい。
    /// </remarks>
    /// <param name="archivePath">取り出し元の書庫。</param>
    /// <param name="result">取り出しの結果。</param>
    /// <param name="newArchivePath">
    /// 作ろうとしている新しい書庫のパス。取り出せなかったときの知らせの見出しに、このファイル名を出す。
    /// 取り出し元の書庫の名前を出すと、その書庫が作れなかった (壊れた) ように読めるため (#437)
    /// </param>
    public TakenCheck Taken(string archivePath, ExtractResult result, string newArchivePath)
    {
        // 同じ操作のほかの知らせ (置き換えの確認など) と同じく、パスでなくファイル名を出す
        var newArchiveName = Path.GetFileName(newArchivePath);

        // パスワードが違う項目があれば、次の操作で尋ね直す (#438)
        passwords.ForgetIf(result.PasswordMismatch, archivePath);

        if (result.Cancelled)
        {
            return new TakenCheck(Strings.ExtractOneCancelled, null);
        }

        if (result.Rejected.Count > 0 || result.Failed.Count > 0)
        {
            return new TakenCheck(null, Strings.CreateArchiveFailed(newArchiveName, ExtractMessages.DescribeNotExtracted(result)));
        }

        // 欠けた書庫を黙って作らない。新しい書庫を写しだと思って元を消すと、入らなかった項目が失われる。
        // 取り出し先は新しい空のフォルダーなので、飛ばした項目も上書きできなかった項目も、書庫の中のほかの項目と同じ場所になったもの
        // (同じ名前のファイルどうし、同じ名前のファイルとフォルダー、#427)。理由は一時ファイルの置き場のことになるので出さない
        var collided = ExtractMessages.CollidedItems(result, withSkipped: true);
        if (collided.Count > 0)
        {
            var preview = string.Join(Environment.NewLine, collided.Take(5).Select(static n => "  " + n));
            var more = collided.Count > 5 ? Strings.More(collided.Count - 5) : string.Empty;

            // 数は入らない項目の数。一覧は同じ名前と種類の行をまとめるので、数とは合わないことがある (同じ名前のファイルが 3 個なら、入らないのは 2 個で 1 行)
            return new TakenCheck(null, Strings.CreateArchiveFailed(newArchiveName, Strings.SameTargetNotCopied(
                result.SkippedNames.Count + result.NotReplaced.Count, preview, more)));
        }

        return new TakenCheck(null, null);
    }

    /// <summary>選んだ項目を取り出す途中で例外が起きたときの知らせ (#437)。</summary>
    /// <param name="newArchivePath">作ろうとしている新しい書庫のパス。</param>
    /// <param name="ex">起きた例外。</param>
    public static string TakeFailed(string newArchivePath, Exception ex)
        => Strings.CreateArchiveFailed(Path.GetFileName(newArchivePath), Strings.Reason(ex));

    /// <summary>選んだ項目のうち、取り出し先に取り出せたもののパス。新しい書庫に入れるのは選んだ項目そのもので、フォルダーは中身ごと入る。</summary>
    /// <param name="roots">選んだ項目の書庫の中のパス。</param>
    /// <param name="directory">取り出し先。</param>
    public static string[] TakenPaths(IEnumerable<string> roots, string directory)
        => roots
            .Select(ArchivePath.ToSafeRelativePath)
            .Where(static relative => relative is not null)
            .Select(relative => Path.Combine(directory, relative!))
            .Where(static path => File.Exists(path) || Directory.Exists(path))
            .ToArray();

    /// <summary>書庫の中のフォルダーと、その下のフォルダーを、すべてディスクに作る (#207)。</summary>
    /// <param name="folder">書庫の中のフォルダー。</param>
    /// <param name="directory">取り出し先。</param>
    public static void CreateFolderTree(ArchiveFolder folder, string directory)
    {
        // 置き場の外を指すものは作らない (Zip Slip 対策)。取り出しと同じ判定を使う
        if (ArchivePath.ToSafeRelativePath(folder.FullPath) is { } relative)
        {
            Directory.CreateDirectory(Path.Combine(directory, relative));
        }

        foreach (var child in folder.Folders)
        {
            CreateFolderTree(child, directory);
        }
    }

    /// <summary>
    /// 受け取ったリンクに、新しい書庫の中の名前を付ける (#367)。選んだ項目はそれぞれ新しい書庫のいちばん上に来るので、
    /// その項目の名前から下をそのまま使う。指す先は同じ項目の中にあるので、相対パスは変わらない。
    /// </summary>
    /// <param name="links">取り出しで受け取ったリンク。</param>
    /// <param name="roots">選んだ項目の書庫の中のパス。</param>
    /// <param name="directory">取り出し先。</param>
    public static List<CarriedLink> CarryLinks(IReadOnlyList<CollectedLink> links, IReadOnlyList<string> roots, string directory)
    {
        var carried = new List<CarriedLink>();
        foreach (var link in links)
        {
            foreach (var root in roots)
            {
                if (ArchiveLinks.Canonical(root) is not { } top)
                {
                    continue;
                }

                if (!link.Name.Equals(top, StringComparison.OrdinalIgnoreCase)
                    && !link.Name.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var slash = top.LastIndexOf('/');
                var name = slash < 0 ? link.Name : link.Name[(slash + 1)..];
                carried.Add(new CarriedLink(
                    name, link.Target, link.ToFolder, Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar))));
                break;
            }
        }

        return carried;
    }

    /// <summary>新しい書庫に入れないもの。</summary>
    /// <remarks>
    /// 保存先が追加するフォルダーの中でも、作っている書庫は入れない。
    /// 落としたファイルそのものを保存先に選んだときは、それを入れる。
    /// </remarks>
    /// <param name="path">作る書庫。</param>
    /// <param name="temporary">中身を入れる一時的な名前の書庫。</param>
    /// <param name="sources">入れるファイルとフォルダー。</param>
    public static string[] Exclusions(string path, string temporary, IReadOnlyList<string> sources)
        => sources.Contains(path, StringComparer.OrdinalIgnoreCase)
            ? [temporary]
            : [temporary, path];

    /// <summary>
    /// 一時的な名前の書庫に入れたあとで、作る書庫を置き換えるかを決める (#320)。
    /// 一部を追加できず、保存先に同じ名前のファイルがあれば、置き換えるかを尋ねる。作っている間に同じ書庫をタブで開いていたら置き換えない (#207)。
    /// </summary>
    /// <param name="result">一時的な名前の書庫に入れた結果。</param>
    /// <param name="path">作る書庫。</param>
    /// <param name="openPaths">開いているタブの書庫。尋ねたあとで見る。</param>
    public BuildDecision Decide(AddResult result, string path, IEnumerable<string> openPaths)
    {
        if (result.Cancelled || (result.Added == 0 && result.Failed.Count > 0))
        {
            return new BuildDecision(BuildNext.ShowResult, Asked: false);
        }

        var asked = false;
        if (result.Failed.Count > 0 && File.Exists(path))
        {
            asked = true;
            var preview = string.Join(Environment.NewLine, result.Failed.Take(5).Select(static f => "  " + f.Name));
            var more = result.Failed.Count > 5 ? Strings.More(result.Failed.Count - 5) : string.Empty;

            if (prompts.Ask(
                    Strings.ConfirmReplaceWithFailures(Path.GetFileName(path), result.Failed.Count, preview, more),
                    PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No) != PromptAnswer.Yes)
            {
                return new BuildDecision(BuildNext.Stop, asked);
            }
        }

        // 作っている間に、同じ書庫を開いたかもしれない (#207)
        if (openPaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
        {
            prompts.Ask(Strings.CannotReplaceOpenArchive(Path.GetFileName(path)), PromptButtons.Ok, PromptIcon.Warning);
            return new BuildDecision(BuildNext.Stop, asked);
        }

        return new BuildDecision(BuildNext.Replace, asked);
    }
}

/// <summary>新しい書庫に入れる、選んだ項目。</summary>
/// <param name="Name">項目の名前。</param>
/// <param name="FullPath">書庫の中のパス。</param>
/// <param name="Folder">フォルダーなら、書庫の中のフォルダー。ファイルなら <see langword="null"/>。</param>
internal readonly record struct NewArchiveItem(string Name, string FullPath, ArchiveFolder? Folder);

/// <summary>選んだ項目を取り出した結果から決めたこと。</summary>
/// <param name="CancelledStatus">中断したときにステータスバーに出す文。中断していなければ <see langword="null"/>。</param>
/// <param name="Failure">作らずに止めるときにダイアログに出す文。止めなければ <see langword="null"/>。</param>
internal sealed record TakenCheck(string? CancelledStatus, string? Failure)
{
    /// <summary>新しい書庫を作り続けるか。</summary>
    public bool Proceed => CancelledStatus is null && Failure is null;
}

/// <summary>一時的な名前の書庫に入れたあとですること。</summary>
internal enum BuildNext
{
    /// <summary>追加の結果を知らせて止める。元のファイルは残る。</summary>
    ShowResult,

    /// <summary>何も知らせずに止める。元のファイルは残る。知らせることがあれば、決めるときに知らせてある。</summary>
    Stop,

    /// <summary>作る書庫を置き換える。</summary>
    Replace,
}

/// <summary>一時的な名前の書庫に入れたあとで決めたこと。</summary>
/// <param name="Next">すること。</param>
/// <param name="Asked">置き換えるかを尋ねたか。尋ねたら、置き換えたあとに追加の結果は出さず、外を指すリンクだけを知らせる (#366)。</param>
internal sealed record BuildDecision(BuildNext Next, bool Asked);
