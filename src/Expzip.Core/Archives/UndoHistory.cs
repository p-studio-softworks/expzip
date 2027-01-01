using System.IO;
using System.Runtime.InteropServices;

namespace Expzip.Archives;

/// <summary>元に戻せる書き換えの種類 (#260)。画面に「元に戻す - 移動」のように出す。</summary>
internal enum UndoKind
{
    Move,
    Delete,
    Rename,
    NewFolder,
    Add,
    Password,
    Comment,
    WriteBack,
}

/// <summary>元に戻した結果 (#260)。</summary>
internal enum UndoOutcome
{
    /// <summary>戻した。</summary>
    Restored,

    /// <summary>戻せるものが無い。</summary>
    Nothing,

    /// <summary>
    /// 書き換えたあとに、ほかのソフトが書庫を書き換えていた。戻すとその書き換えが消えるので戻さない。
    /// 履歴は捨てる。
    /// </summary>
    ChangedOutside,
}

/// <summary>
/// 書庫の書き換えを、1 つ前の状態へ戻すための履歴 (#260)。Expzip を閉じるまで持つ。
/// </summary>
/// <remarks>
/// <para>
/// <b>書き換える前の書庫を丸ごと取っておき、戻すときはそれと差し替える。</b>書き換えはどれも
/// 「別のファイルに書いてから、元の書庫と差し替える」作りなので、元の書庫を消さずに取っておけば済む。
/// 中身を 1 つずつ戻す仕組みは要らず、どの操作も同じ方法で戻せる。
/// </para>
/// <para>
/// 取っておくのは<b>ハードリンク</b>で行う。同じドライブなら中身を写さないので一瞬で、場所も取らない。
/// 書き換えると書庫は新しいファイルに差し替わり、リンクのほうに元の中身が残る。
/// 別のドライブ (一時フォルダーと違うドライブにある書庫) や、リンクを作れないドライブではコピーする。
/// 大きな書庫を毎回コピーすると操作のたびに待たされるので、<see cref="CopyLimit"/> を超えるものは取っておかない
/// (その書き換えは戻せない)。
/// </para>
/// <para>
/// コメント (#258) だけは書庫をその場で書き換えるので、ハードリンクでは元の中身が残らない。
/// 書き換える末尾の部分だけを取っておく。
/// </para>
/// <para>
/// <b>パスワードの変更は戻せない</b> (#509)。取っておくと、パスワードを設定する前の平文の書庫が
/// Expzip を閉じるまで一時フォルダーの置き場に残る。パスワードの変更では書庫を取っておかず、
/// 書き換わったらその書庫の履歴をすべて捨てる。それより前の書き換えで取っておいた書庫も平文のため。
/// </para>
/// <para>
/// <b>書庫を取っておけないまま書き換えたときも、その書庫のそれより前の履歴を捨てる</b> (#565)。
/// 前の状態へは戻せないため。残すと、Expzip の書き換えを「ほかのソフトで書き換えられた」と取り違える。
/// </para>
/// </remarks>
internal sealed class UndoHistory
{
    /// <summary>1 つの書庫で戻せる回数。古いものから捨てる。</summary>
    public const int MaxSteps = 20;

    /// <summary>ハードリンクを作れないときに、コピーしてでも取っておく大きさの上限。</summary>
    public const long CopyLimit = 1L * 1024 * 1024 * 1024;

    private readonly Dictionary<string, List<Step>> _steps = new(StringComparer.OrdinalIgnoreCase);
    private int _issued;

    /// <summary>戻せない書き換えか (#509)。書庫を取っておかず、書き換わったらその書庫の履歴を捨てる。</summary>
    public static bool IsIrreversible(UndoKind kind) => kind == UndoKind.Password;

