using System.Diagnostics;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 非同期ドラッグの一時フォルダー保護 (#494)・リンク非追従削除・同名衝突 (#435)・書き換え後再展開 (#439) の回帰テスト。
/// </summary>
public sealed class AsyncDragWorkspaceAndCollisionTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    [Fact]
    public void ReserveScratchDirectory_DoesNotCreateFolderAndIsThreadSafe()
    {
        using var workspace = TempWorkspace.Create();
        var paths = new string[32];

        Parallel.For(0, paths.Length, i =>
        {
            paths[i] = workspace.ReserveScratchDirectory("sample");
        });

        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var path in paths)
        {
            Assert.False(Directory.Exists(path), "予約しただけではフォルダーを作らない");
        }
    }

    [Fact]
    public void TryCreateFreshDirectory_RejectsPreExistingFileFolderOrJunction()
    {
        var existingFolder = _place.PathOf("pre-folder");
        Directory.CreateDirectory(existingFolder);
        Assert.False(TempWorkspace.TryCreateFreshDirectory(existingFolder));

        var existingFile = _place.PathOf("pre-file");
        File.WriteAllText(existingFile, "x");
        Assert.False(TempWorkspace.TryCreateFreshDirectory(existingFile));

        var victim = _place.PathOf("victim");
        Directory.CreateDirectory(victim);
        var victimFile = Path.Combine(victim, "keep.txt");
        File.WriteAllText(victimFile, "important");

        var plantedJunction = _place.PathOf("planted-junction");
        CreateJunction(plantedJunction, victim);
        Assert.False(TempWorkspace.TryCreateFreshDirectory(plantedJunction));

        // フレッシュなパスなら成功する
        var fresh = _place.PathOf("brand-new");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(fresh));
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    public void TryDeleteTree_RootIsJunction_RemovesOnlyJunctionAndKeepsTargetFiles()
    {
        var victim = _place.PathOf("victim-root");
        Directory.CreateDirectory(victim);
        var victimFile = Path.Combine(victim, "user-data.txt");
        File.WriteAllText(victimFile, "do not delete");

        var junction = _place.PathOf("root-junction");
        CreateJunction(junction, victim);

        Assert.True(TempWorkspace.TryDeleteTree(junction));
        Assert.False(Directory.Exists(junction), "ジャンクション自身は消す");
        Assert.True(File.Exists(victimFile), "リンク先の利用者のファイルは絶対に消さない");
        Assert.Equal("do not delete", File.ReadAllText(victimFile));
    }

    [Fact]
    public void TransferHold_ProtectsActiveTransferAcrossImmediateRestartEvenAfter5MinutesFromStart()
    {
        var workspace = TempWorkspace.Create();
        var sessionDir = workspace.Directory;
        var transferDir = workspace.ReserveScratchDirectory("drag");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(transferDir));
        var payloadFile = Path.Combine(transferDir, "payload.bin");
        File.WriteAllText(payloadFile, "copying");

        // 起動から 10 分経過したセッションを模擬
        Directory.SetCreationTimeUtc(sessionDir, DateTime.UtcNow.AddMinutes(-10));

        workspace.BeginTransfer(transferDir);
        var closedAt = DateTime.UtcNow;
        workspace.Dispose();

        // 終了直後の再起動（1 秒後）ではコピー中フォルダーは消されない
        TempWorkspace.CleanUpAbandoned(exclude: null, utcNow: closedAt.AddSeconds(1));
        Assert.True(File.Exists(payloadFile), "終了直後の再起動でコピー中ファイルが消えてはならない");

        // 保留時刻から 4 分後でもまだ保護される
        TempWorkspace.CleanUpAbandoned(exclude: null, utcNow: closedAt.AddMinutes(4));
        Assert.True(File.Exists(payloadFile), "猶予時間内はコピー中ファイルを保護する");

        // 保留時刻から 6 分後にロックが無ければ安全に回収される
        TempWorkspace.CleanUpAbandoned(exclude: null, utcNow: closedAt.AddMinutes(6));
        Assert.False(Directory.Exists(transferDir), "猶予時間経過後は未使用の転送フォルダーを回収する");
        Assert.False(Directory.Exists(sessionDir), "空になった親セッションも回収する");
    }

    [Fact]
    public void TransferHold_DoesNotCollideWithArchiveRootTransferHoldFileOrFolder()
    {
        // セキュリティ係指摘 3 (重): 書庫ルート直下に .transfer-hold ファイルやフォルダー、未来時刻ファイルがあっても衝突しない
        var workspace = TempWorkspace.Create();
        var sessionDir = workspace.Directory;
        var dirWithFile = workspace.ReserveScratchDirectory("hold-file");
        var dirWithFolder = workspace.ReserveScratchDirectory("hold-folder");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dirWithFile));
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dirWithFolder));

        var archiveHoldFile = Path.Combine(dirWithFile, ".transfer-hold");
        var futureTicks = DateTime.UtcNow.AddYears(100).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllText(archiveHoldFile, futureTicks);

        var archiveHoldDir = Path.Combine(dirWithFolder, ".transfer-hold");
        Directory.CreateDirectory(archiveHoldDir);
        var insideDirFile = Path.Combine(archiveHoldDir, "keep.txt");
        File.WriteAllText(insideDirFile, "folder-content");

        Directory.SetCreationTimeUtc(sessionDir, DateTime.UtcNow.AddMinutes(-10));
        workspace.BeginTransfer(dirWithFile);
        workspace.BeginTransfer(dirWithFolder);
        var closedAt = DateTime.UtcNow;
        workspace.Dispose();

        // 1. 書庫内の .transfer-hold ファイルが上書きされていない
        Assert.Equal(futureTicks, File.ReadAllText(archiveHoldFile));

        // 2. .transfer-hold フォルダーを持つ転送中フォルダーも終了直後の再起動で消されない
        TempWorkspace.CleanUpAbandoned(exclude: null, utcNow: closedAt.AddSeconds(1));
        Assert.True(File.Exists(archiveHoldFile));
        Assert.True(File.Exists(insideDirFile));

        // 3. 書庫内に未来時刻の .transfer-hold があっても、6 分経過後には親セッションごと確実に回収される
        TempWorkspace.CleanUpAbandoned(exclude: null, utcNow: closedAt.AddMinutes(6));
        Assert.False(Directory.Exists(dirWithFile));
        Assert.False(Directory.Exists(dirWithFolder));
        Assert.False(Directory.Exists(sessionDir));
    }

    [Fact]
    public void SequentialDrag_SameNameDifferentCase_ExtractsDistinctFilesInFreshFolders()
    {
        // #435: A.txt と a.txt を別々のドラッグで順に展開しても、毎回新しい空フォルダーなので混ざらない
        var archive = new ZipSample()
            .File("A.txt", "UPPER")
            .File("a.txt", "lower")
            .Save(_place.PathOf("case.zip"));

        using var workspace = TempWorkspace.Create();
        var dir1 = workspace.ReserveScratchDirectory("case");
        var dir2 = workspace.ReserveScratchDirectory("case");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dir1));
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dir2));

        var r1 = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, new EntrySelection(new HashSet<string> { "A.txt" }),
            dir1, overwrite: false, progress: null, cancellationToken: CancellationToken.None);
        var r2 = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, new EntrySelection(new HashSet<string> { "a.txt" }),
            dir2, overwrite: false, progress: null, cancellationToken: CancellationToken.None);

        Assert.Equal(1, r1.Extracted);
        Assert.Equal(0, r1.Skipped);
        Assert.Equal(1, r2.Extracted);
        Assert.Equal(0, r2.Skipped);
        Assert.Equal("UPPER", File.ReadAllText(Path.Combine(dir1, "A.txt")));
        Assert.Equal("lower", File.ReadAllText(Path.Combine(dir2, "a.txt")));
    }

    [Fact]
    public void SingleDrag_SameNameDifferentCase_ReportsSkippedCollision()
    {
        // #435: 1 回のドラッグに A.txt と a.txt の両方が入っていたら SkippedItems で衝突検知できる
        var archive = new ZipSample()
            .File("A.txt", "UPPER")
            .File("a.txt", "lower")
            .Save(_place.PathOf("case-both.zip"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Extracted);
        var skipped = Assert.Single(result.SkippedItems());
        Assert.Equal(ItemKind.File, skipped.Kind);
    }

    [Fact]
    public void SingleDrag_TarFileFollowedBySameNameSymlink_RecordsSkippedAsLink()
    {
        // #435 + セキュリティ係指摘 9: tar で通常ファイルの後ろに同名リンクが追記されたとき、
        // overwrite: false で飛ばされたリンクが ItemKind.Link として記録される
        var archive = new TarSample()
            .File("target.txt", "TARGET")
            .File("item", "OLD_FILE")
            .Symlink("item", "target.txt")
            .Save(_place.PathOf("tar-append-link.tar"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Tar, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None,
            links: new LinkOptions { Roots = ["target.txt", "item"], JunctionsNotAllowed = true });

        var skipped = Assert.Single(result.SkippedItems());
        Assert.Equal("item", skipped.Name);
        Assert.Equal(ItemKind.Link, skipped.Kind);
    }

    [Fact]
    public void SingleDrag_SameNameInDifferentFolders_DoesNotReportCollision()
    {
        // 正常系非誤拒否: 異なるフォルダーに同じ名前のファイルがあっても衝突しない
        var archive = new ZipSample()
            .File("dir1/readme.txt", "ONE")
            .File("dir2/readme.txt", "TWO")
            .Save(_place.PathOf("diff-folders.zip"));

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);

        Assert.Equal(2, result.Extracted);
        Assert.Empty(result.SkippedItems());
        Assert.Empty(result.NotReplaced);
    }

    [Fact]
    public void ReDragAfterArchiveRewrite_ExtractsUpdatedContentInFreshFolder()
    {
        // #439: 1 回目のドラッグ後に書庫を書き換えて再ドラッグしても古い一時ファイルが渡らない
        var archivePath = _place.PathOf("rewrite.zip");
        new ZipSample().File("doc.txt", "v1").Save(archivePath);

        using var workspace = TempWorkspace.Create();
        var dir1 = workspace.ReserveScratchDirectory("rewrite");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dir1));

        ArchiveExtractor.Extract(
            archivePath, ArchiveFormat.Zip, NameReading.Default, null, dir1,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(dir1, "doc.txt")));

        // 書庫を書き換える
        new ZipSample().File("doc.txt", "v2-updated").Save(archivePath);

        var dir2 = workspace.ReserveScratchDirectory("rewrite");
        Assert.True(TempWorkspace.TryCreateFreshDirectory(dir2));

        ArchiveExtractor.Extract(
            archivePath, ArchiveFormat.Zip, NameReading.Default, null, dir2,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);
        Assert.Equal("v2-updated", File.ReadAllText(Path.Combine(dir2, "doc.txt")));
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
