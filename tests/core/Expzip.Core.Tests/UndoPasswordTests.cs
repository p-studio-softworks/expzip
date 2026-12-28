using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// パスワードの変更は元に戻せない (#509)。取っておくと、パスワードを設定する前の平文の書庫が、
/// Expzip を閉じるまで一時フォルダーの置き場に残る。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class UndoPasswordTests
{
    private const string Secret = "Kagi-2026";

    [Fact]
    public void パスワードを設定するときは書庫を取っておかない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = log.PathOf("undo");
        var history = new UndoHistory();

        var pending = history.Begin(archive, UndoKind.Password, store);
        Assert.NotNull(pending);
        Assert.Null(pending.Snapshot);
        Assert.False(Directory.Exists(store));

        Assert.True(ZipEncryptedWriter.ChangePassword(archive, null, Secret, null, CancellationToken.None));
        history.Complete(archive, pending);

        Assert.Null(history.Peek(archive));
        Assert.Equal(UndoOutcome.Nothing, history.Undo(archive, out _));
    }

    [Fact]
    public void パスワードを設定したらそれまでの平文の書庫も消す()
    {
        // 削除の前の書庫は平文。残すと、パスワードを設定したあとも平文の中身が置き場に残り、戻すと平文に戻る
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();

        var deleting = history.Begin(archive, UndoKind.Delete, store);
        Assert.NotNull(deleting);
        ZipArchiveWriter.Delete(archive, new HashSet<string> { "b.txt" }, [], CancellationToken.None);
        history.Complete(archive, deleting);
        Assert.Equal(UndoKind.Delete, history.Peek(archive));
        Assert.Single(Directory.EnumerateFiles(store));

        var setting = history.Begin(archive, UndoKind.Password, store);
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, null, Secret, null, CancellationToken.None));
        history.Complete(archive, setting);

        Assert.Null(history.Peek(archive));
        Assert.Empty(Directory.EnumerateFiles(store));
        Assert.Equal(UndoOutcome.Nothing, history.Undo(archive, out _));
        Assert.True(IsEncrypted(archive));
    }

    [Fact]
    public void パスワードを変えなかったらそれまでの履歴は残る()
    {
        // 取りやめや失敗で書庫が変わらなければ、前の書き換えは戻せるまま
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();

        var deleting = history.Begin(archive, UndoKind.Delete, store);
        ZipArchiveWriter.Delete(archive, new HashSet<string> { "b.txt" }, [], CancellationToken.None);
        history.Complete(archive, deleting);

        var setting = history.Begin(archive, UndoKind.Password, store);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            Assert.False(ZipEncryptedWriter.ChangePassword(archive, null, Secret, null, cancellation.Token));
        }

        history.Complete(archive, setting);

        Assert.Equal(UndoKind.Delete, history.Peek(archive));
        Assert.Equal(UndoOutcome.Restored, history.Undo(archive, out _));
        Assert.Contains("b.txt", TestArchives.Names(archive));
    }

    [Fact]
    public void パスワードを削除したときも戻せない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, null, Secret, null, CancellationToken.None));
        var history = new UndoHistory();

        var removing = history.Begin(archive, UndoKind.Password, store);
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, Secret, null, null, CancellationToken.None));
        history.Complete(archive, removing);

        Assert.Null(history.Peek(archive));
        Assert.Empty(Directory.EnumerateFiles(store));
        Assert.False(IsEncrypted(archive));
    }

    /// <summary>先頭の項目の暗号化の印。</summary>
    private static bool IsEncrypted(string archive)
    {
        var bytes = File.ReadAllBytes(archive);
        return (bytes[6] & 1) == 1;
    }
}
