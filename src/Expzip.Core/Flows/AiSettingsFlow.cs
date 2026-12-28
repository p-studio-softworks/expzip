using Expzip.Ai;
using Expzip.Configuration;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// AI 連携の設定の流れ (#24、#507、#524)。接続先の候補、保存してよいか、鍵の守り方、保存の結果の文を決める。
/// </summary>
/// <remarks>
/// <para>
/// 画面に依存しない。入力の欄、ダイアログ、結果の色、フォーカス、接続テストを待つ所は画面が受け持つ。
/// </para>
/// <para>
/// **モデル名は決め打ちで用意しない。**名前は移り変わるもので、古い名前を候補として並べておくと、
/// 動かない設定を勧めることになる。接続先だけを候補にする。
/// </para>
/// </remarks>
internal static class AiSettingsFlow
{
    /// <summary>接続先の候補の場所。<see cref="PresetNames"/> と同じ並び。モデル名は入れない。</summary>
    private static readonly string[] Endpoints =
    [
        "https://generativelanguage.googleapis.com/v1beta/openai/",
        "https://api.openai.com/v1/",
        "https://api.anthropic.com/v1/",
        "http://localhost:11434/v1/",
    ];

    /// <summary>接続先の候補の名前。最後は「その他」(手動設定)。使うことが少ないので、いちばん後ろに置く。</summary>
    public static IReadOnlyList<string> PresetNames =>
    [
        Strings.AiPresetGoogle, Strings.AiPresetOpenAi, Strings.AiPresetAnthropic,
        Strings.AiPresetLocal, Strings.AiPresetCustom,
    ];

    /// <summary>候補の番号から URL を引く。手動設定なら <see langword="null"/>。</summary>
    public static string? EndpointOf(int preset) => preset < Endpoints.Length ? Endpoints[preset] : null;

    /// <summary>URL から候補の番号を引く。合うものが無ければ手動設定の番号。</summary>
    public static int PresetOf(string endpoint)
    {
        var text = endpoint.Trim().TrimEnd('/');
        var index = Array.FindIndex(
            Endpoints, e => string.Equals(e.TrimEnd('/'), text, StringComparison.OrdinalIgnoreCase));

        return index < 0 ? Endpoints.Length : index;
    }

    /// <summary>設定に保存されている繋ぎ先。</summary>
    /// <remarks>
    /// 鍵は保存された形から戻す。別の PC や別の利用者では戻せないため、
    /// その場合は空として扱い、入れ直してもらう (<see cref="KeyLost"/>)。
    /// </remarks>
    public static AiOptions Current(AppSettings settings) => new(
        settings.AiEndpoint,
        settings.AiModel,
        DataProtection.Unprotect(settings.AiApiKeyProtected) ?? string.Empty);

    /// <summary>鍵が保存されているのに戻せなかったか。黙って空にせず理由を言う。</summary>
    /// <param name="settings">設定。</param>
    /// <param name="current"><see cref="Current"/> で読んだ繋ぎ先。</param>
    public static bool KeyLost(AppSettings settings, AiOptions current)
        => settings.AiApiKeyProtected.Length > 0 && current.ApiKey.Length == 0;

    /// <summary>入力された繋ぎ先を保存してよいか。</summary>
    /// <remarks>
    /// 送るときと同じ確かめを、保存するときにも通す (#507)。空にするのは、AI 連携をやめるという選びなので保存する。
    /// この PC の外への http は、暗号化されないことを 1 回だけ確かめる。接続テストでは確かめない。
    /// </remarks>
    public static AiSaveCheck Check(AiOptions entered)
    {
        if (entered.Endpoint.Length > 0 && AiClient.ToRequestUri(entered.Endpoint) is null)
        {
            return AiSaveCheck.BadEndpoint;
        }

        return AiClient.IsUnencrypted(entered.Endpoint) ? AiSaveCheck.Unencrypted : AiSaveCheck.Ok;
    }

    /// <summary>入力された繋ぎ先を設定に入れて保存する。</summary>
    /// <remarks>
    /// **鍵を先に守る。**守れなければ、設定を何も変えず、保存もしない (#524)。
    /// 空で保存すると、保存できたように見えて鍵が消える。
    /// </remarks>
    /// <param name="settings">入れる先。</param>
    /// <param name="entered">入力された繋ぎ先。<see cref="Check"/> を通したもの。</param>
    /// <param name="store">設定ファイルに書く処理。書けたかを返す。</param>
    public static AiSaveOutcome Save(AppSettings settings, AiOptions entered, Func<AppSettings, bool> store)
    {
        if (!DataProtection.TryProtectForSaving(entered.ApiKey, out var storedKey))
        {
            return new AiSaveOutcome(Strings.AiNotSaved, Strings.AiKeyNotProtected);
        }

        settings.AiEndpoint = entered.Endpoint;
        settings.AiModel = entered.Model;
        settings.AiApiKeyProtected = storedKey;

        // 保存していないのに「保存しました」と出さない。次の起動で消えているため (#399)
        return new AiSaveOutcome(
            store(settings) ? Strings.AiSaved
            : settings.LoadProblem is not null ? Strings.AiNotSavedUnreadable
            : Strings.AiNotSaved);
    }
}

/// <summary>入力された繋ぎ先を保存してよいか (#507)。</summary>
internal enum AiSaveCheck
{
    /// <summary>そのまま保存してよい。</summary>
    Ok,

    /// <summary>使えない URL。保存しない。</summary>
    BadEndpoint,

    /// <summary>暗号化されずに、この PC の外へ送る場所。確かめてから保存する。</summary>
    Unencrypted,
}

/// <summary>保存の結果の知らせ方。</summary>
/// <param name="Status">ステータスバーの文。</param>
/// <param name="Warning">ダイアログで出す警告。出さなければ <see langword="null"/>。</param>
internal sealed record AiSaveOutcome(string Status, string? Warning = null);
