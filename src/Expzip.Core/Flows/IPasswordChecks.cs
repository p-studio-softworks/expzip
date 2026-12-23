using Expzip.Archives;

namespace Expzip.Flows;

/// <summary>
/// パスワードの流れ (<see cref="PasswordFlow"/>) が書庫を読んで確かめること。ふだんは <see cref="ArchivePasswordChecks"/> を使い、テストは偽物で応える。
/// </summary>
internal interface IPasswordChecks
{
    /// <summary>尋ねる前に、尋ねても読めない書庫かを確かめる (#365)。</summary>
    /// <returns>読めない理由。尋ねてよければ <see langword="null"/>。</returns>
    string? RefusalBeforeAsking(string archivePath, ArchiveFormat format);

    /// <summary>パスワードが合っているかを確かめる (#438)。</summary>
    PasswordCheckResult Check(
        string archivePath, ArchiveFormat format, string password, NameReading names, EntrySelection? scope);
}

/// <summary>書庫を読んで確かめる (<see cref="ArchivePasswords"/>)。</summary>
internal sealed class ArchivePasswordChecks : IPasswordChecks
{
    /// <summary>ただ 1 つの値。状態を持たない。</summary>
    public static ArchivePasswordChecks Instance { get; } = new();

    private ArchivePasswordChecks()
    {
    }

    /// <inheritdoc/>
    public string? RefusalBeforeAsking(string archivePath, ArchiveFormat format)
        => ArchivePasswords.RefusalBeforeAsking(archivePath, format);

    /// <inheritdoc/>
    public PasswordCheckResult Check(
        string archivePath, ArchiveFormat format, string password, NameReading names, EntrySelection? scope)
        => ArchivePasswords.Check(archivePath, format, password, names, scope);
}
