using System.IO;
using System.IO.Compression;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>展開の進捗。</summary>
/// <param name="DoneBytes">展開済みのバイト数。</param>
/// <param name="TotalBytes">展開する合計バイト数。</param>
/// <param name="CurrentName">いま処理しているファイル名。</param>
internal readonly record struct ExtractProgress(long DoneBytes, long TotalBytes, string CurrentName)
{
    /// <summary>0〜100 の進捗率。</summary>
    public double Percent => TotalBytes <= 0 ? 100 : (double)DoneBytes / TotalBytes * 100.0;
}

/// <summary>展開の結果。</summary>
/// <param name="Extracted">展開したファイル数。</param>
/// <param name="Skipped">既存ファイルを上書きせず飛ばした数。</param>
/// <param name="Rejected">安全でないパスとして拒否したエントリ名。</param>
/// <param name="Failed">書き出しに失敗したエントリ名とその理由。</param>
/// <param name="Cancelled">利用者の操作で中断した場合は true。</param>
/// <param name="MarkLost">区分 3 以上の MotW を保存できなかったファイルがある (#321)。</param>
/// <param name="SkippedNames">既にあるものを置き換えずに飛ばした項目の名前 (#353)。書庫の順。</param>
internal sealed record ExtractResult(
    int Extracted,
    int Skipped,
    IReadOnlyList<string> Rejected,
    IReadOnlyList<(string Name, string Reason)> Failed,
    bool Cancelled,
    bool MarkLost = false,
    IReadOnlyList<string>? SkippedNames = null)
{
    /// <summary>
    /// <see cref="Rejected"/> の各項目を拒否した理由 (#402)。同じ数・同じ順。
    /// 足りない分は <see cref="RejectReason.UnsafePath"/>。
    /// </summary>
    public IReadOnlyList<RejectReason> RejectedReasons { get; init; } = [];

    /// <summary>拒否した項目の名前と理由 (#402)。<see cref="Rejected"/> と同じ順。</summary>
    public IReadOnlyList<(string Name, RejectReason Reason)> RejectedItems()
        => Rejected.Select((n, i) => (n, i < RejectedReasons.Count ? RejectedReasons[i] : RejectReason.UnsafePath)).ToList();

    /// <summary>既にあるものを置き換えずに飛ばした項目の名前。</summary>
    public IReadOnlyList<string> SkippedNames { get; init; } = SkippedNames ?? [];

    /// <summary>
    /// <see cref="SkippedNames"/> の項目の種類 (#435、#494)。同じ数・同じ順。
    /// 足りない分はファイル。
    /// </summary>
    public IReadOnlyList<ItemKind> SkippedKinds { get; init; } = [];

    /// <summary>飛ばした項目の名前と種類。<see cref="SkippedNames"/> と同じ順。</summary>
    public IReadOnlyList<(string Name, ItemKind Kind)> SkippedItems()
        => SkippedNames.Select((n, i) => (n, i < SkippedKinds.Count ? SkippedKinds[i] : ItemKind.File)).ToList();

    /// <summary>
    /// 置き換えられなかった項目と理由 (#372)。同じ名前のフォルダーがある、アクセス権で書き込みが禁じられている、使用中など。書庫の順。
    /// </summary>
    public IReadOnlyList<(string Name, string Reason)> NotReplaced { get; init; } = [];

    /// <summary>
    /// <see cref="NotReplaced"/> の項目の種類 (#427)。同じ数・同じ順。記録した時点で決める (名前では、同じ名前のファイルとフォルダーを見分けられないため)。
    /// 足りない分はファイル (ファイルを書く所は種類を記録しない)。
    /// </summary>
    public IReadOnlyList<ItemKind> NotReplacedKinds { get; init; } = [];

    /// <summary>上書きできなかった項目の名前と種類 (#427)。<see cref="NotReplaced"/> と同じ順。</summary>
    public IReadOnlyList<(string Name, ItemKind Kind)> NotReplacedItems()
        => NotReplaced.Select((n, i) => (n.Name, i < NotReplacedKinds.Count ? NotReplacedKinds[i] : ItemKind.File)).ToList();

    /// <summary>
    /// 失敗した項目から、取り出さなかったリンク (<see cref="LinkFailures"/>) を除いたもの (#427)。<see cref="Failed"/> と同じ順。
    /// 同じ名前と理由の組は、<see cref="LinkFailures"/> にある数だけ除く (まとめて除くと、同じ名前と理由で失敗したふつうのファイルまで消える)。
    /// </summary>
    public IReadOnlyList<(string Name, string Reason)> FailedExceptLinks()
    {
        var links = new Dictionary<(string, string), int>();
        foreach (var link in LinkFailures)
        {
            links[link] = links.GetValueOrDefault(link) + 1;
        }

        var rest = new List<(string Name, string Reason)>();
        foreach (var failure in Failed)
        {
            if (links.TryGetValue(failure, out var count) && count > 0)
            {
                links[failure] = count - 1;
                continue;
            }

            rest.Add(failure);
        }

        return rest;
    }

    /// <summary>ディスクに作らずに返したリンク (#367、<see cref="LinkOptions.Collect"/>)。書庫の順。</summary>
    public IReadOnlyList<CollectedLink> Links { get; init; } = [];

    /// <summary>リンクのまま展開したリンクの名前 (#367)。書庫の順。</summary>
    public IReadOnlyList<string> CreatedLinks { get; init; } = [];

    /// <summary>展開しなかったリンクと理由 (#367)。<see cref="Failed"/> にも入っている。書庫の順。</summary>
    public IReadOnlyList<(string Name, string Reason)> LinkFailures { get; init; } = [];

    /// <summary>
    /// 書庫のフォルダーの項目から作ったフォルダーの数 (#397)。展開先に前からあったものは数えない。<see cref="Extracted"/> には入らない。
    /// </summary>
    public int CreatedFolders { get; init; }

    /// <summary>
    /// パスワードを渡した展開で、暗号化された項目が失敗した (#438)。理由は問わない。パスワードが違う項目のほか、
    /// 打ち間違えたパスワードが確かめを偶然通って中身が壊れた項目も、ここに入る。画面は覚えたパスワードを忘れ、次の操作で尋ね直す。
    /// </summary>
    public bool PasswordMismatch { get; init; }

    /// <summary>ファイルを書いたあとに作ったフォルダーと、展開したリンクの結果を足す (#367、#397)。後ろに並ぶ。</summary>
    public ExtractResult With(ExtractResult links)
        => new(Extracted + links.Extracted, Skipped + links.Skipped, [.. Rejected, .. links.Rejected],
            [.. Failed, .. links.Failed], Cancelled || links.Cancelled, MarkLost || links.MarkLost,
            [.. SkippedNames, .. links.SkippedNames])
        {
            RejectedReasons = [.. RejectedItems().Select(static r => r.Reason), .. links.RejectedItems().Select(static r => r.Reason)],
            CreatedFolders = CreatedFolders + links.CreatedFolders,
            PasswordMismatch = PasswordMismatch || links.PasswordMismatch,
            SkippedKinds = [.. SkippedItems().Select(static n => n.Kind), .. links.SkippedItems().Select(static n => n.Kind)],
            NotReplaced = [.. NotReplaced, .. links.NotReplaced],
            NotReplacedKinds = [.. NotReplacedItems().Select(static n => n.Kind), .. links.NotReplacedItems().Select(static n => n.Kind)],
            Links = [.. Links, .. links.Links],
            CreatedLinks = [.. CreatedLinks, .. links.CreatedLinks],
            LinkFailures = [.. LinkFailures, .. links.LinkFailures],
        };
}

