using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 書庫の中で項目を移す流れ (<see cref="MoveFlow"/>)。動かせる先か、移した先の重なり、
/// 暗号化の有無による書き方、結果と失敗の文、元に戻せることの案内。
/// </summary>
public sealed class MoveFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipMoveFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 動かせる先か (CanMoveTo) ----

    [Theory]
    [InlineData("top.txt", false, "", false)] // 元と同じ場所 (いちばん上)
    [InlineData("docs/a.txt", false, "docs", false)] // 元と同じ場所
    [InlineData("docs/sub", true, "docs", false)]
    [InlineData("docs", true, "docs", false)] // 自分自身
    [InlineData("docs", true, "docs/sub", false)] // 自分の配下
    [InlineData("docs", true, "docs/sub/deep", false)]
    [InlineData("top.txt", false, "docs", true)]
    [InlineData("docs/a.txt", false, "", true)]
    [InlineData("docs/a.txt", false, "docs/sub", true)]
    [InlineData("docs/sub", true, "", true)]
    [InlineData("docs", true, "docs2", true)] // 名前の初めが同じだけの、別のフォルダー
    [InlineData("docs", true, "DOCS", true)] // 大文字と小文字だけが違えば、別のフォルダー
    [InlineData("docs", false, "docs/sub", true)] // フォルダーと同じ名前のファイル
    public void 元と同じ場所と自分自身と自分の配下へは動かせない(string path, bool isFolder, string target, bool expected)
        => Assert.Equal(expected, MoveFlow.CanMoveTo([Item(path, isFolder)], Folder(target)));

    [Fact]
    public void 一個でも動かせなければ全体を動かさない()
        => Assert.False(MoveFlow.CanMoveTo([Item("top.txt"), Item("docs/a.txt")], Folder("docs")));

    // ---- 重なりと付け替え (Plan) ----

    [Fact]
    public void 移す先のフォルダーの中のパスに付け替える()
    {
        var plan = MoveFlow.Plan([Item("top.txt"), Item("other", isFolder: true)], Folder("docs"));

        Assert.Null(plan.Conflict);
        Assert.Equal(
            [new PathChange("top.txt", "docs/top.txt", IsFolder: false), new PathChange("other", "docs/other", IsFolder: true)],
            plan.Changes);
    }

    [Fact]
    public void いちばん上へ移すときは区切りを付けない()
        => Assert.Equal(
            [new PathChange("docs/sub", "sub", IsFolder: true)],
            MoveFlow.Plan([Item("docs/sub", isFolder: true)], Folder("")).Changes);

    [Theory]
    [InlineData("other/a.txt", false)]
    [InlineData("other/A.TXT", false)]
    [InlineData("other/a.txt", true)] // ファイルとフォルダーでも重なる
    [InlineData("other/sub", false)]
    [InlineData("other/SUB", true)]
    public void 移す先に同じ名前があれば断る(string path, bool isFolder)
    {
        var item = Item(path, isFolder);
        var plan = MoveFlow.Plan([Item("top.txt"), item], Folder("docs"));

        Assert.Empty(plan.Changes);
        Assert.Equal(Strings.MoveConflict("  " + item.Name), plan.Conflict);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void 重なった名前は五個まで並べ残りの数は言わない(int count)
    {
        var names = Enumerable.Range(1, count).Select(static i => $"f{i}.txt").ToList();
        var target = Tree([.. names.Select(static n => "docs/" + n)]).Folders.Single();

        var expected = string.Join(Environment.NewLine, names.Take(5).Select(static n => "  " + n));
        Assert.Equal(
            Strings.MoveConflict(expected),
            MoveFlow.Plan([.. names.Select(static n => Item(n))], target).Conflict);
    }

    // ---- 書き方 (Write) ----

    [Fact]
    public void パスワードの要らない書庫では暗号化せずに移す()
    {
        var zip = Zip("plain.zip", "top.txt", "other/b.txt", "docs/a.txt");

        var result = MoveFlow.Write(
            zip,
            [new PathChange("top.txt", "docs/top.txt", IsFolder: false), new PathChange("other", "docs/other", IsFolder: true)],
            null, null, CancellationToken.None);

        Assert.Equal(new RenameResult(2, Cancelled: false), result);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(
            ["docs/a.txt", "docs/other/b.txt", "docs/top.txt"], archive.Entries.Select(static e => e.FullName).Order());
        using var reader = new StreamReader(archive.GetEntry("docs/other/b.txt")!.Open());
        Assert.Equal("other/b.txt", reader.ReadToEnd());
    }

    [Fact]
    public void パスワード付きの書庫では同じパスワードのまま移す()
    {
        var zip = Zip("locked.zip", "top.txt", "docs/a.txt");
        Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));

        var result = MoveFlow.Write(
            zip, [new PathChange("top.txt", "docs/top.txt", IsFolder: false)], Password, null, CancellationToken.None);

        Assert.Equal(new RenameResult(1, Cancelled: false), result);
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = Password };
        Assert.Null(archive.GetEntry("top.txt"));
        Assert.All(["docs/a.txt", "docs/top.txt"], name => Assert.True(archive.GetEntry(name).IsCrypted));
        using var reader = new StreamReader(archive.GetInputStream(archive.GetEntry("docs/top.txt")));
        Assert.Equal("top.txt", reader.ReadToEnd());
    }

    // ---- 別々のフォルダーの同じ名前の項目 (#570) ----

    [Theory]
    [InlineData("a/x.txt", false, "b/x.txt", false)]
    [InlineData("a/x.txt", false, "b/X.TXT", false)] // 大文字と小文字だけが違う名前も、移す先との重なりと同じく断る
    [InlineData("a/box", true, "b/box", true)] // フォルダーどうし
    [InlineData("a/x.txt", false, "b/x.txt", true)] // ファイルとフォルダー
    public void 別々のフォルダーの同じ名前の項目を一緒に移すときは断る(string first, bool firstIsFolder, string second, bool secondIsFolder)
    {
        var plan = MoveFlow.Plan([Item("top.txt"), Item(first, firstIsFolder), Item(second, secondIsFolder)], Folder("docs"));

        Assert.Empty(plan.Changes);
        Assert.Equal(Strings.MoveSameNames("  " + Item(first).Name), plan.Conflict);
    }

    [Fact]
    public void 同じ名前は一回だけ並べる()
        => Assert.Equal(
            Strings.MoveSameNames("  x.txt" + Environment.NewLine + "  y.txt"),
            MoveFlow.Plan(
                [Item("a/x.txt"), Item("b/x.txt"), Item("c/x.txt"), Item("a/y.txt"), Item("b/y.txt"), Item("a/z.txt")],
                Folder("docs")).Conflict);

    [Fact]
    public void 移す先との重なりもあるときはその文を先に出す()
        => Assert.Equal(
            Strings.MoveConflict("  a.txt") + Environment.NewLine + Environment.NewLine + Strings.MoveSameNames("  a.txt"),
            MoveFlow.Plan([Item("x/a.txt"), Item("y/a.txt")], Folder("docs")).Conflict);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 同じ名前の行き先が二つできる移動は書庫を変えずに止める(bool locked)
    {
        var zip = Zip("same.zip", "a/x.txt", "b/x.txt", "c/keep.txt");
        var password = locked ? Password : null;
        if (locked)
        {
            Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));
        }

        var before = File.ReadAllBytes(zip);

        Assert.ThrowsAny<IOException>(() => MoveFlow.Write(
            zip,
            [new PathChange("a/x.txt", "c/x.txt", IsFolder: false), new PathChange("b/x.txt", "c/x.txt", IsFolder: false)],
            password, null, CancellationToken.None));

        Assert.Equal(before, File.ReadAllBytes(zip));
        Assert.Equal([zip], Directory.GetFiles(_work.FullName));
    }

    // ---- 結果と失敗の文 (Judge、Failed) ----

    [Fact]
    public void 控えがあれば戻せることを添える()
        => Assert.Equal(
            new MoveOutcome(Reopen: true, Strings.WithUndoHint(Strings.MoveDone(2))),
            MoveFlow.Judge(new RenameResult(7, Cancelled: false), itemCount: 2, undoable: true));

    [Fact]
    public void 控えが無ければ戻せることを添えない()
        => Assert.Equal(
            new MoveOutcome(Reopen: true, Strings.MoveDone(2)),
            MoveFlow.Judge(new RenameResult(7, Cancelled: false), itemCount: 2, undoable: false));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 中断したら読み直さず戻せることも添えない(bool undoable)
        => Assert.Equal(
            new MoveOutcome(Reopen: false, Strings.MoveCancelled),
            MoveFlow.Judge(new RenameResult(0, Cancelled: true), itemCount: 2, undoable));

    [Fact]
    public void 失敗したら理由を知らせパスワードで読めなかったときだけ忘れる()
    {
        var memory = new PasswordMemory();
        var flow = new MoveFlow(memory);
        memory.Remember(Archive, Password);

        var disk = new IOException("disk");
        Assert.Equal(Strings.MoveFailed(Strings.Reason(disk)), flow.Failed(Archive, disk));
        Assert.Equal(Password, memory.Get(Archive));

        var unread = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);
        Assert.Equal(Strings.MoveFailed(Strings.Reason(unread)), flow.Failed(Archive, unread));
        Assert.False(memory.TryGet(Archive, out _));
    }

    // ---- 組み立て ----

    private static MoveItem Item(string path, bool isFolder = false)
        => new(path, path[(path.LastIndexOf('/') + 1)..], isFolder);

    /// <summary>見本の書庫の、そのパスのフォルダー。</summary>
    private static ArchiveFolder Folder(string path)
    {
        var folder = Tree(
            "top.txt", "docs/a.txt", "docs/sub/c.txt", "docs/sub/deep/d.txt", "docs2/e.txt", "DOCS/f.txt", "other/b.txt");
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            folder = folder.Folders.Single(f => f.Name == name);
        }

        return folder;
    }

    private static ArchiveFolder Tree(params string[] files)
    {
        var builder = new ArchiveTreeBuilder(Archive);
        foreach (var file in files)
        {
            builder.AddFile(file, 1, 1, compressedLengthKnown: true, default);
        }

        return builder.Build(Archive, ArchiveFormat.Zip).Root;
    }

    /// <summary>中身がその項目の名前と同じ書庫を作る。</summary>
    private string Zip(string name, params string[] entries)
    {
        var path = Path.Combine(_work.FullName, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(entry);
        }

        return path;
    }
}
