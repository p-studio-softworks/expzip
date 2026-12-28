using System.ComponentModel;
using Expzip.Ai;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 決まりの一覧に並べる1行 (#26)。
/// </summary>
/// <remarks>
/// <para>
/// 決まりそのもの (<see cref="ArchiveRule"/>) は動かさない。使うかどうかと、
/// **いま開いている書庫に当てるとどうなるか**を、この行が持つ。
/// </para>
/// <para>
/// **当てた結果をその場に出すのが、この画面の要**になる。人が値を直したときに、
/// その直しでお手本の何件が外れるようになったかがすぐ分かる。分からないまま
/// 直させると、直したつもりで壊すことになる。
/// </para>
/// </remarks>
internal sealed class RuleRow : INotifyPropertyChanged
{
    private readonly ArchiveContents _sample;

    private bool _enabled;

    public RuleRow(ArchiveRule rule, bool enabled, ArchiveContents sample)
    {
        Rule = rule;
        _enabled = enabled;
        _sample = sample;
        Verdict = Judge(rule, sample);
    }

    /// <summary>お手本が破っていたので採らなかった候補の行を作る (#80)。</summary>
    /// <remarks>
    /// 使うことはできないが、**何が捨てられたのかは見せる。**数だけ知らせても、
    /// AI が何を言ったのかは分からない。当てる先が無かった候補は行にしない (#163)。
    /// </remarks>
    public RuleRow(RuleDrop drop, ArchiveContents sample)
    {
        Rule = drop.Rule;
        _enabled = false;
        _sample = sample;
        CanUse = false;
        Verdict = Strings.RuleDropBroken;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>この行の決まり。</summary>
    public ArchiveRule Rule { get; private set; }

    /// <summary>
    /// ファイルから読んだ行の、このバージョンが知らない項目 (#421)。適用でその行に書き戻す。
    /// 言い方を入れ替えても (<see cref="Replace"/>) 持ち続け、行を消せば一緒に消える。
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement>? Unknown { get; init; }

    /// <summary>このルールを使うか。外したものは保存しても当てない。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            // 採らなかった候補は使えない。見せるだけ (#80)
            _enabled = value && CanUse;
            Notify(nameof(Enabled));
        }
    }

    /// <summary>使う・使わないを選べる行か。採らなかった候補は選べない (#80)。</summary>
    public bool CanUse { get; } = true;

    /// <summary>いま開いている書庫に当てた結果。</summary>
    public string Verdict { get; private set; }

    public string KindText => Rule.KindText;

    /// <summary>種類に添える説明 (#177)。</summary>
    public string? KindHint => Rule.KindHint;

    public string ScopeText => Rule.ScopeText;

    /// <summary>当てる場所 (#81)。</summary>
    public string WhereText => Rule.WhereText;

    public string Value => Rule.Value;

    public string Description => Rule.DescriptionText;

    public string Evidence => Rule.EvidenceText;

    public string SourceText => Rule.SourceText;

    /// <summary>決まりを差し替える。当てた結果も引き直す。</summary>
    public void Replace(ArchiveRule rule)
    {
        Rule = rule;
        Verdict = Judge(rule, _sample);

        foreach (var name in (string[])
            [nameof(KindText), nameof(KindHint), nameof(ScopeText), nameof(WhereText), nameof(Value),
                nameof(Description), nameof(Evidence), nameof(SourceText), nameof(Verdict)])
        {
            Notify(name);
        }
    }

    /// <summary>この書庫に当てるとどうなるかを、一言で書く。</summary>
    public static string Judge(ArchiveRule rule, ArchiveContents contents)
    {
        var result = RuleChecker.Check(rule, contents);

        // 時間切れで調べきれなかったものは、守られているとも対象なしとも言わない (#519)
        if (result.Applied == 0)
        {
            return result.TimedOut > 0 ? Strings.RulePartlyChecked : Strings.RuleNothingToCheck;
        }

        if (result.Satisfied)
        {
            return result.TimedOut > 0 ? Strings.RulePartlyChecked : Strings.RuleHolds;
        }

        return result.Violations.Count == 0
            ? Strings.RuleMissing
            : Strings.RuleBreaks(result.Violations.Count);
    }

    private void Notify(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