/// <summary>書庫の項目の種類 (#427)。上書きできなかった項目を知らせるときに添える。</summary>
public enum ItemKind
{
    File,
    Folder,
    Link,
}

/// <summary>展開を拒否した理由 (#402)。</summary>
public enum RejectReason
{
    /// <summary>展開先の外に書き込もうとするパス。</summary>
    UnsafePath,

    /// <summary>書庫の中のリンクの下にある項目。</summary>
    UnderLink,
}

/// <summary>展開先の中に前からあって、展開先の外へつながるリンク (#529)。展開の前の確認に挙げる。</summary>
/// <param name="Link">リンクのフルパス。</param>
/// <param name="Target">つながる先。確かめられなければ <see langword="null"/>。</param>
internal sealed record LeavingLink(string Link, string? Target);

/// <summary>展開先に同じ名前のものがある項目 (#353、#372)。上書きの確認に挙げる。</summary>
/// <param name="Name">書庫の中の名前。</param>
/// <param name="Target">展開先にある同じ名前のもののフルパス。途中のフォルダーの名前にあるファイルなら、そのファイル。</param>
/// <param name="Block">置き換えられない理由。置き換えられるなら <see langword="null"/>。</param>
/// <param name="Attributes">展開先にあるものの属性。</param>
internal sealed record ExtractConflict(string Name, string Target, ExtractBlock? Block, FileAttributes Attributes)
{
    /// <summary>読み取り専用・隠し・システムのファイルか。確認で先に、属性を添えて挙げる。</summary>
    public bool IsProtected
        => Block is null && (Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0;
}

/// <summary>書庫から実ファイルへ展開する。</summary>
internal static class ArchiveExtractor
{
    /// <summary>
    /// 指定したエントリを展開する。
    /// </summary>
    /// <param name="archivePath">書庫ファイルのパス。</param>
    /// <param name="names">
    /// 名前の読み方 (#335)。一覧と同じ名前で項目を選び、同じ名前で書き出すため、一覧を読んだもの
    /// (<see cref="ArchiveContents.Names"/>) を渡す。名前の読み方を選び直す対象でない形式では使わない。
    /// </param>
    /// <param name="selection">
    /// 展開する項目。ファイルとフォルダーの項目を分けて渡す (#401)。
    /// <see langword="null"/> を渡すと書庫全体を展開する。フォルダーの項目を持たない形式では、ファイルの名前だけを見る。
    /// </param>
    /// <param name="destinationDirectory">展開先フォルダ。</param>
    /// <param name="overwrite">既存のファイルを上書きするかどうか。</param>
    /// <param name="progress">進捗の通知先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="zoneIdentifier">
    /// 書き出したファイルに引き継ぐ MotW (#12)。<see langword="null"/> なら何もしない。
    /// </param>
    /// <param name="basePath">
    /// 書き出し先を決める際に、書庫内パスの先頭から取り除くフォルダ (#48)。
    /// 例えば <c>資料/画像</c> を選んで展開する場合に <c>資料</c> を渡すと、
    /// 展開先には <c>画像\…</c> が並ぶ。<see langword="null"/> なら書庫のルートからの
    /// 階層をそのまま作る。
    /// </param>
    /// <param name="format">書庫の形式 (#19)。中身が ZIP でないものは SharpCompress 側へ回す。</param>
    /// <param name="password">パスワード付きの ZIP (#20)、7z、RAR (#365) のパスワード。要らない書庫では <see langword="null"/>。</param>
    /// <param name="links">
    /// リンクの扱いを変える指定 (#367)。ドラッグと、選んだ項目から新しい書庫を作るときに渡す。画面の「展開」では <see langword="null"/>。
    /// </param>
    public static ExtractResult Extract(
        string archivePath,
        ArchiveFormat format,
        NameReading names,
        EntrySelection? selection,
        string destinationDirectory,
        ExtractOverwrite overwrite,
        IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken,
        string? zoneIdentifier = null,
        string? basePath = null,
        string? password = null,
        LinkOptions? links = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ExtractResult(0, 0, [], [], Cancelled: true);
        }

        var sourceNames = selection?.Files;
        return format == ArchiveFormat.Nsis
            ? NsisExtractor.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : format == ArchiveFormat.Pe
            ? PeReader.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : format is ArchiveFormat.Cab or ArchiveFormat.CabExe
            ? CabReader.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath, format)
            : format == ArchiveFormat.Msi
            ? MsiReader.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : format == ArchiveFormat.Burn
            ? BurnReader.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : format == ArchiveFormat.MsiExe
            ? MsiExeReader.Extract(archivePath, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : format == ArchiveFormat.Rar
            ? RarExtractor.Extract(archivePath, names, selection, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath, links, password)
            : ArchiveFormats.IsCompressedFile(format)
            ? CompressedFile.Extract(archivePath, format, sourceNames, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath)
            : !ArchiveFormats.IsZipBased(format)
            ? SharpArchiveExtractor.Extract(archivePath, format, names, selection, destinationDirectory,
                overwrite, progress, cancellationToken, zoneIdentifier, basePath, links, password)
            : password is null
                ? ExtractZip(archivePath, format, names, selection, destinationDirectory, overwrite,
                    progress, cancellationToken, zoneIdentifier, basePath, links)
                : ZipEncryption.Extract(archivePath, names, password, selection, destinationDirectory,
                    overwrite, progress, cancellationToken, zoneIdentifier, basePath, links);
    }

