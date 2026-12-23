using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Threading;
using Expzip.Ai;
using Expzip.Archives;
using Expzip.Configuration;
using Expzip.Inspection;
using Expzip.Localization;
using Expzip.Splitting;
using Expzip.Ui;
using Microsoft.Win32;

namespace Expzip;

/// <summary>
/// メインウィンドウ。
/// エクスプローラーライクな2ペイン構成 (docs/SPEC.md 4.1節)。
/// </summary>
public partial class MainWindow : Window
{
    private const string AppName = "Expzip";

    /// <summary>開いているタブ (#22)。上限は設けない。</summary>
    private readonly ObservableCollection<ArchiveTab> _tabs = [];

    /// <summary>いま選ばれているタブ。1つも開いていなければ <see langword="null"/>。</summary>
    private ArchiveTab? Tab => ArchiveTabs.SelectedItem as ArchiveTab;

    /// <summary>いま見ている書庫。開いていなければ <see langword="null"/>。</summary>
    private ArchiveContents? Contents => Tab?.Contents;

    /// <summary>リストビューに表示している現在のフォルダ。</summary>
    private ArchiveFolder? CurrentFolder
    {
        get => Tab?.CurrentFolder;
        set
        {
            if (Tab is { } tab && value is not null)
            {
                tab.CurrentFolder = value;
            }
        }
    }

    /// <summary>現在の並び順。タブごとに覚える (仕様書 4.2)。</summary>
    private EntryColumn SortColumn
    {
        get => Tab?.SortColumn ?? EntryColumn.Name;
        set
        {
            if (Tab is { } tab)
            {
                tab.SortColumn = value;
            }
        }
    }

    private bool SortDescending
    {
        get => Tab?.SortDescending ?? false;
        set
        {
            if (Tab is { } tab)
            {
                tab.SortDescending = value;
            }
        }
    }

    /// <summary>
    /// ツリーの選択変更に反応してリストを差し替える処理を、
    /// こちらから選択を動かしたときに走らせないための抑止フラグ。
    /// </summary>
    private bool _suppressTreeSelection;

    /// <summary>実行中の処理の中断要求。処理中でなければ null (#37)。</summary>
    private CancellationTokenSource? _cancellation;

    /// <summary>非同期ドラッグで受け側が StartOperation を呼んだ後、展開開始・終了までのガード (#494)。</summary>
    private DragSession? _pendingAsyncSession;

    /// <summary>非同期・同期ドラッグの展開・パスワード確認を実行中か (#494)。閉じる操作を保留する判定に使う。</summary>
    private volatile bool _materializingDrag;

    /// <summary>書庫内移動のドロップ直後から完了までのガード (#446、#494)。</summary>
    private bool _pendingInternalMove;

    /// <summary>何らかの作業が進行中で、タブ切り替えや編集などを止めるべきか (#494)。</summary>
    private bool IsBusy => _cancellation is not null || Volatile.Read(ref _pendingAsyncSession) is not null || _pendingInternalMove;

    /// <summary>処理中にウィンドウを閉じられた。処理が終わり次第閉じる (#37)。</summary>
    private bool _closeWhenIdle;

    /// <summary>ウィンドウの終了手続きに入ったか・閉じたか (#494)。BG スレッドからの UI 呼び出し抑止に使う。</summary>
    private volatile bool _windowClosing;
    private volatile bool _windowClosed;

    /// <summary>exe と同じフォルダに保存する設定 (#2)。</summary>
    private readonly AppSettings _settings;

    /// <summary>
    /// 既定のアプリで開くために取り出したファイルの置き場 (#12)。
    /// 実際に取り出すまで作らない。一時フォルダに書けない環境でも、
    /// 書庫を見るだけなら支障なく使えるようにするため。
    /// </summary>
    private TempWorkspace? _temp;

    /// <summary>一時フォルダを用意できなかった。同じ知らせを繰り返さないための記録。</summary>
    private bool _tempUnavailableReported;

    /// <summary>外部のアプリで編集中のファイル (#16)。</summary>
    private readonly List<EditSession> _edits = [];

    /// <summary>編集中のファイルが書き換わっていないか見に行く巡回。</summary>
    private DispatcherTimer? _editWatch;

    /// <summary>開いている書庫が外で書き換わっていないか見に行く巡回 (#64)。</summary>
    private DispatcherTimer? _archiveWatch;

    /// <summary>巡回が前の回を追い越さないための印。遅い場所では1回が1秒を超える。</summary>
    private bool _watchingArchives;

    /// <summary>反映するかどうかを尋ねている最中。巡回が重ならないようにする。</summary>
    private bool _askingAboutEdit;

    /// <summary>終了前の書き戻しを済ませてから閉じる途中。</summary>
    private bool _closingAfterSave;

    /// <summary>閉じる操作のあと、読み取りの処理を待つ時間 (#294)。</summary>
    private static readonly TimeSpan StuckWorkWait = TimeSpan.FromSeconds(5);

    /// <summary>書庫を変えない処理の印 (#294)。戻らなければ、閉じる操作でプロセスを終了してよい。既定では付けない。</summary>
    private CancellationTokenSource? _abandonable;

    /// <summary>閉じる操作のあとの待ち時間を計るタイマー (#294)。</summary>
    private DispatcherTimer? _stuckWatch;

    /// <summary>ドラッグアウトの起点 (#17)。押した位置から一定以上動いたら開始する。</summary>
    private Point _dragOrigin;
    private bool _dragCandidate;

    /// <summary>
    /// 押した場所が、囲んで選ぶ (#205) の起点になる所だった。
    /// ドラッグアウトと同じく、一定以上動いたら始める。
    /// </summary>
    private bool _marqueeCandidate;

    /// <summary>行の下の余白で押した。動かさずに放したら、選択を外す。</summary>
    private bool _pressedOnBlank;

    /// <summary>複数選んであるうちの 1 行を押した。動かさずに放したら、その行だけを選ぶ。</summary>
    private EntryRow? _selectOnRelease;

    /// <summary>囲んで選んでいる最中。</summary>
    private bool _marqueeActive;

    /// <summary>囲み始めた位置。スクロールしても動かないよう、一覧の中身の座標で持つ。</summary>
    private Point _marqueeAnchor;

    /// <summary>Ctrl を押して始めたときの、元の選択。囲んだ行はこれに足す。</summary>
    private HashSet<EntryRow>? _marqueeBase;

    /// <summary>
    /// 今囲んでいる項目の範囲。段と枠の四角で持つ (#216)。詳細の形では 1 段に 1 個なので、行の範囲と同じ。
    /// </summary>
    private MarqueeBlock _marqueeBlock = MarqueeBlock.Empty;

    /// <summary>囲んでいて選択を書き換えている最中。1 行ごとの件数の数え直しを止める。</summary>
    private bool _marqueeSelecting;

    /// <summary>囲みながら一覧の外へ出たときに、自動でスクロールする。</summary>
    private DispatcherTimer? _marqueeScrollTimer;

    /// <summary>囲んでいる間、マウスをつかんでいる部品。</summary>
    private UIElement? _marqueeCapture;

    /// <summary>自分が始めたドラッグの最中。自分の一覧に落とし直されるのを防ぐ。</summary>
    private bool _draggingOut;

    /// <summary>進行中のドラッグ 1 回ごとの状態 (#43、#157、#494)。遅延通知が別ドラッグと混ざらないように分ける。</summary>
    private sealed class DragSession
    {
        public bool DroppedInside;
    }

    private DragSession? _activeDragSession;

    /// <summary>ツリーで押されたフォルダ。動かされたらドラッグアウトを始める (#17)。</summary>
    private ArchiveFolder? _treeDragFolder;

    /// <summary>
    /// 選択済みの項目をもう一度クリックしたときに始める、名前の変更の待ち合わせ (#44)。
    /// ダブルクリックと区別するため、少し待ってから始める。
    /// </summary>
    private DispatcherTimer? _renameClickTimer;
    private EntryRow? _pendingRenameRow;

    /// <summary>いま名前を書き換えている行。ウィンドウのどこかを押したら確定させる (#45)。</summary>
    private EntryRow? _editingRow;

    /// <summary>タブを足したり閉じたりしている最中。選択の変更に二重に反応しないための印 (#22)。</summary>
    private bool _switchingTab;

    /// <summary>タブの帯で押されたタブ。動かされたら並べ替えを始める (#208)。</summary>
    private ArchiveTab? _tabDragCandidate;
    private Point _tabDragOrigin;

    /// <summary>タブをドラッグして並べ替えている最中 (#208)。</summary>
    private bool _tabDragging;

    /// <param name="settings">
    /// 裏で読み始めた設定 (#398)。<see cref="App"/> が画面の組み立てと並べて読む。
    /// </param>
    internal MainWindow(Task<AppSettings> settings)
    {
        InitializeComponent();
        UpdateTitle(null);

        // タブをタイトルバーの中に置くか (#309)。ハイコントラストの切り替えにも付いていく
        ApplyTitleBar();
        SystemParameters.StaticPropertyChanged += SystemParameters_Changed;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= SystemParameters_Changed;

        // 詳細の形の列・台・行の型を控える。ほかの形 (#216) から戻るときに使う
        _detailsView = (GridView)EntryList.View;
        _detailsPanel = EntryList.ItemsPanel;
        _detailsItemStyle = EntryList.ItemContainerStyle;

        // 小アイコンと一覧の形では、中身が替わるたびに枠の幅を名前に合わせ直す (#216)
        ((INotifyCollectionChanged)EntryList.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                FitNameItemWidth();
            }
        };

        // 「場所」の列は検索の結果でだけ出す (#215)。XAML ではほかの列と並べて書き、ここで外しておく
        ShowLocationColumn(false);

        ArchiveTabs.ItemsSource = _tabs;
        _tabs.CollectionChanged += (_, _) => UpdateTabArea();

        // 読み終わるまで待つ。失敗は Load の中で既定の値になり、保存しないことを示す LoadProblem が付く (#399)。それ以外の例外は、
        // 包まずに元の例外のまま出す (.Result だと AggregateException に包まれる)
        _settings = settings.GetAwaiter().GetResult();

        // 画面に文字を貼る前に言語を決める (#23)。XAML には文言を書いていないため、
        // ApplyLanguage を呼ぶまでツールバーもステータスバーも空のまま
        Strings.Language = Strings.Resolve(_settings.Language);
        ApplySettings();
        ApplyLanguage();

        // 異常終了で消し残した一時ファイルを片付ける (#12)。
        // 起動を待たせたくないので裏で行い、結果も見ない。動いている別の
        // インスタンスの置き場は錠ファイルで守られているため巻き込まない。
        Task.Run(static () => TempWorkspace.CleanUpAbandoned(null));

        // 古いバージョンが取り出したアセンブリも片付ける (#305)。同じく裏で行う
        Task.Run(OldExtraction.CleanUp);

        // 引数で書庫を渡された場合はそれを開く。
        // ウィンドウが出来上がってからでないとエラー表示の親にできないため Loaded で行う。
        var args = Environment.GetCommandLineArgs();
        var argument = args.Length > 1 && File.Exists(args[1]) ? args[1] : null;

        // 設定ファイルを読めなかったら、そのことと、今回は保存しないことを知らせる (#399)。書庫を開くより先に出す。
        // Loaded でなく ContentRendered で出す (#406)。Loaded はウィンドウの枠を作る途中で起き、本体がまだ見えていない。
        // そこで出すと、警告は隠れた本体の持ち物になってタスクバーにボタンが無く、ほかのウィンドウの後ろに回ると
        // 見つけられない。その間は本体も出ないので、ウィンドウの無いプロセスが残ったように見える
        if (_settings.LoadProblem is { } problem)
        {
            EventHandler? shown = null;
            shown = async (_, _) =>
            {
                ContentRendered -= shown;
                MessageBox.Show(
                    this,
                    Strings.SettingsUnreadable(DataFolder.ForDisplay(problem.FilePath), DataFolder.ForDisplay(problem.KeptPath), problem.Failure),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);

                // 警告の間に、ほかのアプリからのドロップで書庫が開いていることがある。そのタブを置き換えないよう、新しいタブで開く。
                // タブが無ければ今までと同じ動きで、同じ書庫が既に開いていればそのタブに移る
                if (argument is not null)
                {
                    await OpenInTabAsync(argument);
                }
            };
            ContentRendered += shown;
        }
        else if (argument is not null)
        {
            Loaded += async (_, _) => await OpenArchiveAsync(argument);
        }
    }

    // ------------------------------------------------------------------ 操作

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.OpenDialogTitle,
            Filter = ArchiveFormats.OpenFilter,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            await OpenInTabAsync(dialog.FileName);
        }
    }

    /// <summary>タブの右の + から、新しい書庫を作って開く (#22)。</summary>
    private async void NewTabButton_Click(object sender, RoutedEventArgs e)
        => await CreateArchiveAsync();

    /// <summary>空の書庫を作り、新しいタブで開く。</summary>
    /// <param name="fileName">名前の初期値。省くと「新しい書庫.zip」。</param>
    /// <param name="initialDirectory">保存先の初期値。省くと開いている書庫の隣。</param>
    /// <returns>作った書庫のパス。取りやめた場合や作れなかった場合は <see langword="null"/>。</returns>
    private async Task<string?> CreateArchiveAsync(string? fileName = null, string? initialDirectory = null)
    {
        // 何かの処理中は受け付けない。ツールバーと違って + は止められないため
        if (IsBusy)
        {
            return null;
        }

        // 書庫を開いているなら、その隣に作るのが自然
        initialDirectory ??= Contents is null ? null : Path.GetDirectoryName(Contents.FilePath);

        var path = AskNewArchivePath(fileName ?? Strings.NewArchiveFileName, initialDirectory);
        if (path is null || !TryCreateEmptyArchive(path))
        {
            return null;
        }

        // 作ったらそのまま開く。中身は空なので、ここからファイルを追加していく
        await OpenInTabAsync(path);
        return path;
    }

    /// <summary>新しい書庫の名前と保存先を尋ねる。</summary>
    /// <returns>選ばれたパス。取りやめた場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 開いている書庫は選ばせない (#207)。空の書庫で置き換えると、そのタブが見ている中身が
    /// 下から消える。選んだものから作るときは、元の書庫の名前が初めの案になることもある。
    /// </remarks>
    private string? AskNewArchivePath(string fileName, string? initialDirectory)
    {
        var dialog = new SaveFileDialog
        {
            Title = Strings.NewArchiveDialogTitle,
            Filter = Strings.ZipFilter,
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = fileName,
            // 上書きの確認はダイアログ側に任せる。既存の書庫を選ぶと中身が消えるため
            OverwritePrompt = true,
        };

        if (!string.IsNullOrEmpty(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        while (dialog.ShowDialog(this) == true)
        {
            if (!_tabs.Any(t => string.Equals(t.FilePath, dialog.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                return dialog.FileName;
            }

            MessageBox.Show(
                this,
                Strings.CannotReplaceOpenArchive(Path.GetFileName(dialog.FileName)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return null;
    }

    /// <summary>空の書庫を作る。作れなかったら理由を出して <see langword="false"/>。</summary>
    private bool TryCreateEmptyArchive(string path)
    {
        try
        {
            ZipArchiveWriter.CreateEmpty(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(
                this,
                Strings.CreateArchiveFailed(path, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private async void RefreshMenuItem_Click(object sender, RoutedEventArgs e)
        => await ReloadArchiveAsync();

    /// <summary>いま見ている書庫を読み直す (#64)。</summary>
    private async Task ReloadArchiveAsync()
    {
        if (Contents is not null)
        {
            // 開き直したあとも同じ場所を表示できるよう、現在位置を覚えておく
            await OpenArchiveAsync(Contents.FilePath, CurrentFolder?.FullPath);
        }
    }

    /// <summary>書庫を読み込んで画面に反映する。</summary>
    /// <param name="path">書庫ファイルのパス。</param>
    /// <param name="restorePath">読み込み後に表示したい書庫内フォルダのパス。</param>
    /// <param name="inNewTab">別のタブとして開くかどうか (#22)。</param>
    /// <param name="quiet">
    /// 利用者が頼んでいない読み直しかどうか (#64)。真のときは、失敗や注意を
    /// ダイアログではなくステータスバーに出す。頼んでいない操作で手が止まるため。
    /// </param>
    /// <param name="openedFrom">
    /// 新しいタブを、このタブのすぐ右に置く (#207)。中の書庫ではないが、このタブから作った書庫のとき。
    /// </param>
    /// <returns>読み込めた場合は true。</returns>
    /// <remarks>
    /// 読み込みは別スレッドで行う。同期で読むと、大きな書庫やネットワーク上の
    /// 書庫でウィンドウが応答しなくなり、中断もできない (#39)。
    /// 読み込み中は今開いている書庫の表示をそのまま残し、成功した時点で差し替える。
    /// 中断や失敗のたびに画面が空になるのは、開き直しの操作で不便なため。
    /// </remarks>
    /// <param name="names">
    /// 名前の読み方 (#335)。省くと、同じ書庫をいまのタブで読み直すときはそのタブの読み方を引き継ぎ、
    /// ほかはいつもの読み方。中の書庫は親とは別に選び直すので、引き継がない。
    /// </param>
    private async Task<bool> OpenArchiveAsync(
        string path, string? restorePath = null, bool inNewTab = false, bool quiet = false,
        NestSession? nest = null, ArchiveTab? openedFrom = null, NameReading? names = null)
    {
        // 他の処理の最中は受け付けない。ツールバーは SetBusy で止めているが、
        // 最近使った書庫のメニューやコマンドライン起動など別の入口もある。
        if (IsBusy)
        {
            return false;
        }

        // 同じ書庫を読み直すときは、ツリーで開いていたフォルダを覚えておく。
        // ノードは読み込みのたびに作り直すため、控えておかないと表示先の祖先しか
        // 開かれず、追加や名前の変更のたびにツリーが畳まれてしまう (#49)。
        var expanded = !inNewTab && Contents is not null
                       && string.Equals(Contents.FilePath, path, StringComparison.OrdinalIgnoreCase)
            ? CollectExpanded(Contents.Root)
            : null;

        ArchiveContents contents;

        var reading = names
                      ?? (!inNewTab && Contents is { } current
                          && string.Equals(current.FilePath, path, StringComparison.OrdinalIgnoreCase)
                          ? current.Names
                          : NameReading.Default);

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _abandonable = cancellation;
        SetBusy(true);

        // 読み始める前に控える (#64)。読んだあとに控えると、読んでいる最中の
        // 書き換えを「読み込み済み」と取り違え、古い中身を出したままになる
        var stamp = FileStamp.Read(path);

        var fileName = Path.GetFileName(path);
        var progress = new Progress<OpenProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = p.Share is null
                ? Strings.Reading(fileName, p.DoneEntries, p.TotalEntries)
                : Strings.ReadingShare(fileName, p.Percent);
        });

        // 名前まで暗号化した 7z と RAR5 (#539) で、読むのに使ったパスワード。読めたら覚える
        string? password = null;

        try
        {
            // 名前まで暗号化した書庫は、パスワードが無いと一覧を作れない。読む処理が形式を添えて知らせてきたときだけ尋ねる。
            // 覚えているパスワード (外で書き換えられたときの読み直しなど) があれば、先にそれで読む
            var usingKnown = false;
            var retry = false;
            var maybeDamaged = false;
            var passwordFormat = ArchiveFormat.Zip;
            while (true)
            {
                try
                {
                    var attempt = password;
                    contents = await Task.Run(
                        () => ArchiveReader.Open(path, reading, progress, cancellation.Token, attempt), cancellation.Token);
                    break;
                }
                catch (EncryptedHeaderException ex) when (ex.PasswordFormat is not null && password is null)
                {
                    passwordFormat = ex.PasswordFormat.Value;
                    if (_passwords.TryGetValue(path, out var known))
                    {
                        password = known;
                        usingKnown = true;
                        continue;
                    }
                }
                catch (Exception ex) when (password is not null && ex is WrongPasswordException or WrongPasswordOrDamagedException)
                {
                    if (usingKnown)
                    {
                        // 覚えていたものが合わない。打ったのは今ではないので、「違います」とは言わずに尋ねる
                        _passwords.Remove(path);
                        usingKnown = false;
                    }
                    else
                    {
                        retry = true;
                        maybeDamaged = ex is WrongPasswordOrDamagedException;
                    }
                }

                password = AskOpenPassword(path, passwordFormat, retry, maybeDamaged);
                if (password is null)
                {
                    // 取り消したら開かない。頼まれた操作を取りやめただけなので、知らせない
                    ShowIdleStatus();
                    return false;
                }
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage.Text = Strings.ReadCancelled;
            return false;
        }
        catch (InvalidDataException) when (!quiet && nest is null && ZipSalvage.LooksTruncated(path))
        {
            // 末尾が欠けた ZIP は、断るときに書き直しを提案する (#217)。書き直しは
            // 読み込みの後始末 (finally) が済んでから始める
            ShowIdleStatus();
            _ = Dispatcher.BeginInvoke(() => OfferSalvage(path, Strings.SalvageOfferOnOpen(path)));
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // 頼まれていない読み直しでは、いま出している中身をそのまま残す。
            // 外のアプリが書き換えている途中なら、次に変わったときにまた試せる
            if (quiet)
            {
                StatusMessage.Text = Strings.ReloadFailed(Path.GetFileName(path), Strings.Reason(ex));
                return false;
            }

            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.OpenArchiveFailed(path, Strings.Reason(ex)),
                AppName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            // 読み込み中に閉じられていた場合は、ここで閉じる
            if (_closeWhenIdle)
            {
                Close();
            }
        }

        // 閉じる途中なら画面を作り直さない
        if (_closeWhenIdle)
        {
            return false;
        }

        // 名前まで暗号化した書庫のパスワードは、ほかの書庫と同じく、タブを閉じるまで覚える (#539)。
        // 展開、中身を読む操作、ハッシュ値、検査で尋ね直さない
        if (password is not null)
        {
            _passwords[path] = password;
        }

        if (expanded is not null)
        {
            ApplyExpanded(contents.Root, expanded);
        }

        // 新しいタブで開くか、いまのタブを差し替えるか (#22)
        if (inNewTab || Tab is null)
        {
            AddTab(new ArchiveTab(contents) { Nest = nest }, openedFrom);
        }
        else
        {
            Tab.Contents = contents;
        }

        Tab!.MarkRead(stamp);
        StartArchiveWatch();

        // 中の書庫は一時ファイルで、終えると消えるので、履歴には載せない (#254)。
        // 削除などのあとの読み直しは nest を渡さずに呼ぶので、引数ではなくタブで見る
        if (Tab.Nest is null)
        {
            RememberRecent(path);
        }

        var target = restorePath is null ? contents.Root : FindFolder(contents.Root, restorePath) ?? contents.Root;
        CurrentFolder = target;

        ShowActiveTab();

        StatusMessage.Text = DescribeArchive(contents, Tab?.Audit);

        // 中身を取り出せないものが混じっている場合は、開いた時点で知らせる (#19)。
        // ZIP はパスワードを入れれば取り出せるため、ここでは黙っている (#20)
        if (contents.HasEncryptedEntries && !contents.RequiresPassword && !quiet)
        {
            MessageBox.Show(
                this,
                Strings.EncryptedEntriesNotice,
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // 索引が 2 つある書庫は、開いた時点で知らせる (#396)。検査をせずにハッシュ値だけを見る人にも伝わるように
        if (contents.HasSplitDirectory && !quiet)
        {
            MessageBox.Show(
                this,
                Strings.SplitDirectoryNotice,
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // パスが通常ではない項目を含む書庫は、開いた時点で気付けるようにする (#36)。
        // 一覧から隠すのではなく警告を添える。隠すと書庫に何が入っているかを
        // 確認できなくなり、かえって危険なため。
        SuspiciousWarningItem.Visibility = contents.SuspiciousCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        SuspiciousWarningText.Text = Strings.SuspiciousCount(contents.SuspiciousCount);
        TotalSizeInfo.Text = Strings.TotalSize(
            contents.TotalLength, contents.TotalCompressedLength);

        return true;
    }

    // ------------------------------------------------------------------ 最近使った書庫

    /// <summary>履歴に残す件数。設定を読むときも同じ数で切る (#399)。</summary>
    private const int RecentLimit = SettingsStore.RecentLimit;

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (RecentButton.ContextMenu is not { } menu)
        {
            return;
        }

        BuildRecentMenu(menu);
        menu.PlacementTarget = RecentButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void BuildRecentMenu(ContextMenu menu)
    {
        menu.Items.Clear();

        if (_settings.RecentArchives.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = Strings.RecentEmpty, IsEnabled = false });
            return;
        }

        var index = 1;
        foreach (var path in _settings.RecentArchives)
        {
            // ファイル名の _ がアクセスキー扱いにならないよう二重にする
            var label = Path.GetFileName(path).Replace("_", "__");

            var item = new MenuItem
            {
                Header = $"_{index % 10} {label}",
                ToolTip = path,
                Tag = path,
                IsEnabled = !IsBusy,
            };

            item.Click += RecentItem_Click;
            menu.Items.Add(item);
            index++;
        }

        menu.Items.Add(new Separator());

        var clear = new MenuItem { Header = Strings.ClearRecent };
        clear.Click += (_, _) =>
        {
            _settings.RecentArchives.Clear();
            SettingsStore.TrySave(_settings);
        };
        menu.Items.Add(clear);
    }

    private async void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string path })
        {
            return;
        }

        // 履歴に載せたあとで移動や削除をされていることがある
        if (!File.Exists(path))
        {
            MessageBox.Show(
                this,
                Strings.RecentMissing(path),
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);

            _settings.RecentArchives.RemoveAll(
                p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            SettingsStore.TrySave(_settings);
            return;
        }

        await OpenInTabAsync(path);
    }

    /// <summary>開いた書庫を履歴の先頭に移す。</summary>
    private void RememberRecent(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        // 「更新」や追加・削除のあとの読み直しでも呼ばれる。
        // 既に先頭なら中身は変わらないので、設定ファイルへの書き込みも省く
        if (_settings.RecentArchives.Count > 0
            && string.Equals(_settings.RecentArchives[0], full, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.RecentArchives.RemoveAll(
            p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        _settings.RecentArchives.Insert(0, full);

        if (_settings.RecentArchives.Count > RecentLimit)
        {
            _settings.RecentArchives.RemoveRange(
                RecentLimit, _settings.RecentArchives.Count - RecentLimit);
        }

        // 終了時だけでなくこの時点で保存する。異常終了しても履歴が残るように
        SettingsStore.TrySave(_settings);
    }

    // ------------------------------------------------------------------ 削除

    private void EntryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // エクスプローラーと同じく、項目の上と何もない所とで出す項目を分ける (#289)。
        // キーボードで開いたとき (位置が -1) は、選んでいる項目があれば項目の上のメニュー
        var onRow = e.CursorLeft < 0 && e.CursorTop < 0
            ? EntryList.SelectedItems.Count > 0
            : e.OriginalSource is DependencyObject source
              && ItemsControl.ContainerFromElement(EntryList, source) is ListViewItem;
        foreach (var element in EntryList.ContextMenu.Items.OfType<FrameworkElement>())
        {
            element.Visibility = (element.Tag as string == "Row") == onRow ? Visibility.Visible : Visibility.Collapsed;
        }

        var editable = SelectedRowsForEdit();

        DeleteMenuItem.IsEnabled = CanEdit && editable.Count > 0;

        // 「開く」は1件だけを対象にする。複数選んだまま開くと、
        // 選んだ数だけアプリが立ち上がって収拾がつかない (#12)
        OpenMenuItem.IsEnabled = Contents is not null
                                 && !IsBusy
                                 && EntryList.SelectedItems.Count == 1
                                 && editable.Count == 1;

        // 新しいタブで開けるのは、Expzip が読めるかもしれないファイルだけ (#206)。
        // 読めないものは押してから断るのではなく、押せなくしておく。フォルダーはその場で中へ入る
        OpenInTabMenuItem.IsEnabled = OpenMenuItem.IsEnabled
                                      && EntryList.SelectedItem is EntryRow { Entry: { } entry }
                                      && ArchiveFormats.MayOpen(entry.Name);

        // 新しい書庫は、ファイルでもフォルダーでも、いくつ選んでも作れる (#207)。
        // 取り出すだけなので、読み取りのみの形式でも使える
        NewArchiveFromSelectionMenuItem.IsEnabled = Contents is not null
                                                    && !IsBusy
                                                    && editable.Count > 0;

        // ハッシュ値も取り出すだけなので、どの形式でも使える (#259)。
        // 書庫ファイルそのものの値も出すので、何も選んでいなくても使える (#283)
        HashMenuItem.IsEnabled = Contents is not null && !IsBusy;
        ArchiveHashMenuItem.IsEnabled = HashMenuItem.IsEnabled;

        // コメントを持つのは ZIP だけ (#258)。書き換えられない書庫でも見ることはできる
        // 空のコメントを見るだけの窓は開いても仕方がないので、書き換えられない書庫では押せなくする
        CommentMenuItem.IsEnabled = Contents is { Comment: { } comment }
                                    && !IsBusy
                                    && (comment.Length > 0 || ContentsEditable);

        // 名前の変更も1件ずつ (#15)
        RenameMenuItem.IsEnabled = OpenMenuItem.IsEnabled && CanEdit;

        // フォルダの作成は選択と関係なく、何もない場所を押したときも使える (#50)
        NewFolderMenuItem.IsEnabled = CanEdit;

        // 選ぶだけなので、書き換えられない書庫でも使える (#286)。検索の結果なら結果の行が対象
        var hasRows = Contents is not null && EntryList.Items.Count > 0;
        SelectAllMenuItem.IsEnabled = hasRows;
        InvertSelectionMenuItem.IsEnabled = hasRows;

        // 読み直しは選んでいるかどうかに関わらず使える (#64)
        RefreshMenuItem.IsEnabled = Contents is not null && !IsBusy;

        // 元に戻すも選択と関係ない (#260)。何を戻すかを名前に添える
        var undoable = Contents is { } current ? _undoHistory.Peek(current.FilePath) : null;
        UndoMenuItem.Header = Strings.MenuUndo(undoable);
        UndoMenuItem.IsEnabled = undoable is not null && !IsBusy && Contents is { Names.IsDefault: true };

        // 表示の形と並べ替え (#216)。中身は開くたびに作り、いまの選び方に印を付ける
        FillViewItems(ViewMenuItem.Items);
        BuildSortMenu();
        ViewMenuItem.IsEnabled = Contents is not null;
        SortMenuItem.IsEnabled = Contents is not null && !IsBusy;
    }

    private async void NewFolderMenuItem_Click(object sender, RoutedEventArgs e)
        => await CreateFolderAsync();

    private void SelectAllMenuItem_Click(object sender, RoutedEventArgs e)
        => EntryList.SelectAll();

    private void InvertSelectionMenuItem_Click(object sender, RoutedEventArgs e)
        => InvertSelection();

    /// <summary>
    /// 一覧の選択をまとめて入れ替える。<see cref="ListBox"/> が自分の中だけで使えるようにしている仕組み。
    /// </summary>
    /// <remarks>
    /// 1 個ずつ足したり外したりすると、そのたびに選択の変化を知らせ直す。
    /// 10 万個の書庫で半分を切り替えると 3 分かかった (#286)。まとめて入れ替えれば知らせは 1 回で済む
    /// </remarks>
    private static readonly Func<ListBox, IEnumerable, bool> SetSelectedItems =
        typeof(ListBox).GetMethod("SetSelectedItems", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ListBox, IEnumerable, bool>>();

    /// <summary>選んでいる項目と選んでいない項目を入れ替える (#286、エクスプローラーの「選択の切り替え」)。</summary>
    private void InvertSelection()
    {
        var selected = EntryList.SelectedItems.Cast<object>().ToList();

        // 選んでいるものが少なければ、すべて選んでから外す。すべて選ぶのは一覧が速く済ませる。
        // 10 万個のうち 1 個を選んでいるとき、まとめて入れ替えると 7 秒、こちらは 0.6 秒
        if (selected.Count <= FewSelected)
        {
            EntryList.SelectAll();
            foreach (var item in selected)
            {
                EntryList.SelectedItems.Remove(item);
            }

            return;
        }

        var chosen = selected.ToHashSet(ReferenceEqualityComparer.Instance);
        SetSelectedItems(EntryList, EntryList.Items.Cast<object>().Where(item => !chosen.Contains(item)).ToList());
    }

    /// <summary>1 個ずつ外しても待たせない数。1 個外すのに数ミリ秒かかる。</summary>
    private const int FewSelected = 100;

    /// <summary>
    /// ツリーを右クリックしたら、押された節へ移ってからメニューを出す (#50)。
    /// 選ばれている場所と違う節を押したのに、別の場所にフォルダができるのを防ぐ。
    /// </summary>
    private void FolderTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FolderUnder(e.OriginalSource as DependencyObject) is not { } folder
            || (ReferenceEquals(folder, CurrentFolder) && !Searching))
        {
            return;
        }

        MoveTo(folder);
    }

    private void FolderTree_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 押せる条件は一覧のメニューと同じ (#282)。いちばん上の節は書庫そのものなので、
        // フォルダーを対象にする項目 (新しい書庫、名前の変更、削除) は押せない
        var idle = Contents is not null && !IsBusy;
        var folder = TreeFolderRows().Count == 1;

        TreeNewArchiveMenuItem.IsEnabled = idle && folder;
        TreeRenameMenuItem.IsEnabled = idle && folder && CanEdit;
        TreeDeleteMenuItem.IsEnabled = idle && folder && CanEdit;

        // ハッシュ値はいちばん上でも出せる。書庫ファイルの値だけになる (#283)
        TreeHashMenuItem.IsEnabled = idle;
        TreeCommentMenuItem.IsEnabled = Contents is { Comment: { } comment }
                                        && !IsBusy
                                        && (comment.Length > 0 || ContentsEditable);
        TreeNewFolderMenuItem.IsEnabled = CanEdit;
        TreeRefreshMenuItem.IsEnabled = idle;

        var undoable = Contents is { } current ? _undoHistory.Peek(current.FilePath) : null;
        TreeUndoMenuItem.Header = Strings.MenuUndo(undoable);
        TreeUndoMenuItem.IsEnabled = undoable is not null && !IsBusy;
    }

    /// <summary>
    /// ツリーで選んでいる節のフォルダーを、一覧の行と同じ形で返す (#282)。一覧の操作をそのまま使うため。
    /// いちばん上の節 (書庫そのもの) や、選んでいなければ空。
    /// </summary>
    private List<EntryRow> TreeFolderRows()
        => FolderTree.SelectedItem is ArchiveFolder { Parent: { } parent } folder
            ? [new EntryRow { Name = folder.Name, Kind = EntryRowKind.Folder, Folder = folder, Parent = parent }]
            : [];

    private async void TreeNewArchiveMenuItem_Click(object sender, RoutedEventArgs e)
        => await CreateArchiveFromSelectionAsync(TreeFolderRows());

    private void TreeHashMenuItem_Click(object sender, RoutedEventArgs e) => ShowHashes(TreeFolderRows());

    private void TreeRenameMenuItem_Click(object sender, RoutedEventArgs e) => RenameTreeFolder();

    private async void TreeDeleteMenuItem_Click(object sender, RoutedEventArgs e) => await DeleteTreeFolderAsync();

    /// <summary>
    /// ツリーにフォーカスがあるときのキー (#282)。一覧と同じく F2 で名前の変更、Del で削除、
    /// Ctrl+Shift+N で新しいフォルダー。対象は一覧で選んでいるものではなく、ツリーで選んでいる節。
    /// </summary>
    private async void FolderTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (_editingRow is not null || e.OriginalSource is TextBoxBase)
        {
            return;
        }

        if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            RenameTreeFolder();
        }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await DeleteTreeFolderAsync();
        }
        else if (e.Key == Key.N && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            await CreateFolderAsync();
        }
    }

    /// <summary>ツリーの節の上で名前を書き換え始める (#282)。確定の仕方は一覧と同じ。</summary>
    private void RenameTreeFolder()
    {
        if (!CanEdit || IsBusy || TreeFolderRows() is not [var row]
            || FindTreeViewItem(FolderTree, row.Folder!) is not { } container
            || FindDescendant<TextBox>(container, box => ReferenceEquals(FindAncestor<TreeViewItem>(box), container))
                is not { } box)
        {
            return;
        }

        box.DataContext = row;
        BeginEditing(row);
    }

    /// <summary>ツリーで選んでいる節のフォルダーを消す (#282)。消したら一つ上のフォルダーへ移る。</summary>
    private Task DeleteTreeFolderAsync()
        => TreeFolderRows() is [var row] ? DeleteAsync([row], row.Parent.FullPath) : Task.CompletedTask;

    private async void DeleteMenuItem_Click(object sender, RoutedEventArgs e)
        => await DeleteSelectedAsync();

    private async void RenameMenuItem_Click(object sender, RoutedEventArgs e)
        => await RenameSelectedAsync();

    /// <summary>
    /// 名前を書き換えている最中に、入力欄の外を押したら確定する (#45)。
    /// </summary>
    /// <remarks>
    /// 入力欄から離れたことは <see cref="RenameBox_LostKeyboardFocus"/> でも拾えるが、
    /// 一覧の余白やツリーの空き部分を押しても入力欄はフォーカスを手放さない。
    /// エクスプローラーと同じく、そこで終わるようにする。
    /// </remarks>
    private async void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var row = _editingRow;
        if (row is null || !row.IsEditing)
        {
            return;
        }

        // 入力欄そのものの上なら、文字を選ぶための操作なので触らない
        if (e.OriginalSource is DependencyObject source
            && FindAncestor<TextBox>(source) is { DataContext: EntryRow clicked }
            && ReferenceEquals(clicked, row))
        {
            return;
        }

        await CommitRenameAsync(row, row.EditName);
    }

    // ------------------------------------------------------------------ 名前の変更 (#15)

    /// <summary>
    /// 選択している1件の名前を、一覧の上でその場で書き換え始める。
    /// </summary>
    /// <remarks>
    /// エクスプローラーと同じく、ダイアログは出さない。
    /// </remarks>
    private Task RenameSelectedAsync()
    {
        if (!CanEdit || CurrentFolder is null)
        {
            return Task.CompletedTask;
        }

        var rows = SelectedRowsForEdit();
        if (rows.Count != 1)
        {
            return Task.CompletedTask;
        }

        var row = rows[0];
        BeginEditing(row);
        return Task.CompletedTask;
    }

    /// <summary>入力欄が現れたら、そこに入力できる状態にする。</summary>
    private static void PrepareRenameBox(TextBox box)
    {
        if (box.DataContext is not EntryRow row || !row.IsEditing)
        {
            return;
        }

        // 列の無い形 (#216) の項目は、支援技術に見せる中身を控えたまま持っている。入力欄が現れたことを伝え直す。
        // 支援技術がたどるのは、部品の役 (peer) と、一覧が項目ごとに持つ役 (EventsSource) の両方
        if (FindAncestor<ListViewItem>(box) is { } item
            && UIElementAutomationPeer.FromElement(item) is { } peer)
        {
            peer.ResetChildrenCache();
            peer.EventsSource?.ResetChildrenCache();
        }

        // 入力欄の右クリック (#284)。書き換えを始めた入力欄にだけ作る。
        // Fluent のスタイルが既定のメニューを付けているので、空かどうかではなく自分のものかで見分ける
        if (!ReferenceEquals(box.ContextMenu?.Tag, RenameMenuTag))
        {
            box.ContextMenu = CreateRenameMenu(box);
        }

        box.Focus();
        Keyboard.Focus(box);

        // エクスプローラーと同じく拡張子を除いた部分だけを選ぶ。
        // 拡張子はそのまま使うことがほとんどで、毎回打ち直すのは煩わしい
        var stem = row.Folder is not null ? -1 : row.Name.LastIndexOf('.');
        if (stem > 0)
        {
            box.Select(0, stem);
        }
        else
        {
            box.SelectAll();
        }
    }

    private void RenameBox_Loaded(object sender, RoutedEventArgs e)
    {
        // 読み込みの途中でメニュー (#284) を差し替えると、スタイルを当てている最中と重なり、
        // 「Style プロパティを評価中に循環参照」で止まることがあった (#289 のテスト中)。表示されたときと同じく後回しにする
        if (sender is TextBox box)
        {
            box.Dispatcher.BeginInvoke(new Action(() => PrepareRenameBox(box)),
                DispatcherPriority.Input);
        }
    }

    private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // 行は使い回されるため、表示されたタイミングでも整える必要がある
        if (sender is TextBox box && e.NewValue is true)
        {
            box.Dispatcher.BeginInvoke(new Action(() => PrepareRenameBox(box)),
                DispatcherPriority.Input);
        }
    }

    private async void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not EntryRow row)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.IsEditing = false;
            _editingRow = null;

            // ツリーで書き換えていたら (#282)、ツリーの節へ戻す
            if (FindAncestor<TreeViewItem>(box) is { } node)
            {
                node.Focus();
            }
            else
            {
                EntryList.Focus();
            }

            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitRenameAsync(row, box.Text);
        }
    }

    private async void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // エクスプローラーと同じく、他所をクリックした場合も確定させる
        if (sender is TextBox box && box.DataContext is EntryRow row && row.IsEditing)
        {
            // 入力欄の右クリックのメニューへ移っただけなら、まだ書き換えている (#284)
            if (box.ContextMenu is { IsOpen: true })
            {
                return;
            }

            await CommitRenameAsync(row, box.Text);
        }
    }

    /// <summary>押された所が、名前を書き換えている入力欄の中か。</summary>
    private static bool InRenameBox(object? source)
        => source is DependencyObject element
           && FindAncestor<TextBox>(element) is { DataContext: EntryRow { IsEditing: true } };

    /// <summary>
    /// 名前の入力欄の中で押したら、選んでいる文字を外し、押した所から選び直せるようにする (#284)。
    /// </summary>
    /// <remarks>
    /// WPF の入力欄は、選んだ文字の上を押してなぞると、その文字を運ぶドラッグになる。
    /// 書き換えを始めたときは拡張子を除いた部分を選んでいるので、名前の一部をなぞって選べなかった。
    /// エクスプローラーと同じく、押した所から選び直す。Shift を押しているときは選択を広げるので外さない
    /// </remarks>
    private static void BeginSelectingInRenameBox(object? source)
    {
        if (source is DependencyObject element
            && FindAncestor<TextBox>(element) is { SelectionLength: > 0 } box
            && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            box.Select(box.SelectionStart, 0);
        }
    }

    /// <summary>名前の入力欄のメニューに付ける印。Fluent の既定のメニューと見分ける。</summary>
    private static readonly object RenameMenuTag = new();

    /// <summary>
    /// 名前の入力欄の右クリックのメニュー (#284)。
    /// </summary>
    /// <remarks>
    /// エクスプローラーと同じく、名前の一部を選んでコピーしたり、貼り付けたりできるようにする。
    /// Fluent のスタイルが付ける既定のメニューは 3 項目だけで、文言も表示の言語ではなく Windows の言語になる。
    /// </remarks>
    private static ContextMenu CreateRenameMenu(TextBox box)
    {
        MenuItem Item(string gesture, Action action)
        {
            var item = new MenuItem { InputGestureText = gesture };
            item.Click += (_, _) => action();
            return item;
        }

        var undo = Item("Ctrl+Z", () => box.Undo());
        var cut = Item("Ctrl+X", box.Cut);
        var copy = Item("Ctrl+C", box.Copy);
        var paste = Item("Ctrl+V", box.Paste);
        var delete = Item("Del", () => box.SelectedText = string.Empty);
        var selectAll = Item("Ctrl+A", box.SelectAll);

        var menu = new ContextMenu { Tag = RenameMenuTag };
        menu.Items.Add(undo);
        menu.Items.Add(new Separator());
        menu.Items.Add(cut);
        menu.Items.Add(copy);
        menu.Items.Add(paste);
        menu.Items.Add(delete);
        menu.Items.Add(new Separator());
        menu.Items.Add(selectAll);

        menu.Opened += (_, _) =>
        {
            // 文言は開くたびに入れる。書き換えの途中で表示の言語を変えることもある
            undo.Header = Strings.EditUndo;
            cut.Header = Strings.EditCut;
            copy.Header = Strings.EditCopy;
            paste.Header = Strings.EditPaste;
            delete.Header = Strings.EditDelete;
            selectAll.Header = Strings.EditSelectAll;

            var selected = box.SelectionLength > 0;
            undo.IsEnabled = box.CanUndo;
            cut.IsEnabled = selected;
            copy.IsEnabled = selected;
            delete.IsEnabled = selected;
            paste.IsEnabled = ClipboardHasText();
            selectAll.IsEnabled = box.SelectionLength < box.Text.Length;
        };

        // メニューを閉じたら、続けて入力できるように入力欄へ戻す
        menu.Closed += (_, _) =>
        {
            if (box.DataContext is EntryRow { IsEditing: true })
            {
                box.Focus();
            }
        };

        return menu;
    }

    /// <summary>クリップボードに文字があるか。ほかのアプリが使っている最中は読めないので、あるものとして扱う。</summary>
    private static bool ClipboardHasText()
    {
        try
        {
            return Clipboard.ContainsText();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return true;
        }
    }

    /// <summary>書き換えた名前を確定する。</summary>
    private async Task CommitRenameAsync(EntryRow row, string text)
    {
        if (!row.IsEditing)
        {
            return;
        }

        // 二重に走らせない。確定の途中で入力欄が消え、再び通知が来ることがある
        row.IsEditing = false;
        _editingRow = null;

        if (Contents is null || CurrentFolder is null || IsBusy)
        {
            return;
        }

        var newName = text.Trim();
        if (newName.Length == 0 || string.Equals(newName, row.Name, StringComparison.Ordinal))
        {
            return;
        }

        if (!ValidateNewName(newName, row))
        {
            return;
        }

        var isFolder = row.Folder is not null;
        var oldPath = isFolder ? row.Folder!.FullPath : row.Entry!.FullPath;

        // いま見ているフォルダーではなく、行が入っているフォルダー。検索の結果 (#215) では違う
        var parent = row.Parent.FullPath;
        var newPath = parent.Length == 0 ? newName : parent + "/" + newName;

        // いま見ているフォルダーそのもの (ツリーで書き換えたとき、#282) なら、新しい名前のフォルダーを見る
        var restore = ReferenceEquals(row.Folder, CurrentFolder) ? newPath : CurrentFolder.FullPath;
        await RunRenameAsync(Contents.FilePath, oldPath, newPath, isFolder, restore);
    }

    /// <summary>入力された名前が書庫内で使えるかを確かめ、駄目な理由を伝える。</summary>
    private bool ValidateNewName(string newName, EntryRow row)
    {
        // 区切り文字を許すと、名前の変更のつもりが移動になってしまう
        if (newName.IndexOfAny(['/', '\\']) >= 0)
        {
            ShowRenameProblem(Strings.RenameSeparatorNotAllowed);
            return false;
        }

        if (newName is "." or "..")
        {
            ShowRenameProblem(Strings.RenameReservedName);
            return false;
        }

        // 書庫に入れられても、展開した先で作れない名前にはしない
        var invalid = newName.IndexOfAny(Path.GetInvalidFileNameChars());
        if (invalid >= 0)
        {
            ShowRenameProblem(Strings.RenameInvalidCharacter(newName[invalid]));
            return false;
        }

        // 同じフォルダに同じ名前があると、展開時にどちらかが失われる
        var duplicated = row.Parent.Folders.Any(
                             f => !ReferenceEquals(f, row.Folder)
                                  && string.Equals(f.Name, newName, StringComparison.OrdinalIgnoreCase))
                         || row.Parent.Files.Any(
                             f => !ReferenceEquals(f, row.Entry)
                                  && string.Equals(f.Name, newName, StringComparison.OrdinalIgnoreCase));

        if (duplicated)
        {
            ShowRenameProblem(Strings.RenameDuplicate(newName));
            return false;
        }

        return true;
    }

    private void ShowRenameProblem(string message)
        => MessageBox.Show(this, message, AppName, MessageBoxButton.OK, MessageBoxImage.Warning);

    private async Task RunRenameAsync(
        string archivePath, string oldPath, string newPath, bool isFolder, string restorePath)
    {
        if (!TryGetPassword(out var password))
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var progress = new Progress<int>(done =>
        {
            StatusMessage.Text = Strings.Renaming(done);
        });

        RenameResult? result = null;
        var undo = await BeginUndoAsync(archivePath, UndoKind.Rename);
        try
        {
            result = await Task.Run(() => password is null
                ? ZipArchiveWriter.Rename(
                    archivePath, oldPath, newPath, isFolder, progress, cancellation.Token)
                : ZipEncryptedWriter.Move(
                    archivePath, [new PathChange(oldPath, newPath, isFolder)], password,
                    progress, cancellation.Token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, archivePath);
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.RenameFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (_closeWhenIdle || result is null)
        {
            return;
        }

        if (result.Cancelled)
        {
            StatusMessage.Text = Strings.RenameCancelled;
            return;
        }

        // 書庫が変わったので開き直す。フォルダ名を変えた場合は元の場所が
        // 無くなっているため、その親を表示する
        var restore = isFolder && restorePath.Length == 0 ? null : restorePath;
        await OpenArchiveAsync(archivePath, restore);
        StatusMessage.Text = Strings.RenameDone(result.Renamed);
    }

    /// <summary>
    /// 「一覧」の形 (#216) で、Home / End を先頭と最後の項目へ移す。
    /// </summary>
    /// <remarks>
    /// 一覧は End で「見えている範囲の下の端」にある項目を選ぶ。横に送る形では最後の列が埋まっていないことが多く、
    /// その手前の列の最後で止まってしまう。Shift などを押しているときは一覧に任せる。
    /// </remarks>
    private void EntryList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_shownView != EntryView.List
            || e.Key is not (Key.Home or Key.End)
            || Keyboard.Modifiers != ModifierKeys.None
            || e.OriginalSource is TextBoxBase
            || EntryList.Items.Count == 0)
        {
            return;
        }

        e.Handled = true;

        var row = EntryList.Items[e.Key == Key.End ? EntryList.Items.Count - 1 : 0];
        EntryList.SelectedItem = row;
        EntryList.ScrollIntoView(row);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (EntryList.ItemContainerGenerator.ContainerFromItem(row) is ListViewItem container)
            {
                container.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private async void EntryList_KeyDown(object sender, KeyEventArgs e)
    {
        // Enter でも開けるようにする。エクスプローラーと同じ操作感にするため (#12)
        if (e.Key == Key.Enter)
        {
            if (EntryList.SelectedItem is EntryRow row)
            {
                e.Handled = true;
                await ActivateAsync(row);
            }

            return;
        }

        // F2 で名前の変更。エクスプローラーと同じ操作 (#15)
        if (e.Key == Key.F2)
        {
            e.Handled = true;
            await RenameSelectedAsync();
            return;
        }

        // Ctrl+Shift+N で新しいフォルダ。これもエクスプローラーに合わせる (#50)
        if (e.Key == Key.N
            && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            await CreateFolderAsync();
            return;
        }

        if (e.Key != Key.Delete)
        {
            return;
        }

        e.Handled = true;
        await DeleteSelectedAsync();
    }

    /// <summary>
    /// いま開いているフォルダの中に、空のフォルダを作る (#50)。
    /// </summary>
    /// <remarks>
    /// エクスプローラーと同じく名前を尋ねるダイアログは出さず、仮の名前で作って
    /// その場で書き換えられる状態にする。名前の変更の仕組みをそのまま使えるため、
    /// 入力の検証や重複の扱いも一箇所で済む。
    /// </remarks>
    private async Task CreateFolderAsync()
    {
        if (!CanEdit || Contents is null || CurrentFolder is null
            || !TryGetPassword(out var password))
        {
            return;
        }

        // 検索の結果 (#215) には、作ったフォルダーの置き場が見えていない。
        // 探す前に見ていたフォルダーへ戻ってから作る
        LeaveSearch();

        var archivePath = Contents.FilePath;
        var parent = CurrentFolder.FullPath;
        var name = UniqueFolderName(CurrentFolder);
        var path = parent.Length == 0 ? name : parent + "/" + name;

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        StatusMessage.Text = Strings.CreatingFolder;

        var created = false;
        var undo = await BeginUndoAsync(archivePath, UndoKind.NewFolder);
        try
        {
            created = await Task.Run(() => password is null
                ? ZipArchiveWriter.CreateFolder(archivePath, path)
                : ZipEncryptedWriter.CreateFolder(archivePath, path, password));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidDataException or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, archivePath);
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.CreateFolderFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (_closeWhenIdle || !created)
        {
            return;
        }

        // 書庫が変わったので開き直す。同じ場所に戻る
        await OpenArchiveAsync(archivePath, parent);
        StatusMessage.Text = Strings.FolderCreated(name);

        // 作った直後は名前を打ち替えたいことがほとんど
        var row = EntryList.Items.OfType<EntryRow>()
            .FirstOrDefault(r => r.Folder is { } folder
                                 && string.Equals(folder.FullPath, path, StringComparison.Ordinal));

        if (row is null)
        {
            return;
        }

        EntryList.SelectedItem = row;
        EntryList.ScrollIntoView(row);
        BeginEditing(row);
    }

    /// <summary>
    /// 新しいフォルダに付ける、そのフォルダの中で重複しない名前。
    /// エクスプローラーと同じく、既にあれば番号を付けて避ける。
    /// </summary>
    private static string UniqueFolderName(ArchiveFolder folder)
    {
        var baseName = Strings.NewFolderName;

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in folder.Folders)
        {
            taken.Add(child.Name);
        }

        foreach (var file in folder.Files)
        {
            taken.Add(file.Name);
        }

        if (!taken.Contains(baseName))
        {
            return baseName;
        }

        for (var number = 2; ; number++)
        {
            var candidate = $"{baseName} ({number})";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async void PasswordButton_Click(object sender, RoutedEventArgs e)
        => await ChangePasswordAsync();

    /// <summary>
    /// 書庫のパスワードを付ける・変える・外す (#63)。
    /// </summary>
    /// <remarks>
    /// 書庫を作るときには尋ねない。作った後でも決められるようにしてある。
    /// 中身のある書庫に付けた場合は、既にあるエントリも暗号化し直す。
    /// </remarks>
    private async Task ChangePasswordAsync()
    {
        if (!CanEdit || Contents is not { } contents)
        {
            return;
        }

        // いまのパスワード。付いていれば尋ねる
        if (!TryGetPassword(out var current))
        {
            return;
        }

        var name = Path.GetFileName(contents.FilePath);
        var message = current is null
            ? Strings.SetPasswordPrompt(name)
            : Strings.ChangePasswordPrompt(name);

        var dialog = PasswordDialog.Change(this, message);
        if (dialog.ShowDialog() != true || dialog.Password is not { } entered)
        {
            return;
        }

        var next = entered.Length == 0 ? null : entered;

        if (next is null && current is null)
        {
            StatusMessage.Text = Strings.NoPasswordSet;
            return;
        }

        if (string.Equals(next, current, StringComparison.Ordinal))
        {
            StatusMessage.Text = Strings.PasswordUnchanged;
            return;
        }

        // 中身が無ければ暗号化するものが無い。合言葉だけ覚えておき、
        // 最初に何かを入れるときから暗号化する
        // パスワードの変更は戻せない (#509)。それまでの履歴も捨てる。前に削除した平文の中身を戻せないように
        if (contents.FileCount == 0)
        {
            _undoHistory.Clear(contents.FilePath);
            RememberPassword(contents.FilePath, next);
            StatusMessage.Text = next is null ? Strings.PasswordRemoved : Strings.PasswordSet;
            return;
        }

        await RunPasswordChangeAsync(contents.FilePath, current, next);
    }

    /// <summary>覚えている合言葉を差し替える。</summary>
    private void RememberPassword(string archivePath, string? password)
    {
        if (password is null)
        {
            _passwords.Remove(archivePath);
        }
        else
        {
            _passwords[archivePath] = password;
        }
    }

    /// <summary>書庫を作り直してパスワードを付け替える。</summary>
    private async Task RunPasswordChangeAsync(string archivePath, string? current, string? next)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var restore = CurrentFolder?.FullPath;

        // 暗号化のやり直しになるため、書庫全体を作り直すことになる (#20)
        ProgressIndicator.IsIndeterminate = true;
        StatusMessage.Text = next is null ? Strings.RemovingPassword : Strings.ApplyingPassword;

        var progress = new Progress<int>(done =>
        {
            StatusMessage.Text = Strings.Rebuilding(done);
        });

        var done = false;
        var undo = await BeginUndoAsync(archivePath, UndoKind.Password);
        try
        {
            done = await Task.Run(() => ZipEncryptedWriter.ChangePassword(
                archivePath, current, next, progress, cancellation.Token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, archivePath);
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.ChangePasswordFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            ProgressIndicator.IsIndeterminate = false;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (_closeWhenIdle || !done)
        {
            return;
        }

        RememberPassword(archivePath, next);
        await OpenArchiveAsync(archivePath, restore);

        // 読み直しで出た件数の代わりに、いま何をしたかを出す
        StatusMessage.Text = next is null ? Strings.PasswordRemoved : Strings.PasswordSetAes;
    }

    // ------------------------------------------------------------------ タブ (#22)

    /// <summary>
    /// 別の書庫を開く。開いていない書庫は新しいタブに出し、既に開いていれば
    /// そのタブへ移る (#22)。
    /// </summary>
    private async Task OpenInTabAsync(string path)
    {
        if (TrySwitchToOpenArchive(path))
        {
            return;
        }

        await OpenArchiveAsync(path, inNewTab: true);
    }

    /// <summary>
    /// タブの切り替えと開け閉め (#22)。ブラウザやエクスプローラーに合わせる。
    /// </summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // タブのドラッグは Esc でやめる。元の位置のまま (#208)
        if (_tabDragging)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                EndTabDrag();
            }

            return;
        }

        // 名前を書き換えている最中は、そちらの操作を優先する
        if (_editingRow is not null)
        {
            return;
        }

        if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;

            if (Tab is { } tab)
            {
                _ = CloseTabAsync(tab);
            }

            return;
        }

        // Ctrl+S で、中の書庫を親へ書き戻す (#30)
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            _ = SaveNestAsync();
            return;
        }

        // Ctrl+F / Ctrl+E / F3 で検索の欄へ (#215)。エクスプローラーと同じ
        if ((e.Key is Key.F or Key.E && Keyboard.Modifiers == ModifierKeys.Control)
            || (e.Key == Key.F3 && Keyboard.Modifiers == ModifierKeys.None))
        {
            e.Handled = true;
            FocusSearch();
            return;
        }

        // F5 で書庫を読み直す (#64)。ふだんは自分で読み直すので要らないが、
        // エクスプローラーと同じ操作を残しておく
        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _ = ReloadArchiveAsync();
            return;
        }

        // Ctrl+Tab で次のタブ、Ctrl+Shift+Tab で前のタブ
        if (e.Key is Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _tabs.Count > 1)
        {
            e.Handled = true;

            var index = Tab is { } current ? _tabs.IndexOf(current) : -1;
            var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
            ArchiveTabs.SelectedItem = _tabs[((index + step) % _tabs.Count + _tabs.Count) % _tabs.Count];
            return;
        }

        // Ctrl+Shift+1〜6 で表示の形を変える (#216)。数字はエクスプローラーと同じ割り当て
        // (エクスプローラーの 7 と 8 は、ここに無い形)
        if (e.Key is >= Key.D1 and <= Key.D6
            && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            if (!IsBusy)
            {
                SetView(Views[e.Key - Key.D1]);
            }

            return;
        }

        // Ctrl+Shift+PageUp / PageDown で、いまのタブを左右へ 1 つ動かす (#208)。
        // マウスを使わない人のため。ブラウザの一部と同じ。端では回り込まない
        if (e.Key is Key.PageUp or Key.PageDown
            && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)
            && Tab is { } moving)
        {
            e.Handled = true;
            if (IsBusy)
            {
                return;
            }

            var index = _tabs.IndexOf(moving) + (e.Key == Key.PageUp ? -1 : 1);
            if (index >= 0 && index < _tabs.Count)
            {
                MoveTab(moving, index);
            }
        }
    }

    /// <summary>
    /// 一つ上のフォルダへ。`..` の行を置かない代わりの手段 (#46)。
    /// </summary>
    /// <remarks>
    /// 一覧ではなくウィンドウで受ける (#212)。一覧が空だと入力先が一覧に無く、キーが届かないため。
    /// 文字の欄では奪わない。アドレスバーは書き換えられないので Backspace が素通りしてくるが、
    /// 場所を文字として選んでいる最中に、その場所が変わってしまう。
    /// Alt+↑ も同じ動き (#213)。文字を消すキーではないので、アドレスバーでも受け、区切りの帯へ戻してから移る
    /// (エクスプローラーと同じ)。Alt を押しながらのキーは <see cref="KeyEventArgs.SystemKey"/> に入る
    /// </remarks>
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_editingRow is not null)
        {
            return;
        }

        // 書き換えを元に戻す (#260)。文字の欄の中では、その欄の元に戻すが先に受け取る
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && e.OriginalSource is not TextBoxBase)
        {
            e.Handled = true;
            _ = UndoAsync();
            return;
        }

        // 戻る・進む (#309)。Alt+←/→ とキーボードの戻る・進むのキー。上へと同じく、文字を消すキーではないので
        // アドレスバーでも受ける。文字の欄では、Alt+←/→ は欄の中の操作に使わないので奪ってよい
        var alt = e.Key == Key.System && Keyboard.Modifiers == ModifierKeys.Alt;
        var walk = (alt && e.SystemKey == Key.Left) || e.Key == Key.BrowserBack ? true
            : (alt && e.SystemKey == Key.Right) || e.Key == Key.BrowserForward ? false
            : (bool?)null;
        if (walk is { } back)
        {
            if (e.OriginalSource == AddressBar)
            {
                ShowCrumbs();
                EntryList.Focus();
            }

            e.Handled = true;
            WalkHistory(back);
            return;
        }

        var altUp = alt && e.SystemKey == Key.Up;
        if (altUp && e.OriginalSource == AddressBar)
        {
            ShowCrumbs();
            EntryList.Focus();
        }
        else if (!(altUp || e.Key == Key.Back) || e.OriginalSource is TextBoxBase)
        {
            return;
        }

        e.Handled = true;
        GoUp();
    }

    /// <summary>XAML に書いたタイトルバーの作り (#309)。ハイコントラストの間は外しておき、戻ったら付け直す。</summary>
    private WindowChrome? _titleChrome;

    /// <summary>
    /// タブをタイトルバーの中に置くか、ふつうのタイトルバーの下に置くかを決める (#309)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// ハイコントラストでは、Windows が最小化・最大化・閉じるのボタンを描かない (実測)。
    /// 中身をタイトルバーまで広げたままだとボタンが無くなり、閉じることもできなくなる。
    /// そのときは Windows のふつうのタイトルバーに戻し、タブはその下に並べる。
    /// </para>
    /// <para>
    /// タイトルバーの中に置くときは、ウィンドウの背景を透かす。Windows のボタンは中身の下に描かれるので、
    /// 塗るとボタンが隠れる。背景はタイトルバーより下の段で塗ってある。
    /// </para>
    /// </remarks>
    private void ApplyTitleBar()
    {
        _titleChrome ??= WindowChrome.GetWindowChrome(this);
        var inTitleBar = !SystemParameters.HighContrast;

        WindowChrome.SetWindowChrome(this, inTitleBar ? _titleChrome : null);
        if (inTitleBar)
        {
            Background = Brushes.Transparent;
        }
        else
        {
            SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        }

        // ふつうのタイトルバーには、アイコンもボタンも Windows が出す
        TitleIcon.Visibility = inTitleBar ? Visibility.Visible : Visibility.Collapsed;
        CaptionButtonSpace.Visibility = inTitleBar ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabArea();
        Window_StateChanged(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ タブの帯の幅とスクロール (#315)

    private EqualTabPanel? TabStrip => ArchiveTabs.Template.FindName("TabStrip", ArchiveTabs) as EqualTabPanel;

    /// <summary>タブの帯に使える幅を決め、入りきらないならスクロールのボタンを出す。</summary>
    private void UpdateTabArea()
    {
        static double Outer(FrameworkElement e) => e.Visibility == Visibility.Collapsed
            ? 0
            : e.Width + e.Margin.Left + e.Margin.Right;

        // タブを並べた段の幅は見ない。中身より狭くならないので、ウィンドウを狭めても縮まない
        var width = Math.Max(0, TitleBar.ActualWidth - Outer(CaptionButtonSpace) - Outer(TitleIcon) - Outer(NewTabButton));
        TabArea.MaxWidth = width;

        var overflow = _tabs.Count * EqualTabPanel.MinTabWidth > width;
        TabScrollBack.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        TabScrollForward.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        TabStrip?.ShowSelected();
    }

    private void TitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabArea();

    private void TabStrip_ScrollChanged(object? sender, EventArgs e)
    {
        if (sender is EqualTabPanel strip)
        {
            TabScrollBack.IsEnabled = strip.CanScrollBack;
            TabScrollForward.IsEnabled = strip.CanScrollForward;
        }
    }

    private void TabScrollBack_Click(object sender, RoutedEventArgs e) => TabStrip?.Scroll(-1);

    private void TabScrollForward_Click(object sender, RoutedEventArgs e) => TabStrip?.Scroll(1);

    /// <summary>ハイコントラストを入れたり切ったりしたら、タイトルバーの作りを選び直す (#309)。</summary>
    private void SystemParameters_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            Dispatcher.BeginInvoke(ApplyTitleBar);
        }
    }

    /// <summary>
    /// 最大化したときに、画面の外へはみ出す分だけ中身を内側へ寄せる (#309)。
    /// </summary>
    /// <remarks>
    /// Windows は最大化したウィンドウの枠を画面の外へ出す。タイトルバーまで中身を広げたので (WindowChrome)、
    /// そのままでは枠の分だけタブの上やステータスバーの下が切れる
    /// </remarks>
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // ふつうのタイトルバーでは、Windows が枠の内側に収めてくれる
        RootPanel.Margin = WindowState == WindowState.Maximized && WindowChrome.GetWindowChrome(this) is not null
            ? SystemParameters.WindowResizeBorderThickness
            : new Thickness(0);
    }

    /// <summary>マウスの戻る・進むのボタン (#309)。エクスプローラーと同じく、ウィンドウのどこで押しても効く。</summary>
    private void Window_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            e.Handled = true;
            WalkHistory(back: e.ChangedButton == MouseButton.XButton1);
        }
    }

    /// <summary>タブを <paramref name="index"/> の位置へ動かす (#208)。動かしたタブは選んだままにする。</summary>
    /// <remarks>
    /// タブが持つ表示の状態はタブと一緒に動くので、画面は作り直さない。
    /// 中の書庫の親子は並びに頼っていないので、並べ替えても保存先は変わらない。
    /// </remarks>
    private void MoveTab(ArchiveTab tab, int index)
    {
        var from = _tabs.IndexOf(tab);
        if (from < 0 || from == index)
        {
            return;
        }

        var focused = Keyboard.FocusedElement is DependencyObject element
                      && FindAncestor<TabItem>(element)?.DataContext == tab;

        _switchingTab = true;
        try
        {
            _tabs.Move(from, index);
            ArchiveTabs.SelectedItem = tab;
        }
        finally
        {
            _switchingTab = false;
        }

        ArchiveTabs.UpdateLayout();
        if (ArchiveTabs.ItemContainerGenerator.ContainerFromItem(tab) is not TabItem item)
        {
            return;
        }

        // 動かしたタブに入力の位置があったなら、そのまま残す。キーボードで続けて動かせるように
        if (focused)
        {
            item.Focus();
        }

        // 読み上げで、動いたことと今の位置が分かるようにする
        (UIElementAutomationPeer.FromElement(item) ?? UIElementAutomationPeer.CreatePeerForElement(item))
            .RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.ImportantMostRecent,
                Strings.TabMoved(index + 1, _tabs.Count),
                "TabMoved");
    }

    /// <summary>タブを足して、それを選ぶ。</summary>
    /// <param name="tab">足すタブ。</param>
    /// <param name="openedFrom">中の書庫でなくても、このタブのすぐ右に置く (#207)。</param>
    private void AddTab(ArchiveTab tab, ArchiveTab? openedFrom = null)
    {
        _tabs.Insert(InsertionIndex(tab, openedFrom), tab);

        _switchingTab = true;
        try
        {
            ArchiveTabs.SelectedItem = tab;
        }
        finally
        {
            _switchingTab = false;
        }
    }

    /// <summary>新しいタブを差し込む位置。</summary>
    /// <remarks>
    /// 中の書庫は、親のタブのすぐ右に置く (#206)。右の端に足すと、タブが多いときに
    /// 親から離れて、どこから開いたのか分からなくなる。親の右に既にその子孫が並んでいれば、
    /// その後ろに付ける。エクスプローラーやブラウザーが、リンクから開いたタブを並べるのと同じ。
    /// 選んだものから作った書庫 (#207) も、作った元のタブを親とみなして同じように並べる。
    /// </remarks>
    private int InsertionIndex(ArchiveTab tab, ArchiveTab? openedFrom)
    {
        // 作っている間に元のタブが閉じられていたら、ふつうに開いたタブと同じく右の端
        var parent = ParentTabOf(tab)
                     ?? (openedFrom is not null && _tabs.Contains(openedFrom) ? openedFrom : null);
        if (parent is null)
        {
            return _tabs.Count;
        }

        var index = _tabs.IndexOf(parent) + 1;
        while (index < _tabs.Count && IsDescendantOf(_tabs[index], parent))
        {
            index++;
        }

        return index;
    }

    /// <summary>中の書庫のタブから、親の書庫のタブを引く。無ければ <see langword="null"/>。</summary>
    private ArchiveTab? ParentTabOf(ArchiveTab tab)
        => tab.Nest is { Orphaned: false } nest
            ? _tabs.FirstOrDefault(
                t => string.Equals(t.FilePath, nest.ArchivePath, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>親をたどって <paramref name="ancestor"/> に行き着くか。</summary>
    private bool IsDescendantOf(ArchiveTab tab, ArchiveTab ancestor)
    {
        // 親は必ずタブの中にあるので、タブの数より深くはならない。数えておくのは、
        // 思わぬ繋がりで輪になったときに抜けられるようにするため
        var current = ParentTabOf(tab);
        for (var depth = 0; current is not null && depth < _tabs.Count; depth++)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = ParentTabOf(current);
        }

        return false;
    }

    /// <summary>いま選ばれているタブの内容を画面に出す。</summary>
    private void ShowActiveTab()
    {
        if (Tab is not { } tab)
        {
            ClearView();
            return;
        }

        var contents = tab.Contents;

        FolderTree.ItemsSource = new[] { contents.Root };
        ExtractButton.IsEnabled = true;
        InspectButton.IsEnabled = true;
        SfxButton.IsEnabled = true;

        // 7z と tar は読み取りのみ。書き換える操作は出さない (#19)
        AddButton.IsEnabled = contents.IsEditable;
        PasswordButton.IsEnabled = contents.IsEditable;

        // コメントがあることは、開いた時点で気付けるようにする (#258)
        CommentItem.Visibility = string.IsNullOrEmpty(contents.Comment) ? Visibility.Collapsed : Visibility.Visible;

        // 保存は書庫の中の書庫でだけ意味がある (#30)
        SaveButton.Visibility = tab.Nest is null ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.IsEnabled = tab.Nest is not null;
        ShowSaveLabel(tab.Nest);

        // 旗を立てるには、一覧を作る前に当ててある必要がある (#27)
        EnsureAudit(tab);

        // 探している文字もタブごと (#215)
        ShowSearchBox(tab);

        // 表示の形もタブごと (#216)
        if (tab.View != _shownView)
        {
            ApplyView(tab.View);
        }

        SelectInTree(tab.CurrentFolder);
        Navigate(tab.CurrentFolder);
        RestoreSelection(tab);

        StatusMessage.Text = DescribeArchive(contents, tab.Audit);

        // 見ていない間に外で書き換えられていたら、ここで読み直す (#64)
        if (tab.NeedsReload && !IsBusy)
        {
            var name = tab.Title;
            var fromNest = tab.ReloadFromNest;
            tab.NeedsReload = false;
            tab.ReloadFromNest = false;

            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (await OpenArchiveAsync(tab.FilePath, tab.CurrentFolder.FullPath, quiet: true)
                    && ReferenceEquals(Tab, tab))
                {
                    StatusMessage.Text = fromNest
                        ? Strings.ReloadedAfterNestApply(name)
                        : Strings.ReloadedAfterExternalChange(name);
                }
            });
        }
    }

    /// <summary>タブに戻ったときに、前に選んでいた項目を選び直す。</summary>
    private void RestoreSelection(ArchiveTab tab)
    {
        if (tab.SelectedNames.Count == 0)
        {
            return;
        }

        var wanted = tab.SelectedNames.ToHashSet(StringComparer.Ordinal);

        foreach (var row in EntryList.Items.OfType<EntryRow>())
        {
            if (wanted.Contains(row.Name))
            {
                EntryList.SelectedItems.Add(row);
            }
        }

        if (EntryList.SelectedItem is EntryRow first)
        {
            EntryList.ScrollIntoView(first);
        }
    }

    /// <summary>書庫を1つも開いていない状態に戻す。</summary>
    private void ClearView()
    {
        FolderTree.ItemsSource = null;
        EntryList.ItemsSource = null;
        ShowLocationColumn(false);
        ShowSearchBox(null);
        ClearLocation();
        SuspiciousWarningItem.Visibility = Visibility.Collapsed;
        CommentItem.Visibility = Visibility.Collapsed;
        TotalSizeInfo.Text = string.Empty;
        SelectionInfo.Text = Strings.SelectionNone;
        StatusMessage.Text = Strings.NoArchiveOpen;
        EmptyStateMessage.Visibility = Visibility.Visible;
        EmptyStateMessage.Text = Strings.NoArchiveOpen;

        ExtractButton.IsEnabled = false;
        InspectButton.IsEnabled = false;
        SfxButton.IsEnabled = false;
        AddButton.IsEnabled = false;
        PasswordButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        SaveButton.Visibility = Visibility.Collapsed;

        // 書庫を1つも開いていないなら見張るものが無い (#64)
        _archiveWatch?.Stop();
    }

    private void ArchiveTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ArchiveTabs))
        {
            TabStrip?.ShowSelected();
        }

        // タブを足した直後は、開く処理の側で画面を作る
        if (_switchingTab || !ReferenceEquals(e.OriginalSource, ArchiveTabs))
        {
            return;
        }

        // 作業中・非同期ドラッグの展開待ち中はタブを切り替えず、元のタブへ戻す (#494)
        if (IsBusy && e.RemovedItems.Count > 0 && e.RemovedItems[0] is ArchiveTab previous)
        {
            _switchingTab = true;
            try
            {
                ArchiveTabs.SelectedItem = previous;
            }
            finally
            {
                _switchingTab = false;
            }

            return;
        }

        // 離れるタブの選択を控えておく。戻ってきたときに選び直すため (仕様書 4.2)
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is ArchiveTab leaving)
        {
            leaving.SelectedNames = EntryList.SelectedItems.OfType<EntryRow>()
                .Select(static r => r.Name)
                .ToList();
        }

        ShowActiveTab();
    }

    /// <summary>タブの帯を中ボタンで押したら、そのタブを閉じる (ブラウザと同じ)。</summary>
    private void ArchiveTabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source
            && FindAncestor<TabItem>(source)?.DataContext is ArchiveTab tab)
        {
            e.Handled = true;
            _ = CloseTabAsync(tab);
        }
    }

    // ------------------------------------------------------------------ タブの並べ替え (#208)

    // マウスをつかんで動かし、OLE のドラッグ＆ドロップは使わない。ウィンドウの外へは出さないので要らず、
    // 使うとファイルのドロップ (#41) や一覧からの取り出し (#18) と同じ道を通って取り違えやすい

    private void ArchiveTabs_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // × で押したときは閉じるだけ
        if (e.OriginalSource is not DependencyObject source || FindAncestor<ButtonBase>(source) is not null)
        {
            return;
        }

        // 押したタブが選ばれるのは TabItem に任せる。動かしたタブは選ばれたままになる
        _tabDragCandidate = FindAncestor<TabItem>(source)?.DataContext as ArchiveTab;
        _tabDragOrigin = e.GetPosition(ArchiveTabs);
    }

    private void ArchiveTabs_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDragging)
        {
            e.Handled = true;
            ShowTabDropMark(e.GetPosition(ArchiveTabs).X);
            return;
        }

        if (_tabDragCandidate is null || _tabs.Count < 2)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _tabDragCandidate = null;
            return;
        }

        // 押しただけの微妙な揺れでドラッグを始めない。判定は Windows の設定に合わせる
        var moved = e.GetPosition(ArchiveTabs) - _tabDragOrigin;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        // 帯の外へ出ても動きを受け取る
        _tabDragging = ArchiveTabs.CaptureMouse();
        if (_tabDragging)
        {
            e.Handled = true;
            ShowTabDropMark(e.GetPosition(ArchiveTabs).X);
        }
    }

    private void ArchiveTabs_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_tabDragging)
        {
            _tabDragCandidate = null;
            return;
        }

        e.Handled = true;

        var tab = _tabDragCandidate;
        var index = TabDropIndex(e.GetPosition(ArchiveTabs).X);
        EndTabDrag();

        if (tab is not null && index is { } to)
        {
            MoveTab(tab, to);
        }
    }

    /// <summary>ほかのウィンドウに移るなどでマウスを手放したら、動かさずにやめる。</summary>
    private void ArchiveTabs_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_tabDragging)
        {
            EndTabDrag();
        }
    }

    private void EndTabDrag()
    {
        // 先に印を下ろす。手放すと LostMouseCapture が来て、ここへ戻ってくる
        _tabDragging = false;
        _tabDragCandidate = null;
        TabDropMark.Visibility = Visibility.Collapsed;

        if (ArchiveTabs.IsMouseCaptured)
        {
            ArchiveTabs.ReleaseMouseCapture();
        }
    }

    /// <summary>
    /// 帯の <paramref name="x"/> で離したときに、つかんだタブが行く位置。
    /// 動かないなら <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// タブの左右の半分で、その手前か後ろかを決める。帯は折り返さない (#315) ので、
    /// 横の位置だけを見ればよい。
    /// </remarks>
    private int? TabDropIndex(double x)
    {
        var from = _tabDragCandidate is null ? -1 : _tabs.IndexOf(_tabDragCandidate);
        if (from < 0)
        {
            return null;
        }

        var gap = _tabs.Count;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (TabBounds(i) is { } bounds && x < bounds.Left + bounds.Width / 2)
            {
                gap = i;
                break;
            }
        }

        // 隙間の番号から、つかんだタブを抜いたあとの位置へ直す
        var to = gap > from ? gap - 1 : gap;
        return to == from ? null : to;
    }

    /// <summary>落とす位置に縦の線を出す。離しても動かない位置なら出さない。</summary>
    private void ShowTabDropMark(double x)
    {
        if (TabDropIndex(x) is not { } to || TabBounds(to) is not { } target)
        {
            TabDropMark.Visibility = Visibility.Collapsed;
            return;
        }

        // 右へ動かすなら行き先のタブの右の端、左へ動かすなら左の端に出す
        var from = _tabs.IndexOf(_tabDragCandidate!);
        var left = to > from ? target.Right : target.Left;

        Canvas.SetLeft(TabDropMark, left - TabDropMark.Width / 2);
        Canvas.SetTop(TabDropMark, target.Top);
        TabDropMark.Height = target.Height;
        TabDropMark.Visibility = Visibility.Visible;
    }

    /// <summary><paramref name="index"/> 番目のタブが帯の中で占める範囲。</summary>
    private Rect? TabBounds(int index)
        => ArchiveTabs.ItemContainerGenerator.ContainerFromIndex(index) is TabItem { IsVisible: true } item
            ? item.TransformToAncestor(ArchiveTabs).TransformBounds(new Rect(item.RenderSize))
            : null;

    private void CloseTabButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ArchiveTab tab)
        {
            _ = CloseTabAsync(tab);
        }
    }

    // ------------------------------------------------------------------ タブの右クリック (#337)

    /// <summary>右クリックのメニューの対象のタブ。メニューを開いたときに決める。</summary>
    private ArchiveTab? _menuTab;

    private void ArchiveTabs_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // マウスでは押したタブ。キーボード (位置が -1) では選んでいるタブ。
        // キーボードのときの元は、フォーカスのある部品で、選んでいるタブとは限らない
        var tab = e.CursorLeft < 0
            ? Tab
            : e.OriginalSource is DependencyObject source
                ? FindAncestor<TabItem>(source)?.DataContext as ArchiveTab
                : null;

        // タブの無いところでは出さない
        if (tab is null || !_tabs.Contains(tab))
        {
            e.Handled = true;
            return;
        }

        _menuTab = tab;

        // 処理中はどのタブも閉じられない (× や Ctrl+W と同じ)
        var idle = !IsBusy;
        var index = _tabs.IndexOf(tab);
        CloseTabMenuItem.IsEnabled = idle;
        CloseOtherTabsMenuItem.IsEnabled = idle && _tabs.Count > 1;
        CloseTabsToRightMenuItem.IsEnabled = idle && index < _tabs.Count - 1;
    }

    private void CloseTabMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTab is { } tab)
        {
            _ = CloseTabAsync(tab);
        }
    }

    private void CloseOtherTabsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTab is { } tab)
        {
            _ = CloseTabsAsync(_tabs.Where(t => !ReferenceEquals(t, tab)).ToList(), tab);
        }
    }

    private void CloseTabsToRightMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTab is { } tab && _tabs.IndexOf(tab) is var index and >= 0)
        {
            _ = CloseTabsAsync(_tabs.Skip(index + 1).ToList(), tab);
        }
    }

    /// <summary>タブをまとめて閉じる。中の書庫のタブを、親のタブより先に閉じる。</summary>
    /// <param name="targets">閉じるタブ。</param>
    /// <param name="keep">右クリックしたタブ。選んでいるタブを閉じるときは、先にこれを選ぶ。</param>
    /// <remarks>
    /// 親を先に閉じると、中の書庫は戻す先を失い、未反映の変更を尋ねられないまま捨てることになる。
    /// 未反映の変更は 1 個ずつ尋ね、「キャンセル」なら残りのタブも閉じずに止める。
    /// 閉じる途中で選んでいるタブが移ると、反映したばかりの親のタブが選ばれて読み直しが始まり、
    /// その間は閉じられなくなる。選ぶのは最初の 1 回だけにする
    /// </remarks>
    private async Task CloseTabsAsync(IReadOnlyList<ArchiveTab> targets, ArchiveTab keep)
    {
        if (IsBusy)
        {
            return;
        }

        if (Tab is { } selected && targets.Contains(selected))
        {
            ArchiveTabs.SelectedItem = keep;
        }

        // 深い順。並べ替えたあと (#208) は並びが親子の順とは限らないので、親をたどって数える
        var ordered = targets
            .Select((tab, position) => (tab, position, depth: NestDepth(tab)))
            .OrderByDescending(static x => x.depth)
            .ThenBy(static x => x.position)
            .Select(static x => x.tab)
            .ToList();

        foreach (var tab in ordered)
        {
            if (!_tabs.Contains(tab))
            {
                continue;
            }

            if (!await CloseTabAsync(tab))
            {
                return;
            }
        }
    }

    /// <summary>中の書庫を何段たどると、親を持たないタブに着くか。</summary>
    private int NestDepth(ArchiveTab tab)
    {
        var depth = 0;
        var seen = new HashSet<ArchiveTab>(ReferenceEqualityComparer.Instance);

        for (var current = tab; current is not null && seen.Add(current); current = ParentTabOf(current))
        {
            depth++;
        }

        return depth;
    }

    /// <summary>タブを閉じる。中の書庫に未反映の変更があれば尋ねる (#30)。</summary>
    /// <returns>閉じたら true。キャンセルされたとき、閉じられなかったときは false。</returns>
    private async Task<bool> CloseTabAsync(ArchiveTab tab)
    {
        if (IsBusy)
        {
            return false;
        }

        // 親のタブが閉じられている場合は尋ねない。戻す先が無いのに尋ねても
        // 応えられない (仕様書 4.3節)
        if (tab.Nest is { Orphaned: false } nest)
        {
            nest.DetectChange();

            if (nest.HasPendingChanges)
            {
                var answer = MessageBox.Show(
                    this,
                    Strings.ConfirmApplyNest(
                        nest.EntryPath, Path.GetFileName(nest.ArchivePath)),
                    AppName, MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                    MessageBoxResult.Yes);

                if (answer == MessageBoxResult.Cancel)
                {
                    return false;
                }

                // 反映できなかったときは閉じない。理由が見えないまま変更が消える
                if (answer == MessageBoxResult.Yes && !await ApplyNestAsync(nest))
                {
                    return false;
                }
            }
        }

        CloseTab(tab);
        return !_tabs.Contains(tab);
    }

    /// <summary>タブを閉じる。最後の1つを閉じたら、書庫を開いていない状態に戻す。</summary>
    private void CloseTab(ArchiveTab tab)
    {
        // 何かの処理中は閉じない。読み込みの結果を差し込む先が消えてしまう
        if (IsBusy)
        {
            return;
        }

        var index = _tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        CancelPendingRename();

        // 覚えていた合言葉を捨てる (#20)。閉じたあとも覚えていると、
        // 席を外している間に開き直されたときに素通しになる。
        // 同じ書庫は1つのタブでしか開けないので、他のタブの分を巻き込まない
        _passwords.Remove(tab.FilePath);

        // 閉じた書庫を親にしていたタブは、以降は上書き保存できない (#30)。
        // 知らせは画面を作り直したあとに出す。先に出すと件数で上書きされる
        var orphaned = MarkOrphans(tab.FilePath);

        _switchingTab = true;
        try
        {
            var wasSelected = ReferenceEquals(ArchiveTabs.SelectedItem, tab);
            _tabs.RemoveAt(index);

            // 選んでいたタブを閉じたら、閉じた位置の次を選ぶ。無ければ手前 (ブラウザと同じ)。
            // 選んでいないタブを閉じたときは、選んでいるタブをそのままにする (#337)
            if (wasSelected || ArchiveTabs.SelectedItem is null)
            {
                ArchiveTabs.SelectedItem = _tabs.Count == 0
                    ? null
                    : _tabs[Math.Min(index, _tabs.Count - 1)];
            }
        }
        finally
        {
            _switchingTab = false;
        }

        ShowActiveTab();

        if (orphaned is not null)
        {
            StatusMessage.Text = orphaned;
        }
    }

    /// <summary>同じ書庫を開いているタブがあれば、それを選ぶ。</summary>
    /// <returns>切り替えた場合は true。</returns>
    private bool TrySwitchToOpenArchive(string path)
    {
        var found = _tabs.FirstOrDefault(
            t => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase));

        if (found is null)
        {
            return false;
        }

        if (!ReferenceEquals(found, Tab))
        {
            ArchiveTabs.SelectedItem = found;
        }

        return true;
    }

    /// <summary>書庫にできることの断り書き。件数の後ろに添える。</summary>
    /// <remarks>
    /// 当てはまるものをすべて並べる (#188)。以前は 1 つだけを選んでいて、パスワード付きの 7z や
    /// 書庫の中の MSI では、何の形式を開いているのかが出なかった。
    /// 普通の ZIP は何も出さない (利用者と決めた)。
    /// </remarks>
    private string DescribeLimits(ArchiveContents contents)
    {
        var parts = new List<string>();

        if (contents.IsSelfExtracting || contents.Format != ArchiveFormat.Zip)
        {
            parts.Add(FormatLabel(contents));
        }

        // 開けない形式のインストーラーは、区画と部品だけが並ぶ。開けていないものがあると断る
        if (contents.UnopenedTail is { } tail)
        {
            parts.Add(tail.Length > 0 ? Strings.LimitInstallerUnopened(tail) : Strings.LimitTailUnopened);
        }

        if (contents.RequiresPassword)
        {
            parts.Add(contents.UsesAes ? Strings.LimitEncryptedAes : Strings.LimitEncrypted);
        }

        // 一覧の表示だけができる理由を添える (#396)
        if (contents.HasSplitDirectory)
        {
            parts.Add(Strings.LimitSplitDirectory);
        }

        // 分割された書庫は、断片が何個あるかまで出す (#61)。揃っていないと
        // 開けないため、開けている時点で全部そろっている
        if (contents.IsSplit)
        {
            parts.Add(Strings.LimitSplit(SplitVolumes.Count(contents.FilePath)));
        }

        // 書庫の中の書庫では、どこの中を見ているのかを添える (#30)
        if (Tab?.Nest is { } nest)
        {
            parts.Add(Strings.LimitInside(Path.GetFileName(nest.ArchivePath)));
        }

        // 名前の読み方を選び直したタブ (#335)。読み取りのみになる理由を添える
        if (!contents.Names.IsDefault && contents.Names.CodePage is { } codePage)
        {
            parts.Add(Strings.LimitNamesReadAs(NameEncodingName(codePage)));
        }

        if (!contents.IsEditable)
        {
            parts.Add(Strings.LimitReadOnly);
        }

        return parts.Count == 0 ? string.Empty : $" ({string.Join(" / ", parts)})";
    }

    /// <summary>
    /// 形式の呼び名。タイトルバーとステータスバーで同じものを使う (#188)。
    /// </summary>
    /// <remarks>
    /// 自己解凍書庫は、中の形式も言う。ZIP そのものは書き換えられるが、
    /// 前に取り出すプログラムが付いている状態では書き換えない (#32)。
    /// </remarks>
    private static string FormatLabel(ArchiveContents contents)
    {
        var format = ArchiveFormats.DisplayName(contents.Format);
        return contents.IsSelfExtracting ? Strings.LimitSelfExtracting(format) : format;
    }

    /// <summary>
    /// 開いている間だけ覚えておく、書庫ごとのパスワード (#20)。最後に合ったもの。
    /// </summary>
    /// <remarks>
    /// 設定ファイルには書かない。持ち出されると書庫を守る意味が無くなるため。
    /// タブを閉じた時点でその書庫の分を捨てる。開き直せば改めて尋ねる。
    /// 使うたびに、その操作で読む項目の範囲で確かめ直す。項目ごとに別のパスワードが付いた書庫では、
    /// 覚えたものが選んだ項目に合うとは限らないため (#438)。パスワードが違う項目があったと分かったら忘れる。
    /// </remarks>
    private readonly Dictionary<string, string> _passwords = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 書庫のほかの項目と別のパスワードで取り出した一時ファイル (#438)。編集を見張らない。
    /// 書き戻しは書庫全体を 1 つのパスワードで作り直すので、その項目のパスワードが黙って変わるため。
    /// 開き直して取り出しを省いたときも、これで見分ける。
    /// </summary>
    private readonly HashSet<string> _otherPasswordTemps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 書庫のパスワードを用意する (#20)。覚えていれば <paramref name="scope"/> の範囲で確かめ直し、合わなければ尋ねる (#438)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="scope">この操作で読む項目。書庫全体と書き換えでは <see langword="null"/>。</param>
    /// <returns>使うパスワード。取り消された場合と、書庫を読めずに確かめられなかった場合は <see langword="null"/>。</returns>
    private string? EnsurePassword(string archivePath, EntrySelection? scope = null)
    {
        var reading = ReadingOf(archivePath);
        var format = FormatOf(archivePath);

        if (_passwords.TryGetValue(archivePath, out var known))
        {
            var again = ArchivePasswords.Check(archivePath, format, known, reading, scope);
            switch (again.Outcome)
            {
                case PasswordCheck.Correct or PasswordCheck.Unverified:
                    return known;
                case PasswordCheck.Unreadable:
                    ShowPasswordUnreadable(again.Reason);
                    return null;
                default:
                    // 選んだ項目には合わない。尋ねる。打ったのは今ではないので、「違います」とは言わずに尋ねる
                    _passwords.Remove(archivePath);
                    break;
            }
        }

        // 尋ねても読めない書庫 (鍵を作る繰り返しが多すぎる 7z と RAR) は、尋ねずに理由を出す (#365)
        if (ArchivePasswords.RefusalBeforeAsking(archivePath, format) is { } refusal)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this, Strings.PasswordRefused(refusal), AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var name = Path.GetFileName(archivePath);

        // 前の確かめで、パスワードの間違いと書庫の壊れを見分けられなかったか (7z と、確かめの値の無い RAR、#365)
        var maybeDamaged = false;

        // 前の確かめが、RAR4 を SharpCompress が正しく扱えないパスワードで確かめて合わなかったか (#365、#547)
        var rar4Unsupported = false;

        for (var retry = false; ; retry = true)
        {
            var dialog = PasswordDialog.Ask(
                this, name, retry, maybeDamaged, ArchivePasswords.MaxLengthFor(format), rar4Unsupported);
            if (dialog.ShowDialog() != true || dialog.Password is not { } password)
            {
                return null;
            }

            // 合っていないパスワードで展開を始めると、中身が壊れたファイルが
            // 書き出される。始める前に確かめる
            var check = ArchivePasswords.Check(archivePath, format, password, reading, scope);
            maybeDamaged = check.MaybeDamaged;
            rar4Unsupported = check.Rar4UnsupportedPassword;
            switch (check.Outcome)
            {
                case PasswordCheck.Correct:
                    _passwords[archivePath] = password;
                    return password;
                case PasswordCheck.Unverified:
                    // 確かめられないものは使うが、覚えない。次の操作でまた尋ねる
                    return password;
                case PasswordCheck.Unreadable:
                    ShowPasswordUnreadable(check.Reason);
                    return null;
            }
        }
    }

    /// <summary>
    /// 名前まで暗号化した書庫を開くときに、パスワードを尋ねる (#539)。確かめは、開く処理の中で見出しを解いて行う。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="format">見出しの確かめで分かった形式。</param>
    /// <param name="retry">前に打ったパスワードが違ったか。</param>
    /// <param name="maybeDamaged">前の確かめで、パスワードの間違いと書庫の壊れを見分けられなかったか。</param>
    /// <returns>打ったパスワード。取り消されたら <see langword="null"/>。</returns>
    private string? AskOpenPassword(string archivePath, ArchiveFormat format, bool retry, bool maybeDamaged)
    {
        var dialog = PasswordDialog.Ask(
            this, Path.GetFileName(archivePath), retry, maybeDamaged, ArchivePasswords.MaxLengthFor(format));
        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    /// <summary>書庫の形式 (#365)。パスワードの確かめ方を選ぶ。開いていなければ ZIP として扱う (今までと同じ)。</summary>
    private ArchiveFormat FormatOf(string archivePath)
        => _tabs.FirstOrDefault(t => string.Equals(t.FilePath, archivePath, StringComparison.OrdinalIgnoreCase))
               ?.Contents.Format
           ?? ArchiveFormat.Zip;

    /// <summary>書庫の名前の読み方 (#335)。開いているタブの読み方を使う。開いていなければ既定。</summary>
    private NameReading ReadingOf(string archivePath)
        => _tabs.FirstOrDefault(t => string.Equals(t.FilePath, archivePath, StringComparison.OrdinalIgnoreCase))
               ?.Contents.Names
           ?? NameReading.Default;

    /// <summary>書庫を読めずにパスワードを確かめられなかったことを知らせる (#438)。</summary>
    private void ShowPasswordUnreadable(string? reason)
    {
        ShowIdleStatus();
        MessageBox.Show(
            this,
            Strings.PasswordCheckUnreadable(reason ?? string.Empty),
            AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// パスワードが違う項目があったと分かったら、覚えたパスワードを忘れる (#438)。次の操作で尋ね直す。
    /// 打ち間違えたパスワードが確かめを偶然通ったときも、これで入力し直せる。
    /// </summary>
    private void ForgetPasswordIf(bool mismatch, string archivePath)
    {
        if (mismatch)
        {
            _passwords.Remove(archivePath);
        }
    }

    /// <summary>
    /// 書き換えで、残す暗号化された項目を読めずに止まったら、覚えたパスワードを忘れる (#442)。
    /// AES の項目を開けたあとに読めず、データが壊れていると知らせるときも忘れる (#452)。
    /// 打ち間違えたパスワードが確かめを偶然通ったときも、次の操作で入力し直せる。対応していない方式の項目では忘れない。
    /// </summary>
    private void ForgetPasswordAfterRewrite(Exception ex, string archivePath)
        => ForgetPasswordIf(ex is RewriteReadException { ForgetsPassword: true }, archivePath);

    /// <summary>取り出しに使うパスワード。要らない書庫では null。</summary>
    /// <param name="scope">この操作で読む項目 (#438)。書庫全体と書き換えでは <see langword="null"/>。</param>
    /// <returns>書庫を開いていない場合や、取り消された場合は false。</returns>
    private bool TryGetPassword(out string? password, EntrySelection? scope = null)
    {
        if (Contents is null)
        {
            password = null;
            return false;
        }

        return TryGetPassword(Contents.FilePath, out password, scope);
    }

    /// <summary>書庫を指定して、書き込みに使うパスワードを引く。</summary>
    /// <remarks>
    /// 要否は開いているタブから見る。閉じている書庫については分からないため、
    /// パスワードが要るかどうかも確かめずに書き込むことはしない (#30、#463)。
    /// 覚えているものも、<paramref name="scope"/> の範囲で確かめ直してから使う (#438)。書き換えでは書庫全体で確かめる。
    /// </remarks>
    private bool TryGetPassword(string archivePath, out string? password, EntrySelection? scope = null)
    {
        password = null;

        var open = _tabs.FirstOrDefault(
            t => string.Equals(t.FilePath, archivePath, StringComparison.OrdinalIgnoreCase));

        if (open is null)
        {
            return false;
        }

        // 「新規作成」で決めたもの。まだ暗号化された項目が無い書庫では、確かめるものが無い
        if (_passwords.TryGetValue(archivePath, out var known) && !open.Contents.RequiresPassword)
        {
            password = known;
            return true;
        }

        // パスワードを扱えるのは ZIP、7z、RAR (#365)。ほかの形式は尋ねず、展開で「対応していません」と知らせる
        if (!open.Contents.RequiresPassword || !ArchivePasswords.Supports(open.Contents.Format))
        {
            return true;
        }

        password = EnsurePassword(archivePath, scope);
        return password is not null;
    }

    /// <summary>
    /// いま開いている書庫を書き換えられるか (#19)。
    /// 7z と tar は読み取りのみなので、追加・削除・名前の変更・移動は行わせない。
    /// </summary>
    /// <remarks>
    /// 書庫の中の書庫も書き換えられる (#30)。書き換えた結果は一時ファイルに入り、
    /// 保存したときかタブを閉じるときに親書庫へ戻す。
    /// </remarks>
    private bool ContentsEditable => Contents is { IsEditable: true };

    /// <summary>いま書き換えの操作を受け付けられるか。処理中は受け付けない。</summary>
    private bool CanEdit => ContentsEditable && !IsBusy;

    /// <summary>操作の対象にできる選択行。</summary>
    /// <remarks>
    /// 検索の結果 (#215) では、フォルダーとその中の項目を一緒に選べる。
    /// 中の項目はフォルダーに含まれるので外す。残すと、同じものを二重に消したり取り出したりする。
    /// </remarks>
    private List<EntryRow> SelectedRowsForEdit()
    {
        var rows = EntryList.SelectedItems.OfType<EntryRow>().ToList();

        if (!Searching)
        {
            return rows;
        }

        var folders = rows.Where(static r => r.Folder is not null).Select(static r => r.Folder!).ToHashSet();

        return folders.Count == 0 ? rows : rows.Where(r => !Inside(r.Parent)).ToList();

        bool Inside(ArchiveFolder? folder)
        {
            for (var at = folder; at is not null; at = at.Parent)
            {
                if (folders.Contains(at))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private Task DeleteSelectedAsync() => DeleteAsync(SelectedRowsForEdit(), null);

    /// <param name="restorePath">
    /// 消した後に見るフォルダー。<see langword="null"/> ならいま見ているフォルダー (無くなっていれば書庫のいちばん上)。
    /// </param>
    private async Task DeleteAsync(List<EntryRow> rows, string? restorePath)
    {
        if (!CanEdit || Contents is null)
        {
            return;
        }

        if (rows.Count == 0)
        {
            return;
        }

        var files = new HashSet<string>(StringComparer.Ordinal);
        var folders = new List<string>();
        var affected = 0;

        foreach (var row in rows)
        {
            if (row.Entry is not null)
            {
                files.Add(row.Entry.SourceName);
                affected++;
            }
            else if (row.Folder is not null)
            {
                folders.Add(row.Folder.FullPath);
                affected += CountFilesUnder(row.Folder);
            }
        }

        // 取り消せない操作なので、何がいくつ消えるかを示してから確認する
        var preview = string.Join(Environment.NewLine, rows.Take(5).Select(static r => "  " + r.Name));
        var more = rows.Count > 5 ? Strings.More(rows.Count - 5) : string.Empty;
        var detail = folders.Count > 0 ? Strings.DeleteFolderDetail(affected) : string.Empty;

        var answer = MessageBox.Show(
            this,
            Strings.ConfirmDelete(rows.Count, preview, more, detail),
            AppName,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunDeleteAsync(files, folders, restorePath);
    }

    private async Task RunDeleteAsync(IReadOnlySet<string> files, IReadOnlyList<string> folders, string? restorePath)
    {
        if (Contents is null || !TryGetPassword(out var password))
        {
            return;
        }

        var archivePath = Contents.FilePath;
        var destinationFolder = restorePath ?? CurrentFolder?.FullPath ?? string.Empty;

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        // 削除は書庫全体の書き直しが1回走るだけなので、進捗を刻めない
        ProgressIndicator.IsIndeterminate = true;
        StatusMessage.Text = Strings.Deleting;

        string? done = null;
        var undo = await BeginUndoAsync(archivePath, UndoKind.Delete);
        try
        {
            var result = await Task.Run(() => password is null
                ? ZipArchiveWriter.Delete(archivePath, files, folders, cancellation.Token)
                : ZipEncryptedWriter.Delete(archivePath, files, folders, password, cancellation.Token));

            if (result.Cancelled)
            {
                StatusMessage.Text = Strings.DeleteCancelled;
                MessageBox.Show(
                    this,
                    Strings.DeleteCancelledDetail,
                    AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                // うっかり消したときに、戻せることに気付けるようにする (#260)
                done = Strings.WithUndoHint(Strings.DeleteDone(result.Deleted));
                StatusMessage.Text = done;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, archivePath);
            MessageBox.Show(
                this,
                Strings.DeleteFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            ProgressIndicator.IsIndeterminate = false;
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
            else
            {
                // 消したフォルダを表示中だった場合に備え、無ければルートに戻る
                await OpenArchiveAsync(archivePath, destinationFolder);

                // 読み直すと件数の知らせに替わるので、何をしたかを出し直す
                if (done is not null)
                {
                    StatusMessage.Text = done;
                }
            }
        }
    }

    private static int CountFilesUnder(ArchiveFolder folder)
        => folder.Files.Count + folder.Folders.Sum(CountFilesUnder);

    // ------------------------------------------------------------------ 追加

    private async void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if (Contents is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Strings.AddDialogTitle,
            Filter = Strings.AllFilesFilter,
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            await AddToArchiveAsync(dialog.FileNames);
        }
    }

    private void EntryList_DragOver(object sender, DragEventArgs e) => HandleDragOver(e);

    private async void EntryList_Drop(object sender, DragEventArgs e) => await HandleDropAsync(e);

    // 一覧の外(ツリーやステータスバーの上)に落とされても受け取る。
    // 「ウィンドウに書庫を落とすと開く」ようにするため (#41)
    private void Window_DragOver(object sender, DragEventArgs e) => HandleDragOver(e);

    private async void Window_Drop(object sender, DragEventArgs e) => await HandleDropAsync(e);

    /// <summary>落とされたファイルのパス。ファイル以外や受け取り中断時は空。</summary>
    private static string[] DroppedPaths(DragEventArgs e)
    {
        try
        {
            return e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
        }
        catch (COMException)
        {
            return [];
        }
    }

    /// <summary>落とされたときに開くファイルか (#19、#41)。</summary>
    /// <remarks>
    /// <para>
    /// 自己解凍書庫は名前が .exe なので、中身も見て判断する (#32)。
    /// 同じファイルの答えは覚えてある。
    /// </para>
    /// <para>
    /// exe / dll の部品を見る形 (#183) は、書庫を開いていないときだけ開く。
    /// 書庫を開いているときに落とした exe / dll は、その書庫に入れたいもの。
    /// 自己解凍書庫と NSIS インストーラーは、今までどおり書庫として開く。
    /// </para>
    /// </remarks>
    private bool OpensOnDrop(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var format = ArchiveFormats.Detect(path);
        return format != ArchiveFormat.Unknown && (format != ArchiveFormat.Pe || Contents is null);
    }

    private void HandleDragOver(DragEventArgs e)
    {
        e.Handled = true;

        // 書庫の中での移動 (#43)。自分が始めたドラッグを自分の中に落とした場合
        if (TryGetInternalMove(e.Data) is { } move)
        {
            e.Effects = ResolveMoveTarget(e, move) is null
                ? DragDropEffects.None
                : DragDropEffects.Move;
            return;
        }

        var paths = DroppedPaths(e);

        // 自分が書庫から出したファイルを自分に落とし直すのは無意味なので受け取らない (#17)。
        // 書庫を開いていなくても受け取る。書庫なら開き、それ以外なら新しい書庫を作るか尋ねる (#156)
        var acceptable = !IsBusy
                         && !_draggingOut
                         && paths.Length > 0;

        e.Effects = acceptable ? DragDropEffects.Copy : DragDropEffects.None;
    }

    /// <summary>
    /// 落とそうとしている先のフォルダ。移動できない組み合わせなら <see langword="null"/>。
    /// </summary>
    private ArchiveFolder? ResolveMoveTarget(DragEventArgs e, InternalMove move)
    {
        if (!CanEdit || Contents is null
            || !string.Equals(move.ArchivePath, Contents.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // 検索の結果 (#215) の空きや、ファイルの行に落としても動かさない。
        // いま見ているフォルダーは画面に出ていないので、どこへ入ったのかが分からなくなる
        var target = FolderUnder(e.OriginalSource as DependencyObject) ?? (Searching ? null : CurrentFolder);
        if (target is null)
        {
            return null;
        }

        foreach (var item in move.Items)
        {
            // 元と同じ場所へは動かせない
            var parent = ParentFolderOf(item.Path);
            if (string.Equals(parent, target.FullPath, StringComparison.Ordinal))
            {
                return null;
            }

            // 自分自身や自分の配下には入れられない
            if (item.IsFolder
                && (string.Equals(target.FullPath, item.Path, StringComparison.Ordinal)
                    || target.FullPath.StartsWith(item.Path + "/", StringComparison.Ordinal)))
            {
                return null;
            }
        }

        return target;
    }

    /// <summary>カーソルの下にあるフォルダ。ツリーの節、一覧のフォルダ行、親へ戻る行を見る。</summary>
    private ArchiveFolder? FolderUnder(DependencyObject? source)
    {
        if (source is null)
        {
            return null;
        }

        if (FindAncestor<TreeViewItem>(source)?.DataContext is ArchiveFolder folder)
        {
            return folder;
        }

        if (FindAncestor<ListViewItem>(source)?.Content is EntryRow row)
        {
            return row.Folder;
        }

        return null;
    }

    /// <summary>
    /// 落とされたものを受け取る。書庫を1つ落とされた場合は開き、それ以外は追加する (#41)。
    /// </summary>
    /// <remarks>
    /// 「書庫を落としたら開く」と「書庫を落としたら中に入れる」は両立しない。
    /// 開くほうをデフォルトにする。書庫の中に書庫を入れたい場合は
    /// Shift を押しながら落とす。使う頻度は開くほうが高いという判断。
    /// </remarks>
    private async Task HandleDropAsync(DragEventArgs e)
    {
        // 書庫の中での移動 (#43)。自分が始めたドラッグなので、
        // 外への持ち出しを拒む門 (_draggingOut) より前に見る
        if (TryGetInternalMove(e.Data) is { } move)
        {
            e.Handled = true;

            if (ResolveMoveTarget(e, move) is { } target)
            {
                // 持ち出した側に、外ではなく書庫の中に落とされたことを伝える (#157、#494)
                if (_activeDragSession is { } session)
                {
                    session.DroppedInside = true;
                }

                _pendingInternalMove = true;
                await MoveInArchiveAsync(move, target);
            }

            return;
        }

        if (IsBusy || _draggingOut)
        {
            return;
        }

        var paths = DroppedPaths(e);
        if (paths.Length == 0)
        {
            return;
        }

        e.Handled = true;

        var addInstead = (e.KeyStates & DragDropKeyStates.ShiftKey) != 0;

        if (!addInstead && paths.Length == 1 && OpensOnDrop(paths[0]))
        {
            // 開いた結果 (件数) をそのまま出す。落とし方の説明は添えない (#51)
            await OpenInTabAsync(paths[0]);
            return;
        }

        if (Contents is null)
        {
            await CreateArchiveForDropAsync(paths);
            return;
        }

        // 7z と tar は読み取りのみ。落とされたものを黙って捨てない (#19)
        if (!Contents.IsEditable)
        {
            // 名前の読み方を選び直したタブは、形式ではなくそのために読み取りのみ (#335)
            MessageBox.Show(
                this,
                Contents.Names.IsDefault
                    ? Strings.FormatIsReadOnly(ArchiveFormats.DisplayName(Contents.Format))
                    : Strings.NamesChosenReadOnly,
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await AddToArchiveAsync(paths);
    }

    /// <summary>
    /// 書庫を開いていないときに落とされたものを、新しい書庫に入れるか尋ねる (#156)。
    /// </summary>
    /// <remarks>
    /// 尋ねる前に落とす処理をいったん終わらせる。終わるまでは落とした側 (エクスプローラー) が
    /// 待たされ、保存先を選んでいる間そのウィンドウが応答しなくなるため。
    /// </remarks>
    private async Task CreateArchiveForDropAsync(IReadOnlyList<string> paths)
    {
        await Dispatcher.Yield();

        var answer = MessageBox.Show(
            this,
            Strings.ConfirmCreateForDrop,
            AppName, MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        if (IsBusy)
        {
            return;
        }

        var initialDirectory = Path.GetDirectoryName(paths[0])
            ?? (Contents is null ? null : Path.GetDirectoryName(Contents.FilePath));

        var path = AskNewArchivePath(SuggestArchiveName(paths) ?? Strings.NewArchiveFileName, initialDirectory);

        if (path is not null && await BuildArchiveAsync(path, paths, zone: null))
        {
            await OpenInTabAsync(path);
        }
    }

    /// <summary>
    /// 中身を入れた新しい書庫を作る。一時的な名前の書庫へ入れてから、できあがったら置き換える (#320)。
    /// </summary>
    /// <remarks>
    /// 先に空の書庫で置き換えると、上書きを選んだ元の書庫が、追加の失敗や中止で失われる。
    /// </remarks>
    /// <param name="path">作る書庫。上書きを選ばれた既存のファイルがあることもある。</param>
    /// <param name="sources">入れるファイルとフォルダー。</param>
    /// <param name="zone">書庫に付ける MotW。</param>
    /// <returns>作れたら <see langword="true"/>。元のファイルが残ったら <see langword="false"/>。</returns>
    private async Task<bool> BuildArchiveAsync(
        string path, IReadOnlyList<string> sources, string? zone, IReadOnlyList<CarriedLink>? links = null)
    {
        var temporary = AtomicFile.TemporaryPathFor(path);

        // 保存先が追加するフォルダーの中でも、作っている書庫は入れない。
        // 落としたファイルそのものを保存先に選んだときは、それを入れる
        string[] exclude = sources.Contains(path, StringComparer.OrdinalIgnoreCase)
            ? [temporary]
            : [temporary, path];

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var progress = new Progress<AddProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.Adding(p.CurrentName);
        });

        try
        {
            var result = await Task.Run(() =>
            {
                return ZipArchiveWriter.CreateWith(
                    temporary, sources, string.Empty, replaceExisting: true, progress, cancellation.Token, exclude, links);
            });

            if (result.Cancelled || (result.Added == 0 && result.Failed.Count > 0))
            {
                ShowAddResult(result);
                return false;
            }

            var asked = false;
            if (result.Failed.Count > 0 && File.Exists(path))
            {
                asked = true;
                var preview = string.Join(Environment.NewLine, result.Failed.Take(5).Select(static f => "  " + f.Name));
                var more = result.Failed.Count > 5 ? Strings.More(result.Failed.Count - 5) : string.Empty;

                if (MessageBox.Show(
                        this,
                        Strings.ConfirmReplaceWithFailures(Path.GetFileName(path), result.Failed.Count, preview, more),
                        AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    return false;
                }
            }

            // 作っている間に、同じ書庫を開いたかもしれない (#207)
            if (_tabs.Any(t => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    this,
                    Strings.CannotReplaceOpenArchive(Path.GetFileName(path)),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            await Task.Run(() => AtomicFile.Replace(temporary, path, overwrite: true, zone));

            if (!asked)
            {
                ShowAddResult(result);
            }
            else if (OutsideLinksText(result) is { } outside)
            {
                // 置き換えるかを尋ねたあとでも、外を指すリンクは知らせる。書庫を人に渡す前に気付けるように (#366)
                MessageBox.Show(this, outside.TrimEnd(), AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(
                this,
                Strings.AddFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            ZipArchiveWriter.TryDelete(temporary);
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }
    }

    /// <summary>
    /// 落とされたものから作る書庫の名前 (#156)。1 個ならその名前、
    /// 複数ならそれらが入っていたフォルダーの名前にする。
    /// </summary>
    private static string? SuggestArchiveName(IReadOnlyList<string> paths)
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

    private async void NewArchiveFromSelectionMenuItem_Click(object sender, RoutedEventArgs e)
        => await CreateArchiveFromSelectionAsync(SelectedRowsForEdit());

    /// <summary>
    /// 一覧で選んだものを入れた新しい書庫を作り、元の書庫のタブのすぐ右に開く (#207)。
    /// </summary>
    /// <remarks>
    /// 選んだものを一時ファイルの置き場に取り出し、空の書庫を作って追加する。
    /// 落としたものから書庫を作るとき (#156) と同じ手順で、入れ方は追加と同じになる。
    /// 階層は展開と同じく、いまのフォルダーから下だけにする (#48)。
    /// </remarks>
    private async Task CreateArchiveFromSelectionAsync(List<EntryRow> rows)
    {
        if (Contents is null || Tab is not { } source || IsBusy)
        {
            return;
        }

        if (rows.Count == 0)
        {
            return;
        }

        // 取り出す前に尋ねる。取り出してから取りやめると、待たせた分が無駄になる
        var initialDirectory = OutermostArchiveDirectory(source);
        var fileName = SuggestArchiveName(rows) ?? Strings.NewArchiveFileName;
        if (initialDirectory is not null)
        {
            fileName = AvoidExistingName(initialDirectory, fileName);
        }

        var path = AskNewArchivePath(fileName, initialDirectory);
        if (path is null)
        {
            return;
        }

        var workspace = EnsureWorkspace();
        if (workspace is null)
        {
            return;
        }

        string directory;
        try
        {
            directory = workspace.CreateScratchDirectory(Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportTempFailure(ex);
            return;
        }

        try
        {
            // リンクはディスクに作らず、元の書庫から読んだものをそのまま入れる (#367)。
            // 書庫に付いている MotW は、新しい書庫にも引き継ぐ (#12)。作業中の扱いが始まってから読むので、取り出しの中で読む (#390)
            var taken = await ExtractSelectionAsync(rows, directory, path);
            if (taken is not { } selection || (selection.Paths.Length == 0 && selection.Links.Count == 0)
                || !await BuildArchiveAsync(path, selection.Paths, selection.Zone, selection.Links))
            {
                return;
            }

            await OpenArchiveAsync(path, inNewTab: true, openedFrom: source);
        }
        finally
        {
            TempWorkspace.TryDeleteTree(directory);
        }
    }

    // ------------------------------------------------------------------ ハッシュ値 (#259)

    private void HashMenuItem_Click(object sender, RoutedEventArgs e) => ShowHashes(SelectedRowsForEdit());

    // 何もない所の右クリックから。選択は外さないので、選んでいても書庫ファイルだけにする (#289)
    private void ArchiveHashMenuItem_Click(object sender, RoutedEventArgs e) => ShowHashes([]);

    /// <summary>
    /// 選んだファイルのハッシュ値を出す (#259)。フォルダーを選んだら中のファイルすべて。
    /// 書庫ファイルそのものの値も一緒に出す (#283)。何も選んでいなければ書庫ファイルだけ。
    /// </summary>
    /// <remarks>
    /// <b>取り出さずに、中身を読みながら計算する</b> (#265)。読み方は書庫検査と同じ
    /// (<see cref="ArchiveContentReader"/>)。一時ファイルの置き場に取り出していたときは、
    /// 取り出すと何十 GB にもなる書庫 (ZIP 爆弾) で一時フォルダーのドライブがあふれた。
    /// </remarks>
    private void ShowHashes(List<EntryRow> rows)
    {
        if (Contents is null || IsBusy)
        {
            return;
        }

        var entries = new List<ArchiveEntry>();
        foreach (var row in rows)
        {
            if (row.Entry is not null)
            {
                entries.Add(row.Entry);
            }
            else if (row.Folder is not null)
            {
                AddEntriesRecursively(row.Folder, entries);
            }
        }

        // 検索の結果 (#215) では、フォルダーとその中のファイルを一緒に選べる
        entries = entries.Distinct().ToList();

        var contents = Contents;
        var archivePath = contents.FilePath;

        if (entries.Count == 0)
        {
            new HashWindow(this, archivePath, [], null).ShowDialog();
            return;
        }

        if (!TryGetPassword(out var password, new EntrySelection(entries.Select(static e => e.SourceName).ToList())))
        {
            return;
        }

        var targets = entries.Select(static entry => new HashTarget(entry.FullPath, entry.Length)).ToList();
        var wanted = targets.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);

        // 暗号化された項目を読めなかったか (#438)。ウィンドウを閉じたあとで、覚えたパスワードを忘れる
        var mismatch = false;

        new HashWindow(this, archivePath, targets, (visit, token) =>
        {
            try
            {
                ArchiveContentReader.Visit(archivePath, contents, password, item =>
                {
                    if (!wanted.Contains(item.Name))
                    {
                        return;
                    }

                    visit(new HashTarget(item.Name, item.Size), item.Locked
                        ? static () => throw new IOException(Strings.MarkEncrypted)
                        : () => new MismatchWatch(Open(item, token), item.Encrypted, () => mismatch = true));
                }, token);
            }
            catch (WrongPasswordOrDamagedException)
            {
                // パスワードを渡した 7z と RAR の塊を読み進められない (#365)。理由はハッシュ値のウィンドウが出す
                mismatch = true;
                throw;
            }
        }).ShowDialog();

        ForgetPasswordIf(mismatch, archivePath);

        // 読み終えたときに大きさと CRC を照らし合わせる。壊れた書庫や違うパスワードで途中までのハッシュ値が出ないようにする (#363、#438)
        Stream Open(ContentItem item, CancellationToken token)
        {
            try
            {
                return ArchiveContentReader.OpenChecked(item, token);
            }
            catch (Exception ex) when (item.Encrypted && ex is not OperationCanceledException)
            {
                mismatch = true;
                throw;
            }
        }
    }

    /// <summary>暗号化された項目の読み取りの失敗を見張る流れ (#438)。失敗したら知らせて、そのまま投げ直す。</summary>
    private sealed class MismatchWatch(Stream inner, bool watch, Action failed) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (watch && ex is not OperationCanceledException)
            {
                failed();
                throw;
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    inner.Dispose();
                }
                catch (Exception ex) when (watch && ex is not OperationCanceledException)
                {
                    failed();
                    throw;
                }
            }

            base.Dispose(disposing);
        }
    }

    private static void AddEntriesRecursively(ArchiveFolder folder, List<ArchiveEntry> entries)
    {
        entries.AddRange(folder.Files);

        foreach (var child in folder.Folders)
        {
            AddEntriesRecursively(child, entries);
        }
    }

    // ------------------------------------------------------------------ 元に戻す (#260)

    /// <summary>書き換えの履歴。Expzip を閉じるまで持つ。取っておいたものは一時フォルダーの置き場に入る。</summary>
    private readonly UndoHistory _undoHistory = new();

    /// <summary>
    /// 書き換える直前に呼ぶ。いまの書庫を取っておく。書き換えが済んだら、成否に関わらず
    /// <see cref="UndoHistory.Complete"/> に渡す (書庫が変わっていなければ捨てられる)。
    /// </summary>
    /// <remarks>
    /// ハードリンクなら一瞬だが、別のドライブの書庫ではコピーになるので、画面を止めないよう裏で行う。
    /// </remarks>
    private async Task<UndoHistory.Pending?> BeginUndoAsync(string archivePath, UndoKind kind)
    {
        // 戻せない書き換え (#509) では書庫を取っておかないので、置き場は要らない。
        // 置き場を用意できなくても、書き換わったら前の履歴を捨てられるように必ず受け取る
        if (UndoHistory.IsIrreversible(kind))
        {
            return _undoHistory.Begin(archivePath, kind, string.Empty);
        }

        if (EnsureWorkspace() is not { } workspace)
        {
            return null;
        }

        var store = Path.Combine(workspace.Directory, "undo");
        return await Task.Run(() => _undoHistory.Begin(archivePath, kind, store));
    }

    private async void UndoMenuItem_Click(object sender, RoutedEventArgs e) => await UndoAsync();

    /// <summary>いま見ている書庫の、いちばん新しい書き換えを元に戻す。</summary>
    /// <remarks>
    /// 書き換える前の書庫と差し替えて、読み直す。見ていた場所が戻した後に無ければ
    /// (移動を戻したときなど)、書庫のいちばん上を出す。
    /// </remarks>
    private async Task UndoAsync()
    {
        if (Contents is not { } contents || IsBusy)
        {
            return;
        }

        var archivePath = contents.FilePath;
        if (_undoHistory.Peek(archivePath) is null)
        {
            StatusMessage.Text = Strings.NothingToUndo;
            return;
        }

        // 元に戻すのも書庫の書き換え。名前の読み方を選び直したタブでは行わない (#335)
        if (!contents.Names.IsDefault)
        {
            MessageBox.Show(this, Strings.NamesChosenReadOnly, AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        StatusMessage.Text = Strings.Undoing;

        var restore = CurrentFolder?.FullPath;
        UndoOutcome? outcome = null;
        UndoKind kind = default;
        try
        {
            outcome = await Task.Run(() => _undoHistory.Undo(archivePath, out kind));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.UndoFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (_closeWhenIdle || outcome is null)
        {
            return;
        }

        if (outcome == UndoOutcome.ChangedOutside)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.UndoChangedOutside,
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await OpenArchiveAsync(archivePath, restore);
        StatusMessage.Text = Strings.Undone(kind);
    }

    // ------------------------------------------------------------------ 書庫のコメント (#258)

    private async void CommentMenuItem_Click(object sender, RoutedEventArgs e) => await ShowCommentAsync();

    private async void CommentButton_Click(object sender, RoutedEventArgs e) => await ShowCommentAsync();

    /// <summary>書庫のコメントを出す。書き換えられる書庫なら、直して保存できる。</summary>
    private async Task ShowCommentAsync()
    {
        if (Contents is not { Comment: { } comment } contents || IsBusy)
        {
            return;
        }

        var dialog = new CommentDialog(this, Path.GetFileName(contents.FilePath), comment, CanEdit);
        if (dialog.ShowDialog() != true || dialog.Edited is not { } edited)
        {
            return;
        }

        await RunCommentWriteAsync(contents.FilePath, edited);
    }

    /// <summary>コメントを書き込んで、書庫を読み直す。</summary>
    /// <remarks>
    /// 書き換えるのは末尾の終端レコードだけなので、パスワード付きの書庫でも作り直しにならず、
    /// パスワードも尋ねない (<see cref="ZipComment"/>)。
    /// </remarks>
    private async Task RunCommentWriteAsync(string archivePath, string text)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var restore = CurrentFolder?.FullPath;
        var done = false;
        var undo = await BeginUndoAsync(archivePath, UndoKind.Comment);
        try
        {
            await Task.Run(() => ZipComment.Write(archivePath, text));
            done = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.CommentSaveFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (_closeWhenIdle || !done)
        {
            return;
        }

        await OpenArchiveAsync(archivePath, restore);

        // 読み直しで出た件数の代わりに、いま何をしたかを出す
        StatusMessage.Text = text.Length == 0 ? Strings.CommentRemoved : Strings.CommentSaved;
    }

    /// <summary>
    /// 受け取ったリンクに、新しい書庫の中の名前を付ける (#367)。選んだ項目はそれぞれ新しい書庫のいちばん上に来るので、
    /// その項目の名前から下をそのまま使う。指す先は同じ項目の中にあるので、相対パスは変わらない。
    /// </summary>
    private static List<CarriedLink> CarryLinks(IReadOnlyList<CollectedLink> links, IReadOnlyList<string> roots, string directory)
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

    /// <summary>
    /// 書庫の MotW を、画面とは別に読む (#390)。分割ファイルや隣のファイルが多いと時間がかかるため。
    /// </summary>
    /// <remarks>
    /// 中止されたら、区分 3 (インターネット) の MotW を返す。続く取り出しは同じ中止の指定で止まり、
    /// 中止したことは取り出しの結果で知らせる。止まる前に書かれるものがあっても、弱い MotW にはしない。
    /// </remarks>
    private static async Task<string?> ReadArchiveZoneAsync(string archivePath, ArchiveFormat format, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => MarkOfTheWeb.TryReadArchive(archivePath, format, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return MarkOfTheWeb.Internet;
        }
    }

    /// <summary>
    /// 選んだ行を取り出し、新しい書庫に入れるパスと、ディスクを通さずに入れるリンク (#367) を返す (#207)。
    /// 取りやめた場合や、取り出せないものがあった場合は <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 取り出せないものが 1 個でもあれば、書庫は作らない。欠けた書庫が黙ってできるより、
    /// 何が取り出せなかったかを伝えて止めるほうがよい。
    /// </remarks>
    /// <param name="newArchivePath">
    /// 作ろうとしている新しい書庫のパス。取り出せなかったときの知らせの見出しに、このファイル名を出す。
    /// 取り出し元の書庫の名前を出すと、その書庫が作れなかった (壊れた) ように読めるため (#437)
    /// </param>
    /// <returns>取り出したもののパス、新しい書庫へそのまま入れるリンク、引き継ぐ MotW。</returns>
    private async Task<(string[] Paths, IReadOnlyList<CarriedLink> Links, string? Zone)?> ExtractSelectionAsync(
        List<EntryRow> rows, string directory, string newArchivePath)
    {
        // 同じ操作のほかの知らせ (置き換えの確認など) と同じく、パスでなくファイル名を出す
        var newArchiveName = Path.GetFileName(newArchivePath);
        var archivePath = Contents!.FilePath;

        // 名前は一覧と同じ読み方で読む (#335)
        var reading = Contents.Names;
        var format = Contents.Format;
        var names = CollectSourceNames(rows);

        if (!TryGetPassword(out var password, names))
        {
            return null;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _abandonable = cancellation;
        SetBusy(true);

        StatusMessage.Text = Strings.ExtractingCount(CountFiles(rows));
        var progress = new Progress<ExtractProgress>(p => ProgressIndicator.Value = p.Percent);

        try
        {
            // 取り出し先は毎回新しく作るフォルダーなので、上書きしない指定で取り出す。書き出すと同じファイルになる
            // 2 項目 (末尾のピリオドや、選び直した読み方で同じ名前になるもの) を、黙って 1 つにしないため (#335)
            // リンクはディスクに作らずに受け取り、新しい書庫へそのまま入れる。開発者モードがオフの PC でも作れるようにするため。
            // 新しい書庫では選んだ項目がそれぞれいちばん上に来るので、同じ項目の中を指すリンクだけを入れる (#367)
            var roots = rows.Select(static r => r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath).ToList();

            // 書庫に付いている MotW は、新しい書庫にも引き継ぐ (#12)。分割ファイルや隣のファイルも読むので画面とは別に読み、
            // 作業中の扱い (SetBusy) の後で読む。読んでいる間にタブを切り替えさせないため (#390)
            var zone = await ReadArchiveZoneAsync(archivePath, format, cancellation.Token);

            var result = await Task.Run(() => ArchiveExtractor.Extract(
                archivePath, format, reading, names, directory, overwrite: false, progress: progress,
                cancellationToken: cancellation.Token, zoneIdentifier: zone, password: password,
                links: new LinkOptions { Roots = roots, Collect = true }));

            // パスワードが違う項目があれば、次の操作で尋ね直す (#438)
            ForgetPasswordIf(result.PasswordMismatch, archivePath);

            if (result.Cancelled)
            {
                StatusMessage.Text = Strings.ExtractOneCancelled;
                return null;
            }

            if (result.Rejected.Count > 0 || result.Failed.Count > 0)
            {
                ShowIdleStatus();
                MessageBox.Show(
                    this,
                    Strings.CreateArchiveFailed(newArchiveName, DescribeNotExtracted(result)),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }

            // 欠けた書庫を黙って作らない。新しい書庫を写しだと思って元を消すと、入らなかった項目が失われる。
            // 取り出し先は新しい空のフォルダーなので、飛ばした項目も上書きできなかった項目も、書庫の中のほかの項目と同じ場所になったもの
            // (同じ名前のファイルどうし、同じ名前のファイルとフォルダー、#427)。理由は一時ファイルの置き場のことになるので出さない
            var collided = CollidedItems(result, withSkipped: true);
            if (collided.Count > 0)
            {
                ShowIdleStatus();
                var preview = string.Join(Environment.NewLine, collided.Take(5).Select(static n => "  " + n));
                var more = collided.Count > 5 ? Strings.More(collided.Count - 5) : string.Empty;
                MessageBox.Show(
                    this,
                    // 数は入らない項目の数。一覧は同じ名前と種類の行をまとめるので、数とは合わないことがある (同じ名前のファイルが 3 個なら、入らないのは 2 個で 1 行)
                    Strings.CreateArchiveFailed(newArchiveName, Strings.SameTargetNotCopied(
                        result.SkippedNames.Count + result.NotReplaced.Count, preview, more)),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }

            // 書庫にフォルダーの項目がある中身の無いフォルダーは、取り出しで作られる (#397)。項目が無いフォルダーも、構造として残るように作っておく
            foreach (var row in rows)
            {
                if (row.Folder is not null)
                {
                    CreateFolderTree(row.Folder, directory);
                }
            }

            // 書庫に入れるのは選んだ項目そのもの。フォルダーは中身ごと入る
            var paths = rows
                .Select(r => r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath)
                .Select(ArchivePath.ToSafeRelativePath)
                .Where(static relative => relative is not null)
                .Select(relative => Path.Combine(directory, relative!))
                .Where(static path => File.Exists(path) || Directory.Exists(path))
                .ToArray();
            return (paths, CarryLinks(result.Links, roots, directory), zone);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidDataException or NotSupportedException
                                   or PathTooLongException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.CreateArchiveFailed(newArchiveName, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }
    }

    /// <summary>書庫の中のフォルダーと、その下のフォルダーを、すべてディスクに作る (#207)。</summary>
    private static void CreateFolderTree(ArchiveFolder folder, string directory)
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

    /// <summary>取り出せなかったものの一覧。書き方は展開の結果 (<see cref="ShowExtractResult"/>) と揃える。</summary>
    /// <param name="result">取り出しの結果。</param>
    /// <param name="failures">並べる失敗した項目。省くと <see cref="ExtractResult.Failed"/> のすべて。ドラッグでは取り出さなかったリンクを除く (#427)。</param>
    private static string DescribeNotExtracted(ExtractResult result, IReadOnlyList<(string Name, string Reason)>? failures = null)
    {
        failures ??= result.Failed;
        var message = new System.Text.StringBuilder();

        AppendRejected(message, result, blankLineBefore: false);

        if (failures.Count > 0)
        {
            message.AppendLine(Strings.NotWrittenFilesLine(failures.Count));
            foreach (var (name, reason) in failures.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }
        }

        return message.ToString().TrimEnd();
    }

    /// <summary>展開しなかった項目 (展開先の外 / リンクの下) を理由ごとに並べる (#402)。</summary>
    private static void AppendRejected(System.Text.StringBuilder message, ExtractResult result, bool blankLineBefore)
    {
        var items = result.RejectedItems();
        if (items.Count == 0)
        {
            return;
        }

        var outside = items.Where(static r => r.Reason == RejectReason.UnsafePath).Select(static r => r.Name).ToList();
        var underLink = items.Where(static r => r.Reason == RejectReason.UnderLink).Select(static r => r.Name).ToList();

        if (outside.Count > 0)
        {
            if (blankLineBefore)
            {
                message.AppendLine();
            }

            message.AppendLine(Strings.RejectedFilesLine(outside.Count));
            message.AppendLine(Strings.RejectedFilesDetail);
            foreach (var name in outside.Take(5))
            {
                message.AppendLine($"  {name}");
            }

            if (outside.Count > 5)
            {
                message.AppendLine("  " + Strings.More(outside.Count - 5).Trim());
            }
        }

        if (underLink.Count > 0)
        {
            if (blankLineBefore || outside.Count > 0)
            {
                message.AppendLine();
            }

            message.AppendLine(Strings.RejectedUnderLinkLine(underLink.Count));
            message.AppendLine(Strings.RejectedUnderLinkDetail);
            foreach (var name in underLink.Take(5))
            {
                message.AppendLine($"  {name}");
            }

            if (underLink.Count > 5)
            {
                message.AppendLine("  " + Strings.More(underLink.Count - 5).Trim());
            }
        }
    }

    /// <summary>
    /// 同じ名前になって入らない項目の一覧 (#427、#435)。種類を添え、名前と種類の組で重なりを除く。
    /// </summary>
    private static List<string> CollidedItems(ExtractResult result, bool withSkipped)
        => (withSkipped ? result.SkippedItems() : [])
            .Concat(result.NotReplacedItems())
            .Select(static n => (Name: ArchiveTreeBuilder.Trim(n.Name), n.Kind))
            .Distinct()
            .Select(static n => Strings.ItemWithKind(n.Name, n.Kind))
            .ToList();

    /// <summary>
    /// 選んだものから作る書庫の名前 (#207)。決め方は落としたとき (#156) と同じで、
    /// 1 個ならその名前、複数ならいまのフォルダーの名前、いちばん上なら書庫の名前にする。
    /// </summary>
    private string? SuggestArchiveName(IReadOnlyList<EntryRow> rows)
    {
        var name = rows.Count > 1
            ? CurrentFolder is { Parent: not null } folder
                ? folder.Name
                : Path.GetFileNameWithoutExtension(Contents!.FilePath)
            : rows[0].Folder is not null
                // フォルダーの名前の「.」は拡張子ではないので、そのまま使う
                ? rows[0].Name
                : Path.GetFileNameWithoutExtension(rows[0].Name);

        return string.IsNullOrEmpty(name) ? null : name + ".zip";
    }

    /// <summary>
    /// 保存先に同じ名前があれば、エクスプローラーと同じく「 (2)」を付けた名前にする (#207)。
    /// </summary>
    /// <remarks>
    /// 元の書庫の隣に作るので、名前の案が元の書庫そのものと重なることがある
    /// (いちばん上で複数選んだとき)。そのまま出すと、うっかり置き換えを選ばせることになる。
    /// </remarks>
    private static string AvoidExistingName(string directory, string fileName)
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
    private string? OutermostArchiveDirectory(ArchiveTab tab)
    {
        var path = tab.FilePath;
        var nest = tab.Nest;

        // 親は必ずタブの中にあるので、タブの数より深くはならない。数えておくのは、
        // 思わぬ繋がりで輪になったときに抜けられるようにするため
        for (var depth = 0; nest is not null && depth < _tabs.Count; depth++)
        {
            path = nest.ArchivePath;
            nest = _tabs.FirstOrDefault(
                t => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase))?.Nest;
        }

        var directory = Path.GetDirectoryName(path);
        var temp = Path.TrimEndingDirectorySeparator(TempWorkspace.Root) + Path.DirectorySeparatorChar;
        return directory is null || (directory + Path.DirectorySeparatorChar).StartsWith(
            temp, StringComparison.OrdinalIgnoreCase)
            ? null
            : directory;
    }

    /// <summary>ディスク上のファイルやフォルダを、いま表示しているフォルダに追加する。</summary>
    private async Task AddToArchiveAsync(IReadOnlyList<string> sourcePaths)
    {
        if (!CanEdit || Contents is null)
        {
            return;
        }

        // パスワード付きの書庫では、足すものも同じ合言葉で暗号化する (#20)
        if (!TryGetPassword(out var password))
        {
            return;
        }

        // 足す先は、探す前に見ていたフォルダー。検索の結果 (#215) のままでは、
        // どこに入ったのかが見えないので、そこへ戻ってから足す
        LeaveSearch();

        var archivePath = Contents.FilePath;
        var destinationFolder = CurrentFolder?.FullPath ?? string.Empty;

        // 同名のエントリがある場合だけ確認を出す。無用な確認は挟まない
        var replaceExisting = true;
        List<string> conflicts;

        // 下見でもフォルダーをたどる。大きなフォルダーでは時間がかかるので、画面を止めず、中止もできるようにする (#366)
        using (var looking = new CancellationTokenSource())
        {
            _cancellation = looking;
            SetBusy(true);
            try
            {
                conflicts = await FindConflictsAsync(sourcePaths, destinationFolder, looking.Token);
            }
            catch (OperationCanceledException)
            {
                StatusMessage.Text = Strings.AddCancelled;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(
                    this,
                    Strings.AddFailed(Strings.Reason(ex)),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            finally
            {
                _cancellation = null;
                SetBusy(false);
            }
        }

        if (conflicts.Count > 0)
        {
            var preview = string.Join(Environment.NewLine, conflicts.Take(5).Select(static c => "  " + c));
            var more = conflicts.Count > 5 ? Strings.More(conflicts.Count - 5) : string.Empty;

            var answer = MessageBox.Show(
                this,
                Strings.ConfirmReplace(conflicts.Count, preview, more),
                AppName, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (answer == MessageBoxResult.Cancel)
            {
                return;
            }

            replaceExisting = answer == MessageBoxResult.Yes;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var progress = new Progress<AddProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.Adding(p.CurrentName);
        });

        // パスワード付きの書庫は、残すエントリも暗号化し直すため書庫全体を作り直す。
        // 2,000件の書庫に1件足すのに3.5秒かかる。何が起きているかを出しておく (#20)
        if (password is not null)
        {
            ProgressIndicator.IsIndeterminate = true;
            StatusMessage.Text = Strings.RebuildingEncrypted;
        }

        var undo = await BeginUndoAsync(archivePath, UndoKind.Add);
        try
        {
            var result = await Task.Run(() => password is null
                ? ZipArchiveWriter.Add(
                    archivePath, sourcePaths, destinationFolder, replaceExisting,
                    progress, cancellation.Token)
                : ZipEncryptedWriter.Add(
                    archivePath, sourcePaths, destinationFolder, replaceExisting, password,
                    progress, cancellation.Token));

            ShowAddResult(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, archivePath);
            MessageBox.Show(
                this,
                Strings.AddFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
            else
            {
                // 書庫の中身が変わったので読み直す。表示位置は保つ
                await OpenArchiveAsync(archivePath, destinationFolder);
            }
        }
    }

    private void ShowAddResult(AddResult result)
    {
        if (result.Cancelled)
        {
            StatusMessage.Text = Strings.AddCancelled;
            MessageBox.Show(
                this,
                Strings.AddCancelledDetail,
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var message = new System.Text.StringBuilder();
        message.AppendLine(Strings.AddedFilesLine(result.Added));

        if (result.Replaced > 0)
        {
            message.AppendLine(Strings.ReplacedFilesLine(result.Replaced));
        }

        if (result.Skipped > 0)
        {
            message.AppendLine(Strings.KeptFilesLine(result.Skipped));
        }

        var icon = MessageBoxImage.Information;
        if (result.Failed.Count > 0)
        {
            icon = MessageBoxImage.Warning;
            message.AppendLine();
            message.AppendLine(Strings.FailedFilesLine(result.Failed.Count));
            foreach (var (name, reason) in result.Failed.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }
        }

        var outside = OutsideLinksText(result);
        if (outside is not null)
        {
            message.AppendLine();
            message.Append(outside);
        }

        StatusMessage.Text = Strings.AddDone(result.Added + result.Replaced);

        // うまくいった場合はステータスバーだけにする。ファイルを放り込むたびに
        // ダイアログを閉じさせるのは邪魔でしかない。伝えることがある場合だけ出す
        if (result.Failed.Count == 0 && result.Skipped == 0 && outside is null)
        {
            return;
        }

        MessageBox.Show(this, message.ToString().TrimEnd(), AppName, MessageBoxButton.OK, icon);
    }

    /// <summary>
    /// 外を指すリンクの知らせ (#366)。外を指すリンクは、指す先のパス (ユーザー名などが入ることがある) がそのまま書庫に入っている。
    /// 名前を挙げて知らせる。無ければ <see langword="null"/>。
    /// </summary>
    private static string? OutsideLinksText(AddResult result)
    {
        var outside = result.Links.Where(static l => l.Outside).ToList();
        if (outside.Count == 0)
        {
            return null;
        }

        var message = new System.Text.StringBuilder();
        message.AppendLine(Strings.LinksAddedLine(result.Links.Count));
        message.AppendLine(Strings.OutsideLinksLine(outside.Count));
        foreach (var link in outside.Take(5))
        {
            message.AppendLine(Strings.LinkLine(link.Name, link.Target));
        }

        if (outside.Count > 5)
        {
            message.AppendLine(Strings.More(outside.Count - 5).TrimStart('\r', '\n'));
        }

        return message.ToString();
    }

    /// <summary>追加しようとしている名前のうち、書庫内に既にあるものを返す。</summary>
    private async Task<List<string>> FindConflictsAsync(
        IReadOnlyList<string> sourcePaths, string destinationFolder, CancellationToken cancellationToken)
    {
        if (Contents is null)
        {
            return [];
        }

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPaths(Contents.Root, existing);

        var planned = await Task.Run(
            () => ZipArchiveWriter.PlanEntryNames(sourcePaths, destinationFolder, cancellationToken), cancellationToken);

        return planned.Where(name => existing.Contains(name.TrimEnd('/'))).ToList();
    }

    private static void CollectPaths(ArchiveFolder folder, HashSet<string> into)
    {
        foreach (var file in folder.Files)
        {
            into.Add(file.FullPath);
        }

        foreach (var child in folder.Folders)
        {
            into.Add(child.FullPath);
            CollectPaths(child, into);
        }
    }

    // ------------------------------------------------------------------ 外での書き換えに追随する (#64)

    /// <summary>書庫を見に行く間隔。編集中のファイルの巡回 (#16) と合わせる。</summary>
    private static readonly TimeSpan ArchiveWatchInterval = TimeSpan.FromSeconds(1);

    /// <summary>開いている書庫の見張りを動かす。書庫を1つも開いていなければ止める。</summary>
    private void StartArchiveWatch()
    {
        if (_tabs.Count == 0)
        {
            _archiveWatch?.Stop();
            return;
        }

        if (_archiveWatch is null)
        {
            _archiveWatch = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = ArchiveWatchInterval,
            };
            _archiveWatch.Tick += ArchiveWatch_Tick;
        }

        _archiveWatch.Start();
    }

    /// <summary>いま書庫を見に行ってよい状態かどうか。</summary>
    /// <remarks>
    /// 他の処理の最中は見送る。次の巡回で拾える。自分で書き換えている最中に
    /// 読み直すと、書き込みの途中を読むことになる。
    /// </remarks>
    private bool CanWatchNow()
        => !IsBusy && !_askingAboutEdit && !_closeWhenIdle
           && _editingRow is null && !_draggingOut;

    /// <summary>
    /// 開いている書庫が外で書き換えられていないか見に行き、変わっていれば読み直す (#64)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 他のアプリで書庫を書き換えたあと、こちらの一覧が古いままだと、
    /// 無いファイルを開こうとしたり、消えたはずのファイルを取り出したりしてしまう。
    /// 尋ねずに読み直すのは、一覧を最新にするだけで失うものが無いため。
    /// </para>
    /// <para>
    /// 見ていないタブは印だけ付けて、そのタブへ移ったときに読み直す。裏で読み直すと、
    /// 見ている書庫の表示が別の書庫の読み込みで置き換わってしまう。
    /// </para>
    /// </remarks>
    private async void ArchiveWatch_Tick(object? sender, EventArgs e)
    {
        if (_watchingArchives || !CanWatchNow())
        {
            return;
        }

        ArchiveTab? active = null;
        _watchingArchives = true;

        try
        {
            // ファイルを見に行くのは別スレッドで。ネットワーク上の書庫では
            // 状態を1つ読むだけでも待たされることがあり、画面が固まる (#39)
            var tabs = _tabs.ToArray();
            var stamps = await Task.Run(
                () => Array.ConvertAll(tabs, static t => FileStamp.Read(t.FilePath)));

            // 見に行っている間に何かが始まっていたら、次の巡回に回す
            if (!CanWatchNow())
            {
                return;
            }

            for (var i = 0; i < tabs.Length; i++)
            {
                var tab = tabs[i];

                if (!_tabs.Contains(tab) || !tab.DetectExternalChange(stamps[i]))
                {
                    continue;
                }

                // 読み直しに失敗しても、同じ書き換えで毎秒やり直さないようにする
                tab.MarkAttempted();

                if (ReferenceEquals(tab, Tab))
                {
                    active = tab;
                }
                else
                {
                    tab.NeedsReload = true;
                }
            }
        }
        finally
        {
            _watchingArchives = false;
        }

        if (active is null)
        {
            return;
        }

        var name = active.Title;

        if (await OpenArchiveAsync(active.FilePath, CurrentFolder?.FullPath, quiet: true)
            && ReferenceEquals(Tab, active))
        {
            StatusMessage.Text = Strings.ReloadedAfterExternalChange(name);
        }
    }

    // ------------------------------------------------------------------ 保存されたら書き戻す (#16)

    /// <summary>書庫の中の書庫を、専用のタブで開く (#30)。</summary>
    /// <remarks>
    /// 親書庫との繋がりはタブに持たせる。いまは中を見るところまでで、書き換えた
    /// 結果を親書庫へ戻すのは次の段階 (仕様書 4.3節)。
    /// ステータスバーは書き換えない。ほかの書庫と同じ要約に「〜の中」が入り、
    /// 読み取りのみなどの断り書きも残る (#210)。
    /// </remarks>
    private async Task OpenNestedAsync(ArchiveEntry entry, string target, string parentPath)
    {
        var nest = new NestSession(parentPath, entry, target, ParentFolderOf(entry.FullPath))
        {
            FromChosenNames = Contents is { Names.IsDefault: false },
        };

        // 親の書庫のほかの項目と別のパスワードで取り出した書庫は、親へ上書きで保存させない (#438)。
        // 書き戻しは親の書庫全体を 1 つのパスワードで作り直すので、この項目のパスワードが黙って変わるため。
        // 親のタブを閉じたときと同じく、「名前を付けて保存」だけにする
        var otherPassword = _otherPasswordTemps.Contains(target);

        // 親が書き換えられない書庫 (7z などの形式、自己解凍、分割、名前の読み方を選び直したもの) なら、
        // 上書きの保存は必ず失敗する (#525)。先に「保存」を出して、押したあとやタブを閉じるときに断らないよう、
        // 開いた時点で「名前を付けて保存」だけにする
        var parentReadOnly = Contents is not { IsEditable: true };

        if (otherPassword || parentReadOnly)
        {
            nest.Orphan();
        }

        if (await OpenArchiveAsync(target, inNewTab: true, nest: nest) && nest.Orphaned)
        {
            StatusMessage.Text = parentReadOnly
                ? Strings.NestParentReadOnly(entry.Name, Path.GetFileName(parentPath))
                : Strings.NestOtherPassword(entry.Name, Path.GetFileName(parentPath));
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => _ = SaveNestAsync();

    /// <summary>中の書庫の変更を、親の書庫へ書き戻す (#30)。</summary>
    /// <remarks>
    /// ふだんの書き換えはその場で書庫に入るため、Expzip には保存という操作が無い。
    /// 中の書庫だけは一時ファイルの上で書き換わるので、親へ戻す操作が要る。
    /// </remarks>
    private async Task SaveNestAsync()
    {
        if (Tab?.Nest is not { } nest || IsBusy)
        {
            return;
        }

        // 親のタブが閉じられていると上書き保存はできない。別のファイルとして残す
        if (nest.Orphaned)
        {
            SaveNestAs(nest);
            return;
        }

        nest.DetectChange();

        if (!nest.HasPendingChanges)
        {
            StatusMessage.Text = Strings.NestNoChanges;
            return;
        }

        if (await ApplyNestAsync(nest))
        {
            StatusMessage.Text = Strings.NestApplied(
                nest.EntryPath, Path.GetFileName(nest.ArchivePath));
        }
    }

    /// <summary>ツールバーの絵のボタンに、名前と説明を入れる (#102)。</summary>
    /// <remarks>
    /// 名前は支援技術と画面のテストが拾うもの、説明はマウスを当てた人が読むもので、
    /// 相手が違う。前者は短い見出し、後者は何が起きるかの一文にする。
    /// </remarks>
    private static void NameTool(Button button, string name, string tooltip)
    {
        AutomationProperties.SetName(button, name);
        button.ToolTip = tooltip;
    }

    /// <summary>保存ボタンの名前を、上書きできるかどうかで選ぶ (#30)。</summary>
    /// <remarks>絵は同じままにする。同じ保存なので、違うのは行き先だけ (#102)。</remarks>
    private void ShowSaveLabel(NestSession? nest)
    {
        var orphaned = nest is { Orphaned: true };
        NameTool(
            SaveButton,
            orphaned ? Strings.SaveAs : Strings.Save,
            orphaned ? Strings.SaveAsTooltip : Strings.SaveTooltip);
    }

    /// <summary>閉じた書庫を親にしているタブに、上書き保存できなくなったことを伝える (#30)。</summary>
    /// <returns>伝えるべき知らせ。対象が無ければ <see langword="null"/>。</returns>
    private string? MarkOrphans(string closedPath)
    {
        string? notice = null;

        foreach (var other in _tabs)
        {
            if (other.Nest is not { Orphaned: false } nest
                || !string.Equals(nest.ArchivePath, closedPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            nest.Orphan();
            notice = Strings.NestOrphaned(other.Title, Path.GetFileName(closedPath));
        }

        return notice;
    }

    /// <summary>中の書庫を、別のファイルとして保存する (#30)。</summary>
    /// <remarks>
    /// 親のタブが閉じられていると上書き保存はできない。取り出した一時ファイルは
    /// アプリを終えると消えるため、残す手立てとしてこれだけは出しておく。
    /// </remarks>
    private void SaveNestAs(NestSession nest)
    {
        var dialog = new SaveFileDialog
        {
            Title = Strings.SaveAsDialogTitle,
            Filter = Strings.ZipFilter,
            FileName = nest.Name,
            AddExtension = true,
            OverwritePrompt = true,
        };

        var directory = Path.GetDirectoryName(nest.ArchivePath);

        if (!string.IsNullOrEmpty(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            // 失敗しても、上書きを選んだ元のファイルは残る (#320)
            AtomicFile.Copy(nest.TempPath, dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(
                this,
                Strings.NestSaveAsFailed(dialog.FileName, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 書き出した先は親書庫ではないため、未反映のままにしておく理由が無い
        nest.MarkApplied();
        StatusMessage.Text = Strings.NestSavedAs(dialog.FileName);
    }

    /// <summary>中の書庫を親書庫へ書き戻し、親のタブを読み直させる (#30)。</summary>
    /// <returns>書き戻せた場合は true。</returns>
    private async Task<bool> ApplyNestAsync(NestSession nest)
    {
        var parent = _tabs.FirstOrDefault(
            t => string.Equals(t.FilePath, nest.ArchivePath, StringComparison.OrdinalIgnoreCase));

        // 親のタブが閉じられていると、パスワードが要るかどうかも分からないまま
        // 書き込むことになる。仕様書 4.3節 でも、親を先に閉じた場合は上書き保存を
        // しないと決めてある
        if (parent is null)
        {
            MessageBox.Show(
                this,
                Strings.NestParentClosed(Path.GetFileName(nest.ArchivePath)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        // 名前の読み方を選び直した親へは書き戻さない (#335)。親の書き換えになり、
        // 読み方が違うと、中の書庫を名前で引き当てられずに別の項目を足してしまう
        if (nest.FromChosenNames || !parent.Contents.Names.IsDefault)
        {
            MessageBox.Show(this, Strings.NamesChosenReadOnly, AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (!await ApplyEditAsync(nest))
        {
            return false;
        }

        // 親の中身は変わっている。次にそのタブを見るときに読み直す。
        // 親自身が中の書庫なら、その一時ファイルが変わったことになり、
        // さらに上へ戻す必要があることも同じ仕掛けで拾える
        parent.NeedsReload = true;
        parent.ReloadFromNest = true;
        return true;
    }

    /// <summary>取り出したファイルを見張り始める。保存されたら書庫へ反映するか尋ねる。</summary>
    /// <returns>開けたときにステータスバーへ出す文。見張るかどうかで変わる。</returns>
    private string StartEditing(ArchiveEntry entry, string target, string directory)
    {
        // 書き戻せない形式では見張らない。尋ねても応えられない (#19)
        if (Contents is not { IsEditable: true })
        {
            return Strings.OpenedReadOnly(
                entry.Name, ArchiveFormats.DisplayName(Contents!.Format));
        }

        // 書庫のほかの項目と別のパスワードで取り出したものは見張らない (#438)。開き直して取り出しを省いたときも同じ
        if (_otherPasswordTemps.Contains(target))
        {
            return Strings.OpenedOtherPassword(entry.Name);
        }

        _edits.Add(new EditSession(Contents.FilePath, entry, target, ParentFolderOf(entry.FullPath)));

        // 巡回はファイルを編集し始めてから動かす。書庫を見ているだけの間は要らない
        if (_editWatch is null)
        {
            _editWatch = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _editWatch.Tick += EditWatch_Tick;
        }

        _editWatch.Start();
        return Strings.OpenedWatching(entry.Name);
    }

    /// <summary>書庫内のパスから、その親フォルダのパスを取り出す。</summary>
    private static string ParentFolderOf(string entryPath)
    {
        var separator = entryPath.LastIndexOf('/');
        return separator < 0 ? string.Empty : entryPath[..separator];
    }

    private EditSession? FindEdit(string tempPath)
        => _edits.FirstOrDefault(
            e => string.Equals(e.TempPath, tempPath, StringComparison.OrdinalIgnoreCase));

    private async void EditWatch_Tick(object? sender, EventArgs e)
    {
        // 他の処理の最中や、既に尋ねている最中は見送る。次の巡回で拾える
        if (_askingAboutEdit || IsBusy || _closeWhenIdle)
        {
            return;
        }

        var changed = _edits.FirstOrDefault(static s => s.DetectChange());
        if (changed is null)
        {
            return;
        }

        _askingAboutEdit = true;
        try
        {
            if (!TryEnsureArchiveOpenForEdit(changed, out _))
            {
                return;
            }

            var answer = MessageBox.Show(
                this,
                Strings.ConfirmApplyEdit(changed.EntryPath),
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);

            if (answer == MessageBoxResult.Yes)
            {
                await ApplyEditAsync(changed);
            }
        }
        finally
        {
            _askingAboutEdit = false;
        }
    }

    /// <summary>
    /// 書き戻す先の書庫のタブが開いていて書き換え可能かを確かめる (#463)。
    /// タブが閉じられている、名前の読み方を選び直している、または読み取りのみなら理由を案内して false を返す。
    /// </summary>
    private bool TryEnsureArchiveOpenForEdit(EditSession session, out ArchiveTab? open)
    {
        open = _tabs.FirstOrDefault(
            t => string.Equals(t.FilePath, session.ArchivePath, StringComparison.OrdinalIgnoreCase));

        if (open is null)
        {
            MessageBox.Show(
                this,
                Strings.ApplyEditArchiveClosed(session.EntryPath, Path.GetFileName(session.ArchivePath)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!open.Contents.Names.IsDefault)
        {
            MessageBox.Show(this, Strings.NamesChosenReadOnly, AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (!open.Contents.IsEditable)
        {
            MessageBox.Show(
                this,
                Strings.ApplyEditReadOnly(session.EntryPath, Path.GetFileName(session.ArchivePath)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 外で書き換えられたまま未再読込の背景タブを、書き戻し前に最新状態へ読み直す (#463)。
    /// 無暗号だった書庫が外で暗号化された場合に、古い状態のまま平文で書き戻すのを防ぐ。
    /// </summary>
    private async Task<bool> RefreshTabBeforeWriteBackAsync(ArchiveTab tab, EditSession session)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        try
        {
            var stamp = FileStamp.Read(tab.FilePath);
            var refreshed = await Task.Run(
                () => ArchiveReader.Open(tab.FilePath, tab.Contents.Names, null, cancellation.Token),
                cancellation.Token);
            tab.Contents = refreshed;
            tab.CurrentFolder = FindFolder(refreshed.Root, tab.CurrentFolder.FullPath) ?? refreshed.Root;
            tab.MarkRead(stamp);
            tab.ReloadFromNest = false;
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusMessage.Text = Strings.ApplyEditCancelled;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.ApplyEditFailed(session.EntryPath, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);
        }
    }

    /// <summary>編集した一時ファイルを書庫へ書き戻す。</summary>
    /// <returns>書き戻せた場合は true。</returns>
    /// <remarks>
    /// 書き戻しは追加と、古い名前の削除の 2 回の書き換えになることがある。元に戻すとき (#260) は
    /// まとめて 1 回で戻るように、前後を 1 つの履歴にする。中の書庫の保存 (#30) もここを通る。
    /// </remarks>
    private async Task<bool> ApplyEditAsync(EditSession session)
    {
        if (IsBusy || !TryEnsureArchiveOpenForEdit(session, out var open))
        {
            return false;
        }

        // 再読込印が付いているか、確認ダイアログ表示中など監視停止中にファイルが変わっていれば読み直す (#463)
        var currentStamp = await Task.Run(() => FileStamp.Read(open!.FilePath));
        if (open!.NeedsReload || open.HasFileStampChanged(currentStamp))
        {
            if (!await RefreshTabBeforeWriteBackAsync(open, session))
            {
                return false;
            }

            if (!TryEnsureArchiveOpenForEdit(session, out _))
            {
                return false;
            }
        }

        // 見ているタブではなく、書き戻す先の書庫から引く。開いたときと違うタブを
        // 見ている状態で保存されることがあり、そのときに取り違える (#16, #30)
        if (!TryGetPassword(session.ArchivePath, out var password))
        {
            return false;
        }

        // ほかの書き換えと同じく、作業中にしてから書庫を取っておく (#267)。逆にすると、
        // 別のドライブの書庫を写している数秒の間に削除などが始められ、その変化が
        // 「書き戻し」として履歴に積まれる。古い名前の削除まで終えてから作業中を解く
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        StatusMessage.Text = Strings.ApplyingEdit(session.Name);

        bool applied;
        var undo = await BeginUndoAsync(session.ArchivePath, UndoKind.WriteBack);
        try
        {
            applied = await WriteBackAsync(session, password, cancellation.Token);
        }
        finally
        {
            _undoHistory.Complete(undo);
            _cancellation = null;
            SetBusy(false);
        }

        if (!applied)
        {
            return false;
        }

        session.MarkApplied();

        // 反映後は大きさや圧縮率が変わっているので、開いている書庫なら表示を更新する
        if (Contents is not null
            && string.Equals(Contents.FilePath, session.ArchivePath, StringComparison.OrdinalIgnoreCase))
        {
            await OpenArchiveAsync(session.ArchivePath, CurrentFolder?.FullPath);
        }

        StatusMessage.Text = Strings.ApplyEditDone(session.Name);
        return true;
    }

    /// <summary>書き戻しの書き換えそのもの。作業中にしてから呼ぶ。</summary>
    /// <returns>書き戻せた場合は true。</returns>
    private async Task<bool> WriteBackAsync(
        EditSession session, string? password, CancellationToken cancellationToken)
    {
        var progress = new Progress<AddProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.ApplyingEdit(session.Name);
        });

        AddResult? result = null;
        try
        {
            // 追加と同じ経路を通す。取り出したときのパスをそのまま使っているので、
            // 追加先フォルダを指定すれば元のエントリを置き換える形になる。
            result = await Task.Run(() => password is null
                ? ZipArchiveWriter.Add(
                    session.ArchivePath, [session.TempPath], session.DestinationFolder,
                    replaceExisting: true, progress, cancellationToken)
                : ZipEncryptedWriter.Add(
                    session.ArchivePath, [session.TempPath], session.DestinationFolder,
                    replaceExisting: true, password, progress, cancellationToken));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or NotImplementedException)
        {
            ForgetPasswordAfterRewrite(ex, session.ArchivePath);

            // 書庫に読めない項目 (パスワードが合わない、壊れている、方式に対応していない) があると、
            // 何度反映しても同じところで止まる。編集した内容を別に残すよう案内する (#442)
            var reason = Strings.Reason(ex);
            if (ex is RewriteReadException)
            {
                reason += Environment.NewLine + Environment.NewLine
                    + (session is NestSession ? Strings.NestSaveAsInstead : Strings.ApplyEditKeepElsewhere);
            }

            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.ApplyEditFailed(session.EntryPath, reason),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 失敗は上で知らせてある。「中断しました」で上書きしない
        if (result is null)
        {
            return false;
        }

        if (result.Cancelled)
        {
            StatusMessage.Text = Strings.ApplyEditCancelled;
            return false;
        }

        if (result.Failed.Count > 0)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.ApplyEditFailed(session.EntryPath, result.Failed[0].Reason),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        // 書き戻したエントリ名は区切りを `/` に正規化した形になる。DOS時代の
        // ツールが書いた `\` 区切りの書庫では元のエントリが別物として残るため、
        // その場合だけ消しておく。放っておくと同じファイルが二重に見える。
        var written = session.DestinationFolder.Length == 0
            ? session.Name
            : session.DestinationFolder + "/" + session.Name;

        if (!string.Equals(written, session.SourceName, StringComparison.Ordinal))
        {
            try
            {
                var stale = session.SourceName;
                await Task.Run(() => password is null
                    ? ZipArchiveWriter.Delete(
                        session.ArchivePath, new HashSet<string>(StringComparer.Ordinal) { stale },
                        [], CancellationToken.None)
                    : ZipEncryptedWriter.Delete(
                        session.ArchivePath, new HashSet<string>(StringComparer.Ordinal) { stale },
                        [], password, CancellationToken.None));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException
                                       or NotSupportedException or NotImplementedException)
            {
                // 消せなくても書き戻し自体は済んでいる。二重に見えるだけで中身は無事
            }
        }

        return true;
    }

    /// <summary>
    /// まだ書庫に反映していない編集があれば、終了前に尋ねる (#16)。
    /// </summary>
    /// <returns>そのまま閉じてよい場合は true。</returns>
    private bool ConfirmPendingEdits()
    {
        // 中の書庫が書き換わったかどうかは、その場で見れば分かる。書き換えたのは
        // Expzip 自身なので、外のアプリのように見張り続ける必要がない (#30)
        var nests = new List<NestSession>();

        foreach (var tab in _tabs)
        {
            if (tab.Nest is { Orphaned: false } nest)
            {
                nest.DetectChange();

                if (nest.HasPendingChanges)
                {
                    nests.Add(nest);
                }
            }
        }

        var pending = _edits.Where(static s => s.HasPendingChanges).ToList();

        if (pending.Count == 0 && nests.Count == 0)
        {
            return true;
        }

        var names = string.Join(
            Environment.NewLine,
            pending.Select(static s => Strings.Bullet + s.EntryPath)
                .Concat(nests.Select(static n => Strings.Bullet + n.EntryPath)));
        var answer = MessageBox.Show(
            this,
            Strings.ConfirmPendingEdits(names),
            AppName, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);

        if (answer == MessageBoxResult.Cancel)
        {
            return false;
        }

        if (answer == MessageBoxResult.No)
        {
            // 破棄して閉じる。以降は聞き直さない
            foreach (var session in pending.Concat<EditSession>(nests))
            {
                session.MarkApplied();
            }

            return true;
        }

        // 反映してから閉じる。書き戻しは非同期なので、いったん閉じるのを止める
        _closingAfterSave = true;
        _ = ApplyPendingThenCloseAsync(pending);
        return false;
    }

    private async Task ApplyPendingThenCloseAsync(IReadOnlyList<EditSession> pending)
    {
        foreach (var session in pending)
        {
            if (!await ApplyEditAsync(session))
            {
                // 反映できなかったものは残す。閉じるのは取りやめ、状況を見せる
                _closingAfterSave = false;
                return;
            }
        }

        // 中の書庫を親へ戻すと、その親の一時ファイルも変わる。何段でも上まで
        // 順に戻す必要があるため、一覧を作り置きせず、そのつど探し直す (#30)
        while (InnermostPendingNest() is { } nest)
        {
            if (!await ApplyNestAsync(nest))
            {
                _closingAfterSave = false;
                return;
            }
        }

        _closingAfterSave = false;
        Close();
    }

    /// <summary>まだ親へ戻していない中の書庫のうち、いちばん内側のもの (#30)。</summary>
    /// <remarks>
    /// 中の書庫のタブは必ず親のタブより後に開かれるため、後ろから探せば
    /// 内側から順に見つかる。内側から戻さないと、外側へ戻す中身が古くなる。
    /// </remarks>
    private NestSession? InnermostPendingNest()
    {
        for (var i = _tabs.Count - 1; i >= 0; i--)
        {
            if (_tabs[i].Nest is not { Orphaned: false } nest)
            {
                continue;
            }

            nest.DetectChange();

            if (nest.HasPendingChanges)
            {
                return nest;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ 自己解凍書庫の作成 (#29)

    private async void SfxButton_Click(object sender, RoutedEventArgs e)
        => await CreateSfxAsync();

    /// <summary>いま開いている書庫を、自己解凍書庫として書き出す (#29)。</summary>
    /// <remarks>
    /// 取り出すプログラムの後ろに書庫をそのまま繋ぐだけ。詳しくは仕様書 4.7節。
    /// </remarks>
    private async Task CreateSfxAsync()
    {
        if (Contents is not { } contents || IsBusy)
        {
            return;
        }

        // 作ってから動かないと分かるのがいちばん困る。先に断る
        if (SfxWriter.Reject(contents) is { } reason)
        {
            MessageBox.Show(
                this,
                Strings.SfxRejected(reason),
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 自己解凍のプログラムは、まだリンクを展開できない (#368)。受け取った人の PC で起きることを先に知らせる (#366)
        if (contents.LinkCount > 0
            && MessageBox.Show(
                this,
                Strings.ConfirmSfxWithLinks(contents.LinkCount),
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = Strings.SfxDialogTitle,
            Filter = Strings.SfxFilter,
            DefaultExt = SfxWriter.Extension,
            AddExtension = true,
            FileName = SfxWriter.SuggestedName(contents.FilePath),
            OverwritePrompt = true,
        };

        var directory = Path.GetDirectoryName(contents.FilePath);

        if (!string.IsNullOrEmpty(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // 保存ウィンドウで選んだファイル名に向きを変える制御文字があれば除いて作成する (#380)
        SfxDestination destination;
        try
        {
            destination = SfxWriter.ResolveDestination(dialog.FileName);
        }
        catch (Exception ex) when (ex is SfxNameException or ReservedNameException or BidiFileNameException)
        {
            var message = ex is ReservedNameException reserved
                ? Strings.SfxFailed(reserved.TargetPath, Strings.Reason(reserved))
                : Strings.Reason(ex);
            MessageBox.Show(
                this,
                message,
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 元の書庫そのものに書き込ませない。読みながら書くことになる。向きを変える文字を除いたあとの名前で比べる (#380)
        if (string.Equals(
                Path.GetFullPath(destination.Path),
                Path.GetFullPath(contents.FilePath),
                StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                this,
                Strings.SfxFailed(destination.Path, Strings.SfxSameFile),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var archivePath = contents.FilePath;

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        StatusMessage.Text = Strings.SfxCreating;

        bool markLost;
        try
        {
            markLost = await Task.Run(
                () => SfxWriter.Create(
                    archivePath,
                    destination.Path,
                    cancellation.Token,
                    overwrite: !destination.Stripped,
                    names: contents.Names.Encoding),
                cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage.Text = Strings.SfxCancelled;
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidOperationException or NotSupportedException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.SfxFailed(destination.Path, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);
        }

        StatusMessage.Text = Strings.SfxDone(destination.Path, TryGetLength(destination.Path));

        // 名前を変えたことと、MotW を保存できなかったこと (#523) は、1 つのダイアログにまとめて出す
        var notices = new List<string>();
        if (destination.Stripped)
        {
            notices.Add(Strings.SfxNameStripped(Path.GetFileName(destination.Path)));
        }

        if (markLost)
        {
            notices.Add(Strings.SfxMarkNotSaved);
        }

        if (notices.Count > 0)
        {
            MessageBox.Show(
                this,
                string.Join(Environment.NewLine + Environment.NewLine, notices),
                AppName, MessageBoxButton.OK, markLost ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
    }

    // ------------------------------------------------------------------ ドラッグアウト (#17)

    /// <summary>
    /// 一度に取り出せる件数の上限。
    /// ドラッグの開始は同期処理のため、展開にかかる時間がそのまま無応答時間になる。
    /// </summary>
    /// <remarks>
    /// ファイル 1 個ごとに、作って書き込む時間と、MotW (#12) を書く時間がかかる。
    /// 展開を並列にしても (#195) ほとんど縮まない。MotW のある書庫では、この件数で 1.2〜1.4 秒 (#200)。
    /// 縮める手立てが無いので、上げも下げもしない。
    /// </remarks>
    private const int DragOutFileLimit = 3000;

    /// <summary>一度に取り出せる合計サイズの上限 (#200)。</summary>
    /// <remarks>
    /// 一時フォルダーが SSD なら、展開は並列になり (#195)、1.5 GB (1,606 個) を 1.2 秒ほどで取り出せる。
    /// 1 GB までなら、固まる時間は 1 秒前後に収まる。HDD や分からないときは並列にならないので、
    /// これまでどおり 512 MB まで (#18 の実測で、およそ 300 MB/秒)。
    /// </remarks>
    private long DragOutByteLimit => _dragOutByteLimit ??=
        SeekPenalty.Of(Path.GetTempPath()) == false ? 1024L * 1024 * 1024 : 512L * 1024 * 1024;

    /// <summary><see cref="DragOutByteLimit"/> の控え。ディスクに尋ねるのは 1 回で済ませる。</summary>
    private long? _dragOutByteLimit;

    private void EntryList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelPendingRename();

        // 名前の入力欄の中は、文字を選ぶための操作。持ち出しや囲む選択を始めない (#284)
        if (InRenameBox(e.OriginalSource))
        {
            BeginSelectingInRenameBox(e.OriginalSource);
            _dragCandidate = false;
            _marqueeCandidate = false;
            _pressedOnBlank = false;
            _selectOnRelease = null;
            return;
        }

        // 名前の上か、選んである行の上で押された場合はドラッグの起点にする。
        // それ以外 (選んでいない行の名前以外の列と、行の下の余白) からは、囲んで選ぶ (#205)。
        // エクスプローラーと同じ。選んだ行は、どの列をつかんでも持ち出せる
        var item = e.OriginalSource is DependencyObject source
            ? ItemsControl.ContainerFromElement(EntryList, source) as ListViewItem
            : null;

        // 詳細以外の形 (#216) には列が無い。項目の枠の上ならどこからでも持ち出し、
        // 枠の外 (項目の間や下の余白) から囲む。名前の変更は名前の字の上を押したときだけ (エクスプローラーと同じ)
        var onName = item is not null && (_shownView == EntryView.Details
            ? IsInNameColumn(e.GetPosition(item))
            : e.OriginalSource is TextBlock { Tag: "EntryName" });
        var grabsRow = item is not null && (onName || item.IsSelected || _shownView != EntryView.Details);

        _dragCandidate = grabsRow;
        _dragOrigin = e.GetPosition(null);
        _marqueeCandidate = false;

        // 見出しとスクロールバーは囲む起点にしない。行が並ぶ枠の中だけ
        if (!grabsRow && TryGetItemsViewport(out var viewport, out var scroll)
            && new Rect(viewport.RenderSize).Contains(e.GetPosition(viewport)))
        {
            _marqueeCandidate = true;
            _marqueeAnchor = ToContent(e.GetPosition(viewport), scroll);
        }

        _pressedOnBlank = _marqueeCandidate && item is null;

        // 複数選んであるうちの 1 行を押しても、ここでは選択を変えない (#205)。一覧は押した時点で
        // その行だけを選び直すので、まとめて持ち出そうとしても 1 個になる。
        // エクスプローラーと同じく、動かさずに放したときに、その行だけを選ぶ
        _selectOnRelease = null;
        if (item is { IsSelected: true, Content: EntryRow pressed }
            && EntryList.SelectedItems.Count > 1
            && Keyboard.Modifiers == ModifierKeys.None)
        {
            _selectOnRelease = pressed;
            item.Focus();
            e.Handled = true;
        }

        // エクスプローラーと同じく、選択済みの項目をもう一度クリックすると
        // 名前の変更を始める。押した時点で選ばれていたかどうかで見分ける (#44)
        _pendingRenameRow = item is { Content: EntryRow row }
                            && item.IsSelected
                            && EntryList.SelectedItems.Count == 1
                            && !row.IsEditing
                            && onName
            ? row
            : null;
    }

    /// <summary>行の中で、名前の列の上を指しているか。</summary>
    /// <remarks>列は見出しをつかんで並べ替えられるので、名前の列が先頭とは限らない。</remarks>
    private bool IsInNameColumn(Point positionInRow)
    {
        if (EntryList.View is not GridView grid)
        {
            return false;
        }

        var left = 0.0;
        foreach (var column in grid.Columns)
        {
            if (ReferenceEquals(column, NameColumn))
            {
                return positionInRow.X >= left && positionInRow.X < left + column.ActualWidth;
            }

            left += column.ActualWidth;
        }

        return false;
    }

    private void EntryList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_selectOnRelease is { } released)
        {
            _selectOnRelease = null;
            EntryList.SelectedItem = released;
        }

        // 余白を動かさずにクリックしただけなら、選択を外す (#205、エクスプローラーと同じ)。
        // Ctrl や Shift を押していれば、選択を足す・広げるつもりなので外さない
        if (_pressedOnBlank && _marqueeCandidate && Keyboard.Modifiers == ModifierKeys.None)
        {
            EntryList.UnselectAll();
        }

        _pressedOnBlank = false;
        _marqueeCandidate = false;
        if (_marqueeActive)
        {
            EndMarquee();
            return;
        }

        // ドラッグに移った場合や、対象でない場合は何もしない
        if (_pendingRenameRow is null || !_dragCandidate || IsBusy)
        {
            _pendingRenameRow = null;
            return;
        }

        var row = _pendingRenameRow;

        _renameClickTimer ??= new DispatcherTimer(DispatcherPriority.Input);
        _renameClickTimer.Stop();

        // ダブルクリックの2回目が来るかもしれないので、その分だけ待つ。
        // 待たずに始めると、開くつもりのダブルクリックで入力欄が出てしまう
        _renameClickTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime() + 50);
        _renameClickTimer.Tick -= RenameClickTimer_Tick;
        _renameClickTimer.Tick += RenameClickTimer_Tick;
        _pendingRenameRow = row;
        _renameClickTimer.Start();
    }

    private void RenameClickTimer_Tick(object? sender, EventArgs e)
    {
        _renameClickTimer?.Stop();

        var row = _pendingRenameRow;
        _pendingRenameRow = null;

        // 待っている間に選択が変わっていたら始めない
        if (row is null || IsBusy
            || EntryList.SelectedItems.Count != 1
            || !ReferenceEquals(EntryList.SelectedItem, row))
        {
            return;
        }

        BeginEditing(row);
    }

    /// <summary>一覧の上で名前を書き換え始める。</summary>
    private void BeginEditing(EntryRow row)
    {
        _editingRow = row;
        row.EditName = row.Name;
        row.IsEditing = true;
    }

    /// <summary>待ち合わせ中の名前の変更を取りやめる。</summary>
    private void CancelPendingRename()
    {
        _renameClickTimer?.Stop();
        _pendingRenameRow = null;
    }

    /// <summary>ダブルクリックとみなされる間隔 (ミリ秒)。利用者の設定に従う。</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private void EntryList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_marqueeActive)
        {
            // 一覧が持つ「押したまま動かすと範囲を選ぶ」動きを止める。囲む四角と食い違う
            e.Handled = true;
            UpdateMarquee();
            return;
        }

        if (!(_dragCandidate || _marqueeCandidate) || _draggingOut || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        // 押しただけの微妙な揺れでドラッグを始めない。判定はWindowsの設定に合わせる
        var moved = e.GetPosition(null) - _dragOrigin;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (_marqueeCandidate)
        {
            e.Handled = true;
            BeginMarquee();
            return;
        }

        _dragCandidate = false;
        _selectOnRelease = null;
        DragOut(SelectedRowsForEdit(), EntryList);
    }

    // ------------------------------------------------------------------ 囲んで選ぶ (#205)

    /// <summary>
    /// 一覧の行が並ぶ枠 (見出しとスクロールバーを除いた所) と、それを動かすスクロールを探す。
    /// </summary>
    /// <remarks>
    /// 列見出しも中に自分のスクロールを持っているので、一覧の外側のスクロールが
    /// 部品として持つ枠を選ぶ。
    /// </remarks>
    private bool TryGetItemsViewport(out ScrollContentPresenter viewport, out ScrollViewer scroll)
    {
        viewport = null!;
        scroll = FindDescendant<ScrollViewer>(EntryList)!;
        if (scroll is null)
        {
            return false;
        }

        var outer = scroll;
        viewport = FindDescendant<ScrollContentPresenter>(scroll, p => ReferenceEquals(p.TemplatedParent, outer))!;
        return viewport is not null;
    }

    /// <summary>視覚ツリーを下って、条件に合う最初の部品を探す。</summary>
    private static T? FindDescendant<T>(DependencyObject parent, Func<T, bool>? match = null) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found && (match is null || match(found)))
            {
                return found;
            }

            if (FindDescendant(child, match) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    /// <summary>枠の中の位置を、一覧の中身の座標に直す。スクロールの分を足す。</summary>
    /// <remarks>一覧は 1 px 単位でスクロールする (ScrollUnit=Pixel) ので、ずれ幅も px で測れる。</remarks>
    private static Point ToContent(Point inViewport, ScrollViewer scroll)
        => new(inViewport.X + scroll.HorizontalOffset, inViewport.Y + scroll.VerticalOffset);

    private void BeginMarquee()
    {
        if (!TryGetItemsViewport(out var viewport, out var scroll))
        {
            return;
        }

        _marqueeCandidate = false;
        _marqueeActive = true;
        _marqueeBlock = MarqueeBlock.Empty;

        // Ctrl を押していれば今の選択に足す。押していなければ選び直す
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            _marqueeBase = EntryList.SelectedItems.OfType<EntryRow>().ToHashSet();
        }
        else
        {
            _marqueeBase = null;
            EntryList.UnselectAll();
        }

        // 一覧の外へ出ても動きを受け取る。
        // **つかむのは一覧そのものではなく、行が並ぶ枠。**行の上で押すと一覧が自分でマウスを
        // つかみ、つかんでいる間はマウスの下の行を 1 つだけ選び直し続ける。こちらの選択が
        // 上書きされるので、つかむ相手を替えて一覧から手放させる
        _marqueeCapture = viewport;
        viewport.CaptureMouse();
        viewport.LostMouseCapture += Viewport_MarqueeLostCapture;
        scroll.ScrollChanged += EntryScroll_MarqueeScrollChanged;

        _marqueeScrollTimer ??= new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _marqueeScrollTimer.Tick -= MarqueeScrollTimer_Tick;
        _marqueeScrollTimer.Tick += MarqueeScrollTimer_Tick;
        _marqueeScrollTimer.Start();

        Marquee.Visibility = Visibility.Visible;
        UpdateMarquee();
    }

    private void EndMarquee()
    {
        if (!_marqueeActive)
        {
            return;
        }

        // 先に印を下ろす。マウスを放すと LostMouseCapture が来て、ここへもう一度入る
        _marqueeActive = false;
        _marqueeBase = null;
        _marqueeScrollTimer?.Stop();
        if (TryGetItemsViewport(out _, out var scroll))
        {
            scroll.ScrollChanged -= EntryScroll_MarqueeScrollChanged;
        }

        Marquee.Visibility = Visibility.Collapsed;
        if (_marqueeCapture is { } captured)
        {
            _marqueeCapture = null;
            captured.LostMouseCapture -= Viewport_MarqueeLostCapture;
            if (captured.IsMouseCaptured)
            {
                captured.ReleaseMouseCapture();
            }
        }
    }

    /// <summary>ほかのウィンドウに移るなどしてマウスを取られたら、そこで終える。</summary>
    private void Viewport_MarqueeLostCapture(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(Mouse.Captured, _marqueeCapture))
        {
            EndMarquee();
        }
    }

    /// <summary>ホイールや自動スクロールで中身が動いたら、四角と選択を合わせ直す。</summary>
    private void EntryScroll_MarqueeScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateMarquee();

    /// <summary>
    /// 囲みながら一覧の上下 (と左右) の外へ出ていたら、その分だけスクロールする。
    /// 外へ離れるほど速くする。
    /// </summary>
    private void MarqueeScrollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_marqueeActive || !TryGetItemsViewport(out var viewport, out var scroll))
        {
            return;
        }

        var p = Mouse.GetPosition(viewport);
        var dx = Overshoot(p.X, viewport.ActualWidth);
        var dy = Overshoot(p.Y, viewport.ActualHeight);

        if (dy != 0)
        {
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + dy);
        }

        if (dx != 0)
        {
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + dx);
        }

        static double Overshoot(double at, double size)
        {
            var over = at < 0 ? at : at > size ? at - size : 0;
            return over == 0 ? 0 : Math.Sign(over) * Math.Max(Math.Abs(over) / 2, 6);
        }
    }

    /// <summary>今のマウスの位置まで四角を広げ、かかった行を選ぶ。</summary>
    private void UpdateMarquee()
    {
        if (!_marqueeActive || !TryGetItemsViewport(out var viewport, out var scroll))
        {
            return;
        }

        var now = ToContent(Mouse.GetPosition(viewport), scroll);
        var area = new Rect(_marqueeAnchor, now);

        SelectMarqueeRows(_shownView == EntryView.Details
            ? RowBlock(RowsWithin(area.Top, area.Bottom, viewport, scroll))
            : CellBlock(area, viewport));
        ShowMarquee(area, viewport, scroll);
    }

    /// <summary>詳細の形の行の範囲を、1 段に 1 個の四角として持つ。</summary>
    private static MarqueeBlock RowBlock((int First, int Last) rows)
        => new(rows.First, rows.Last, 0, 0, 1);

    /// <summary>
    /// 詳細以外の形 (#216) で、四角にかかる項目の段と枠を求める。
    /// 台 (EntryWrapPanel) は項目を番号から計算で並べているので、部品を調べずに位置から決まる。
    /// </summary>
    private MarqueeBlock CellBlock(Rect area, ScrollContentPresenter viewport)
    {
        if (FindDescendant<EntryWrapPanel>(viewport) is not { } panel)
        {
            return MarqueeBlock.Empty;
        }

        // 台が枠の端からずれて置かれていれば、その分を引いて台の中の座標にする
        var origin = panel.TranslatePoint(default, viewport);
        area.Offset(-origin.X, -origin.Y);

        var (firstLine, lastLine, firstSlot, lastSlot) = panel.CellsWithin(area);
        return new MarqueeBlock(firstLine, lastLine, firstSlot, lastSlot, panel.PerLine);
    }

    /// <summary>
    /// 縦の範囲にかかる行の位置を求める。空なら Last が First より小さい。
    /// </summary>
    /// <remarks>
    /// 一覧は見えている行だけ部品を作る (仮想化)。数万行を部品からは調べられないので、
    /// 見えている行の 1 つから行の高さと並びの起点を測り、位置から計算する。
    /// 行の高さは揃っている (名前の変更中も変わらない、#125)。
    /// </remarks>
    private (int First, int Last) RowsWithin(double top, double bottom, ScrollContentPresenter viewport, ScrollViewer scroll)
    {
        var count = EntryList.Items.Count;
        if (count == 0 || !TryMeasureRows(viewport, scroll, out var origin, out var pitch))
        {
            return (0, -1);
        }

        // 境目にちょうど触れただけの行は含めない
        var first = (int)Math.Max(0, Math.Floor((top - origin) / pitch));
        var last = (int)Math.Min(count - 1, Math.Ceiling((bottom - origin) / pitch) - 1);
        return (first, last);
    }

    /// <summary>行の並びの起点 (中身の座標) と、1 行の高さを、見えている行から測る。</summary>
    private bool TryMeasureRows(ScrollContentPresenter viewport, ScrollViewer scroll, out double origin, out double pitch)
    {
        origin = 0;
        pitch = 0;

        // 見えている行のうち、いちばん上と下の 2 つから測る。1 つしか無ければその高さを使う
        (int Index, double Top)? upper = null, lower = null;
        double height = 0;
        if (FindDescendant<VirtualizingPanel>(viewport, p => p.IsItemsHost) is not { } panel)
        {
            return false;
        }

        foreach (UIElement child in panel.Children)
        {
            if (child is not ListViewItem item || !item.IsVisible)
            {
                continue;
            }

            var index = EntryList.ItemContainerGenerator.IndexFromContainer(item);
            if (index < 0)
            {
                continue;
            }

            var top = item.TranslatePoint(default, viewport).Y + scroll.VerticalOffset;
            if (upper is null || index < upper.Value.Index)
            {
                upper = (index, top);
                height = item.ActualHeight;
            }

            if (lower is null || index > lower.Value.Index)
            {
                lower = (index, top);
            }
        }

        if (upper is not { } u || lower is not { } l)
        {
            return false;
        }

        pitch = l.Index > u.Index ? (l.Top - u.Top) / (l.Index - u.Index) : height;
        if (pitch <= 0)
        {
            return false;
        }

        origin = u.Top - u.Index * pitch;
        return true;
    }

    /// <summary>
    /// 囲んでいる項目を、前回からの差だけ選び直す。動かすたびに全部を選び直すと、
    /// 数万行を囲んだときに重くなる。
    /// </summary>
    private void SelectMarqueeRows(MarqueeBlock block)
    {
        if (block == _marqueeBlock)
        {
            return;
        }

        var items = EntryList.Items;
        var count = items.Count;
        var old = _marqueeBlock;
        _marqueeSelecting = true;
        try
        {
            // 外れた項目。Ctrl で始めたときに元から選んでいた項目は残す
            foreach (var i in old.Indexes(count))
            {
                if (!block.Contains(i) && items[i] is EntryRow row && _marqueeBase?.Contains(row) != true)
                {
                    EntryList.SelectedItems.Remove(row);
                }
            }

            // 新しくかかった項目
            foreach (var i in block.Indexes(count))
            {
                if (!old.Contains(i) && items[i] is EntryRow row && _marqueeBase?.Contains(row) != true)
                {
                    EntryList.SelectedItems.Add(row);
                }
            }
        }
        finally
        {
            _marqueeSelecting = false;
        }

        _marqueeBlock = block;
        UpdateSelectionInfo();
    }

    /// <summary>
    /// 囲んだ項目の範囲。段 (Line) と枠 (Slot) の四角 (#216)。
    /// </summary>
    /// <remarks>
    /// 段と枠は EntryWrapPanel と同じ呼び方。詳細の形は 1 段に 1 個 (<paramref name="PerLine"/> が 1) で、段が行になる。
    /// </remarks>
    private readonly record struct MarqueeBlock(int FirstLine, int LastLine, int FirstSlot, int LastSlot, int PerLine)
    {
        public static MarqueeBlock Empty => new(0, -1, 0, -1, 1);

        public bool Contains(int index)
        {
            var line = index / PerLine;
            var slot = index % PerLine;
            return line >= FirstLine && line <= LastLine && slot >= FirstSlot && slot <= LastSlot;
        }

        /// <summary>四角の中の項目の番号。項目の数を超えるもの (最後の段の空き) は含めない。</summary>
        public IEnumerable<int> Indexes(int count)
        {
            for (var line = FirstLine; line <= LastLine; line++)
            {
                for (var slot = FirstSlot; slot <= LastSlot; slot++)
                {
                    var index = line * PerLine + slot;
                    if (index >= count)
                    {
                        yield break;
                    }

                    yield return index;
                }
            }
        }
    }

    /// <summary>四角を描く。一覧の枠からはみ出す所は見せない。</summary>
    private void ShowMarquee(Rect area, ScrollContentPresenter viewport, ScrollViewer scroll)
    {
        var corner = viewport.TranslatePoint(default, MarqueeLayer);
        var frame = new Rect(corner, viewport.RenderSize);

        Canvas.SetLeft(Marquee, area.X - scroll.HorizontalOffset + corner.X);
        Canvas.SetTop(Marquee, area.Y - scroll.VerticalOffset + corner.Y);
        Marquee.Width = area.Width;
        Marquee.Height = area.Height;
        MarqueeLayer.Clip = new RectangleGeometry(frame);
    }

    private void FolderTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _treeDragFolder = null;
        _dragOrigin = e.GetPosition(null);

        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // 名前の入力欄の中は、文字を選ぶための操作。ドラッグにしない (#284)
        if (InRenameBox(source))
        {
            BeginSelectingInRenameBox(source);
            return;
        }

        // 開閉の三角を押しただけならドラッグにしない
        if (FindAncestor<ToggleButton>(source) is not null)
        {
            return;
        }

        _treeDragFolder = (FindAncestor<TreeViewItem>(source)?.DataContext) as ArchiveFolder;
    }

    private void FolderTree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_treeDragFolder is null || _draggingOut || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var moved = e.GetPosition(null) - _dragOrigin;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var folder = _treeDragFolder;
        _treeDragFolder = null;

        // ルートは書庫そのもの。フォルダとしては取り出せないので、直下の項目をまとめて渡す
        var rows = folder.Parent is null
            ? folder.Folders
                .Select(f => new EntryRow { Name = f.Name, Kind = EntryRowKind.Folder, Folder = f, Parent = folder })
                .Concat(folder.Files
                    .Select(f => new EntryRow { Name = f.Name, Kind = EntryRowKind.File, Entry = f, Parent = folder }))
                .ToList()
            : [new EntryRow { Name = folder.Name, Kind = EntryRowKind.Folder, Folder = folder, Parent = folder.Parent }];

        DragOut(rows, FolderTree);
    }

    /// <summary>視覚ツリーを遡って目的の型の親を探す。</summary>
    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// 選択した項目を公式の非同期ファイルドロップ方式でドラッグする (#17、#494)。
    /// </summary>
    /// <remarks>
    /// エクスプローラー (<c>IDataObjectAsyncCapability</c> 対応) ではドロップ確定後にバックグラウンドで展開するため、
    /// 件数・容量の上限なしで進捗表示・中止・ドロップ後のパスワード入力ができる。
    /// 非対応の受け側では、現行の上限 (3,000 個 / 1 GB、HDD では 512 MB) と未記憶パスワードの安全停止を保ち、
    /// 受け側の長時間フリーズとデッドロックを防ぐ。
    /// </remarks>
    private InternalMove? _activeInternalMove;

    private InternalMove? TryGetInternalMove(IDataObject data)
    {
        if (_activeInternalMove is not null && data.GetDataPresent(InternalMoveFormat))
        {
            return _activeInternalMove;
        }

        return data.GetData(InternalMoveFormat) as InternalMove;
    }

    private void DragOut(List<EntryRow> rows, UIElement dragSource)
    {
        if (Contents is null || IsBusy || _draggingOut || _windowClosing || rows.Count == 0)
        {
            return;
        }

        var names = CollectSourceNames(rows);
        if (names.Count == 0)
        {
            StatusMessage.Text = Strings.NothingToExtract;
            return;
        }

        var workspace = EnsureWorkspace();
        if (workspace is null)
        {
            return;
        }

        // BG スレッドから UI 側のフィールドへ直接触れないよう、開始時に必要情報をスナップショットする (#494)
        var contents = Contents;
        var rowsCopy = rows.ToList();
        var roots = rowsCopy
            .Select(static r => r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath)
            .ToList();
        var totalBytes = MeasureSelectedBytes(contents.Root, names);
        var byteLimit = DragOutByteLimit;
        var fileCount = CountFiles(rowsCopy);
        var archiveLabel = Path.GetFileNameWithoutExtension(contents.FilePath);
        _passwords.TryGetValue(contents.FilePath, out var knownPassword);

        var plannedDir = workspace.ReserveScratchDirectory(archiveLabel);
        var plannedPaths = rowsCopy
            .Select(static r => r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath)
            .Select(fullPath => DragDropPayload.PlanDropPath(plannedDir, fullPath))
            .OfType<string>()
            .ToArray();

        var session = new DragSession();
        var completionLock = new Lock();
        string? materializedDirectory = null;
        ExtractResult? materializedExtract = null;
        var materializedPathCount = 0;
        var materializeEntered = 0;

        void ReleasePendingSession()
            => Interlocked.CompareExchange(ref _pendingAsyncSession, null, session);

        bool RunOnUiSync(Action action)
        {
            if (_windowClosing || _windowClosed)
            {
                return false;
            }

            try
            {
                if (Dispatcher.CheckAccess())
                {
                    if (_windowClosing || _windowClosed)
                    {
                        return false;
                    }

                    action();
                    return true;
                }

                var ran = false;
                Dispatcher.Invoke(() =>
                {
                    if (_windowClosing || _windowClosed)
                    {
                        return;
                    }

                    action();
                    ran = true;
                });
                return ran;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException or InvalidOperationException)
            {
                return false;
            }
        }

        void RunOnUiAsync(Action action)
        {
            if (_windowClosing || _windowClosed)
            {
                return;
            }

            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_windowClosing || _windowClosed)
                    {
                        return;
                    }

                    action();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        static string? AllocateFreshDirectory(TempWorkspace targetWorkspace, string preferred, string label)
        {
            if (TempWorkspace.TryCreateFreshDirectory(preferred))
            {
                return preferred;
            }

            for (var attempt = 0; attempt < 20; attempt++)
            {
                var candidate = targetWorkspace.ReserveScratchDirectory(label);
                if (TempWorkspace.TryCreateFreshDirectory(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        AsyncDragMaterializeResult Materialize(AsyncDragMaterializeContext ctx)
        {
            Interlocked.Exchange(ref materializeEntered, 1);
            if (_windowClosing || _windowClosed)
            {
                ReleasePendingSession();
                return new AsyncDragMaterializeResult(false, []);
            }

            var isAsyncTarget = ctx.InAsyncOperation;
            string? dragPassword = null;
            var passwordOk = false;

            if (isAsyncTarget)
            {
                var marked = RunOnUiSync(() =>
                {
                    _materializingDrag = true;
                    passwordOk = TryGetPassword(out dragPassword, names);
                });

                if (!marked || !passwordOk)
                {
                    _materializingDrag = false;
                    ReleasePendingSession();
                    RunOnUiAsync(() =>
                    {
                        if (!IsBusy && ReferenceEquals(Contents, contents))
                        {
                            StatusMessage.Text = Strings.DragCancelled;
                        }

                        if (_closeWhenIdle && _cancellation is null && !_pendingInternalMove)
                        {
                            Close();
                        }
                    });
                    return new AsyncDragMaterializeResult(false, []);
                }
            }
            else
            {
                // 非対応受け側（同期ドロップ）: 上限チェックと未記憶パスワードの安全停止 (#494)
                if (names.Count > DragOutFileLimit || totalBytes > byteLimit)
                {
                    RunOnUiAsync(() =>
                    {
                        if (_closeWhenIdle)
                        {
                            return;
                        }

                        MessageBox.Show(
                            this,
                            Strings.DragTooLarge(
                                DragOutFileLimit, byteLimit / 1024 / 1024,
                                names.Count, totalBytes / 1024 / 1024),
                            AppName, MessageBoxButton.OK, MessageBoxImage.Information);
                    });
                    return new AsyncDragMaterializeResult(false, []);
                }

                var needsPassword = contents.RequiresPassword && ArchivePasswords.Supports(contents.Format);
                if (!needsPassword)
                {
                    passwordOk = true;
                }
                else if (knownPassword is not null)
                {
                    var check = ArchivePasswords.Check(contents.FilePath, contents.Format, knownPassword, contents.Names, names);
                    switch (check.Outcome)
                    {
                        case PasswordCheck.Correct or PasswordCheck.Unverified:
                            dragPassword = knownPassword;
                            passwordOk = true;
                            break;
                        case PasswordCheck.Unreadable:
                            RunOnUiAsync(() =>
                            {
                                if (!_closeWhenIdle)
                                {
                                    ShowPasswordUnreadable(check.Reason);
                                }
                            });
                            return new AsyncDragMaterializeResult(false, []);
                        default:
                            RunOnUiAsync(() =>
                            {
                                _passwords.Remove(contents.FilePath);
                                if (!_closeWhenIdle && ReferenceEquals(Contents, contents) && !IsBusy)
                                {
                                    StatusMessage.Text = TryGetPassword(out _, names)
                                        ? Strings.DragPasswordConfirmed
                                        : Strings.DragCancelled;
                                }
                            });
                            return new AsyncDragMaterializeResult(false, []);
                    }
                }
                else
                {
                    RunOnUiAsync(() =>
                    {
                        if (!_closeWhenIdle && ReferenceEquals(Contents, contents) && !IsBusy)
                        {
                            StatusMessage.Text = TryGetPassword(out _, names)
                                ? Strings.DragPasswordConfirmed
                                : Strings.DragCancelled;
                        }
                    });
                    return new AsyncDragMaterializeResult(false, []);
                }

                _materializingDrag = true;
            }

            var actualDirectory = AllocateFreshDirectory(workspace, plannedDir, archiveLabel);
            if (actualDirectory is null)
            {
                _materializingDrag = false;
                ReleasePendingSession();
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        if (_cancellation is null && !_pendingInternalMove)
                        {
                            Close();
                        }

                        return;
                    }

                    ShowIdleStatus();
                    MessageBox.Show(
                        this,
                        Strings.DragExtractFailed(Strings.TempUnavailable),
                        AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            if (isAsyncTarget)
            {
                workspace.BeginTransfer(actualDirectory);
            }

            void CleanupActualDirectory()
            {
                if (isAsyncTarget)
                {
                    workspace.EndTransfer(actualDirectory);
                }

                TempWorkspace.TryDeleteTree(actualDirectory);
            }

            using var cancellation = new CancellationTokenSource();
            var busyStarted = false;
            var closeRequestedDuringWork = false;

            if (isAsyncTarget)
            {
                busyStarted = RunOnUiSync(() =>
                {
                    _cancellation = cancellation;
                    _abandonable = cancellation;
                    SetBusy(true);
                    StatusMessage.Text = Strings.ExtractingCount(fileCount);
                });

                if (!busyStarted)
                {
                    _materializingDrag = false;
                    ReleasePendingSession();
                    CleanupActualDirectory();
                    return new AsyncDragMaterializeResult(false, []);
                }
            }

            var progress = isAsyncTarget
                ? new CallbackProgress<ExtractProgress>(p => RunOnUiAsync(() => ProgressIndicator.Value = p.Percent))
                : null;

            ExtractResult? extracted = null;
            Exception? extractError = null;
            var exceededSyncLimit = false;

            try
            {
                if (isAsyncTarget)
                {
                    var zone = ReadArchiveZoneAsync(contents.FilePath, contents.Format, cancellation.Token)
                        .GetAwaiter().GetResult();
                    extracted = ArchiveExtractor.Extract(
                        contents.FilePath, contents.Format, contents.Names, names, actualDirectory,
                        overwrite: false, progress: progress, cancellationToken: cancellation.Token,
                        zoneIdentifier: zone, password: dragPassword,
                        links: new LinkOptions
                        {
                            Roots = roots,
                            JunctionsNotAllowed = true,
                        });
                }
                else
                {
                    // 非対応受け側ではヘッダーサイズ偽装も含めて実展開量の上限を厳密に監視する (#494)
                    using var budget = CancellableCopy.LimitOutput(byteLimit);
                    var zone = MarkOfTheWeb.TryReadArchive(contents.FilePath, contents.Format);
                    extracted = ArchiveExtractor.Extract(
                        contents.FilePath, contents.Format, contents.Names, names, actualDirectory,
                        overwrite: false, progress: null, cancellationToken: cancellation.Token,
                        zoneIdentifier: zone, password: dragPassword,
                        links: new LinkOptions
                        {
                            Roots = roots,
                            JunctionsNotAllowed = true,
                        });
                    exceededSyncLimit = budget.Exceeded;
                }
            }
            catch (OperationCanceledException)
            {
                extracted = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or NotSupportedException
                                       or PathTooLongException)
            {
                extractError = ex;
            }
            finally
            {
                _materializingDrag = false;
                if (isAsyncTarget)
                {
                    ReleasePendingSession();
                    RunOnUiSync(() =>
                    {
                        _cancellation = null;
                        _abandonable = null;
                        SetBusy(false);
                        closeRequestedDuringWork = _closeWhenIdle;
                    });
                }
                else
                {
                    closeRequestedDuringWork = _closeWhenIdle || _windowClosing;
                }
            }

            if (closeRequestedDuringWork)
            {
                CleanupActualDirectory();
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle && _cancellation is null && !_materializingDrag && !_pendingInternalMove)
                    {
                        Close();
                    }
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            if (exceededSyncLimit)
            {
                CleanupActualDirectory();
                var reportedMb = Math.Max(totalBytes, byteLimit + 1024L * 1024L) / 1024 / 1024;
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        return;
                    }

                    MessageBox.Show(
                        this,
                        Strings.DragTooLarge(
                            DragOutFileLimit, byteLimit / 1024 / 1024,
                            names.Count, reportedMb),
                        AppName, MessageBoxButton.OK, MessageBoxImage.Information);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            if (extractError is not null)
            {
                CleanupActualDirectory();
                var reason = Strings.Reason(extractError);
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        return;
                    }

                    ShowIdleStatus();
                    MessageBox.Show(
                        this,
                        Strings.DragExtractFailed(reason),
                        AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            // パスワードが違う項目があれば、中止された場合も含めて次の操作で尋ね直す (#438、#445)
            if (extracted is { PasswordMismatch: true })
            {
                RunOnUiAsync(() => ForgetPasswordIf(true, contents.FilePath));
            }

            if (extracted is null || extracted.Cancelled)
            {
                CleanupActualDirectory();
                RunOnUiAsync(() =>
                {
                    if (!IsBusy && ReferenceEquals(Contents, contents))
                    {
                        StatusMessage.Text = Strings.DragCancelled;
                    }
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            // 毎回新しい空の一時フォルダーなので、SkippedItems / NotReplaced は書庫内の同名衝突 (#427、#435)
            var collided = CollidedItems(extracted, withSkipped: true);
            if (collided.Count > 0)
            {
                CleanupActualDirectory();
                var preview = string.Join(Environment.NewLine, collided.Take(5).Select(static n => "  " + n));
                var more = collided.Count > 5 ? Strings.More(collided.Count - 5) : string.Empty;
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        return;
                    }

                    if (!IsBusy && ReferenceEquals(Contents, contents))
                    {
                        StatusMessage.Text = Strings.DragCannotStart;
                    }

                    MessageBox.Show(
                        this,
                        Strings.DragSameTarget(preview, more),
                        AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            if (extracted.Rejected.Count > 0 || extracted.FailedExceptLinks().Count > 0)
            {
                CleanupActualDirectory();
                var notExtracted = DescribeNotExtracted(extracted, extracted.FailedExceptLinks());
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        return;
                    }

                    if (!IsBusy && ReferenceEquals(Contents, contents))
                    {
                        StatusMessage.Text = Strings.DragCannotStart;
                    }

                    MessageBox.Show(
                        this,
                        Strings.DragNotExtracted(notExtracted),
                        AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            var paths = rowsCopy
                .Select(r => (
                    IsFolder: r.Entry is null && r.Folder is not null,
                    Path: DragDropPayload.PlanDropPath(actualDirectory, r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath)))
                .Where(static p => p.Path is not null && EntrySelection.DragPathReady(p.Path, p.IsFolder))
                .Select(static p => p.Path!)
                .ToArray();

            if (paths.Length == 0)
            {
                CleanupActualDirectory();
                RunOnUiAsync(() =>
                {
                    if (_closeWhenIdle)
                    {
                        return;
                    }

                    if (!IsBusy && ReferenceEquals(Contents, contents))
                    {
                        StatusMessage.Text = Strings.DragCannotStart;
                    }

                    ShowDragLinksNotice(extracted, arrived: false);
                });
                return new AsyncDragMaterializeResult(false, []);
            }

            lock (completionLock)
            {
                materializedDirectory = actualDirectory;
                materializedExtract = extracted;
                materializedPathCount = paths.Length;
            }

            return new AsyncDragMaterializeResult(true, paths);
        }

        void OnStartOperation()
        {
            if (!_windowClosing && !_windowClosed)
            {
                Volatile.Write(ref _pendingAsyncSession, session);

                // StartOperation のあと GetData が来ないまま放置された場合は 10 秒で抑止を自動解除する (#494)
                _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref materializeEntered) == 0)
                    {
                        ReleasePendingSession();
                    }
                }, TaskScheduler.Default);
            }
        }

        void OnEndOperation(int hResult, uint dwEffects)
        {
            ReleasePendingSession();

            string? dirToCleanup;
            ExtractResult? completedExtract;
            int completedCount;
            lock (completionLock)
            {
                dirToCleanup = materializedDirectory;
                completedExtract = materializedExtract;
                completedCount = materializedPathCount;
                materializedDirectory = null;
            }

            if (dirToCleanup is not null)
            {
                workspace.EndTransfer(dirToCleanup);
                _ = Task.Run(() => TempWorkspace.TryDeleteTree(dirToCleanup));
            }

            RunOnUiAsync(() =>
            {
                if (session.DroppedInside)
                {
                    return;
                }

                if (completedExtract is not null && completedCount > 0)
                {
                    var succeeded = hResult >= 0 && dwEffects != AsyncDragOut.DROPEFFECT_NONE;
                    if (!IsBusy && ReferenceEquals(Contents, contents))
                    {
                        StatusMessage.Text = succeeded
                            ? Strings.DragExtracted(completedCount)
                            : Strings.DragCancelled;
                    }

                    if (succeeded && !IsBusy)
                    {
                        ShowDragArrivedNotices(completedExtract);
                    }
                }
            });
        }

        var dataObject = new AsyncFileDropDataObject(
            plannedPaths,
            internalMovePayload: [1],
            Materialize,
            OnStartOperation,
            OnEndOperation);

        _activeDragSession = session;
        _activeInternalMove = new InternalMove(contents.FilePath, rowsCopy
            .Select(r => new MoveItem(
                r.Folder is not null ? r.Folder.FullPath : r.Entry!.FullPath,
                r.Name,
                r.Folder is not null))
            .ToList());

        _draggingOut = true;
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            _ = AsyncDragOut.Start(
                hwnd,
                dataObject,
                AsyncDragOut.DROPEFFECT_COPY | AsyncDragOut.DROPEFFECT_MOVE,
                out var effect);

            if (dataObject.InAsyncOperation)
            {
                if (!dataObject.DropCommitted)
                {
                    ReleasePendingSession();
                }

                return;
            }

            ReleasePendingSession();

            if (!session.DroppedInside)
            {
                string? syncDir;
                ExtractResult? syncExtract;
                int syncCount;
                lock (completionLock)
                {
                    syncDir = materializedDirectory;
                    syncExtract = materializedExtract;
                    syncCount = materializedPathCount;
                }

                if (!dataObject.WasMaterialized)
                {
                    StatusMessage.Text = Strings.DragCancelled;
                }
                else if (syncExtract is not null && syncCount > 0)
                {
                    if (effect == AsyncDragOut.DROPEFFECT_NONE)
                    {
                        if (syncDir is not null)
                        {
                            _ = Task.Run(() => TempWorkspace.TryDeleteTree(syncDir));
                        }

                        StatusMessage.Text = Strings.DragCancelled;
                    }
                    else
                    {
                        StatusMessage.Text = Strings.DragExtracted(syncCount);
                        ShowDragArrivedNotices(syncExtract);
                    }
                }
            }
        }
        catch (COMException)
        {
            ReleasePendingSession();
            StatusMessage.Text = Strings.DragFailed;
        }
        finally
        {
            _draggingOut = false;
            _activeInternalMove = null;
            _activeDragSession = null;
            _ = dragSource;
        }
    }

    /// <summary>選択した項目の展開後サイズ合計 (バイト)。フォルダーは含めずファイルだけで量る (#401)。</summary>
    private static long MeasureSelectedBytes(ArchiveFolder root, EntrySelection names)
    {
        long totalBytes = 0;
        void Measure(ArchiveFolder folder)
        {
            foreach (var file in folder.Files)
            {
                if (names.Files.Contains(file.SourceName))
                {
                    totalBytes += file.Length;
                }
            }

            foreach (var child in folder.Folders)
            {
                Measure(child);
            }
        }

        Measure(root);
        return totalBytes;
    }

    /// <summary>
    /// ドラッグで落とされたあとに知らせる。リンクのこと (#367) と、MotW を保存できなかったこと (#523)。
    /// </summary>
    /// <remarks>
    /// MotW は、ほかの取り出しと同じく、取り出しは止めずに落とされたあとで 1 回だけ知らせる。
    /// 一時フォルダーのファイルに付かなければ、落とした先にも付かない。
    /// </remarks>
    private void ShowDragArrivedNotices(ExtractResult extracted)
    {
        ShowDragLinksNotice(extracted, arrived: true);

        if (extracted.MarkLost)
        {
            MessageBox.Show(
                this,
                Strings.DragMarkNotSaved,
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// ドラッグで書庫の外へ出したあとに、リンクについて知らせる (#367)。取り出さなかったリンクと、
    /// 落とした先でリンクではなくなっているかもしれないリンクの名前を挙げ、「展開」を案内する。
    /// </summary>
    /// <remarks>
    /// ドラッグを始める前には出さない。ドラッグはボタンを押したまま動かしている間に始まるので、
    /// その前にウィンドウを出すとドラッグが途切れる。エクスプローラーが返すコピーか移動かは、
    /// 別のドライブへの移動やエクスプローラー以外へ落としたときに当てにならないので、どちらでも知らせる。
    /// </remarks>
    /// <param name="arrived">落とされたか。落とされていなければ、取り出さなかったものだけを挙げる。</param>
    private void ShowDragLinksNotice(ExtractResult extracted, bool arrived)
    {
        var notTaken = extracted.LinkFailures.Select(static f => (ArchiveTreeBuilder.Trim(f.Name), f.Reason)).ToList();
        var created = arrived ? extracted.CreatedLinks.Select(ArchiveTreeBuilder.Trim).ToList() : [];
        if (notTaken.Count == 0 && created.Count == 0)
        {
            return;
        }

        static string List(IReadOnlyList<string> lines)
            => string.Join(Environment.NewLine, lines.Take(5).Select(static l => "  " + l))
               + (lines.Count > 5 ? Environment.NewLine + Strings.More(lines.Count - 5) : string.Empty);

        MessageBox.Show(
            this,
            Strings.DragLinksNotice(
                notTaken.Count == 0 ? string.Empty : List(notTaken.Select(static f => $"{f.Item1}: {f.Reason}").ToList()),
                created.Count == 0 ? string.Empty : List(created)),
            AppName, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ 書庫内の移動 (#43)

    /// <summary>
    /// ドラッグに載せる、書庫の中での移動の情報。
    /// Explorer はこの形式を知らないため、外へ落とした場合は無視される。
    /// </summary>
    private const string InternalMoveFormat = "Expzip.InternalMove";

    private sealed record MoveItem(string Path, string Name, bool IsFolder);

    private sealed record InternalMove(string ArchivePath, IReadOnlyList<MoveItem> Items);

    /// <summary>掴んだ項目を書庫内の別のフォルダへ移す。</summary>
    private async Task MoveInArchiveAsync(InternalMove move, ArchiveFolder target)
    {
        try
        {
            // COM の Drop 呼び出しと DoDragDrop を完了させてからパスワード入力や警告を出す (#446、#494)
            await Dispatcher.Yield();

            if (_closeWhenIdle || _windowClosing || !ContentsEditable || _cancellation is not null
                || Contents is null
                || !string.Equals(Contents.FilePath, move.ArchivePath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!TryGetPassword(out var password))
            {
                return;
            }

            // 移した先に同じ名前があると、どちらかが失われる。先に断る
            var conflicts = move.Items
                .Where(item => target.Folders.Any(
                           f => string.Equals(f.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                       || target.Files.Any(
                           f => string.Equals(f.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(static item => item.Name)
                .ToList();

            if (conflicts.Count > 0)
            {
                MessageBox.Show(
                    this,
                    Strings.MoveConflict(string.Join(
                        Environment.NewLine, conflicts.Take(5).Select(static c => "  " + c))),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var changes = move.Items
                .Select(item => new PathChange(
                    item.Path,
                    target.FullPath.Length == 0 ? item.Name : target.FullPath + "/" + item.Name,
                    item.IsFolder))
                .ToList();

            var archivePath = Contents.FilePath;

            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            SetBusy(true);

            var progress = new Progress<int>(done =>
            {
                StatusMessage.Text = Strings.Moving(done);
            });

            RenameResult? result = null;
            var undo = await BeginUndoAsync(archivePath, UndoKind.Move);
            try
            {
                result = await Task.Run(() => password is null
                    ? ZipArchiveWriter.Move(archivePath, changes, progress, cancellation.Token)
                    : ZipEncryptedWriter.Move(
                        archivePath, changes, password, progress, cancellation.Token));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or NotSupportedException or NotImplementedException)
            {
                ForgetPasswordAfterRewrite(ex, archivePath);
                ShowIdleStatus();
                MessageBox.Show(
                    this,
                    Strings.MoveFailed(Strings.Reason(ex)),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _undoHistory.Complete(undo);
                _cancellation = null;
                SetBusy(false);
            }

            if (_closeWhenIdle || result is null)
            {
                return;
            }

            if (result.Cancelled)
            {
                StatusMessage.Text = Strings.MoveCancelled;
                return;
            }

            // 書庫が変わったので開き直す。移動先を見せたほうが結果が分かりやすい
            _pendingInternalMove = false;
            await OpenArchiveAsync(archivePath, target.FullPath);

            // うっかり落としたときに、戻せることに気付けるようにする (#260)
            StatusMessage.Text = Strings.WithUndoHint(Strings.MoveDone(move.Items.Count));
        }
        finally
        {
            _pendingInternalMove = false;
            if (_closeWhenIdle && _cancellation is null && !_materializingDrag)
            {
                Close();
            }
        }
    }

    // ------------------------------------------------------------------ 展開

    // ------------------------------------------------------------------ 既定のアプリで開く (#12)

    private async void OpenMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (EntryList.SelectedItem is EntryRow row)
        {
            await ActivateAsync(row);
        }
    }

    /// <summary>
    /// リンクの指す先の項目を、書庫の中でたどる (#367)。ファイルならそれを返す。フォルダーなら一覧でそこへ移り、
    /// 開けなければ理由を出して、どちらも <see langword="null"/> を返す。
    /// </summary>
    private async Task<ArchiveEntry?> ResolveLinkAsync(ArchiveEntry link)
    {
        if (Contents is not { } contents)
        {
            return null;
        }

        // パスワード付きの ZIP、7z、RAR (#365) では、指す先も暗号化された中身にある
        string? password = null;
        if (contents.RequiresPassword && ArchivePasswords.Supports(contents.Format) && !TryGetPassword(out password, new EntrySelection([link.SourceName])))
        {
            return null;
        }

        // まとめて圧縮した 7z では、指す先を読むのに時間がかかることがある。作業中にして、中止を効かせる。
        // その間にほかの操作やタブの切り替えで、別の書庫の同じ名前の項目を開かないようにする
        LinkResolution? resolution;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        try
        {
            resolution = await Task.Run(() => ArchiveLinkResolver.Resolve(contents, link, password, cancellation.Token));
        }
        catch (OperationCanceledException)
        {
            StatusMessage.Text = Strings.ExtractOneCancelled;
            return null;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);
        }

        // 指す先を読めなかったのは、パスワードが違うためかもしれない。次に開くときに尋ね直す (#438)
        ForgetPasswordIf(password is not null && link.IsEncrypted && resolution?.Reason == Strings.LinkOpenUnreadable, contents.FilePath);

        // たどっている間に別のタブへ移っていたら開かない
        if (!ReferenceEquals(Contents, contents))
        {
            return null;
        }

        if (resolution?.Folder is { } folder)
        {
            Navigate(folder);
            return null;
        }

        if (resolution?.File is { } file)
        {
            return file;
        }

        MessageBox.Show(
            this,
            Strings.CannotOpenLink(link.Name, resolution?.Reason ?? Strings.LinkOpenUnreadable),
            AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    /// <summary>選んだファイルを、実行せずに Expzip 自身の新しいタブで開く (#206)。</summary>
    private async void OpenInTabMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (EntryList.SelectedItem is EntryRow { Entry: { } entry })
        {
            await OpenWithDefaultAppAsync(entry, inNewTab: true);
        }
    }

    /// <summary>
    /// 書庫内のファイルを一時フォルダへ取り出し、既定のアプリで開く (#12)。
    /// 取り出したファイルはアプリ終了時に消える。
    /// </summary>
    /// <remarks>
    /// 開いた先で保存されたら、書庫へ反映するか尋ねる (#16)。以前は「開く」と
    /// 「編集」を分けていたが、どちらも既定のアプリに渡すだけで見た目が同じで、
    /// 違いが伝わらなかった。開く手段は一つにする (#52)。
    /// </remarks>
    /// <param name="entry">開く項目。</param>
    /// <param name="inNewTab">
    /// 外のアプリに渡さず、ネスト書庫と同じく自分のタブで開くかどうか (#206)。
    /// <c>.exe</c> の中身を、実行せずに見るための道。
    /// </param>
    /// <summary>開こうとしている項目が展開先の外やリンクの下にないか確かめ、安全な相対パスを返す (#402)。</summary>
    private bool TryGetOpenRelativePath(ArchiveEntry entry, LinkAncestors linkAncestors, out string relative)
    {
        // 取り出し先は書庫内のパスから決める。展開と同じ判定を使い、
        // 置き場の外を指すエントリは開かない (Zip Slip 対策)。
        if (ArchivePath.ToSafeRelativePath(entry.SourceName) is not { } safe)
        {
            MessageBox.Show(
                this,
                Strings.CannotOpenOutsidePath(entry.SourceName),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            relative = string.Empty;
            return false;
        }

        if (linkAncestors.IsUnderLink(safe))
        {
            MessageBox.Show(
                this,
                Strings.CannotOpenUnderLink(entry.SourceName),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            relative = string.Empty;
            return false;
        }

        relative = safe;
        return true;
    }

    private async Task OpenWithDefaultAppAsync(ArchiveEntry entry, bool inNewTab = false)
    {
        if (Contents is null || IsBusy)
        {
            return;
        }

        var linkAncestors = LinkAncestors.FromSequence(Contents.Sequence);

        // 展開先の外を指す項目やリンクの下にある項目は、リンクをたどる前にも断る (#402)。
        // 順序は展開と同じく、まず展開先の外 (Zip Slip)、次にリンクの下の順にする
        if (!TryGetOpenRelativePath(entry, linkAncestors, out var relative))
        {
            return;
        }

        // リンクなら、指す先の項目を開く (#367)。この先の確認 (実行できるファイルか)、タブで開くか、取り出す場所、
        // 編集の反映は、すべて指す先の項目で決める。リンクの名前で決めると、確かめないまま実行できるファイルを開いてしまう
        if (Contents.Links.ContainsKey(entry.SourceName))
        {
            if (await ResolveLinkAsync(entry) is not { } resolved)
            {
                return;
            }

            entry = resolved;

            // リンクの指す先が展開先の外や別リンクの下にある場合も開かない (#402)
            if (!TryGetOpenRelativePath(entry, linkAncestors, out relative))
            {
                return;
            }
        }

        // 中身が書庫なら、外のアプリには渡さず自分で開く (#30)。
        // MSI (#182) のように実行されうる種類でも、自分で開くものは実行しないので確かめない。
        // 確かめると「実行する」ように読めて、開くのをためらわせる
        var nested = inNewTab || ArchiveFormats.FromPath(entry.Name) != ArchiveFormat.Unknown;

        if (!nested && RiskyFileTypes.IsExecutable(entry.Name) && !ConfirmExecutable(entry.Name))
        {
            return;
        }

        var workspace = EnsureWorkspace();
        if (workspace is null)
        {
            return;
        }

        // 取り出しの前に控える。取り出しの間に選んでいるタブが変わっても、
        // 繋がりの相手を取り違えないようにするため (#30)
        var parentPath = Contents.FilePath;

        string directory;
        string target;
        try
        {
            directory = workspace.DirectoryFor(parentPath);
            target = Path.GetFullPath(Path.Combine(directory, relative));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or PathTooLongException
                                   or NotSupportedException)
        {
            ReportTempFailure(ex);
            return;
        }

        // 既に開いているファイルをもう一度開こうとした場合は、取り出し直さずにそのまま渡す。
        // 上書きしてしまうと、まだ書庫に反映していない編集内容が消える (#16)。
        // タブで開くときは、外のアプリにはもう渡さない。取り出し直しもしない
        var editing = FindEdit(target);
        if (editing is not null && !inNewTab)
        {
            LaunchDefaultApp(target);
            return;
        }

        // 書庫なら、既に開いているときはそのタブへ移る。取り出し直すと、そのタブが見ている
        // 書庫を下から差し替えることになる
        if (nested && TrySwitchToOpenArchive(target))
        {
            return;
        }

        // 同じファイルを開き直したときは取り出し直さない。開いたままのアプリに
        // 掴まれていると上書きできないうえ、大きなファイルでは待ち時間も無駄になる。
        var reusable = editing is not null || TryGetLength(target) == entry.Length;

        if (!reusable && !await ExtractForViewingAsync(entry, directory, target, mayRun: !nested))
        {
            return;
        }

        // 取り出しを省いたとき (前に開いた、ドラッグで同じ場所に取り出したなど) も、開くたびに決める (#438)
        if (reusable && !MarkOtherPassword(entry, target))
        {
            return;
        }

        if (nested)
        {
            await OpenNestedAsync(entry, target, parentPath);
            return;
        }

        LaunchDefaultApp(target, StartEditing(entry, target, directory));
    }

    /// <summary>
    /// 実行されうるファイルを開く前の確認。
    /// </summary>
    /// <remarks>
    /// 「はい / いいえ」ではなく「OK / キャンセル」にしている。前者では Esc も
    /// タイトルバーの×も効かず、必ずボタンを押させることになる。危ないほうを
    /// デフォルトにしない確認では、何もせず閉じられることのほうが大事なため。
    /// </remarks>
    private bool ConfirmExecutable(string fileName)
        => MessageBox.Show(
            this,
            Strings.ConfirmExecutable(fileName, RiskyFileTypes.KindOf(fileName)),
            AppName,
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;

    /// <summary>一時ファイルの置き場を用意する。用意できなければ <see langword="null"/>。</summary>
    private TempWorkspace? EnsureWorkspace()
    {
        if (_temp is not null)
        {
            return _temp;
        }

        try
        {
            _temp = TempWorkspace.Create();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportTempFailure(ex);
        }

        return _temp;
    }

    /// <summary>
    /// 一時フォルダを使えなかったことを知らせる。
    /// ダイアログは一度だけにする。開くたびに同じ知らせが出ても操作の邪魔にしかならない。
    /// </summary>
    private void ReportTempFailure(Exception ex)
    {
        StatusMessage.Text = Strings.TempUnavailable;

        if (_tempUnavailableReported)
        {
            return;
        }

        _tempUnavailableReported = true;
        var detail = Strings.TempUnavailableDetail(TempWorkspace.Root, Strings.Reason(ex));
        Dispatcher.BeginInvoke(() =>
        {
            if (_windowClosing || _windowClosed)
            {
                return;
            }

            MessageBox.Show(
                this,
                detail,
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    /// <summary>ファイルの大きさ。無い場合や読めない場合は -1。</summary>
    private static long TryGetLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    /// <summary>
    /// 書庫全体で確かめると合わないパスワードの項目なら、その一時ファイルの編集を見張らない (#438)。
    /// 書き戻しは書庫全体を 1 つのパスワードで作り直すので、この項目のパスワードが黙って変わるため。
    /// 取り出しを省いて開くときに使う。項目に合うパスワードを用意して決める。
    /// </summary>
    /// <returns>パスワードを尋ねて取り消された場合は false。開かない。</returns>
    private bool MarkOtherPassword(ArchiveEntry entry, string target)
    {
        if (Contents is not { RequiresPassword: true } contents || !ArchivePasswords.Supports(contents.Format) || !entry.IsEncrypted)
        {
            _otherPasswordTemps.Remove(target);
            return true;
        }

        if (!TryGetPassword(out var password, new EntrySelection([entry.SourceName])))
        {
            return false;
        }

        MarkOtherPassword(target, contents.FilePath, contents.Format, password, contents.Names);
        return true;
    }

    /// <summary>取り出しに使ったパスワードを書庫全体で確かめ、合わなければ見張らない一時ファイルとして覚える (#438)。</summary>
    /// <remarks>
    /// 書き戻せるのは ZIP だけなので、ZIP のほかは確かめない。7z と RAR (#365) は読み取りのみで、書き戻しでパスワードが変わることは無い。
    /// </remarks>
    private void MarkOtherPassword(string target, string archivePath, ArchiveFormat format, string? password, NameReading reading)
    {
        // 確かめられないとき (書庫を読めない、確かめられる項目が無い) は、見張る側に倒さない
        if (password is not null && ArchiveFormats.IsZipBased(format)
            && ZipEncryption.CheckPassword(archivePath, password, reading, null).Outcome != PasswordCheck.Correct)
        {
            _otherPasswordTemps.Add(target);
        }
        else
        {
            _otherPasswordTemps.Remove(target);
        }
    }

    /// <summary>1ファイルだけを一時フォルダへ取り出す。</summary>
    /// <returns>取り出せて、開いてよい状態になった場合は true。</returns>
    private async Task<bool> ExtractForViewingAsync(ArchiveEntry entry, string directory, string target, bool mayRun = false)
    {
        var archivePath = Contents!.FilePath;
        var format = Contents.Format;
        var reading = Contents.Names;

        if (!TryGetPassword(out var password, new EntrySelection([entry.SourceName])))
        {
            return false;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _abandonable = cancellation;
        SetBusy(true);

        var progress = new Progress<ExtractProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.ExtractingOne(entry.Name);
        });

        try
        {
            // 書庫に付いている MotW は、取り出したファイルにも引き継ぐ (#12)。分割ファイルや隣のファイルも読むので、画面とは別に読む (#390)
            var zone = await ReadArchiveZoneAsync(archivePath, format, cancellation.Token);

            var result = await Task.Run(() =>
            {
                // 何かの拍子に読み取り専用のまま残っていると上書きできない
                TempWorkspace.ClearReadOnly(target);

                return ArchiveExtractor.Extract(
                    archivePath, format, reading,
                    new EntrySelection([entry.SourceName]),
                    directory, overwrite: true, progress: progress,
                    cancellationToken: cancellation.Token, zoneIdentifier: zone, password: password);
            });

            // パスワードが違えば、次に開くときに尋ね直す (#438)
            ForgetPasswordIf(result.PasswordMismatch, archivePath);

            if (result.Cancelled)
            {
                StatusMessage.Text = Strings.ExtractOneCancelled;
                return false;
            }

            if (result.Extracted != 1)
            {
                var rejected = result.RejectedItems();
                var reason = result.Failed.Count > 0
                    ? result.Failed[0].Reason
                    : rejected.Any(static r => r.Reason == RejectReason.UnderLink)
                        ? Strings.RejectedUnderLinkReason
                        : rejected.Count > 0
                            ? Strings.RejectedFilesDetail
                            : Strings.ExtractOneFailedReason;

                ShowIdleStatus();
                MessageBox.Show(
                    this,
                    Strings.OpenEntryFailed(entry.Name, reason),
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            // 実行されるものだけ確かめる。文書や画像を開くたびに確認を出さない (#321)
            if (mayRun && result.MarkLost && RiskyFileTypes.IsExecutable(entry.Name)
                && MessageBox.Show(
                    this,
                    Strings.ConfirmExecutableWithoutMark(entry.Name, RiskyFileTypes.KindOf(entry.Name)),
                    AppName,
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                // 残すと、次に開くときは取り出しを省くので、この確認が出ない
                ArchiveExtractor.TryDelete(target);
                return false;
            }

            MarkOtherPassword(target, archivePath, format, password, reading);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.OpenEntryFailed(entry.Name, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            // 取り出している間に閉じられていた場合は、ここで閉じる。
            // 戻り値は finally より先に決まるため、閉じる場合は開かずに終わる。
            if (_closeWhenIdle)
            {
                Close();
            }
        }
    }

    /// <summary>取り出したファイルを既定のアプリに渡す。</summary>
    /// <param name="path">渡すファイル。</param>
    /// <param name="opened">
    /// 開けたときにステータスバーへ出す文。省くと「既定のアプリで開きました」。
    /// 書き戻しの案内や読み取りのみの警告を、ここで上書きして消さないため (#157)。
    /// </param>
    private void LaunchDefaultApp(string path, string? opened = null)
    {
        // 関連付けが無い / 利用者が「アプリを選ぶ」を取り消した場合の Win32 のエラー番号
        const int NoAssociation = 1155;
        const int Cancelled = 1223;

        try
        {
            // UseShellExecute を有効にしないと関連付けが使われず、実行ファイル以外を開けない
            using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }))
            {
            }

            StatusMessage.Text = opened ?? Strings.OpenedWithDefaultApp(Path.GetFileName(path));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == NoAssociation)
        {
            // 関連付けが無いときは Windows の「プログラムから開く」を出す。
            // ここで諦めると、拡張子の無いファイルなどを覗く手立てが無くなる。
            ShowOpenWithDialog(path);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Cancelled)
        {
            StatusMessage.Text = Strings.OpenLaunchCancelled;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
                                   or FileNotFoundException or ObjectDisposedException)
        {
            MessageBox.Show(
                this,
                Strings.DefaultAppFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Windows の「プログラムから開く」を表示する。rundll32 は System32 のフルパスで起動する (#521)。</summary>
    private void ShowOpenWithDialog(string path)
    {
        try
        {
            using (Process.Start(SystemPrograms.OpenWith(path)))
            {
            }

            StatusMessage.Text = Strings.ChooseAppPrompt(Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
                                   or FileNotFoundException)
        {
            MessageBox.Show(
                this,
                Strings.NoAppFound(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ 展開

    private async void ExtractButton_Click(object sender, RoutedEventArgs e)
    {
        if (Contents is null || IsBusy)
        {
            return;
        }

        var selection = CollectSelectedSourceNames();
        var title = Strings.ExtractSelectedTitle;

        // 選んだものを展開先の最上位に置く。書庫のルートからの階層は作らない (#48)。
        // 一覧で選んだ場合はいま開いているフォルダまで、ツリーで選んだ場合は
        // その親までを取り除く
        var basePath = CurrentFolder?.FullPath;

        if (Searching)
        {
            // 検索の結果 (#215) は、ばらばらのフォルダーから来る。選んだものに共通する親までを取り除く。
            // 何も選んでいなければ、見つかったものすべてが対象。書庫全体にはしない
            var rows = SelectedRowsForEdit();
            if (rows.Count == 0)
            {
                rows = EntryList.Items.OfType<EntryRow>().ToList();
                title = Strings.ExtractFoundTitle;
            }

            if (rows.Count == 0)
            {
                return;
            }

            selection = CollectSourceNames(rows);
            basePath = CommonParent(rows);
        }
        else if (selection is null)
        {
            // 一覧で何も選んでいない場合は、いま開いているフォルダが対象。
            // ツリーでフォルダを選んだ状態はこれに当たる。ルートなら書庫全体 (#47)
            if (CurrentFolder is { Parent: not null } current)
            {
                // 中身の無いフォルダーしか無くても、書庫全体にはしない (ファイルが 0 個でもフォルダーの項目を数える)
                var names = EntrySelection.From([], [current]);

                if (names.Count > 0)
                {
                    selection = names;
                    basePath = current.Parent.FullPath;
                    title = Strings.ExtractFolderTitle(current.Name);
                }
            }

            if (selection is null)
            {
                basePath = null;
                title = Strings.ExtractAllTitle;
            }
        }

        var picker = new OpenFolderDialog { Title = title };

        if (picker.ShowDialog(this) != true)
        {
            return;
        }

        var destination = picker.FolderName;

        // 本当に同じ名前があるときだけ確認する。展開先に何か入っているだけで
        // 尋ねるのは、関係のないファイルを見て驚かせるだけになる (#48)
        List<ExtractConflict> conflicts;
        List<LeavingLink> leaving;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            // 中身の木はここで取っておく。Contents はタブの選択から引くため、裏の糸からは読めない (#107)
            var root = Contents.Root;
            var sequence = Contents.Sequence;
            (conflicts, leaving) = await Task.Run(() =>
            {
                var (files, folders) = EntrySelection.NamesIn(root, selection, sequence);
                List<LeavingLink> links;
                try
                {
                    links = ArchiveExtractor.FindLinksLeaving(files, destination, basePath, folders);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 調べられなければ尋ねない。前からあるリンクはそのまま通る (#329) ので、今までと同じ動きになる
                    links = [];
                }

                return (ArchiveExtractor.FindConflicts(files, destination, basePath, folders), links);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 調べられなくても、確認に挙げていないファイルは展開で置き換えない
            conflicts = [];
            leaving = [];
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        // 展開先の中に前からあるリンクが、展開先の外へつながっていれば、書き込む前に知らせる (#529)。
        // 意図して置いたリンクは使えるように通す (#329) が、外へ書くことは黙ってしない。
        // 初めに選ばれているのは「いいえ」。見ないで Enter キーを押しても、外へは書かない
        if (leaving.Count > 0)
        {
            var destinationRoot = Path.GetFullPath(destination);
            var preview = string.Join(Environment.NewLine, leaving.Take(5)
                .Select(l => Strings.LinkLeavingLine(Path.GetRelativePath(destinationRoot, l.Link), l.Target)));
            var more = leaving.Count > 5 ? Strings.More(leaving.Count - 5) : string.Empty;

            var go = MessageBox.Show(
                this, Strings.ConfirmLinksLeaving(leaving.Count, preview, more), AppName,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (go != MessageBoxResult.Yes)
            {
                return;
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

            MessageBoxResult answer;
            if (replaceable.Count == 0)
            {
                // 置き換えるものが無い。残りを展開するかだけを尋ねる
                answer = MessageBox.Show(
                    this, Strings.ConfirmExtractWithBlocked(blockedText!), AppName,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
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
                answer = MessageBox.Show(
                    this,
                    blockedText is null ? question : Strings.ConfirmOverwriteAndBlocked(question, blockedText),
                    AppName,
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);

                if (answer == MessageBoxResult.Cancel)
                {
                    return;
                }

                if (answer == MessageBoxResult.Yes)
                {
                    overwrite = ExtractOverwrite.Only(replaceable.Select(static c => c.Target));
                }
                else
                {
                    declined = replaceable.Select(static c => c.Name).ToHashSet(StringComparer.Ordinal);
                }
            }
        }

        await RunExtractionAsync(
            Contents.FilePath, Contents.Format, Contents.Names, selection, destination, overwrite, declined, basePath);
    }

    private async Task RunExtractionAsync(
        string archivePath, ArchiveFormat format, NameReading reading, EntrySelection? selection, string destination,
        ExtractOverwrite overwrite, IReadOnlySet<string> declined, string? basePath = null)
    {
        if (IsBusy)
        {
            return;
        }

        // パスワード付きの書庫では、始める前に合言葉を用意する (#20)
        if (!TryGetPassword(out var password, selection))
        {
            StatusMessage.Text = Strings.ExtractCalledOff;
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _abandonable = cancellation;
        SetBusy(true);

        var progress = new Progress<ExtractProgress>(p =>
        {
            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.Extracting(p.CurrentName);
        });

        try
        {
            // 書庫に付いている MotW は、書き出したファイルにも引き継ぐ (#12)。分割ファイルや隣のファイルも読むので、画面とは別に読む (#390)
            var zone = await ReadArchiveZoneAsync(archivePath, format, cancellation.Token);

            var result = await Task.Run(() => ArchiveExtractor.Extract(
                archivePath, format, reading, selection, destination, overwrite, progress, cancellation.Token,
                zone, basePath, password));

            // パスワードが違う項目があれば、次の操作で尋ね直す (#438)
            ForgetPasswordIf(result.PasswordMismatch, archivePath);

            ShowExtractResult(result, destination, declined);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.ExtractFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            // 処理中に閉じられていた場合は、後始末が済んだこの時点で閉じる
            if (_closeWhenIdle)
            {
                Close();
            }
        }
    }


    // ------------------------------------------------------------------ 書庫検査 (#53)

    /// <summary>検査結果のウィンドウ。1つだけ開き、次の検査では中身を差し替える (#57)。</summary>
    private InspectionWindow? _inspection;

    /// <summary>決まりに合っているかの結果を出しているウィンドウ (#27)。</summary>
    private RuleAuditWindow? _ruleAudit;

    private async void InspectButton_Click(object sender, RoutedEventArgs e)
        => await InspectArchiveAsync();

    /// <summary>
    /// 開いている書庫をまとめて調べる (#53)。
    /// </summary>
    /// <remarks>
    /// 検査の種類でコマンドを分けない。利用者が知りたいのは「この書庫は安全に開けるか」
    /// の一点で、構造とマルウェアの区別は実装側の都合でしかない。
    /// </remarks>
    private async Task InspectArchiveAsync()
    {
        if (Contents is not { } contents || IsBusy)
        {
            return;
        }

        // パスワード付きの書庫では先に合言葉を用意する。断られても検査は続ける。
        // 名前や索引で分かることは合言葉なしでも調べられるため (#56)
        var password = contents.RequiresPassword && ArchivePasswords.Supports(contents.Format)
            ? EnsurePassword(contents.FilePath)
            : _passwords.GetValueOrDefault(contents.FilePath);

        // 名前まで暗号化した書庫は、パスワードが無いと名前も索引も読めない (#539)。取り消されたら、知らせずに止める
        if (contents.HeaderEncrypted && password is null)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _abandonable = cancellation;
        SetBusy(true);

        var progress = new Progress<InspectProgress>(p =>
        {
            // 中断を押した後は「中断しています…」を残す。経過で上書きすると、
            // 押したことが伝わらない (#161)
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            ProgressIndicator.Value = p.Percent;
            StatusMessage.Text = Strings.Inspecting(p.Phase, p.CurrentName);
        });

        InspectionReport? report = null;
        try
        {
            report = await Task.Run(() => ArchiveInspector.Inspect(
                contents, password, progress, cancellation.Token));

            // パスワードが違う項目があれば、次の操作で尋ね直す (#438)
            ForgetPasswordIf(report.PasswordMismatch, contents.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidDataException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.InspectFailed(Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            // 処理中に閉じられていた場合は、後始末が済んだこの時点で閉じる
            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (report is null || _closeWhenIdle)
        {
            return;
        }

        // 中断したかったのだから、途中までの結果は出さない。中断したことだけを知らせる (#161)
        if (report.Cancelled)
        {
            StatusMessage.Text = Strings.InspectCancelledStatus;
            MessageBox.Show(
                this, Strings.InspectCancelledMessage, AppName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StatusMessage.Text = ReportSummary(report);
        ShowInspection(report);

        // 一覧は読めたが途中で切れていると分かったら、書き直しを提案する (#217)。
        // 開くときと同じく、先頭から ZIP として読めるものだけ
        if (report.Findings.Any(static f => f.Issue == InspectionIssue.Truncated)
            && _tabs.FirstOrDefault(t => ReferenceEquals(t.Contents, contents))?.Nest is null
            && ZipSalvage.LooksTruncated(contents.FilePath))
        {
            OfferSalvage(contents.FilePath, Strings.SalvageOfferAfterInspection);
        }
    }

    // ------------------------------------------------------------------ 末尾が欠けた ZIP の書き直し (#217)

    /// <summary>
    /// 無事なファイルだけで新しい書庫にするかを尋ね、頼まれたら作って開く (#217)。
    /// </summary>
    /// <remarks>
    /// 出番は多くないので、メニューには置かず、開けなかったときと検査で切れていると分かったときだけ尋ねる。
    /// 元の書庫は上書きせず、隣に別の名前で作る。救えなかったときの手掛かりを残すため。
    /// </remarks>
    /// <param name="path">末尾の欠けた書庫。</param>
    /// <param name="question">尋ねる文。開けなかったときは断りも含む。</param>
    private async void OfferSalvage(string path, string question)
    {
        if (IsBusy || _closeWhenIdle)
        {
            return;
        }

        if (MessageBox.Show(this, question, AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            return;
        }

        var destination = ZipSalvage.SuggestPath(path, Strings.SalvageNameLabel);
        var fileName = Path.GetFileName(destination);

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);
        StatusMessage.Text = Strings.Salvaging(Path.GetFileName(path));

        var progress = new Progress<double>(p => ProgressIndicator.Value = p);

        SalvageResult? result = null;
        try
        {
            result = await Task.Run(
                () => ZipSalvage.Salvage(path, destination, progress, cancellation.Token), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage.Text = Strings.SalvageCancelled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this,
                Strings.CreateArchiveFailed(destination, Strings.Reason(ex)),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            if (_closeWhenIdle)
            {
                Close();
            }
        }

        if (result is null || _closeWhenIdle)
        {
            return;
        }

        if (result.Recovered == 0)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this, DescribeSalvage(Strings.SalvageNothing, result),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 書き直した書庫は「正常に見えるが一部が欠けている」ものになる。失ったものはここで知らせる
        var complete = result.Lost.Count == 0 && result.ReachedEnd;
        MessageBox.Show(
            this, DescribeSalvage(Strings.SalvageDone(fileName, result.Recovered), result),
            AppName, MessageBoxButton.OK, complete ? MessageBoxImage.Information : MessageBoxImage.Warning);

        if (await OpenArchiveAsync(destination, inNewTab: true))
        {
            StatusMessage.Text = Strings.SalvageDoneStatus(fileName, result.Recovered);
        }
    }

    /// <summary>書き直しの報告に、取り戻せなかったファイルと、切れた所より後ろが分からないことを添える。</summary>
    private static string DescribeSalvage(string headline, SalvageResult result)
    {
        const int Shown = 10;

        var paragraphs = new List<string> { headline };

        if (result.Lost.Count > 0)
        {
            var lines = result.Lost.Take(Shown)
                .Select(lost => Strings.FailureLine(
                    ArchiveTreeBuilder.Trim(lost.Name), Strings.SalvageLossReason(lost.Reason)));
            var more = result.Lost.Count > Shown ? Strings.More(result.Lost.Count - Shown) : string.Empty;

            paragraphs.Add(Strings.SalvageLostHeader + Environment.NewLine
                           + string.Join(Environment.NewLine, lines) + more);
        }

        if (!result.ReachedEnd)
        {
            paragraphs.Add(Strings.SalvageRestUnknown);
        }

        return string.Join(Environment.NewLine + Environment.NewLine, paragraphs);
    }

    /// <summary>検査の結末をステータスバーの一言にする。</summary>
    private static string ReportSummary(InspectionReport report)
    {
        var found = report.DangerCount + report.WarningCount;
        return found == 0 ? Strings.InspectClean : Strings.InspectFound(found);
    }

    /// <summary>検査結果を出す。既に開いていれば、そのウィンドウの中身を差し替える (#57)。</summary>
    private void ShowInspection(InspectionReport report)
    {
        if (_inspection is { } opened)
        {
            opened.ShowReport(report);
            return;
        }

        var window = new InspectionWindow(this, report, JumpToFinding);
        window.Closed += (_, _) => _inspection = null;
        _inspection = window;
        window.Show();
    }

    /// <summary>
    /// 検査結果の行から、その項目を一覧で選んだ状態にして飛ぶ (#57)。
    /// </summary>
    /// <remarks>
    /// 検査した書庫のタブに切り替えてから移動する。そのタブが既に閉じられている
    /// 場合は何もしない。結果のウィンドウは書庫と独立して開いたままにできるため。
    /// </remarks>
    private void JumpToFinding(string entryPath)
    {
        if (_inspection is { } inspection)
        {
            JumpTo(inspection.ArchivePath, entryPath);
        }
    }

    /// <summary>
    /// 決まりに合っていない行から、その項目へ飛ぶ (#27)。
    /// </summary>
    private void JumpToRulePath(string entryPath)
    {
        if (_ruleAudit is { } window)
        {
            JumpTo(window.ArchivePath, entryPath);
        }
    }

    /// <summary>その書庫のタブへ切り替え、書庫内のパスの項目を選んだ状態にする。</summary>
    private void JumpTo(string archivePath, string entryPath)
    {
        if (IsBusy
            || !TrySwitchToOpenArchive(archivePath)
            || Contents is not { } contents)
        {
            return;
        }

        // フォルダそのものを指している場合は、そのフォルダを開いて終わり
        if (FindFolder(contents.Root, entryPath) is { } folder)
        {
            MoveTo(folder);
            return;
        }

        var separator = entryPath.LastIndexOf('/');
        var parent = FindFolder(
            contents.Root, separator < 0 ? string.Empty : entryPath[..separator]);

        if (parent is null)
        {
            return;
        }

        MoveTo(parent);

        var name = separator < 0 ? entryPath : entryPath[(separator + 1)..];
        var row = EntryList.Items.OfType<EntryRow>()
            .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal));

        if (row is null)
        {
            return;
        }

        EntryList.SelectedItem = row;
        EntryList.ScrollIntoView(row);
    }


    // ------------------------------------------------------------------ ファイルの分割 (#59)

    private async void SplitButton_Click(object sender, RoutedEventArgs e)
        => await SplitFileAsync();

    /// <summary>
    /// 大きなファイルを決まった大きさに分ける (#59)。
    /// </summary>
    /// <remarks>
    /// デフォルトの対象はいま開いている書庫だが、書庫でなくても分けられる。
    /// そのため書庫を開いていなくても使える。
    /// </remarks>
    /// <summary>分割で置き換わる同じ名前のファイルがあれば、置き換えてよいかを尋ねる。</summary>
    private bool ConfirmSplitReplaces(string source, string destination, long chunk, bool makeBatch)
    {
        IReadOnlyList<string> existing;
        try
        {
            existing = FileSplitter.ExistingOutputs(source, destination, chunk, makeBatch);
        }
        catch (Exception ex) when (ex is JoinerNameException or ReservedNameException)
        {
            // 結合用のプログラムの名前を使えない (#373)。分割の処理に確かめ直させず、ここで知らせて始めない
            MessageBox.Show(
                this, Strings.SplitFailed(Strings.Reason(ex)), AppName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or ArgumentException)
        {
            // 読めないなら、分割の処理が同じ理由で失敗して知らせる
            return true;
        }

        if (existing.Count == 0)
        {
            return true;
        }

        var preview = string.Join(Environment.NewLine, existing.Take(5).Select(static p => "  " + Path.GetFileName(p)));
        var more = existing.Count > 5 ? Strings.More(existing.Count - 5) : string.Empty;

        return MessageBox.Show(
                   this,
                   Strings.ConfirmReplaceSplit(existing.Count, preview, more),
                   AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async Task SplitFileAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var dialog = new SplitDialog(this, Contents?.FilePath, _settings.SplitChunkSize, _settings.SplitMakeBatch);

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var source = dialog.SourcePath;
        var destination = dialog.DestinationDirectory;
        var chunk = dialog.ChunkSize;
        var makeBatch = dialog.MakeBatch;

        // 選んだ大きさとバッチファイルを作るかは次回も使う
        _settings.SplitChunkSize = chunk;
        _settings.SplitMakeBatch = dialog.WantBatch;
        SettingsStore.TrySave(_settings);

        // 隣の無関係なファイルを、確認なしで置き換えない (#320)
        if (!ConfirmSplitReplaces(source, destination, chunk, makeBatch))
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetBusy(true);

        var progress = new Progress<SplitProgress>(p =>
        {
            ProgressIndicator.Value = p.Total == 0 ? 0 : p.Done * 100.0 / p.Total;
            StatusMessage.Text = Strings.Splitting(p.CurrentName);
        });

        try
        {
            var result = await Task.Run(() => FileSplitter.Split(
                source, destination, chunk, progress, cancellation.Token, makeBatch));

            if (result.Cancelled)
            {
                StatusMessage.Text = Strings.SplitCancelledStatus;
                MessageBox.Show(
                    this, Strings.SplitCancelled, AppName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            StatusMessage.Text = Strings.SplitDoneStatus(result.Parts);
            MessageBox.Show(
                this,
                Strings.SplitDone(result.Parts, result.JoinerName, destination),
                AppName, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or NotSupportedException or ArgumentException)
        {
            ShowIdleStatus();
            MessageBox.Show(
                this, Strings.SplitFailed(Strings.Reason(ex)), AppName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation = null;
            SetBusy(false);

            // 処理中に閉じられていた場合は、後始末が済んだこの時点で閉じる
            if (_closeWhenIdle)
            {
                Close();
            }
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cancellation is null)
        {
            return;
        }

        // 二度押しを防ぎ、要求が伝わったことを見せる。
        // 実際に止まるのは処理側が次に中断を確認した時点。
        CancelButton.IsEnabled = false;
        StatusMessage.Text = Strings.Stopping;
        _cancellation.Cancel();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_cancellation is null && !_materializingDrag && !_pendingInternalMove)
        {
            // 反映していない編集が残っていれば先に尋ねる (#16)。
            // 反映してから閉じる場合は、書き戻しが済んだ時点で閉じ直す。
            if (!_closingAfterSave && !ConfirmPendingEdits())
            {
                e.Cancel = true;
                return;
            }

            _windowClosing = true;
            Volatile.Write(ref _pendingAsyncSession, null);
            _editWatch?.Stop();

            // ルールの検査結果の印は、本体と一緒に消える。適用していないか尋ねても意味がない (#166)
            _ruleAudit?.CloseWithoutAsking();

            // 保存できなくてもアプリを止めない。書き込めない場所に置かれている
            // 場合は設定が残らないだけで、動作そのものには影響しない (#2)
            CaptureSettings();
            SettingsStore.TrySave(_settings);

            // 既定のアプリで開くために取り出したファイルを消す (#12)。
            // 開いたままのアプリに掴まれている分や非同期コピー中の分は次回起動時に片付ける (#494)。
            _temp?.Dispose();
            _temp = null;
            return;
        }

        // 処理中に閉じると書きかけのファイルが残りうる。
        // いったん閉じるのを止め、中断を要求して後始末を待つ (#37)。
        e.Cancel = true;
        _closeWhenIdle = true;

        if (_cancellation is not null)
        {
            if (!_cancellation.IsCancellationRequested)
            {
                CancelButton.IsEnabled = false;
                StatusMessage.Text = Strings.Stopping;
                _cancellation.Cancel();
            }

            WatchForStuckWork(_cancellation);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        base.OnClosed(e);
    }

    /// <summary>
    /// 閉じる操作のあと、読み取りが戻らなければプロセスを終了する (#294)。
    /// </summary>
    /// <remarks>
    /// 壊れた書庫を読むライブラリの中で止まると、中断は届かず、スレッドも止められない。書庫を書き換える処理では
    /// 終了しない (書庫を壊すため)。読み取りの処理の印が付いたものだけを対象にする。
    /// </remarks>
    private void WatchForStuckWork(CancellationTokenSource work)
    {
        if (_stuckWatch is not null || !ReferenceEquals(_abandonable, work))
        {
            return;
        }

        _stuckWatch = new DispatcherTimer { Interval = StuckWorkWait };
        _stuckWatch.Tick += (_, _) =>
        {
            _stuckWatch.Stop();
            _stuckWatch = null;

            // 書き戻しの途中の読み直しで終了すると、残りの書き戻しが失われる
            if (!_closeWhenIdle || _closingAfterSave || !ReferenceEquals(_cancellation, work))
            {
                return;
            }

            AbandonStuckWork();
        };
        _stuckWatch.Start();
    }

    /// <summary>止まった読み取りを残して終了する。未保存の編集があれば先に尋ねる。</summary>
    private void AbandonStuckWork()
    {
        foreach (var tab in _tabs)
        {
            if (tab.Nest is { Orphaned: false } nest)
            {
                nest.DetectChange();
            }
        }

        var pending = _edits.Where(static s => s.HasPendingChanges)
            .Select(static s => s.EntryPath)
            .Concat(_tabs.Select(static t => t.Nest)
                .Where(static n => n is { Orphaned: false, HasPendingChanges: true })
                .Select(static n => n!.EntryPath))
            .ToList();

        // 止まっている間は書き戻しが動かないので、保存はできない
        if (pending.Count > 0
            && MessageBox.Show(
                this,
                Strings.ConfirmAbandonEdits(string.Join(
                    Environment.NewLine, pending.Select(static name => Strings.Bullet + name))),
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            _closeWhenIdle = false;
            return;
        }

        // 取り残されたスレッドは書庫を読んでいるか、一時的な名前に書いているだけなので、そのまま終わらせてよい。
        // 同じ名前の既にあるファイルには触れていない (#320)
        _editWatch?.Stop();
        CaptureSettings();
        SettingsStore.TrySave(_settings);

        // 設定を保存したあとで閉じる。先に閉じると保存できない
        AtomicFile.AbandonAll(TimeSpan.FromSeconds(2));
        _temp?.Dispose();
        _temp = null;
        Environment.Exit(0);
    }

    /// <param name="declined">上書きの確認で「いいえ」と答えた項目。飛ばしても知らせない。</param>
    private void ShowExtractResult(ExtractResult result, string destination, IReadOnlySet<string> declined)
    {
        // ファイルが 0 個で中身の無いフォルダーだけを作ったときは、作ったフォルダーの数を出す。「0 個のファイルを展開しました」で何もしなかったように見せない (#397)
        var onlyFolders = result.Extracted == 0 && result.CreatedFolders > 0;
        StatusMessage.Text = result.Cancelled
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

        var icon = MessageBoxImage.Information;

        if (unconfirmed.Count > 0)
        {
            icon = MessageBoxImage.Warning;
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
            icon = MessageBoxImage.Warning;
            message.AppendLine();
            message.AppendLine(Strings.MarkNotSaved);
        }

        if (result.Rejected.Count > 0)
        {
            // 展開先の外へ書き出そうとする項目や、リンクの下にある項目。書庫が細工されている可能性がある (#402)
            icon = MessageBoxImage.Warning;
            AppendRejected(message, result, blankLineBefore: true);
        }

        // 同じ名前のフォルダーがある、アクセス権で書き込みが禁じられている、使用中など (#372)
        if (result.NotReplaced.Count > 0)
        {
            icon = MessageBoxImage.Warning;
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
            icon = MessageBoxImage.Warning;
            message.AppendLine();
            message.AppendLine(Strings.NotWrittenFilesLine(result.Failed.Count));
            foreach (var (name, reason) in result.Failed.Take(5))
            {
                message.AppendLine(Strings.FailureLine(name, reason));
            }
        }

        MessageBox.Show(this, message.ToString().TrimEnd(), AppName, MessageBoxButton.OK, icon);
    }

    /// <summary>
    /// 選択されている項目のエントリ名を集める。
    /// フォルダが選ばれている場合はその配下をすべて含める。
    /// </summary>
    /// <returns>選択が無ければ <see langword="null"/> (書庫全体が対象)。</returns>
    private EntrySelection? CollectSelectedSourceNames()
    {
        var rows = SelectedRowsForEdit();
        return rows.Count == 0 ? null : CollectSourceNames(rows);
    }

    /// <summary>
    /// 指定した行に含まれる項目の名前を集める。フォルダーは配下ごと。書庫にフォルダーの項目があるフォルダーは、その名前をフォルダーとして入れる
    /// (中身の無いフォルダーも展開で作るため、#397)。ファイルとフォルダーは分けて持つ。7z などでは同じ名前になるため (#401)。
    /// </summary>
    private static EntrySelection CollectSourceNames(IReadOnlyList<EntryRow> rows)
        => EntrySelection.From(
            rows.Where(static r => r.Entry is not null).Select(static r => r.Entry!),
            rows.Where(static r => r.Entry is null && r.Folder is not null).Select(static r => r.Folder!));

    /// <summary>指定した行に含まれるファイルの数。フォルダーは配下ごと。「展開しています… N 個」に出す (#397。フォルダーの項目は数えない)。</summary>
    private static int CountFiles(IReadOnlyList<EntryRow> rows)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);

        void Walk(ArchiveFolder folder)
        {
            foreach (var file in folder.Files)
            {
                files.Add(file.SourceName);
            }

            foreach (var child in folder.Folders)
            {
                Walk(child);
            }
        }

        foreach (var row in rows)
        {
            if (row.Entry is not null)
            {
                files.Add(row.Entry.SourceName);
            }
            else if (row.Folder is not null)
            {
                Walk(row.Folder);
            }
        }

        return files.Count;
    }

    /// <summary>時間のかかる処理の間、操作を止めて進捗を表示する。</summary>
    /// <summary>
    /// 拾いきれなかった失敗のあとに、操作を続けられる状態へ戻す。
    /// 処理中のまま固まると、書庫を開くことも閉じることもできなくなるため。
    /// </summary>
    internal void RecoverFromUnhandledError()
    {
        _cancellation = null;
        Volatile.Write(ref _pendingAsyncSession, null);
        _materializingDrag = false;
        _pendingInternalMove = false;
        _draggingOut = false;
        _askingAboutEdit = false;
        SetBusy(false);
        StatusMessage.Text = Strings.RecoveredFromError;
    }

    private void SetBusy(bool busy)
    {
        OpenButton.IsEnabled = !busy;
        NewTabButton.IsEnabled = !busy;
        ExtractButton.IsEnabled = !busy && Contents is not null;
        AddButton.IsEnabled = !busy && ContentsEditable;

        // パスワードを扱えるのは ZIP だけ (#63)
        PasswordButton.IsEnabled = !busy && ContentsEditable;
        SaveButton.IsEnabled = !busy && Tab?.Nest is not null;
        InspectButton.IsEnabled = !busy && Contents is not null;

        // 分割は書庫でなくても使えるので、書庫の有無では出し入れしない
        SplitButton.IsEnabled = !busy;

        // 自己解凍書庫にできない書庫でも押せるようにしておく (#29)。
        // 理由は押したときに言う。押せない理由が画面から読み取れないため
        SfxButton.IsEnabled = !busy && Contents is not null;

        // 作業の途中で測ると、その分だけ遅く測ってしまう (#269)
        SpeedButton.IsEnabled = !busy;
        EntryList.IsEnabled = !busy;
        FolderTree.IsEnabled = !busy;

        ProgressIndicator.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProgressIndicator.Value = 0;

        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy;

        Mouse.OverrideCursor = busy ? Cursors.AppStarting : null;
    }

    /// <summary>
    /// ステータスバーを、いま開いている書庫の説明に戻す。
    /// 失敗をダイアログで知らせるときに使う。「〜しています…」を残すと、
    /// ダイアログを閉じた後もまだ作業中のように見える (#157)。
    /// </summary>
    private void ShowIdleStatus()
        => StatusMessage.Text = Contents is { } contents
            ? DescribeArchive(contents, Tab?.Audit)
            : Strings.NoArchiveOpen;

    /// <summary>
    /// 指定フォルダの内容をリストビューに表示する。
    /// 探している間 (#215) は、フォルダを覚えたうえで検索の結果を出す。
    /// </summary>
    private void Navigate(ArchiveFolder folder)
    {
        RememberMove(folder);
        CurrentFolder = folder;
        UpdateHistoryButtons();

        if (Tab is { Search.Length: > 0 } searching)
        {
            ShowSearchResults(searching);
            return;
        }

        ShowLocationColumn(false);

        // 親へ戻る `..` の行は置かない。エクスプローラーにも無い。
        // 一つ上へはツリーか BackSpace で移動する (#46)
        var rows = new List<EntryRow>(folder.Folders.Count + folder.Files.Count);

        foreach (var child in folder.Folders)
        {
            rows.Add(FolderRow(child, location: null));
        }

        foreach (var file in folder.Files)
        {
            rows.Add(FileRow(file, folder, location: null));
        }

        EntryList.ItemsSource = ApplySort(rows);
        EmptyStateMessage.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateMessage.Text = Contents is null ? Strings.NoArchiveOpen : Strings.EmptyFolder;

        ShowLocation(folder);
        UpdateSelectionInfo();
    }

    /// <summary>フォルダの行。</summary>
    private static EntryRow FolderRow(ArchiveFolder folder, string? location) => new()
    {
        Name = folder.Name,
        Kind = EntryRowKind.Folder,
        Folder = folder,
        Parent = folder.Parent!,
        Location = location,

        // **中のどこかにあれば、フォルダにも印を付ける** (#93)。
        // ツリーが伝えている印 (#87) をそのまま使う。同じフォルダが
        // ツリーでは色付き、一覧では素のまま、ということにしない。
        // 絞り (#88) も伝える時点で掛かっている
        BreaksRules = folder.BreaksRules,
        RuleTooltip = folder.RuleTooltip,
    };

    /// <summary>ファイルの行。</summary>
    private EntryRow FileRow(ArchiveEntry file, ArchiveFolder parent, string? location)
    {
        // 保存した決まりに合っていない項目に印を付ける (#27)。決まりが無ければ何も付かない。
        // 自分で対処すると印を付けたものだけに絞られていることがある (#88)。
        // **ツリーと同じ絞りを掛ける。**同じ見た目の印 (#92) が、片方だけ出ていては読めない
        var breaks = Tab is { RuleMarks: { } marks } && !marks.Contains(file.FullPath)
            ? null
            : Tab?.Audit?.Breaks(file.FullPath);

        return new EntryRow
        {
            Name = file.Name,
            Kind = EntryRowKind.File,
            Entry = file,
            Parent = parent,
            Location = location,
            BreaksRules = breaks is not null,
            RuleTooltip = DescribeBreaks(breaks),
        };
    }

    // ------------------------------------------------------------------ 検索 (#215)

    /// <summary>探しているか。</summary>
    private bool Searching => Tab is { Search.Length: > 0 };

    /// <summary>検索の欄の文字を、こちらから入れ替えている最中。入力として扱わない。</summary>
    private bool _settingSearchText;

    /// <summary>
    /// これより項目の多い書庫では、打つ手が止まってから探す (#215)。
    /// </summary>
    /// <remarks>
    /// 20 万個の書庫で 1 文字目を打つと、ほとんどが当てはまり、並べ替えに 0.4 秒ほどかかる (実測)。
    /// 速く打つとこれが 1 文字ごとに積み重なり、打った字が遅れて出る。
    /// 小さな書庫ではすぐに探す。待たせる理由が無い。
    /// </remarks>
    private const int SearchPauseThreshold = 50_000;

    /// <summary>大きな書庫で、打つ手が止まるのを待つ時計 (#215)。</summary>
    private DispatcherTimer? _searchPause;

    /// <summary>
    /// 書庫全体から、名前に検索の文字を含む項目を一覧に出す (#215)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 一覧をそのまま結果に置き換え、どのフォルダーにあるかを「場所」の列に出す (エクスプローラーと同じ)。
    /// 行はふだんと同じものなので、開く・展開・削除・名前の変更がそのまま使える。
    /// </para>
    /// <para>
    /// **ツリーの選択は外す。**いまの場所を指したままだと、そこを探しているように見える。
    /// 外しておけば、ツリーのどのフォルダーを押しても、そこへ移って検索が終わる。
    /// </para>
    /// </remarks>
    private void ShowSearchResults(ArchiveTab tab)
    {
        tab.SearchIndex ??= new ArchiveSearch(tab.Contents.Root);

        var hits = tab.SearchIndex.Find(tab.Search);
        var rows = new List<EntryRow>(hits.Count);
        var places = new Dictionary<ArchiveFolder, string>();

        foreach (var hit in hits)
        {
            if (!places.TryGetValue(hit.Parent, out var location))
            {
                location = InnerLocationText(hit.Parent);
                places.Add(hit.Parent, location);
            }

            rows.Add(hit.Folder is { } folder
                ? FolderRow(folder, location)
                : FileRow(hit.Entry!, hit.Parent, location));
        }

        ShowLocationColumn(true);
        EntryList.ItemsSource = ApplySort(rows);
        EmptyStateMessage.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateMessage.Text = Strings.SearchNoMatch;

        DeselectTree();
        ShowSearchLocation(tab);
        UpdateSelectionInfo();
    }

    /// <summary>「場所」の列は、検索の結果でだけ名前のすぐ右に出す (#215)。</summary>
    private void ShowLocationColumn(bool show)
    {
        // ほかの形 (#216) を出している間も、詳細の列は控えから直す。戻ったときに合っているように
        var view = _detailsView;
        var shown = view.Columns.Contains(LocationColumn);

        if (show && !shown)
        {
            view.Columns.Insert(view.Columns.IndexOf(NameColumn) + 1, LocationColumn);
        }
        else if (!show && shown)
        {
            view.Columns.Remove(LocationColumn);

            // 列が無くなったのに、その列で並べたままにしない
            if (SortColumn == EntryColumn.Location)
            {
                SortColumn = EntryColumn.Name;
                SortDescending = false;
            }
        }
    }

    /// <summary>ツリーで選んでいる節を外す。</summary>
    private void DeselectTree()
    {
        if (FolderTree.SelectedItem is not ArchiveFolder selected
            || FindTreeViewItem(FolderTree, selected) is not { } container)
        {
            return;
        }

        _suppressTreeSelection = true;
        try
        {
            container.IsSelected = false;
        }
        finally
        {
            _suppressTreeSelection = false;
        }
    }

    /// <summary>
    /// 探している間のアドレスバー。書庫そのものと、何の結果かを並べる (#215)。
    /// </summary>
    /// <remarks>
    /// 書庫の区切りを押すと、探すのをやめてルートへ移る。結果の区切りは押しても何も起きない。
    /// </remarks>
    private void ShowSearchLocation(ArchiveTab tab)
    {
        var root = tab.Contents.Root;
        var name = Path.GetFileName(LocationRoot());

        Crumbs.ItemsSource = new List<Crumb>
        {
            new()
            {
                Name = name,
                Path = root.FullPath,
                IsArchive = true,
                HasFolders = root.Folders.Count > 0,
                Inside = Strings.LocationInside(name),
            },
            new()
            {
                Name = Strings.SearchResults(tab.Search.Trim()),
                Path = null,
                Inside = string.Empty,
            },
        };

        var text = LocationRoot();
        AddressBar.Text = text;
        AddressBar.ToolTip = text;
        ShowCrumbs();
        UpdateTitle(text, FormatLabel(tab.Contents));
        UpdateHistoryButtons();
        Dispatcher.BeginInvoke(FitCrumbs, DispatcherPriority.Loaded);
    }

    /// <summary>書庫の名前から、書庫の中のフォルダーまで。「場所」の列に出す (#215)。</summary>
    private string InnerLocationText(ArchiveFolder folder)
    {
        var name = Path.GetFileName(LocationRoot());

        return folder.FullPath.Length == 0
            ? name
            : name + "\\" + folder.FullPath.Replace('/', '\\');
    }

    /// <summary>検索の欄の文字を、入力としてではなく入れ替える。</summary>
    private void SetSearchText(string text)
    {
        _settingSearchText = true;
        try
        {
            SearchBox.Text = text;
        }
        finally
        {
            _settingSearchText = false;
        }

        ShowSearchHint();
    }

    /// <summary>空のときだけ「(書庫名) の検索」と出す。消すボタンは文字があるときだけ。</summary>
    /// <remarks>
    /// 入力中は Fluent の入力欄が自分の消すボタンを出す。こちらのボタンは欄から離れているときだけ出し、
    /// × が 2 つ並ばないようにする。
    /// </remarks>
    private void ShowSearchHint()
    {
        var empty = SearchBox.Text.Length == 0;
        SearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchGlyph.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = empty || SearchBox.IsKeyboardFocused ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SearchBox_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => ShowSearchHint();

    /// <summary>検索の欄を、いま選ばれているタブに合わせる。</summary>
    private void ShowSearchBox(ArchiveTab? tab)
    {
        var hint = tab is null ? string.Empty : Strings.SearchHint(tab.Title);
        SearchHint.Text = hint;
        AutomationProperties.SetName(SearchBox, hint);
        SearchBox.IsEnabled = tab is not null;
        SetSearchText(tab?.Search ?? string.Empty);
    }

    /// <summary>1 文字入れるごとに絞る (#215)。</summary>
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ShowSearchHint();

        if (_settingSearchText || Tab is not { } tab)
        {
            return;
        }

        // 空白だけでは探さない。前後の空白は、写したときに付いてきたものとみなす
        var text = SearchBox.Text.Trim().Length == 0 ? string.Empty : SearchBox.Text;
        if (string.Equals(text, tab.Search, StringComparison.Ordinal))
        {
            return;
        }

        tab.Search = text;
        _searchPause?.Stop();

        if (text.Length == 0)
        {
            SelectInTree(tab.CurrentFolder);
            Navigate(tab.CurrentFolder);
            return;
        }

        tab.SearchIndex ??= new ArchiveSearch(tab.Contents.Root);

        if (tab.SearchIndex.Count < SearchPauseThreshold)
        {
            Navigate(tab.CurrentFolder);
            return;
        }

        if (_searchPause is null)
        {
            _searchPause = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchPause.Tick += (_, _) =>
            {
                _searchPause.Stop();

                if (Tab is { Search.Length: > 0 } searching)
                {
                    Navigate(searching.CurrentFolder);
                }
            };
        }

        _searchPause.Start();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            // Esc で検索をやめて一覧へ戻る (エクスプローラーと同じ)
            case Key.Escape:
                e.Handled = true;
                LeaveSearch();
                FocusList(selectFirst: false);
                break;

            // Alt+↑ でも探すのをやめて、探す前に見ていたフォルダーへ戻る (#526、仕様書 4.1節)。
            // 文字の欄ではウィンドウの「上へ」が働かないので、ここで受ける。Esc と同じく一覧へ移る
            case Key.System when e.SystemKey == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt:
                e.Handled = true;
                LeaveSearch();
                FocusList(selectFirst: false);
                break;

            // Enter と ↓ で結果へ移る。欄から手を離さずに、そのまま選んで開ける
            case Key.Enter or Key.Down when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;

                // 打つ手が止まるのを待っている最中なら、待たずに探してから移る
                if (_searchPause is { IsEnabled: true } && Tab is { Search.Length: > 0 } tab)
                {
                    _searchPause.Stop();
                    Navigate(tab.CurrentFolder);
                }

                FocusList(selectFirst: true);
                break;
        }
    }

    private void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        LeaveSearch();
        SearchBox.Focus();
    }

    /// <summary>検索の欄へ移る。Ctrl+F / Ctrl+E / F3 (エクスプローラーと同じ)。</summary>
    private void FocusSearch()
    {
        if (!SearchBox.IsEnabled)
        {
            return;
        }

        ShowCrumbs();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>一覧へ移る。行を選んでいなければ先頭を選ぶ。</summary>
    private void FocusList(bool selectFirst)
    {
        if (EntryList.Items.Count == 0)
        {
            EntryList.Focus();
            return;
        }

        if (EntryList.SelectedIndex < 0 && selectFirst)
        {
            EntryList.SelectedIndex = 0;
        }

        var index = Math.Max(EntryList.SelectedIndex, 0);
        EntryList.ScrollIntoView(EntryList.Items[index]);
        EntryList.UpdateLayout();

        if (EntryList.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem item)
        {
            item.Focus();
        }
        else
        {
            EntryList.Focus();
        }
    }

    /// <summary>検索の文字を消す。一覧は呼んだ側で出し直す。</summary>
    private void EndSearch()
    {
        if (Tab is not { Search.Length: > 0 } tab)
        {
            return;
        }

        tab.Search = string.Empty;
        SetSearchText(string.Empty);
    }

    /// <summary>探すのをやめて、探す前に見ていたフォルダーへ戻る。</summary>
    private void LeaveSearch()
    {
        if (!Searching)
        {
            SetSearchText(string.Empty);
            return;
        }

        MoveTo(CurrentFolder!);
    }

    /// <summary>利用者の操作でフォルダーへ移る。探している最中なら、探すのをやめる (#215)。</summary>
    private void MoveTo(ArchiveFolder folder)
    {
        EndSearch();
        SelectInTree(folder);
        Navigate(folder);
    }

    // ------------------------------------------------------------------ 戻る・進む・上へ (#309)

    /// <summary>履歴をたどって移っている間。たどった移動は履歴に積まない。</summary>
    private bool _walkingHistory;

    /// <summary>別のフォルダーへ移るときに、いまの場所を「戻る」に積む (#309)。</summary>
    /// <remarks>
    /// 同じ場所を出し直すだけのとき (タブの切り替え、書庫の開き直し) は積まない。
    /// 開き直すとフォルダーは作り直されるので、比べるのはパス。
    /// </remarks>
    private void RememberMove(ArchiveFolder folder)
    {
        if (_walkingHistory
            || Tab is not { } tab
            || string.Equals(tab.CurrentFolder.FullPath, folder.FullPath, StringComparison.Ordinal))
        {
            return;
        }

        tab.BackHistory.Add(tab.CurrentFolder.FullPath);
        tab.ForwardHistory.Clear();
    }

    /// <summary>「戻る」か「進む」で、履歴の 1 つ先へ移る (#309)。消えたフォルダーは飛ばす。</summary>
    private void WalkHistory(bool back)
    {
        if (IsBusy || Tab is not { } tab)
        {
            return;
        }

        var from = back ? tab.BackHistory : tab.ForwardHistory;
        var to = back ? tab.ForwardHistory : tab.BackHistory;

        while (from.Count > 0)
        {
            var path = from[^1];
            from.RemoveAt(from.Count - 1);

            if (FindFolder(tab.Contents.Root, path) is not { } folder)
            {
                continue;
            }

            to.Add(tab.CurrentFolder.FullPath);
            _walkingHistory = true;
            try
            {
                MoveTo(folder);
            }
            finally
            {
                _walkingHistory = false;
            }

            return;
        }

        UpdateHistoryButtons();
    }

    /// <summary>
    /// 一つ上のフォルダーへ (#46、#213、#309)。探している間は、探す前に見ていたフォルダーへ戻る (#215)。
    /// </summary>
    private void GoUp()
    {
        if (IsBusy)
        {
            return;
        }

        // 書庫全体を探しているので、結果に「一つ上」は無い
        if (Searching)
        {
            LeaveSearch();
            return;
        }

        if (CurrentFolder?.Parent is { } parent)
        {
            MoveTo(parent);
        }
    }

    /// <summary>戻る・進む・上へのボタンを、行ける先があるときだけ押せるようにする。</summary>
    private void UpdateHistoryButtons()
    {
        BackButton.IsEnabled = Tab is { BackHistory.Count: > 0 };
        ForwardButton.IsEnabled = Tab is { ForwardHistory.Count: > 0 };
        UpButton.IsEnabled = Searching || CurrentFolder?.Parent is not null;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => WalkHistory(back: true);

    private void ForwardButton_Click(object sender, RoutedEventArgs e) => WalkHistory(back: false);

    private void UpButton_Click(object sender, RoutedEventArgs e) => GoUp();

    /// <summary>
    /// 検索の結果の選択から、展開先の最上位に置くフォルダーを決める (#215)。
    /// </summary>
    /// <remarks>
    /// 結果の行はばらばらのフォルダーから来る。**選んだものすべてに共通する親**までを取り除く。
    /// 同じフォルダーのものだけなら、ふだんと同じく選んだものが最上位に来る。
    /// 名前だけを並べてしまうと、別のフォルダーにある同じ名前のファイルがぶつかる。
    /// </remarks>
    private static string? CommonParent(IReadOnlyList<EntryRow> rows)
    {
        string? common = null;

        foreach (var row in rows)
        {
            var parent = row.Parent.FullPath;

            if (common is null)
            {
                common = parent;
                continue;
            }

            while (common.Length > 0
                   && !string.Equals(parent, common, StringComparison.Ordinal)
                   && !parent.StartsWith(common + "/", StringComparison.Ordinal))
            {
                common = ParentFolderOf(common);
            }
        }

        return string.IsNullOrEmpty(common) ? null : common;
    }

    // ------------------------------------------------------------------ 場所 (#90)

    /// <summary>
    /// いまの場所を、区切りごとに押せる形で出す (#90)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// **パスの文字はタイトルバーへ出す。**同じ文字を
    /// 2箇所に置いても、どちらも読み飛ばされる。
    /// </para>
    /// <para>
    /// 区切りに並べるのは**書庫より内側だけ**。書庫の置き場は、押しても行けない。
    /// 行けない場所を押せる形で出すと、押してから分かることになる。
    /// 書庫のあるフォルダまで含めた文字のほうは、タイトルバーと下に敷いた欄に残る (#58)。
    /// </para>
    /// </remarks>
    private void ShowLocation(ArchiveFolder folder)
    {
        if (Contents is null)
        {
            ClearLocation();
            return;
        }

        var chain = new List<ArchiveFolder>();

        for (var at = folder; at is not null; at = at.Parent)
        {
            chain.Add(at);
        }

        chain.Reverse();

        Crumbs.ItemsSource = chain.Select((at, depth) => new Crumb
        {
            Name = depth == 0 ? Path.GetFileName(LocationRoot()) : at.Name,
            Path = at.FullPath,
            IsArchive = depth == 0,
            HasFolders = at.Folders.Count > 0,
            Inside = Strings.LocationInside(depth == 0 ? Path.GetFileName(LocationRoot()) : at.Name),
        }).ToList();

        var text = LocationText(folder);
        AddressBar.Text = text;
        AddressBar.ToolTip = text;
        ShowCrumbs();

        // 何の形式を開いているかを、消えない場所に出す (#188)。ステータスバーの添え書きは、
        // 操作の知らせが出ている間は見えない
        UpdateTitle(text, FormatLabel(Contents));

        // 収まるかどうかは、並べ終わってからでないと分からない
        Dispatcher.BeginInvoke(FitCrumbs, DispatcherPriority.Loaded);
    }

    /// <summary>書庫を1つも開いていないときの場所。</summary>
    private void ClearLocation()
    {
        Crumbs.ItemsSource = null;
        AddressBar.Text = string.Empty;
        AddressBar.ToolTip = null;
        CrumbOverflow.Visibility = Visibility.Collapsed;
        ShowCrumbs();
        UpdateTitle(null);
        UpdateHistoryButtons();
    }

    /// <summary>
    /// いま見ている書庫の在り処。
    /// </summary>
    /// <remarks>
    /// 書庫の中の書庫 (#30) は、取り出した先の一時ファイルを開いている。
    /// **そのパスを出しても、利用者が置いた覚えのない場所が出るだけ。**
    /// 親書庫から続けて書く。
    /// </remarks>
    private string LocationRoot()
        => Tab is { Nest: { } nest }
            ? nest.ArchivePath + "\\" + nest.EntryPath.Replace('/', '\\')
            : Contents?.FilePath ?? string.Empty;

    /// <summary>書庫の在り処から、いま見ているフォルダまでをひと続きにした文字。</summary>
    private string LocationText(ArchiveFolder folder)
    {
        var root = LocationRoot();

        return folder.FullPath.Length == 0
            ? root
            : root + "\\" + folder.FullPath.Replace('/', '\\');
    }

    /// <summary>
    /// 区切りが収まりきらないときに、畳んだしるしを出す (#90)。
    /// </summary>
    /// <remarks>
    /// 深いところを見ているときに要るのは**末尾のほう**なので、そちらへ寄せる。
    /// 押せなくなった先頭は、しるしのボタンから辿れる。
    /// </remarks>
    private void FitCrumbs()
    {
        CrumbScroll.ScrollToRightEnd();
        CrumbOverflow.Visibility = CrumbScroll.ScrollableWidth > 0.5
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CrumbScroll_SizeChanged(object sender, SizeChangedEventArgs e) => FitCrumbs();

    private void Crumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path })
        {
            GoTo(path);
        }
    }

    /// <summary>その場所の中にあるフォルダを出す。区切りそのものがボタンになる (#90)。</summary>
    private void CrumbInside_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } button
            || Contents is not { } contents
            || FindFolder(contents.Root, path) is not { } folder)
        {
            return;
        }

        Popup(button, folder.Folders
            .OrderBy(static child => child.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(static child => (child.Name, child.FullPath)));
    }

    /// <summary>畳んだ区切りを出す。ここからなら、隠れた場所へも行ける (#90)。</summary>
    private void CrumbOverflow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && Crumbs.ItemsSource is IEnumerable<Crumb> crumbs)
        {
            Popup(button, crumbs
                .Where(static crumb => crumb.Path is not null)
                .Select(static crumb => (crumb.Name, crumb.Path!)));
        }
    }

    /// <summary>行き先を並べたメニューを出す。</summary>
    /// <remarks>
    /// **名前の下線はそのまま出す。**献立の見出しは <c>_</c> を押し文字の印として
    /// 食べてしまうので、二重にして渡す。`usb_host_cp210x_vcp` のような名前は珍しくない。
    ///
    /// **書体と大きさはウィンドウのものを入れる** (#144)。こうして開いたメニューは、
    /// 基準にしたボタンのものを受け継ぐ。区切りのボタンは絵を出すために書体を
    /// Segoe MDL2 Assets にしてあり、そのままでは名前がすべて □ になる。
    /// </remarks>
    private void Popup(Button at, IEnumerable<(string Name, string Path)> places)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = at,
            Placement = PlacementMode.Bottom,
            FontFamily = FontFamily,
            FontSize = FontSize,
        };

        foreach (var (name, path) in places)
        {
            var item = new MenuItem { Header = name.Replace("_", "__"), Tag = path };
            item.Click += Crumb_Click;
            menu.Items.Add(item);
        }

        menu.IsOpen = menu.Items.Count > 0;
    }

    /// <summary>書庫内のパスのフォルダへ移る。</summary>
    private void GoTo(string path)
    {
        if (IsBusy
            || Contents is not { } contents
            || FindFolder(contents.Root, path) is not { } folder)
        {
            return;
        }

        MoveTo(folder);
    }

    /// <summary>
    /// 空きを押したら、場所を文字として選べる形にする (#90)。
    /// </summary>
    /// <remarks>
    /// エクスプローラーと同じ。写して他所へ貼りたいことがあるので、
    /// 区切りにしたぶん**文字が取れなくなる、ということにはしない。**
    /// </remarks>
    private void CrumbBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (AddressBar.Text.Length == 0)
        {
            return;
        }

        CrumbBar.Visibility = Visibility.Collapsed;
        AddressBar.Focus();
        AddressBar.SelectAll();
    }

    private void AddressBar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter))
        {
            return;
        }

        ShowCrumbs();
        EntryList.Focus();
        e.Handled = true;
    }

    private void AddressBar_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        => ShowCrumbs();

    /// <summary>文字の欄を下に隠して、区切りの帯を戻す。</summary>
    private void ShowCrumbs() => CrumbBar.Visibility = Visibility.Visible;

    /// <summary>アドレスバーの区切り1つ (#90)。</summary>
    private sealed class Crumb
    {
        public required string Name { get; init; }

        /// <summary>書庫内のパス。書庫そのものは空。検索の結果 (#215) は行き先が無いので <see langword="null"/>。</summary>
        public required string? Path { get; init; }

        /// <summary>書庫そのものを指す先頭の区切りか。絵を添えるのはここだけ。</summary>
        public bool IsArchive { get; init; }

        /// <summary>中にフォルダがあるか。区切りのボタンを出すかどうかに使う。</summary>
        public bool HasFolders { get; init; }

        /// <summary>区切りのボタンの名前。記号だけでは、支援技術に記号として読まれる。</summary>
        public required string Inside { get; init; }
    }

    // ------------------------------------------------------------------ 並び替え

    /// <summary>
    /// 現在の並び順を適用する。
    /// エクスプローラーと同じく、フォルダを先に、続いてファイルを置く。
    /// 列の値による並び替えはその各グループの中で行う。
    /// </summary>
    private List<EntryRow> ApplySort(List<EntryRow> rows)
    {
        var sorted = rows
            .OrderBy(static r => r.Kind == EntryRowKind.Folder ? 0 : 1)
            .ThenBy(r => r, Comparer<EntryRow>.Create(CompareByCurrentColumn))
            .ToList();

        return sorted;
    }

    private int CompareByCurrentColumn(EntryRow a, EntryRow b)
    {
        var result = SortColumn switch
        {
            EntryColumn.Size => a.SortLength.CompareTo(b.SortLength),
            EntryColumn.Compressed => a.SortCompressedLength.CompareTo(b.SortCompressedLength),
            EntryColumn.Ratio => a.SortRatio.CompareTo(b.SortRatio),
            EntryColumn.Date => a.SortDate.CompareTo(b.SortDate),
            EntryColumn.Location => string.Compare(a.Location, b.Location, StringComparison.CurrentCultureIgnoreCase),
            _ => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
        };

        // 値が同じときは名前で決めて、並びが毎回変わらないようにする
        if (result == 0)
        {
            result = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return result;
        }

        return SortDescending ? -result : result;
    }

    private void EntryList_ColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header
            || ColumnOf(header.Column) is not { } column)
        {
            return;
        }

        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = false;
        }

        if (EntryList.ItemsSource is List<EntryRow> current)
        {
            EntryList.ItemsSource = ApplySort(current);
        }
    }

    /// <summary>
    /// 押された見出しがどの列か。
    /// 見出しの文字ではなく列そのもので見分ける。文字は言語で変わるため (#23)。
    /// </summary>
    private EntryColumn? ColumnOf(GridViewColumn? column)
        => ReferenceEquals(column, NameColumn) ? EntryColumn.Name
            : ReferenceEquals(column, SizeColumn) ? EntryColumn.Size
            : ReferenceEquals(column, CompressedColumn) ? EntryColumn.Compressed
            : ReferenceEquals(column, RatioColumn) ? EntryColumn.Ratio
            : ReferenceEquals(column, DateColumn) ? EntryColumn.Date
            : ReferenceEquals(column, LocationColumn) ? EntryColumn.Location
            : null;

    /// <summary>並べ替えの項目を選んだ (#216)。今と同じ列なら向きだけ保つ。</summary>
    private void SortByItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: EntryColumn column } || SortColumn == column)
        {
            return;
        }

        SortColumn = column;
        SortDescending = false;
        Resort();
    }

    /// <summary>昇順・降順を選んだ (#216)。</summary>
    private void SortOrderItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: bool descending } || SortDescending == descending)
        {
            return;
        }

        SortDescending = descending;
        Resort();
    }

    /// <summary>いまの並び順で並べ直す。選んでいた項目は選んだまま見える所へ出す。</summary>
    private void Resort()
    {
        if (EntryList.ItemsSource is not List<EntryRow> current)
        {
            return;
        }

        var selected = EntryList.SelectedItems.OfType<EntryRow>().ToList();
        EntryList.ItemsSource = ApplySort(current);
        foreach (var row in selected)
        {
            EntryList.SelectedItems.Add(row);
        }

        if (selected.Count > 0)
        {
            EntryList.ScrollIntoView(selected[0]);
        }
    }

    /// <summary>
    /// 右クリックの「並べ替え」の中身 (#216)。列の見出しと同じ列を並べ、続けて向きを並べる
    /// (エクスプローラーと同じ)。場所の列は検索の結果でだけ出す。
    /// </summary>
    private void BuildSortMenu()
    {
        SortMenuItem.Items.Clear();

        var columns = new List<(EntryColumn Column, string Header)> { (EntryColumn.Name, Strings.ColumnName) };
        if (Searching)
        {
            columns.Add((EntryColumn.Location, Strings.ColumnLocation));
        }

        columns.Add((EntryColumn.Size, Strings.ColumnSize));
        columns.Add((EntryColumn.Compressed, Strings.ColumnCompressed));
        columns.Add((EntryColumn.Ratio, Strings.ColumnRatio));
        columns.Add((EntryColumn.Date, Strings.ColumnDate));

        foreach (var (column, header) in columns)
        {
            var item = new MenuItem { Header = header, Tag = column, IsCheckable = true, IsChecked = SortColumn == column };
            item.Click += SortByItem_Click;
            SortMenuItem.Items.Add(item);
        }

        SortMenuItem.Items.Add(new Separator());

        foreach (var (descending, header) in new[] { (false, Strings.SortAscending), (true, Strings.SortDescending) })
        {
            var item = new MenuItem { Header = header, Tag = descending, IsCheckable = true, IsChecked = SortDescending == descending };
            item.Click += SortOrderItem_Click;
            SortMenuItem.Items.Add(item);
        }
    }

    // ------------------------------------------------------------------ 表示の形 (#216)

    /// <summary>詳細の形の列。ほかの形に切り替えている間も、列の幅や並びを覚えておく。</summary>
    private GridView _detailsView = null!;

    /// <summary>詳細の形の台と行の型。XAML に書いたものを控えておき、詳細に戻すときに使う。</summary>
    private ItemsPanelTemplate _detailsPanel = null!;
    private Style _detailsItemStyle = null!;

    /// <summary>いま一覧に当てている形。</summary>
    private EntryView _shownView = EntryView.Details;

    /// <summary>
    /// 小アイコンと一覧の形の枠の幅。いまのフォルダーでいちばん長い名前が収まる幅にする。
    /// 台の型から結び付けるので、依存関係プロパティにしてある。
    /// </summary>
    public static readonly DependencyProperty NameItemWidthProperty = DependencyProperty.Register(
        nameof(NameItemWidth), typeof(double), typeof(MainWindow), new PropertyMetadata(240.0));

    public double NameItemWidth
    {
        get => (double)GetValue(NameItemWidthProperty);
        set => SetValue(NameItemWidthProperty, value);
    }

    /// <summary>形の並び。メニューの順で、Ctrl+Shift+1〜6 の数字の順でもある。</summary>
    private static readonly EntryView[] Views =
    [
        EntryView.ExtraLargeIcons, EntryView.LargeIcons, EntryView.MediumIcons,
        EntryView.SmallIcons, EntryView.List, EntryView.Details,
    ];

    private static string ViewName(EntryView view) => view switch
    {
        EntryView.ExtraLargeIcons => Strings.ViewExtraLargeIcons,
        EntryView.LargeIcons => Strings.ViewLargeIcons,
        EntryView.MediumIcons => Strings.ViewMediumIcons,
        EntryView.SmallIcons => Strings.ViewSmallIcons,
        EntryView.List => Strings.ViewList,
        _ => Strings.ViewDetails,
    };

    /// <summary>
    /// 右クリックの「表示」に、形を選ぶ項目を並べる。いまの形に印を付ける。
    /// </summary>
    /// <remarks>
    /// ツールバーには置かない。ツールバーに並べるほど使う機能ではないため。
    /// 書庫を開いていなければ押せない (形はタブごとに覚えるので、覚える先が無い)。
    /// </remarks>
    private void FillViewItems(ItemCollection items)
    {
        items.Clear();

        for (var i = 0; i < Views.Length; i++)
        {
            var view = Views[i];
            var item = new MenuItem
            {
                Header = ViewName(view),
                Tag = view,
                IsCheckable = true,
                IsChecked = Tab is { } tab && tab.View == view,
                IsEnabled = Tab is not null,
                InputGestureText = $"Ctrl+Shift+{i + 1}",
            };
            item.Click += ViewItem_Click;
            items.Add(item);
        }

        // 名前の文字コードを選び直す (#335)。読み方で読みが変わる名前があるときだけ選べる
        // (ZIP で UTF-8 の印の無い名前と、tar の名前)。中身は開くときに作る。候補を試すのに少し時間がかかるため
        var encoding = new MenuItem
        {
            Header = Strings.NameEncodingMenu,
            IsEnabled = Contents is { LegacyNameBytes.Count: > 0 } && !IsBusy,
        };
        encoding.Items.Add(new MenuItem());
        encoding.SubmenuOpened += NameEncodingMenu_SubmenuOpened;
        items.Add(new Separator());
        items.Add(encoding);
    }

    /// <summary>名前の文字コードの候補を並べる (#335)。</summary>
    /// <remarks>
    /// 開いたときに覚えた名前を、候補の文字コードそれぞれで読んでみて、読めるものだけを並べる
    /// (<see cref="NameCandidates"/>)。よく使うものを上に、残りは「その他」にまとめる。
    /// 選ぶとすぐ一覧が変わる。選び直せば戻せるので、決める前に見せる段は設けない。
    /// </remarks>
    private void NameEncodingMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || e.OriginalSource != menu || Contents is not { } contents)
        {
            return;
        }

        menu.Items.Clear();
        var current = contents.Names;

        var auto = new MenuItem { Header = Strings.NameEncodingAuto, IsCheckable = true, IsChecked = current.IsDefault };
        auto.Click += (_, _) => _ = ChooseNameReadingAsync(NameReading.Default);
        menu.Items.Add(auto);
        menu.Items.Add(new Separator());

        List<NameCandidate> candidates;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            candidates = NameCandidates.Find(contents.LegacyNameBytes);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        var other = new MenuItem { Header = Strings.NameEncodingOther };
        foreach (var candidate in candidates)
        {
            var codePage = candidate.CodePage;
            var item = new MenuItem
            {
                Header = NameEncodingName(codePage),
                IsCheckable = true,
                IsChecked = current.CodePage == codePage,
            };
            item.Click += (_, _) => _ = ChooseNameReadingAsync(NameReading.Chosen(codePage));
            (candidate.Common ? menu.Items : other.Items).Add(item);
        }

        if (other.Items.Count > 0)
        {
            menu.Items.Add(other);
        }

        // 書き換えたいときは、選び直した名前を UTF-8 で書いた新しい書庫を作る
        menu.Items.Add(new Separator());
        var saveAs = new MenuItem { Header = Strings.NameEncodingSaveAs, IsEnabled = !current.IsDefault };
        saveAs.Click += (_, _) => _ = CreateArchiveWithChosenNamesAsync();
        menu.Items.Add(saveAs);
    }

    /// <summary>文字コードの呼び名。</summary>
    private static string NameEncodingName(int codePage)
    {
        string windowsName;
        try
        {
            windowsName = System.Text.Encoding.GetEncoding(codePage).EncodingName;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            windowsName = codePage.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return Strings.NameEncodingName(codePage, windowsName);
    }

    /// <summary>
    /// いまのタブの書庫を、選んだ読み方で読み直す (#335)。選び直したタブは読み取りのみになる。
    /// </summary>
    /// <remarks>
    /// 一覧を作り直すので、名前の警告、危ないファイルの種類、決まりの印も、選び直した名前で決まり直す。
    /// 見ていたフォルダーは、同じ名前のものがあればそこを出す。
    /// </remarks>
    private async Task ChooseNameReadingAsync(NameReading reading)
    {
        if (Contents is not { } contents || IsBusy)
        {
            return;
        }

        if (contents.Names.CodePage == reading.CodePage)
        {
            return;
        }

        await OpenArchiveAsync(contents.FilePath, CurrentFolder?.FullPath, names: reading);
    }

    /// <summary>
    /// 選び直した名前の書庫から、名前を UTF-8 で書いた新しい書庫を作る (#335)。
    /// 書庫全体を選んで「選んだものから新しい書庫を作る」(#207) と同じ。
    /// </summary>
    private async Task CreateArchiveWithChosenNamesAsync()
    {
        if (Contents is not { } contents)
        {
            return;
        }

        var root = contents.Root;
        var rows = root.Folders.Select(static f => FolderRow(f, location: null))
            .Concat(root.Files.Select(f => FileRow(f, root, location: null)))
            .ToList();

        await CreateArchiveFromSelectionAsync(rows);
    }

    private void ViewItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: EntryView view })
        {
            SetView(view);
        }
    }

    /// <summary>
    /// いまのタブの形を変える。選んでいた項目は選んだまま、見える所へ出す。
    /// </summary>
    private void SetView(EntryView view)
    {
        if (Tab is not { } tab || _editingRow is not null)
        {
            return;
        }

        tab.View = view;
        if (view == _shownView)
        {
            return;
        }

        // 部品が作り直されるので、一覧にあった入力先は消える。作り直したあとで選んだ項目へ戻す
        var hadFocus = EntryList.IsKeyboardFocusWithin;
        var chosen = EntryList.SelectedItems.OfType<EntryRow>()
            .Select(static r => (object?)r.Entry ?? r.Folder)
            .ToHashSet();

        ApplyView(view);

        // **行も作り直す。**一覧は支援技術に見せる項目の役 (peer) を行ごとに控えていて、支援技術が前の役を
        // つかんでいると、同じ行には前の形 (詳細の表の行) の役を使い回す。その役は列の無い形の中身を見られず、
        // 名前の変更の入力欄などが支援技術から消える。行が新しければ、新しい形の役が作られる
        Navigate(tab.CurrentFolder);
        foreach (var row in EntryList.Items.OfType<EntryRow>())
        {
            if (chosen.Contains((object?)row.Entry ?? row.Folder))
            {
                EntryList.SelectedItems.Add(row);
            }
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (EntryList.SelectedItem is not { } selected)
            {
                if (hadFocus)
                {
                    EntryList.Focus();
                }

                return;
            }

            EntryList.ScrollIntoView(selected);
            if (hadFocus)
            {
                EntryList.UpdateLayout();
                if (EntryList.ItemContainerGenerator.ContainerFromItem(selected) is ListViewItem container)
                {
                    container.Focus();
                }
                else
                {
                    EntryList.Focus();
                }
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>一覧の見た目を形に合わせて組み替える。</summary>
    /// <remarks>
    /// <para>
    /// 詳細の形は XAML に書いた列 (GridView) のまま。ほかの形では列を外し、
    /// 項目の見た目 (ItemTemplate) と並べる台 (EntryWrapPanel) を差し替える。
    /// 列は控えておくので、詳細に戻ると幅も並びも元のまま。
    /// </para>
    /// <para>
    /// 枠の大きさ (表示倍率 100% で測った px)。絵の上に 6、絵と名前の間に 4、名前は 2 行で 38、下に 6。
    /// 幅は名前が 1 行に収まる字数で決めた。エクスプローラーと同じく、名前は真ん中寄せで 2 行まで
    /// </para>
    /// </remarks>
    private void ApplyView(EntryView view)
    {
        _shownView = view;

        if (view == EntryView.Details)
        {
            EntryList.ItemTemplate = null;
            EntryList.ItemContainerStyle = _detailsItemStyle;
            EntryList.ItemsPanel = _detailsPanel;
            EntryList.View = _detailsView;
            return;
        }

        var (template, width, height, orientation) = view switch
        {
            EntryView.ExtraLargeIcons => ("ExtraLargeIconCell", 272.0, 310.0, Orientation.Horizontal),
            EntryView.LargeIcons => ("LargeIconCell", 120.0, 150.0, Orientation.Horizontal),
            EntryView.MediumIcons => ("MediumIconCell", 90.0, 102.0, Orientation.Horizontal),
            EntryView.SmallIcons => ("SmallIconCell", double.NaN, (double)FindResource("ListRowMinHeight"), Orientation.Horizontal),
            _ => ("SmallIconCell", double.NaN, (double)FindResource("ListRowMinHeight"), Orientation.Vertical),
        };

        var panel = new FrameworkElementFactory(typeof(EntryWrapPanel));
        panel.SetValue(EntryWrapPanel.ItemHeightProperty, height);
        panel.SetValue(EntryWrapPanel.OrientationProperty, orientation);
        if (double.IsNaN(width))
        {
            // 名前の長さで決まる幅は、フォルダーを移るたびに測り直す (FitNameItemWidth)
            panel.SetBinding(EntryWrapPanel.ItemWidthProperty, new System.Windows.Data.Binding(nameof(NameItemWidth)) { Source = this });
            FitNameItemWidth();
        }
        else
        {
            panel.SetValue(EntryWrapPanel.ItemWidthProperty, width);
        }

        EntryList.View = null;
        EntryList.ItemContainerStyle = (Style)EntryList.Resources["WrapItemStyle"];
        EntryList.ItemTemplate = (DataTemplate)EntryList.Resources[template];
        EntryList.ItemsPanel = new ItemsPanelTemplate(panel);
    }

    /// <summary>
    /// 小アイコンと一覧の形で、枠の幅を名前に合わせる。
    /// </summary>
    /// <remarks>
    /// 全部の名前を測ると、20 万個の書庫では目に見えて待たされる。字数の多いものだけを測る。
    /// 日本語の字は英字より幅があるので、いちばん長いものの 6 割以上の字数のものを候補にする。
    /// 広すぎると 1 段に並ぶ数が減り、狭すぎると「…」ばかりになるので、幅には上下の限りを設ける。
    /// </remarks>
    private void FitNameItemWidth()
    {
        if (_shownView is not (EntryView.SmallIcons or EntryView.List)
            || EntryList.ItemsSource is not List<EntryRow> rows || rows.Count == 0)
        {
            return;
        }

        var longest = rows.Max(static r => r.Name.Length);
        var typeface = new Typeface(EntryList.FontFamily, EntryList.FontStyle, EntryList.FontWeight, EntryList.FontStretch);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var widest = 0.0;
        var measured = 0;

        foreach (var row in rows)
        {
            if (row.Name.Length < longest * 0.6)
            {
                continue;
            }

            var text = new FormattedText(
                row.Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, EntryList.FontSize, Brushes.Black, dip);
            widest = Math.Max(widest, text.WidthIncludingTrailingWhitespace);

            if (++measured >= 64)
            {
                break;
            }
        }

        // 行の余白 2 + 絵 16 + 絵との間 7 + 名前の余白 6 + 右の空き 16
        NameItemWidth = Math.Clamp(Math.Ceiling(widest) + 47, 160, 480);
    }

    // ------------------------------------------------------------------ 選択と移動

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeSelection || e.NewValue is not ArchiveFolder folder)
        {
            return;
        }

        // ツリーで選んだら、そのフォルダーへ移って探すのをやめる (#215)
        EndSearch();
        Navigate(folder);
    }

    private async void EntryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 開くつもりのダブルクリックで名前の変更が始まらないようにする (#44)
        CancelPendingRename();

        // 名前の入力欄の中のダブルクリックは、語を選ぶためのもの。開かない (#284)
        if (InRenameBox(e.OriginalSource))
        {
            return;
        }

        // 列見出しや余白のダブルクリックでは何もしない。
        // 行の上で押されたかを確かめないと、見出しをダブルクリックしただけで
        // 選択中のファイルが開いてしまう。
        if (e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(EntryList, source) is not ListViewItem item
            || item.Content is not EntryRow row)
        {
            return;
        }

        await ActivateAsync(row);
    }

    /// <summary>
    /// 行を「開く」。フォルダなら移動し、ファイルなら既定のアプリで開く (#12)。
    /// </summary>
    private async Task ActivateAsync(EntryRow row)
    {
        if (row.Folder is not null)
        {
            MoveTo(row.Folder);
            return;
        }

        if (row.Entry is not null)
        {
            await OpenWithDefaultAppAsync(row.Entry);
        }
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 選択が別のものに移ったなら、もう一度クリックされたわけではない (#44)。
        // 選択済みの項目をクリックした場合も、他を外す形で通知が来ることがあるため、
        // 「その行だけが選ばれている」なら待ち合わせを続ける
        if (_pendingRenameRow is not null
            && !(EntryList.SelectedItems.Count == 1
                 && ReferenceEquals(EntryList.SelectedItem, _pendingRenameRow)))
        {
            CancelPendingRename();
        }

        // 囲んで選ぶ間は 1 行ずつ通知が来る。そのたびに数え直すと、
        // 選んだ数の 2 乗の手間になるので、書き換え終わってから 1 回だけ数える (#205)
        if (!_marqueeSelecting)
        {
            UpdateSelectionInfo();
        }
    }

    private void UpdateSelectionInfo()
    {
        // 全選択のたびに選択分のリストを作り直すと、30万件で0.25秒かかっていた。
        // 数えるだけなので一度なめれば足りる (#39)。
        var count = 0;
        long totalBytes = 0;

        foreach (var row in EntryList.SelectedItems.OfType<EntryRow>())
        {
            count++;
            totalBytes += row.SortLength;
        }

        SelectionInfo.Text = count == 0
            ? Strings.SelectionNone
            : Strings.Selection(count, totalBytes);
    }

    /// <summary>ツリーで開かれているフォルダのパスを集める。</summary>
    private static HashSet<string> CollectExpanded(ArchiveFolder root)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        Walk(root);
        return paths;

        void Walk(ArchiveFolder folder)
        {
            if (folder.IsExpanded)
            {
                paths.Add(folder.FullPath);
            }

            foreach (var child in folder.Folders)
            {
                Walk(child);
            }
        }
    }

    /// <summary>
    /// 読み込み直す前に開いていたフォルダを開き直す。
    /// 無くなったフォルダは単に見つからないだけなので、特に何もしなくてよい。
    /// </summary>
    private static void ApplyExpanded(ArchiveFolder folder, HashSet<string> expanded)
    {
        folder.IsExpanded = expanded.Contains(folder.FullPath);

        foreach (var child in folder.Folders)
        {
            ApplyExpanded(child, expanded);
        }
    }

    /// <summary>ツリー上の該当ノードを選択状態にする。祖先は順に展開する。</summary>
    private void SelectInTree(ArchiveFolder folder)
    {
        // 祖先を展開しないと TreeViewItem が生成されず、選択状態にできない
        for (var ancestor = folder.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            ancestor.IsExpanded = true;
        }

        _suppressTreeSelection = true;
        try
        {
            FolderTree.UpdateLayout();
            var container = FindTreeViewItem(FolderTree, folder);
            if (container is not null)
            {
                container.IsSelected = true;
                container.BringIntoView();
            }
        }
        finally
        {
            _suppressTreeSelection = false;
        }
    }

    /// <summary>データに対応する <see cref="TreeViewItem"/> を辿って探す。</summary>
    private static TreeViewItem? FindTreeViewItem(ItemsControl parent, ArchiveFolder target)
    {
        for (var i = 0; i < parent.Items.Count; i++)
        {
            if (parent.ItemContainerGenerator.ContainerFromIndex(i) is not TreeViewItem item)
            {
                continue;
            }

            if (ReferenceEquals(item.DataContext, target))
            {
                return item;
            }

            item.UpdateLayout();
            var found = FindTreeViewItem(item, target);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>書庫内パスからフォルダを探す。「更新」で同じ場所に戻るために使う。</summary>
    private static ArchiveFolder? FindFolder(ArchiveFolder folder, string fullPath)
    {
        if (folder.FullPath == fullPath)
        {
            return folder;
        }

        foreach (var child in folder.Folders)
        {
            var found = FindFolder(child, fullPath);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ 設定の反映と保存

    /// <summary>保存されている設定をウィンドウに反映する。</summary>
    private void ApplySettings()
    {
        if (_settings.WindowLeft is { } left
            && _settings.WindowTop is { } top
            && _settings.WindowWidth is { } width && width > 0
            && _settings.WindowHeight is { } height && height > 0
            && IsReachableOnScreen(left, top, width, height))
        {
            // 画面構成が変わって前回の位置が画面外になっている場合はデフォルトに任せる
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
            Width = width;
            Height = height;
        }

        if (_settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        if (_settings.TreePaneWidth is { } paneWidth && paneWidth > 0)
        {
            TreeColumn.Width = new GridLength(paneWidth);
        }

        // 列を増減した場合に古い設定が残っていることがあるので、数が合うときだけ使う
        if (_settings.ColumnWidths is { } columnWidths
            && EntryList.View is GridView gridView
            && columnWidths.Length == gridView.Columns.Count)
        {
            for (var i = 0; i < columnWidths.Length; i++)
            {
                if (columnWidths[i] > 0)
                {
                    gridView.Columns[i].Width = columnWidths[i];
                }
            }
        }
    }

    /// <summary>
    /// その位置にウィンドウを出しても操作できるか。
    /// 前回終了時から画面構成が変わり、保存された位置が画面外になっていることがある。
    /// タイトルバーをつかめる程度に画面と重なっていることを条件にする。
    /// </summary>
    private static bool IsReachableOnScreen(double left, double top, double width, double height)
    {
        const double margin = 80;

        var screenLeft = SystemParameters.VirtualScreenLeft;
        var screenTop = SystemParameters.VirtualScreenTop;
        var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        var screenBottom = screenTop + SystemParameters.VirtualScreenHeight;

        return left + width > screenLeft + margin
               && left < screenRight - margin
               && top + margin < screenBottom
               && top + height > screenTop;
    }

    /// <summary>いまのウィンドウの状態を設定に取り込む。</summary>
    private void CaptureSettings()
    {
        // 最大化中の Left/Top/Width/Height は最大化後の値なので、
        // 次回に元の大きさで開けるよう復元用の値を使う
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (bounds.Width > 0 && bounds.Height > 0)
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }

        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        _settings.TreePaneWidth = TreeColumn.ActualWidth > 0 ? TreeColumn.ActualWidth : null;

        if (EntryList.View is GridView gridView)
        {
            _settings.ColumnWidths = gridView.Columns.Select(static c => c.ActualWidth).ToArray();
        }
    }

    // ------------------------------------------------------------------ 見た目の調整

    /// <summary>
    /// ウィンドウの名前に、いまの場所と形式を出す (#90)。形式はステータスバーの右端にも出す (#309)。
    /// </summary>
    /// <remarks>
    /// タブをタイトルバーに移したので (#309)、ウィンドウの名前は画面には出ない。
    /// タスクバーと Alt+Tab に出る (エクスプローラーと同じ)。パスの文字を読みたいときは、
    /// アドレスバーの空きを押すと文字の欄が出る。
    /// 書庫を1つも開いていなければアプリの名前だけにする。
    /// </remarks>
    private void UpdateTitle(string? location, string? format = null)
    {
        Title = string.IsNullOrEmpty(location)
            ? AppName
            : $"{(format is null ? location : Strings.TitleFormat(location, format))} - {AppName}";

        FormatInfo.Text = format is null ? string.Empty : Strings.FormatBadge(format);
        FormatSeparator.Visibility = format is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ 言語 (#23)

    /// <summary>ツールバーの言語 (#104)。メニューそのものが言語なので、中で入れ子にしない。</summary>
    private void LanguageButton_Click(object sender, RoutedEventArgs e)
        => DropDown(LanguageButton);

    /// <summary>ツールバーの AI (#104)。繋ぎ先の設定と、書庫のルールの操作。</summary>
    private void AiButton_Click(object sender, RoutedEventArgs e)
    {
        // AI の機能は、接続先が揃っていて書庫が開いているときだけ押せる (#25)
        RuleLearnItem.IsEnabled = AiConfigured && Tab is not null;
        RuleLearnItem.ToolTip = AiConfigured
            ? Tab is null ? Strings.NoArchiveOpen : null
            : Strings.RuleNeedsAi;

        // 当てはめるほうは AI を使わない。決まりと書庫があれば押せる (#27)。
        // 押せなくするのは、決まりのファイルが無いと確かめられたときだけ (#421)。アクセス権などで確かめられないときは押せるようにし、
        // 押したときに読めなかったことを知らせる (#406)。「保存されていません」と出すと、ファイルがあるのに無いと思わせる
        var none = RuleStore.ConfirmedMissing;
        RuleAuditItem.IsEnabled = Tab is not null && !none;
        RuleAuditItem.ToolTip = none
            ? Strings.RuleNoneSaved
            : Tab is null ? Strings.NoArchiveOpen : null;

        DropDown(AiButton);
    }

    /// <summary>ツールバーのボタンに、ぶら下げた品書きを開く。</summary>
    private static void DropDown(Button button)
    {
        if (button.ContextMenu is not { } menu)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ 処理時間の見積もり (#269)

    /// <summary>この PC で圧縮・展開にかかる時間を見積もる。測った結果は設定ファイルに残す。</summary>
    /// <remarks>
    /// 一時フォルダーで測るときは、この起動の一時ファイルの置き場の中で試す。
    /// 途中で落ちても、次の起動で片付く。
    /// </remarks>
    private void SpeedButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
        {
            return;
        }

        var temp = EnsureWorkspace()?.Directory ?? Path.GetTempPath();

        new SpeedWindow(this, temp, _settings.SpeedResult, result =>
        {
            _settings.SpeedResult = result;
            SettingsStore.TrySave(_settings);
        }).ShowDialog();
    }

    // ------------------------------------------------------------------ バージョン情報 (#104)

    /// <summary>このアプリが何で、どの版なのかを出す。</summary>
    private void AboutButton_Click(object sender, RoutedEventArgs e)
        => new AboutDialog(this).ShowDialog();

    // ------------------------------------------------------------------ AI 連携の設定 (#24)

    /// <summary>いま設定されている AI の繋ぎ先。</summary>
    /// <remarks>
    /// 鍵は保存された形から戻す。別の PC や別の利用者では戻せないため、
    /// その場合は空として扱い、入れ直してもらう。
    /// </remarks>
    private AiOptions CurrentAiOptions => new(
        _settings.AiEndpoint,
        _settings.AiModel,
        DataProtection.Unprotect(_settings.AiApiKeyProtected) ?? string.Empty);

    /// <summary>AI の機能を出してよいか (#24)。</summary>
    /// <remarks>
    /// 繋ぎ先が揃っていなければ、AI の機能 (仕様書 10章) は画面に出さない。
    /// 押せるのに何も起きないボタンを作らないため (仕様書 10.4節)。
    /// </remarks>
    private bool AiConfigured => CurrentAiOptions.IsConfigured;

    private void AiSettingsItem_Click(object sender, RoutedEventArgs e)
    {
        var saved = _settings.AiApiKeyProtected;
        var options = CurrentAiOptions;

        // 鍵が保存されているのに戻せなかったときは、黙って空にせず理由を言う
        if (saved.Length > 0 && options.ApiKey.Length == 0)
        {
            MessageBox.Show(
                this, Strings.AiKeyLost, AppName,
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        var dialog = new AiSettingsDialog(this, options);
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var entered = dialog.Options;

        // 鍵を暗号化できなければ、設定を何も変えずに理由を出す (#524)。空で保存すると、保存できたように見えて鍵が消える
        if (!DataProtection.TryProtectForSaving(entered.ApiKey, out var storedKey))
        {
            StatusMessage.Text = Strings.AiNotSaved;
            MessageBox.Show(
                this, Strings.AiKeyNotProtected, AppName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.AiEndpoint = entered.Endpoint;
        _settings.AiModel = entered.Model;
        _settings.AiApiKeyProtected = storedKey;

        // 保存していないのに「保存しました」と出さない。次の起動で消えているため (#399)
        StatusMessage.Text = SettingsStore.TrySave(_settings) ? Strings.AiSaved
            : _settings.LoadProblem is not null ? Strings.AiNotSavedUnreadable
            : Strings.AiNotSaved;
    }

    // ------------------------------------------------------------ お手本からのルール推定 (#25)

    /// <summary>
    /// いま見ている書庫をお手本として、作り方の決まりを読み取らせる (仕様書 10.3節)。
    /// </summary>
    /// <remarks>
    /// **ここでは何も送らない。**送るかどうかはダイアログの中で、送るものを
    /// 見せた上で決めてもらう。読み取った決まりを確かめて直せるようにするのと、
    /// 別の書庫に当てて違反を探すのは、この先の段 (#26、#27)。
    /// </remarks>
    private void RuleLearnItem_Click(object sender, RoutedEventArgs e)
    {
        if (Tab is not { } tab)
        {
            return;
        }

        var dialog = new RuleLearnDialog(this, CurrentAiOptions, tab.Contents);
        dialog.ShowDialog();

        // 決まりが変わったかもしれない。当て直す (#27)
        ForgetAudits();
        EnsureAudit(tab);
        Navigate(tab.CurrentFolder);

        if (dialog.SavedCount > 0)
        {
            StatusMessage.Text = Strings.RuleKept(dialog.SavedCount);
        }
    }

    // ------------------------------------------------------ 決まりに合っているか見る (#27)

    /// <summary>
    /// 求められていて、まだ当てていなければ、保存した決まりを当てる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// **求められるまで当てない** (#91)。書庫を開く理由は中を見ることで、
    /// いつもルールを気にしているわけではない。開いただけで旗が立ち、
    /// ステータスバーが違反の数を言うのは、こちらが決めた頃合いでしかない。
    /// </para>
    /// <para>
    /// 求められたあとは、タブごとに1度だけでよい。書庫を読み直すか、決まりを
    /// 保存し直すまでは結果が変わらないため。切り替えのたびに数千件へ当て直さない。
    /// </para>
    /// </remarks>
    /// <returns>
    /// ルールのファイルを読めなかったときは、その理由 (#406)。当てなかったときと、読めたときは null。
    /// 読めずに落とした行の数 (#421)。当てなかったときは 0。
    /// </returns>
    private static (RuleLoadProblem? Problem, int Dropped) EnsureAudit(ArchiveTab tab)
    {
        if (!tab.AuditWanted || tab.AuditDone)
        {
            return (null, 0);
        }

        tab.Audit = RuleAudit.FromStore(tab.Contents, out var problem, out var dropped);
        tab.AuditDone = true;

        // ツリーにも印を付ける (#87)。絞られていればその項目だけ (#88)
        MarkTree(tab.Contents.Root, tab.Audit, tab.RuleMarks);
        return (problem, dropped);
    }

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
    /// <param name="only">
    /// 印を出す項目 (#88)。<see langword="null"/> なら合っていないもの全部。
    /// </param>
    /// <returns>このフォルダと、その配下にある違反を1件1行にしたもの。</returns>
    private static List<string> MarkTree(
        ArchiveFolder folder, RuleAudit? audit, ISet<string>? only)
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
                path, string.Join(" / ", rules.Select(RuleWords))));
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

    /// <summary>当てた結果をすべて捨てる。決まりが変わったときに呼ぶ。</summary>
    private void ForgetAudits()
    {
        foreach (var tab in _tabs)
        {
            tab.Audit = null;
            tab.AuditDone = false;

            // 印も落とす。当て直すまで、古い印を残さない (#87)
            MarkTree(tab.Contents.Root, null, null);
        }
    }

    /// <summary>
    /// ステータスバーに出す、開いている書庫の要約。
    /// </summary>
    /// <remarks>
    /// **旗は見ているフォルダの中しか出ない** (#27)。深いところにあるものは
    /// そこへ行くまで気付けないので、数だけはここで言う。件数のほうも残す。
    /// 決まりの話だけにすると、書庫そのものの大きさが読めなくなる。
    /// 調べられなかった決まりの数も言う (#178)。違反が無いのが、調べられなかった
    /// からなのかを、検査結果のウィンドウを閉じたあとも読めるようにする。
    /// </remarks>
    private string DescribeArchive(ArchiveContents contents, RuleAudit? audit)
    {
        var text = Strings.FileCount(contents.FileCount, DescribeLimits(contents));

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

    /// <summary>ツリーの説明に並べる違反の上限 (#88)。</summary>
    private const int TreeTipItems = 8;

    /// <summary>その項目が破っている決まりを、行に添える一言にする。</summary>
    private static string? DescribeBreaks(IReadOnlyList<ArchiveRule>? rules)
        => rules is null || rules.Count == 0
            ? null
            : Strings.RuleBreaksTooltip(string.Join(
                Environment.NewLine, rules.Select(RuleWords)));

    /// <summary>決まりを一言で書く。AI が説明を書いていなければ、種類と値で書く。</summary>
    private static string RuleWords(ArchiveRule rule)
        => rule.DescriptionText.Length > 0
            ? rule.DescriptionText
            : $"{rule.KindText}: {rule.Value}";

    /// <summary>保存した決まりを、いま見ている書庫に当てて結果を出す (#27)。</summary>
    /// <remarks>
    /// **押されたときは当て直す。**別のウィンドウで決まりを直しているかもしれないし、
    /// 設定ファイルを手で書き換えていることもある。
    /// </remarks>
    /// <summary>
    /// 「完了」から呼ぶ。読み直して当て直し、結果のウィンドウを入れ替える (#87)。
    /// </summary>
    /// <remarks>
    /// **ディスクから読み直す。**外のツールで直したかもしれないので、
    /// 手元に持っている中身をそのまま当て直しても意味がない。
    /// </remarks>
    private async Task RecheckAsync()
    {
        if (Contents is null || IsBusy)
        {
            return;
        }

        ForgetAudits();
        await ReloadArchiveAsync();

        if (Tab is { Audit: { } audit } tab && _ruleAudit is { } window)
        {
            window.ShowAudit(audit, tab.FilePath, tab.RuleMarks, reopen: false);
        }
    }

    /// <summary>
    /// 結果のウィンドウで「適用する」を押したら、ツリーの印を**自分で対処すると決めたものだけ**にする
    /// (#88、#166)。
    /// </summary>
    /// <remarks>
    /// 全部に印が出たままでは、どれを引き受けたのかが見えない。何も選ばずに適用したなら
    /// 印は残さない。**選ばなかったことも選択**で、後から見直すのはウィンドウを開き直せばよい。
    /// 以前は閉じたときに反映していたが、閉じるまで何も起きないので、効いたかどうかが
    /// 分からなかった (#165)。
    /// </remarks>
    private void ApplyRuleMarks(string archivePath, IReadOnlyCollection<string> handled)
    {
        var tab = _tabs.FirstOrDefault(t => string.Equals(
            t.FilePath, archivePath, StringComparison.OrdinalIgnoreCase));

        if (tab is null)
        {
            return;
        }

        tab.RuleMarks = new HashSet<string>(handled, StringComparer.OrdinalIgnoreCase);
        MarkTree(tab.Contents.Root, tab.Audit, tab.RuleMarks);

        // 一覧の印も同じ絞りで出す (#92)。片方だけ残っていては読めない
        if (ReferenceEquals(tab, Tab))
        {
            Navigate(tab.CurrentFolder);
        }
    }

    private void RuleAuditItem_Click(object sender, RoutedEventArgs e)
    {
        if (Tab is not { } tab)
        {
            return;
        }

        // ここで初めて、このタブで当てることを求められた (#91)
        tab.AuditWanted = true;
        tab.Audit = null;
        tab.AuditDone = false;

        // 絞った印はそのまま残す。「閉じる」は何も反映しない (#166) ので、
        // 開いただけで印が変わってはいけない。ウィンドウのチェックもこれに揃える
        var (problem, dropped) = EnsureAudit(tab);
        Navigate(tab.CurrentFolder);

        // 読めなかったときに「ルールが保存されていません」と出さない (#406)。
        // 知らせるのはメニューから求められたときだけ。タブの切り替えで当て直すたびには出さない
        if (problem is not null)
        {
            MessageBox.Show(
                this, Strings.RuleFileUnreadable(DataFolder.ForDisplay(problem.FilePath), DataFolder.ForDisplay(problem.KeptPath), problem.Failure, forApply: false),
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 読み込めない行しか無いときも「保存されていません」と出さない (#421)。ファイルにはルールがある
        if (tab.Audit is not { } audit)
        {
            StatusMessage.Text = dropped > 0 ? Strings.RuleAuditAllDropped(dropped) : Strings.RuleNoneSaved;
            return;
        }

        // 開いた時点では言っていないので、ここで言う (#91)。
        // 読み込めない行は当てていないので、違反が無くても全部を確かめたと思わせない (#421)
        if (!IsBusy)
        {
            StatusMessage.Text = DescribeArchive(tab.Contents, audit)
                + (dropped > 0 ? " / " + Strings.RuleAuditDroppedShort(dropped) : string.Empty);
        }

        if (_ruleAudit is { } opened)
        {
            opened.ShowAudit(audit, tab.FilePath, tab.RuleMarks, reopen: true);
            return;
        }

        var window = new RuleAuditWindow(
            this, audit, tab.FilePath, tab.RuleMarks, JumpToRulePath, ApplyRuleMarks,
            () => _ = RecheckAsync());

        window.Closed += (_, _) => _ruleAudit = null;
        _ruleAudit = window;
        window.Show();
    }

    /// <summary>言語を選び直す。設定に残し、その場で画面を貼り替える。</summary>
    private void LanguageItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string preference })
        {
            return;
        }

        _settings.Language = preference;
        SettingsStore.TrySave(_settings);

        Strings.Language = Strings.Resolve(preference);
        ApplyLanguage();
    }

    /// <summary>
    /// 画面の文字をいまの言語で入れ直す (#23)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// XAML には文言を書かず、起動時と言語の切り替え時にここでまとめて入れる。
    /// 一箇所に集めておけば、入れ忘れた部品は空欄になってすぐ分かる。
    /// </para>
    /// <para>
    /// 操作の結果としてその場で作る文字 (ステータスバーの経過など) はここに出てこない。
    /// あちらは表示するたびに <see cref="Strings"/> を読むため、次に出た時点で切り替わる。
    /// </para>
    /// </remarks>
    private void ApplyLanguage()
    {
        // ツールバーは絵だけになった (#102)。中身は XAML にあり、ここでは触らない。
        // **絵のボタンには必ず名前を入れる。**入れないと支援技術には記号のまま読まれ、
        // 画面を操作するテストからも見えなくなる。名前は字だったころの見出しをそのまま使う
        NameTool(OpenButton, Strings.Open, Strings.OpenTooltip);
        NameTool(RecentButton, Strings.RecentTooltip, Strings.RecentTooltip);
        NameTool(ExtractButton, Strings.Extract, Strings.ExtractTooltip);
        NameTool(AddButton, Strings.Add, Strings.AddTooltip);
        NameTool(PasswordButton, Strings.Password, Strings.PasswordTooltip);
        ShowSaveLabel(Tab?.Nest);
        NameTool(InspectButton, Strings.Inspect, Strings.InspectTooltip);
        NameTool(SplitButton, Strings.Split, Strings.SplitTooltip);
        NameTool(SfxButton, Strings.Sfx, Strings.SfxTooltip);
        NameTool(SpeedButton, Strings.Speed, Strings.SpeedTooltip);
        NameTool(AiButton, Strings.AiMenu, Strings.AiTooltip);
        NameTool(LanguageButton, Strings.LanguageMenu, Strings.LanguageTooltip);
        NameTool(AboutButton, Strings.AboutTitle, Strings.AboutTooltip);
        AiSettingsItem.Header = Strings.AiSettingsMenu;
        RuleLearnItem.Header = Strings.RuleMenu;
        RuleAuditItem.Header = Strings.RuleAuditMenu;

        LanguageAutoItem.Header = Strings.LanguageAuto;
        LanguageJapaneseItem.Header = Strings.LanguageJapanese;
        LanguageEnglishItem.Header = Strings.LanguageEnglish;
        UpdateLanguageChecks();

        // 記号だけのボタン。名前を入れておかないと、支援技術には記号のまま読まれる (#90)
        CrumbOverflow.ToolTip = Strings.LocationHidden;
        AutomationProperties.SetName(CrumbOverflow, Strings.LocationHidden);

        // 区切りに添えた名前は、並べたときの言語のまま残っている (#90)
        if (Tab is { Search.Length: > 0 } searching)
        {
            ShowSearchLocation(searching);
        }
        else if (Tab is { } here)
        {
            ShowLocation(here.CurrentFolder);
        }

        // 検索の欄 (#215)。空のときの案内は書庫の名前を含むので、タブに合わせて入れ直す
        ShowSearchBox(Tab);
        SearchClear.ToolTip = Strings.SearchClear;
        AutomationProperties.SetName(SearchClear, Strings.SearchClear);

        NameTool(BackButton, Strings.Back, Strings.BackTooltip);
        NameTool(ForwardButton, Strings.Forward, Strings.ForwardTooltip);
        NameTool(UpButton, Strings.Up, Strings.UpTooltip);

        NewTabButton.ToolTip = Strings.NewTabTooltip;
        AutomationProperties.SetName(NewTabButton, Strings.NewTabName);
        TabScrollBack.ToolTip = Strings.TabScrollBack;
        AutomationProperties.SetName(TabScrollBack, Strings.TabScrollBack);
        TabScrollForward.ToolTip = Strings.TabScrollForward;
        AutomationProperties.SetName(TabScrollForward, Strings.TabScrollForward);

        CancelButton.Content = Strings.Stop;

        NameColumn.Header = Strings.ColumnName;
        SizeColumn.Header = Strings.ColumnSize;
        CompressedColumn.Header = Strings.ColumnCompressed;
        RatioColumn.Header = Strings.ColumnRatio;
        DateColumn.Header = Strings.ColumnDate;
        LocationColumn.Header = Strings.ColumnLocation;

        OpenMenuItem.Header = Strings.MenuOpen;
        OpenInTabMenuItem.Header = Strings.MenuOpenInNewTab;
        NewArchiveFromSelectionMenuItem.Header = Strings.MenuNewArchiveFromSelection;
        HashMenuItem.Header = Strings.MenuHash;
        ArchiveHashMenuItem.Header = Strings.MenuHash;
        CommentMenuItem.Header = Strings.MenuComment;
        UndoMenuItem.Header = Strings.MenuUndo(Contents is { } shown ? _undoHistory.Peek(shown.FilePath) : null);
        CommentText.Text = Strings.CommentPresent;
        CommentButton.ToolTip = Strings.CommentPresentTooltip;
        AutomationProperties.SetName(CommentButton, Strings.CommentPresent);
        RenameMenuItem.Header = Strings.MenuRename;
        DeleteMenuItem.Header = Strings.MenuDelete;
        NewFolderMenuItem.Header = Strings.MenuNewFolder;
        SelectAllMenuItem.Header = Strings.MenuSelectAll;
        InvertSelectionMenuItem.Header = Strings.MenuInvertSelection;
        RefreshMenuItem.Header = Strings.MenuRefresh;
        ViewMenuItem.Header = Strings.ViewMenu;
        SortMenuItem.Header = Strings.SortMenu;
        TreeNewFolderMenuItem.Header = Strings.MenuNewFolder;
        TreeNewArchiveMenuItem.Header = Strings.MenuNewArchiveFromSelection;
        TreeHashMenuItem.Header = Strings.MenuHash;
        CloseTabMenuItem.Header = Strings.MenuCloseTab;
        CloseOtherTabsMenuItem.Header = Strings.MenuCloseOtherTabs;
        CloseTabsToRightMenuItem.Header = Strings.MenuCloseTabsToRight;
        TreeCommentMenuItem.Header = Strings.MenuComment;
        TreeRenameMenuItem.Header = Strings.MenuRename;
        TreeDeleteMenuItem.Header = Strings.MenuDelete;
        TreeRefreshMenuItem.Header = Strings.MenuRefresh;

        // ツリーと一覧の両方から使い回している説明 (#36、#20)
        if (Resources["SuspiciousPathTooltip"] is ToolTip { Content: TextBlock suspiciousText })
        {
            suspiciousText.Text = Strings.SuspiciousPathTooltip;
        }

        if (Resources["EncryptedTooltip"] is ToolTip { Content: TextBlock encryptedText })
        {
            encryptedText.Text = Strings.EncryptedTooltip;
        }

        // 束縛で出している文字は、変わったことを伝えないと入れ替わらない
        foreach (var tab in _tabs)
        {
            tab.NotifyLanguageChanged();

            // ツリーの印に添えた説明は、当てたときの言語のまま残っている (#88)
            MarkTree(tab.Contents.Root, tab.Audit, tab.RuleMarks);
        }

        foreach (var row in EntryList.Items.OfType<EntryRow>())
        {
            row.NotifyLanguageChanged();
        }

        // 検査結果は文言ではなく事柄の種類で持っているため、開いたままでも入れ替わる (#57)
        _inspection?.ApplyLanguage();
        _ruleAudit?.ApplyLanguage();

        // 処理中はその経過を消さない。終われば次の表示で切り替わる
        if (!IsBusy)
        {
            RefreshStatusTexts();
        }
    }

    /// <summary>設定メニューの印を、いまの選び方に合わせる。</summary>
    private void UpdateLanguageChecks()
    {
        var preference = _settings.Language?.ToLowerInvariant();

        LanguageJapaneseItem.IsChecked = preference == "ja";
        LanguageEnglishItem.IsChecked = preference == "en";

        // 知らない値が書かれていた場合も「OS に合わせる」の扱いにする
        LanguageAutoItem.IsChecked =
            !LanguageJapaneseItem.IsChecked && !LanguageEnglishItem.IsChecked;
    }

    /// <summary>ステータスバーの文字を、いまの状態から作り直す。</summary>
    private void RefreshStatusTexts()
    {
        if (Contents is not { } contents)
        {
            StatusMessage.Text = Strings.NoArchiveOpen;
            EmptyStateMessage.Text = Strings.NoArchiveOpen;
            SelectionInfo.Text = Strings.SelectionNone;
            TotalSizeInfo.Text = string.Empty;
            return;
        }

        StatusMessage.Text = DescribeArchive(contents, Tab?.Audit);
        TotalSizeInfo.Text = Strings.TotalSize(
            contents.TotalLength, contents.TotalCompressedLength);
        SuspiciousWarningText.Text = Strings.SuspiciousCount(contents.SuspiciousCount);
        EmptyStateMessage.Text = Strings.EmptyFolder;
        UpdateSelectionInfo();
    }

    // ------------------------------------------------------------------ 見た目の調整

    /// <summary>
    /// ツールバー右端のオーバーフロー用矢印を、畳まれた項目があるときだけ出す。
    /// </summary>
    /// <remarks>
    /// WPF の ToolBar は入りきらない項目を畳むための領域を常に確保するため、
    /// 何も畳まれていなくても矢印が表示されてしまう。かといって消したままにすると、
    /// ウィンドウを狭めたときや文字の長い言語 (#23) で項目がはみ出したときに、
    /// 畳まれたボタンへ手が届かなくなる。畳まれた項目の有無に結び付ける。
    /// </remarks>
    private void ToolBar_Loaded(object sender, RoutedEventArgs e)
    {
        var toolBar = (ToolBar)sender;

        if (toolBar.Template.FindName("OverflowGrid", toolBar) is FrameworkElement overflowGrid)
        {
            overflowGrid.SetBinding(
                VisibilityProperty,
                new System.Windows.Data.Binding(nameof(ToolBar.HasOverflowItems))
                {
                    Source = toolBar,
                    Converter = new BooleanToVisibilityConverter(),
                });
        }

        if (toolBar.Template.FindName("MainPanelBorder", toolBar) is FrameworkElement mainPanelBorder)
        {
            mainPanelBorder.Margin = new Thickness(0);
        }
    }
}
