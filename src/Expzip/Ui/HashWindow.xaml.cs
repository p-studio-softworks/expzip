using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Ui;

/// <summary>
/// ファイルのハッシュ値を出すウィンドウ (#259)。配布元が公開している値と照らし合わせる。
/// </summary>
/// <remarks>
/// <para>
/// 開くとすぐに計算を始める。大きなファイルでは時間がかかるので、進み具合を出し、
/// 閉じれば中断する。
/// </para>
/// <para>
/// 選んだファイルのほかに、書庫ファイルそのものの値も出す (#283)。選んだファイルと混ぜず、一覧の下の別の欄に出す。
/// 混ぜると、選んだより多くのファイルを計算したように見える。計算は最後にする。
/// 書庫ファイルの値は書庫を全部読まないと出ず、大きな書庫では時間がかかる。欲しい値が出たら閉じれば止まる。
/// </para>
/// <para>
/// 閉じるまで本体を触れないようにしてある (ShowDialog)。計算しているのは書庫の中身か
/// 書庫そのもので、計算の途中で書庫を書き換えられると、どちらの中身の値なのか分からなくなるため。
/// </para>
/// </remarks>
// WPF が作る相方の宣言に合わせて public にしてある。受け渡す型は internal のままにしたいので、
// それらを受け渡す所だけ internal にする
public partial class HashWindow : Window
{
    private readonly string _title;
    private readonly HashComputation _computation;
    private readonly ObservableCollection<HashRow> _rows = [];
    private readonly ObservableCollection<HashRow> _archiveRows = [];
    private readonly List<(HashTarget Target, FileHashes Hashes)> _done = [];
    private readonly CancellationTokenSource _cancellation = new();

    private bool _running;

