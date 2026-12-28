using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// ドラッグで取り出す前のパスワードの流れ (#438、#494)。落とした先を待たせたまま取り出すときに、
/// 尋ねずに取り出せるかを決め、取り出せなければ、受け渡しを止めたあとで何を尋ね、何を知らせるかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。落とした先が待っている間は、尋ねることも知らせることもしない (<see cref="Check"/>)。
/// 待っている間にダイアログを出すと、互いに待ち合って止まるため。止めたあとで <see cref="AfterStopped"/> を呼ぶ。
/// 落としたあとに尋ねられる受け側では、ここを通さずに <see cref="PasswordFlow.TryGet"/> で尋ねる。
/// </remarks>
/// <param name="passwords">パスワードの流れ。</param>
/// <param name="prompts">画面に頼むこと。</param>
/// <param name="checks">書庫を読んで確かめること。省けば <see cref="ArchivePasswordChecks"/>。</param>
internal sealed class DragPasswordFlow(
    PasswordFlow passwords, IPasswordPrompts prompts, IPasswordChecks? checks = null)
{
    private readonly IPasswordChecks _checks = checks ?? ArchivePasswordChecks.Instance;

    /// <summary>
    /// 尋ねずに取り出せるかを決める。覚えているパスワードは、選んだ項目の範囲で確かめ直す (#438)。
    /// </summary>
    /// <remarks>画面のスレッドの外からも呼べるよう、覚えているパスワードには触れない。忘れるのは <see cref="AfterStopped"/>。</remarks>
    /// <param name="archivePath">書庫。</param>
    /// <param name="target">ドラッグを始めたときの書庫。</param>
    /// <param name="known">ドラッグを始めたときに覚えていたパスワード。覚えていなければ <see langword="null"/>。</param>
    /// <param name="scope">選んだ項目。</param>
    public DragPasswordCheck Check(string archivePath, PasswordTarget target, string? known, EntrySelection scope)
    {
        // パスワードを扱えない形式は、展開で「対応していません」と知らせる
        if (!target.RequiresPassword || !ArchivePasswords.Supports(target.Format))
        {
            return new DragPasswordCheck(DragPasswordNext.Extract);
        }

        if (known is null)
        {
            return new DragPasswordCheck(DragPasswordNext.Ask);
        }

        var check = _checks.Check(archivePath, target.Format, known, target.Names, scope);
        return check.Outcome switch
        {
            PasswordCheck.Correct or PasswordCheck.Unverified
                => new DragPasswordCheck(DragPasswordNext.Extract, Password: known),
            PasswordCheck.Unreadable => new DragPasswordCheck(DragPasswordNext.ShowUnreadable, Reason: check.Reason),
            _ => new DragPasswordCheck(DragPasswordNext.ForgetAndAsk),
        };
    }

    /// <summary>
    /// 受け渡しを止めたあとで、パスワードを忘れ、尋ね、読めなかったことを知らせる。
    /// 尋ねて用意できても取り出しは続けず、もう一度ドラッグするよう案内する。
    /// </summary>
    /// <param name="check"><see cref="Check"/> で決めたこと。</param>
    /// <param name="archivePath">書庫。</param>
    /// <param name="open">開いているタブの書庫。開いていなければ <see langword="null"/>。</param>
    /// <param name="scope">選んだ項目。</param>
    /// <param name="closing">アプリを閉じる途中か。閉じる途中なら、尋ねることも知らせることもしない。</param>
    /// <param name="canAsk">ドラッグした書庫を表示したままで、ほかの作業中でもないか。違えば尋ねない。</param>
    /// <returns>ステータスバーに出す文。変えないなら <see langword="null"/>。</returns>
    public string? AfterStopped(
        DragPasswordCheck check, string archivePath, PasswordTarget? open, EntrySelection scope, bool closing, bool canAsk)
    {
        switch (check.Next)
        {
            case DragPasswordNext.Extract:
                return null;
            case DragPasswordNext.ShowUnreadable:
                if (!closing)
                {
                    prompts.ShowUnreadable(check.Reason);
                }

                return null;
            case DragPasswordNext.ForgetAndAsk:
                // 尋ねられないときも忘れる。次の操作で尋ね直す
                passwords.Memory.Forget(archivePath);
                break;
        }

        if (closing || !canAsk)
        {
            return null;
        }

        return passwords.TryGet(archivePath, open, scope, out _)
            ? Strings.DragPasswordConfirmed
            : Strings.DragCancelled;
    }
}

/// <summary>ドラッグで取り出す前に、パスワードについて次にすること。</summary>
internal enum DragPasswordNext
{
    /// <summary>取り出す。</summary>
    Extract,

    /// <summary>受け渡しを止めてから、パスワードを尋ねる。</summary>
    Ask,

    /// <summary>受け渡しを止めてから、合わなかったパスワードを忘れて尋ねる。</summary>
    ForgetAndAsk,

    /// <summary>受け渡しを止めてから、書庫を読めずに確かめられなかったことを知らせる。</summary>
    ShowUnreadable,
}

/// <summary>ドラッグで取り出す前に、パスワードについて決めたこと。</summary>
/// <param name="Next">次にすること。</param>
/// <param name="Password">取り出しに使うパスワード。要らない書庫と、取り出さないときは <see langword="null"/>。</param>
/// <param name="Reason">書庫を読めなかった理由。</param>
internal sealed record DragPasswordCheck(DragPasswordNext Next, string? Password = null, string? Reason = null);
