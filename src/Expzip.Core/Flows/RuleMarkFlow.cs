using Expzip.Ai;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ルールに合っていない印の流れ (#27、#87、#88)。ツリーの印と説明、行に添える説明、書庫の要約に足す文、AI のメニューが押せるかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。印の形と色、一覧とツリーの表示は画面が受け持つ。
/// </remarks>
internal static class RuleMarkFlow
{
    /// <summary>ツリーの説明に並べる違反の上限 (#88)。</summary>
    public const int TreeTipItems = 8;

    /// <summary>
    /// ツリーのフォルダに、ルールに合っていない印を付ける (#87)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// **配下に1つでもあれば、親にも印を付ける。**伝えないと、深いところの違反に
    /// 気付くには開いて回るしかない。38個のフォルダを開いて回るのは現実的ではない。
    /// </para>
    /// <para>
    /// 印には**何が合っていないのか**を添える (#88)。印だけでは、直すときに何を
    /// すればよいか分からない。配下の違反で付いていることもあるので、どこの何かまで書く。
    /// </para>
    /// </remarks>
    /// <param name="folder">印を付けるフォルダー。配下にも付ける。</param>
    /// <param name="audit">当てた結果。<see langword="null"/> なら印を落とす。</param>
    /// <param name="only">
    /// 印を出す項目 (#88)。<see langword="null"/> なら合っていないもの全部。
    /// </param>
    /// <returns>このフォルダと、その配下にある違反を1件1行にしたもの。</returns>
    public static List<string> MarkTree(ArchiveFolder folder, RuleAudit? audit, ISet<string>? only)
    {
        var found = new List<string>();

        foreach (var child in folder.Folders)
        {
            // **短絡させない。**印は全部のフォルダに要る
            found.AddRange(MarkTree(child, audit, only));
        }

        if (audit is not null)
        {
            foreach (var file in folder.Files)
            {
                Note(file.FullPath);
            }

            if (folder.FullPath.Length > 0)
            {
                Note(folder.FullPath);
            }
        }

        folder.BreaksRules = found.Count > 0;
        folder.RuleTooltip = found.Count > 0 ? DescribeTree(found) : null;

        // 印は節の名前にも入っている (#119)。印を付け替えたときと、言語を
        // 切り替えたとき (どちらもここを通る) に読み直させる
        folder.NotifyRowName();
        return found;

        void Note(string path)
        {
            // 自分で対処すると印を付けたものだけに絞られていることがある (#88)
            if (only is not null && !only.Contains(path))
            {
                return;
            }

            if (audit!.Breaks(path) is not { Count: > 0 } rules)
            {
                return;
            }

            found.Add(Strings.RuleTreeBreakItem(
                path, string.Join(" / ", rules.Select(RuleAuditFlow.Describe))));
        }
    }

    /// <summary>ツリーの印に添える説明を組み立てる (#88)。</summary>
    /// <remarks>
    /// 拡張子ひとつの決まりが数百件に当たることがある。全部並べた説明は読めないので
    /// 切るが、**切ったことは書く。**黙って切ると、これで全部だと読める。
    /// </remarks>
    private static string DescribeTree(List<string> found)
    {
        var shown = found.Take(TreeTipItems).ToList();

        if (found.Count > shown.Count)
        {
            shown.Add(Strings.RuleTreeBreakMore(found.Count - shown.Count));
        }

        return Strings.RuleTreeBreakDetail(
            Strings.RuleTreeBreakTooltip, string.Join(Environment.NewLine, shown));
    }

    /// <summary>その項目が破っている決まりを、行に添える一言にする。破っていなければ <see langword="null"/>。</summary>
    public static string? DescribeBreaks(IReadOnlyList<ArchiveRule>? rules)
        => rules is null || rules.Count == 0
            ? null
            : Strings.RuleBreaksTooltip(string.Join(
                Environment.NewLine, rules.Select(RuleAuditFlow.Describe)));

    /// <summary>
    /// ステータスバーに出す書庫の要約の、後ろに足す文。足すものが無ければ空。
    /// </summary>
    /// <remarks>
    /// **旗は見ているフォルダの中しか出ない** (#27)。深いところにあるものは
    /// そこへ行くまで気付けないので、数だけはここで言う。
    /// 調べられなかった決まりの数も言う (#178)。違反が無いのが、調べられなかった
    /// からなのかを、検査結果のウィンドウを閉じたあとも読めるようにする。
    /// </remarks>
    /// <param name="audit">当てた結果。当てていなければ <see langword="null"/>。</param>
    public static string DescribeAudit(RuleAudit? audit)
    {
        var text = string.Empty;

        if (audit is { Clean: false })
        {
            text += " / " + Strings.RuleAuditFound(audit.BrokenCount, audit.Unmet.Count);
        }

        if (audit is { Skipped.Count: > 0 })
        {
            text += " / " + Strings.RuleAuditSkippedShort(audit.Skipped.Count, audit.RuleCount);
        }

        // 時間切れで一部を調べられなかったルールも、数だけは言う (#519)
        if (audit is { TimedOut.Count: > 0 })
        {
            text += " / " + Strings.RuleAuditTimedOutShort(audit.TimedOut.Count);
        }

        return text;
    }

    /// <summary>「書庫のルールを推定…」を押せるか。AI の接続先が揃っていて、書庫が開いているときだけ押せる (#25)。</summary>
    /// <param name="configured">AI の接続先が揃っているか (<see cref="AiOptions.IsConfigured"/>)。</param>
    /// <param name="archiveOpen">書庫が開いているか。</param>
    public static RuleMenuItem LearnItem(bool configured, bool archiveOpen)
        => !configured ? new RuleMenuItem(false, Strings.RuleNeedsAi) : NeedsArchive(archiveOpen);

    /// <summary>「ルールに合っているか検査…」を押せるか。AI を使わないので、ルールと書庫があれば押せる (#27)。</summary>
    /// <param name="noRules">
    /// ルールのファイルが無いと確かめられたか (<see cref="RuleStore.ConfirmedMissing"/>、#421)。アクセス権などで確かめられないときは
    /// 押せるようにし、押したときに読めなかったことを知らせる (#406)。「保存されていません」と出すと、ファイルがあるのに無いと思わせる。
    /// </param>
    /// <param name="archiveOpen">書庫が開いているか。</param>
    public static RuleMenuItem AuditItem(bool noRules, bool archiveOpen)
        => noRules ? new RuleMenuItem(false, Strings.RuleNoneSaved) : NeedsArchive(archiveOpen);

    private static RuleMenuItem NeedsArchive(bool archiveOpen)
        => archiveOpen ? new RuleMenuItem(true, null) : new RuleMenuItem(false, Strings.NoArchiveOpen);
}

/// <summary>AI のメニューの 1 項目の状態。</summary>
/// <param name="Enabled">押せるか。</param>
/// <param name="Hint">押せない訳。押せるなら <see langword="null"/>。</param>
internal readonly record struct RuleMenuItem(bool Enabled, string? Hint);
