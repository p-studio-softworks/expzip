using System.IO;
using System.Text;

namespace Expzip.Archives;

/// <summary>
/// 非同期ドラッグ展開で扱う <c>CF_HDROP</c> ペイロード生成、プロトコル状態管理、
/// 受け側 <c>SetData</c> の容量制限、および完了通知の 1 回限定ゲート (#494)。
/// </summary>
internal static class DragDropPayload
{
    private const int DropFilesHeaderSize = 20;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// ドラッグ通過中に受け側へ見せる予定パスを安全に組み立てる。
    /// 書庫外への脱出、NUL 文字、不正文字、Windows 予約名を含む場合は <see langword="null"/> を返す。
    /// </summary>
    public static string? PlanDropPath(string destinationRoot, string entryName)
    {
        if (string.IsNullOrEmpty(entryName) || entryName.IndexOf('\0') >= 0)
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(destinationRoot);
        var target = ArchiveExtractor.TargetFor(fullRoot, entryName, basePath: null);
        if (target is null)
        {
            return null;
        }

        var relative = Path.GetRelativePath(fullRoot, target);
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or ".."
                || segment.IndexOfAny(InvalidNameChars) >= 0
                || IsReservedDeviceName(segment))
            {
                return null;
            }
        }

        return target;
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var trimmed = segment.TrimEnd(' ', '.');
        var dot = trimmed.IndexOf('.');
        var stem = dot >= 0 ? trimmed[..dot] : trimmed;
        return ReservedDeviceNames.Contains(stem);
    }

    /// <summary>
    /// Windows シェルの <c>DROPFILES</c> 構造体 (UTF-16LE、ダブル NUL 終端) のバイト列を組み立てる。
    /// </summary>
    public static byte[] BuildHDropBytes(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var totalChars = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Drop path must be non-empty and must not contain NUL characters.", nameof(paths));
            }

            totalChars += path.Length + 1;
        }

        // 0 件時でもダブル NUL (2 文字) で安全に終端する
        var payloadChars = paths.Count == 0 ? 2 : totalChars + 1;
        var bytes = new byte[DropFilesHeaderSize + payloadChars * sizeof(char)];

        // DROPFILES: pFiles = 20, pt = (0, 0), fNC = 0, fWide = 1
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), DropFilesHeaderSize);
        BitConverter.TryWriteBytes(bytes.AsSpan(16, 4), 1);

        var offset = DropFilesHeaderSize;
        for (var i = 0; i < paths.Count; i++)
        {
            offset += Encoding.Unicode.GetBytes(paths[i], bytes.AsSpan(offset));
            offset += sizeof(char); // パス終端 NUL (配列初期値 0)
        }

        return bytes;
    }
}

/// <summary>
/// <c>EndOperation</c> と <c>SetData(Performed DropEffect)</c> の双方から呼ばれ得る完了通知を、
/// スレッドセーフに必ず 1 回だけ実行するゲート (#494)。
/// </summary>
internal sealed class AsyncDragCompletionGate(Action<int, uint> onComplete)
{
    private int _completed;

    public bool Completed => Volatile.Read(ref _completed) != 0;

    public bool Complete(int hResult, uint dropEffect)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return false;
        }

        onComplete(hResult, dropEffect);
        return true;
    }
}

/// <summary>
/// 非同期ドラッグの COM プロトコル状態遷移をスレッドセーフに管理する (#494)。
/// 通過中の無断発火や <c>SetAsyncMode(false)</c> 後のプロトコル逸脱を確実に防ぐ。
/// </summary>
internal sealed class AsyncDragProtocolState
{
    private readonly Lock _gate = new();
    private bool _isAsyncMode = true;
    private bool _inOperation;
    private bool _dropCommitted;
    private bool _targetIsExplorer;
    private bool _cancelledByEsc;

    public bool IsAsyncMode
    {
        get
        {
            lock (_gate)
            {
                return _isAsyncMode;
            }
        }
    }

    public bool InOperation
    {
        get
        {
            lock (_gate)
            {
                return _inOperation;
            }
        }
    }

    public bool DropCommitted
    {
        get
        {
            lock (_gate)
            {
                return _dropCommitted;
            }
        }
    }

    public bool TargetIsExplorer
    {
        get
        {
            lock (_gate)
            {
                return _targetIsExplorer;
            }
        }
    }

    public bool CancelledByEsc
    {
        get
        {
            lock (_gate)
            {
                return _cancelledByEsc;
            }
        }
    }

    /// <summary>
    /// 展開発火を許可してよいか。
    /// 利用者がドロップを確定していない通過中は、受け側が <c>StartOperation</c> を呼んでも発火させない。
    /// </summary>
    public bool ShouldMaterialize
    {
        get
        {
            lock (_gate)
            {
                if (_cancelledByEsc || !_dropCommitted)
                {
                    return false;
                }

                return (_inOperation && _isAsyncMode) || !_targetIsExplorer || !_isAsyncMode;
            }
        }
    }

    /// <summary>非同期受け側（<c>StartOperation</c> 済かつ非同期モード有効）として展開するか。</summary>
    public bool IsAsyncMaterialize
    {
        get
        {
            lock (_gate)
            {
                return _inOperation && _isAsyncMode;
            }
        }
    }

