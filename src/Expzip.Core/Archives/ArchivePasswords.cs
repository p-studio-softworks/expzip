namespace Expzip.Archives;

/// <summary>
/// パスワードを尋ねて読める形式と、形式ごとのパスワードの確かめ方 (#20、#365)。
/// </summary>
/// <remarks>
/// 尋ね方と覚え方は形式によらず同じ (<see cref="Flows.PasswordFlow"/>)。確かめる部分だけを形式ごとに分ける。
/// ZIP、7z、RAR を扱う。
/// </remarks>
internal static class ArchivePasswords
{
    /// <summary>
    /// 7z と RAR のパスワードを尋ねるときに入力できる長さ (文字の数) の上限 (#365)。
    /// </summary>
    /// <remarks>
    /// 7z と RAR の鍵は、パスワードを含む値を繰り返しハッシュして作るので、長いパスワードほど 1 回の時間が延びる。
    /// RAR を作るツールも 127 文字までしか使わない。
    /// ZIP には効かせない。ZIP は尋ねるときも付ける・変えるときも長さを限らない (#365 の前と同じ)。
    /// </remarks>
    public const int MaxLength = 127;

    /// <summary>
    /// パスワードを尋ねるときに入力できる長さの上限 (#365)。限らない形式 (ZIP) では <see langword="null"/>。
    /// </summary>
    public static int? MaxLengthFor(ArchiveFormat format)
        => format is ArchiveFormat.SevenZip or ArchiveFormat.Rar ? MaxLength : null;

    /// <summary>パスワードを尋ねて読める形式か。</summary>
    public static bool Supports(ArchiveFormat format)
        => ArchiveFormats.IsZipBased(format) || format is ArchiveFormat.SevenZip or ArchiveFormat.Rar;

    /// <summary>
    /// 尋ねる前に、尋ねても読めない書庫かを確かめる (#365)。
    /// </summary>
    /// <returns>読めない理由。尋ねてよければ <see langword="null"/>。</returns>
    public static string? RefusalBeforeAsking(string path, ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => SevenZipEncryption.RefusalBeforeAsking(path),
        ArchiveFormat.Rar => RarEncryption.RefusalBeforeAsking(path),
        _ => null,
    };

    /// <summary>パスワードが合っているかを、形式ごとの方法で確かめる。</summary>
    /// <param name="path">書庫。</param>
    /// <param name="format">書庫の形式。</param>
    /// <param name="password">確かめるパスワード。</param>
    /// <param name="names">名前の読み方 (#335)。ZIP と RAR が使う。</param>
    /// <param name="scope">これから読む項目。書庫全体と書き換えでは <see langword="null"/>。</param>
    /// <remarks>
    /// 合わなかったときに、パスワードの間違いと書庫の壊れを見分けられなければ、<see cref="PasswordCheckResult.MaybeDamaged"/> が立つ
    /// (7z と、確かめの値の無い RAR)。尋ね直すときに「パスワードが違うか、書庫が壊れています」と言う。
    /// </remarks>
    public static PasswordCheckResult Check(
        string path, ArchiveFormat format, string password, NameReading names, EntrySelection? scope)
        => format switch
        {
            ArchiveFormat.SevenZip => SevenZipEncryption.CheckPassword(path, password, scope),
            ArchiveFormat.Rar => RarEncryption.CheckPassword(path, password, names, scope),
            _ => ZipEncryption.CheckPassword(path, password, names, scope),
        };
}
