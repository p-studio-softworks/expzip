using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Expzip.Archives;

/// <summary>
/// 取り出したファイルに、区分 3 以上の MotW を付けられなかったことを見張る (#321)。
/// </summary>
/// <remarks>
/// 書けたように見えても残らないドライブがあるので、最初の 1 個だけ、置き換えたあとで読み直す。
/// 取り出しの途中のファイルはこの読み方では読めないので、置き換えたあとに行う。並列の取り出しからも呼ばれる。
/// </remarks>
internal sealed class MarkWatch
{
    private int _verified;
    private volatile bool _lost;

    /// <summary>MotW が保存されなかったファイルがあった。</summary>
    public bool Lost => _lost;

    /// <summary>取り出せたファイルを 1 個知らせる。</summary>
    public void Committed(AtomicFile file, string target)
    {
        if (file.Zone is not { } zone || !MarkOfTheWeb.IsFromInternet(zone))
        {
            return;
        }

        if (file.MarkLost)
        {
            _lost = true;
        }
        else if (Interlocked.Exchange(ref _verified, 1) == 0 && MarkOfTheWeb.TryRead(target) is null)
        {
            _lost = true;
        }
    }
}

/// <summary>
/// 失敗しても元のファイルが残るように書く (#320)。
/// </summary>
/// <remarks>
/// <para>
/// 同じフォルダーの一時的な名前に書き、できあがってから 1 回の名前の変更で置き換える。
/// エラー、中止、強制終了のどれでも、元のファイルか、できあがった新しいファイルのどちらかが残る。
/// 書きかけが本来の名前で残ることもない。
/// </para>
/// <para>
/// 取り出しでは、同じ名前のものが無ければ本来の名前に直接書く (<see cref="CreateForExtraction"/>、#328)。
/// 壊すおそれのあるファイルが無いので、名前の変更でウイルス対策の検査を待たずに済む。書きかけは Windows が消す。
/// </para>
/// <para>
/// 一時ファイルには作った時点で MotW を付ける。名前は書庫の中の名前から作らず、実行されない拡張子にする。
/// 取り残されても、MotW の無い実行ファイルにはならない。
/// </para>
/// <para>
/// 電源が切れたときのために、既にあるファイルを置き換える前にだけディスクへ書き切る。
/// 新しく作るファイルでは待たない (小さなファイルをたくさん取り出すと遅くなる)。
/// </para>
/// </remarks>
internal sealed class AtomicFile : IDisposable
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int MoveAttempts = 5;

    /// <summary>書いている途中の一時ファイル。固まって終了するときに消す。</summary>
    private static readonly HashSet<string> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock Gate = new();
    private static bool _closed;

    /// <summary>一時ファイルの名前を決める処理。省くと既定の規則 (~guid.tmp) で決める。</summary>
    public static Func<string, string>? TemporaryPathOverride { get; set; }

    /// <summary>上書きを拒む保護属性の判定を差し替える処理。</summary>
    public static Func<string, FileAttributes, bool>? IsProtectedOverride { get; set; }

    /// <summary>
    /// 書く手順の節目を知らせる先 (#332)。テストが、書き切ってから置き換えているかなどの順番を確かめるのに使う。
    /// ふだんは null で、何もしない。
    /// </summary>
    /// <remarks>
    /// 知らせるのは出来事の名前とパス。<c>"flush"</c> はディスクへ書き切った直後、<c>"move"</c> は本来の名前に置き換える直前、
    /// <c>"direct"</c> は本来の名前に直接作る直前、<c>"fallback"</c> は直接作れずに置き換えの道へ移る直前、
    /// <c>"marked"</c> は MotW を付けた直後 (中身を書く前)、<c>"markflush"</c> は MotW をディスクへ書き切った直後。
    /// テストは <c>"direct"</c> を受けたときに同じ名前のものを置いて、確かめてから作るまでの間の割り込みを試す。
    /// </remarks>
    internal static Action<string, string>? Trace { get; set; }

    private readonly string _target;
    private readonly string _temporary;
    private readonly bool _overwrite;

    /// <summary>本来の名前に直接書いている (<see cref="CreateForExtraction"/>)。一時的な名前は無い。</summary>
    private readonly bool _direct;

    /// <summary>
    /// 置き換える先が、確認に挙げて「はい」と答えたファイルか (#372)。そうなら読み取り専用・隠し・システムでも置き換える。
    /// 書き始めるときと置き換える直前に呼ぶ。書いている間に別のファイルに差し替えられていたら、偽を返す。
    /// </summary>
    private readonly Func<string, bool>? _approved;
    private bool _replacing;
    private bool _writingClosed;
    private bool _finished;

    private AtomicFile(string target, string temporary, bool overwrite, string? zone, Func<string, bool>? approved = null)
    {
        _target = target;
        _temporary = temporary;
        _overwrite = overwrite;
        _approved = approved;

        RefuseUnreplaceable(target, IsApproved(target));
        _replacing = File.Exists(target);

        Register(temporary);
        try
        {
            Stream = Open(temporary);

            // MotW を先に付ける。アクセス権を写すと、MotW を書けなくなることがある
            Zone = zone;
            MarkLost = zone is not null && !MarkOfTheWeb.TryApply(temporary, zone);
            if (zone is not null)
            {
                Trace?.Invoke("marked", temporary);
            }

            if (_replacing)
            {
                CopyAccessRules(target, temporary);
            }
        }
        catch
        {
            Stream?.Dispose();
            Discard(temporary);
            throw;
        }
    }

    /// <summary>本来の名前に直接書くとき。MotW を付け、「閉じたら消す」を予約したあとのファイルを受け取る。</summary>
    private AtomicFile(string target, FileStream stream, string? zone, bool markLost)
    {
        _target = target;
        _temporary = target;
        _direct = true;
        Stream = stream;
        Zone = zone;
        MarkLost = markLost;
    }

    /// <summary>書き込む先。</summary>
    public FileStream Stream { get; }

    /// <summary>付けるように渡された MotW。</summary>
    public string? Zone { get; }

    /// <summary>MotW を渡されたのに、付けられなかった (exFAT など、MotW を保存できないドライブ)。</summary>
    public bool MarkLost { get; }

    /// <summary>書き始める。</summary>
    /// <param name="target">できあがったときの名前。</param>
    /// <param name="overwrite">既にあるファイルを置き換えるか。</param>
    /// <param name="zone">付ける MotW。</param>
    /// <exception cref="UnauthorizedAccessException">読み取り専用、隠し、システムのファイルや、フォルダーがその名前である場合。</exception>
    public static AtomicFile Create(string target, bool overwrite = true, string? zone = null)
        => new(target, TemporaryPathFor(target), overwrite, zone);

    /// <summary>
    /// 取り出しで書き始める。同じ名前のものが無ければ、本来の名前に直接書く (#328)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 一時的な名前から置き換えると、名前の変更のたびにウイルス対策の検査を待つ。小さなファイルが多いと 1.6 倍遅い。
    /// 同じ名前のものが無ければ、壊すおそれのあるファイルも無いので、本来の名前に新しく作る。
    /// その名前に何かあれば (ファイル、フォルダー、壊れたリンクも)、<see cref="Create"/> と同じ置き換えの道に移る。
    /// 置き換えの確かめ (書き込みの禁止、アクセス権) はそちらで全部通る。
    /// </para>
    /// <para>
    /// 書いている間は「閉じたら消す」を Windows に予約しておき、書き終えてから外す。エラー、中止、落ちた、
    /// 固まって終了させた、のどれでも Windows が書きかけを消す。残るのは電源断と、作ってから予約するまでの短い間に
    /// 終了したとき (0 バイト) だけで、どちらも MotW は付いている。
    /// 消すのは自分のハンドルが指すファイルなので、書いている間に名前を入れ替えられても、ほかのファイルは消さない。
    /// </para>
    /// </remarks>
    /// <exception cref="ReservedNameException">NUL など、この Windows で装置を指す名前の場合。</exception>
    /// <param name="approved">
    /// 置き換える先が、確認に挙げて「はい」と答えたファイルかを返す (#372)。そうなら読み取り専用・隠し・システムでも置き換える。
    /// </param>
    public static AtomicFile CreateForExtraction(string target, bool overwrite, string? zone, Func<string, bool>? approved = null)
    {
        // 直接書くときは装置の名前の判定を通らない形 (\\?\) で開くので、先に尋ねる。途中のフォルダーも見る (#517)
        if (ReservedNameException.IsAnyReserved(
                Path.IsPathFullyQualified(target) ? target : Path.Combine(Environment.CurrentDirectory, target)))
        {
            throw new ReservedNameException(target);
        }

        if (TryCreateDirect(target, zone) is { } direct)
        {
            return direct;
        }

        Trace?.Invoke("fallback", Path.GetFullPath(target));
        return new AtomicFile(target, TemporaryPathFor(target), overwrite, zone, approved);
    }

    /// <summary>置き換える先が、いま「はい」と答えたファイルか。</summary>
    private bool IsApproved(string target) => _approved?.Invoke(target) == true;

    /// <summary>
    /// 既にあるものを置き換えてよいかを、書き始める前に確かめる。読み取り専用・隠し・システムのファイルとフォルダー、
    /// 書き込みを禁じられたファイルは置き換えない。ふつうのファイルの書き出しと、リンクの置き換え (#508) で同じ判定にする。
    /// </summary>
    /// <param name="target">置き換える先。</param>
    /// <param name="approved">確認に挙げて「はい」と答えたファイルか (#372)。</param>
    /// <exception cref="UnauthorizedAccessException">置き換えてはいけない場合。</exception>
    internal static void RefuseUnreplaceable(string target, bool approved)
    {
        RefuseProtected(target, approved);
        if (!File.Exists(target))
        {
            return;
        }

        // 「はい」と答えた読み取り専用のファイルは、書き込みの権利で開けない。アクセス権だけを確かめる (#372)
        if (approved && IsReadOnly(target))
        {
            FileWriteAccess.Require(target);
        }
        else
        {
            RefuseUnwritable(target);
        }
    }

    /// <summary>
    /// 既にあるファイルに、個別のアクセス権 (受け継いだだけでないもの) が付いているか (#508)。
    /// アクセス権の無いドライブと、Windows でないときは <see langword="false"/>。
    /// </summary>
    /// <remarks>
    /// ふつうのファイルは、置き換えるときにこのアクセス権を写す (<see cref="CopyAccessRules"/>)。
    /// リンクでは、リンクを通して見える中身は指す先のアクセス権で守られるので、写しても守れない。
    /// </remarks>
    internal static bool HasOwnAccessRules(string target) => OwnAccessRules(target) is not null;

    private static bool IsReadOnly(string target)
    {
        try
        {
            return (File.GetAttributes(target) & FileAttributes.ReadOnly) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>できあがるまで使う名前。</summary>
    public static string TemporaryPathFor(string target)
        => TemporaryPathOverride?.Invoke(target)
           ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target))!, $"~{Guid.NewGuid():N}.tmp");

    /// <summary>
    /// 書いている一時ファイルに、別のファイルの個別のアクセス権を写す (#399)。
    /// 新しく作るファイルは置き換える先が無く、フォルダーのアクセス権になるので、元のファイルの写しを作るときに使う。
    /// 写せなければ例外を出す (アクセス権を読めない、書けないなど)。アクセス権の無いドライブでは何もしない。
    /// </summary>
    internal void CopyAccessRulesFrom(string source) => CopyAccessRules(source, _temporary);

    /// <summary>書き終えた。閉じて置き換える。</summary>
    /// <param name="lastWriteTime">付ける更新日時。</param>
    /// <returns>
    /// 置き換えたら <see langword="true"/>。上書きしない指定で、書いている間に同じ名前ができていたら <see langword="false"/>。
    /// </returns>
    public bool Commit(DateTime? lastWriteTime = null)
    {
        lock (Gate)
        {
            ThrowIfClosed();
        }

        if (_direct)
        {
            CommitDirect(lastWriteTime);
            return true;
        }

        // 書いている間に属性が変わることも、別のファイルに差し替えられることもある
        RefuseProtected(_target, IsApproved(_target));

        if (TryCommitOpen(lastWriteTime))
        {
            Finish();
            return true;
        }

        CloseWriting(lastWriteTime);

        try
        {
            // ディスクに書き切るのを待つ間にも差し替えられることがある。名前を変える直前に読み直す (#372)
            if (CheckBeforeRename())
            {
                // 読み取り専用のまま 1 回で置き換えられない場所 (USB メモリー、NAS など)。外してから置き換える (#372)
                MoveOverReadOnly(_temporary, _target);
            }
            else
            {
                Move(_temporary, _target, _overwrite);
            }
        }
        catch (IOException ex) when (!_overwrite && File.Exists(_target) && !IsSharing(ex))
        {
            return false;
        }

        Finish();
        return true;
    }

    /// <summary>
    /// 複数のファイルをまとめて置き換える。途中で失敗したら、それまでに置き換えたものを元に戻す。
    /// </summary>
    /// <remarks>
    /// 既にあるファイルは、一時的な名前にも見えるようにして (ハードリンク、作れなければコピー) から置き換える。
    /// 本来の名前には、どの時点でも古いか新しいかのファイルがある。強制終了や電源断では、組の一部だけが新しくなり、
    /// 一時的な名前が残ることがある。
    /// </remarks>
    /// <summary>その名前に何かあるか。リンクはたどらず、フォルダーや壊れたリンクも「ある」とみなす (#373、#380)。</summary>
    internal static bool Occupied(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public static void CommitAll(IReadOnlyList<AtomicFile> files)
    {
        lock (Gate)
        {
            ThrowIfClosed();
        }

        foreach (var file in files)
        {
            file.CloseWriting(null);
            RefuseProtected(file._target);

            // 置き換えない指定のものは、何か (フォルダーや壊れたリンクも) があれば、どれも置き換え始める前に止める (#373)
            if (!file._overwrite && Occupied(file._target))
            {
                throw new IOException("The file already exists.", unchecked((int)0x800700B7));
            }
        }

        var done = new List<(string Target, string? Kept)>();
        try
        {
            foreach (var file in files)
            {
                // 置き換えない指定のものは退避の道に入れない。確かめたあとに置かれたものも、名前の変更が失敗して残る
                string? kept = null;
                if (file._overwrite && File.Exists(file._target))
                {
                    kept = TemporaryPathFor(file._target);
                    if (!UndoHistory.HardLink.TryCreate(kept, file._target))
                    {
                        File.Copy(file._target, kept);
                    }

                    done.Add((file._target, kept));
                }

                Move(file._temporary, file._target, overwrite: kept is not null);
                file.Finish();

                if (kept is null)
                {
                    done.Add((file._target, null));
                }
            }
        }
        catch
        {
            for (var i = done.Count - 1; i >= 0; i--)
            {
                var (target, kept) = done[i];
                try
                {
                    if (kept is null)
                    {
                        Discard(target);
                    }
                    else
                    {
                        Move(kept, target, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 残りは戻す。最初の失敗の理由を伝える
                }
            }

            throw;
        }

        foreach (var (_, kept) in done)
        {
            if (kept is not null)
            {
                Discard(kept);
            }
        }
    }

    /// <summary>できあがっている作業用ファイルで置き換える。MotW とアクセス権は置き換える先から引き継ぐ。</summary>
    /// <param name="work">作業用ファイル。同じドライブに置く。</param>
    /// <param name="target">置き換える先。</param>
    /// <param name="overwrite">既にあるファイルを置き換えるか。</param>
    /// <param name="zone">付ける MotW。省くと、置き換える先に付いている MotW。</param>
    public static void Replace(string work, string target, bool overwrite = true, string? zone = null)
    {
        lock (Gate)
        {
            ThrowIfClosed();
        }

        var replacing = File.Exists(target);

        // 上書きしないなら置き換えずに断るので、MotW は扱わない。断る理由が「既にある」になるように
        var marking = overwrite || !replacing;
        var inherited = false;
        if (replacing)
        {
            RefuseUnwritable(target);
            if (marking && zone is null)
            {
                zone = MarkOfTheWeb.TryRead(target);
                inherited = zone is not null;
            }
        }

        // MotW を付けると更新日時が変わるので、同じ MotW が付いていれば付けず、付けたら更新日時を戻す。
        // 元に戻すときの作業用ファイルには、前の読めない MotW が残っていることがあるので、原文で比べる (#325)。
        // MotW はアクセス権より先に付ける。アクセス権を写すと、MotW を書けなくなることがある
        if (marking && zone is not null && !MarkOfTheWeb.HasExactly(work, zone))
        {
            var written = File.GetLastWriteTimeUtc(work);
            var kept = MarkOfTheWeb.TryApply(work, zone) && MarkOfTheWeb.HasExactly(work, zone);
            Trace?.Invoke("marked", work);

            // MotW を保存できる場所で付けられなければ、置き換えない (#350)。区分は問わない。
            // 書けたと返っても残らない場所があるので、読み直して確かめる。
            // 保存できない場所 (exFAT など) では、もともと MotW が残らないので止めない
            if (!kept && (MarkOfTheWeb.Override is null ? MarkOfTheWeb.CanStore(work) : inherited))
            {
                throw new MarkNotKeptException(target);
            }

            try
            {
                File.SetLastWriteTimeUtc(work, written);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 更新日時が今の時刻になるだけで、書庫の中身と MotW は正しい
            }
        }

        // 既にあるファイルを置き換えるときは、MotW と中身をディスクに書き切ってから置き換える (#347)。
        // 書き切ったあとに MotW を付けると、その直後の電源断で、置き換わった書庫に MotW が残らないことがある
        if (replacing)
        {
            FlushMark(work, zone);
            CopyAccessRules(target, work);

            using var stream = new FileStream(work, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            stream.Flush(flushToDisk: true);
            Trace?.Invoke("flush", work);
        }

        Move(work, target, overwrite);
    }

    /// <summary>
    /// 同じ作業の中で作ったばかりのファイルを、できあがった作業用ファイルで置き換える (#327)。
    /// </summary>
    /// <remarks>
    /// <see cref="ZipArchiveWriter.CreateWith"/> が、自分で作った空の書庫に中身を入れるときだけに使う。
    /// 守る中身が無いので、ディスクに書き切るのを待たない (写真や動画 256 MB の圧縮が 0.2 秒から 0.37 秒になっていた)。
    /// アクセス権と MotW は引き継がない。自分で作った空の書庫には無く、ほかのプログラムに差し替えられていたら、
    /// そちらのものを持ち込んでしまうため。アプリを使う人のファイルを置き換えるときは <see cref="Replace"/> を使う。
    /// </remarks>
    internal static void ReplaceFresh(string work, string target)
    {
        lock (Gate)
        {
            ThrowIfClosed();
        }

        Move(work, target, overwrite: true);
    }

    /// <summary>文字列を書く。</summary>
    public static void WriteAllText(string target, string text)
    {
        using var file = Create(target);
        file.Stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
        file.Commit();
    }

    /// <summary>ファイルをコピーする。MotW も写す。</summary>
    public static void Copy(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var file = Create(target, overwrite: true, MarkOfTheWeb.TryRead(source));
        input.CopyTo(file.Stream);
        file.Commit(File.GetLastWriteTime(source));
    }

    /// <summary>
    /// 固まった処理を残して終了するときに呼ぶ。書いている途中の一時ファイルを消し、これからは作らせない。
    /// </summary>
    /// <remarks>
    /// 止まっていた処理が動き出すことがあるので、置き換えも断る。ネットワークの場所では消すのも固まるので、待つ時間を区切る。
    /// 開いている間は消えず、プロセスが終わって閉じたときに消える。
    /// </remarks>
    public static void AbandonAll(TimeSpan wait)
    {
        string[] remaining;
        lock (Gate)
        {
            _closed = true;
            remaining = [.. Active];
        }

        var removing = Task.Run(() =>
        {
            foreach (var path in remaining)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 消せなければ .tmp が残るだけ
                }
            }
        });

        removing.Wait(wait);
    }

    /// <summary>まだ置き換えていなければ、一時ファイルを消す。</summary>
    public void Dispose()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;

        if (_direct)
        {
            // 「閉じたら消す」を予約してあるので、閉じれば Windows が消す。名前では消さない (入れ替わっていることがある)
            try
            {
                Stream.Dispose();
            }
            catch (IOException)
            {
                // 容量不足で、閉じるときの書き出しに失敗しても、閉じて消える
            }

            return;
        }

        try
        {
            // 容量不足で、閉じるときの書き出しに失敗することがある
            Stream.Dispose();
        }
        finally
        {
            Discard(_temporary);
        }
    }

    /// <summary>一時ファイルを開く。名前を変えられるように、削除の権利も付けて開く。</summary>
    private static FileStream Open(string temporary)
    {
        var mode = TemporaryPathOverride is null && ZipArchiveWriter.WorkFilePathOverride is null ? FileMode.CreateNew : FileMode.Create;
        const FileShare Share = FileShare.Read | FileShare.Delete;

        return OperatingSystem.IsWindows()
            ? new FileInfo(temporary).Create(
                mode,
                FileSystemRights.Write | FileSystemRights.ReadAttributes | FileSystemRights.Delete | FileSystemRights.Synchronize,
                Share, 4096, FileOptions.None, null)
            : new FileStream(temporary, mode, FileAccess.Write, Share);
    }

    /// <summary>
    /// 開いたまま名前を変えて、閉じる。
    /// </summary>
    /// <remarks>
    /// 閉じてから名前を変えると、変えるときにウイルス対策などがもう一度調べるので遅い。実測で、小さなファイル
    /// 2 万個を 20 本で作るのに、直接書くと 1.8 秒、閉じてから変えると 4.9 秒、開いたまま変えると 2.4 秒。
    /// できないとき (ほかの OS、対応していないドライブなど) は <see langword="false"/> を返す。呼び出し側が閉じてから変える。
    /// </remarks>
    /// <summary>
    /// 名前を変える直前の確かめ (#372)。置き換える先が「はい」と答えたファイルかを読み直し、そうでなければ、読み取り専用・隠し・システムの
    /// ファイルを置き換えずに例外を投げる。
    /// </summary>
    /// <returns>置き換える先が「はい」と答えた読み取り専用のファイルなら <see langword="true"/>。読み取り専用のまま置き換える。</returns>
    /// <exception cref="UnauthorizedAccessException">置き換えてはいけないファイルの場合。</exception>
    private bool CheckBeforeRename() => CheckBeforeRename(_target, IsApproved(_target), _overwrite);

    /// <inheritdoc cref="CheckBeforeRename()"/>
    /// <remarks>リンクの置き換え (#508) でも、名前を変える直前に同じ確かめを通す。</remarks>
    internal static bool CheckBeforeRename(string target, bool approved, bool overwrite)
    {
        RefuseProtected(target, approved);

        // Windows でないときは、フォルダーに書ければ読み取り専用のファイルも名前の変更で置き換えられる。外す道は通らない
        return approved && overwrite && OperatingSystem.IsWindows() && IsReadOnly(target);
    }

    /// <summary>
    /// 一時的な名前に作ったリンクで、「はい」と答えた読み取り専用のファイルを置き換える (#508)。ふつうのファイルと同じく、
    /// 読み取り専用のまま 1 回で置き換え、それが使えない場所では読み取り専用を外してから置き換える (#372)。
    /// </summary>
    /// <remarks>リンクはたどらずに開き、リンクそのものの名前を変える。</remarks>
    internal static void MoveLinkOverReadOnly(string temporary, string target)
    {
        if (!IgnoreReadOnlyRenameDisabled)
        {
            using var handle = CreateFileW(
                LongPathIfNeeded(Path.GetFullPath(temporary)), DeleteAccess, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw MoveError(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), temporary, target);
            }

            if (RenameOpen(handle, Path.GetFullPath(target), overwrite: true, ignoreReadOnly: true))
            {
                return;
            }

            // Windows が使用中などの理由で置き換えさせなかったときは、外さずにその理由で止める
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (!IsUnsupported(error))
            {
                throw MoveError(error, temporary, target);
            }
        }

        MoveOverReadOnly(temporary, target);
    }

    private bool TryCommitOpen(DateTime? lastWriteTime)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8 || _writingClosed)
        {
            return false;
        }

        var replacing = File.Exists(_target);
        if (replacing && !MarkLost)
        {
            FlushMark(_temporary, Zone);
        }

        Stream.Flush(flushToDisk: replacing);
        if (replacing)
        {
            Trace?.Invoke("flush", _temporary);
        }

        // 書き終えてから付ける。付けたあとは、閉じても書き込んだ時刻で上書きされない
        if (lastWriteTime is { } time && time != default)
        {
            try
            {
                File.SetLastWriteTime(Stream.SafeFileHandle, time);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
            {
                // 範囲外の日付が入っている書庫がある。中身は取り出せている
            }
        }

        // ディスクに書き切るのを待つ間にも差し替えられることがある。名前を変える直前に読み直す (#372)
        var ignoreReadOnly = CheckBeforeRename();
        if (!RenameOpen(Stream.SafeFileHandle, Path.GetFullPath(_target), _overwrite, ignoreReadOnly))
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();

            // 読み取り専用のまま置き換える指定が使えない場所なら、閉じてから外して置き換える道に移る。
            // Windows が使用中などの理由で置き換えさせなかったときは、外さずにその理由で止める。外すと、強制終了で外れたまま残ることがある
            if (ignoreReadOnly && !IgnoreReadOnlyRenameDisabled && !IsUnsupported(error))
            {
                throw MoveError(error, _temporary, _target);
            }

            return false;
        }

        _writingClosed = true;
        Stream.Dispose();
        return true;
    }

    /// <summary>
    /// 本来の名前に新しく作る。MotW を付け、「閉じたら消す」を予約して返す。その名前に何かあれば <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// リンクをたどらずに開く (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>) ので、壊れたリンクが置かれていても、その先には作らない。
    /// 削除を共有しない。予約するまでの間に、ほかのプログラムに名前を変えられて、入れ替わったものに MotW を付けたり消したりしないため。
    /// 予約の間はほかのプログラムがファイルを開けないので、MotW (別のストリーム) は予約より前に付ける。中身はその後で書く。
    /// 予約できない場所 (ほかの OS、対応していないドライブ) では、作ったものを消して置き換えの道に移る。
    /// </remarks>
    private static AtomicFile? TryCreateDirect(string target, string? zone)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        lock (Gate)
        {
            ThrowIfClosed();
        }

        var full = Path.GetFullPath(target);
        Trace?.Invoke("direct", full);
        var handle = CreateFileW(
            LongPath(full), FileGenericWrite | FileReadAttributes | DeleteAccess, FileShareRead,
            IntPtr.Zero, CreateNew, FileAttributeNormal | FileFlagOpenReparsePoint, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            // 既にある、フォルダーがある、作れない、のどれでも置き換えの道に移る。作れない理由はそちらが今どおりに伝える
            handle.Dispose();
            return null;
        }

        try
        {
            // 予約された名前は先に断っているが、装置に当たったら書かない
            if (GetFileType(handle) != FileTypeDisk)
            {
                throw new ReservedNameException(target);
            }

            var markLost = zone is not null && !MarkOfTheWeb.TryApply(full, zone);
            if (zone is not null)
            {
                // 「閉じたら消す」を予約すると、ほかから開けなくなる。テストが MotW を読めるのはここまで
                Trace?.Invoke("marked", full);
            }

            if (!SetDeleteOnClose(handle, true))
            {
                // 作ったのは自分なので、名前で消してよい。この間に入れ替わることはまず無い
                handle.Dispose();
                ZipArchiveWriter.TryDelete(full);
                return null;
            }

            return new AtomicFile(full, new FileStream(handle, FileAccess.Write, 4096), zone, markLost);
        }
        catch
        {
            SetDeleteOnClose(handle, true);
            handle.Dispose();
            throw;
        }
    }

    /// <summary>直接書いたファイルを確定する。日時を付け、「閉じたら消す」を外して閉じる。名前は変えない。</summary>
    private void CommitDirect(DateTime? lastWriteTime)
    {
        // 書き終えてから日時を付ける。付けたあとは、閉じても書き込んだ時刻で上書きされない
        Stream.Flush(flushToDisk: false);

        if (lastWriteTime is { } time && time != default)
        {
            try
            {
                File.SetLastWriteTime(Stream.SafeFileHandle, time);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
            {
                // 範囲外の日付が入っている書庫がある。中身は取り出せている
            }
        }

        if (!SetDeleteOnClose(Stream.SafeFileHandle, false))
        {
            // 外せなければ、閉じたときに消える。取り出せなかったものとして知らせる
            throw new IOException(
                $"Could not keep '{_target}'.", System.Runtime.InteropServices.Marshal.GetHRForLastWin32Error());
        }

        _finished = true;
        Stream.Dispose();
    }

    /// <summary>「閉じたら消す」を予約する、または外す (<c>FILE_DISPOSITION_INFO</c>)。</summary>
    private static bool SetDeleteOnClose(Microsoft.Win32.SafeHandles.SafeFileHandle handle, bool delete)
    {
        const int FileDispositionInfo = 4;
        return SetFileInformationByHandle(handle, FileDispositionInfo, [delete ? (byte)1 : (byte)0], 1);
    }

    /// <summary>Windows の関数に渡すときに、長いパスでも開ける形にする。</summary>
    private static string LongPath(string full)
        => full.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + full[2..]
                : @"\\?\" + full;

    private const uint FileGenericWrite = 0x00120116;
    private const uint FileReadAttributes = 0x00000080;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileShareRead = 0x00000001;
    private const uint CreateNew = 1;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileTypeDisk = 1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetFileType(Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    /// <summary>開いているファイルの名前を変える (64 ビットの <c>FILE_RENAME_INFO</c>)。</summary>
    /// <param name="ignoreReadOnly">
    /// 読み取り専用のファイルも 1 回で置き換える (<c>FileRenameInfoEx</c> の <c>FILE_RENAME_FLAG_IGNORE_READONLY_ATTRIBUTE</c>、#372)。
    /// POSIX の指定は付けない。付けると、ほかのアプリが開いているファイルも置き換わり、そのアプリでの変更が失われる。
    /// 使えない場所 (古い Windows、USB メモリー、NAS など) では <see langword="false"/> を返し、呼び出し側が別の道で置き換える。
    /// </param>
    private static bool RenameOpen(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, string target, bool overwrite, bool ignoreReadOnly = false)
    {
        const int FileRenameInfo = 3;
        const int FileRenameInfoEx = 22;
        const uint ReplaceIfExists = 0x1;
        const uint IgnoreReadOnlyAttribute = 0x40;
        const int NameOffset = 20;

        if (ignoreReadOnly && IgnoreReadOnlyRenameDisabled)
        {
            return false;
        }

        // 長いパスは、ファイルを開くときと同じ形にする
        var name = LongPathIfNeeded(target);

        var bytes = Encoding.Unicode.GetBytes(name);
        var info = new byte[NameOffset + bytes.Length + 2];
        if (ignoreReadOnly)
        {
            // FileRenameInfoEx では、先頭の 1 バイトの代わりに 4 バイトのフラグになる。並びは同じ
            BitConverter.TryWriteBytes(info.AsSpan(0), ReplaceIfExists | IgnoreReadOnlyAttribute);
        }
        else
        {
            info[0] = overwrite ? (byte)1 : (byte)0;
        }

        BitConverter.TryWriteBytes(info.AsSpan(16), bytes.Length);
        bytes.CopyTo(info, NameOffset);

        Trace?.Invoke("move", target);
        return SetFileInformationByHandle(handle, ignoreReadOnly ? FileRenameInfoEx : FileRenameInfo, info, info.Length);
    }

    /// <summary>Windows が「この指定は使えない」と返したか (関数が無い、対応していない、引数が正しくない、情報の種類が無い)。</summary>
    private static bool IsUnsupported(int error) => error is 1 or 50 or 87 or 124;

    /// <summary>
    /// 読み取り専用のまま 1 回で置き換える指定を使わない。それが使えない場所の道 (外してから置き換える) を確かめるテスト用。
    /// </summary>
    internal static bool IgnoreReadOnlyRenameDisabled { get; set; }

    /// <summary>
    /// 読み取り専用のファイルを、読み取り専用を外してから置き換える (#372)。1 回で置き換えられない場所のための道。
    /// </summary>
    /// <remarks>
    /// 名前で開き直すと別のものに差し替わっていることがあるので、リンクをたどらずに 1 回開き、そのハンドルで確かめて外す
    /// (<see cref="TempWorkspace"/> の読み取り専用のファイルを消す道と同じ作り、#356)。リンクのものと、ほかの名前 (ハードリンク) が
    /// あるものは外さない。属性は実体ごとに付くので、「はい」と答えていない名前の属性まで変わるため。
    /// 開いたままでは Windows が置き換えさせないので、外したら閉じてから置き換える。置き換えられなければ開き直し、
    /// 同じファイル (番号が同じ) のときだけ読み取り専用を戻す。外してから置き換えるまでの間に強制終了すると、
    /// 中身はそのままで、読み取り専用だけが外れて残る (#372 で受け入れると決めた)。
    /// </remarks>
    private static void MoveOverReadOnly(string temporary, string target)
    {
        var full = LongPathIfNeeded(Path.GetFullPath(target));
        uint attributes;
        ByHandleFileInformation info;

        using (var handle = OpenAttributes(full))
        {
            var basic = new byte[40];
            if (!GetFileInformationByHandleEx(handle, FileBasicInfo, basic, basic.Length)
                || !GetFileInformationByHandle(handle, out info))
            {
                throw MoveError(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), temporary, target);
            }

            attributes = BitConverter.ToUInt32(basic, 32);
            if ((attributes & (uint)FileAttributes.ReparsePoint) != 0 || info.NumberOfLinks != 1)
            {
                throw new LinkedReadOnlyException(target);
            }

            SetAttributes(handle, attributes & ~(uint)FileAttributes.ReadOnly, temporary, target);
            Trace?.Invoke("unreadonly", target);
        }

        try
        {
            Move(temporary, target, overwrite: true);
        }
        catch
        {
            // まだ元のファイルが残っているはず。同じファイルのときだけ戻す
            try
            {
                using var again = OpenAttributes(full);
                if (GetFileInformationByHandle(again, out var now)
                    && now.VolumeSerialNumber == info.VolumeSerialNumber
                    && now.FileIndexHigh == info.FileIndexHigh && now.FileIndexLow == info.FileIndexLow)
                {
                    SetAttributes(again, attributes, temporary, target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 戻せなくても、中身は元のまま。最初の失敗の理由を伝える
            }

            throw;
        }
    }

    /// <summary>属性を読み書きするために、リンクをたどらずに開く。</summary>
    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenAttributes(string longPath)
    {
        var handle = CreateFileW(
            longPath, FileReadAttributes | FileWriteAttributes, FileShareAll,
            IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw MoveError(error, longPath, longPath);
        }

        return handle;
    }

    /// <summary>属性だけを書く。日時は 0 にすると変えない。</summary>
    private static void SetAttributes(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint attributes, string temporary, string target)
    {
        var basic = new byte[40];
        BitConverter.TryWriteBytes(basic.AsSpan(32), attributes == 0 ? (uint)FileAttributes.Normal : attributes);
        if (!SetFileInformationByHandle(handle, FileBasicInfo, basic, basic.Length))
        {
            throw MoveError(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), temporary, target);
        }
    }

    private const uint FileWriteAttributes = 0x00000100;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const int FileBasicInfo = 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, byte[] info, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ByHandleFileInformation info);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, byte[] info, int size);

    private void CloseWriting(DateTime? lastWriteTime)
    {
        if (_writingClosed)
        {
            return;
        }

        _writingClosed = true;
        _replacing = File.Exists(_target);

        if (_replacing)
        {
            if (!MarkLost)
            {
                FlushMark(_temporary, Zone);
            }

            Stream.Flush(flushToDisk: true);
            Trace?.Invoke("flush", _temporary);
        }

        Stream.Dispose();

        if (lastWriteTime is { } time && time != default)
        {
            try
            {
                File.SetLastWriteTime(_temporary, time);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
            {
                // 範囲外の日付が入っている書庫がある。中身は取り出せている
            }
        }
    }

    private void Finish()
    {
        _finished = true;
        Unregister(_temporary);
    }

    private static void Register(string temporary)
    {
        lock (Gate)
        {
            ThrowIfClosed();
            Active.Add(temporary);
        }
    }

    private static void Unregister(string temporary)
    {
        lock (Gate)
        {
            Active.Remove(temporary);
        }
    }

    private static void ThrowIfClosed()
    {
        if (_closed)
        {
            throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// 付けた MotW (別のストリーム) をディスクに書き切る (#347)。既にあるファイルを置き換える前に呼ぶ。
    /// </summary>
    /// <remarks>
    /// 中身を書き切っても、MotW のストリームは書き切られない。書き切れなくても置き換えは止めない。
    /// 困るのは置き換えの直後に電源が切れたときだけで、止めると MotW を保存できないドライブで保存できなくなる。
    /// </remarks>
    private static void FlushMark(string path, string? zone)
    {
        // MotW を別のストリームに書かない差し替え (MarkOfTheWeb.Override) では、書き切るものが無い
        if (zone is null || MarkOfTheWeb.Override is not null)
        {
            return;
        }

        try
        {
            // 書き切れるのは、書き込みの権利のあるハンドルだけ。開くだけで、中身も更新日時も変えない
            using var mark = new FileStream(
                path + MarkOfTheWeb.StreamSuffix, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            mark.Flush(flushToDisk: true);
            Trace?.Invoke("markflush", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // MotW を保存できないドライブ (exFAT など) や、MotW を付けられなかったとき
        }
    }

    private static void Discard(string path)
    {
        ZipArchiveWriter.TryDelete(path);
        Unregister(path);
    }

    /// <summary>
    /// 読み取り専用、隠し、システムのファイルは置き換えない。
    /// </summary>
    /// <remarks>
    /// 直接書くときは Windows が断るが、名前の変更では隠しファイルやシステムファイルも置き換えられてしまう。
    /// 書庫に入れた名前で、取り出し先の <c>desktop.ini</c> などを置き換えさせない。
    /// </remarks>
    /// <param name="target">置き換える先。</param>
    /// <param name="approved">
    /// 確認に挙げて「はい」と答えたファイルか (#372)。そうなら読み取り専用・隠し・システムでも置き換える。フォルダーは置き換えない。
    /// </param>
    private static void RefuseProtected(string target, bool approved = false)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(target);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        var isProtected = approved
            ? (attributes & FileAttributes.Directory) != 0
            : IsProtectedOverride is not null
                ? IsProtectedOverride(target, attributes)
                : (attributes & (FileAttributes.Directory | FileAttributes.ReadOnly
                                                            | FileAttributes.Hidden | FileAttributes.System)) != 0;

        if (isProtected)
        {
            throw new UnauthorizedAccessException($"Access to the path '{target}' is denied.");
        }
    }

    /// <summary>
    /// 書き込みを禁じられたファイルは置き換えない。
    /// </summary>
    /// <remarks>
    /// 名前の変更に要るのはフォルダーの権利なので、ファイルのアクセス権で書き込みを禁じていても置き換えられてしまう。
    /// 切り詰めずに、書き込みの権利で開いてみる。ほかのプログラムが使用中なら、ここでその理由で断る。
    /// </remarks>
    private static void RefuseUnwritable(string target)
    {
        using var probe = new FileStream(
            target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>
    /// 既にあるファイルに個別に付けられたアクセス権を、一時ファイルへ写す。
    /// </summary>
    /// <remarks>
    /// 置き換えるとフォルダーのアクセス権に戻るので、閉じていたファイルの新しい中身がほかの利用者に見えることがある。
    /// フォルダーから受け継いだだけなら、一時ファイルも同じなので何もしない。写せなければ置き換えない。
    /// </remarks>
    private static void CopyAccessRules(string target, string temporary)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(temporary, ModeForReplacement(File.GetUnixFileMode(target)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return;
        }

        if (OwnAccessRules(target) is not { } rules)
        {
            return;
        }

        var file = new FileInfo(temporary);
        var wanted = rules.GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        if (file.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access)
            != wanted)
        {
            // 読んだものをそのまま渡しても、変更が無いものとして書かれない。作り直して渡す
            var copy = new FileSecurity();
            copy.SetSecurityDescriptorSddlForm(wanted, AccessControlSections.Access);
            file.SetAccessControl(copy);
        }
    }

    /// <summary>
    /// Windows でないときに、置き換える先の権限から、新しいファイルに付ける権限を決める (#418)。
    /// 持ち主の書き込みの権利は必ず付ける。Unix の権限は、Windows の読み取り専用の属性も兼ねる。置き換えたファイルに元の属性は
    /// 付け直さない (#372) ので、「はい」と答えて置き換えた書き込み禁止 (<c>0444</c> など) のファイルを、また読み取り専用にしない。
    /// 読み取り専用のままだと、同じ名前の 2 つ目の項目や、次の上書きで置き換えられない。
    /// setuid・setgid・sticky は写さない。新しい中身 (書庫から届いたものなど) が、元のファイルの特別な権限で動かないように。
    /// </summary>
    internal static UnixFileMode ModeForReplacement(UnixFileMode original)
        => (original | UnixFileMode.UserWrite) & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit);

    /// <summary>
    /// 既にあるファイルに個別に付けられたアクセス権。フォルダーから受け継いだだけのもの、アクセス権の無いドライブ (exFAT など)、
    /// Windows でないときは <see langword="null"/>。
    /// </summary>
    private static FileSecurity? OwnAccessRules(string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        FileSecurity rules;
        try
        {
            rules = new FileInfo(target).GetAccessControl(AccessControlSections.Access);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                                       or NotSupportedException)
        {
            // アクセス権の無いドライブ (exFAT など)
            return null;
        }

        return !rules.AreAccessRulesProtected
               && rules.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count == 0
            ? null
            : rules;
    }

    /// <summary>名前を変える。ウイルス対策などが一瞬つかんでいることがあるので、短くやり直す。</summary>
    private static void Move(string source, string target, bool overwrite)
    {
        Trace?.Invoke("move", target);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                RenameOnly(source, target, overwrite);
                return;
            }
            catch (Exception ex) when (attempt < MoveAttempts
                                       && (IsSharing(ex) || (ex is UnauthorizedAccessException && overwrite)))
            {
                Thread.Sleep(50 * attempt);
            }
            catch (UnauthorizedAccessException) when (overwrite && File.Exists(target))
            {
                // ほかのプログラムが使用中のファイルは、置き換えようとすると「アクセスが拒否されました」になる。
                // 本当の理由を伝えるために、開いてみる
                using var probe = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                throw;
            }
        }
    }

    /// <summary>ほかのプログラムが開いているために失敗したか (共有違反、ロック違反)。</summary>
    internal static bool IsSharing(Exception ex)
        => ex is IOException { HResult: SharingViolation or LockViolation };

    /// <summary>
    /// 名前だけを変える。別のドライブなら失敗する (#352)。
    /// </summary>
    /// <remarks>
    /// .NET の <see cref="File.Move(string, string, bool)"/> は、別のドライブへはコピーして元を消す。
    /// 途中で止まると、置き換える先が書きかけになる。パスの先頭が同じでも、ジャンクションやマウントしたフォルダーの先は
    /// 別のドライブのことがあるので、ドライブの判断は OS に任せ、コピーを許さずに呼ぶ。
    /// </remarks>
    private static void RenameOnly(string source, string target, bool overwrite)
    {
        var from = Path.GetFullPath(source);
        var to = Path.GetFullPath(target);

        if (OperatingSystem.IsWindows())
        {
            const uint ReplaceExisting = 0x1;
            if (!MoveFileExW(LongPathIfNeeded(from), LongPathIfNeeded(to), overwrite ? ReplaceExisting : 0))
            {
                throw MoveError(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), from, to);
            }

            return;
        }

        if (!overwrite)
        {
            // rename は置き換える先があれば必ず置き換えるので、上書きしない指定では新しい名前のリンクを作ってから元の名前を消す。
            // 既にあれば (別のドライブでも) リンクを作れずに失敗する。.NET の File.Move と同じやり方
            if (LinkUnix(from, to) == 0)
            {
                // 元の名前を消せなくても、置き換える先はできあがっている。作業用の名前が残るだけ
                UnlinkUnix(from);
                return;
            }

            var linkError = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            const int EPERM = 1, EOPNOTSUPP = 95, ENOTSUP_MAC = 45, EOPNOTSUPP_MAC = 102;
            if (linkError is not (EPERM or EOPNOTSUPP or ENOTSUP_MAC or EOPNOTSUPP_MAC))
            {
                throw UnixMoveError(linkError, from);
            }

            // ハードリンクの無いドライブでは、確かめてから名前を変える。その一瞬の間にできたものは置き換わる
            if (Path.Exists(to))
            {
                throw new IOException("The file already exists.", unchecked((int)0x800700B7));
            }
        }

        if (RenameUnix(from, to) != 0)
        {
            throw UnixMoveError(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), from);
        }
    }

    /// <summary>Windows のエラーを、.NET のファイルの関数と同じ種類の例外にする。</summary>
    /// <remarks>
    /// 文にはパスを入れない。.NET の文にも無く、入れると <c>Strings.Reason</c> が作業用の名前を理由として画面に出してしまう。
    /// </remarks>
    private static Exception MoveError(int error, string source, string target)
    {
        var message = new System.ComponentModel.Win32Exception(error).Message;
        return error switch
        {
            2 => new FileNotFoundException(message, source),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            206 => new PathTooLongException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | error),
        };
    }

    private static Exception UnixMoveError(int errno, string source)
    {
        var message = System.Runtime.InteropServices.Marshal.GetPInvokeErrorMessage(errno);
        return errno switch
        {
            1 or 13 => new UnauthorizedAccessException(message),
            2 => new FileNotFoundException(message, source),
            17 => new IOException(message, unchecked((int)0x800700B7)),
            _ => new IOException(message),
        };
    }

    /// <summary>長いパスだけを、Windows の関数で開ける形にする。</summary>
    internal static string LongPathIfNeeded(string full)
        => full.Length < 260 ? full : LongPath(full);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string newName, uint flags);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int RenameUnix(string existing, string newName);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string existing, string newName);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
    private static extern int UnlinkUnix(string path);
}
