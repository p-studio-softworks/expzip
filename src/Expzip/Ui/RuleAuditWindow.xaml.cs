using System.IO;
using System.Windows;
using System.Windows.Media;
using Expzip.Ai;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Ui;

/// <summary>
/// 保存した決まりを書庫に当てた結果を1枚にまとめて出すウィンドウ (#27、仕様書 10.3節の4)。
/// </summary>
/// <remarks>
/// <para>
/// 一覧には旗を立てるが、**旗は見ているフォルダの中しか出ない**。深いところに
/// あるものは、そこへ行くまで気付けない。ここに全部を並べ、行を選ぶと本体側で
/// その項目へ飛ぶ。
/// </para>
/// <para>
/// 文と行の組み立て、「修正する」の印は <see cref="RuleAuditFlow"/> が受け持つ。
/// </para>
/// <para>
/// 検査結果のウィンドウ (#57) と同じ作りにしてある。別ウィンドウにして、開いたまま一覧を
/// 触れるようにする。閉じないと先へ進めないダイアログでは用を成さない。
/// </para>
/// </remarks>
// WPF が作る相方の宣言に合わせて public にしてある。決まりの型は internal の
// ままにしたいので、それらを受け渡す所だけ internal にする
public partial class RuleAuditWindow : Window
{
    /// <summary>旗。一覧に立てるものと同じ形にする。</summary>
    private const string GlyphFlag = "\uE7C1";

    /// <summary>丸に。「必ずある」はずのものが無いことを表す。</summary>
    private const string GlyphMissing = "\uE814";

    /// <summary>チェック。合っていないものが無かったことを表す。</summary>
    private const string GlyphClean = "\uE73E";

    /// <summary>丸に i。当てはまる場所が無く、調べられなかったことを表す (#178)。</summary>
    private const string GlyphSkipped = "\uE946";

    private readonly RuleAuditFlow _flow;

    private readonly Action<string> _jump;

    /// <summary>
    /// 「修正する」の印を本体のツリーと一覧に反映する先 (#88、#166)。
    /// 渡した項目だけに印を絞る。書庫のパスも渡す。
    /// </summary>
    private readonly Action<string, IReadOnlyCollection<string>> _applyMarks;

    /// <summary>書庫を読み直して当て直す先 (#87)。「適用する」で呼ぶ。</summary>
    private readonly Action _recheck;

    /// <summary>尋ねずに閉じるか。本体ごと閉じるときに立てる。</summary>
    private bool _discarding;

    /// <summary>一覧を作り直している最中か。作り直しの拍子に飛ばないための印。</summary>
    private bool _rebuilding;

    /// <param name="owner">本体のウィンドウ。閉じると一緒に閉じる。</param>
    /// <param name="audit">出す結果。</param>
    /// <param name="archivePath">当てた書庫。飛び先のタブを決めるのに使う。</param>
    /// <param name="marks">いま本体で印を絞っている項目。絞っていなければ <see langword="null"/>。</param>
    /// <param name="jump">行が選ばれたときに、書庫内のパスを渡す先。</param>
    /// <param name="applyMarks">「修正する」の印を本体に反映する先 (#166)。</param>
    /// <param name="recheck">書庫を読み直して当て直す先 (#87)。</param>
    internal RuleAuditWindow(
        Window owner, RuleAudit audit, string archivePath, IEnumerable<string>? marks,
        Action<string> jump, Action<string, IReadOnlyCollection<string>> applyMarks,
        Action recheck)
    {
        InitializeComponent();

        _flow = new RuleAuditFlow(audit, archivePath, marks);
        _jump = jump;
        _applyMarks = applyMarks;
        _recheck = recheck;
        Owner = owner;
        Closing += Window_Closing;

        ApplyLanguage();
    }

    /// <summary>いま出している結果の書庫。飛び先のタブを決めるのに使う。</summary>
    internal string ArchivePath => _flow.ArchivePath;

    /// <summary>新しい結果に差し替える。ウィンドウは開いたままにする。</summary>
    /// <param name="marks">本体で印を絞っている項目。絞っていなければ <see langword="null"/>。</param>
    /// <param name="reopen">開き直したか。当て直しの結果を出すときは <see langword="false"/>。</param>
    internal void ShowAudit(
        RuleAudit audit, string archivePath, IEnumerable<string>? marks, bool reopen)
    {
        _flow.Show(audit, archivePath, marks, reopen);
        ApplyLanguage();
        Activate();
    }

    /// <summary>本体ごと閉じるときに呼ぶ。印は本体と一緒に消えるので、尋ねない。</summary>
    internal void CloseWithoutAsking()
    {
        _discarding = true;
        Close();
    }