    /// <summary>
    /// 通過中に他ウィンドウが <c>SetAsyncMode(false)</c> を呼んでも、
    /// エクスプローラーへのドロップ確定時は非同期モードを有効に戻してから受け側へ渡す。
    /// ドロップ確定後に受け側が <c>SetAsyncMode(false)</c> を呼んだ場合はそのまま有効にする。
    /// </summary>
    public void SetAsyncMode(bool isAsync)
    {
        lock (_gate)
        {
            _isAsyncMode = isAsync;
        }
    }

    /// <summary>
    /// ドロップ未確定の通過中や非同期モード無効時は <c>StartOperation</c> を拒否する (#494)。
    /// </summary>
    public bool TryStartOperation()
    {
        lock (_gate)
        {
            if (!_isAsyncMode || !_dropCommitted || _cancelledByEsc)
            {
                return false;
            }

            _inOperation = true;
            return true;
        }
    }

    public void EndOperation()
    {
        lock (_gate)
        {
            _inOperation = false;
        }
    }

    public void CommitDrop(bool targetIsExplorer)
    {
        lock (_gate)
        {
            _dropCommitted = true;
            _targetIsExplorer = targetIsExplorer;
            if (targetIsExplorer)
            {
                // 通過中に別の非対応受け側が SetAsyncMode(false) を呼んでいても汚染させない
                _isAsyncMode = true;
            }
            else
            {
                _inOperation = false;
            }
        }
    }

    public void CancelByEsc()
    {
        lock (_gate)
        {
            _cancelledByEsc = true;
            _dropCommitted = false;
        }
    }
}

/// <summary>
/// ドラッグ受け側が <c>IDataObject.SetData</c> で登録する任意のクリップボード形式を、
/// 容量・件数上限と保護形式チェック付きで保持するストア (#494)。
/// </summary>
internal sealed class DragDataStore
{
    public const int MaxItemBytes = 16 * 1024 * 1024;
    public const int MaxTotalBytes = 32 * 1024 * 1024;
    public const int MaxItemCount = 64;

    private readonly Lock _gate = new();
    private readonly HashSet<short> _protectedFormats;
    private readonly Dictionary<(short Format, int Aspect, int LIndex), byte[]> _items = new();
    private long _totalBytes;

    public DragDataStore(IEnumerable<short> protectedFormats)
    {
        _protectedFormats = [.. protectedFormats];
    }

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public bool TrySet(short format, int aspect, int lindex, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (_protectedFormats.Contains(format) || data.Length > MaxItemBytes)
        {
            return false;
        }

        var key = (format, aspect, lindex);
        lock (_gate)
        {
            var existingLength = _items.TryGetValue(key, out var existing) ? existing.Length : -1;
            if (existingLength < 0 && _items.Count >= MaxItemCount)
            {
                return false;
            }

            var nextTotal = _totalBytes - (existingLength >= 0 ? existingLength : 0) + data.Length;
            if (nextTotal > MaxTotalBytes)
            {
                return false;
            }

            _items[key] = data;
            _totalBytes = nextTotal;
            return true;
        }
    }

    public bool TryGet(short format, int aspect, int lindex, out byte[] data)
    {
        lock (_gate)
        {
            if (_items.TryGetValue((format, aspect, lindex), out var stored))
            {
                data = stored;
                return true;
            }
        }

        data = [];
        return false;
    }

    public bool Contains(short format, int aspect, int lindex)
    {
        lock (_gate)
        {
            return _items.ContainsKey((format, aspect, lindex));
        }
    }

    public (short Format, int Aspect, int LIndex)[] SnapshotKeys()
    {
        lock (_gate)
        {
            return [.. _items.Keys];
        }
    }
}

/// <summary>
/// 複数スレッドからの同時 <c>GetData(CF_HDROP)</c> に対し、ロックを保持せず 1 回だけ展開を実行する調停器 (#494)。
/// リーダー自身の再入に加え、別スレッドが展開中（画面スレッド呼び出し待ち等）に UI スレッドへ再入した場合も
/// デッドロックを防ぐため待機せず失敗結果を返す。
/// </summary>
internal sealed class AsyncDragMaterializer<TResult>(int uiThreadId, TResult abortedResult)
{
    private readonly Lock _gate = new();
    private TaskCompletionSource<TResult>? _tcs;
    private int _leaderThreadId;

    public bool WasStarted
    {
        get
        {
            lock (_gate)
            {
                return _tcs is not null;
            }
        }
    }

    public TResult GetOrRun(Func<TResult> run)
    {
        TaskCompletionSource<TResult> tcs;
        var isLeader = false;

        lock (_gate)
        {
            if (_tcs is null)
            {
                tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _tcs = tcs;
                isLeader = true;
            }
            else
            {
                tcs = _tcs;
            }
        }

        if (isLeader)
        {
            var result = abortedResult;
            Volatile.Write(ref _leaderThreadId, Environment.CurrentManagedThreadId);
            try
            {
                result = run();
            }
            catch
            {
                result = abortedResult;
            }
            finally
            {
                Volatile.Write(ref _leaderThreadId, 0);
                tcs.TrySetResult(result);
            }

            return result;
        }

        if (!tcs.Task.IsCompleted)
        {
            var current = Environment.CurrentManagedThreadId;
            if (Volatile.Read(ref _leaderThreadId) == current || current == uiThreadId)
            {
                return abortedResult;
            }
        }

        return tcs.Task.GetAwaiter().GetResult();
    }
}
