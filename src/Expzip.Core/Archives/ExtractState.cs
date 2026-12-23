using System.IO;
using SharpCompress.Common;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>展開の途中経過。ZIP 側と同じ結果の形にまとめる。</summary>
/// <remarks>
/// 書庫の外へ書き出そうとするエントリを弾き (Zip Slip 対策)、MotW を引き継ぐ。
/// 失敗や中断では書きかけだけを消し、同じ名前の既にあるファイルは残す (#320)。
/// 7z / tar (#19) と NSIS (#68) で共通に使う。
/// </remarks>
internal sealed class ExtractState(
    string destinationRoot,
    ExtractOverwrite overwrite,
    string? zoneIdentifier,
    string? basePath,
    IProgress<ExtractProgress>? progress)
{
    private readonly List<string> _rejected = [];
    private readonly List<RejectReason> _rejectedReasons = [];
    private readonly List<(string Name, string Reason)> _failed = [];
    private long _doneBytes;
    private readonly List<string> _skippedNames = [];
    private readonly List<ItemKind> _skippedKinds = [];
    private readonly List<(string Name, string Reason)> _notReplaced = [];
    private readonly List<ItemKind> _notReplacedKinds = [];
    private int _extracted;
    private readonly MarkWatch _marks = new();
    private readonly List<string> _createdLinks = [];
    private readonly HashSet<string> _createdLinkPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Name, string Reason)> _linkFailed = [];
    private readonly List<CollectedLink> _collected = [];

    public long TotalBytes { get; set; }

    public bool Cancelled { get; private set; }

    /// <summary>
    /// パスワードを渡した 7z か RAR の展開か (#365)。暗号化された項目が読めなければ、パスワードの間違いか壊れとして知らせ、
    /// <see cref="ExtractResult.PasswordMismatch"/> を立てる。RAR5 で確かめの値が合わなければ、パスワードが違うと知らせる。
    /// </summary>
    public bool PasswordGiven { get; init; }

    private bool _passwordMismatch;

    /// <summary>暗号化された項目が、パスワードの間違いか壊れで読めなかった (#365)。画面は覚えたパスワードを忘れる。</summary>
    public void MarkPasswordMismatch() => _passwordMismatch = true;

    /// <summary>
    /// 暗号化された項目が、パスワードの間違いか壊れで読めなかったことを記録する (#365)。
    /// 7z では 2 つを見分けられないので、1 つの理由で出す。
    /// </summary>
    /// <param name="name">失敗にする名前。</param>
    /// <param name="rar4UnsupportedPassword">
    /// RAR4 を、SharpCompress が正しく扱えないパスワード (ASCII 以外の文字を含むものか、29 文字以上のもの) で読んだか。
    /// 理由を「対応していません」にする (#365、#547)。
    /// </param>
    public void FailWrongPasswordOrDamaged(string name, bool rar4UnsupportedPassword = false)
    {
        _failed.Add((name, rar4UnsupportedPassword ? Strings.Rar4UnsupportedPassword : Strings.WrongPasswordOrDamaged));
        _passwordMismatch = true;
    }

    /// <summary>合言葉が要る書庫は、理由を自前の文言で出す (#20)。</summary>
    private static string Explain(Exception ex)
        => ex is System.Security.Cryptography.CryptographicException
            or SharpCompress.Common.CryptographicException
            ? Strings.PasswordNotSupported
            : Strings.Reason(ex);

    /// <summary>1件を書き出す。</summary>
    /// <param name="expectedCrc">
    /// 書庫に書かれた CRC。持たない形式 (tar、NSIS) では -1 (#168)。
    /// </param>
    /// <param name="sizeIsExact"><paramref name="size"/> が中身の大きさと一致するはずの形式か (#320)。</param>
    /// <param name="encrypted">
    /// 渡したパスワードで復号して読む項目か (#365)。<see cref="PasswordGiven"/> のときだけ意味を持つ。
    /// 読めなければ、パスワードの間違いか壊れとして知らせる。書き出し先の失敗 (空きが無いなど) では疑わない。
    /// </param>
    public void Write(
        string key, long size, DateTime? lastWriteTime,
        Func<Stream> openEntry, CancellationToken cancellationToken, long expectedCrc = -1, bool sizeIsExact = false,
        bool encrypted = false)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            Cancelled = true;
            return;
        }

        // 名前の形は形式ごとに違う (tar は先頭に `./` が付く)。
        // 上書きの確認と同じ決め方で展開先を決め、書庫の外へ書き出そうとするエントリを弾く (Zip Slip 対策)
        var target = ArchiveExtractor.TargetFor(destinationRoot, key, basePath);
        if (target is null)
        {
            Reject(key, RejectReason.UnsafePath);
            return;
        }

        try
        {
            var decision = overwrite.Decide(target);
            if (decision.Action is ExtractAction.Blocked or ExtractAction.Skip)
            {
                if (decision.Block is { } block)
                {
                    NotReplaceAs(key, Strings.ExtractBlocked(block), ItemKind.File);
                }
                else
                {
                    Skip(key, ItemKind.File);
                }

                Advance(size, key);
                return;
            }

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory))
            {
                overwrite.CreateFolder(directory);
            }

            var source = Open(openEntry);
            try
            {
                using var file = AtomicFile.CreateForExtraction(
                    target, decision.Action != ExtractAction.Write, zoneIdentifier,
                    decision.Action == ExtractAction.ReplaceApproved ? overwrite.IsApproved : null);
                CancellableCopy.CopyContent(
                    source, file.Stream, cancellationToken, expectedCrc, sizeIsExact ? size : -1);

                // 閉じるのに失敗したものは、壊れている。置き換える前に確かめる
                Close(source);

                if (file.Commit(lastWriteTime))
                {
                    _extracted++;
                    _marks.Committed(file, target);
                    overwrite.Created(target);
                }
                else
                {
                    Skip(key, ItemKind.File);
                }
            }
            finally
            {
                Close(source);
            }
        }
        catch (OperationCanceledException)
        {
            // 書きかけは AtomicFile が消す。同じ名前の既にあるファイルには触れていない (#320)
            Cancelled = true;
            return;
        }
        catch (WrongPasswordException ex) when (PasswordGiven && encrypted)
        {
            // RAR5 の確かめの値が合わなかった。開く前に分かるので、何も書いていない (#365)
            _failed.Add((key, Strings.Reason(ex)));
            _passwordMismatch = true;
        }
        catch (Exception ex) when (PasswordGiven && encrypted && IsReadSideFailure(ex))
        {
            // 読めなかったものは残さない (AtomicFile が消す)。パスワードの間違いと壊れは見分けられない (#365)
            FailWrongPasswordOrDamaged(key, ex is WrongPasswordOrDamagedException { Rar4UnsupportedPassword: true });
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                   or SharpCompress.Common.CryptographicException)
        {
            // パスワード付きの書庫。一覧は読めるが中身は取り出せない
            _failed.Add((key, Explain(ex)));
        }
        catch (Exception ex) when (ExtractOverwrite.IsNotReplaced(ex, target))
        {
            // 既にあるファイルを、アクセス権や使用中のために置き換えられなかった (#372)
            NotReplaceAs(key, Strings.Reason(ex), ItemKind.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException
                                   or PathTooLongException or InvalidDataException
                                   or SharpCompressException)
        {
            // 読めなかったものは残さない。中身が途中までのファイルは、
            // 見た目が正常なだけに何も残らないより悪い (#66、#167)。
            // 1件の失敗で全体を止めない。まとめて報告する
            _failed.Add((key, Strings.Reason(ex)));
        }

        Advance(size, key);
    }

    /// <summary>
    /// 中身を読む側の失敗か (#365)。開く・読む・CRC の照合で出る例外で、書き出し先の失敗 (空きが無い、アクセス権が無い) は入れない。
    /// </summary>
    /// <remarks>
    /// 読んでいる途中の壊れは <see cref="CancellableCopy.CopyContent"/> と <see cref="Open"/> が <see cref="DamagedDataException"/> にそろえる。
    /// 暗号の例外はそのまま来る。
    /// </remarks>
    private static bool IsReadSideFailure(Exception ex)
        => ex is DamagedDataException or WrongPasswordOrDamagedException or InvalidDataException
            or System.Security.Cryptography.CryptographicException or SharpCompress.Common.CryptographicException;

    /// <summary>中身を開く。開く時点で壊れに気付くものも、読むときと同じに扱う (#294)。</summary>
    private static Stream Open(Func<Stream> openEntry)
    {
        try
        {
            return openEntry();
        }
        catch (Exception ex) when (CancellableCopy.IsLibraryFailure(ex))
        {
            throw new DamagedDataException(ex);
        }
    }

    /// <summary>中身を閉じる。読み残しを読み飛ばす処理が、壊れたデータで失敗することがある (#294)。</summary>
    private static void Close(Stream source)
    {
        try
        {
            source.Dispose();
        }
        catch (Exception ex) when (CancellableCopy.IsLibraryFailure(ex))
        {
            throw new DamagedDataException(ex);
        }
    }

    /// <summary>
    /// 書庫のフォルダーの項目から、フォルダーを作る (#397)。すべてのファイルを書き出したあと、リンクを置く前に呼ぶ。
    /// </summary>
    /// <remarks>
    /// <para>
    /// リンクより前に作るので、書庫の中のリンクを通って展開先の外に作られることは無い。作るのはファイルの親と同じ
    /// <see cref="ExtractOverwrite.CreateFolder"/> で、リンクのある書庫では、今回作ったフォルダーとして覚える (#392)。
    /// </para>
    /// <para>
    /// 消す・置き換える・名前を変えることはしない。展開先に同じ名前のフォルダー (ジャンクションを含む) があれば何もせず、
    /// ファイルがあれば作らずに「上書きできなかった項目」に入れる (#320)。展開先そのものを指す項目 (tar の <c>./</c>) は何もせず、知らせない。
    /// </para>
    /// </remarks>
    /// <param name="key">書庫の中の名前。</param>
    public void CreateFolder(string key)
    {
        var target = ArchiveExtractor.TargetFor(destinationRoot, key, basePath);
        if (target is null)
        {
            if (!ArchiveExtractor.IsDestinationItself(destinationRoot, key, basePath))
            {
                Reject(key, RejectReason.UnsafePath);
            }

            return;
        }

        try
        {
            if (Directory.Exists(target))
            {
                return;
            }

            if (File.Exists(target))
            {
                NotReplaceAs(key, Strings.ExtractBlocked(ExtractBlock.FileInPlaceOfFolder), ItemKind.Folder);
                return;
            }

            if (ExtractOverwrite.Blocker(target) is { } block)
            {
                NotReplaceAs(key, Strings.ExtractBlocked(block), ItemKind.Folder);
                return;
            }

            overwrite.CreateFolder(target);
            _createdFolders++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            // 確かめたあとに同じ名前のファイルが置かれた、アクセス権が無い、パスが長すぎるなど。この項目だけを知らせて続ける
            if (File.Exists(target))
            {
                NotReplaceAs(key, Strings.ExtractBlocked(ExtractBlock.FileInPlaceOfFolder), ItemKind.Folder);
            }
            else
            {
                _failed.Add((key, Strings.Reason(ex)));
            }
        }
    }

    private int _createdFolders;

    /// <summary>書庫ごと読めなかったことを記録する。</summary>
    public void Fail(string name, string reason) => _failed.Add((name, reason));

    /// <summary>安全でないパスやリンクの下にある項目として展開を拒否したことを記録する (#440、#402)。</summary>
    public void Reject(string name, RejectReason reason = RejectReason.UnsafePath)
    {
        _rejected.Add(name);
        _rejectedReasons.Add(reason);
    }

    /// <summary>リンクを上書きできなかったことを記録する (#372、#427)。</summary>
    public void NotReplaceLink(string name, string reason) => NotReplaceAs(name, reason, ItemKind.Link);

    /// <summary>上書きできなかったことを、項目の種類と一緒に記録する (#427)。</summary>
    private void NotReplaceAs(string name, string reason, ItemKind kind)
    {
        _notReplaced.Add((name, reason));
        _notReplacedKinds.Add(kind);
    }

    /// <summary>ライブラリの中で読み進めている間に中止された (#336)。</summary>
    public void Cancel() => Cancelled = true;

    /// <summary>展開した (#336)。</summary>
    public void CountExtracted() => _extracted++;

    /// <summary>リンクを展開した (#367)。ドラッグのあとの知らせに名前を使う。</summary>
    public void LinkCreated(string name)
    {
        _extracted++;
        _createdLinks.Add(name);
        if (ArchiveExtractor.TargetFor(destinationRoot, name, basePath) is { } path)
        {
            _createdLinkPaths.Add(path);
        }
    }

    /// <summary>この展開で置いたリンクか (#367)。リンクを指すリンクを作ってよいかを決める。</summary>
    public bool IsCreatedLink(string path) => _createdLinkPaths.Contains(Path.GetFullPath(path));

    /// <summary>リンクを展開しなかった (#367)。ドラッグのあとの知らせに名前を使う。</summary>
    public void FailLink(string name, string reason)
    {
        _failed.Add((name, reason));
        _linkFailed.Add((name, reason));
    }

    /// <summary>既にあるものを置き換えずに飛ばした (#367、#435)。リンクも種類と一緒に記録する。</summary>
    public void Skip(string name, ItemKind kind = ItemKind.File)
    {
        _skippedNames.Add(name);
        _skippedKinds.Add(kind);
    }

    /// <summary>ディスクに作らずに返すリンク (#367)。</summary>
    public void Collect(CollectedLink link) => _collected.Add(link);

    /// <summary>リンクの扱いを変える指定 (#367)。画面の「展開」では <see langword="null"/>。</summary>
    public LinkOptions? Links { get; init; }

    /// <summary>展開先。</summary>
    public string Root => destinationRoot;

    /// <summary>書庫の中の名前から取り除く先頭の部分 (選んだものが展開先の最上位に来るように、#48)。</summary>
    public string? BasePath => basePath;

    /// <summary>上書きの指定。</summary>
    public ExtractOverwrite Overwrite => overwrite;

    public ExtractResult ToResult()
        => new(_extracted, _skippedNames.Count, _rejected, _failed, Cancelled, _marks.Lost, _skippedNames)
        {
            RejectedReasons = _rejectedReasons,
            CreatedFolders = _createdFolders,
            SkippedKinds = _skippedKinds,
            NotReplaced = _notReplaced,
            NotReplacedKinds = _notReplacedKinds,
            Links = _collected,
            CreatedLinks = _createdLinks,
            LinkFailures = _linkFailed,
            PasswordMismatch = _passwordMismatch,
        };

    private void Advance(long size, string key)
    {
        _doneBytes += size;
        progress?.Report(new ExtractProgress(_doneBytes, TotalBytes, key));
    }
}
