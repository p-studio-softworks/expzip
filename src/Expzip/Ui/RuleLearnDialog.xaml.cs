using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Expzip.Ai;
using Expzip.Archives;
using Expzip.Configuration;
using Expzip.Localization;

namespace Expzip.Ui;

/// <summary>
/// お手本書庫から作り方の決まりを読み取り、人が確かめて直す (#25、#26、仕様書 10.3節)。
/// </summary>
/// <remarks>
/// <para>
/// **送る前に、送るものをそのまま見せる。**このアプリで唯一、書庫の中の名前が
/// 外へ出る操作になる。要約した説明ではなく、実際に送られる文字列そのものを
/// 置いて、押すかどうかを利用者に決めてもらう。開いただけでは何も送らない。
/// </para>
/// <para>
/// **読み取った決まりは、そのまま確定しない** (#26)。使うかどうかを1件ずつ選べる。
/// **AIの読み違いを人が正せることを必須**とする (仕様書 10.3節の3)。ここでは
/// 「採らない」という形で正す。
/// </para>
/// <para>
/// 自分の決まりを足す・直す・消すボタンも一度は置いたが、**入力の仕方が分かりにくく、
/// 誤った決まりを作らせてしまう**ため、いったん外した (#72)。作り直しは #71。
/// ファイルを手で書けば自分の決まりは持てるので、その道は塞いでいない。
/// </para>
/// <para>
/// **読み取っても、適用するまでは何も残らない。**すでに保存された決まりがあれば
/// 開いた時点で読み込み、読み取った決まりは**足す**。人が直したものを、
/// もう一度読み取っただけで消さない。
/// </para>
/// <para>
/// **適用せずに閉じるときは尋ねる** (#145)。黙って捨てると、チェックを付け外した
/// だけの人は反映されたと思ってしまう。
/// </para>
/// </remarks>
public partial class RuleLearnDialog : Window
{
    private readonly AiOptions _options;
    private readonly ArchiveContents _sample;
    private readonly ArchiveDigest _digest;
    private readonly ObservableCollection<RuleRow> _rows = [];

    private CancellationTokenSource? _asking;

    /// <summary>最後に適用した (または開いたときに読み込んだ) 一覧の中身。</summary>
    private HashSet<(ArchiveRule Rule, bool Enabled)> _applied = [];

    /// <summary>
    /// 開いたときにルールのファイルを読んだ結果 (#406)。適用するときに渡し、読めなかったファイルや、
    /// 開いたあとに変わったファイルには書かない。
    /// </summary>
    private RuleLoad _loaded = null!;

    /// <summary>ルールのファイルを読めなかったか (#406)。このウィンドウでは適用せず、AI にも送らない。</summary>
    private bool Unreadable => _loaded.Problem is not null;

    /// <summary>
    /// 読み込めない行や残せない項目があるのに、元のファイルの写しを残せなかったか (#421)。適用するとそれらを取り戻せないので、
    /// このウィンドウでは適用せず、AI にも送らない。
    /// </summary>
    private bool CopyMissing => _loaded.CopyMissing;

    /// <summary>このウィンドウで適用できないか。読めなかったときと、写しを残せなかったとき。</summary>
    private bool CannotApply => Unreadable || CopyMissing;

    /// <summary>適用しようとしたら、開いたあとにルールのファイルが変わっていたか (#406)。閉じるときに尋ねない。</summary>
    private bool _stale;

