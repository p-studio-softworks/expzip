using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Expzip.Ai;
using Expzip.Archives;
using Expzip.Flows;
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
/// 結果を一覧に足すこと、適用と削除、結果の文は <see cref="RuleLearnFlow"/> が受け持つ。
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
    private readonly RuleLearnFlow _flow;

    private CancellationTokenSource? _asking;

    internal RuleLearnDialog(Window owner, AiOptions options, ArchiveContents sample)
    {
        InitializeComponent();
        Owner = owner;

        _options = options;
        _sample = sample;
        _digest = ArchiveDigest.Build(sample);
        _flow = new RuleLearnFlow(sample, RuleStore.Load(keepCopy: true));

        PayloadBox.Text = _digest.Text;
        RuleList.ItemsSource = _flow.Rows;

        ApplyLanguage();
        ResultText.Text = _flow.LoadedMessage;

        if (_flow.CannotApply)
        {
            SendButton.IsEnabled = false;
            SendButton.ToolTip = _flow.CannotSendReason;
            ApplyButton.ToolTip = _flow.CannotApplyReason;
        }

        ShowRows();

        Closing += Dialog_Closing;
        Loaded += (_, _) => SendButton.Focus();

        // 読めなかったことは、ウィンドウが見えてから知らせる (#406)。
        // Loaded でなく ContentRendered で出す。Loaded はウィンドウがまだ見えていないうちに起きるので、
        // 警告が見えないウィンドウの持ち物になる (設定ファイルの警告と同じ)
        if (_flow.UnreadableWarning is { } warning)
        {
            EventHandler? shown = null;
            shown = (_, _) =>
            {
                ContentRendered -= shown;
                MessageBox.Show(this, warning, "Expzip", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            ContentRendered += shown;
        }
    }

    /// <summary>適用した決まりのうち使うものの数。適用していなければ 0。</summary>
    internal int SavedCount => _flow.SavedCount;

    private void ApplyLanguage()
    {
        Title = Strings.RuleDialogTitle;
        IntroText.Text = Strings.RuleIntro(Path.GetFileName(_sample.FilePath));
        SendLabel.Text = Strings.RuleSendLabel;
        PayloadText.Text = RuleLearnFlow.DescribeSending(_options, _digest);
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

    // ------------------------------------------------------------------ 尋ねる (#25)

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        // 適用できないのに、書庫の中の名前を送って料金をかけない (#406)
        if (_asking is not null || _flow.CannotApply)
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

        ResultText.Text = _flow.Add(estimate);

        if (estimate.Ok)
        {
            ShowRows();
        }
    }

    /// <summary>一覧を、中身に合わせて出し入れする。</summary>
    private void ShowRows()
    {
        var any = _flow.Rows.Count > 0;
        RuleList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        NoticeText.Visibility = any ? Visibility.Visible : Visibility.Collapsed;

        // 読み取りや削除のたびにここを通るので、押せるかもここで決める
        ApplyButton.IsEnabled = _flow.CanApply;

        // 一覧の行は Collapsed でも * のままでは場所を取り続ける。高さも入れ替える。
        // 読み取った後は一覧のほうが主役になるので、書庫詳細より広く取る (#75)
        RuleRow.Height = any ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
    }

    // ------------------------------------------------------------------ 残す (#26)

    private void ApplyButton_Click(object sender, RoutedEventArgs e) => Apply();

    /// <summary>適用して、結果の文を出す。</summary>
    /// <returns>ファイルに書けたか。</returns>
    private bool Apply()
    {
        var outcome = _flow.Apply();
        ResultText.Text = outcome.Message;
        return outcome.Applied;
    }

    /// <summary>適用していない変更があれば、閉じる前に尋ねる (#145)。</summary>
    /// <remarks>
    /// 「閉じる」でも × でも Esc でもここを通る。
    /// </remarks>
    private void Dialog_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_flow.AsksBeforeClosing)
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
    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column }
            || !ReferenceEquals(column, UseColumn))
        {
            return;
        }

        _flow.ToggleAll();
    }

    // ------------------------------------------------------------------ 消す (#98)

    /// <summary>
    /// 選んだ決まりを一覧から消す (#98)。
    /// </summary>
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
        var chosen = RuleList.SelectedItems.OfType<RuleRow>().ToList();

        if (chosen.Count == 0)
        {
            return;
        }

        ResultText.Text = _flow.Remove(chosen);
        ShowRows();
    }
}
