using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Expzip.Localization;

namespace Expzip.Ui;

/// <summary>
/// パスワード付き書庫の合言葉を尋ねる小さなダイアログ (#20)。
/// </summary>
/// <remarks>
/// 名前の変更 (#15) と違い、ここはダイアログにする。伏せ字での入力が要るうえ、
/// 一覧の行に紐づく操作ではないため。
/// </remarks>
internal sealed class PasswordDialog : Window
{
    /// <summary>これより短いパスワードを付けようとしたら、推測されやすいと知らせる (#527)。</summary>
    internal const int ShortLength = 8;

    private readonly PasswordBox _input;

    /// <summary>これから付けるパスワードを、確認のためにもう一度入力する欄 (#527)。尋ねるだけのときは無い。</summary>
    private readonly PasswordBox? _confirm;

    /// <summary>パスワードが短いときの知らせ (#527)。</summary>
    private readonly TextBlock? _shortNote;

    /// <summary>2 つの欄が一致しないときの知らせ (#527)。</summary>
    private readonly TextBlock? _mismatchNote;

    private readonly bool _allowEmpty;

    /// <summary>取り出しや書き換えのために、いまの合言葉を尋ねる。</summary>
    /// <param name="cannotTellDamage">
    /// 前の確かめで、パスワードの間違いと書庫の壊れを見分けられなかったか (7z と、確かめの値の無い RAR、#365)。
    /// 尋ね直すときに、壊れている見込みも言う。
    /// </param>
    /// <param name="maxLength">
    /// 入力できる長さの上限 (#365)。7z と RAR が持つ。<see langword="null"/> なら限らない (ZIP)。
    /// </param>
    /// <param name="rar4UnsupportedPassword">
    /// 前の確かめが、RAR4 の書庫を、ASCII 以外の文字を含むパスワードか 29 文字以上のパスワードで確かめて合わなかったか (#365、#547)。
    /// 尋ね直すときに、対応していないと言う。
    /// </param>
    public static PasswordDialog Ask(
        Window owner, string archiveName, bool retry, bool cannotTellDamage = false, int? maxLength = null,
        bool rar4UnsupportedPassword = false)
        => new(owner, !retry
            ? Strings.AskPassword(archiveName)
            : rar4UnsupportedPassword
            ? Strings.AskPasswordAgainRar4Unsupported(archiveName)
            : cannotTellDamage
            ? Strings.AskPasswordAgainOrDamaged(archiveName)
            : Strings.AskPasswordAgain(archiveName), allowEmpty: false, maxLength: maxLength);

    /// <summary>
    /// これから付けるパスワードを尋ねる (#63)。空のまま確定でき、その場合は外す意味になる。
    /// 打ち間違えたまま付けると中身を展開できなくなるので、もう一度入力してもらう (#527)。
    /// </summary>
    public static PasswordDialog Change(Window owner, string message)
        => new(owner, message, allowEmpty: true, confirm: true);

    private PasswordDialog(Window owner, string message, bool allowEmpty, bool confirm = false, int? maxLength = null)
    {
        _allowEmpty = allowEmpty;
        Owner = owner;
        Title = Strings.PasswordDialogTitle;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        Width = 420;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        // 0 は限らない意味 (PasswordBox の初めの値)
        _input = new PasswordBox
        {
            Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(4, 3, 4, 3), MaxLength = maxLength ?? 0,
        };
        _input.KeyDown += OnInputKeyDown;

        var caption = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
        };

        // 高さは決め打ちしない。Fluent のボタンは余白を持ち、ハイコントラストでは枠も太くなるので、
        // 26 に固定すると字の下が切れていた。幅も最小の幅だけ決め、長い字は字に合わせて広がる
        // (ルールの推定のウィンドウ #145 と同じ決め方)
        var ok = new Button
        {
            Content = Strings.PasswordOk,
            IsDefault = true,
            MinWidth = 88,
            Margin = new Thickness(0, 0, 8, 0),
        };

        ok.Click += (_, _) => Close(true);

        var cancel = new Button
        {
            Content = Strings.PasswordCancel,
            IsCancel = true,
            MinWidth = 88,
        };

        cancel.Click += (_, _) => Close(false);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };

        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var layout = new StackPanel { Margin = new Thickness(16) };
        layout.Children.Add(caption);
        layout.Children.Add(_input);

        if (confirm)
        {
            // 知らせの文字の色は決めない。暗い表示やハイコントラストでも、ふつうの文字と同じく読める (仕様書 4.9節)
            _shortNote = new TextBlock
            {
                Text = Strings.PasswordShortWarning(ShortLength),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(_shortNote, "PasswordShortNote");

            var confirmCaption = new TextBlock
            {
                Text = Strings.PasswordConfirmPrompt,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0),
            };

            var confirmBox = new PasswordBox { Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(4, 3, 4, 3) };
            confirmBox.KeyDown += OnConfirmKeyDown;
            AutomationProperties.SetAutomationId(confirmBox, "PasswordConfirm");
            AutomationProperties.SetLabeledBy(confirmBox, confirmCaption);
            _confirm = confirmBox;

            var mismatch = new TextBlock
            {
                Text = Strings.PasswordMismatch,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(mismatch, "PasswordMismatchNote");
            _mismatchNote = mismatch;

            // 打ち直し始めたら、一致しないという知らせは引っ込める
            _input.PasswordChanged += (_, _) => ShowNotes();
            confirmBox.PasswordChanged += (_, _) =>
            {
                if (confirmBox.Password.Length > 0)
                {
                    mismatch.Visibility = Visibility.Collapsed;
                }
            };

            layout.Children.Add(_shortNote);
            layout.Children.Add(confirmCaption);
            layout.Children.Add(confirmBox);
            layout.Children.Add(mismatch);
        }

        layout.Children.Add(buttons);
        Content = layout;

        // 開いた時点で入力できる状態にする。ここで打ち始められないと二度手間になる
        Loaded += (_, _) => _input.Focus();
    }

    /// <summary>入力された合言葉。取り消された場合は <see langword="null"/>。</summary>
    public string? Password { get; private set; }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;

        // 確認の欄があれば、そちらへ移る。1 つ目の欄の Enter で、確かめずに閉じない (#527)
        if (_confirm is not null)
        {
            _confirm.Focus();
            return;
        }

        Close(true);
    }

    private void OnConfirmKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        Close(true);
    }

    /// <summary>短いパスワードの知らせを、入力に合わせて出し入れする (#527)。</summary>
    /// <remarks>空はパスワードを外す意味なので、短いとは言わない。</remarks>
    private void ShowNotes()
    {
        if (_shortNote is null)
        {
            return;
        }

        var length = _input.Password.Length;
        _shortNote.Visibility = length is > 0 and < ShortLength ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Close(bool accepted)
    {
        // 2 つの欄が一致しなければ閉じない。確認の欄を空にして、そこからもう一度入力してもらう (#527)
        if (accepted && _confirm is not null && _mismatchNote is not null
            && !string.Equals(_input.Password, _confirm.Password, StringComparison.Ordinal))
        {
            _confirm.Clear();
            _mismatchNote.Visibility = Visibility.Visible;
            _confirm.Focus();
            return;
        }

        Password = accepted && (_allowEmpty || _input.Password.Length > 0) ? _input.Password : null;
        DialogResult = accepted && Password is not null;
        Close();
    }
}