    internal RuleLearnDialog(Window owner, AiOptions options, ArchiveContents sample)
    {
        InitializeComponent();
        Owner = owner;

        _options = options;
        _sample = sample;
        _digest = ArchiveDigest.Build(sample);

        PayloadBox.Text = _digest.Text;
        RuleList.ItemsSource = _rows;

        ApplyLanguage();
        LoadSaved();
        _applied = Snapshot();
        ShowRows();

        Closing += Dialog_Closing;
        Loaded += (_, _) => SendButton.Focus();

        // 読めなかったことは、ウィンドウが見えてから知らせる (#406)。黙って空の一覧で開くと、ルールが無いように見える。
        // Loaded でなく ContentRendered で出す。Loaded はウィンドウがまだ見えていないうちに起きるので、
        // 警告が見えないウィンドウの持ち物になる (設定ファイルの警告と同じ)
        if (_loaded.Problem is { } problem)
        {
            EventHandler? shown = null;
            shown = (_, _) =>
            {
                ContentRendered -= shown;
                MessageBox.Show(
                    this, Strings.RuleFileUnreadable(DataFolder.ForDisplay(problem.FilePath), DataFolder.ForDisplay(problem.KeptPath), problem.Failure, forApply: true),
                    "Expzip", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            ContentRendered += shown;
        }
    }

    /// <summary>適用した決まりのうち使うものの数。適用していなければ 0。</summary>
    internal int SavedCount { get; private set; }

    /// <summary>使うことにした決まり。</summary>
    private List<RuleRow> InUse => [.. _rows.Where(static row => row.Enabled)];

    private void ApplyLanguage()
    {
        Title = Strings.RuleDialogTitle;
        IntroText.Text = Strings.RuleIntro(Path.GetFileName(_sample.FilePath));
        SendLabel.Text = Strings.RuleSendLabel;
        // どこへ送るのかも見せる (#507)。設定ファイルを書き換えられていても、押す前に気付けるように
        PayloadText.Text = Strings.RulePrivacyShort + Environment.NewLine
            + Strings.RuleDestination(
                AiClient.DestinationHost(_options.Endpoint) ?? string.Empty, _options.Model,
                AiClient.IsUnencrypted(_options.Endpoint))
            + Environment.NewLine
            + Strings.RulePayload(
                _digest.Bytes, _digest.ByCount, ArchiveDigest.TotalLimit,
                _digest.BySize, ArchiveDigest.MaxBytes / 1024, _digest.TooLong, ArchiveDigest.MaxNameBytes);
        NoticeText.Text = Strings.RuleProposalNotice;
        // 押せる見出しだと分かる形が他に無いので、説明を添える (#94)
        UseColumn.Header = new TextBlock
        {
            Text = Strings.RuleColumnUse,
            ToolTip = Strings.RuleUseAll,
        };
        KindColumn.Header = Strings.RuleColumnKind;
        ScopeColumn.Header = Strings.RuleColumnScope;
        PlaceColumn.Header = Strings.RuleColumnPlace;
        ValueColumn.Header = Strings.RuleColumnValue;
        DescriptionColumn.Header = Strings.RuleColumnDescription;
        EvidenceColumn.Header = Strings.RuleColumnEvidence;
        SourceColumn.Header = Strings.RuleColumnSource;
        VerdictColumn.Header = Strings.RuleColumnVerdict;
        SendButton.Content = Strings.RuleSend;
        DeleteButton.Content = Strings.RuleDelete;

        // 消すことと、使用を外すことは違う (#98)。押す前に分かるようにする。
        // 押せないときは、何をすれば押せるのかを出す (#101)
        ShowDeleteReady();
        ApplyButton.Content = Strings.RuleApply;
        CloseButton.Content = Strings.RuleClose;
    }

    /// <summary>すでに保存されている決まりがあれば読み込む。</summary>
    /// <remarks>
    /// 読めなかったときは、このウィンドウでは適用しない (#406)。開くたびに読み直すので、次に開いたときに読めれば、
    /// 読めた中身で適用できる。
    /// </remarks>
    private void LoadSaved()
    {
        _loaded = RuleStore.Load(keepCopy: true);

        if (Unreadable)
        {
            SendButton.IsEnabled = false;
            SendButton.ToolTip = Strings.RuleSendUnreadable;
            ApplyButton.ToolTip = Strings.RuleApplyUnreadable;
            return;
        }

        // 読み込めない行や残せない項目があるのに写しを残せなかったら、適用すると取り戻せない (#421)。
        // 一覧と知らせは出すが、適用できないのに書庫の中の名前を AI に送らない
        if (CopyMissing)
        {
            SendButton.IsEnabled = false;
            SendButton.ToolTip = Strings.RuleSendNoCopy;
            ApplyButton.ToolTip = Strings.RuleApplyNoCopy;
        }

        var lines = new List<string>();
        if (_loaded.Book is { Rules.Count: > 0 } book)
        {
            // 知らない項目は行と一緒に持ち、適用で書き戻す (#421)
            foreach (var entry in book.Rules)
            {
                _rows.Add(new RuleRow(entry.Rule, entry.Enabled, _sample) { Unknown = entry.Unknown });
            }

            lines.Add(Strings.RuleLoaded(book.Rules.Count, book.LearnedFrom));
        }

        lines.AddRange(LoadNotices());
        ResultText.Text = string.Join(Environment.NewLine, lines);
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

    // ------------------------------------------------------------------ 尋ねる (#25)

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        // 適用できないのに、書庫の中の名前を送って料金をかけない (#406)
        if (_asking is not null || CannotApply)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _asking = cancellation;
        SendButton.IsEnabled = false;

        RuleEstimate estimate;

        try
        {
            // 待つ間、秒を進める。考えるモデルは分単位かかる (#76)
            using var ticker = new WaitTicker(Strings.RuleSending, t => ResultText.Text = t);

            estimate = await RuleEstimator.EstimateAsync(
                _options, _sample, _digest, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _asking = null;
            SendButton.IsEnabled = true;
        }

        Show(estimate);
    }

    /// <summary>読み取った結果を出す。採らなかった数も隠さずに出す。</summary>
    /// <remarks>
    /// **足す。入れ替えない。**人が直したものが一覧にあることがあり、
    /// もう一度読み取っただけで消えるのは困る。同じ決まりは足さない。
    /// </remarks>
    private void Show(RuleEstimate estimate)
    {
        if (!estimate.Ok)
        {
            ResultText.Text = estimate.Message;
            return;
        }

        var added = 0;

        foreach (var rule in estimate.Rules)
        {
            if (_rows.FirstOrDefault(row => Same(row.Rule, rule)) is { } had)
            {
                Reword(had, rule);
                continue;
            }

            // 新しい候補は使わない状態で並べる (#512)。答えは書庫の中の名前に引きずられうるので、
            // 人が選んだものだけを使う。Expzip が補ったものも、AI が指した場所から作るので同じ
            _rows.Add(new RuleRow(rule, false, _sample));
            added++;
        }

        // お手本が破っていた候補も並べる (#80)。使えないが、**何が捨てられたのかは見せる。**
        // 数だけ知らせても、AI が何を言ったのかは分からない。
        // **当てる先が無かった候補は並べない** (#163)。お手本に無いものについての決まりで、
        // 出てはならない AI の読み違い。選べない行を置いても「なぜ選べないのか」と迷わせるだけ。
        // 数は上の内訳に残すので、割り出された数と一覧の数が合わない理由は分かる
        foreach (var drop in estimate.Dropped)
        {
            if (drop.Reason == DropReason.Broken
                && !_rows.Any(row => Same(row.Rule, drop.Rule)))
            {
                _rows.Add(new RuleRow(drop, _sample));
            }
        }

        var dropped = Strings.RuleDropped(
            estimate.Broken, estimate.Unchecked, estimate.Unusable);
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

        if (dropped.Length > 0)
        {
            lines.Add(dropped);
        }

        // ファイルの読めない行と、書き戻せない知らない項目のことは、推定の結果で消さない。適用すると、ファイルから消える (#406、#421)
        lines.AddRange(LoadNotices());

        ResultText.Text = string.Join(Environment.NewLine, lines);
        ShowRows();
    }

    /// <summary>
    /// 同じ決まりかどうか。説明の書きぶりの違いは見ない。
    /// </summary>
    /// <remarks>
    /// **当てる場所 (#81) も見る** (#96)。見ないと、
    /// 「libraries の中では usb_host_*」と「examples の中では usb_host_*」が
    /// 同じ決まりの扱いになり、後から来たほうが黙って捨てられる。
    /// </remarks>
    private static bool Same(ArchiveRule a, ArchiveRule b)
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

    /// <summary>一覧を、中身に合わせて出し入れする。</summary>
    private void ShowRows()
    {
        var any = _rows.Count > 0;
        RuleList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        NoticeText.Visibility = any ? Visibility.Visible : Visibility.Collapsed;

        // 採らなかった候補しか無いなら、適用するものは無い (#80)。
        // ルールのファイルを読めなかったときは、何があっても押せない (#406)。読み取りや削除のたびにここを通るので、ここで決める
        // 写しを残せなかったときも押せない (#421)
        ApplyButton.IsEnabled = !CannotApply && (_rows.Any(static row => row.CanUse) || RuleStore.Exists);

        // 一覧の行は Collapsed でも * のままでは場所を取り続ける。高さも入れ替える。
        // 読み取った後は一覧のほうが主役になるので、書庫詳細より広く取る (#75)
        RuleRow.Height = any ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
    }

    // ------------------------------------------------------------------ 残す (#26)

    private void ApplyButton_Click(object sender, RoutedEventArgs e) => Apply();

    /// <summary>
    /// 決まりを exe と同じフォルダに残し、この後の検査に使う (#145)。
    /// </summary>
    /// <remarks>
    /// 使わないことにしたものも、外したという印を付けて残す。消してしまうと、
    /// 一度外した決まりが次に読み取ったときにまた挙がってくる。
    /// </remarks>
    /// <returns>ファイルに書けたか。</returns>
    private bool Apply()
    {
        // 採らなかった候補は残さない (#80)。画面には出すが、確かめようのないものを
        // ファイルに書いても害にしかならない
        var usable = _rows.Where(static row => row.CanUse).ToList();

        if (usable.Count == 0)
        {
            // 1件も無い状態で適用するのは「ルールを無くす」ということ。
            // 読めなかったファイルや、開いたあとに変わったファイルは消さない (#406)
            if (!Written(RuleStore.TryDelete(_loaded)))
            {
                return false;
            }

            SavedCount = 0;
            _applied = Snapshot();
            ResultText.Text = Strings.RuleCleared;
            return true;
        }

        // 知らない項目は、ファイルの頭のものも行のものも書き戻す (#421)。消した行のものは一緒に消える
        var book = new RuleBook(
            Path.GetFileName(_sample.FilePath), DateTimeOffset.Now,
            [.. usable.Select(static row => new RuleEntry(row.Rule, row.Enabled) { Unknown = row.Unknown })])
        {
            Unknown = _loaded.Book?.Unknown,
        };

        if (!Written(RuleStore.TrySave(book, _loaded)))
        {
            return false;
        }

        SavedCount = InUse.Count;
        _applied = Snapshot();
        ResultText.Text = Strings.RuleApplied(usable.Count, SavedCount);
        return true;
    }

    /// <summary>書けたか。書けなかったときは、その訳を結果の欄に出す。</summary>
    private bool Written(RuleWriteResult result)
    {
        // ほかで変わっていたら、もう適用できない。閉じるときに尋ねると、「はい」で適用できずに閉じられなくなる (#406)
        if (result == RuleWriteResult.Changed)
        {
            _stale = true;
        }

        ResultText.Text = result switch
        {
            RuleWriteResult.Done => ResultText.Text,
            RuleWriteResult.Changed => Strings.RuleChangedOutside,
            RuleWriteResult.Busy => Strings.RuleApplyBusy,
            RuleWriteResult.TooLarge => Strings.RuleApplyTooLarge,
            RuleWriteResult.Unreadable => Strings.RuleNotAppliedUnreadable,
            RuleWriteResult.NoCopy => Strings.RuleNotAppliedNoCopy,
            _ => Strings.RuleApplyFailed(DataFolder.ForDisplay(DataFolder.Path)),
        };

        return result == RuleWriteResult.Done;
    }

    /// <summary>
    /// 適用するときにファイルへ書く中身。採らなかった候補は書かないので入れない。
    /// </summary>
    /// <remarks>
    /// 触ったかどうかではなく中身で比べる。チェックを付けて外して元に戻しただけなら、
    /// 適用するものは変わっていないので尋ねない。
    /// </remarks>
    private HashSet<(ArchiveRule Rule, bool Enabled)> Snapshot()
        => [.. _rows.Where(static row => row.CanUse).Select(static row => (row.Rule, row.Enabled))];

    /// <summary>適用していない変更があれば、閉じる前に尋ねる (#145)。</summary>
    /// <remarks>
    /// 「閉じる」でも × でも Esc でもここを通る。
    /// </remarks>
    private void Dialog_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // ルールのファイルを読めなかったときと、開いたあとにほかで変わっていたときは適用できないので、尋ねない (#406)。
        // 尋ねて「はい」を選ぶと、適用できずに閉じられなくなる
        if (!CannotApply && !_stale && !Snapshot().SetEquals(_applied))
        {
            var answer = MessageBox.Show(
                this, Strings.RuleConfirmClose, "Expzip",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);

            // 適用できなかったときは閉じない。理由が見えないまま変更が消える
            if (answer == MessageBoxResult.Cancel
                || (answer == MessageBoxResult.Yes && !Apply()))
            {
                e.Cancel = true;
                return;
            }
        }

        _asking?.Cancel();
    }

    /// <summary>
    /// 「使用」の見出しを押すと、全部入れる・全部外すを切り替える (#94)。
    /// </summary>
    /// <remarks>
    /// 20件並ぶことがある (#78)。**1つだけ使いたいときに、19回外させない。**
    /// 一度全部外してから、要るものだけ入れられるようにする。
    /// <para>
    /// **1つでも外れていれば全部入れる。**全部入っているときだけ全部外す。
    /// 押すたびに行ったり来たりするより、いまの状態から素直に決まるほうが読める。
    /// </para>
    /// </remarks>
    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column }
            || !ReferenceEquals(column, UseColumn))
        {
            return;
        }

