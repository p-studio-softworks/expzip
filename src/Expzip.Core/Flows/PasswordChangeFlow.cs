using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 書庫のパスワードを設定する・変更する・削除する流れ (#63、#442、#509)。
/// 尋ねる文、入力されたものから何をするか、書庫を作り直すか覚えるだけで済むか、知らせる文を決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。今のパスワードの用意は <see cref="PasswordFlow"/> で行う。
/// 新しいパスワードを尋ねるウィンドウ、作業中の扱い、進み具合と中断、元に戻すの記録、書庫の作り直しを待つ (await) のは画面が受け持つ。
/// </remarks>
/// <param name="passwords">覚えているパスワード。</param>
internal sealed class PasswordChangeFlow(PasswordMemory passwords)
{
    /// <summary>新しいパスワードを尋ねる文。</summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="current">今のパスワード。付いていなければ <see langword="null"/>。</param>
    public static string Prompt(string archivePath, string? current)
    {
        var name = Path.GetFileName(archivePath);
        return current is null ? Strings.SetPasswordPrompt(name) : Strings.ChangePasswordPrompt(name);
    }

    /// <summary>入力されたものから、次にすることを決める。空なら削除する。</summary>
    /// <param name="current">今のパスワード。付いていなければ <see langword="null"/>。</param>
    /// <param name="entered">入力されたもの。</param>
    /// <param name="fileCount">書庫の中のファイルの数。</param>
    public static PasswordChange Decide(string? current, string entered, int fileCount)
    {
        var next = entered.Length == 0 ? null : entered;

        if (next is null && current is null)
        {
            return new PasswordChange(PasswordChangeNext.Nothing, null, Strings.NoPasswordSet);
        }

        if (string.Equals(next, current, StringComparison.Ordinal))
        {
            return new PasswordChange(PasswordChangeNext.Nothing, next, Strings.PasswordUnchanged);
        }

        // 中身が無ければ暗号化するものが無い。パスワードだけ覚えておき、
        // 最初に何かを入れるときから暗号化する
        if (fileCount == 0)
        {
            return new PasswordChange(
                PasswordChangeNext.Remember, next, next is null ? Strings.PasswordRemoved : Strings.PasswordSet);
        }

        // 暗号化のやり直しになるため、書庫全体を作り直すことになる (#20)
        return new PasswordChange(
            PasswordChangeNext.Rewrite, next, next is null ? Strings.RemovingPassword : Strings.ApplyingPassword);
    }

    /// <summary>
    /// 付け替えたパスワードを覚える。削除したなら忘れる。書庫を作り直すときは、作り直せたあとで呼ぶ。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="next">新しいパスワード。削除したなら <see langword="null"/>。</param>
    public void Changed(string archivePath, string? next) => passwords.Replace(archivePath, next);

    /// <summary>書庫を作り直して付け替えたあとで、ステータスバーに出す文。</summary>
    /// <param name="next">新しいパスワード。削除したなら <see langword="null"/>。</param>
    public static string RewrittenStatus(string? next)
        => next is null ? Strings.PasswordRemoved : Strings.PasswordSetAes;

    /// <summary>
    /// 書庫の作り直しで例外が起きたときの知らせ。残す項目を読めずに止まったなら、覚えているパスワードを忘れる (#442)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="ex">起きた例外。</param>
    public string Failed(string archivePath, Exception ex)
    {
        passwords.ForgetAfterRewrite(ex, archivePath);
        return Strings.ChangePasswordFailed(Strings.Reason(ex));
    }
}

/// <summary>パスワードの付け替えで、次にすること。</summary>
internal enum PasswordChangeNext
{
    /// <summary>何も変えない。</summary>
    Nothing,

    /// <summary>書庫は書き換えず、パスワードを覚えるだけ。削除なら忘れるだけ。元に戻すの記録は捨てる (#509)。</summary>
    Remember,

    /// <summary>書庫を作り直して付け替える。</summary>
    Rewrite,
}

/// <summary>パスワードの付け替えで決めたこと。</summary>
/// <param name="Next">次にすること。</param>
/// <param name="Password">新しいパスワード。付けないなら <see langword="null"/>。</param>
/// <param name="Status">ステータスバーに出す文。作り直すときは、作り直している間の文。</param>
internal sealed record PasswordChange(PasswordChangeNext Next, string? Password, string Status);
