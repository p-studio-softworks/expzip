using Expzip.Ai;

namespace Expzip.Tests;

/// <summary>
/// APIキーを暗号化できなかったら、空の値を保存しない (#524)。守る処理と戻す処理は、画面の側から差し替えられる。
/// </summary>
/// <remarks>差し替えはプロセス全体で 1 つなので、1 つずつ走らせる。</remarks>
[Collection(nameof(TraceCollection))]
public sealed class DataProtectionTests : IDisposable
{
    public DataProtectionTests()
    {
        Assert.Null(DataProtection.ProtectOverride);
        Assert.Null(DataProtection.UnprotectOverride);
    }

    public void Dispose()
    {
        DataProtection.ProtectOverride = null;
        DataProtection.UnprotectOverride = null;
    }

    [Fact]
    public void 差し替えた処理で守って戻す()
    {
        DataProtection.ProtectOverride = static secret => "kept:" + secret;
        DataProtection.UnprotectOverride = static guarded => guarded["kept:".Length..];

        Assert.Equal("kept:secret-key", DataProtection.Protect("secret-key"));
        Assert.Equal("secret-key", DataProtection.Unprotect("kept:secret-key"));

        // 保存する形にするときも、差し替えたものを通る
        Assert.True(DataProtection.TryProtectForSaving("secret-key", out var stored));
        Assert.Equal("kept:secret-key", stored);
    }

    [Fact]
    public void 差し替えた処理が守れなければ保存しない()
    {
        DataProtection.ProtectOverride = static _ => null;

        Assert.False(DataProtection.TryProtectForSaving("secret-key", out var stored));
        Assert.Equal(string.Empty, stored);
    }

    [Fact]
    public void 差し替えた処理が戻せなければnullを返す()
    {
        DataProtection.UnprotectOverride = static _ => null;

        Assert.Null(DataProtection.Unprotect("kept"));
    }

    [Fact]
    public void 空のときは差し替えた処理を呼ばない()
    {
        var called = 0;
        DataProtection.ProtectOverride = _ => { called++; return "x"; };
        DataProtection.UnprotectOverride = _ => { called++; return "x"; };

        Assert.Null(DataProtection.Protect(string.Empty));
        Assert.Null(DataProtection.Unprotect(string.Empty));
        Assert.Null(DataProtection.Unprotect(null));
        Assert.True(DataProtection.TryProtectForSaving(string.Empty, out var stored));
        Assert.Equal(string.Empty, stored);
        Assert.Equal(0, called);
    }

    [Fact]
    public void 差し替えをやめれば元の守り方に戻る()
    {
        DataProtection.ProtectOverride = static _ => "x";
        DataProtection.ProtectOverride = null;

        Assert.Equal("secret-key", DataProtection.Unprotect(DataProtection.Protect("secret-key")));
    }

    [Fact]
    public void 暗号化できなければ保存しない()
    {
        Assert.False(DataProtection.TryProtectForSaving("secret-key", _ => null, out var stored));
        Assert.Equal(string.Empty, stored);
    }

    [Fact]
    public void 暗号化の結果が空でも保存しない()
    {
        Assert.False(DataProtection.TryProtectForSaving("secret-key", _ => string.Empty, out _));
    }

    [Fact]
    public void 鍵を消したときは空で保存する()
    {
        var called = false;
        Assert.True(DataProtection.TryProtectForSaving(string.Empty, _ => { called = true; return null; }, out var stored));
        Assert.Equal(string.Empty, stored);
        Assert.False(called);
    }

    [Fact]
    public void 暗号化できれば戻せる形で保存する()
    {
        Assert.True(DataProtection.TryProtectForSaving("secret-key", out var stored));
        Assert.NotEqual(string.Empty, stored);
        Assert.DoesNotContain("secret-key", stored, StringComparison.Ordinal);
        Assert.Equal("secret-key", DataProtection.Unprotect(stored));
    }
}
