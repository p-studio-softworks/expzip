using System.Globalization;
using System.IO;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>
/// 書庫内のファイルを既定のアプリで開くために取り出す、一時ファイルの置き場 (#12)。
/// </summary>
/// <remarks>
/// <para>
/// 置き場は起動ごとに <c>%TEMP%\Expzip\session-*</c> の下に作り、アプリ終了時に
/// まるごと消す。exe と同じフォルダには置かない。持ち運び先が書き込み不可のことがあり、
/// 書けたとしても取り出したファイルを残すと「インストール不要」の建前が崩れるため。
/// </para>
/// <para>
/// 置き場には使用中であることを示す錠ファイルを作り、開いたまま保持する。
/// 異常終了で消し残した置き場を次回起動時に片付ける際、まだ動いている別の
/// インスタンスの置き場を巻き込んで消さないようにするため。
/// </para>
/// </remarks>
internal sealed class TempWorkspace : IDisposable
{
    private const string RootName = "Expzip";
    private const string SessionPrefix = "session-";
    private const string LockName = ".lock";
    private const string ClosedName = ".closed";
    private const string TransferHoldSuffix = ".transfer-hold";

    /// <summary>
    /// 錠ファイルが無い置き場を消し残しとみなすまでの猶予。
    /// 置き場を作ってから錠をかけるまでには僅かに間があり、その隙に別の
    /// インスタンスから消し残しと誤認されるのを防ぐ。
    /// </summary>
    private static readonly TimeSpan GraceBeforeAbandoned = TimeSpan.FromMinutes(5);