    /// <param name="owner">本体のウィンドウ。</param>
    /// <param name="archivePath">書庫ファイル。名前をタイトルに出し、ファイルそのものの値も計算する。</param>
    /// <param name="targets">書庫の中で計算するファイル。数と大きさを進み具合に使う。</param>
    /// <param name="source">
    /// 書庫の中で計算するファイルの中身を渡すもの。<see langword="null"/> なら書庫ファイルだけを計算する。
    /// </param>
    internal HashWindow(Window owner, string archivePath, IReadOnlyList<HashTarget> targets, HashSource? source)
    {
        InitializeComponent();

        Owner = owner;
        _computation = new HashComputation(archivePath, targets, source);
        _title = _computation.ArchiveName;

        HashList.ItemsSource = _rows;
        ArchiveList.ItemsSource = _archiveRows;
        foreach (var list in new[] { HashList, ArchiveList })
        {
            list.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => CopySelection()));
        }

        // 選んだものが無ければ、書庫ファイルの欄だけを上に出す
        if (targets.Count == 0)
        {
            HashList.Visibility = Visibility.Collapsed;
            Grid.SetRow(ArchivePanel, 0);
            ArchivePanel.VerticalAlignment = VerticalAlignment.Top;
            ArchivePanel.BorderThickness = new Thickness(0);
        }

        ApplyLanguage();

        Loaded += async (_, _) => await ComputeAsync();
        Closing += (_, _) => _cancellation.Cancel();
    }

    /// <summary>文字をいまの言語で入れ直す (#23)。</summary>
    internal void ApplyLanguage()
    {
        Title = Strings.HashTitle(_title);
        NameColumn.Header = Strings.HashColumnName;
        KindColumn.Header = Strings.HashColumnKind;
        ValueColumn.Header = Strings.HashColumnValue;
        ArchiveKindColumn.Header = Strings.HashColumnKind;
        ArchiveValueColumn.Header = Strings.HashColumnValue;
        ArchiveHeading.Text = Strings.HashArchiveHeading(_title);
        CompareLabel.Text = Strings.HashCompareLabel;
        CompareBox.ToolTip = Strings.HashCompareTooltip;
        AutomationProperties.SetName(CompareBox, Strings.HashCompareLabel.TrimEnd(':', '：'));
        CopyButton.Content = Strings.HashCopy;
        CopyButton.ToolTip = Strings.HashCopyTooltip;
        CloseButton.Content = Strings.HashClose;
    }

    /// <summary>1 個ずつ読んで計算し、できたものから一覧に足す。</summary>
    /// <remarks>
    /// 読むのは裏で、書庫の読み方に任せて順に進める (#265)。計算の繰り返しは <see cref="HashComputation"/> が受け持ち、
    /// 結果は 1 個ずつ画面へ渡す。
    /// </remarks>
    private async Task ComputeAsync()
    {
        _running = true;

        long read = 0;
        var token = _cancellation.Token;

        // 読んだ量は計算の側から届く。画面へは Progress で渡す
        var reports = new HashReports(
            new Progress<long>(bytes =>
            {
                read += bytes;
                ComputeProgress.Value = _computation.Fraction(read);
            }),
            new Progress<int>(done => Headline.Text = _computation.Computing(done)),
            new Progress<HashResult>(result =>
            {
                // 書庫ファイルは選んだファイルと混ぜず、下の欄に出す (#283)
                var rows = _computation.IsArchive(result.Target) ? _archiveRows : _rows;

                if (result.Hashes is { } hashes)
                {
                    _done.Add((result.Target, hashes));
                }

                foreach (var row in HashFlow.Rows(result))
                {
                    rows.Add(row);
                }

                UpdateMatch();
            }));

        try
        {
            _computation.Start(reports);

            if (_computation.HasContents)
            {
                await Task.Run(() => _computation.ComputeContents(reports, token), token);
            }

            // 書庫ファイルそのもの (#283)
            Headline.Text = Strings.HashComputingArchive;
            await Task.Run(() => _computation.ComputeArchive(reports, token), token);

            Headline.Text = _computation.DoneHeadline();
        }
        catch (OperationCanceledException)
        {
            // 閉じたときにも来る。閉じた後の画面は触らない
            if (IsLoaded)
            {
                Headline.Text = Strings.HashCancelled;
            }
        }
        finally
        {
            _running = false;
        }

        if (IsLoaded)
        {
            // 終わったら進み具合は要らない。満ちた帯が残ると、まだ何かしているように見える
            ComputeProgress.Visibility = Visibility.Collapsed;
            UpdateMatch();
        }
    }

    private void CompareBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateMatch();

    /// <summary>照らし合わせる欄の値と一致するものを探し、あれば選ぶ。</summary>
    /// <remarks>一致したかの判断と文は <see cref="HashFlow.Match"/> が決める。色と印、選ぶことは画面が受け持つ。</remarks>
    private void UpdateMatch()
    {
        var match = HashFlow.Match(CompareBox.Text, _done, _running);

        switch (match.State)
        {
            case HashMatchState.Empty:
                ShowResult(string.Empty, match.Message, null);
                return;

            case HashMatchState.NotHex:
                ShowResult("", match.Message, "CautionBrush");
                return;

            case HashMatchState.Matched:
                var target = match.Target!;
                var (list, rows) = _computation.IsArchive(target) ? (ArchiveList, _archiveRows) : (HashList, _rows);
                var row = rows.FirstOrDefault(r => r.Name == target.Name && r.Kind == match.KindName);
                if (row is not null)
                {
                    list.SelectedItem = row;
                    list.ScrollIntoView(row);
                }

                ShowResult("", match.Message, "EncryptedBrush");
                return;
        }

        // 一致しないことは、色だけでなく印と言葉でも出す (#119)
        ShowResult(
            "",
            match.Message,
            match.State == HashMatchState.NoMatchYet ? null : "WarningBrush");
    }

    /// <summary>
    /// 照らし合わせの結果を出す。色は**名前で参照させる** (#122)。ハイコントラストでは付けない (#121)。
    /// </summary>
    private void ShowResult(string glyph, string message, string? accentKey)
    {
        CompareGlyph.Text = glyph;
        CompareResult.Text = message;

        foreach (var text in new[] { CompareGlyph, CompareResult })
        {
            if (accentKey is not null && Theme.Instance.UseAccentColors)
            {
                text.SetResourceReference(ForegroundProperty, accentKey);
            }
            else
            {
                text.ClearValue(ForegroundProperty);
            }
        }
    }

    /// <summary>
    /// 行を選べるのは、選んだファイルの一覧か書庫ファイルの欄のどちらか一方だけ (#283)。
    /// 両方で選べると、「コピー」でどちらを写すのかが分からない。
    /// </summary>
    private void HashList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView { SelectedItems.Count: > 0 } list)
        {
            (ReferenceEquals(list, HashList) ? ArchiveList : HashList).UnselectAll();
        }

        CopyButton.IsEnabled = HashList.SelectedItems.Count > 0 || ArchiveList.SelectedItems.Count > 0;
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => CopySelection();

    /// <summary>選んだ行の値を写す。写す文は <see cref="HashFlow.CopyText"/> が決める。</summary>
    private void CopySelection()
    {
        var (list, all) = ArchiveList.SelectedItems.Count > 0 ? (ArchiveList, _archiveRows) : (HashList, _rows);
        var rows = list.SelectedItems.OfType<HashRow>().OrderBy(all.IndexOf).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var text = HashFlow.CopyText(rows);

        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // ほかのアプリがクリップボードを掴んでいる。もう一度押せば済む
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
