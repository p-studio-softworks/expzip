using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 非同期ドラッグ展開のペイロード生成・プロトコル状態・外部 SetData 制限・実展開サイズ上限の単体テスト (#494)。
/// 攻撃見本と正常系の非誤拒否を先に確かめる。
/// </summary>
public sealed class DragDropPayloadTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    [Fact]
    public void BuildHDropBytes_WritesUtf16DropFilesWithDoubleNul()
    {
        string[] paths = [@"C:\temp\日本語.txt", @"C:\temp\sub\a.txt"];
        var bytes = DragDropPayload.BuildHDropBytes(paths);

        Assert.Equal(20, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(1, BitConverter.ToInt32(bytes, 16));

        var decoded = Encoding.Unicode.GetString(bytes, 20, bytes.Length - 20);
        Assert.Equal(@"C:\temp\日本語.txt" + "\0" + @"C:\temp\sub\a.txt" + "\0\0", decoded);
    }

    [Fact]
    public void BuildHDropBytes_EmptyPaths_EndsWithDoubleNul()
    {
        var bytes = DragDropPayload.BuildHDropBytes([]);
        Assert.Equal(24, bytes.Length);
        Assert.Equal(20, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(1, BitConverter.ToInt32(bytes, 16));
        Assert.Equal(0, BitConverter.ToInt32(bytes, 20));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\\temp\\a\0b.txt")]
    public void BuildHDropBytes_RejectsInvalidOrNulPaths(string badPath)
    {
        Assert.Throws<ArgumentException>(() => DragDropPayload.BuildHDropBytes([badPath]));
    }

    [Theory]
    [InlineData("note.txt")]
    [InlineData("日本語/資料.txt")]
    [InlineData("sub/dir/file.bin")]
    public void PlanDropPath_AllowsSafeRelativeNames(string entryName)
    {
        var root = _place.Output;
        var planned = DragDropPayload.PlanDropPath(root, entryName);
        Assert.NotNull(planned);
        Assert.True(ArchiveExtractor.IsInside(Path.GetFullPath(root), planned));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("..\\escape.txt")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("a\0b.txt")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("sub/COM1")]
    [InlineData("sub/LPT9.log")]
    [InlineData("PRN.doc")]
    [InlineData("AUX")]
    public void PlanDropPath_RejectsEscapingNulAndReservedNames(string badEntryName)
    {
        Assert.Null(DragDropPayload.PlanDropPath(_place.Output, badEntryName));
    }

    [Fact]
    public void CompletionGate_RunsCallbackExactlyOnceAcrossConcurrentCalls()
    {
        var count = 0;
        var firstHResult = 0;
        uint firstEffect = 0;
        var gate = new AsyncDragCompletionGate((hr, eff) =>
        {
            Interlocked.Increment(ref count);
            firstHResult = hr;
            firstEffect = eff;
        });

        Parallel.For(0, 16, i => gate.Complete(i == 0 ? 0 : -1, (uint)(i + 1)));

        Assert.Equal(1, count);
        Assert.True(gate.Completed);
        Assert.True(firstEffect >= 1);
        _ = firstHResult;
    }

    [Fact]
    public void ProtocolState_RejectsStartOperationBeforeDropCommitAndPreventsSyncBypass()
    {
        var state = new AsyncDragProtocolState();

        // 通過中に悪意あるドロップ先が StartOperation を呼んでも拒否され、状態が汚染されない
        Assert.False(state.TryStartOperation());
        Assert.False(state.InOperation);
        Assert.False(state.ShouldMaterialize);

        // その後に非対応受け側へ落としても同期制限経路（IsAsyncMaterialize == false）になる
        state.CommitDrop(targetIsExplorer: false);
        Assert.True(state.ShouldMaterialize);
        Assert.False(state.IsAsyncMaterialize);
    }

    [Fact]
    public void ProtocolState_SetAsyncModeFalseBeforeCommitDoesNotPoisonExplorerDrop()
    {
        var state = new AsyncDragProtocolState();

        // 通過中に別アプリが SetAsyncMode(false) を呼んでも、エクスプローラーへのドロップ確定時は非同期が有効に戻る
        state.SetAsyncMode(false);
        state.CommitDrop(targetIsExplorer: true);
        Assert.True(state.IsAsyncMode);
        Assert.True(state.TryStartOperation());
        Assert.True(state.ShouldMaterialize);
        Assert.True(state.IsAsyncMaterialize);
    }

    [Fact]
    public void ProtocolState_SetAsyncModeFalseAfterCommitRejectsStartOperationAndFallsBackToSync()
    {
        var state = new AsyncDragProtocolState();
        state.CommitDrop(targetIsExplorer: true);
        state.SetAsyncMode(false);

        Assert.False(state.IsAsyncMode);
        Assert.False(state.TryStartOperation());
        Assert.False(state.InOperation);
        Assert.True(state.ShouldMaterialize);
        Assert.False(state.IsAsyncMaterialize);
    }

    [Fact]
    public void Materializer_DoesNotDeadlockWhenUiThreadReentersWhileBgLeaderRuns()
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var materializer = new AsyncDragMaterializer<string>(uiThreadId, "ABORT");
        using var leaderStarted = new ManualResetEventSlim(false);
        using var releaseLeader = new ManualResetEventSlim(false);

        var bgTask = Task.Run(() => materializer.GetOrRun(() =>
        {
            leaderStarted.Set();
            Assert.True(releaseLeader.Wait(TimeSpan.FromSeconds(5)));
            return "OK";
        }));

        Assert.True(leaderStarted.Wait(TimeSpan.FromSeconds(5)));

        // BG リーダーが実行中に UI スレッドから 2 回目が入っても待機せず即中断結果を返す（デッドロックしない）
        var reentrantResult = materializer.GetOrRun(() => "SHOULD_NOT_RUN");
        Assert.Equal("ABORT", reentrantResult);

        releaseLeader.Set();
        Assert.Equal("OK", bgTask.GetAwaiter().GetResult());
    }

    [Fact]
    public void ProtocolState_ExplorerWaitsForStartOperationAfterDropCommit()
    {
        var state = new AsyncDragProtocolState();
        state.CommitDrop(targetIsExplorer: true);

        // StartOperation 前の 4 回の GetData では展開を発火させない
        Assert.False(state.ShouldMaterialize);

        Assert.True(state.TryStartOperation());
        Assert.True(state.ShouldMaterialize);
        Assert.True(state.IsAsyncMaterialize);
    }

    [Fact]
    public void ProtocolState_SyncTargetMaterializesOnDropCommitWithoutStartOperation()
    {
        var state = new AsyncDragProtocolState();
        state.CommitDrop(targetIsExplorer: false);

        Assert.True(state.ShouldMaterialize);
        Assert.False(state.IsAsyncMaterialize);
    }

    [Fact]
    public void ProtocolState_CancelByEscNeverMaterializes()
    {
        var state = new AsyncDragProtocolState();
        state.CancelByEsc();

        Assert.True(state.CancelledByEsc);
        Assert.False(state.ShouldMaterialize);
    }

    [Fact]
    public void DragDataStore_RejectsProtectedFormatsAndEnforcesLimits()
    {
        var internalMoveFormat = unchecked((short)49152);
        var store = new DragDataStore(protectedFormats: [15, internalMoveFormat]);

        Assert.False(store.TrySet(15, 1, -1, [1, 2, 3]));
        Assert.False(store.TrySet(internalMoveFormat, 1, -1, [1, 2, 3]));

        // 1 形式上限 (16 MB) 超過は拒否
        var tooLarge = new byte[DragDataStore.MaxItemBytes + 1];
        Assert.False(store.TrySet(100, 1, -1, tooLarge));

        // 同一形式の上書きでは古いバイト数が引かれ、合計上限を誤って圧迫しない
        var chunk = new byte[4 * 1024 * 1024];
        for (var i = 0; i < 20; i++)
        {
            Assert.True(store.TrySet(100, 1, -1, chunk));
        }

        Assert.Equal(chunk.Length, store.TotalBytes);

        // 合計上限 (32 MB) 超過は拒否（4 MB × 8 = 32 MB まで OK、9 件目で NG）
        for (short fmt = 101; fmt <= 107; fmt++)
        {
            Assert.True(store.TrySet(fmt, 1, -1, chunk));
        }

        Assert.False(store.TrySet(108, 1, -1, [1]));

        // 件数上限 (64 件) 超過は拒否
        var smallStore = new DragDataStore(protectedFormats: [15]);
        for (short fmt = 1; fmt <= DragDataStore.MaxItemCount; fmt++)
        {
            var id = (short)(fmt + 200);
            Assert.True(smallStore.TrySet(id, 1, -1, [1]));
        }

        Assert.False(smallStore.TrySet(999, 1, -1, [1]));
    }

    [Fact]
    public void OutputByteLimit_StopsExtractionWhenActualBytesExceedLimit()
    {
        // 実展開サイズが上限を超える書庫（書庫ヘッダー偽装のシミュレーション含む）
        var payload = new string('A', 200_000);
        var archive = new ZipSample()
            .File("big.txt", payload)
            .Save(_place.PathOf("big.zip"));

        using var budget = CancellableCopy.LimitOutput(100_000);
        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);

        Assert.True(budget.Exceeded);
        Assert.True(result.Cancelled);
        Assert.False(File.Exists(_place.In("big.txt")), "上限超過で打ち切った書きかけファイルは残さない");
    }

    [Fact]
    public void OutputByteLimit_AllowsNormalArchiveWithinLimit()
    {
        var archive = new ZipSample()
            .File("日本語.txt", "こんにちは")
            .File("sub/ok.txt", "normal")
            .Save(_place.PathOf("normal.zip"));

        using var budget = CancellableCopy.LimitOutput(100_000);
        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None);

        Assert.False(budget.Exceeded);
        Assert.False(result.Cancelled);
        Assert.Equal(2, result.Extracted);
        Assert.Equal("こんにちは", File.ReadAllText(_place.In("日本語.txt")));
        Assert.Equal("normal", File.ReadAllText(_place.In("sub/ok.txt")));
    }
}
