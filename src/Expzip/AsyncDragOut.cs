using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Expzip.Archives;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Expzip;

/// <summary>
/// ドロップ確定後の展開呼び出しに渡す状態 (#494)。
/// </summary>
internal readonly record struct AsyncDragMaterializeContext(
    bool InAsyncOperation,
    bool InDoDragDrop,
    bool TargetIsExplorer);

/// <summary>
/// ドロップ確定後の展開結果 (#494)。
/// </summary>
internal readonly record struct AsyncDragMaterializeResult(
    bool Succeeded,
    IReadOnlyList<string> Paths);

/// <summary>
/// <c>ole32!DoDragDrop</c> 直接呼び出し + <c>IDataObjectAsyncCapability</c> + <c>IDragSourceHelper</c> による
/// 非同期ドラッグ展開の COM 実装 (#494)。
/// </summary>
internal static class AsyncDragOut
{
    internal const int S_OK = 0;
    internal const int S_FALSE = 1;
    internal const int DRAGDROP_S_DROP = 0x00040100;
    internal const int DRAGDROP_S_CANCEL = 0x00040101;
    internal const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    internal const int DV_E_FORMATETC = unchecked((int)0x80040064);
    internal const int DV_E_LINDEX = unchecked((int)0x80040068);
    internal const int DV_E_TYMED = unchecked((int)0x80040069);
    internal const int DV_E_DVASPECT = unchecked((int)0x8004006B);
    internal const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);
    internal const int E_NOTIMPL = unchecked((int)0x80004001);
    internal const int E_ABORT = unchecked((int)0x80004004);
    internal const int E_UNEXPECTED = unchecked((int)0x8000FFFF);

    internal const short CF_HDROP = 15;
    internal const uint MK_LBUTTON = 0x0001;
    internal const uint DROPEFFECT_NONE = 0;
    internal const uint DROPEFFECT_COPY = 1;
    internal const uint DROPEFFECT_MOVE = 2;

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const uint GA_ROOT = 2;
    private const uint DWMWA_CLOAKED = 14;

    internal static readonly short CfPerformedDropEffect = unchecked((short)RegisterClipboardFormatW("Performed DropEffect"));
    internal static readonly short CfInternalMove = unchecked((short)RegisterClipboardFormatW("Expzip.InternalMove"));

    /// <summary>
    /// ドラッグを開始する。
    /// </summary>
    public static int Start(
        IntPtr sourceHwnd,
        AsyncFileDropDataObject dataObject,
        uint allowedEffects,
        out uint effect)
    {
        TryAttachDragSourceHelper(sourceHwnd, dataObject);

        var dropSource = new AsyncDropSource(dataObject);
        dataObject.SetInDoDragDrop(true);
        try
        {
            return DoDragDrop(dataObject, dropSource, allowedEffects, out effect);
        }
        finally
        {
            dataObject.SetInDoDragDrop(false);
        }
    }

    private static void TryAttachDragSourceHelper(IntPtr sourceHwnd, ComIDataObject dataObject)
    {
        if (sourceHwnd == IntPtr.Zero)
        {
            return;
        }

        object? helperObj = null;
        try
        {
            var clsid = new Guid("4657278A-411B-11d2-839A-00C04FD918D0");
            var iid = new Guid("DE5BF786-477A-11d2-839D-00C04FD918D0");
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out helperObj);
            if (hr < 0 || helperObj is not IDragSourceHelper helper)
            {
                return;
            }

            GetCursorPos(out var pt);
            ScreenToClient(sourceHwnd, ref pt);
            _ = helper.InitializeFromWindow(sourceHwnd, ref pt, dataObject);
        }
        catch
        {
            // ドラッグ画像の初期化失敗でもドラッグ自体は続行する
        }
        finally
        {
            if (helperObj is not null && Marshal.IsComObject(helperObj))
            {
                Marshal.ReleaseComObject(helperObj);
            }
        }
    }

    /// <summary>
    /// マウスカーソル直下のドロップ先ウィンドウが <c>explorer.exe</c> か判定する。
    /// <c>IDragSourceHelper</c> の半透明ドラッグ画像 (<c>WS_EX_TRANSPARENT</c> / 自プロセス) を避けて下のウィンドウを見る。
    /// </summary>
    internal static bool IsCursorOverExplorerWindow()
    {
        try
        {
            if (!GetCursorPos(out var pt))
            {
                return false;
            }

            var currentPid = (uint)Environment.ProcessId;
            var hwnd = WindowFromPoint(pt);
            if (hwnd != IntPtr.Zero && !IsIgnoredOverlayWindow(hwnd, currentPid))
            {
                return IsExplorerProcess(hwnd);
            }

            // ドラッグ画像など透過ウィンドウや自プロセスウィンドウに当たった場合は Z オーダーで下を探す
            IntPtr found = IntPtr.Zero;
            EnumWindows((candidate, _) =>
            {
                if (!IsWindowVisible(candidate) || IsIconic(candidate) || IsWindowCloaked(candidate))
                {
                    return true;
                }

                if (IsIgnoredOverlayWindow(candidate, currentPid))
                {
                    return true;
                }

                if (GetWindowRect(candidate, out var rect)
                    && rect.Right > rect.Left && rect.Bottom > rect.Top
                    && pt.X >= rect.Left && pt.X < rect.Right
                    && pt.Y >= rect.Top && pt.Y < rect.Bottom)
                {
                    found = candidate;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            return found != IntPtr.Zero && IsExplorerProcess(found);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsIgnoredOverlayWindow(IntPtr hwnd, uint currentPid)
    {
        var root = GetAncestor(hwnd, GA_ROOT);
        var check = root != IntPtr.Zero ? root : hwnd;

        var exStyle = GetWindowLongPtr(check, GWL_EXSTYLE).ToInt64();
        if ((exStyle & WS_EX_TRANSPARENT) != 0)
        {
            return true;
        }

        _ = GetWindowThreadProcessId(check, out var pid);
        return pid == 0 || pid == currentPid;
    }

    private static bool IsExplorerProcess(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
        {
            return false;
        }

        using var proc = Process.GetProcessById((int)pid);
        return string.Equals(proc.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
    }

    internal static IntPtr AllocHGlobalBytes(byte[] bytes)
    {
        var hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)bytes.Length);
        if (hGlobal == IntPtr.Zero)
        {
            throw new OutOfMemoryException("GlobalAlloc failed.");
        }

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            throw new OutOfMemoryException("GlobalLock failed.");
        }

        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        return hGlobal;
    }

    internal static byte[]? ReadHGlobalLimited(IntPtr hGlobal, int maxBytes)
    {
        if (hGlobal == IntPtr.Zero)
        {
            return null;
        }

        var size = GlobalSize(hGlobal).ToUInt64();
        if (size == 0 || size > (ulong)maxBytes)
        {
            return null;
        }

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var data = new byte[(int)size];
            Marshal.Copy(ptr, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropSource
    {
        [PreserveSig]
        int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, uint grfKeyState);

        [PreserveSig]
        int GiveFeedback(uint dwEffect);
    }

    [ComImport]
    [Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataObjectAsyncCapability
    {
        [PreserveSig]
        int SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool fDoOpAsync);

        [PreserveSig]
        int GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool pfIsOpAsync);

        [PreserveSig]
        int StartOperation(IBindCtx? pbcReserved);

        [PreserveSig]
        int InOperation([MarshalAs(UnmanagedType.Bool)] out bool pfInAsyncOp);

        [PreserveSig]
        int EndOperation(int hResult, IBindCtx? pbcReserved, uint dwEffects);
    }

    [ComImport]
    [Guid("DE5BF786-477A-11d2-839D-00C04FD918D0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper
    {
        [PreserveSig]
        int InitializeFromBitmap(IntPtr pshdi, ComIDataObject pDataObject);

        [PreserveSig]
        int InitializeFromWindow(IntPtr hwnd, ref POINT ppt, ComIDataObject pDataObject);
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(
        ComIDataObject pDataObj,
        IDropSource pDropSource,
        uint dwOKEffects,
        out uint pdwEffect);

    [DllImport("ole32.dll")]
    internal static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}

/// <summary>
/// <c>IDropSource</c> 実装。Esc キャンセルおよびドロップ確定（マウスボタン解放）を検知する (#494)。
/// </summary>
internal sealed class AsyncDropSource(AsyncFileDropDataObject dataObject) : AsyncDragOut.IDropSource
{
    public int QueryContinueDrag(bool fEscapePressed, uint grfKeyState)
    {
        if (fEscapePressed)
        {
            dataObject.MarkCancelledByEsc();
            return AsyncDragOut.DRAGDROP_S_CANCEL;
        }

        if ((grfKeyState & AsyncDragOut.MK_LBUTTON) == 0)
        {
            var isExplorer = AsyncDragOut.IsCursorOverExplorerWindow();
            dataObject.MarkDropCommitted(isExplorer);
            return AsyncDragOut.DRAGDROP_S_DROP;
        }

        return AsyncDragOut.S_OK;
    }

    public int GiveFeedback(uint dwEffect) => AsyncDragOut.DRAGDROP_S_USEDEFAULTCURSORS;
}

/// <summary>
/// 遅延展開対応の <c>IDataObject</c> + <c>IDataObjectAsyncCapability</c> 実装 (#494)。
/// ドラッグ通過中は予定パスのみを返し、ドロップ確定後（エクスプローラーは <c>StartOperation</c> 後）に
/// 1 回だけ展開して実ファイルパスを返す。
/// </summary>
internal sealed class AsyncFileDropDataObject : ComIDataObject, AsyncDragOut.IDataObjectAsyncCapability
{
    private readonly AsyncDragProtocolState _protocol = new();
    private readonly DragDataStore _store = new(protectedFormats: [AsyncDragOut.CF_HDROP, AsyncDragOut.CfInternalMove]);
    private readonly AsyncDragCompletionGate _completionGate;
    private readonly AsyncDragMaterializer<AsyncDragMaterializeResult> _materializer;
    private readonly string[] _plannedPaths;
    private readonly byte[]? _internalMovePayload;
    private readonly Func<AsyncDragMaterializeContext, AsyncDragMaterializeResult> _materialize;
    private readonly Action? _onStartOperation;

    private volatile bool _inDoDragDrop;
    private int _startOperationNotified;

    public AsyncFileDropDataObject(
        string[] plannedPaths,
        byte[]? internalMovePayload,
        Func<AsyncDragMaterializeContext, AsyncDragMaterializeResult> materialize,
        Action? onStartOperation = null,
        Action<int, uint>? onEndOperation = null)
    {
        _plannedPaths = plannedPaths;
        _internalMovePayload = internalMovePayload;
        _materialize = materialize;
        _onStartOperation = onStartOperation;
        _completionGate = new AsyncDragCompletionGate((hr, eff) => onEndOperation?.Invoke(hr, eff));
        _materializer = new AsyncDragMaterializer<AsyncDragMaterializeResult>(
            Environment.CurrentManagedThreadId,
            new AsyncDragMaterializeResult(false, []));
    }

    public bool InAsyncOperation => _protocol.InOperation;
    public bool DropCommitted => _protocol.DropCommitted;
    public bool CancelledByEsc => _protocol.CancelledByEsc;

    public bool WasMaterialized => _materializer.WasStarted;

    internal void SetInDoDragDrop(bool value) => _inDoDragDrop = value;

    internal void MarkDropCommitted(bool targetIsExplorer)
        => _protocol.CommitDrop(targetIsExplorer);

    internal void MarkCancelledByEsc()
        => _protocol.CancelByEsc();

    // ------------------------------------------------------------------ IDataObjectAsyncCapability

    public int SetAsyncMode(bool fDoOpAsync)
    {
        _protocol.SetAsyncMode(fDoOpAsync);
        return AsyncDragOut.S_OK;
    }

    public int GetAsyncMode(out bool pfIsOpAsync)
    {
        pfIsOpAsync = _protocol.IsAsyncMode;
        return AsyncDragOut.S_OK;
    }

    public int StartOperation(IBindCtx? pbcReserved)
    {
        if (!_protocol.TryStartOperation())
        {
            return AsyncDragOut.E_UNEXPECTED;
        }

        if (Interlocked.Exchange(ref _startOperationNotified, 1) == 0)
        {
            _onStartOperation?.Invoke();
        }

        return AsyncDragOut.S_OK;
    }

    public int InOperation(out bool pfInAsyncOp)
    {
        pfInAsyncOp = _protocol.InOperation;
        return AsyncDragOut.S_OK;
    }

    public int EndOperation(int hResult, IBindCtx? pbcReserved, uint dwEffects)
    {
        _protocol.EndOperation();
        _completionGate.Complete(hResult, dwEffects);
        return AsyncDragOut.S_OK;
    }

    // ------------------------------------------------------------------ IDataObject

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT)
        {
            return AsyncDragOut.DV_E_DVASPECT;
        }

        if (format.lindex != -1)
        {
            return AsyncDragOut.DV_E_LINDEX;
        }

        if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
        {
            return AsyncDragOut.DV_E_TYMED;
        }

        if (format.cfFormat == AsyncDragOut.CF_HDROP)
        {
            return AsyncDragOut.S_OK;
        }

        if (_internalMovePayload is not null && format.cfFormat == AsyncDragOut.CfInternalMove)
        {
            return AsyncDragOut.S_OK;
        }

        return _store.Contains(format.cfFormat, (int)format.dwAspect, format.lindex)
            ? AsyncDragOut.S_OK
            : AsyncDragOut.DV_E_FORMATETC;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;

        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT)
        {
            Marshal.ThrowExceptionForHR(AsyncDragOut.DV_E_DVASPECT);
        }

        if (format.lindex != -1)
        {
            Marshal.ThrowExceptionForHR(AsyncDragOut.DV_E_LINDEX);
        }

        if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
        {
            Marshal.ThrowExceptionForHR(AsyncDragOut.DV_E_TYMED);
        }

        if (_internalMovePayload is not null && format.cfFormat == AsyncDragOut.CfInternalMove)
        {
            medium = CreateHGlobalMedium(_internalMovePayload);
            return;
        }

        if (format.cfFormat == AsyncDragOut.CF_HDROP)
        {
            if (!_protocol.ShouldMaterialize)
            {
                // ドラッグ通過中またはエクスプローラーの StartOperation 前: 予定パスを返すだけ
                medium = CreateHGlobalMedium(DragDropPayload.BuildHDropBytes(_plannedPaths));
                return;
            }

            var result = EnsureMaterialized();
            if (!result.Succeeded || result.Paths.Count == 0)
            {
                Marshal.ThrowExceptionForHR(AsyncDragOut.E_ABORT);
            }

            medium = CreateHGlobalMedium(DragDropPayload.BuildHDropBytes(result.Paths));
            return;
        }

        if (_store.TryGet(format.cfFormat, (int)format.dwAspect, format.lindex, out var stored))
        {
            medium = CreateHGlobalMedium(stored);
            return;
        }

        Marshal.ThrowExceptionForHR(AsyncDragOut.DV_E_FORMATETC);
    }

    /// <summary>
    /// ロックを保持したまま展開や画面スレッド呼び出しを行わず、必ず 1 回だけ展開を実行する。
    /// </summary>
    private AsyncDragMaterializeResult EnsureMaterialized()
        => _materializer.GetOrRun(() =>
        {
            var ctx = new AsyncDragMaterializeContext(
                InAsyncOperation: _protocol.IsAsyncMaterialize,
                InDoDragDrop: _inDoDragDrop,
                TargetIsExplorer: _protocol.TargetIsExplorer);
            return _materialize(ctx);
        });

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        try
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL)
            {
                return;
            }

            if (formatIn.dwAspect != DVASPECT.DVASPECT_CONTENT || formatIn.lindex != -1)
            {
                return;
            }

            // Performed DropEffect は外部 SetData の件数・容量上限と切り離して必ず読み取る
            if (formatIn.cfFormat == AsyncDragOut.CfPerformedDropEffect)
            {
                var effectBytes = AsyncDragOut.ReadHGlobalLimited(medium.unionmember, 64);
                if (effectBytes is not null && effectBytes.Length >= 4)
                {
                    var performedEffect = BitConverter.ToUInt32(effectBytes, 0);
                    _store.TrySet(formatIn.cfFormat, (int)formatIn.dwAspect, formatIn.lindex, effectBytes);
                    _protocol.EndOperation();
                    _completionGate.Complete(AsyncDragOut.S_OK, performedEffect);
                }

                return;
            }

            var bytes = AsyncDragOut.ReadHGlobalLimited(medium.unionmember, DragDataStore.MaxItemBytes);
            if (bytes is not null)
            {
                _store.TrySet(formatIn.cfFormat, (int)formatIn.dwAspect, formatIn.lindex, bytes);
            }
        }
        finally
        {
            if (release)
            {
                AsyncDragOut.ReleaseStgMedium(ref medium);
            }
        }
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return AsyncDragOut.E_NOTIMPL;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        => Marshal.ThrowExceptionForHR(AsyncDragOut.E_NOTIMPL);

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
        {
            Marshal.ThrowExceptionForHR(AsyncDragOut.E_NOTIMPL);
        }

        var formats = new List<FORMATETC>
        {
            new()
            {
                cfFormat = AsyncDragOut.CF_HDROP,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL,
            },
        };

        if (_internalMovePayload is not null)
        {
            formats.Add(new FORMATETC
            {
                cfFormat = AsyncDragOut.CfInternalMove,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL,
            });
        }

        foreach (var key in _store.SnapshotKeys())
        {
            formats.Add(new FORMATETC
            {
                cfFormat = key.Format,
                ptd = IntPtr.Zero,
                dwAspect = (DVASPECT)key.Aspect,
                lindex = key.LIndex,
                tymed = TYMED.TYMED_HGLOBAL,
            });
        }

        return new FormatEtcEnumerator([.. formats]);
    }

    public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return AsyncDragOut.OLE_E_ADVISENOTSUPPORTED;
    }

    public void DUnadvise(int connection)
        => Marshal.ThrowExceptionForHR(AsyncDragOut.OLE_E_ADVISENOTSUPPORTED);

    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
    {
        enumAdvise = null;
        return AsyncDragOut.OLE_E_ADVISENOTSUPPORTED;
    }

    private static STGMEDIUM CreateHGlobalMedium(byte[] bytes) => new()
    {
        tymed = TYMED.TYMED_HGLOBAL,
        unionmember = AsyncDragOut.AllocHGlobalBytes(bytes),
        pUnkForRelease = null,
    };

    private sealed class FormatEtcEnumerator(FORMATETC[] items, int index = 0) : IEnumFORMATETC
    {
        private int _index = index;

        public int Next(int celt, FORMATETC[] rgelt, int[]? pceltFetched)
        {
            var fetched = 0;
            while (fetched < celt && _index < items.Length)
            {
                rgelt[fetched++] = items[_index++];
            }

            if (pceltFetched is not null && pceltFetched.Length > 0)
            {
                pceltFetched[0] = fetched;
            }

            return fetched == celt ? AsyncDragOut.S_OK : AsyncDragOut.S_FALSE;
        }

        public int Skip(int celt)
        {
            _index = Math.Min(items.Length, _index + Math.Max(0, celt));
            return _index < items.Length ? AsyncDragOut.S_OK : AsyncDragOut.S_FALSE;
        }

        public int Reset()
        {
            _index = 0;
            return AsyncDragOut.S_OK;
        }

        public void Clone(out IEnumFORMATETC newEnum)
            => newEnum = new FormatEtcEnumerator(items, _index);
    }
}

/// <summary>
/// BG スレッドで作っても現在の <see cref="SynchronizationContext"/> を掴まず、
/// 呼び出し側のコールバックへそのまま進捗を渡す <see cref="IProgress{T}"/> 実装 (#494)。
/// </summary>
internal sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}
