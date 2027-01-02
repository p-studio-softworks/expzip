using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 書庫を取っておけないまま書き換えたら、その書庫のそれより前の履歴を捨てる (#565)。
/// 残すと、元に戻すときに、Expzip の書き換えを「ほかのソフトで書き換えられた」と取り違える。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class UndoWithoutSnapshotTests
{
    [Fact]
    public void 取っておけないまま書き換えたらそれまでの履歴を捨てる()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        AddFolder(history, archive, "one", store);
        Assert.Equal(UndoKind.NewFolder, history.Peek(archive));
        Assert.Single(Directory.EnumerateFiles(store));

        AddFolderWithoutSnapshot(log, history, archive, "two");

        // 履歴が残っていると、Expzip の書き換えなのに ChangedOutside になる
        Assert.Equal(UndoOutcome.Nothing, history.Undo(archive, out _));
        Assert.Null(history.Peek(archive));
        Assert.Empty(Directory.EnumerateFiles(store));
        Assert.Contains("two/", TestArchives.Names(archive));
    }

    [Fact]
    public void 取っておけなくても書き換えなかったら履歴は残る()
    {
        // 取りやめや失敗で書庫が変わらなければ、前の書き換えは戻せるまま
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        AddFolder(history, archive, "one", store);

        history.Complete(archive, BeginWithoutSnapshot(log, history, archive));

        Assert.Equal(UndoKind.NewFolder, history.Peek(archive));
        Assert.Equal(UndoOutcome.Restored, history.Undo(archive, out _));
        Assert.DoesNotContain("one/", TestArchives.Names(archive));
    }

    [Fact]
    public void 取っておけず書庫も読めないときは履歴を残す()
    {
        // 書き換わったか分からない。ネットワークの書庫などは、あとで読めるようになれば戻せる
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        AddFolder(history, archive, "one", store);

        var away = log.PathOf("away.zip");
        File.Move(archive, away);
        var pending = history.Begin(archive, UndoKind.NewFolder, store);
        Assert.Null(pending);
        history.Complete(archive, pending);
        File.Move(away, archive);

        Assert.Equal(UndoKind.NewFolder, history.Peek(archive));
        Assert.Equal(UndoOutcome.Restored, history.Undo(archive, out _));
        Assert.DoesNotContain("one/", TestArchives.Names(archive));
    }

    [Fact]
    public void 履歴を捨てたあとの書き換えは戻せる()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        AddFolder(history, archive, "one", store);
        AddFolderWithoutSnapshot(log, history, archive, "two");
        AddFolder(history, archive, "three", store);

        Assert.Equal(UndoOutcome.Restored, history.Undo(archive, out _));

        var names = TestArchives.Names(archive);
        Assert.Contains("one/", names);
        Assert.Contains("two/", names);
        Assert.DoesNotContain("three/", names);
        Assert.Equal(UndoOutcome.Nothing, history.Undo(archive, out _));
    }

    [Fact]
    public void ほかの書庫の履歴は消えない()
    {
        using var log = new TraceLog();
        var archive = TestArchives.Make(log, sharpZipLib: false);
        var other = log.PathOf("other.zip");
        File.Copy(archive, other);
        var store = Directory.CreateDirectory(log.PathOf("undo")).FullName;
        var history = new UndoHistory();
        AddFolder(history, archive, "one", store);
        AddFolder(history, other, "one", store);

        AddFolderWithoutSnapshot(log, history, archive, "two");

        Assert.Null(history.Peek(archive));
        Assert.Equal(UndoKind.NewFolder, history.Peek(other));
        Assert.Equal(UndoOutcome.Restored, history.Undo(other, out _));
        Assert.DoesNotContain("one/", TestArchives.Names(other));
    }

    /// <summary>書庫を取っておいてから、フォルダーを 1 つ作る。</summary>
    private static void AddFolder(UndoHistory history, string archive, string name, string store)
    {
        var pending = history.Begin(archive, UndoKind.NewFolder, store);
        Assert.NotNull(pending);
        Assert.Equal(FolderCreation.Created, ZipArchiveWriter.CreateFolder(archive, name, CancellationToken.None));
        history.Complete(archive, pending);
    }

    /// <summary>書庫を取っておけないまま、フォルダーを 1 つ作る。</summary>
    private static void AddFolderWithoutSnapshot(TraceLog log, UndoHistory history, string archive, string name)
    {
        var pending = BeginWithoutSnapshot(log, history, archive);
        Assert.Equal(FolderCreation.Created, ZipArchiveWriter.CreateFolder(archive, name, CancellationToken.None));
        history.Complete(archive, pending);
    }

    /// <summary>取っておく場所の名前にファイルを置き、書庫を取っておけないようにして呼ぶ。</summary>
    private static UndoHistory.Pending? BeginWithoutSnapshot(TraceLog log, UndoHistory history, string archive)
    {
        var blocked = log.PathOf("blocked");
        File.WriteAllText(blocked, string.Empty);
        var pending = history.Begin(archive, UndoKind.NewFolder, blocked);
        Assert.Null(pending);
        return pending;
    }
}
