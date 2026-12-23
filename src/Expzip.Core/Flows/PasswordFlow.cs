using Expzip.Archives;

namespace Expzip.Flows;

/// <summary>
/// パスワードの流れ (#20、#365、#438、#539)。何を尋ね、いつ覚え、いつ忘れ、いつ断るかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。尋ねることと知らせることは <see cref="IPasswordPrompts"/> に、書庫を読んで確かめることは
/// <see cref="IPasswordChecks"/> に頼む。尋ね方と覚え方は形式によらず同じで、確かめる部分だけが形式ごとに違う。
/// </remarks>
/// <param name="memory">覚えているパスワード。</param>
/// <param name="prompts">画面に頼むこと。</param>
/// <param name="checks">書庫を読んで確かめること。省けば <see cref="ArchivePasswordChecks"/>。</param>
internal sealed class PasswordFlow(PasswordMemory memory, IPasswordPrompts prompts, IPasswordChecks? checks = null)
{
    private readonly IPasswordChecks _checks = checks ?? ArchivePasswordChecks.Instance;

    /// <summary>覚えているパスワード。</summary>
    public PasswordMemory Memory { get; } = memory;

    /// <summary>
    /// 書庫のパスワードを用意する (#20)。覚えていれば <paramref name="scope"/> の範囲で確かめ直し、合わなければ尋ねる (#438)。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="format">書庫の形式 (#365)。パスワードの確かめ方を選ぶ。</param>
    /// <param name="names">書庫の名前の読み方 (#335)。</param>
    /// <param name="scope">この操作で読む項目。書庫全体と書き換えでは <see langword="null"/>。</param>
    /// <returns>使うパスワード。取り消された場合と、書庫を読めずに確かめられなかった場合は <see langword="null"/>。</returns>
    public string? Ensure(string archivePath, ArchiveFormat format, NameReading names, EntrySelection? scope = null)
    {
        if (Memory.TryGet(archivePath, out var known))
        {
            var again = _checks.Check(archivePath, format, known, names, scope);
            switch (again.Outcome)
            {
                case PasswordCheck.Correct or PasswordCheck.Unverified:
                    return known;
                case PasswordCheck.Unreadable:
                    prompts.ShowUnreadable(again.Reason);
                    return null;
                default:
                    // 選んだ項目には合わない。尋ねる。打ったのは今ではないので、「違います」とは言わずに尋ねる
                    Memory.Forget(archivePath);
                    break;
            }
        }

        // 尋ねても読めない書庫 (鍵を作る繰り返しが多すぎる 7z と RAR) は、尋ねずに理由を出す (#365)
        if (_checks.RefusalBeforeAsking(archivePath, format) is { } refusal)
        {
            prompts.ShowRefused(refusal);
            return null;
        }

        // 前の確かめで、パスワードの間違いと書庫の壊れを見分けられなかったか (7z と、確かめの値の無い RAR、#365)
        var maybeDamaged = false;

        // 前の確かめが、RAR4 を SharpCompress が正しく扱えないパスワードで確かめて合わなかったか (#365、#547)
        var rar4Unsupported = false;

        for (var retry = false; ; retry = true)
        {
            var password = prompts.AskPassword(new PasswordQuestion(
                archivePath, retry, maybeDamaged, ArchivePasswords.MaxLengthFor(format), rar4Unsupported));
            if (password is null)
            {
                return null;
            }

            // 合っていないパスワードで展開を始めると、中身が壊れたファイルが
            // 書き出される。始める前に確かめる
            var check = _checks.Check(archivePath, format, password, names, scope);
            maybeDamaged = check.MaybeDamaged;
            rar4Unsupported = check.Rar4UnsupportedPassword;
            switch (check.Outcome)
            {
                case PasswordCheck.Correct:
                    Memory.Remember(archivePath, password);
                    return password;
                case PasswordCheck.Unverified:
                    // 確かめられないものは使うが、覚えない。次の操作でまた尋ねる
                    return password;
                case PasswordCheck.Unreadable:
                    prompts.ShowUnreadable(check.Reason);
                    return null;
            }
        }
    }

    /// <summary>開いている書庫で、取り出しや書き込みに使うパスワードを引く。</summary>
    /// <remarks>
    /// 要否は開いているタブから見る。閉じている書庫については分からないため、
    /// パスワードが要るかどうかも確かめずに書き込むことはしない (#30、#463)。
    /// 覚えているものも、<paramref name="scope"/> の範囲で確かめ直してから使う (#438)。書き換えでは書庫全体で確かめる。
    /// </remarks>
    /// <param name="archivePath">書庫。</param>
    /// <param name="open">開いているタブの書庫。開いていなければ <see langword="null"/>。</param>
    /// <param name="scope">この操作で読む項目 (#438)。書庫全体と書き換えでは <see langword="null"/>。</param>
    /// <param name="password">使うパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <returns>書庫を開いていない場合や、取り消された場合は false。</returns>
    public bool TryGet(string archivePath, PasswordTarget? open, EntrySelection? scope, out string? password)
    {
        password = null;

        if (open is not { } target)
        {
            return false;
        }

        // 「新規作成」で決めたもの。まだ暗号化された項目が無い書庫では、確かめるものが無い
        if (Memory.TryGet(archivePath, out var known) && !target.RequiresPassword)
        {
            password = known;
            return true;
        }

        // パスワードを扱えるのは ZIP、7z、RAR (#365)。ほかの形式は尋ねず、展開で「対応していません」と知らせる
        if (!target.RequiresPassword || !ArchivePasswords.Supports(target.Format))
        {
            return true;
        }

        password = Ensure(archivePath, target.Format, target.Names, scope);
        return password is not null;
    }

