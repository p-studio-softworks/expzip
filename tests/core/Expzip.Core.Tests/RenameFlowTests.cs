using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 名前を変える流れと、新しいフォルダーを作る流れ (<see cref="RenameFlow"/>)。入力された名前の確かめ、空いている名前の決め方、
/// 読み直したあとに見る場所、暗号化の有無による書き方、結果と失敗の文。
/// </summary>
public sealed class RenameFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipRenameFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 名前の確かめ (Decide) ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a.txt")]
    [InlineData("  a.txt ")]
    public void 空か今と同じ名前なら何もしない(string text)
        => Assert.Equal(new RenameDecision(null, null), DecideFile(text));

    [Theory]
    [InlineData("x/y.txt")]
    [InlineData(@"x\y.txt")]
    [InlineData("/")]
    [InlineData("a*/b")]
    public void 区切りの文字は断る(string text)
        => Assert.Equal(new RenameDecision(null, Strings.RenameSeparatorNotAllowed), DecideFile(text));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" .. ")]
    public void 点だけの名前は断る(string text)
        => Assert.Equal(new RenameDecision(null, Strings.RenameReservedName), DecideFile(text));

    [Fact]
    public void 使えない文字は初めに見つけたものを挙げて断る()
    {
        // 使えない文字は OS で違うので、その OS のものから選ぶ
        var invalid = Path.GetInvalidFileNameChars().Where(static c => c is not ('/' or '\\')).Take(2).ToArray();

        Assert.Equal(
            new RenameDecision(null, Strings.RenameInvalidCharacter(invalid[^1])),
            DecideFile($"no{invalid[^1]}te{invalid[0]}s.txt"));
    }

    [Theory]
    [InlineData("b.txt")]
    [InlineData("B.TXT")]
    [InlineData("sub")]
    [InlineData("SUB")]
    public void 同じフォルダーのファイルやフォルダーと重なれば断る(string text)
        => Assert.Equal(new RenameDecision(null, Strings.RenameDuplicate(text)), DecideFile(text));

    [Fact]
    public void ほかのフォルダーにある名前とは重ならない()
        => Assert.Null(DecideFile("top.txt").Problem);

    [Fact]
    public void 大文字と小文字だけの変更は自分とは重ならない()
    {
        var docs = Docs();
        var sub = docs.Folders.Single();

        Assert.Equal(new PathChange("docs/a.txt", "docs/A.txt", IsFolder: false), DecideFile("A.txt").Plan?.Change);
        Assert.Equal(
            new PathChange("docs/sub", "docs/SUB", IsFolder: true),
            RenameFlow.Decide(new RenameTarget(sub.Name, docs, sub, null), "SUB", docs).Plan?.Change);
    }

    [Fact]
    public void 同じ名前の項目がもう一つあれば大文字と小文字だけの変更も断る()
    {
        var root = Tree("a.txt", "a.txt");

        Assert.Equal(
            Strings.RenameDuplicate("A.txt"),
            RenameFlow.Decide(new RenameTarget("a.txt", root, null, root.Files[0]), "A.txt", root).Problem);
    }

    // ---- 付け替えと、読み直したあとに見る場所 (Decide) ----

    [Fact]
    public void 前後の空白を除いた名前に変えて見ていたフォルダーへ戻る()
        => Assert.Equal(
            new RenameDecision(new RenamePlan(new PathChange("docs/a.txt", "docs/new.txt", IsFolder: false), "docs"), null),
            DecideFile("  new.txt "));

    [Fact]
    public void いちばん上のファイルなら区切りを付けない()
    {
        var root = Tree("a.txt");

        Assert.Equal(
            new RenamePlan(new PathChange("a.txt", "b.txt", IsFolder: false), string.Empty),
            RenameFlow.Decide(new RenameTarget("a.txt", root, null, root.Files[0]), "b.txt", root).Plan);
    }

    [Fact]
    public void 検索の結果では項目の入っているフォルダーの中で変え見ていた場所へ戻る()
    {
        var docs = Docs();

        Assert.Equal(
            new RenamePlan(new PathChange("docs/a.txt", "docs/top.txt", IsFolder: false), string.Empty),
            RenameFlow.Decide(File(docs), "top.txt", docs.Parent!).Plan);
    }

    [Fact]
    public void いちばん上で見ていたフォルダーを変えたらいちばん上を見る()
    {
        var docs = Docs();
        var root = docs.Parent!;

        Assert.Equal(
            new RenamePlan(new PathChange("docs", "papers", IsFolder: true), null),
            RenameFlow.Decide(new RenameTarget("docs", root, docs, null), "papers", root).Plan);
    }

    [Fact]
    public void 見ているフォルダーそのものを変えたら新しい名前のフォルダーを見る()
    {
        var docs = Docs();
        var sub = docs.Folders.Single();

        Assert.Equal(
            new RenamePlan(new PathChange("docs/sub", "docs/sub2", IsFolder: true), "docs/sub2"),
            RenameFlow.Decide(new RenameTarget("sub", docs, sub, null), "sub2", sub).Plan);
    }

    // ---- 書き方 (Write) ----

    [Fact]
    public void パスワードの要らない書庫では暗号化せずに名前を変える()
    {
        var zip = Zip("plain.zip", "docs/a.txt", "docs/b.txt", "top.txt");

        var result = RenameFlow.Write(
            zip, new PathChange("docs", "papers", IsFolder: true), null, null, CancellationToken.None);

        Assert.Equal(new RenameResult(2, Cancelled: false), result);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(["papers/a.txt", "papers/b.txt", "top.txt"], archive.Entries.Select(static e => e.FullName).Order());
        using var reader = new StreamReader(archive.GetEntry("papers/a.txt")!.Open());
        Assert.Equal("docs/a.txt", reader.ReadToEnd());
    }

    [Fact]
    public void パスワード付きの書庫では同じパスワードのまま名前を変える()
    {
        var zip = Zip("locked.zip", "a.txt", "b.txt");
        Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));

        var result = RenameFlow.Write(
            zip, new PathChange("a.txt", "c.txt", IsFolder: false), Password, null, CancellationToken.None);

        Assert.Equal(new RenameResult(1, Cancelled: false), result);
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = Password };
        Assert.Null(archive.GetEntry("a.txt"));
        Assert.All(["b.txt", "c.txt"], name => Assert.True(archive.GetEntry(name).IsCrypted));
        using var reader = new StreamReader(archive.GetInputStream(archive.GetEntry("c.txt")));
        Assert.Equal("a.txt", reader.ReadToEnd());
    }

    // ---- 結果と失敗の文 (Judge、Failed) ----

    [Fact]
    public void 変えたら読み直して数を言い戻せることは添えない()
        => Assert.Equal(
            new RenameOutcome(Reopen: true, Strings.RenameDone(3)), RenameFlow.Judge(new RenameResult(3, Cancelled: false)));

    [Fact]
    public void 中断したら読み直さない()
        => Assert.Equal(
            new RenameOutcome(Reopen: false, Strings.RenameCancelled),
            RenameFlow.Judge(new RenameResult(0, Cancelled: true)));

    [Fact]
    public void 失敗したら理由を知らせパスワードで読めなかったときだけ忘れる()
    {
        var memory = new PasswordMemory();
        var flow = new RenameFlow(memory);
        memory.Remember(Archive, Password);

        var disk = new IOException("disk");
        Assert.Equal(Strings.RenameFailed(Strings.Reason(disk)), flow.Failed(Archive, disk));
        Assert.Equal(Password, memory.Get(Archive));

        var unread = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);
        Assert.Equal(Strings.RenameFailed(Strings.Reason(unread)), flow.Failed(Archive, unread));
        Assert.False(memory.TryGet(Archive, out _));
    }

    // ---- 新しいフォルダー (PlanFolder、CreateFolder、CreateFolderFailed) ----

    [Fact]
    public void 空いていれば番号を付けない()
    {
        var name = Strings.NewFolderName;

        Assert.Equal(new NewFolderPlan(name, name), RenameFlow.PlanFolder(Tree("a.txt")));
        Assert.Equal(new NewFolderPlan(name, "docs/" + name), RenameFlow.PlanFolder(Docs()));
    }

    [Fact]
    public void 同じ名前のフォルダーやファイルがあれば空いている番号を付ける()
    {
        var name = Strings.NewFolderName;

        Assert.Equal($"{name} (2)", RenameFlow.PlanFolder(Tree($"{name}/x.txt")).Name);
        Assert.Equal($"{name} (2)", RenameFlow.PlanFolder(Tree($"{name}/x.txt", $"{name} (3)/x.txt")).Name);
        Assert.Equal($"{name} (4)", RenameFlow.PlanFolder(Tree(name, $"{name} (2)", $"{name} (3)/x.txt")).Name);
    }

    [Fact]
    public void パスワードの要らない書庫に空のフォルダーを作り既にあれば作らない()
    {
        var zip = Zip("folder.zip", "a.txt");

        Assert.Equal(FolderCreation.Created, RenameFlow.CreateFolder(zip, "docs/new", null, CancellationToken.None));
        Assert.Equal(FolderCreation.Exists, RenameFlow.CreateFolder(zip, "docs/new", null, CancellationToken.None));

        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(["a.txt", "docs/new/"], archive.Entries.Select(static e => e.FullName).Order());
    }

    [Fact]
    public void パスワード付きの書庫にフォルダーを作ってもほかの項目は暗号化したまま残す()
    {
        var zip = Zip("folder-locked.zip", "a.txt");
        Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));

        Assert.Equal(FolderCreation.Created, RenameFlow.CreateFolder(zip, "new", Password, CancellationToken.None));

        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = Password };
        Assert.NotNull(archive.GetEntry("new/"));
        Assert.True(archive.GetEntry("a.txt").IsCrypted);
        using var reader = new StreamReader(archive.GetInputStream(archive.GetEntry("a.txt")));
        Assert.Equal("a.txt", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(false, "a.txt")]
    [InlineData(true, "a.txt")]
    [InlineData(false, "new/a.txt")]
    [InlineData(true, "new/a.txt")]
    public void フォルダーの作成を書き換える前に中止されていれば書庫を変えない(bool locked, string name)
    {
        // 同じ名前が既にある書庫でも、「既にある」ではなく「中断した」と返す (#572)
        var zip = Zip("folder-cancel.zip", name);
        if (locked)
        {
            Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));
        }

        var before = System.IO.File.ReadAllBytes(zip);

        Assert.Equal(
            FolderCreation.Cancelled,
            RenameFlow.CreateFolder(zip, "new", locked ? Password : null, new CancellationToken(canceled: true)));
        Assert.Equal(before, System.IO.File.ReadAllBytes(zip));
        Assert.Equal([zip], Directory.GetFiles(Path.GetDirectoryName(zip)!));
    }

    [Fact]
    public void フォルダーを作れなければ理由を知らせパスワードで読めなかったときだけ忘れる()
    {
        var memory = new PasswordMemory();
        var flow = new RenameFlow(memory);
        memory.Remember(Archive, Password);

        var disk = new IOException("disk");
        Assert.Equal(Strings.CreateFolderFailed(Strings.Reason(disk)), flow.CreateFolderFailed(Archive, disk));
        Assert.Equal(Password, memory.Get(Archive));

        var unread = new RewriteReadException("a.txt", RewriteReadFailure.Password, new IOException("読めない"), encrypted: true);
        Assert.Equal(Strings.CreateFolderFailed(Strings.Reason(unread)), flow.CreateFolderFailed(Archive, unread));
        Assert.False(memory.TryGet(Archive, out _));
    }

    // ---- 組み立て ----

    /// <summary>docs の a.txt の名前を、docs を見ているときに変える。</summary>
    private static RenameDecision DecideFile(string text)
    {
        var docs = Docs();
        return RenameFlow.Decide(File(docs), text, docs);
    }

    private static RenameTarget File(ArchiveFolder folder)
    {
        var entry = folder.Files.Single(static f => f.Name == "a.txt");
        return new RenameTarget(entry.Name, folder, null, entry);
    }

    private static ArchiveFolder Docs()
        => Tree("top.txt", "docs/a.txt", "docs/b.txt", "docs/sub/c.txt").Folders.Single();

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
