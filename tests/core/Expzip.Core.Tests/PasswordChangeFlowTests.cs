using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 書庫のパスワードを設定する・変更する・削除する流れ (<see cref="PasswordChangeFlow"/>)。
/// 尋ねる文、入力されたものから何をするか、いつ覚え、いつ忘れるか。
/// </summary>
public sealed class PasswordChangeFlowTests
{
    private const string Archive = @"C:\Archives\secret.zip";
    private const string Old = "kagi-2025";
    private const string New = "Kagi-2026";

    [Fact]
    public void 付いていなければ設定する文で尋ね付いていれば変更する文で尋ねる()
    {
        Assert.Equal(Strings.SetPasswordPrompt("secret.zip"), PasswordChangeFlow.Prompt(Archive, current: null));
        Assert.Equal(Strings.ChangePasswordPrompt("secret.zip"), PasswordChangeFlow.Prompt(Archive, Old));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void 付いていない書庫で空のままなら何も変えない(int fileCount)
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Nothing, null, Strings.NoPasswordSet),
            PasswordChangeFlow.Decide(current: null, entered: "", fileCount));

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void 今と同じパスワードなら何も変えない(int fileCount)
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Nothing, Old, Strings.PasswordUnchanged),
            PasswordChangeFlow.Decide(Old, Old, fileCount));

    [Fact]
    public void 大文字と小文字だけの違いは変更として扱う()
        => Assert.Equal(PasswordChangeNext.Rewrite, PasswordChangeFlow.Decide("kagi", "KAGI", fileCount: 1).Next);

    [Theory]
    [InlineData(null)]
    [InlineData(Old)]
    public void 中身が無ければ書庫を書き換えずに覚える(string? current)
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Remember, New, Strings.PasswordSet),
            PasswordChangeFlow.Decide(current, New, fileCount: 0));

    [Fact]
    public void 中身が無い書庫で空にすれば書庫を書き換えずに忘れる()
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Remember, null, Strings.PasswordRemoved),
            PasswordChangeFlow.Decide(Old, "", fileCount: 0));

    [Theory]
    [InlineData(null)]
    [InlineData(Old)]
    public void 中身があれば書庫を作り直して付ける(string? current)
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Rewrite, New, Strings.ApplyingPassword),
            PasswordChangeFlow.Decide(current, New, fileCount: 1));

    [Fact]
    public void 中身がある書庫で空にすれば書庫を作り直して削除する()
        => Assert.Equal(
            new PasswordChange(PasswordChangeNext.Rewrite, null, Strings.RemovingPassword),
            PasswordChangeFlow.Decide(Old, "", fileCount: 1));

    [Fact]
    public void 付け替えたら新しいものを覚え削除したら忘れる()
    {
        var memory = new PasswordMemory();
        var flow = new PasswordChangeFlow(memory);
        memory.Remember(Archive, Old);

        flow.Changed(Archive, New);
        Assert.Equal(New, memory.Get(Archive));

        flow.Changed(Archive, next: null);
        Assert.False(memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 作り直したあとは暗号化の方式も言う()
    {
        Assert.Equal(Strings.PasswordSetAes, PasswordChangeFlow.RewrittenStatus(New));
        Assert.Equal(Strings.PasswordRemoved, PasswordChangeFlow.RewrittenStatus(next: null));
    }

    [Fact]
    public void 残す項目をパスワードで読めずに止まったら忘れて理由を知らせる()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Old);
        var ex = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);

        var message = new PasswordChangeFlow(memory).Failed(Archive, ex);

        Assert.Equal(Strings.ChangePasswordFailed(Strings.Reason(ex)), message);
        Assert.False(memory.TryGet(Archive, out _));
    }

    [Fact]
    public void 書き出し先の失敗では忘れない()
    {
        var memory = new PasswordMemory();
        memory.Remember(Archive, Old);
        var ex = new UnauthorizedAccessException();

        var message = new PasswordChangeFlow(memory).Failed(Archive, ex);

        Assert.Equal(Strings.ChangePasswordFailed(Strings.Reason(ex)), message);
        Assert.Equal(Old, memory.Get(Archive));
    }
}
