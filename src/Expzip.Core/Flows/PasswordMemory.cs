using System.Diagnostics.CodeAnalysis;
using Expzip.Archives;

namespace Expzip.Flows;

/// <summary>
/// 開いている間だけ覚えておく、書庫ごとのパスワード (#20)。最後に合ったもの。
/// </summary>
/// <remarks>
/// メモリーにだけ置く。設定ファイルには書かない。持ち出されると書庫を守る意味が無くなるため。ログや例外の文にも入れない。
/// タブを閉じた時点でその書庫の分を捨てる。開き直せば改めて尋ねる。
/// 使うたびに、その操作で読む項目の範囲で確かめ直す。項目ごとに別のパスワードが付いた書庫では、
/// 覚えたものが選んだ項目に合うとは限らないため (#438)。パスワードが違う項目があったと分かったら忘れる。
/// 書庫のパスは大文字と小文字を区別せずに比べる。
/// </remarks>
internal sealed class PasswordMemory
{
    private readonly Dictionary<string, string> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>覚えているパスワードを引く。</summary>
    public bool TryGet(string archivePath, [NotNullWhen(true)] out string? password)
        => _known.TryGetValue(archivePath, out password);

    /// <summary>覚えているパスワード。覚えていなければ <see langword="null"/>。</summary>
    public string? Get(string archivePath) => _known.GetValueOrDefault(archivePath);

    /// <summary>合ったパスワードを覚える。前に覚えていたものは置き換える。</summary>
    public void Remember(string archivePath, string password) => _known[archivePath] = password;

    /// <summary>
    /// 覚えているパスワードを差し替える (#63)。<see langword="null"/> なら忘れる (パスワードを外したとき)。
    /// </summary>
    public void Replace(string archivePath, string? password)
    {
        if (password is null)
        {
            _known.Remove(archivePath);
        }
        else
        {
            _known[archivePath] = password;
        }
    }

    /// <summary>覚えているパスワードを忘れる。次の操作で尋ね直す。</summary>
    /// <remarks>
    /// タブを閉じたときも呼ぶ (#20)。閉じたあとも覚えていると、席を外している間に開き直されたときに素通しになる。
    /// </remarks>
    public void Forget(string archivePath) => _known.Remove(archivePath);

    /// <summary>
    /// パスワードが違う項目があったと分かったら、覚えたパスワードを忘れる (#438)。次の操作で尋ね直す。
    /// 打ち間違えたパスワードが確かめを偶然通ったときも、これで入力し直せる。
    /// </summary>
    public void ForgetIf(bool mismatch, string archivePath)
    {
        if (mismatch)
        {
            _known.Remove(archivePath);
        }
    }

    /// <summary>
    /// 書き換えで、残す暗号化された項目を読めずに止まったら、覚えたパスワードを忘れる (#442)。
    /// AES の項目を開けたあとに読めず、データが壊れていると知らせるときも忘れる (#452)。
    /// 打ち間違えたパスワードが確かめを偶然通ったときも、次の操作で入力し直せる。対応していない方式の項目では忘れない。
    /// </summary>
    public void ForgetAfterRewrite(Exception ex, string archivePath)
        => ForgetIf(ex is RewriteReadException { ForgetsPassword: true }, archivePath);

    /// <summary>パスワードを文に出さない。</summary>
    public override string ToString() => nameof(PasswordMemory);
}
