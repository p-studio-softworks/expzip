using Expzip.Ai;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ルールの検査結果のウィンドウの流れ (#27、仕様書 10.3節の4)。見出しと断りの文、一覧の行、「修正する」の印、適用のあとの文を決める。
/// </summary>
/// <remarks>
/// <para>
/// 画面に依存しない。ルールを当てるのは <see cref="RuleAudit"/>。
/// 印の形と色、一覧の選択、本体のツリーへの反映、書庫の読み直し、ダイアログは画面が受け持つ。
/// </para>
/// <para>
/// **「必ずある」はずのものが無い場合は、指させる項目が無い。**本体の一覧には印を
/// 付けられないため、ここでだけ出す。印が付かないことを「問題なし」と読ませない。
/// </para>
/// </remarks>
internal sealed class RuleAuditFlow
{
    /// <summary>
    /// 合っていないものを一度に並べる上限。
    /// </summary>
    /// <remarks>
    /// 拡張子ひとつの決まりが数千件に当たることがある。全部並べても読めないうえ、
    /// ウィンドウが固まる。切ったことは要約に書く。黙って切ると、直したのに減らない、
    /// という読み違いを生む。
    /// </remarks>
    public const int MaxRows = 500;

    private RuleAudit _audit;

    /// <summary>自分で対処すると印を付けたもの。行の並べ直しをまたいで覚える。</summary>
    private HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 最後に反映した印 (#166)。これと違えば、閉じる前に尋ねる。
    /// 触ったかどうかではなく中身で比べる。付けて外しただけなら尋ねない。
    /// </summary>
    private HashSet<string> _applied = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 次に行を作るときに、直す相手のある行すべてにチェックを入れるか (#179)。
    /// 本体がまだ印を絞っていないときに立てる。
    /// </summary>
    private bool _checkAll;

    /// <summary>「適用する」を押して、当て直しの結果を待っているか。</summary>
    private bool _waiting;

    /// <param name="audit">出す結果。</param>
    /// <param name="archivePath">当てた書庫。</param>
    /// <param name="marks">いま本体で印を絞っている項目。絞っていなければ <see langword="null"/>。</param>
    public RuleAuditFlow(RuleAudit audit, string archivePath, IEnumerable<string>? marks)
    {
        _audit = audit;
        ArchivePath = archivePath;
        TakeMarks(marks);
    }

    /// <summary>いま出している結果の書庫。</summary>
    public string ArchivePath { get; private set; }

    /// <summary>「修正する」の印を付けた項目。本体のツリーと一覧の印を、これだけに絞る (#88、#166)。</summary>
    public IReadOnlyCollection<string> Handled => _handled;

    /// <summary>並べた行。<see cref="BuildRows"/> で作り直す。</summary>
    public IReadOnlyList<RuleAuditRow> Rows { get; private set; } = [];

    /// <summary>新しい結果に差し替える。</summary>
    /// <param name="audit">出す結果。</param>
    /// <param name="archivePath">当てた書庫。</param>
    /// <param name="marks">本体で印を絞っている項目。絞っていなければ <see langword="null"/>。</param>
    /// <param name="reopen">
    /// 開き直したか。開き直したときは本体の印からチェックを取り直す。当て直しの結果を
    /// 出すときは、別の書庫に替わったときを除いて、いまのチェックを残す。
    /// </param>
    public void Show(RuleAudit audit, string archivePath, IEnumerable<string>? marks, bool reopen)
    {
        if (reopen || !string.Equals(archivePath, ArchivePath, StringComparison.OrdinalIgnoreCase))
        {
            TakeMarks(marks);
        }

        _audit = audit;
        ArchivePath = archivePath;
    }

    /// <summary>本体で絞っている印を、チェックの初めの状態にする (#166)。</summary>
    /// <remarks>
    /// 「閉じる」は何も反映しないので、開いたときのチェックは本体の印と揃えておく。
    /// 揃っていないと、開いて閉じただけで印が変わったように見える。
    /// **まだ絞っていなければ、本体では合っていないもの全部に印が出ている。**そのときは
    /// 直す相手のある行すべてにチェックを入れる (#179)。空で始めていたため、
    /// 「チェックを入れて適用すると印が付く」と読めてしまっていた。
    /// 行はまだ作っていないので、ここでは覚えておくだけにして <see cref="BuildRows"/> で入れる。
    /// </remarks>
    private void TakeMarks(IEnumerable<string>? marks)
    {
        _checkAll = marks is null;
        _handled = new HashSet<string>(marks ?? [], StringComparer.OrdinalIgnoreCase);
        RememberApplied();
    }

    private void RememberApplied() => _applied = new HashSet<string>(_handled, StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ 要約

    /// <summary>合っていないものが 1 つも無いか。無ければ、印を付ける相手も、確かめ直すものも無い。</summary>
    public bool Clean => _audit.Clean;

    /// <summary>見出し。</summary>
    public string Headline => Clean
        ? Strings.RuleAuditClean
        : Strings.RuleAuditFound(_audit.BrokenCount, _audit.Unmet.Count);

    /// <summary>
    /// 見出しのすぐ下に出す断り。調べられなかったルール (#178) と、時間切れで一部を調べられなかったルール (#519)。
    /// どちらも無ければ空。
    /// </summary>
    public string Notice
    {
        get
        {
            var lines = new List<string>();
            if (_audit.Skipped.Count > 0)
            {
                lines.Add(Strings.RuleAuditSkipped(_audit.Skipped.Count, _audit.RuleCount));
            }

            if (_audit.TimedOut.Count > 0)
            {
                lines.Add(Strings.RuleAuditTimedOut(_audit.TimedOut.Count));
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>どの決まりを、いつ、どの書庫から作ったものを当てたか。</summary>
    public string Source => Strings.RuleAuditSource(_audit.RuleCount, _audit.LearnedFrom, _audit.LearnedAt);

    /// <summary>多すぎて並べなかったことの断り。全部並べていれば空。<see cref="BuildRows"/> で決まる。</summary>
    public string TrimmedNotice { get; private set; } = string.Empty;

    // ------------------------------------------------------------------ 行

    /// <summary>いまの結果と言語で行を作り直す。付けた印は残す (#87)。</summary>
    public IReadOnlyList<RuleAuditRow> BuildRows()
    {
        var rows = new List<RuleAuditRow>();

        // 「必ずある」はずのものが無いほうを先に出す。指させる項目が無く、
        // 一覧の旗では気付けないため
        foreach (var rule in _audit.Unmet)
        {
            rows.Add(new RuleAuditRow
            {
                Marks = _handled,
                Kind = RuleAuditRowKind.Missing,
                KindText = Strings.RuleMissing,
                Target = rule.Value,
                Message = Describe(rule),
            });
        }

        foreach (var (path, rules) in _audit.Broken.OrderBy(
            static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (rows.Count >= MaxRows)
            {
                break;
            }

            rows.Add(new RuleAuditRow
            {
                Marks = _handled,
                Kind = RuleAuditRowKind.Broken,
                KindText = rules[0].KindText,
                KindHint = rules[0].KindHint,
                Target = path,
                Message = string.Join(" / ", rules.Select(Describe)),
                Path = path,
            });
        }

        var trimmed = _audit.Unmet.Count + _audit.Broken.Count - rows.Count;
        TrimmedNotice = trimmed > 0 ? Strings.RuleAuditTrimmed(trimmed) : string.Empty;

        if (rows.Count == 0)
        {
            rows.Add(new RuleAuditRow
            {
                Marks = _handled,
                Kind = RuleAuditRowKind.Clean,
                KindText = string.Empty,
                Target = string.Empty,
                Message = Strings.RuleAuditClean,
            });
        }

        // 当てはまる場所が無く、調べられなかったものは最後に並べる (#178)。
        // 違反ではないので、直す印は付けさせない。場所の列には、
        // ルールがどこを見るつもりだったかを出す
        rows.AddRange(_audit.Skipped.Select(rule => NotChecked(rule, RuleAuditRowKind.NoPlace, Strings.RuleNoPlace)));

        // 時間切れで一部を調べられなかったものも、同じ形で最後に並べる (#519)
        rows.AddRange(_audit.TimedOut.Select(rule => NotChecked(rule, RuleAuditRowKind.PartlyChecked, Strings.RulePartlyChecked)));

        // 本体が合っていないもの全部に印を出しているなら、チェックも全部に入れる (#179)。
        // 反映済みとしても覚え、開いて閉じただけでは尋ねない。
        // 多すぎて並べなかったものも入れる。行から取ると、そのまま適用したときに印が消える
        if (_checkAll)
        {
            _checkAll = false;
            _handled.UnionWith(_audit.Unmet.Select(static rule => rule.Value));
            _handled.UnionWith(_audit.Broken.Keys);
            RememberApplied();
        }

        // 並べ直しても、付けた印は残す (#87)
        foreach (var row in rows.Where(static row => row.CanHandle))
        {
            row.Handled = _handled.Contains(row.Target);
        }

        Rows = rows;
        return rows;
    }

    private RuleAuditRow NotChecked(ArchiveRule rule, RuleAuditRowKind kind, string kindText) => new()
    {
        Marks = _handled,
        Kind = kind,
        KindText = kindText,
        Target = rule.WhereText,
        Message = Describe(rule),
    };

    /// <summary>決まりを一言で書く。AI が説明を書いていなければ、種類と値で書く。</summary>
    public static string Describe(ArchiveRule rule)
        => rule.DescriptionText.Length > 0
            ? rule.DescriptionText
            : $"{rule.KindText}: {rule.Value}";

    // ------------------------------------------------------------------ 適用 (#87、#166)

    /// <summary>
    /// 印を本体に反映したあとに呼ぶ。反映済みとして覚え、次に行を作り直したあとで、どうなったかを言えるようにする。
    /// </summary>
    public void BeginRecheck()
    {
        RememberApplied();
        _waiting = true;
    }

    /// <summary>
    /// 当て直しの結果を待っていたなら、印を付けたものがどうなったかを言う。待っていなければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// <see cref="BuildRows"/> のあとに呼ぶ。**確かめずに印を消さない。**消してしまうと、
    /// 直したつもりで直せていないことに気付けない。書庫を読み直して当て直し、その結果で言う。
    /// </remarks>
    public string? ConcludeRecheck()
    {
        if (!_waiting)
        {
            return null;
        }

        _waiting = false;

        if (_handled.Count == 0)
        {
            return Strings.RuleAuditAppliedNone;
        }

        var marked = _handled.Count;

        // まだ残っているもの。印を付けたのに直っていない
        var left = _handled.Count(Still);

        // 直ったものは、もう覚えておく必要がない
        _handled.RemoveWhere(target => !Still(target));
        RememberApplied();

        return left == marked
            ? Strings.RuleAuditAppliedMarks(marked)
            : left == 0 ? Strings.RuleDoneAll : Strings.RuleDoneLeft(left);
    }

    /// <summary>その項目が、いまも合っていないままか。</summary>
    /// <remarks>
    /// **並べた行ではなく、当てた結果で確かめる。**行は <see cref="MaxRows"/> で切るので、
    /// 行で確かめると、並べなかったものを直ったと数え、印も忘れてしまう。
    /// </remarks>
    private bool Still(string target)
        => _audit.Broken.ContainsKey(target)
            || _audit.Unmet.Any(rule => string.Equals(rule.Value, target, StringComparison.OrdinalIgnoreCase));

    /// <summary>適用していない印があり、閉じる前に尋ねるか (#166)。</summary>
    public bool AsksBeforeClosing => !_handled.SetEquals(_applied);
}

/// <summary>ルールの検査結果の行の種類。画面はこれで印の形と色を決める。</summary>
internal enum RuleAuditRowKind
{
    /// <summary>「必ずある」はずのものが無い。</summary>
    Missing,

    /// <summary>決まりに合っていない項目。</summary>
    Broken,

    /// <summary>合っていないものが無かった。</summary>
    Clean,

    /// <summary>当てはまる場所が無く、調べられなかった (#178)。</summary>
    NoPlace,

    /// <summary>時間切れで、一部の項目を調べられなかった (#519)。</summary>
    PartlyChecked,
}

/// <summary>ルールの検査結果の一覧の 1 行。</summary>
internal sealed class RuleAuditRow
{
    private bool _handled;

    /// <summary>この行の印を覚えておく先。<see cref="RuleAuditFlow"/> が持っている入れ物。</summary>
    public required HashSet<string> Marks { get; init; }

    public required RuleAuditRowKind Kind { get; init; }

    /// <summary>自分で対処すると印を付けたか (#87)。</summary>
    public bool Handled
    {
        get => _handled;
        set
        {
            _handled = value;

            if (value)
            {
                Marks.Add(Target);
            }
            else
            {
                Marks.Remove(Target);
            }
        }
    }

    /// <summary>
    /// 「修正する」の印を付けられるか (#178)。問題が無かった行と、
    /// 調べられなかった行には、直す相手が無い。
    /// </summary>
    public bool CanHandle => Kind is RuleAuditRowKind.Missing or RuleAuditRowKind.Broken;

    public required string KindText { get; init; }

    /// <summary>種類に添える説明 (#177)。無ければ <see langword="null"/>。</summary>
    public string? KindHint { get; init; }

    public required string Target { get; init; }

    public required string Message { get; init; }

    /// <summary>飛び先の書庫内パス。飛べない行では <see langword="null"/>。</summary>
    public string? Path { get; init; }

    /// <summary>
    /// 支援技術が読むこの行の名前 (#109)。問題が無かった行は内容だけになる。
    /// </summary>
    public string RowName => Strings.FindingRowName(KindText, Target, Message);
}