    /// <summary>文字をいまの言語で入れ直す (#23)。</summary>
    internal void ApplyLanguage()
    {
        Title = Strings.RuleAuditTitle(Path.GetFileName(ArchivePath));
        CloseButton.Content = Strings.InspectionClose;
        ApplyButton.Content = Strings.RuleApply;

        // 名前だけでは、書庫を読み直すことまでは分からない (#88)
        ApplyButton.ToolTip = Strings.RuleAuditApplyHint;
        HandleColumn.Header = Strings.RuleColumnHandle;

        // 前の結果の知らせは残さない。当て直した結果なら、一覧を作り直した後で言い直す
        ResultText.Text = string.Empty;

        // 合っていないものが何も無ければ、印を付ける相手も、確かめ直すものも無い
        ApplyButton.IsEnabled = !_flow.Clean;
        KindColumn.Header = Strings.RuleColumnKind;
        TargetColumn.Header = Strings.RuleAuditColumnTarget;
        MessageColumn.Header = Strings.RuleAuditColumnRule;

        BuildSummary();
        BuildRows();
    }

    private void BuildSummary()
    {
        HeadlineGlyph.Text = _flow.Clean ? GlyphClean : GlyphFlag;
        HeadlineGlyph.Foreground = _flow.Clean
            ? (Brush)FindResource("EncryptedBrush")
            : (Brush)FindResource("RuleBreakBrush");

        Headline.Text = _flow.Headline;
        SkippedLine.Text = _flow.Notice;
        SkippedLine.Visibility = _flow.Notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceLine.Text = _flow.Source;
    }

    private void BuildRows()
    {
        _rebuilding = true;
        FindingList.ItemsSource = _flow.BuildRows().Select(static row => new Row(row)).ToList();
        _rebuilding = false;

        TrimmedLine.Text = _flow.TrimmedNotice;
        TrimmedLine.Visibility = _flow.TrimmedNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 当て直しの結果を待っていたなら、ここで言う。
        // ダイアログではなくウィンドウの中に書く (#165)。押すたびに閉じさせる知らせは、
        // 印を付けただけのときには邪魔になる
        if (_flow.ConcludeRecheck() is { } told)
        {
            ResultText.Text = told;
        }
    }

    private void FindingList_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_rebuilding || FindingList.SelectedItem is not Row { Path: { } path })
        {
            return;
        }

        _jump(path);
    }

    /// <summary>
    /// 「修正する」の印を確定し、書庫を読み直して当て直す (#87、#166)。
    /// </summary>
    /// <remarks>
    /// 印を付けたときと、書庫を直したあとの確かめ直しの、どちらもこのボタンで行う。
    /// 本体の F5 に任せると、このウィンドウの中で結果が変わらず、直ったかが見えない。
    /// </remarks>
    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        _applyMarks(ArchivePath, _flow.Handled);
        _flow.BeginRecheck();
        _recheck();
    }

    /// <summary>適用していない印があれば、閉じる前に尋ねる (#166)。</summary>
    /// <remarks>
    /// 「閉じる」でも × でも Esc でもここを通る。ルールの推定のウィンドウ (#145) と同じ尋ね方。
    /// 閉じるときは書庫を読み直さない。印を本体に反映するだけにする。
    /// </remarks>
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_discarding && _flow.AsksBeforeClosing)
        {
            var answer = MessageBox.Show(
                this, Strings.RuleConfirmClose, "Expzip",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);

            if (answer == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (answer == MessageBoxResult.Yes)
            {
                _applyMarks(ArchivePath, _flow.Handled);
            }
        }

        // 閉じる前に本体を前に出す (#164)。このウィンドウからダイアログを出したあとに閉じると、
        // Windows は本体ではなく、その下にある別のアプリのウィンドウを前に出していた
        if (!_discarding)
        {
            Owner?.Activate();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>一覧の1行。<see cref="RuleAuditRow"/> に、印の形と色を添える。</summary>
    private sealed class Row(RuleAuditRow row)
    {
        /// <summary>自分で対処すると印を付けたか (#87)。</summary>
        public bool Handled
        {
            get => row.Handled;
            set => row.Handled = value;
        }

        public string Glyph => row.Kind switch
        {
            RuleAuditRowKind.Missing => GlyphMissing,
            RuleAuditRowKind.Broken => GlyphFlag,
            RuleAuditRowKind.Clean => GlyphClean,
            _ => GlyphSkipped,
        };

        /// <summary>
        /// 種類を表す色の名前 (#122)。**ブラシそのものではなく名前で持つ。**
        /// `ResourceDictionary` に入れたブラシは凍結されるため、テーマが切り替わるときはブラシごと
        /// 差し替わる。持ったままにすると前の色で残る。調べられなかった行は違反ではないので、色は付けない (#178)
        /// </summary>
        public string AccentKey => row.Kind switch
        {
            RuleAuditRowKind.Missing => "CautionBrush",
            RuleAuditRowKind.Broken => "RuleBreakBrush",
            RuleAuditRowKind.Clean => "EncryptedBrush",
            _ => string.Empty,
        };

        public string KindText => row.KindText;

        /// <summary>種類に添える説明 (#177)。無ければ <see langword="null"/>。</summary>
        public string? KindHint => row.KindHint;

        public Visibility HandleVisibility => row.CanHandle ? Visibility.Visible : Visibility.Hidden;

        public string Target => row.Target;

        public string Message => row.Message;

        /// <summary>飛び先の書庫内パス。飛べない行では <see langword="null"/>。</summary>
        public string? Path => row.Path;

        /// <summary>支援技術が読むこの行の名前 (#109)。</summary>
        public string RowName => row.RowName;
    }
}