    /// <summary>書庫ごとの取り出し先。同じ書庫の2度目以降は同じ場所を使う。</summary>
    private readonly Dictionary<string, string> _byArchive = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>非同期ドラッグで受け側へコピー中のサブフォルダー (#494)。</summary>
    private readonly Lock _transferLock = new();
    private readonly HashSet<string> _activeTransfers = new(StringComparer.OrdinalIgnoreCase);

    private FileStream? _lockFile;
    private int _issued;

    private TempWorkspace(string directory, FileStream lockFile)
    {
        Directory = directory;
        _lockFile = lockFile;
    }

    /// <summary>この起動で使う置き場。</summary>
    public string Directory { get; }

    /// <summary>全インスタンス共通の親フォルダ。</summary>
    public static string Root => Path.Combine(Path.GetTempPath(), RootName);

    /// <summary>置き場を作る。</summary>
    /// <exception cref="IOException">一時フォルダに書き込めない場合。</exception>
    public static TempWorkspace Create() => Create(Root);

    /// <summary>親のフォルダーを指定して置き場を作る (テスト用、#520)。</summary>
    /// <exception cref="IOException">一時フォルダに書き込めない場合。</exception>
    internal static TempWorkspace Create(string root)
    {
        System.IO.Directory.CreateDirectory(root);

        // 親のフォルダーがジャンクションやシンボリックリンクなら使わない (#520)。
        // 取り出したファイルが、指す先の別の場所に置かれてしまう
        if (IsReparsePointPath(root))
        {
            throw new IOException(Strings.TempWorkspaceFailed(root));
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            // 名前は推測できないものにする (#520)。プロセス番号と時刻の名前は、起動する前に
            // 同じ名前のフォルダーやリンクを置いておける
            var directory = Path.Combine(root, SessionPrefix + Guid.NewGuid().ToString("N"));

            // 既にあるものは使わず、新しく作ったフォルダーだけを使う。作ったあとにリンクになっていれば
            // 使わない (#520)。消し残した過去の置き場を引き継ぐと、古い取り出し済みファイルを
            // そのまま開いてしまううえ、片付けの印も使用中の置き場に残ったままになる
            if (!TryCreateFreshDirectory(directory))
            {
                continue;
            }

            try
            {
                // CreateNew にして、僅かな時間差で他のインスタンスに先を越された
                // 場合にも横取りしないようにする。
                // DeleteOnClose にしておくと、強制終了でハンドルが閉じられた際にも
                // 錠だけは消える。錠が無く古い置き場は消し残しと判断できる。
                var lockFile = new FileStream(
                    Path.Combine(directory, LockName),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 1, FileOptions.DeleteOnClose);

                return new TempWorkspace(directory, lockFile);
            }
            catch (IOException)
            {
            }
        }

        throw new IOException(Strings.TempWorkspaceFailed(root));
    }

    /// <summary>
    /// 指定した書庫から取り出したファイルを置くフォルダ。
    /// 書庫ごとに分けるのは、別々の書庫に同じ名前のファイルが入っていても
    /// 上書きし合わないようにするため。
    /// </summary>
    /// <exception cref="IOException">作れなかった場合。同じ名前のものが既にある場合も含む (#520)。</exception>
    public string DirectoryFor(string archivePath)
    {
        if (_byArchive.TryGetValue(archivePath, out var existing))
        {
            return existing;
        }

        // 通し番号を付けるのは、書庫名だけでは別の場所にある同名の書庫を
        // 区別できないため。書庫名も残すのは、一時フォルダを覗いたときに
        // どれが何か分かるようにするため。
        var id = Interlocked.Increment(ref _issued);
        var directory = Path.Combine(
            Directory, $"{id:00}-{Sanitize(Path.GetFileNameWithoutExtension(archivePath))}");

        CreateFreshOrThrow(directory);
        _byArchive[archivePath] = directory;
        return directory;
    }

    /// <summary>
    /// 新しいフォルダーを作る。既にあるもの、作ったあとにリンクになっているものは使わずに例外にする (#520)。
    /// </summary>
    /// <exception cref="IOException">作れなかった場合。</exception>
    private static void CreateFreshOrThrow(string directory)
    {
        if (!TryCreateFreshDirectory(directory))
        {
            throw new IOException(Strings.TempWorkspaceFailed(directory));
        }
    }

    /// <summary>
    /// 1 回だけ使うフォルダー。<see cref="DirectoryFor"/> と違い、呼ぶたびに新しく作る。
    /// </summary>
    /// <remarks>
    /// 選んだものから新しい書庫を作るとき (#207) に使う。書庫ごとの取り出し先には、外のアプリで
    /// 書き換えている途中のファイルや、前に取り出した古いファイルが残っていることがあり、
    /// それを新しい書庫に入れてしまうため。使い終わったら呼んだ側で消す。
    /// </remarks>
    /// <param name="label">一時フォルダを覗いたときに、どれが何か分かるように付ける名前。</param>
    public string CreateScratchDirectory(string label)
    {
        var directory = ReserveScratchDirectory(label);

        CreateFreshOrThrow(directory);
        return directory;
    }

    /// <summary>
    /// 1 回だけ使うフォルダーのパスを予約する (#494)。この時点ではディスク上に作らない。
    /// ドラッグの途中でやめた場合や書庫内移動で空フォルダーを作らずに済ませるため。
    /// </summary>
    public string ReserveScratchDirectory(string label)
    {
        var id = Interlocked.Increment(ref _issued);
        return Path.Combine(Directory, $"{id:00}-{Sanitize(label)}");
    }

    /// <summary>
    /// 指定したパスに新しい空フォルダーを原子的に作る (#494)。
    /// 既に同じ場所にファイル・フォルダー・リンクが存在する場合は使わず <see langword="false"/> を返す。
    /// </summary>
    public static bool TryCreateFreshDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (Path.Exists(full) || File.Exists(full) || System.IO.Directory.Exists(full))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent) && !System.IO.Directory.Exists(parent))
        {
            System.IO.Directory.CreateDirectory(parent);
        }

        if (OperatingSystem.IsWindows())
        {
            if (!CreateDirectoryW(AtomicFile.LongPathIfNeeded(full), IntPtr.Zero))
            {
                return false;
            }
        }
        else
        {
            System.IO.Directory.CreateDirectory(full);
        }

        try
        {
            var info = new DirectoryInfo(full);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>非同期ドラッグのコピー進行中フォルダーとして保護対象に登録する (#494)。</summary>
    public void BeginTransfer(string directory)
    {
        var full = Path.GetFullPath(directory);
        lock (_transferLock)
        {
            _activeTransfers.Add(full);
        }
    }

    /// <summary>非同期ドラッグのコピー完了・中止時に保護対象から外す (#494)。</summary>
    public void EndTransfer(string directory)
    {
        var full = Path.GetFullPath(directory);
        lock (_transferLock)
        {
            _activeTransfers.Remove(full);
        }
    }

    /// <summary>置き場をまるごと消す。非同期コピー中のサブフォルダーは保留時刻マーカーで保護して残す (#494)。</summary>
    public void Dispose()
    {
        // 錠を先に手放さないと置き場を消せない
        _lockFile?.Dispose();
        _lockFile = null;

        string[] held;
        lock (_transferLock)
        {
            held = [.. _activeTransfers];
        }

        if (held.Length > 0)
        {
            var heldSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var holdTicks = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);

            foreach (var dir in held)
            {
                var full = Path.GetFullPath(dir);
                if (!IsReparsePointPath(full) && System.IO.Directory.Exists(full)
                    && string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Directory), StringComparison.OrdinalIgnoreCase))
                {
                    var markerPath = TransferHoldPathFor(Directory, Path.GetFileName(full));
                    WriteTransferHold(markerPath, holdTicks);
                    heldSet.Add(full);
                    heldSet.Add(Path.GetFullPath(markerPath));
                }
            }

            if (heldSet.Count > 0)
            {
                // 転送中でない項目だけ先に片付け、親セッションには .closed を付けずに残す
                DeleteNonHeldEntries(Directory, heldSet);
                return;
            }
        }

        if (TryDeleteTree(Directory))
        {
            return;
        }

        // 開いたままのアプリに掴まれていて消しきれなかった
        MarkClosed(Directory);
    }

    /// <summary>
    /// 転送保護マーカーをサブフォルダー内部ではなく親セッション直下 (<c>&lt;folder&gt;.transfer-hold</c>) に置く (#494)。
    /// 書庫のルート直下に同名のファイルやフォルダーが入っていても衝突しない。
    /// </summary>
    private static string TransferHoldPathFor(string sessionDirectory, string subFolderName)
        => Path.Combine(sessionDirectory, subFolderName + TransferHoldSuffix);

    private static void WriteTransferHold(string markerPath, string ticks)
    {
        try
        {
            File.WriteAllText(markerPath, ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
        }
    }

    private static void DeleteNonHeldEntries(string sessionDirectory, HashSet<string> heldSet)
    {
        try
        {
            if (IsReparsePointPath(sessionDirectory) || !System.IO.Directory.Exists(sessionDirectory))
            {
                return;
            }

            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            foreach (var entry in new DirectoryInfo(sessionDirectory).EnumerateFileSystemInfos("*", options))
            {
                var full = Path.GetFullPath(entry.FullName);
                if (heldSet.Contains(full))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    TryDeleteTree(full);
                }
                else
                {
                    TryDeleteFile(full);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
        }
    }

    /// <summary>
    /// 消しきれなかった置き場に、終わったことを示す印を残す。
    /// 次回起動時に猶予を待たずに片付けられるようにするため。
    /// </summary>
    private static void MarkClosed(string directory)
    {
        try
        {
            File.WriteAllBytes(Path.Combine(directory, ClosedName), []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
        }
    }

    /// <summary>
    /// 異常終了などで消し残した過去の置き場を片付ける。
    /// </summary>
    /// <param name="exclude">いま使っている置き場。消さずに残す。</param>
    /// <returns>消せた置き場の数。</returns>
    public static int CleanUpAbandoned(string? exclude)
        => CleanUpAbandoned(exclude, DateTime.UtcNow);

    /// <summary>現在時刻を指定できる版 (猶予時間の単体テスト用、#494)。</summary>
    internal static int CleanUpAbandoned(string? exclude, DateTime utcNow)
    {
        string[] candidates;
        try
        {
            candidates = System.IO.Directory.GetDirectories(Root, SessionPrefix + "*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
            return 0;
        }

        var removed = 0;
        foreach (var directory in candidates)
        {
            if (exclude is not null
                && string.Equals(directory, exclude, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsReparsePointPath(directory))
            {
                if (TryDeleteTree(directory))
                {
                    removed++;
                }

                continue;
            }

            if (IsLockedByAnotherProcess(directory))
            {
                continue;
            }

            if (HasAnyTransferHold(directory))
            {
                if (CleanUpSessionWithTransferHolds(directory, utcNow))
                {
                    removed++;
                }

                continue;
            }

            if (!IsAbandoned(directory, utcNow))
            {
                continue;
            }

            if (TryDeleteTree(directory))
            {
                removed++;
            }
            else
            {
                // 消せる分は消えるため、印そのものが消えていることがある。
                // 付け直しておかないと、次回は「出来たばかりの置き場」に見えてしまう。
                MarkClosed(directory);
            }
        }

        return removed;
    }

    private static bool IsLockedByAnotherProcess(string directory)
    {
        var lockPath = Path.Combine(directory, LockName);
        if (!File.Exists(lockPath))
        {
            return false;
        }

        try
        {
            using var probe = new FileStream(
                lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool HasAnyTransferHold(string sessionDirectory)
    {
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            foreach (var entry in new DirectoryInfo(sessionDirectory).EnumerateFiles("*" + TransferHoldSuffix, options))
            {
                if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is null)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
        }

        return false;
    }

    private static bool CleanUpSessionWithTransferHolds(string sessionDirectory, DateTime utcNow)
    {
        var sessionAbandoned = IsAbandoned(sessionDirectory, utcNow);
        var anyRemaining = false;

        try
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            var entries = new DirectoryInfo(sessionDirectory).EnumerateFileSystemInfos("*", options).ToList();

            // 親セッション直下の <subFolder>.transfer-hold を集める（書庫内展開先とは別階層）
            var holds = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry is FileInfo file
                    && file.Name.EndsWith(TransferHoldSuffix, StringComparison.OrdinalIgnoreCase)
                    && file.Name.Length > TransferHoldSuffix.Length
                    && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && file.LinkTarget is null)
                {
                    var folderName = file.Name[..^TransferHoldSuffix.Length];
                    holds[folderName] = file;
                }
            }

            var handledMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                if (string.Equals(entry.Name, ClosedName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry is DirectoryInfo sub)
                {
                    if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) || sub.LinkTarget is not null)
                    {
                        if (!TryDeleteTree(sub.FullName))
                        {
                            anyRemaining = true;
                        }

                        continue;
                    }

                    if (holds.TryGetValue(sub.Name, out var marker))
                    {
                        handledMarkers.Add(marker.FullName);
                        var holdTime = ReadTransferHoldUtc(marker.FullName);
                        if (holdTime is not null && utcNow - holdTime.Value > GraceBeforeAbandoned)
                        {
                            if (TryDeleteTree(sub.FullName))
                            {
                                TryDeleteFile(marker.FullName);
                            }
                            else
                            {
                                anyRemaining = true;
                            }
                        }
                        else
                        {
                            anyRemaining = true;
                        }
                    }
                    else if (sessionAbandoned)
                    {
                        if (!TryDeleteTree(sub.FullName))
                        {
                            anyRemaining = true;
                        }
                    }
                    else
                    {
                        anyRemaining = true;
                    }
                }
                else if (entry is FileInfo file
                         && file.Name.EndsWith(TransferHoldSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // サブフォルダーに対応するマーカーはフォルダー側で処理。孤立したマーカーは期限切れ後に削除
                    continue;
                }
                else if (sessionAbandoned)
                {
                    if (!TryDeleteFile(entry.FullName))
                    {
                        anyRemaining = true;
                    }
                }
                else
                {
                    anyRemaining = true;
                }
            }

            foreach (var marker in holds.Values)
            {
                if (handledMarkers.Contains(marker.FullName))
                {
                    continue;
                }

                var holdTime = ReadTransferHoldUtc(marker.FullName);
                if (holdTime is not null && utcNow - holdTime.Value > GraceBeforeAbandoned)
                {
                    if (!TryDeleteFile(marker.FullName))
                    {
                        anyRemaining = true;
                    }
                }
                else
                {
                    anyRemaining = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DirectoryNotFoundException)
        {
            return false;
        }

        if (anyRemaining)
        {
            return false;
        }

        return TryDeleteTree(sessionDirectory);
    }

    private static DateTime? ReadTransferHoldUtc(string holdFile)
    {
        try
        {
            var text = File.ReadAllText(holdFile).Trim();
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
                && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
            {
                return new DateTime(ticks, DateTimeKind.Utc);
            }

            return File.GetLastWriteTimeUtc(holdFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>まだ動いているインスタンスのものでないと判断できるか。</summary>
    private static bool IsAbandoned(string directory, DateTime utcNow)
    {
        var lockPath = Path.Combine(directory, LockName);

        if (File.Exists(lockPath))
        {
            // 停電などハンドルが閉じられずに終わったときも錠は残る。
            // ファイルがあるかどうかではなく、実際に掴まれているかで判断する。
            try
            {
                using var probe = new FileStream(
                    lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 使用中。動いているインスタンスの置き場なので触らない
                return false;
            }

            return true;
        }

        // 終了時に消しきれなかった印があれば、猶予を待たずに片付けてよい
        if (File.Exists(Path.Combine(directory, ClosedName)))
        {
            return true;
        }

        // 作られたばかりなら、錠をかける前かもしれないので手を出さない
        try
        {
            return utcNow - System.IO.Directory.GetCreationTimeUtc(directory)
                   > GraceBeforeAbandoned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 読み取り専用の属性を外す。書庫の中身に読み取り専用のファイルがあった場合や、
    /// 開いた先のアプリが属性を付けた場合、そのままでは消すことも取り出し直すこともできない。
    /// </summary>
    public static void ClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>フォルダを配下ごと消す。</summary>
    /// <returns>すべて消せた場合は true。</returns>
    /// <remarks>
    /// <para>
    /// リンクになっているフォルダーやファイル (ジャンクション、シンボリックリンク) の先には入らず、リンクだけを消す。
    /// ほかのプログラムが置き場にリンクを作っていても、その先の置き場の外のファイルを消したり、属性を変えたりしない。
    /// .NET の <see cref="System.IO.Directory.Delete(string, bool)"/> は、ジャンクションをマウントしたドライブとして外そうとして
    /// 「アクセスが拒否されました」で止まるので、1 段ずつたどって自分で消す。
    /// </para>
    /// <para>
    /// ファイルは読み取り専用の属性を外さずに消す (#356)。元に戻すために取っておいた書庫は、
    /// アプリを使う人の書庫と同じ実体のハードリンクのことがあり、属性は実体ごとに付くので、外すと書庫のものも外れる。
    /// </para>
    /// </remarks>
    public static bool TryDeleteTree(string directory)
    {
        if (!Path.Exists(directory) && !System.IO.Directory.Exists(directory) && !File.Exists(directory))
        {
            return true;
        }

        try
        {
            // 引数フォルダー自身がジャンクションやシンボリックリンクなら中身をたどらずリンクだけ消す (#494)
            var rootInfo = new DirectoryInfo(directory);
            if (rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || rootInfo.LinkTarget is not null)
            {
                if (rootInfo.Attributes.HasFlag(FileAttributes.Directory))
                {
                    System.IO.Directory.Delete(directory, recursive: false);
                    return true;
                }

                return TryDeleteFile(directory);
            }

            if (!System.IO.Directory.Exists(directory))
            {
                return true;
            }

            DeleteInside(directory);
            System.IO.Directory.Delete(directory, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 開いたままのアプリに掴まれているファイルは消せない。
            // 消せた分はそのまま消えており、残りは次回起動時に片付ける。
            return false;
        }
    }

    private static bool IsReparsePointPath(string path)
    {
        try
        {
            if (!Path.Exists(path) && !System.IO.Directory.Exists(path) && !File.Exists(path))
            {
                return false;
            }

            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }

            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>フォルダーの中身を消す。リンクの先には入らない。消せないものがあっても続け、最後に例外を投げる。</summary>
    private static void DeleteInside(string directory)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var failed = false;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            try
            {
                if (entry is not DirectoryInfo folder)
                {
                    // ファイルへのリンクは、リンクそのものを消す
                    failed |= !TryDeleteFile(entry.FullName);
                    continue;
                }

                var isLink = folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || folder.LinkTarget is not null;
                if (!isLink)
                {
                    DeleteInside(folder.FullName);
                }

                // Windows でないときは、フォルダーを指すリンクもファイルと同じく unlink で消す。フォルダーとして消すと失敗する (#443)
                if (isLink && !OperatingSystem.IsWindows())
                {
                    File.Delete(folder.FullName);
                    continue;
                }

                // リンクのフォルダーは、先をたどらずにリンクだけが消える
                folder.Delete(recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 開いたままのアプリに掴まれているものは消せない。ほかは消しておく
                failed = true;
            }
        }

        if (failed)
        {
            throw new IOException($"Could not delete everything in '{directory}'.");
        }
    }

    /// <summary>
    /// ファイルを、読み取り専用の属性を変えずに消す (#356)。消せたら <see langword="true"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Windows では、リンクをたどらずに 1 回開き、そのハンドルですべて済ませる。名前で開き直すと、
    /// その間に別のものに差し替わったときに、差し替わったものの属性を変えてしまう。
    /// 読み取り専用を気にせずに消す指定 (<c>FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE</c>) が使えない
    /// 古い Windows やドライブでは、同じ実体の名前がほかに無い普通のファイルだけ、読み取り専用を外してから消す。
    /// リンクやハードリンクは、属性に触れずに残す。
    /// </para>
    /// <para>
    /// Windows 以外では、フォルダーに書ければファイルの権限に関わらず消せるので、権限を変えない。
    /// </para>
    /// </remarks>
    internal static bool TryDeleteFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // 属性を書く権利は、読み取り専用を外すときだけ取る。削除の権利だけで消せるファイルを残さないため
        using var handle = CreateFileW(
            AtomicFile.LongPathIfNeeded(Path.GetFullPath(path)),
            DeleteAccess | FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        if (!ExtendedDeleteDisabled
            && (SetDisposition(handle, DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly)
                || SetDisposition(handle, DispositionDelete | DispositionIgnoreReadOnly)))
        {
            return true;
        }

        if (!GetFileInformationByHandle(handle, out var info)
            || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0
            || info.Links != 1)
        {
            return false;
        }

        if ((info.Attributes & (uint)FileAttributes.ReadOnly) == 0)
        {
            return SetFileInformationByHandle(handle, FileDispositionInfo, [1], 1);
        }

        // 同じファイルを、属性を書く権利も付けて開き直す。名前で開き直すと、別のものに差し替わっていることがある
        using var writable = ReOpenFile(handle, DeleteAccess | FileReadAttributes | FileWriteAttributes, FileShareAll, 0);
        if (writable.IsInvalid)
        {
            return false;
        }

        // FILE_BASIC_INFO。日時を 0 にすると変えない。この方法で書ける属性だけを残す (圧縮や暗号化は書けない)
        const uint Settable = (uint)(FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive
                                     | FileAttributes.NotContentIndexed | FileAttributes.Offline | FileAttributes.Temporary);
        var basic = new byte[40];
        var attributes = info.Attributes & Settable;
        BitConverter.TryWriteBytes(basic.AsSpan(32), attributes == 0 ? (uint)FileAttributes.Normal : attributes);
        return SetFileInformationByHandle(writable, FileBasicInfo, basic, basic.Length)
               && SetFileInformationByHandle(writable, FileDispositionInfo, [1], 1);
    }

    /// <summary>
    /// 読み取り専用を気にせずに消す指定を使わない。それが使えない古い Windows の道を確かめるテスト用。
    /// </summary>
    internal static bool ExtendedDeleteDisabled { get; set; }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle ReOpenFile(
        Microsoft.Win32.SafeHandles.SafeFileHandle original, uint access, uint share, uint flags);

    private static bool SetDisposition(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint flags)
        => SetFileInformationByHandle(handle, FileDispositionInfoEx, BitConverter.GetBytes(flags), sizeof(uint));

    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileWriteAttributes = 0x00000100;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileBasicInfo = 0;
    private const int FileDispositionInfo = 4;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string name, IntPtr security);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, byte[] info, int size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ByHandleFileInformation info);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerialNumber;
        public uint SizeHigh, SizeLow;
        public uint Links;
        public uint IndexHigh, IndexLow;
    }

    /// <summary>フォルダ名に使えない文字を落とす。</summary>
    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();

        if (cleaned.Length == 0)
        {
            return "archive";
        }

        // パス全体が長くなりすぎないよう頭を残して切る
        return cleaned.Length <= 40 ? cleaned : cleaned[..40];
    }
}
