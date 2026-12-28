using Expzip.Ai;
using Expzip.Configuration;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// AI 連携の設定の流れ (<see cref="AiSettingsFlow"/>)。接続先の候補、保存してよいか、鍵の守り方、結果の文。
/// </summary>
/// <remarks>鍵の守り方の差し替えはプロセス全体で 1 つなので、1 つずつ走らせる。AI には何も送らない。</remarks>
[Collection(nameof(TraceCollection))]
public sealed class AiSettingsFlowTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipAiSettingsFlow");

    public AiSettingsFlowTests()
    {
        Assert.Null(DataProtection.ProtectOverride);
        Assert.Null(DataProtection.UnprotectOverride);
    }

    public void Dispose()
    {
        DataProtection.ProtectOverride = null;
        DataProtection.UnprotectOverride = null;
        _work.Delete(recursive: true);
    }

    private static AppSettings Saved() => new()
    {
        AiEndpoint = "https://old.example/v1",
        AiModel = "old-model",
        AiApiKeyProtected = "old-protected",
    };

    private static readonly AiOptions Entered = new("https://new.example/v1", "new-model", "new-key");

    // ---- 接続先の候補 ----

    [Fact]
    public void 候補の名前と場所は同じ並びで最後は手動設定()
    {
        var names = AiSettingsFlow.PresetNames;

        Assert.Equal(
            [Strings.AiPresetGoogle, Strings.AiPresetOpenAi, Strings.AiPresetAnthropic, Strings.AiPresetLocal, Strings.AiPresetCustom],
            names);
        Assert.Contains("googleapis.com", AiSettingsFlow.EndpointOf(0), StringComparison.Ordinal);
        Assert.Contains("openai.com", AiSettingsFlow.EndpointOf(1), StringComparison.Ordinal);
        Assert.Contains("anthropic.com", AiSettingsFlow.EndpointOf(2), StringComparison.Ordinal);
        Assert.Contains("localhost", AiSettingsFlow.EndpointOf(3), StringComparison.Ordinal);
        Assert.Null(AiSettingsFlow.EndpointOf(names.Count - 1));
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/", 1)]
    [InlineData("https://api.openai.com/v1", 1)]
    [InlineData("  HTTPS://API.OPENAI.COM/v1  ", 1)]
    [InlineData("http://localhost:11434/v1", 3)]
    [InlineData("http://localhost:11435/v1", 4)]
    [InlineData("https://api.openai.com/v1/chat/completions", 4)]
    [InlineData("", 4)]
    public void URLから候補を引く(string endpoint, int expected)
        => Assert.Equal(expected, AiSettingsFlow.PresetOf(endpoint));

    [Fact]
    public void 候補のURLはそのまま保存できる()
    {
        for (var i = 0; i < AiSettingsFlow.PresetNames.Count - 1; i++)
        {
            var endpoint = AiSettingsFlow.EndpointOf(i)!;

            Assert.Equal(i, AiSettingsFlow.PresetOf(endpoint));
            Assert.Equal(AiSaveCheck.Ok, AiSettingsFlow.Check(new AiOptions(endpoint, "model", string.Empty)));
        }
    }

    // ---- 保存してよいか ----

    [Theory]
    [InlineData("https://api.example.com/v1", nameof(AiSaveCheck.Ok))]
    [InlineData("http://127.0.0.1:8971/v1", nameof(AiSaveCheck.Ok))]
    [InlineData("", nameof(AiSaveCheck.Ok))]
    [InlineData("http://192.0.2.10:8080/v1", nameof(AiSaveCheck.Unencrypted))]
    [InlineData("api.example.com/v1", nameof(AiSaveCheck.BadEndpoint))]
    [InlineData("https://api.openai.com@evil.example/v1", nameof(AiSaveCheck.BadEndpoint))]
    [InlineData("http://user@192.0.2.10/v1", nameof(AiSaveCheck.BadEndpoint))]
    public void 保存してよいかを判定する(string endpoint, string expected)
        => Assert.Equal(expected, AiSettingsFlow.Check(new AiOptions(endpoint, "model", "key")).ToString());

    // ---- 保存されているものを読む ----

    [Fact]
    public void 保存された鍵を戻して読む()
    {
        DataProtection.UnprotectOverride = static guarded => guarded == "old-protected" ? "old-key" : null;
        var settings = Saved();

        var current = AiSettingsFlow.Current(settings);

        Assert.Equal(new AiOptions("https://old.example/v1", "old-model", "old-key"), current);
        Assert.False(AiSettingsFlow.KeyLost(settings, current));
    }

    [Fact]
    public void 保存された鍵を戻せなければ空にして戻せなかったと分かる()
    {
        DataProtection.UnprotectOverride = static _ => null;
        var settings = Saved();

        var current = AiSettingsFlow.Current(settings);

        Assert.Equal(string.Empty, current.ApiKey);
        Assert.True(AiSettingsFlow.KeyLost(settings, current));
    }

    [Fact]
    public void 鍵を保存していなければ戻せなかったとは言わない()
    {
        var settings = new AppSettings();

        Assert.False(AiSettingsFlow.KeyLost(settings, AiSettingsFlow.Current(settings)));
    }

    // ---- 保存 ----

    [Fact]
    public void 鍵を守れなければ設定を何も変えず保存もしない()
    {
        DataProtection.ProtectOverride = static _ => null;
        var path = Path.Combine(_work.FullName, "settings.json");
        var settings = Saved();
        Assert.True(SettingsStore.TrySave(settings, path));
        var before = File.ReadAllBytes(path);
        var stored = 0;

        var outcome = AiSettingsFlow.Save(settings, Entered, s => { stored++; return SettingsStore.TrySave(s, path); });

        Assert.Equal(new AiSaveOutcome(Strings.AiNotSaved, Strings.AiKeyNotProtected), outcome);
        Assert.Equal(0, stored);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("https://old.example/v1", settings.AiEndpoint);
        Assert.Equal("old-model", settings.AiModel);
        Assert.Equal("old-protected", settings.AiApiKeyProtected);
    }

    [Fact]
    public void 守った鍵を設定に入れてから保存する()
    {
        DataProtection.ProtectOverride = static secret => "kept:" + secret;
        var settings = Saved();
        string? written = null;

        var outcome = AiSettingsFlow.Save(
            settings, Entered, s => { written = $"{s.AiEndpoint}|{s.AiModel}|{s.AiApiKeyProtected}"; return true; });

        Assert.Equal(new AiSaveOutcome(Strings.AiSaved), outcome);
        Assert.Equal("https://new.example/v1|new-model|kept:new-key", written);
    }

    [Fact]
    public void 差し替えなければ保存したものを読むと元に戻る()
    {
        var settings = new AppSettings();

        AiSettingsFlow.Save(settings, Entered, static _ => true);

        Assert.DoesNotContain("new-key", settings.AiApiKeyProtected, StringComparison.Ordinal);
        Assert.Equal(Entered, AiSettingsFlow.Current(settings));
    }

    [Fact]
    public void 鍵を消したときは空で保存する()
    {
        var settings = Saved();

        var outcome = AiSettingsFlow.Save(settings, Entered with { ApiKey = string.Empty }, static _ => true);

        Assert.Equal(Strings.AiSaved, outcome.Status);
        Assert.Equal(string.Empty, settings.AiApiKeyProtected);
    }

    [Fact]
    public void 書けなければ保存できなかったと言う()
    {
        var outcome = AiSettingsFlow.Save(new AppSettings(), Entered, static _ => false);

        Assert.Equal(new AiSaveOutcome(Strings.AiNotSaved), outcome);
    }

    [Fact]
    public void 設定ファイルを読めなかったセッションではその理由を言う()
    {
        var path = Path.Combine(_work.FullName, "settings.json");
        File.WriteAllText(path, "{ broken");
        var settings = SettingsStore.Load(path, keepCopy: false);
        Assert.NotNull(settings.LoadProblem);

        var outcome = AiSettingsFlow.Save(settings, Entered, s => SettingsStore.TrySave(s, path));

        Assert.Equal(new AiSaveOutcome(Strings.AiNotSavedUnreadable), outcome);
        Assert.Equal("{ broken", File.ReadAllText(path));
    }
}