        // 採らなかった候補 (#80) は動かさない。そもそも使えない
        var usable = _rows.Where(static row => row.CanUse).ToList();

        if (usable.Count == 0)
        {
            return;
        }

        var turnOn = usable.Exists(static row => !row.Enabled);

        foreach (var row in usable)
        {
            row.Enabled = turnOn;
        }
    }

    // ------------------------------------------------------------------ 消す (#98)

    /// <summary>
    /// 選んだ決まりを一覧から消す (#98)。
    /// </summary>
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
    private void DeleteButton_Click(object sender, RoutedEventArgs e) => DeleteChosen();

    private void RuleList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete)
        {
            return;
        }

        e.Handled = true;
        DeleteChosen();
    }

    /// <summary>
    /// 選びに合わせて、消すボタンの押せる・押せないと説明を入れ替える (#101)。
    /// </summary>
    /// <remarks>
    /// **押せないまま置くと、壊れているように見える。**「使用」のチェックで消せると
    /// 思って押した人に、何をすれば押せるのかを返す。
    /// </remarks>
    private void RuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ShowDeleteReady();

    private void ShowDeleteReady()
    {
        var chosen = RuleList.SelectedItems.Count;

        DeleteButton.IsEnabled = chosen > 0;
        DeleteButton.ToolTip = chosen > 0 ? Strings.RuleDeleteHint : Strings.RuleDeleteNone;
    }

    private void DeleteChosen()
    {
        // 採らなかった候補 (#80) も消せる。並べてあるだけで、保存はされていない
        var chosen = RuleList.SelectedItems.OfType<RuleRow>().ToList();

        if (chosen.Count == 0)
        {
            return;
        }

        foreach (var row in chosen)
        {
            _rows.Remove(row);
        }

        ResultText.Text = Strings.RuleRemoved(chosen.Count);
        ShowRows();
    }
}