    private static ExtractResult ExtractZip(
        string archivePath,
        ArchiveFormat format,
        NameReading names,
        EntrySelection? selection,
        string destinationDirectory,
        ExtractOverwrite overwrite,
        IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken,
        string? zoneIdentifier,
        string? basePath,
        LinkOptions? links)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ExtractResult(0, 0, [], [], Cancelled: true);
        }

        // 展開先の正規化。これを基準に、書庫外へ書き出そうとするエントリを弾く
        var destinationRoot = Path.GetFullPath(destinationDirectory);

        // 自己解凍書庫は先頭にプログラムが付いている。その分を隠して渡す (#32)
        using var stream = ZipPrefix.Open(archivePath);
        using var zip = new ZipArchive(
            stream, ZipArchiveMode.Read, leaveOpen: false, names.Encoding);

        // 名前は一覧に出したものと同じ形で扱う。MSIX では元の名前に戻す (#182)。
        // 並列で取り出すときは書庫を開き直すので、エントリは番号で指す
        var all = zip.Entries
            .Select((e, i) => (Index: i, Entry: e, Name: ArchiveFormats.EntryName(format, e.FullName)))
            .ToList();
        var targets = all
            .Where(t => !ZipEntryKind.IsFolder(t.Name))
            .Where(t => EntrySelection.WantsFile(selection, t.Name))
            .ToList();

        // 中身の無いフォルダーも作る (#397)。ファイルを全部書き出したあと、リンクの前に作る
        var folderEntries = all
            .Where(t => ZipEntryKind.IsFolder(t.Name) && EntrySelection.WantsFolder(selection, t.Name))
            .ToList();
        var nonFolders = EmptyFolders.NonFolderNames(all.Select(static t => (t.Name, ZipEntryKind.IsFolder(t.Name))));

        // リンクは、ファイルを全部書き出したあとに展開する (#367)。見分けは外部属性だけで行う (一覧と同じ)
        // フォルダーの項目は、リンクの属性が付いていてもリンクとしては扱わない (一覧と同じ)。
        // 同じ名前の項目のどれを展開するかも、フォルダーの項目は数えない。同じ名前のリンクが前にあっても、リンクを展開する (#397)
        var kinds = all.Select(static t => ZipEntryKind.IsFolder(t.Name)
            ? (string.Empty, false)
            : (t.Name, ZipLinks.IsLink(t.Entry.ExternalAttributes))).ToList();
        var laterLink = LaterLinks(kinds);
        var superseded = Superseded(kinds);

        var tally = new ExtractTally(
            targets.Where(static t => !ZipLinks.IsLink(t.Entry.ExternalAttributes)).Sum(static t => t.Entry.Length), progress);

        // 書庫全体のリンク (フォルダー印付きリンクと通常リンクの両方) を集め、配下の項目を拒否する (#402)
        var linkAncestors = LinkAncestors.FromNames(
            all.Where(static t => ZipLinks.IsLink(t.Entry.ExternalAttributes)).Select(static t => t.Name));

        // 書き出し先を先に決める。書庫の外へ出るものとリンク配下の項目はここで弾く (#440、#402)
        var work = new List<(int Index, string Name, long Length, string Target)>();
        var linkEntries = new List<(int Index, ZipArchiveEntry Entry, string Name)>();

        foreach (var (index, entry, name) in targets)
        {
            var target = TargetFor(destinationRoot, name, basePath);
            if (target is null)
            {
                tally.Reject(index, name, RejectReason.UnsafePath);
                continue;
            }

            if (linkAncestors.IsUnderLink(name))
            {
                tally.Reject(index, name, RejectReason.UnderLink);
                continue;
            }

            if (ZipLinks.IsLink(entry.ExternalAttributes))
            {
                linkEntries.Add((index, entry, name));
                continue;
            }

            // 同じ名前のリンクが後ろにあれば、そちらが残る。先に書くと、リンクを置けなかったときに前のファイルが残る
            if (laterLink.Contains(index))
            {
                continue;
            }

            work.Add((index, name, entry.Length, target));
        }

        // リンクの指す先が、今回展開したファイルかを確かめられるように、書いたファイルを覚える (#367)
        if (linkEntries.Count > 0)
        {
            overwrite.RecordCreated = true;
        }

        var lanes = CountLanes(archivePath, destinationRoot, work.Select(static w => w.Target).ToList());
        var cursor = -1;

        // 1 本の作業分。空いているエントリを順に取っていく
        void Run(ZipArchive own, CancellationToken token)
        {
            // 標準の実装が復号できない方式のエントリ用 (#66)。要るまで開かない
            using var fallback = new ZipMethodFallback(archivePath, names);

            int i;
            while ((i = Interlocked.Increment(ref cursor)) < work.Count)
            {
                if (token.IsCancellationRequested)
                {
                    tally.Cancel();
                    return;
                }

                var (index, name, length, target) = work[i];
                ExtractOne(own.Entries[index], index, i, name, target, fallback, overwrite, zoneIdentifier,
                    tally, token);
                tally.Advance(length, name);

                if (tally.Cancelled)
                {
                    return;
                }
            }
        }

        ExtractResult Finish()
        {
            var result = tally.ToResult();
            if (result.Cancelled)
            {
                return result;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return result with { Cancelled = true };
            }

            var state = new ExtractState(destinationRoot, overwrite, zoneIdentifier, basePath, null) { Links = links };
            foreach (var (_, entry, name) in folderEntries)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return result.With(state.ToResult());
                }

                // 展開先の外を指すフォルダー・フォルダー印リンクは IsShadowed より先に拒否する (#440)
                if (TargetFor(destinationRoot, name, basePath) is null)
                {
                    if (!IsDestinationItself(destinationRoot, name, basePath))
                    {
                        state.Reject(name, RejectReason.UnsafePath);
                    }

                    continue;
                }

                // リンクの下にあるフォルダー項目も IsShadowed より先に拒否する (#402)
                if (linkAncestors.IsUnderLink(name))
                {
                    state.Reject(name, RejectReason.UnderLink);
                    continue;
                }

                if (EmptyFolders.IsShadowed(name, nonFolders))
                {
                    // 同じ名前のファイルやリンクを展開する
                }
                else if (ZipLinks.IsLink(entry.ExternalAttributes))
                {
                    // フォルダーの印の付いたリンク。空のフォルダーにはせず、展開しなかったことを知らせる (#397)
                    state.FailLink(name, Strings.LinkKindNotExtracted);
                }
                else
                {
                    state.CreateFolder(name);
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return result.With(state.ToResult());
            }

            if (linkEntries.Count == 0)
            {
                return result.With(state.ToResult());
            }

            var requests = new List<LinkRequest>();
            using var fallback = new ZipMethodFallback(archivePath, names);
            foreach (var (index, entry, name) in linkEntries)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                // 後ろに同じ名前の項目があるリンクは置かない。読まずに済ませる
                if (TargetFor(destinationRoot, name, basePath) is null || superseded.Contains(index))
                {
                    continue;
                }

                if (ArchiveLinks.ReadTarget(
                        () => fallback.Open(entry.FullName, entry.Open, index), entry.Length, entry.IsEncrypted ? -1 : entry.Crc32,
                        cancellationToken, out var reason) is { } target)
                {
                    requests.Add(new LinkRequest(name, RarLinkKind.UnixSymbolicLink, target, null, index));
                }
                else if (!cancellationToken.IsCancellationRequested)
                {
                    state.FailLink(name, reason);
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                LinkExtractor.Extract(
                    requests, all.Select(static t => new LinkScopeEntry(t.Name, ZipEntryKind.IsFolder(t.Name))).ToList(),
                    state, zoneIdentifier, cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
            }

            return result.With(state.ToResult());
        }

        if (lanes == 1)
        {
            Run(zip, cancellationToken);
            return Finish();
        }

        // どれか 1 本が思わぬ失敗で止まったら、ほかも止める。書きかけはそれぞれが片付ける
        using var halt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var lanesRunning = Enumerable.Range(0, lanes).Select(lane => Task.Run(() =>
        {
            try
            {
                if (lane == 0)
                {
                    Run(zip, halt.Token);
                    return;
                }

                // 書庫は作業ごとに開く。ひとつの書庫を複数から同時に読むことはできない
                using var ownStream = ZipPrefix.Open(archivePath);
                using var own = new ZipArchive(
                    ownStream, ZipArchiveMode.Read, leaveOpen: false, names.Encoding);
                Run(own, halt.Token);
            }
            catch
            {
                halt.Cancel();
                throw;
            }
        })).ToArray();

        // すべて終わるのを待ってから、最初の失敗をそのまま投げる。リンクは全部の書き出しが終わってから置く
        Task.WhenAll(lanesRunning).GetAwaiter().GetResult();
        return Finish();
    }

    /// <summary>
    /// 後ろに同じ名前のリンクがある項目の番号 (#367)。同じ名前の項目は、書庫でいちばん後ろのものだけを展開する。
    /// </summary>
    /// <param name="entries">書庫のすべての項目の名前と、リンクか。書庫の順。</param>
    internal static HashSet<int> LaterLinks(IReadOnlyList<(string Name, bool IsLink)> entries)
        => Later(entries, onlyLinks: true);

    /// <summary>後ろに同じ名前の項目 (ファイルでもリンクでも) がある項目の番号 (#367)。</summary>
    internal static HashSet<int> Superseded(IReadOnlyList<(string Name, bool IsLink)> entries)
        => Later(entries, onlyLinks: false);

    private static HashSet<int> Later(IReadOnlyList<(string Name, bool IsLink)> entries, bool onlyLinks)
    {
        var result = new HashSet<int>();
        var lastLink = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (ArchiveLinks.Canonical(entries[i].Name)?.Normalize(System.Text.NormalizationForm.FormC) is not { } key)
            {
                continue;
            }

            if (onlyLinks ? !entries[i].IsLink && lastLink.Contains(key) : !lastLink.Add(key))
            {
                result.Add(i);
            }
            else if (onlyLinks && entries[i].IsLink)
            {
                lastLink.Add(key);
            }
        }

        return result;
    }

    /// <summary>
    /// 何本並べて展開するかを決める (#195)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// SSD なら、コアの数だけ並べると 4 倍ほど速くなる。HDD では書き込みの場所があちこちに
    /// 飛び、逆に 2 倍ほど遅くなるので 1 本にする。書庫の側が HDD でも、読む場所が飛ぶのは同じ。
    /// HDD かどうか分からないときも 1 本にする。遅くしないことを優先する。
    /// </para>
    /// <para>
    /// 同じ場所へ書き出すエントリが 2 つ以上あるときも 1 本にする (大文字と小文字だけが
    /// 違う名前など)。並べると同じファイルを同時に書こうとして、どちらかが失敗する。
    /// 1 本なら、これまでどおり後のものが上書きするか、飛ばされる。
    /// </para>
    /// <para>
    /// 名前に <c>~</c> と数字が続く部分があるときも 1 本にする (#349)。8.3 形式の短い名前
    /// (<c>LONGFI~1.TXT</c>) は、長い名前と同じファイルを指すが、名前の比べ方では別のものに見える。
    /// 並べると、1 つ目を書いている最中に 2 つ目が来て「アクセスが拒否されました」と失敗する。
    /// Windows が付ける短い名前には必ず <c>~</c> と数字が入る。展開先そのもののパスは見ない (一時フォルダーなどに入っていることがある)。
    /// </para>
    /// <para>
    /// 展開先に前からあるジャンクションなどを通る項目があるときも 1 本にする (#349)。ジャンクションを通る名前と、
    /// その先のフォルダーを通る名前は、同じファイルを指すのに別のものに見える。
    /// </para>
    /// <para>
    /// あるファイルの書き出す先が、別のファイルを入れるフォルダーと同じ場所のときも 1 本にする (#427。<c>a</c> と <c>a/x.txt</c>)。
    /// 並べると、ファイルを書くのとフォルダーを作るのが取り合って「失敗した」になる。1 本なら、後のものが
    /// 「上書きできなかった項目」になり、どの形式でも同じに扱える。
    /// </para>
    /// </remarks>
    internal static int CountLanes(string archivePath, string destinationRoot, IReadOnlyList<string> targets)
    {
        if (targets.Count < 2 || Environment.ProcessorCount < 2)
        {
            return 1;
        }

        if (HasParallelCollision(destinationRoot, targets))
        {
            return 1;
        }

        if (targets.Any(t => MayBeShortName(Path.GetRelativePath(destinationRoot, t))))
        {
            return 1;
        }

        if (FileInPlaceOfFolder(destinationRoot, targets))
        {
            return 1;
        }

        if (PassesThroughLink(destinationRoot, targets))
        {
            return 1;
        }

        if (SeekPenalty.Of(destinationRoot) != false || SeekPenalty.Of(archivePath) != false)
        {
            return 1;
        }

        return Math.Min(Environment.ProcessorCount, targets.Count);
    }

    /// <summary>8.3 形式の短い名前かもしれない部分 (<c>~</c> と数字) を含むか (#349)。フォルダーの名前も見る。</summary>
    internal static bool MayBeShortName(string relativePath)
    {
        for (var i = 0; i + 1 < relativePath.Length; i++)
        {
            if (relativePath[i] == '~' && char.IsAsciiDigit(relativePath[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 並列展開で同じ場所へ書き出すおそれがある項目を比べるための正規化キー (#436)。
    /// 途中のフォルダー名を含む各要素の末尾のピリオド・空白を落とし、Unicode を合成形 (FormC) に揃える。
    /// 展開先そのもの・外を指すパス・正規化で空になる要素を含む場合は <see langword="null"/> を返す。
    /// </summary>
    internal static string? ParallelCollisionKey(string destinationRoot, string path)
    {
        var root = Path.GetFullPath(destinationRoot);
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        if (relative.Length == 0 || relative == "." || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            return null;
        }

        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        for (var i = 0; i < parts.Length; i++)
        {
            var trimmed = parts[i].TrimEnd('.', ' ').Normalize(System.Text.NormalizationForm.FormC);
            if (trimmed.Length == 0)
            {
                return null;
            }

            parts[i] = trimmed;
        }

        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    /// <summary>
    /// 並列展開で同じ書き出し先を取り合う組があるか (#436)。
    /// 途中フォルダーの末尾ピリオド・空白、Unicode の合成/分解形 (FormC/FormD)、および
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> と <see cref="StringComparer.InvariantCultureIgnoreCase"/> の
    /// 解釈差を安全側 (1 本) へ倒す。キーを作れない境界パスがある場合も 1 本にする。
    /// </summary>
    internal static bool HasParallelCollision(string destinationRoot, IReadOnlyList<string> targets)
    {
        var ordinal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invariant = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);
        foreach (var target in targets)
        {
            if (ParallelCollisionKey(destinationRoot, target) is not { } key)
            {
                return true;
            }

            if (!ordinal.Add(key) || !invariant.Add(key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// あるファイルの書き出す先が、別のファイルの書き出す先の途中のフォルダーと同じか (#427、#436)。大文字と小文字は区別しない。
    /// ディスクは見ない。すべての途中のフォルダーを集めてから比べる (ファイルがフォルダーの中身より前に来ることがある)。
    /// </summary>
    /// <remarks>
    /// Windows は途中のフォルダーの名前の末尾のピリオドと空白も落とす (<c>a /x.txt</c> は <c>a\x.txt</c> に書かれる)。
    /// <see cref="Path.GetFullPath(string)"/> が落とすのは最後の名前だけなので、比べるときは名前ごとに落とす。
    /// </remarks>
    internal static bool FileInPlaceOfFolder(string destinationRoot, IReadOnlyList<string> targets)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        var ordinalFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invariantFolders = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);

        foreach (var target in targets)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(target));
            while (folder is not null
                   && !string.Equals(Path.TrimEndingDirectorySeparator(folder), root, StringComparison.OrdinalIgnoreCase)
                   && ParallelCollisionKey(destinationRoot, folder) is { } key)
            {
                var added = ordinalFolders.Add(key);
                invariantFolders.Add(key);
                if (!added)
                {
                    break;
                }

                folder = Path.GetDirectoryName(folder);
            }
        }

        foreach (var target in targets)
        {
            if (ParallelCollisionKey(destinationRoot, target) is not { } key)
            {
                return true;
            }

            if (ordinalFolders.Contains(key) || invariantFolders.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 書き出す先のフォルダーのうち、展開先に前からあるものに、ジャンクションやリンクがあるか (#349)。
    /// 展開先そのものは見ない。同じフォルダーは 1 回だけ調べる。
    /// </summary>
    internal static bool PassesThroughLink(string destinationRoot, IReadOnlyList<string> targets)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            var folder = Path.GetDirectoryName(target);
            while (folder is not null && folder.Length > root.Length && seen.Add(folder))
            {
                // まだ無いフォルダーは展開で作るので、リンクではない。無いものに例外を出させないよう、先に確かめる
                try
                {
                    if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 確かめている間に消えた
                }

                folder = Path.GetDirectoryName(folder);
            }
        }

        return false;
    }

    /// <summary>
    /// 項目を書き出す先のフルパス。展開先の外を指すものは <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 上書きの確認 (画面) と、どの形式の書き出しも、これで決める (#353)。別々に決めると、
    /// tar の先頭の <c>./</c> や <c>a/./b.txt</c> のように、確認では別の名前に見えるのに同じファイルに書く項目ができる。
    /// <see cref="Path.GetFullPath(string)"/> は <c>.</c> と <c>..</c>、末尾のピリオドや空白を Windows と同じに落とす。
    /// 展開先の外かは、その結果で確かめる (Zip Slip 対策)。
    /// </remarks>
    /// <param name="destinationRoot">展開先のフルパス。</param>
    /// <param name="entryName">書庫の中の名前。</param>
    /// <param name="basePath">先頭から取り除くフォルダー (<see cref="StripBase"/>)。</param>
    public static string? TargetFor(string destinationRoot, string entryName, string? basePath)
    {
        var relative = ArchivePath.ToSafeRelativePath(StripBase(ArchiveTreeBuilder.Trim(entryName), basePath));
        if (relative is null)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            // Windows の Path.GetFullPath は末尾要素の空白・ピリオドしか落とさず、途中のフォルダーの末尾空白を残す。
            // Directory.CreateDirectory との食い違いによる一時ファイル作成失敗を防ぐため、要素ごとに正規化する (#436)
            var parts = relative.Split(Path.DirectorySeparatorChar);
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i] is "" or "." or "..")
                {
                    continue;
                }

                var trimmed = parts[i].TrimEnd('.', ' ');
                if (trimmed.Length == 0)
                {
                    return null;
                }

                parts[i] = trimmed;
            }

            relative = string.Join(Path.DirectorySeparatorChar, parts);
        }

        try
        {
            var target = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            return IsInside(destinationRoot, target) ? target : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 項目の名前が、展開先そのものを指すか (#397)。tar の先頭の <c>./</c> のフォルダーの項目など。
    /// <see cref="TargetFor"/> はこれを書き出せない名前として <see langword="null"/> を返すが、フォルダーの項目では外を指すものと分けて、何もせずに飛ばす。
    /// </summary>
    public static bool IsDestinationItself(string destinationRoot, string entryName, string? basePath)
    {
        var stripped = StripBase(ArchiveTreeBuilder.Trim(entryName), basePath);
        if (stripped.Length == 0)
        {
            return true;
        }

        if (ArchivePath.ToSafeRelativePath(stripped) is not { } relative)
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, relative)));
        return string.Equals(root, target, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 展開すると置き換わる、展開先に既にあるファイル (#353)。上書きの確認に挙げる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 書き出す先は <see cref="TargetFor"/> で決める (書き出しと同じ)。展開先を丸ごと数えず、項目が書き込むフォルダーだけを
    /// 1 回ずつ数える。関係の無い大きなフォルダーを待たずに済み、読めないフォルダー (「ドキュメント」の中の隠しの
    /// ジャンクションなど) があっても止まらない。数えられなかったフォルダーは、1 件ずつあるかを確かめる。
    /// </para>
    /// <para>
    /// ここで見つからなかった既にあるファイル (8.3 形式の短い名前で指すものなど) は、確認に挙がらないが、
    /// 書き出しでも置き換えない (<see cref="ExtractOverwrite.Only"/>)。
    /// </para>
    /// <para>
    /// 同じ名前のフォルダーがあるファイルと、途中のフォルダーの名前にファイルがあるものも挙げる (#372)。どちらも置き換えられない
    /// (<see cref="ExtractConflict.Block"/>)。途中のフォルダーの名前にあるファイルは、その下の項目を 1 個ずつ挙げず、1 回だけ挙げる。
    /// </para>
    /// <para>
    /// 書庫の中のフォルダーと展開先のフォルダー (ジャンクションを含む) は、中に足すので挙げない (#329)。
    /// </para>
    /// <para>
    /// 中身の無いフォルダー (書庫のフォルダーの項目、#397) は <paramref name="folderNames"/> で別に渡す。7z と RAR、末尾に <c>/</c> の無い tar のフォルダーの名前は、
    /// 名前だけではファイルと見分けられない。フォルダーは、展開先に同じ名前のファイルがあるときと、途中のフォルダーの名前にファイルがあるときだけ挙げる
    /// (どちらも置き換えられない)。同じ名前のフォルダーがあれば中に足すので挙げない。<paramref name="entryNames"/> に同じ名前のファイルがあれば、
    /// そのフォルダーは作らないので挙げない。ここで見るのは渡されたファイルだけなので、選んでいない同じ名前のファイルがあるフォルダーは、
    /// 呼ぶ側が書庫の全体で外してから渡す (<see cref="EntrySelection.NamesIn"/>、展開と同じく書庫の全体で決めるため)。
    /// </para>
    /// </remarks>
    /// <param name="folderNames">展開するフォルダーの項目の、書庫の中の名前。</param>
    /// <returns>展開先に同じ名前のものがある項目。ファイル、フォルダーの順。それぞれ書庫の順。</returns>
    public static List<ExtractConflict> FindConflicts(
        IEnumerable<string> entryNames, string destinationDirectory, string? basePath,
        IEnumerable<string>? folderNames = null)
    {
        var conflicts = new List<ExtractConflict>();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        if (!Directory.Exists(root))
        {
            return conflicts;
        }

        var listings = new Dictionary<string, Dictionary<string, FileAttributes>?>(StringComparer.OrdinalIgnoreCase);
        var blocking = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = entryNames as IReadOnlyCollection<string> ?? entryNames.ToList();

        foreach (var name in files)
        {
            var target = TargetFor(root, name, basePath);
            if (target is null)
            {
                continue;
            }

            var folder = Path.GetDirectoryName(target)!;
            if (FileInPlaceOfFolder(folder, root, blocking) is { } file)
            {
                if (reported.Add(file))
                {
                    conflicts.Add(new ExtractConflict(name, file, ExtractBlock.FileInTheWay, AttributesOf(file) ?? 0));
                }

                continue;
            }

            if (!listings.TryGetValue(folder, out var names))
            {
                names = ListNames(folder);
                listings[folder] = names;
            }

            FileAttributes? found = names is null
                ? AttributesOf(target)
                : names.TryGetValue(Path.GetFileName(target).Normalize(System.Text.NormalizationForm.FormC), out var attributes)
                    ? attributes
                    : null;

            if (found is { } existing)
            {
                conflicts.Add(new ExtractConflict(
                    name, target,
                    (existing & FileAttributes.Directory) != 0 ? ExtractBlock.FolderInTheWay : null,
                    existing));
            }
        }

        if (folderNames is null)
        {
            return conflicts;
        }

        var nonFolders = EmptyFolders.NonFolderNames(files.Select(static n => (n, false)));
        foreach (var name in folderNames)
        {
            if (TargetFor(root, name, basePath) is not { } target || EmptyFolders.IsShadowed(name, nonFolders))
            {
                continue;
            }

            if (FileInPlaceOfFolder(Path.GetDirectoryName(target)!, root, blocking) is { } file)
            {
                if (reported.Add(file))
                {
                    conflicts.Add(new ExtractConflict(name, file, ExtractBlock.FileInTheWay, AttributesOf(file) ?? 0));
                }

                continue;
            }

            if (AttributesOf(target) is { } existing && (existing & FileAttributes.Directory) == 0 && reported.Add(target))
            {
                conflicts.Add(new ExtractConflict(name, target, ExtractBlock.FileInPlaceOfFolder, existing));
            }
        }

        return conflicts;
    }

    /// <summary>
    /// 展開先の中に前からあるリンク (ジャンクション、シンボリックリンク) のうち、展開する項目の書き出し先までの途中にあって、
    /// 展開先の外へつながるもの (#529)。展開の前に確認で知らせる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 前からあるリンクは、意図して置いたものとして、そのまま通る (#329)。外へつながるものだけを挙げる。
    /// 展開先の中を指すリンクは挙げず、その先もたどって調べる。
    /// </para>
    /// <para>
    /// 指す先は、まずリンクそのものから読む。ネットワーク (<c>\\サーバー\共有</c>) を指すものは、開かずに外とする。
    /// 開くと接続し、Windows の認証の情報を送ることがあるため (<see cref="DiskLinks"/> と同じ)。
    /// ほかは開いて実際の場所を取り、リンクの先のリンクもたどる。開けなければ、リンクから読んだ指す先で比べる。
    /// Windows でないときは、シンボリックリンクを 1 個ずつ読んで実際の場所を求める (<see cref="DiskLinks.RealPathOf"/>、#555)。
    /// </para>
    /// <para>
    /// 展開先そのものがリンクでも挙げない。展開先として選んだ場所だから。比べるときは、展開先の実際の場所を使う。
    /// </para>
    /// </remarks>
    /// <param name="entryNames">展開するファイルの項目の、書庫の中の名前。</param>
    /// <param name="folderNames">展開するフォルダーの項目の、書庫の中の名前。</param>
    /// <returns>外へつながるリンク。見つけた順。同じリンクは 1 回だけ。</returns>
    public static List<LeavingLink> FindLinksLeaving(
        IEnumerable<string> entryNames, string destinationDirectory, string? basePath,
        IEnumerable<string>? folderNames = null)
    {
        var found = new List<LeavingLink>();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        if (!Directory.Exists(root))
        {
            return found;
        }

        var realRoot = DiskLinks.RealPathOf(root) ?? root;

        // 調べたフォルダーと、その下へ進むか (無い、ファイル、外へつながるリンクなら進まない)
        var walked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in entryNames.Concat(folderNames ?? []))
        {
            if (TargetFor(root, name, basePath) is not { } target
                || Path.GetDirectoryName(target) is not { } folder
                || folder.Length <= root.Length
                || !DiskLinks.IsSameOrInside(folder, root))
            {
                continue;
            }

            var current = root;
            foreach (var part in Path.GetRelativePath(root, folder).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Join(current, part);
                if (!walked.TryGetValue(current, out var onward))
                {
                    onward = Walk(current, realRoot, found);
                    walked[current] = onward;
                }

                if (!onward)
                {
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>フォルダーを 1 段調べる。外へつながるリンクなら <paramref name="found"/> に足す。</summary>
    /// <returns>その下へ進むか。</returns>
    private static bool Walk(string folder, string realRoot, List<LeavingLink> found)
    {
        if (DiskLinks.Describe(folder) is not { IsDirectory: true } item)
        {
            return false;
        }

        if (!item.IsNameSurrogate)
        {
            return true;
        }

        string? place;
        if (DiskLinks.ReadTarget(item) is not { } read)
        {
            // 指す先を読めないリンク。開いて実際の場所を取る
            place = DiskLinks.RealPathOf(folder);
        }
        else
        {
            var readable = Readable(read.Target);
            if (read.Relative)
            {
                readable = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(folder)!, readable));
            }

            place = readable.StartsWith(@"\\", StringComparison.Ordinal)
                ? readable
                : DiskLinks.RealPathOf(folder) ?? readable;
        }

        if (place is not null && DiskLinks.IsSameOrInside(place, realRoot))
        {
            return true;
        }

        found.Add(new LeavingLink(folder, place));
        return false;
    }

    /// <summary>リンクから読んだ指す先 (<c>\??\C:\…</c> など) を、ふだんのパスの形にする。</summary>
    private static string Readable(string target)
        => target.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + target[8..]
            : target.StartsWith(@"\??\", StringComparison.Ordinal) ? target[4..]
            : target;

    /// <summary>
    /// 途中のフォルダーの名前にある、展開先のファイル。無ければ <see langword="null"/>。既にあるフォルダーが見つかったところで止める。
    /// </summary>
    private static string? FileInPlaceOfFolder(string folder, string root, Dictionary<string, string?> known)
    {
        var visited = new List<string>();
        string? found = null;

        for (var current = folder;
             current.Length > root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current)!)
        {
            if (known.TryGetValue(current, out var cached))
            {
                found = cached;
                break;
            }

            visited.Add(current);
            if (Directory.Exists(current))
            {
                break;
            }

            if (File.Exists(current))
            {
                found = current;
                break;
            }
        }

        foreach (var path in visited)
        {
            known[path] = found;
        }

        return found;
    }

    /// <summary>ファイルやフォルダーの属性。無ければ <see langword="null"/>。</summary>
    private static FileAttributes? AttributesOf(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>フォルダーの中の名前と属性。フォルダーが無ければ空、数えられなければ <see langword="null"/>。</summary>
    private static Dictionary<string, FileAttributes>? ListNames(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return [];
            }

            // NAS などは濁点を分けた形で名前を返すことがある。書庫の名前と同じ形に揃えて比べる。リンクはたどらない
            var names = new Dictionary<string, FileAttributes>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                names.TryAdd(entry.Name.Normalize(System.Text.NormalizationForm.FormC), entry.Attributes);
            }

            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>1 件を書き出す。結果は <paramref name="tally"/> に記録する。</summary>
    private static void ExtractOne(
        ZipArchiveEntry entry,
        int entryIndex,
        int order,
        string name,
        string target,
        ZipMethodFallback fallback,
        ExtractOverwrite overwrite,
        string? zoneIdentifier,
        ExtractTally tally,
        CancellationToken cancellationToken)
    {
        try
        {
            var decision = overwrite.Decide(target);
            switch (decision.Action)
            {
                case ExtractAction.Blocked:
                    tally.NotReplace(order, name, Strings.ExtractBlocked(decision.Block!.Value));
                    return;
                case ExtractAction.Skip:
                    tally.Skip(order, name);
                    return;
            }

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory))
            {
                overwrite.CreateFolder(directory);
            }

            // 書庫に MotW が付いていた場合は、書き出したファイルにも引き継ぐ。
            // MotW が消えると SmartScreen や保護ビューが働かなくなる (#12)
            using var source = fallback.Open(entry.FullName, entry.Open, entryIndex);
            using var file = AtomicFile.CreateForExtraction(
                target, decision.Action != ExtractAction.Write, zoneIdentifier,
                decision.Action == ExtractAction.ReplaceApproved ? overwrite.IsApproved : null);

            // 暗号化された項目はこの道では読めない。照合する前に開く時点で断られる
            CancellableCopy.CopyContent(
                source, file.Stream, cancellationToken,
                entry.IsEncrypted ? -1 : entry.Crc32);

            if (file.Commit(entry.LastWriteTime.LocalDateTime))
            {
                tally.Extract();
                tally.Marks.Committed(file, target);
                overwrite.Created(target);
            }
            else
            {
                tally.Skip(order, name);
            }
        }
        catch (OperationCanceledException)
        {
            // 書きかけは AtomicFile が消す。同じ名前の既にあるファイルには触れていない (#320)
            tally.Cancel();
        }
        catch (Exception ex) when (ExtractOverwrite.IsNotReplaced(ex, target))
        {
            // 既にあるファイルを、アクセス権や使用中のために置き換えられなかった (#372)
            tally.NotReplace(order, name, Describe(ex));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException
                                   or PathTooLongException or InvalidDataException)
        {
            // 読めなかったものは残さない。中身が途中までのファイルは、
            // 見た目が正常なだけに何も残らないより悪い (#66)。
            // 1件の失敗で全体を止めない。まとめて報告する
            tally.Fail(order, name, Describe(ex));
        }
    }

    /// <summary>
    /// 展開の結果と進み具合を数える。並列で展開するときは、どの作業からも呼ばれる。
    /// </summary>
    private sealed class ExtractTally(long totalBytes, IProgress<ExtractProgress>? progress)
    {
        private readonly Lock _lock = new();
        private readonly List<(int Order, string Name, RejectReason Reason)> _rejected = [];
        private readonly List<(int Order, string Name, string Reason)> _failed = [];
        private readonly List<(int Order, string Name)> _skippedNames = [];
        private readonly List<(int Order, string Name, string Reason)> _notReplaced = [];
        private int _extracted;
        private long _doneBytes;
        private volatile bool _cancelled;

        // 進捗通知が多すぎると UI 側が詰まるため、1%刻みに間引く
        private readonly long _reportStep = Math.Max(1, totalBytes / 100);
        private long _nextReport;

        public bool Cancelled => _cancelled;

        public MarkWatch Marks { get; } = new();

        public void Extract() => Interlocked.Increment(ref _extracted);

        public void Skip(int order, string name)
        {
            lock (_lock)
            {
                _skippedNames.Add((order, name));
            }
        }

        public void Cancel() => _cancelled = true;

        public void Reject(int order, string name, RejectReason reason = RejectReason.UnsafePath)
        {
            lock (_lock)
            {
                _rejected.Add((order, name, reason));
            }
        }

        public void Fail(int order, string name, string reason)
        {
            lock (_lock)
            {
                _failed.Add((order, name, reason));
            }
        }

        public void NotReplace(int order, string name, string reason)
        {
            lock (_lock)
            {
                _notReplaced.Add((order, name, reason));
            }
        }

        public void Advance(long bytes, string name)
        {
            lock (_lock)
            {
                _doneBytes += bytes;

                if (progress is not null && (_doneBytes >= _nextReport || _doneBytes >= totalBytes))
                {
                    _nextReport = _doneBytes + _reportStep;
                    progress.Report(new ExtractProgress(_doneBytes, totalBytes, name));
                }
            }
        }

        public ExtractResult ToResult()
        {
            lock (_lock)
            {
                // 並列で展開すると、終わる順はまちまちになる。書庫の順に並べ直して報告する
                var orderedRejected = _rejected.OrderBy(static r => r.Order).ToList();
                return new ExtractResult(
                    _extracted,
                    _skippedNames.Count,
                    orderedRejected.Select(static r => r.Name).ToList(),
                    _failed.OrderBy(static f => f.Order).Select(static f => (f.Name, f.Reason)).ToList(),
                    _cancelled,
                    Marks.Lost,
                    _skippedNames.OrderBy(static s => s.Order).Select(static s => s.Name).ToList())
                {
                    RejectedReasons = orderedRejected.Select(static r => r.Reason).ToList(),
                    NotReplaced = _notReplaced.OrderBy(static f => f.Order).Select(static f => (f.Name, f.Reason)).ToList(),
                };
            }
        }
    }

    /// <summary>失敗の理由を、利用者に読める文にする (#66)。</summary>
    /// <remarks>
    /// ライブラリの文言は英語で出てくる。言語の切り替え (#23) から漏れるため、
    /// 心当たりのあるものは自前の文に置き換える。
    /// </remarks>
    private static string Describe(Exception ex)
        => ex is InvalidDataException or NotSupportedException
           && ex.Message.Contains("compress", StringComparison.OrdinalIgnoreCase)
            ? Strings.UnsupportedCompressionMethod
            : Strings.Reason(ex);

    /// <summary>
    /// 書庫内パスの先頭から、指定のフォルダを取り除く。
    /// 選んだフォルダを展開先の最上位にするために使う (#48)。
    /// </summary>
    public static string StripBase(string entryName, string? basePath)
    {
        if (string.IsNullOrEmpty(basePath))
        {
            return entryName;
        }

        var normalized = ArchivePath.Normalize(entryName);
        var prefix = basePath + "/";

        return normalized.StartsWith(prefix, StringComparison.Ordinal)
            ? normalized[prefix.Length..]
            : normalized;
    }

    /// <summary>中断時の後始末。消せなくても中断自体は成立するので握りつぶす。</summary>
    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>解決済みのパスが指定フォルダの配下にあるか。</summary>
    internal static bool IsInside(string root, string candidate)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return candidate.Length > prefix.Length
               && candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

}