    /// <summary>
    /// 書庫を開き始める。名前まで暗号化した書庫 (#539) で、パスワードを尋ねて開き直すかを決めるのに使う。
    /// </summary>
    /// <param name="archivePath">書庫。</param>
    public PasswordOpening BeginOpen(string archivePath) => new(Memory, prompts, archivePath);
}

/// <summary>
/// 書庫を開く間の、パスワードの尋ね方 (#539)。読む処理が形式を添えて知らせてきたときだけパスワードを尋ね、開き直す。
/// </summary>
/// <remarks>
/// <para>
/// 名前まで暗号化した書庫は、パスワードが無いと一覧を作れない。確かめは、開く処理の中で見出しを解いて行う。
/// 覚えているパスワード (外で書き換えられたときの読み直しなど) があれば、先にそれで読む。
/// 覚えていたものが合わなければ忘れ、「違います」とは言わずに尋ねる。
/// 開けたパスワードは、ここでは覚えない。開いたものを画面に出すと決めたあとで、呼ぶ側が <see cref="PasswordMemory.Remember"/> で覚える。
/// </para>
/// <para>
/// 読むのを待つ (await) のは呼ぶ側に任せる。呼ぶ側は <see cref="Password"/> で読み、失敗したら <see cref="Handles"/> で受けるかを決め、
/// 受けたら <see cref="Next"/> で次を決める。ここで待つと、画面の側で続きが動くまでの順番が今までと変わるため。
/// 受けない失敗 (読めない、中止など) は、例外のまま呼ぶ側で扱う。
/// </para>
/// </remarks>
internal sealed class PasswordOpening
{
    private readonly PasswordMemory _memory;
    private readonly IPasswordPrompts _prompts;
    private readonly string _archivePath;
    private bool _usingKnown;
    private bool _retry;
    private bool _maybeDamaged;
    private ArchiveFormat _format = ArchiveFormat.Zip;

    internal PasswordOpening(PasswordMemory memory, IPasswordPrompts prompts, string archivePath)
    {
        _memory = memory;
        _prompts = prompts;
        _archivePath = archivePath;
    }

    /// <summary>次に読むときに渡すパスワード。初めは <see langword="null"/>。取り消されたら <see langword="null"/>。</summary>
    public string? Password { get; private set; }

    /// <summary>読めなかったときに、パスワードを尋ねて読み直すことで受ける失敗か。</summary>
    /// <param name="ex">読む処理が投げた例外。</param>
    public bool Handles(Exception ex)
        => (ex is EncryptedHeaderException { PasswordFormat: not null } && Password is null)
           || (Password is not null && ex is WrongPasswordException or WrongPasswordOrDamagedException);

    /// <summary>
    /// <see cref="Handles"/> で受けた失敗のあとで、次に読むパスワードを決める。覚えているものがあればそれを使い、無ければ尋ねる。
    /// </summary>
    /// <param name="ex">受けた失敗。</param>
    /// <returns>読み直すなら true。取り消されたら false で、開かない。</returns>
    public bool Next(Exception ex)
    {
        if (ex is EncryptedHeaderException { PasswordFormat: { } format } && Password is null)
        {
            _format = format;
            if (_memory.TryGet(_archivePath, out var known))
            {
                Password = known;
                _usingKnown = true;
                return true;
            }
        }
        else if (_usingKnown)
        {
            // 覚えていたものが合わない。打ったのは今ではないので、「違います」とは言わずに尋ねる
            _memory.Forget(_archivePath);
            _usingKnown = false;
        }
        else
        {
            _retry = true;
            _maybeDamaged = ex is WrongPasswordOrDamagedException;
        }

        Password = _prompts.AskPassword(new PasswordQuestion(
            _archivePath, _retry, _maybeDamaged, ArchivePasswords.MaxLengthFor(_format)));
        return Password is not null;
    }
}

/// <summary>パスワードを引く書庫の、開いているタブで分かっていること。</summary>
/// <param name="Format">書庫の形式。</param>
/// <param name="Names">名前の読み方 (#335)。</param>
/// <param name="RequiresPassword">暗号化された項目があるか。</param>
internal readonly record struct PasswordTarget(ArchiveFormat Format, NameReading Names, bool RequiresPassword);
