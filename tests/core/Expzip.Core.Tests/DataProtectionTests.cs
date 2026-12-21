using Expzip.Ai;

namespace Expzip.Tests;

/// <summary>
/// APIキーを暗号化できなかったら、空の値を保存しない (#524)。
/// </summary>
public sealed class DataProtectionTests
{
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
