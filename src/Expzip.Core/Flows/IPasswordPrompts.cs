namespace Expzip.Flows;

/// <summary>
/// パスワードの流れ (<see cref="PasswordFlow"/>) が画面に頼むこと。画面はダイアログで、テストは偽物で応える。
/// </summary>
internal interface IPasswordPrompts
{
    /// <summary>パスワードを尋ねる。</summary>
    /// <returns>打ったパスワード。取り消されたら <see langword="null"/>。</returns>
    string? AskPassword(PasswordQuestion question);

    /// <summary>尋ねても読めない書庫なので、尋ねずに理由を知らせる (#365)。</summary>
    /// <param name="refusal">読めない理由。</param>
    void ShowRefused(string refusal);

    /// <summary>書庫を読めずにパスワードを確かめられなかったことを知らせる (#438)。</summary>
    /// <param name="reason">読めなかった理由。</param>
    void ShowUnreadable(string? reason);
}

/// <summary>パスワードの尋ね方。</summary>
/// <param name="ArchivePath">書庫。</param>
/// <param name="Retry">前に打ったパスワードが違ったか。</param>
/// <param name="MaybeDamaged">
/// 前の確かめで、パスワードの間違いと書庫の壊れを見分けられなかったか (7z と、確かめの値の無い RAR、#365)。
/// 尋ね直すときに、壊れている見込みも言う。
/// </param>
/// <param name="MaxLength">入力できる長さの上限 (#365)。限らない形式 (ZIP) では <see langword="null"/>。</param>
/// <param name="Rar4Unsupported">
/// 前の確かめが、RAR4 を SharpCompress が正しく扱えないパスワードで確かめて合わなかったか (#365、#547)。
/// 尋ね直すときに、対応していないと言う。
/// </param>
internal readonly record struct PasswordQuestion(
    string ArchivePath, bool Retry, bool MaybeDamaged, int? MaxLength, bool Rar4Unsupported = false);
