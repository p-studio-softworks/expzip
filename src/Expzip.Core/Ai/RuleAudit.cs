using Expzip.Archives;

namespace Expzip.Ai;

/// <summary>
/// 保存した決まりを、いま開いている書庫に当てた結果 (#27、仕様書 10.3節の4)。
/// </summary>
/// <remarks>
/// <para>
/// **AI は使わない。**当てはめは <see cref="RuleChecker"/> が決まった手順で行う
/// (#25)。ここでやるのは、当てた結果を**画面から引きやすい形に並べ替える**こと。
/// 一覧は項目ごとに「この項目は決まりに合っているか」を知りたいので、
/// 決まりごとの結果を項目ごとに引き直す。
/// </para>
/// <para>
/// **外した決まりは当てない** (#26)。使わないことにしたものを当てると、
/// 外した意味が無くなる。
/// </para>
/// <para>
/// **「必ずある」が無い場合は、指させる項目が無い。**一覧に印を付けられないため、
/// 別に持って報告のほうで出す。印が付かないことを「問題なし」と読ませない。
/// </para>
/// <para>
/// **当てはまる場所が無かった決まりも別に持つ** (#178)。違反には数えないが、
/// 黙って飛ばすと、調べて問題が無かったのか、調べられなかったのかが分からない。
/// 別の作りの書庫に当てると、ほとんどの決まりがここに来る。
/// </para>
/// <para>
/// **正規表現が時間切れになった決まりも別に持つ** (#519)。違反には数えないが、
/// 守られていても全部を確かめたとは言えない。当てはまる場所が無かったのとは
/// 理由が違うので、<see cref="Skipped"/> とは混ぜない。
/// </para>
/// </remarks>
internal sealed class RuleAudit
{
    private RuleAudit(
        string learnedFrom,
        DateTimeOffset learnedAt,
        IReadOnlyList<RuleResult> results,
        Dictionary<string, List<ArchiveRule>> broken,
        List<ArchiveRule> unmet,
        List<ArchiveRule> skipped,
        List<ArchiveRule> timedOut)
    {
        LearnedFrom = learnedFrom;
        LearnedAt = learnedAt;
        Results = results;
        Broken = broken;
        Unmet = unmet;
        Skipped = skipped;
        TimedOut = timedOut;
    }

    /// <summary>お手本にした書庫の名前。</summary>
    public string LearnedFrom { get; }

    /// <summary>決まりを保存した日時。</summary>
    public DateTimeOffset LearnedAt { get; }

    /// <summary>当てた決まりごとの結果。報告に出す。</summary>
    public IReadOnlyList<RuleResult> Results { get; }

    /// <summary>決まりに合っていない項目。書庫内パスから、破っている決まりを引く。</summary>
    public IReadOnlyDictionary<string, List<ArchiveRule>> Broken { get; }

    /// <summary>「必ずある」はずのものが無かった決まり。指させる項目が無い。</summary>
    public IReadOnlyList<ArchiveRule> Unmet { get; }

    /// <summary>
    /// 当てはまる場所が無く、調べられなかった決まり (#178)。違反には数えない。
    /// </summary>
    public IReadOnlyList<ArchiveRule> Skipped { get; }

    /// <summary>
    /// 正規表現が時間切れになり、一部の項目を調べられなかった決まり (#519)。
    /// 時間切れの項目は違反に数えない。ほかの項目の違反はそのまま出す。
    /// </summary>
    public IReadOnlyList<ArchiveRule> TimedOut { get; }

    /// <summary>当てた決まりの数。</summary>
    public int RuleCount => Results.Count;

    /// <summary>決まりに合っていない項目の数。</summary>
    public int BrokenCount => Broken.Count;

    /// <summary>合っていないものが1つも無いか。</summary>
    public bool Clean => Broken.Count == 0 && Unmet.Count == 0;

    /// <summary>保存された決まりを読んで当てる。決まりが無いか、読めなければ <see langword="null"/>。</summary>
    /// <param name="contents">当てる書庫。</param>
    /// <param name="problem">ルールのファイルを読めなかったときの理由 (#406)。</param>
    /// <param name="dropped">
    /// 読めずに落とした行の数 (#421)。その行は当てていない。使えるルールが残っていても、検査で全部を確かめたと思わせないように知らせる。
    /// </param>
    /// <remarks>当てはめはファイルに書かないので、読めなかった中身の写しは残さない (#406)。</remarks>
    public static RuleAudit? FromStore(ArchiveContents contents, out RuleLoadProblem? problem, out int dropped)
    {
        var load = RuleStore.Load(keepCopy: false);
        problem = load.Problem;
        dropped = load.Dropped;
        if (load.Book is not { } book)
        {
            return null;
        }

        var rules = book.Rules.Where(static entry => entry.Enabled)
            .Select(static entry => entry.Rule).ToList();

        return rules.Count == 0
            ? null
            : Run(rules, contents, book.LearnedFrom, book.LearnedAt);
    }

    /// <summary>決まりを当てる。</summary>
    public static RuleAudit Run(
        IReadOnlyList<ArchiveRule> rules, ArchiveContents contents,
        string learnedFrom = "", DateTimeOffset learnedAt = default)
    {
        var results = RuleChecker.CheckAll(rules, contents);

        // 書庫内パスの大文字小文字は、一覧の見え方と同じく区別しない
        var broken = new Dictionary<string, List<ArchiveRule>>(StringComparer.OrdinalIgnoreCase);
        var unmet = new List<ArchiveRule>();
        var skipped = new List<ArchiveRule>();
        var timedOut = new List<ArchiveRule>();

        foreach (var result in results)
        {
            // 時間切れで調べきれなかった。当てる先が無かったのとは別に数える (#519)
            if (result.TimedOut > 0)
            {
                timedOut.Add(result.Rule);
            }

            // 当てる先が無い。守られているとも破られているとも言えない (#178)。
            // 場所の時間切れで当てる先が無くなったものは、時間切れのほうだけに数える
            if (result.Applied == 0)
            {
                if (result.TimedOut == 0)
                {
                    skipped.Add(result.Rule);
                }

                continue;
            }

            if (result.Satisfied)
            {
                continue;
            }

            if (result.Violations.Count == 0)
            {
                // 「必ずある」が無い。指させる項目が無いので、別に持つ
                unmet.Add(result.Rule);
                continue;
            }

            foreach (var path in result.Violations)
            {
                if (!broken.TryGetValue(path, out var list))
                {
                    broken[path] = list = [];
                }

                list.Add(result.Rule);
            }
        }

        return new RuleAudit(learnedFrom, learnedAt, results, broken, unmet, skipped, timedOut);
    }

    /// <summary>その項目が破っている決まり。破っていなければ <see langword="null"/>。</summary>
    public IReadOnlyList<ArchiveRule>? Breaks(string fullPath)
        => Broken.TryGetValue(fullPath, out var rules) ? rules : null;
}
