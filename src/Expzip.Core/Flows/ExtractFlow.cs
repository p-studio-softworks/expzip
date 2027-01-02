using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 展開の流れ (#47、#48、#353、#372、#529)。展開先を尋ね、同じ名前とリンクを調べて確かめ、何を置き換えるかを決める。
/// 展開のあとは、パスワードが違う項目があれば忘れ、結果の知らせを作る。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることと知らせることは <see cref="IUserPrompts"/> に頼む。
/// 何を展開するか (選んだ項目、取り除く親)、待っている間の表示、進み具合やステータスバーの更新は画面が受け持つ。
/// 時間のかかる処理を待つ (await) のも画面に任せ、ここには待たずに決める部分だけを置く。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
internal sealed class ExtractFlow(PasswordMemory passwords, IUserPrompts prompts)
{
    /// <summary>展開先を尋ねる。</summary>
    /// <param name="title">展開先を選ぶ画面の題。</param>
    /// <returns>展開先。取り消されたら <see langword="null"/> で、展開しない。</returns>
    public string? ChooseDestination(string title) => prompts.ChooseFolder(title);

    /// <summary>
    /// 展開先に同じ名前のものと、外へつながるリンクがあるかを調べる。ファイルを読むので、画面のスレッドでは呼ばない。
    /// </summary>
    /// <remarks>
    /// 本当に同じ名前があるときだけ確認する。展開先に何か入っているだけで
    /// 尋ねるのは、関係のないファイルを見て驚かせるだけになる (#48)。
    /// 待つ (await) のは呼ぶ側に任せる。ここで待つと、画面の側で続きが動くまでの順番が今までと変わるため。
    /// </remarks>
    /// <param name="target">展開するもの。</param>
    /// <param name="destination">展開先。</param>
    public static ExtractScan Scan(ExtractTarget target, string destination)
    {
        try
        {
            var (files, folders) = EntrySelection.NamesIn(target.Root, target.Selection, target.Sequence);
            List<LeavingLink> links;
            try
            {
                links = ArchiveExtractor.FindLinksLeaving(files, destination, target.BasePath, folders);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 調べられなければ尋ねない。前からあるリンクはそのまま通る (#329) ので、今までと同じ動きになる
                links = [];
            }

            return new ExtractScan(ArchiveExtractor.FindConflicts(files, destination, target.BasePath, folders), links);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 調べられなくても、確認に挙げていないファイルは展開で置き換えない
            return new ExtractScan([], []);
        }
    }

    /// <summary>
    /// 同じ名前のものと外へつながるリンクを確かめ、何を置き換えるかを決める。
    /// </summary>
    /// <param name="destination">展開先。</param>
    /// <param name="conflicts">展開先に同じ名前のものがある項目。</param>
    /// <param name="leaving">展開先の中に前からあって、外へつながるリンク。</param>
    /// <returns>展開先と、置き換えるもの。取り消されたら <see langword="null"/>。</returns>
    public ExtractPlan? Decide(string destination, IReadOnlyList<ExtractConflict> conflicts, IReadOnlyList<LeavingLink> leaving)
    {
        // 展開先の中に前からあるリンクが、展開先の外へつながっていれば、書き込む前に知らせる (#529)。
        // 意図して置いたリンクは使えるように通す (#329) が、外へ書くことは黙ってしない。
        // 初めに選ばれているのは「いいえ」。見ないで Enter キーを押しても、外へは書かない
        if (leaving.Count > 0)
        {
            var destinationRoot = Path.GetFullPath(destination);
            var preview = string.Join(Environment.NewLine, leaving.Take(5)
                .Select(l => Strings.LinkLeavingLine(Path.GetRelativePath(destinationRoot, l.Link), l.Target)));
            var more = leaving.Count > 5 ? Strings.More(leaving.Count - 5) : string.Empty;

            var go = prompts.Ask(
                Strings.ConfirmLinksLeaving(leaving.Count, preview, more),
                PromptButtons.YesNo, PromptIcon.Warning, PromptAnswer.No);
            if (go != PromptAnswer.Yes)
            {
                return null;
            }
        }

        // 置き換えるのは、確認に挙げて「はい」と答えたファイルだけ (#353)。何も挙がらなければ何も置き換えない
        var overwrite = ExtractOverwrite.Only([]);
        IReadOnlySet<string> declined = new HashSet<string>(StringComparer.Ordinal);
        // 同じ名前のものがあれば、必ず確認を出す。置き換えられないもの (フォルダーやファイルを消すことになるもの) も、
        // 同じ確認の中に分けて挙げる (#372)
        var replaceable = conflicts.Where(static c => c.Block is null)
            .OrderByDescending(static c => c.IsProtected).ToList();
        var blocked = conflicts.Where(static c => c.Block is not null).ToList();

        if (conflicts.Count > 0)
        {
            var destinationRoot = Path.GetFullPath(destination);
            string Relative(ExtractConflict c) => Path.GetRelativePath(destinationRoot, c.Target);

            var blockedText = blocked.Count == 0
                ? null
                : Strings.ConfirmOverwriteBlocked(
                    blocked.Count,
                    string.Join(Environment.NewLine, blocked.Take(5).Select(c => "  " + Relative(c))),
                    blocked.Count > 5 ? Strings.More(blocked.Count - 5) : string.Empty);

            PromptAnswer answer;
            if (replaceable.Count == 0)
            {
                // 置き換えるものが無い。残りを展開するかだけを尋ねる
                answer = prompts.Ask(
                    Strings.ConfirmExtractWithBlocked(blockedText!),
                    PromptButtons.YesNo, PromptIcon.Question, PromptAnswer.Yes);
                if (answer != PromptAnswer.Yes)
                {
                    return null;
                }
            }
            else
            {
                // 読み取り専用・隠し・システムのファイルは、「ほか N 個」に紛れないよう、先に名前を属性付きで出す (#372)。
                // 多すぎるとダイアログが画面に収まらないので名前は 20 個までにし、残りは種類を添えて数を出す
                var protectedOnes = replaceable.Where(static c => c.IsProtected).ToList();
                var plainOnes = replaceable.Where(static c => !c.IsProtected).ToList();
                var shown = protectedOnes.Take(20).Concat(plainOnes.Take(5)).ToList();
                var preview = string.Join(Environment.NewLine,
                    shown.Select(c => "  " + Relative(c) + Strings.AttributeTags(c.Attributes)));
                var more = (protectedOnes.Count > 20 ? Strings.MoreProtected(protectedOnes.Count - 20) : string.Empty)
                           + (plainOnes.Count > 5 ? Strings.More(plainOnes.Count - 5) : string.Empty);
                var question = Strings.ConfirmOverwrite(replaceable.Count, preview, more);

                // 初めに選ばれているのは「いいえ」。見ないで Enter キーを押しても置き換えない (#358、自己解凍書庫と揃える)
                answer = prompts.Ask(
                    blockedText is null ? question : Strings.ConfirmOverwriteAndBlocked(question, blockedText),
                    PromptButtons.YesNoCancel,
                    PromptIcon.Question,
                    PromptAnswer.No);

                if (answer == PromptAnswer.Cancel)
                {
                    return null;
                }

                if (answer == PromptAnswer.Yes)
                {
                    overwrite = ExtractOverwrite.Only(replaceable.Select(static c => c.Target));
                }
                else
                {
                    declined = replaceable.Select(static c => c.Name).ToHashSet(StringComparer.Ordinal);
                }
            }
        }

        return new ExtractPlan(destination, overwrite, declined);
    }

    /// <summary>
    /// 展開のあと。パスワードが違う項目があれば忘れ (#438)、結果の知らせを作る。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="result">展開の結果。</param>
    /// <param name="destination">展開先。</param>
    /// <param name="declined">上書きの確認で「いいえ」と答えた項目。飛ばしても知らせない。</param>
    public ExtractSummary Complete(string archivePath, ExtractResult result, string destination, IReadOnlySet<string> declined)
    {
        // パスワードが違う項目があれば、次の操作で尋ね直す (#438)
        passwords.ForgetIf(result.PasswordMismatch, archivePath);

        return Summarize(result, destination, declined);
    }

    /// <summary>展開の結果の知らせ。</summary>
    /// <param name="result">展開の結果。</param>
    /// <param name="destination">展開先。</param>
    /// <param name="declined">上書きの確認で「いいえ」と答えた項目。飛ばしても知らせない。</param>
    public static ExtractSummary Summarize(ExtractResult result, string destination, IReadOnlySet<string> declined)
    {
        // ファイルが 0 個で中身の無いフォルダーだけを作ったときは、作ったフォルダーの数を出す。「0 個のファイルを展開しました」で何もしなかったように見せない (#397)
        var onlyFolders = result.Extracted == 0 && result.CreatedFolders > 0;
        var status = result.Cancelled
            ? Strings.ExtractCancelledStatus(result.Extracted)
            : onlyFolders
                ? Strings.ExtractFoldersDone(result.CreatedFolders)
                : Strings.ExtractDone(result.Extracted);

        var message = new System.Text.StringBuilder();

        if (result.Cancelled)
        {
            // 中断は失敗ではないので、警告ではなく事実だけを伝える
            message.AppendLine(Strings.ExtractCancelledLine1);
            message.AppendLine(Strings.ExtractCancelledLine2);
            message.AppendLine(Strings.ExtractCancelledLine3);
            message.AppendLine();
        }

        message.AppendLine(Strings.ExtractDestinationLine(destination));
        message.AppendLine();
        message.AppendLine(onlyFolders
            ? Strings.CreatedFoldersLine(result.CreatedFolders)
            : Strings.ExtractedFilesLine(result.Extracted));

        // 確認に挙げなかった既にあるファイルは置き換えずに残した (#353)。短い名前で指す項目など、
        // 本人の知らないうちに別のファイルを置き換えかけたものなので、名前を挙げて知らせる
        var unconfirmed = result.SkippedNames.Where(n => !declined.Contains(n)).ToList();
        if (result.Skipped - unconfirmed.Count > 0)
        {
            message.AppendLine(Strings.SkippedFilesLine(result.Skipped - unconfirmed.Count));
        }

        var icon = PromptIcon.Information;

        if (unconfirmed.Count > 0)
        {
            icon = PromptIcon.Warning;
            message.AppendLine();
            message.AppendLine(Strings.UnconfirmedSkippedLine(unconfirmed.Count));
            message.AppendLine(Strings.UnconfirmedSkippedDetail);
            foreach (var name in unconfirmed.Take(5))
            {
                message.AppendLine($"  {name}");
            }

            if (unconfirmed.Count > 5)
            {
                message.AppendLine("  " + Strings.More(unconfirmed.Count - 5).Trim());
            }
        }

        // 取り出しは止めない。ファイルごとには出さず、ここで 1 回だけ知らせる (#321)
        if (result.MarkLost)
        {
            icon = PromptIcon.Warning;
            message.AppendLine();
            message.AppendLine(Strings.MarkNotSaved);
        }

        if (result.Rejected.Count > 0)
        {
            // 展開先の外へ書き出そうとする項目や、リンクの下にある項目。書庫が細工されている可能性がある (#402)
            icon = PromptIcon.Warning;
            ExtractMessages.AppendRejected(message, result, blankLineBefore: true);
        }

        // 同じ名前のフォルダーがある、アクセス権で書き込みが禁じられている、使用中など (#372)
        if (result.NotReplaced.Count > 0)
        {
            icon = PromptIcon.Warning;
            message.AppendLine();
            message.AppendLine(Strings.NotReplacedFilesLine(result.NotReplaced.Count));
            foreach (var (name, reason) in result.NotReplaced.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }

            if (result.NotReplaced.Count > 5)
            {
                message.AppendLine("  " + Strings.More(result.NotReplaced.Count - 5).Trim());
            }
        }

        if (result.Failed.Count > 0)
        {
            icon = PromptIcon.Warning;
            message.AppendLine();
            message.AppendLine(Strings.NotWrittenFilesLine(result.Failed.Count));
            foreach (var (name, reason) in result.Failed.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }

            if (result.Failed.Count > 5)
            {
                message.AppendLine("  " + Strings.More(result.Failed.Count - 5).Trim());
            }
        }

        return new ExtractSummary(status, message.ToString().TrimEnd(), icon);
    }
}

/// <summary>展開するもの。</summary>
/// <param name="Root">書庫の中身の木。</param>
/// <param name="Sequence">書庫の中の並び。</param>
/// <param name="Selection">展開する項目。書庫全体なら <see langword="null"/>。</param>
/// <param name="BasePath">展開先の最上位に置くために取り除く親 (#48)。取り除かなければ <see langword="null"/>。</param>
internal sealed record ExtractTarget(
    ArchiveFolder Root, IReadOnlyList<SequenceItem>? Sequence, EntrySelection? Selection, string? BasePath);

/// <summary>展開先を調べた結果。</summary>
/// <param name="Conflicts">展開先に同じ名前のものがある項目。</param>
/// <param name="Leaving">展開先の中に前からあって、外へつながるリンク。</param>
internal sealed record ExtractScan(IReadOnlyList<ExtractConflict> Conflicts, IReadOnlyList<LeavingLink> Leaving);

/// <summary>確かめて決めた展開。</summary>
/// <param name="Destination">展開先。</param>
/// <param name="Overwrite">置き換えてよいもの。</param>
/// <param name="Declined">上書きの確認で「いいえ」と答えた項目。</param>
internal sealed record ExtractPlan(string Destination, ExtractOverwrite Overwrite, IReadOnlySet<string> Declined);

/// <summary>展開の結果の知らせ。</summary>
/// <param name="Status">ステータスバーに出す文。</param>
/// <param name="Message">ダイアログに出す文。</param>
/// <param name="Icon">ダイアログに添える印。</param>
internal sealed record ExtractSummary(string Status, string Message, PromptIcon Icon);