    /// <summary>
    /// 書き換える前に呼ぶ。いまの書庫を取っておく。取っておけなかったら <see langword="null"/>
    /// (その書き換えは戻せない)。<see langword="null"/> でも <see cref="Complete"/> に渡す。
    /// </summary>
    /// <param name="archivePath">書き換える書庫。</param>
    /// <param name="kind">書き換えの種類。戻せない種類 (<see cref="IsIrreversible"/>) では書庫を取っておかない。</param>
    /// <param name="storeDirectory">取っておく場所。一時フォルダーの置き場の中。</param>
    public Pending? Begin(string archivePath, UndoKind kind, string storeDirectory)
    {
        try
        {
            var before = FileStamp.Read(archivePath);

            // 戻せない書き換えでは、書き換わったかだけを見る。読めなくても、書き換えのあとで履歴を捨てられるように返す
            if (IsIrreversible(kind))
            {
                return new Pending(archivePath, kind, before, null);
            }

            if (before == default)
            {
                return null;
            }

            Snapshot? snapshot = kind == UndoKind.Comment
                ? TailSnapshot.Take(archivePath)
                : FileSnapshot.Take(archivePath, NextStorePath(storeDirectory, archivePath));

            return snapshot is null ? null : new Pending(archivePath, kind, before, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 書き換えが済んだら呼ぶ。書庫が変わっていれば履歴に積む。変わっていなければ (取りやめや失敗) 捨てる。
    /// </summary>
    /// <param name="archivePath">書き換えた書庫。<see cref="Begin"/> に渡したのと同じパス。</param>
    /// <param name="pending">
    /// <see cref="Begin"/> が返したもの。<see langword="null"/> (取っておけなかった) なら、
    /// 書庫が変わっていたときに、その書庫のそれより前の履歴を捨てる (#565)。
    /// </param>
    public void Complete(string archivePath, Pending? pending)
    {
        if (pending is null)
        {
            DiscardIfRewritten(archivePath);
            return;
        }

        var after = FileStamp.Read(pending.ArchivePath);

        // 戻せない書き換え (#509)。書き換わっていたら、それより前の書き換えで取っておいた書庫も消す。
        // 書き換わったか分からない (読めない) ときも消す。残すと平文の書庫が残るかもしれない
        if (pending.Snapshot is null)
        {
            if (after == default || after != pending.Before)
            {
                Clear(pending.ArchivePath);
            }

            return;
        }

        if (after == default || after == pending.Before)
        {
            pending.Snapshot.Discard();
            return;
        }

        if (!_steps.TryGetValue(pending.ArchivePath, out var steps))
        {
            steps = [];
            _steps[pending.ArchivePath] = steps;
        }

        steps.Add(new Step(pending.Kind, pending.Snapshot, after));

        while (steps.Count > MaxSteps)
        {
            steps[0].Snapshot.Discard();
            steps.RemoveAt(0);
        }
    }

    /// <summary>
    /// 書庫を取っておけないまま書き換えたあとに、その書庫の履歴を捨てる (#565)。
    /// 捨てるのは、いまの書庫がいちばん新しい書き換えのあとの状態と違い、<see cref="Undo"/> が戻さない履歴だけ。
    /// 書庫が変わっていないか、読めなければ残す。
    /// </summary>
    private void DiscardIfRewritten(string archivePath)
    {
        if (!_steps.TryGetValue(archivePath, out var steps) || steps.Count == 0)
        {
            return;
        }

        var current = FileStamp.Read(archivePath);
        if (current != default && current != steps[^1].After)
        {
            Clear(archivePath);
        }
    }

    /// <summary>次に戻す書き換えの種類。戻せるものが無ければ <see langword="null"/>。</summary>
    public UndoKind? Peek(string archivePath)
        => _steps.TryGetValue(archivePath, out var steps) && steps.Count > 0 ? steps[^1].Kind : null;

    /// <summary>いちばん新しい書き換えを戻す。</summary>
    /// <exception cref="IOException">差し替えられなかった場合。履歴はそのまま残る。</exception>
    public UndoOutcome Undo(string archivePath, out UndoKind kind)
    {
        kind = default;
        if (!_steps.TryGetValue(archivePath, out var steps) || steps.Count == 0)
        {
            return UndoOutcome.Nothing;
        }

        var step = steps[^1];
        kind = step.Kind;

        // 書き換えたあとに、ほかのソフトが書き換えていた。戻すとその書き換えが消える
        if (FileStamp.Read(archivePath) != step.After)
        {
            Clear(archivePath);
            return UndoOutcome.ChangedOutside;
        }

        step.Snapshot.Restore(archivePath);
        steps.RemoveAt(steps.Count - 1);
        return UndoOutcome.Restored;
    }

    /// <summary>その書庫の履歴を捨てる。</summary>
    public void Clear(string archivePath)
    {
        if (!_steps.Remove(archivePath, out var steps))
        {
            return;
        }

        foreach (var step in steps)
        {
            step.Snapshot.Discard();
        }
    }

    private string NextStorePath(string directory, string archivePath)
    {
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{++_issued:000}-{Path.GetFileName(archivePath)}");
    }

    /// <summary>書き換える前の状態。<see cref="Begin"/> が返し、<see cref="Complete"/> に渡す。</summary>
    internal sealed class Pending(string archivePath, UndoKind kind, FileStamp before, Snapshot? snapshot)
    {
        public string ArchivePath { get; } = archivePath;

        public UndoKind Kind { get; } = kind;

        public FileStamp Before { get; } = before;

        /// <summary>取っておいた書庫。戻せない書き換え (#509) では <see langword="null"/>。</summary>
        public Snapshot? Snapshot { get; } = snapshot;
    }

    private sealed record Step(UndoKind Kind, Snapshot Snapshot, FileStamp After);

    /// <summary>取っておいた状態。</summary>
    internal abstract class Snapshot
    {
        /// <summary>書庫をこの状態に戻す。</summary>
        public abstract void Restore(string archivePath);

        /// <summary>要らなくなったので消す。</summary>
        public abstract void Discard();
    }

    /// <summary>書庫を丸ごと取っておいたもの。ハードリンクかコピー。</summary>
    private sealed class FileSnapshot(string path) : Snapshot
    {
        public static FileSnapshot? Take(string archivePath, string storePath)
        {
            if (HardLink.TryCreate(storePath, archivePath))
            {
                return new FileSnapshot(storePath);
            }

            if (new FileInfo(archivePath).Length > CopyLimit)
            {
                return null;
            }

            // 同じ名前に書庫のハードリンクが残っていると、上書きのコピーは書庫の中身を書き換える。
            // 名前は重ならない作りだが、重なったら取っておかない (その書き換えは戻せない)
            File.Copy(archivePath, storePath, overwrite: false);
            return new FileSnapshot(storePath);
        }

        public override void Restore(string archivePath)
        {
            VirusBlockedException.Guard(archivePath, () => Replace(archivePath));

            // 置き換えが済んでから消す。失敗したときに消すと、もう一度戻せなくなる
            Discard();
        }

        private bool Replace(string archivePath)
        {
            // 書庫の隣に作業用の名前で用意してから置き換える。取っておいた書庫から直接名前を変えると、
            // 別のドライブではコピーになり、途中で止まると書庫が壊れる (#320)。
            // 同じドライブかはパスの先頭では分からない (ジャンクション、マウントしたフォルダー、ほかの OS ではどのパスも先頭が / になる)。
            // ハードリンクは同じドライブでしか作れないので、作れれば名前の変更で済み、作れなければ写す (#352)。
            // MotW は Replace が今の書庫から引き継ぐ (#211)
            var work = AtomicFile.TemporaryPathFor(archivePath);
            try
            {
                if (!HardLink.TryCreate(work, path))
                {
                    File.Copy(path, work);
                }

                AtomicFile.Replace(work, archivePath);
                return true;
            }
            finally
            {
                // 置き換えたあとは作業用の名前は無い。失敗したときは作業用の名前だけを消し、取っておいた書庫は残す
                ZipArchiveWriter.TryDelete(work);
            }
        }

        public override void Discard()
        {
            // 書庫と同じ実体のハードリンクのことがあるので、読み取り専用の属性を変えずに消す (#356)。
            // 消せなくても、一時フォルダーの置き場ごと閉じるときに消える
            TempWorkspace.TryDeleteFile(path);
        }
    }

    /// <summary>
    /// 書庫のコメントだけを取っておいたもの。コメントの書き換え (#258) 用。
    /// </summary>
    /// <remarks>
    /// 戻すのは書き換えと同じ順序で行う。途中で電源が切れても書庫を読める (#320)。
    /// <para>
    /// その場で書き戻すと更新日時が戻した時刻になり、1 つ前の書き換えのあとの状態と合わなくなる。
    /// そのままだと、続けて戻すときに「ほかのソフトで書き換えられた」と取り違えるので、
    /// 書き換える前の更新日時も取っておき、書き戻したあとに付け直す (#261)。
    /// </para>
    /// </remarks>
    private sealed class TailSnapshot(byte[] comment, DateTime lastWriteUtc) : Snapshot
    {
        public static TailSnapshot? Take(string archivePath)
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(archivePath);
            return ZipComment.ReadBytes(archivePath) is { } comment ? new TailSnapshot(comment, lastWriteUtc) : null;
        }

        public override void Restore(string archivePath)
        {
            ZipComment.WriteBytes(archivePath, comment);

            // 閉じたあとに付ける。開いている間に付けても、閉じるときに書き込んだ時刻で上書きされることがある
            File.SetLastWriteTimeUtc(archivePath, lastWriteUtc);
        }

        public override void Discard()
        {
        }
    }

    /// <summary>ハードリンクを作る。作れないドライブや別のドライブでは失敗する。</summary>
    internal static class HardLink
    {
        public static bool TryCreate(string link, string target)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    return CreateHardLinkW(link, target, IntPtr.Zero);
                }

                return LinkUnix(target, link) == 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int LinkUnix(string existing, string link);
    }
}
