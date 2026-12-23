using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 検査の流れ (#53、#56、#161、#217、#438、#539)。始める前にパスワードを用意するか、パスワードを忘れるか、
/// 結果をどう知らせ、書き直しを提案するかを決める。
/// </summary>
/// <remarks>
/// 画面に依存しない。パスワードは <see cref="PasswordFlow"/> で尋ねる。
/// 進み具合、結果のウィンドウ、書き直しの提案の中身は画面が受け持つ。
/// </remarks>
/// <param name="passwords">パスワードの流れ。</param>
internal sealed class InspectFlow(PasswordFlow passwords)
{
    /// <summary>始める前に、検査に使うパスワードを用意する。</summary>
    /// <remarks>
    /// パスワード付きの書庫では先に用意する。断られても検査は続ける。名前や索引で分かることはパスワードなしでも調べられるため (#56)。
    /// ただし名前まで暗号化した書庫は、パスワードが無いと名前も索引も読めない (#539)。取り消されたら、知らせずに止める。
    /// </remarks>
    /// <param name="target">検査する書庫。</param>
    public InspectStart Begin(InspectTarget target)
    {
        var password = target.RequiresPassword && ArchivePasswords.Supports(target.Format)
            ? passwords.Ensure(target.ArchivePath, target.CheckFormat, target.CheckNames)
            : passwords.Memory.Get(target.ArchivePath);

        return target.HeaderEncrypted && password is null
            ? new InspectStart(Proceed: false, null)
            : new InspectStart(Proceed: true, password);
    }

    /// <summary>検査を終えたら、パスワードが違う項目があれば忘れる。次の操作で尋ね直す (#438)。</summary>
    /// <param name="archivePath">書庫。</param>
    /// <param name="report">検査の結果。</param>
    public void Inspected(string archivePath, InspectionReport report)
        => passwords.Memory.ForgetIf(report.PasswordMismatch, archivePath);

    /// <summary>検査の結果をどう知らせるかを決める。</summary>
    /// <param name="report">検査の結果。</param>
    /// <param name="archivePath">書庫。</param>
    /// <param name="nested">書庫の中の書庫を開いたものか。</param>
    public static InspectOutcome Conclude(InspectionReport report, string archivePath, bool nested)
    {
        // 中断したかったのだから、途中までの結果は出さない。中断したことだけを知らせる (#161)
        if (report.Cancelled)
        {
            return new InspectOutcome(Strings.InspectCancelledStatus, Strings.InspectCancelledMessage, OfferSalvage: false);
        }

        // 一覧は読めたが途中で切れていると分かったら、書き直しを提案する (#217)。
        // 開くときと同じく、先頭から ZIP として読めるものだけ
        var offerSalvage = report.Findings.Any(static f => f.Issue == InspectionIssue.Truncated)
                           && !nested
                           && ZipSalvage.LooksTruncated(archivePath);

        return new InspectOutcome(Summary(report), CancelledMessage: null, offerSalvage);
    }

    /// <summary>検査の結末をステータスバーの一言にする。</summary>
    public static string Summary(InspectionReport report)
    {
        var found = report.DangerCount + report.WarningCount;
        return found == 0 ? Strings.InspectClean : Strings.InspectFound(found);
    }
}

/// <summary>検査する書庫。</summary>
/// <param name="ArchivePath">書庫。</param>
/// <param name="Format">書庫の形式。パスワードを扱える形式かを見る。</param>
/// <param name="RequiresPassword">暗号化された項目があるか。</param>
/// <param name="HeaderEncrypted">名前まで暗号化されているか (#539)。</param>
/// <param name="CheckFormat">パスワードの確かめ方を選ぶ形式 (#365)。</param>
/// <param name="CheckNames">パスワードを確かめるときの名前の読み方 (#335)。</param>
internal sealed record InspectTarget(
    string ArchivePath, ArchiveFormat Format, bool RequiresPassword, bool HeaderEncrypted,
    ArchiveFormat CheckFormat, NameReading CheckNames);

/// <summary>検査を始めるか。</summary>
/// <param name="Proceed">始めるか。名前まで暗号化した書庫でパスワードを取り消されたら false。</param>
/// <param name="Password">検査に使うパスワード。無ければ <see langword="null"/>。</param>
internal sealed record InspectStart(bool Proceed, string? Password);

/// <summary>検査の結果の知らせ方。</summary>
/// <param name="Status">ステータスバーに出す文。</param>
/// <param name="CancelledMessage">中断したときにダイアログに出す文。中断していなければ <see langword="null"/> で、結果のウィンドウを出す。</param>
/// <param name="OfferSalvage">書き直しを提案するか (#217)。</param>
internal sealed record InspectOutcome(string Status, string? CancelledMessage, bool OfferSalvage);
