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
    /// 書庫を開く。名前まで暗号化した書庫 (#539) では、読む処理が形式を添えて知らせてきたときだけパスワードを尋ね、開き直す。
    /// </summary>
    /// <remarks>
    /// 名前まで暗号化した書庫は、パスワードが無いと一覧を作れない。確かめは、開く処理の中で見出しを解いて行う。
    /// 覚えているパスワード (外で書き換えられたときの読み直しなど) があれば、先にそれで読む。
    /// 覚えていたものが合わなければ忘れ、「違います」とは言わずに尋ねる。
    /// 開けたパスワードは、ここでは覚えない。開いたものを画面に出すと決めたあとで、呼ぶ側が <see cref="PasswordMemory.Remember"/> で覚える。
    /// パスワードの尋ね直しと取り消し以外の失敗 (読めない、中止など) は、例外のまま呼ぶ側に返す。
    /// </remarks>
    /// <typeparam name="T">開いた中身。</typeparam>
    /// <param name="archivePath">書庫。</param>
    /// <param name="read">パスワード (無ければ <see langword="null"/>) を渡して書庫を読む。</param>
    /// <returns>開いた中身と、読むのに使ったパスワード。取り消されたら <see cref="PasswordOpenResult{T}.Cancelled"/> が立つ。</returns>
    public async Task<PasswordOpenResult<T>> OpenAsync<T>(string archivePath, Func<string?, Task<T>> read)
        where T : class
    {
        string? password = null;
        var usingKnown = false;
        var retry = false;
        var maybeDamaged = false;
        var passwordFormat = ArchiveFormat.Zip;
        while (true)
        {
            try
            {
                // 画面から呼ばれたら、読み終えたあとも画面の側で続ける。尋ねるのは画面なので、ConfigureAwait(false) にしない
                var value = await read(password);
                return new PasswordOpenResult<T>(value, password);
            }
            catch (EncryptedHeaderException ex) when (ex.PasswordFormat is not null && password is null)
            {
                passwordFormat = ex.PasswordFormat.Value;
                if (Memory.TryGet(archivePath, out var known))
                {
                    password = known;
                    usingKnown = true;
                    continue;
                }
            }
            catch (Exception ex) when (password is not null && ex is WrongPasswordException or WrongPasswordOrDamagedException)
            {
                if (usingKnown)
                {
                    // 覚えていたものが合わない。打ったのは今ではないので、「違います」とは言わずに尋ねる
                    Memory.Forget(archivePath);
                    usingKnown = false;
                }
                else
                {
                    retry = true;
                    maybeDamaged = ex is WrongPasswordOrDamagedException;
                }
            }

            password = prompts.AskPassword(new PasswordQuestion(
                archivePath, retry, maybeDamaged, ArchivePasswords.MaxLengthFor(passwordFormat)));
            if (password is null)
            {
                // 取り消したら開かない。頼まれた操作を取りやめただけなので、知らせない
                return new PasswordOpenResult<T>(null, null, Cancelled: true);
            }
        }
    }
}

/// <summary>パスワードを引く書庫の、開いているタブで分かっていること。</summary>
/// <param name="Format">書庫の形式。</param>
/// <param name="Names">名前の読み方 (#335)。</param>
/// <param name="RequiresPassword">暗号化された項目があるか。</param>
internal readonly record struct PasswordTarget(ArchiveFormat Format, NameReading Names, bool RequiresPassword);

/// <summary>パスワードを尋ねながら書庫を開いた結果 (#539)。</summary>
/// <typeparam name="T">開いた中身。</typeparam>
/// <param name="Value">開いた中身。取り消されたら <see langword="null"/>。</param>
/// <param name="Password">読むのに使ったパスワード。要らなかったら <see langword="null"/>。</param>
/// <param name="Cancelled">パスワードを尋ねて取り消されたか。</param>
internal readonly record struct PasswordOpenResult<T>(T? Value, string? Password, bool Cancelled = false)
    where T : class;
