using System.Collections.ObjectModel;
using System.IO;
using Expzip.Ai;
using Expzip.Archives;
using Expzip.Configuration;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ルールの推定のウィンドウの流れ (#25、#26、仕様書 10.3節)。推定の結果を一覧に足し、適用と削除を行い、結果の文を決める。
/// </summary>
/// <remarks>
/// <para>
/// 画面に依存しない。尋ねるのは <see cref="RuleEstimator"/>、ファイルの読み書きは <see cref="RuleStore"/>。
/// 答えを待つ所、ダイアログ、一覧の選択、ボタンの状態は画面が受け持つ。
/// </para>
/// <para>
/// **読み取っても、適用するまでは何も残らない。**保存された決まりがあれば初めに並べ、読み取った決まりは**足す**。
/// 人が直したものを、もう一度読み取っただけで消さない。
/// </para>
/// </remarks>
internal sealed class RuleLearnFlow
{
    private readonly ArchiveContents _sample;

    /// <summary>
    /// 開いたときにルールのファイルを読んだ結果 (#406)。適用するときに渡し、読めなかったファイルや、
    /// 開いたあとに変わったファイルには書かない。
    /// </summary>
    private readonly RuleLoad _loaded;

    /// <summary>最後に適用した (または開いたときに読み込んだ) 一覧の中身。</summary>
    private HashSet<(ArchiveRule Rule, bool Enabled)> _applied;

    /// <summary>適用しようとしたら、開いたあとにルールのファイルが変わっていたか (#406)。閉じるときに尋ねない。</summary>
    private bool _stale;

    /// <param name="sample">お手本の書庫。</param>
    /// <param name="loaded">ルールのファイルを読んだ結果。適用で書くので、写しを残す読み方で読んだもの。</param>
    public RuleLearnFlow(ArchiveContents sample, RuleLoad loaded)
    {
        _sample = sample;
        _loaded = loaded;
        LoadedMessage = LoadSaved();
        _applied = Snapshot();
    }

    /// <summary>一覧の行。</summary>
    public ObservableCollection<RuleRow> Rows { get; } = [];

    /// <summary>適用した決まりのうち使うものの数。適用していなければ 0。</summary>
    public int SavedCount { get; private set; }

    // ------------------------------------------------------------------ 開いたとき

    /// <summary>開いたときに結果の欄に出す文。保存された決まりを読み込んだことと、読み込みの知らせ。無ければ空。</summary>
    public string LoadedMessage { get; }

    /// <summary>ルールのファイルを読めなかったときに、ダイアログで出す警告 (#406)。読めていれば <see langword="null"/>。</summary>
    /// <remarks>黙って空の一覧で開くと、ルールが無いように見える。</remarks>
    public string? UnreadableWarning => _loaded.Problem is { } problem
        ? Strings.RuleFileUnreadable(
            DataFolder.ForDisplay(problem.FilePath), DataFolder.ForDisplay(problem.KeptPath), problem.Failure, forApply: true)
        : null;

    /// <summary>
    /// 適用できないか。読めなかったとき (#406) と、読み込めない行や残せない項目があるのに
    /// 元のファイルの写しを残せなかったとき (#421)。後者は、適用するとそれらを取り戻せない。
    /// </summary>
    /// <remarks>
    /// 適用できないのに書庫の中の名前を送って料金をかけないので、AI にも送らない。
    /// 開くたびに読み直すので、次に開いたときに読めれば、読めた中身で適用できる。
    /// </remarks>
    public bool CannotApply => _loaded.Problem is not null || _loaded.CopyMissing;

    /// <summary>「推定する」を押せない訳。押せるなら <see langword="null"/>。</summary>
    public string? CannotSendReason => !CannotApply ? null
        : _loaded.Problem is not null ? Strings.RuleSendUnreadable : Strings.RuleSendNoCopy;

    /// <summary>「適用する」を押せない訳。<see cref="CannotApply"/> でなければ <see langword="null"/>。</summary>
    public string? CannotApplyReason => !CannotApply ? null
        : _loaded.Problem is not null ? Strings.RuleApplyUnreadable : Strings.RuleApplyNoCopy;

    /// <summary>送る前の説明の文。何を、どこへ、どれだけ送るか。</summary>
    /// <remarks>どこへ送るのかも見せる (#507)。設定ファイルを書き換えられていても、押す前に気付けるように。</remarks>
    public static string DescribeSending(AiOptions options, ArchiveDigest digest)
        => Strings.RulePrivacyShort + Environment.NewLine
            + Strings.RuleDestination(
                AiClient.DestinationHost(options.Endpoint) ?? string.Empty, options.Model,
                AiClient.IsUnencrypted(options.Endpoint))
            + Environment.NewLine
            + Strings.RulePayload(
                digest.Bytes, digest.ByCount, ArchiveDigest.TotalLimit,
                digest.BySize, ArchiveDigest.MaxBytes / 1024, digest.TooLong, ArchiveDigest.MaxNameBytes);

    /// <summary>保存された決まりを一覧に並べ、結果の欄に出す文を返す。</summary>
    private string LoadSaved()
    {
        if (_loaded.Problem is not null)
        {
            return string.Empty;
        }

        // 写しを残せず適用できないときも、一覧と知らせは出す (#421)
        var lines = new List<string>();
        if (_loaded.Book is { Rules.Count: > 0 } book)
        {
            // 知らない項目は行と一緒に持ち、適用で書き戻す (#421)
            foreach (var entry in book.Rules)
            {
                Rows.Add(new RuleRow(entry.Rule, entry.Enabled, _sample) { Unknown = entry.Unknown });
            }

            lines.Add(Strings.RuleLoaded(book.Rules.Count, book.LearnedFrom));
        }

        lines.AddRange(LoadNotices());
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 読み込みで落とした行と、捨てた知らない項目の知らせ (#406、#421)。どちらも適用するとファイルから消えるので、
    /// 写しを残したことと一緒に知らせる。推定の結果で消さないように、推定のあとにも続けて出す。
    /// </summary>
    private IEnumerable<string> LoadNotices()
    {
        if (_loaded.Dropped > 0)
        {
            yield return Strings.RuleRowsDropped(_loaded.Dropped, DataFolder.ForDisplay(_loaded.DroppedKeptPath));
        }

        // 写しの場所は、落とした行の知らせで出していれば繰り返さない
        if (_loaded.UnknownDiscarded)
        {
            yield return Strings.RuleUnknownDiscarded(
                DataFolder.ForDisplay(_loaded.DroppedKeptPath), withCopyLine: _loaded.Dropped == 0);
        }
    }

    // ------------------------------------------------------------------ 推定の結果を足す (#25)

    /// <summary>推定の結果を一覧に足し、結果の欄に出す文を返す。採らなかった数も隠さずに出す。</summary>
    /// <remarks>
    /// **足す。入れ替えない。**人が直したものが一覧にあることがあり、
    /// もう一度読み取っただけで消えるのは困る。同じ決まりは足さない。
    /// </remarks>
    /// <param name="estimate">推定の結果。尋ねられなかったものなら、一覧は変えずにその理由を返す。</param>
    public string Add(RuleEstimate estimate)
    {
        if (!estimate.Ok)
        {
            return estimate.Message;
        }

        var added = 0;

        foreach (var rule in estimate.Rules)
        {
            if (Rows.FirstOrDefault(row => Same(row.Rule, rule)) is { } had)
            {
                Reword(had, rule);
                continue;
            }

            // 新しい候補は使わない状態で並べる (#512)。答えは書庫の中の名前に引きずられうるので、
            // 人が選んだものだけを使う。Expzip が補ったものも、AI が指した場所から作るので同じ
            Rows.Add(new RuleRow(rule, false, _sample));
            added++;
        }

        // お手本が破っていた候補も並べる (#80)。使えないが、**何が捨てられたのかは見せる。**
        // 数だけ知らせても、AI が何を言ったのかは分からない。
        // **当てる先が無かった候補は並べない** (#163)。お手本に無いものについての決まりで、
        // 出てはならない AI の読み違い。選べない行を置いても「なぜ選べないのか」と迷わせるだけ。
        // 数は下の内訳に残すので、割り出された数と一覧の数が合わない理由は分かる
        foreach (var drop in estimate.Dropped)
        {
            if (drop.Reason == DropReason.Broken
                && !Rows.Any(row => Same(row.Rule, drop.Rule)))
            {
                Rows.Add(new RuleRow(drop, _sample));
            }
        }

        return Describe(estimate, added);
    }

    /// <summary>推定の結果の文を組み立てる。</summary>
    private string Describe(RuleEstimate estimate, int added)
    {
        var head = estimate.Rules.Count == 0
            ? Strings.RuleNoneFound
            : Strings.RuleFound(estimate.Rules.Count)
                + (added == estimate.Rules.Count ? string.Empty : Strings.RuleAlreadyHad);

        // 補った分は、AI が挙げた数と混ぜずに別の行で言う (#84)
        var lines = new List<string> { head };

        if (estimate.Filled > 0)
        {
            lines.Add(Strings.RuleFilledCount(estimate.Filled));
        }

        var dropped = Strings.RuleDropped(
            estimate.Broken, estimate.Unchecked, estimate.Unusable);

        if (dropped.Length > 0)
        {
            lines.Add(dropped);
        }

        // ファイルの読めない行と、書き戻せない知らない項目のことは、推定の結果で消さない。適用すると、ファイルから消える (#406、#421)
        lines.AddRange(LoadNotices());

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 同じ決まりかどうか。説明の書きぶりの違いは見ない。
    /// </summary>
    /// <remarks>
    /// **当てる場所 (#81) も見る** (#96)。見ないと、
    /// 「libraries の中では usb_host_*」と「examples の中では usb_host_*」が
    /// 同じ決まりの扱いになり、後から来たほうが黙って捨てられる。
    /// </remarks>
    public static bool Same(ArchiveRule a, ArchiveRule b)
        => a.Kind == b.Kind && a.Scope == b.Scope
            && string.Equals(a.Value, b.Value, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Where, b.Where, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// すでに持っている決まりの**言い方だけ**を、読み取り直した文に入れ替える (#96)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 当て方 (種類・対象・場所・値) は同じなので、判定は変わらない。変わるのは
    /// 読む文だけ。**入れ替えないと、こちらが言葉を直しても画面はいつまでも
    /// 古い言い方のまま**になる。「包みフォルダ」を「書庫のルート」にした (#95) のに
    /// 変わらなかったのは、これが理由。
    /// </para>
    /// <para>
    /// **人が書いた説明は触らない。**自分で書いたものが、読み取り直しただけで
    /// 書き換わってはいけない。
    /// </para>
    /// <para>
    /// 使う・使わないの選びも触らない。外したものが読み取り直しで戻ってきては、
    /// 外した意味が無い。
    /// </para>
    /// </remarks>
    private static void Reword(RuleRow row, ArchiveRule fresh)
    {
        if (row.Rule.Source == RuleSource.Hand
            || (string.Equals(row.Rule.Description, fresh.Description, StringComparison.Ordinal)
                && string.Equals(row.Rule.Evidence, fresh.Evidence, StringComparison.Ordinal)
                && row.Rule.Places == fresh.Places))
        {
            return;
        }

        // 補った分は文を持たず、場所の数から組み立てる (#172)。数も入れ替える
        row.Replace(row.Rule with
        {
            Description = fresh.Description,
            Evidence = fresh.Evidence,
            Places = fresh.Places,
        });
    }

    // ------------------------------------------------------------------ 一覧を変える

    /// <summary>「使用」を全部入れるか、全部外す (#94)。</summary>
    /// <remarks>
    /// 20件並ぶことがある (#78)。**1つだけ使いたいときに、19回外させない。**
    /// 一度全部外してから、要るものだけ入れられるようにする。
    /// <para>
    /// **1つでも外れていれば全部入れる。**全部入っているときだけ全部外す。
    /// 押すたびに行ったり来たりするより、いまの状態から素直に決まるほうが読める。
    /// </para>
    /// </remarks>
    public void ToggleAll()
    {
        // 採らなかった候補 (#80) は動かさない。そもそも使えない
        var usable = Usable();
        var turnOn = usable.Exists(static row => !row.Enabled);

        foreach (var row in usable)
        {
            row.Enabled = turnOn;
        }
    }

    /// <summary>選んだ決まりを一覧から消し、結果の欄に出す文を返す (#98)。</summary>
    /// <remarks>
    /// <para>
    /// 推定するたびに**増える一方**だった。要らないと決めたものを、目の前から
    /// 消せるようにする。#72 で外した足す・直すとは違い、消すのは
    /// **新しい決まりを作らせない**ので、誤ったものが生まれる余地が無い。
    /// </para>
    /// <para>
    /// **消すと、次の推定でまた挙がってくることがある。**二度と挙がってこない
    /// ようにするなら、使用を外したまま保存する (#26)。その違いは説明で断る。
    /// </para>
    /// <para>
    /// **保存するまでファイルは変わらない。**押し間違えても、保存せずに閉じれば元のまま。
    /// </para>
    /// </remarks>
    /// <param name="chosen">消す行。採らなかった候補 (#80) も消せる。並べてあるだけで、保存はされていない。</param>
    public string Remove(IReadOnlyCollection<RuleRow> chosen)
    {
        foreach (var row in chosen)
        {
            Rows.Remove(row);
        }

        return Strings.RuleRemoved(chosen.Count);
    }

    // ------------------------------------------------------------------ 残す (#26)

    /// <summary>「適用する」を押せるか。</summary>
    /// <remarks>
    /// 採らなかった候補しか無いなら、適用するものは無い (#80)。ルールのファイルがあれば、全部消して適用できる。
    /// ルールのファイルを読めなかったとき (#406) と、写しを残せなかったとき (#421) は、何があっても押せない。
    /// </remarks>
    public bool CanApply => !CannotApply
        && (Rows.Any(static row => row.CanUse) || File.Exists(_loaded.FilePath));

    /// <summary>
    /// 決まりをルールのファイルに残し、この後の検査に使う (#145)。
    /// </summary>
    /// <remarks>
    /// 使わないことにしたものも、外したという印を付けて残す。消してしまうと、
    /// 一度外した決まりが次に読み取ったときにまた挙がってくる。
    /// </remarks>
    public RuleApplyOutcome Apply()
    {
        // 採らなかった候補は残さない (#80)。画面には出すが、確かめようのないものを
        // ファイルに書いても害にしかならない
        var usable = Usable();

        // 1件も無い状態で適用するのは「ルールを無くす」ということ。
        // 読めなかったファイルや、開いたあとに変わったファイルは消さない (#406)
        var result = usable.Count == 0
            ? RuleStore.TryDelete(_loaded)
            : RuleStore.TrySave(BookOf(usable), _loaded);

        if (result != RuleWriteResult.Done)
        {
            // ほかで変わっていたら、もう適用できない。閉じるときに尋ねると、「はい」で適用できずに閉じられなくなる (#406)
            _stale |= result == RuleWriteResult.Changed;
            return new RuleApplyOutcome(false, WhyNot(result));
        }

        SavedCount = usable.Count(static row => row.Enabled);
        _applied = Snapshot();
        return new RuleApplyOutcome(
            true, usable.Count == 0 ? Strings.RuleCleared : Strings.RuleApplied(usable.Count, SavedCount));
    }

    /// <summary>ファイルに書く決まり。知らない項目は、ファイルの頭のものも行のものも書き戻す (#421)。消した行のものは一緒に消える。</summary>
    private RuleBook BookOf(List<RuleRow> usable) => new(
        Path.GetFileName(_sample.FilePath), DateTimeOffset.Now,
        [.. usable.Select(static row => new RuleEntry(row.Rule, row.Enabled) { Unknown = row.Unknown })])
    {
        Unknown = _loaded.Book?.Unknown,
    };

    /// <summary>書けなかった訳。</summary>
    private static string WhyNot(RuleWriteResult result) => result switch
    {
        RuleWriteResult.Changed => Strings.RuleChangedOutside,
        RuleWriteResult.Busy => Strings.RuleApplyBusy,
        RuleWriteResult.TooLarge => Strings.RuleApplyTooLarge,
        RuleWriteResult.Unreadable => Strings.RuleNotAppliedUnreadable,
        RuleWriteResult.NoCopy => Strings.RuleNotAppliedNoCopy,
        _ => Strings.RuleApplyFailed(DataFolder.ForDisplay(DataFolder.Path)),
    };

    /// <summary>適用していない変更があり、閉じる前に尋ねるか (#145)。</summary>
    /// <remarks>
    /// ルールのファイルを読めなかったときと、開いたあとにほかで変わっていたときは適用できないので、尋ねない (#406)。
    /// 尋ねて「はい」を選ぶと、適用できずに閉じられなくなる。
    /// </remarks>
    public bool AsksBeforeClosing => !CannotApply && !_stale && !Snapshot().SetEquals(_applied);

    /// <summary>
    /// 適用するときにファイルへ書く中身。採らなかった候補は書かないので入れない。
    /// </summary>
    /// <remarks>
    /// 触ったかどうかではなく中身で比べる。チェックを付けて外して元に戻しただけなら、
    /// 適用するものは変わっていないので尋ねない。
    /// </remarks>
    private HashSet<(ArchiveRule Rule, bool Enabled)> Snapshot()
        => [.. Usable().Select(static row => (row.Rule, row.Enabled))];

    /// <summary>適用できる行。お手本が破っていて採らなかった候補 (#80) を除いたもの。</summary>
    private List<RuleRow> Usable() => [.. Rows.Where(static row => row.CanUse)];
}

/// <summary>適用の結果。</summary>
/// <param name="Applied">ファイルに書けたか (全部消したときは、ファイルを消せたか)。</param>
/// <param name="Message">結果の欄に出す文。</param>
internal sealed record RuleApplyOutcome(bool Applied, string Message);
