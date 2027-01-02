using System.IO;
using System.IO.Compression;
using ICSharpCode.SharpZipLib.Zip;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>
/// パスワード付きZIPを書き換える (#20)。
/// </summary>
/// <remarks>
/// <para>
/// SharpZipLib は書庫を作るときにだけ AES で暗号化できる。既にある書庫へ
/// 暗号化したエントリを足すことはできない (「Creation of AES encrypted entries is
/// not supported」)。そのため、**どの操作も書庫を作り直す**形になる。
/// </para>
/// <para>
/// 作り直しでは、残すエントリを一度復号してから暗号化し直す。暗号化されていない
/// ZIP の追加や削除が「触らないエントリをそのまま持ち越す」のに比べて費用は高いが、
/// パスワード付きの書庫を書き換えるにはこれしかない。
/// </para>
/// <para>
/// 元の書庫を直接書き換えず、作業用ファイルに書いてから差し替えるのは
/// <see cref="ZipArchiveWriter"/> と同じ。途中で失敗しても元の書庫は無傷で残る。
/// </para>
/// </remarks>
internal static class ZipEncryptedWriter
{
    /// <summary>WinZip AES の鍵長。作るときは 256 ビットに揃える (読み取りは 128/192 ビットも扱う)。</summary>
    private const int AesKeySize = 256;

    /// <summary>ファイルを追加する。引数の意味は <see cref="ZipArchiveWriter.Add"/> と同じ。</summary>
    public static AddResult Add(
        string archivePath,
        IReadOnlyList<string> sourcePaths,
        string destinationFolder,
        bool replaceExisting,
        string password,
        IProgress<AddProgress>? progress,
        CancellationToken cancellationToken)
    {
        // 足す先の書庫そのものは入れない。追加するフォルダーの中に書庫があることがある (#366)
        var failed = new List<(string, string)>();
        List<ZipArchiveWriter.PlanItem> plan;
        try
        {
            plan = ZipArchiveWriter.BuildPlan(sourcePaths, destinationFolder, [archivePath], failed, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // たどっている間の中止も、書き換えの途中の中止と同じく「中止した」と返す (#366)
            return new AddResult(0, 0, 0, failed, Cancelled: true);
        }
        ZipArchiveWriter.CheckPlanDepth(plan);
        ZipArchiveWriter.CheckPlanNames(plan);

        // リンクと、同じ名前のフォルダーの中の項目が並ぶ書庫を作らない (#366)
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var existing = ZipUpdate.Open(archivePath, password))
        {
            var entries = existing.Cast<ZipEntry>().ToList();
            existingNames.UnionWith(entries.Select(static e => ArchivePath.Normalize(e.Name)));
            plan = ZipArchiveWriter.DropLinkConflicts(
                plan, entries.Select(static e => (e.Name, ZipLinks.IsLink(e))), failed);
        }

        // 置き換えるファイルを開けなければ、残す項目を全部暗号化し直す前に止める (#450)。
        // 前もっての確かめなので、開けても、実際に読むときにもう一度確かめる
        if (replaceExisting)
        {
            foreach (var item in plan)
            {
                if (item.IsDirectory || item.Link is not null || !existingNames.Contains(item.EntryName))
                {
                    continue;
                }

                try
                {
                    ReadScope.Open(item.Scope, item.SourcePath).Dispose();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException)
                {
                    throw new AddSourceReadException(item.SourcePath, ex);
                }
            }
        }

        var additions = plan.Where(static p => !p.IsDirectory).ToList();
        var totalBytes = additions.Sum(static p => p.Length);
        long doneBytes = 0;

        var added = 0;
        var replaced = 0;
        var skipped = 0;
        var links = new List<AddedLink>();

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = Rewrite(
            archivePath, password, cancellationToken,
            keep: name =>
            {
                // 同じ名前が来る場合、置き換えるなら古い方を落とす。DOS 時代の `\` 区切りも `/` に揃えて照合する (#459)
                var normalized = ArchivePath.Normalize(name);
                var collides = additions.Any(
                    p => string.Equals(p.EntryName, normalized, StringComparison.OrdinalIgnoreCase));

                if (!collides)
                {
                    return name;
                }

                if (replaceExisting)
                {
                    taken.Add(normalized);
                    return null;
                }

                taken.Add(normalized);
                return name;
            },
            append: writer =>
            {
                foreach (var item in plan)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (item.IsDirectory)
                    {
                        writer.WriteFolder(item.EntryName);
                        continue;
                    }

                    var existed = taken.Contains(item.EntryName);
                    if (existed && !replaceExisting)
                    {
                        skipped++;
                        doneBytes += item.Length;
                        continue;
                    }

                    if (item.Link is { } link)
                    {
                        // 中身はディスクから読まず、指す先のパスを書く。パスも暗号化される (#366)
                        using var content = new MemoryStream(ZipLinks.Content(link), writable: false);
                        writer.WriteFile(
                            item.EntryName, content, ReadLastWriteTime(item.SourcePath), CompressionMethod.Stored,
                            entry => ZipLinks.Mark(entry, link.PointsToFolder));
                        links.Add(new AddedLink(item.EntryName, link.Target, link.Outside));
                    }
                    else
                    {
                        // 開いたあとで、選んだフォルダーの中のファイルかを確かめる (#366)
                        FileStream opened;
                        try
                        {
                            opened = ReadScope.Open(item.Scope, item.SourcePath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                   or ArgumentException or NotSupportedException
                                                   or PathTooLongException)
                        {
                            // 置き換えるときは、古い項目を既に落としている。そのまま続けると古い中身を失うので、
                            // 追加の全体を止めて元の書庫を残す (#450)
                            if (existed)
                            {
                                throw new AddSourceReadException(item.SourcePath, ex);
                            }

                            // 1 件の失敗で全体を止めない。まとめて報告する。項目はまだ書き始めていない
                            failed.Add((item.SourcePath, Strings.Reason(ex)));
                            doneBytes += item.Length;
                            progress?.Report(new AddProgress(doneBytes, totalBytes, item.EntryName));
                            continue;
                        }

                        // 項目を書き始めたあとの失敗は、受け止めずに追加の全体を止める (#450)。
                        // 続けると、途中で切れた中身が、それに合った CRC と認証の値を付けて書庫に入る
                        using var source = new AddSourceStream(opened, item.SourcePath, cancellationToken);
                        writer.WriteFile(item.EntryName, source, ReadLastWriteTime(item.SourcePath));
                    }

                    if (existed)
                    {
                        replaced++;
                    }
                    else
                    {
                        added++;
                    }

                    doneBytes += item.Length;
                    progress?.Report(new AddProgress(doneBytes, totalBytes, item.EntryName));
                }
            });

        return result
            ? new AddResult(added, replaced, skipped, failed, Cancelled: false) { Links = links }
            : new AddResult(0, 0, 0, failed, Cancelled: true);
    }

    /// <summary>エントリを削除する。引数の意味は <see cref="ZipArchiveWriter.Delete"/> と同じ。</summary>
    public static DeleteResult Delete(
        string archivePath,
        IReadOnlySet<string> fileEntryNames,
        IReadOnlyList<string> folderPaths,
        string password,
        CancellationToken cancellationToken)
    {
        var deleted = 0;
        var names = new List<string>();

        var result = Rewrite(
            archivePath, password, cancellationToken,
            keep: name =>
            {
                names.Add(name);
                if (!ZipArchiveWriter.ShouldDelete(name, fileEntryNames, folderPaths))
                {
                    return name;
                }

                deleted++;
                return null;
            },
            append: writer =>
            {
                // 中身が無くなるフォルダーは、空のフォルダーとして残す (#203)
                foreach (var folder in ZipArchiveWriter.FoldersLeftEmpty(names, fileEntryNames, folderPaths))
                {
                    writer.WriteFolder(folder + "/");
                }
            });

        return result ? new DeleteResult(deleted, false) : new DeleteResult(0, true);
    }

    /// <summary>名前の変更と移動。引数の意味は <see cref="ZipArchiveWriter.Move"/> と同じ。</summary>
    public static RenameResult Move(
        string archivePath,
        IReadOnlyList<PathChange> changes,
        string password,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var renamed = 0;
        var namesAfter = new List<string>();

        // 移したあとに、リンクの中を通る名前 (#366) や、同じ名前の行き先が 2 つ (#570) できないか。書き換える前に止める
        using (var before = ZipUpdate.Open(archivePath, password))
        {
            var entries = before.Cast<ZipEntry>().ToList();
            ZipArchiveWriter.CheckLinkOverlap(
                entries.Select(e => (ZipArchiveWriter.MapAny(e.Name, changes) ?? e.Name, ZipLinks.IsLink(e))),
                entries.Select(e => ZipArchiveWriter.MapAny(e.Name, changes)).OfType<string>());
            ZipArchiveWriter.CheckNameCollision(
                entries.Select(e => ZipArchiveWriter.MapAny(e.Name, changes) is { } mapped ? (mapped, true) : (e.Name, false)));
        }

        var result = Rewrite(
            archivePath, password, cancellationToken,
            keep: name =>
            {
                if (ZipArchiveWriter.MapAny(name, changes) is not { } mapped)
                {
                    namesAfter.Add(name);
                    return name;
                }

                // 動かすフォルダーの中身まで含めて、移したあとの名前で確かめる。書き換える前の一時ファイルの段階で止まる (#294)
                ArchiveLimits.CheckDepthToWrite(mapped);

                namesAfter.Add(mapped);
                renamed++;
                progress?.Report(renamed);
                return mapped;
            },
            append: writer =>
            {
                // 中身が無くなる移す元のフォルダーは、空のフォルダーとして残す (#203)
                foreach (var folder in ZipArchiveWriter.FoldersLeftEmptyByMove(namesAfter, changes))
                {
                    writer.WriteFolder(folder + "/");
                }
            });

        return result ? new RenameResult(renamed, false) : new RenameResult(0, true);
    }

    /// <summary>
    /// 空のフォルダを作る。引数の意味は <see cref="ZipArchiveWriter.CreateFolder"/> と同じ。
    /// 書庫全体を作り直すので、残す項目を写し終えるまで中断できる。
    /// </summary>
    public static FolderCreation CreateFolder(
        string archivePath, string folderPath, string password, CancellationToken cancellationToken)
    {
        var entryName = ArchivePath.Normalize(folderPath) + "/";
        ArchiveLimits.CheckDepthToWrite(entryName);

        var taken = false;

        // リンクの中にフォルダーを作らない (#366)
        using (var before = ZipUpdate.Open(archivePath, password))
        {
            ZipArchiveWriter.CheckLinkOverlap(
                before.Cast<ZipEntry>().Select(static e => (e.Name, ZipLinks.IsLink(e))).Append((entryName, false)),
                [entryName]);
        }

        // 項目の無い書庫では、作り直しの中で中断を見る所が無い
        if (cancellationToken.IsCancellationRequested)
        {
            return FolderCreation.Cancelled;
        }

        var result = Rewrite(
            archivePath, password, cancellationToken,
            keep: name =>
            {
                // 同じ名前のフォルダが既にあるか、その配下に何かあるか
                taken |= ArchivePath.Normalize(name)
                    .StartsWith(entryName, StringComparison.OrdinalIgnoreCase);

                return name;
            },
            append: writer =>
            {
                if (!taken)
                {
                    writer.WriteFolder(entryName);
                }
            });

        return !result ? FolderCreation.Cancelled
            : taken ? FolderCreation.Exists
            : FolderCreation.Created;
    }

    /// <summary>
    /// 書庫のパスワードを付け替える (#63)。
    /// </summary>
    /// <param name="oldPassword">いまのパスワード。付いていなければ <see langword="null"/>。</param>
    /// <param name="newPassword">新しいパスワード。<see langword="null"/> なら外す。</param>
    /// <remarks>
    /// 中身は変わらないが、暗号化のやり直しになるため書庫全体を作り直す。
    /// </remarks>
    public static bool ChangePassword(
        string archivePath,
        string? oldPassword,
        string? newPassword,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var done = 0;

        return Rewrite(
            archivePath, oldPassword, cancellationToken,
            keep: name =>
            {
                progress?.Report(++done);
                return name;
            },
            writePassword: newPassword,
            changingPassword: true);
    }

    /// <summary>
    /// 書庫を作り直す。
    /// </summary>
    /// <param name="keep">
    /// 残すエントリを決める。元の名前を渡し、そのまま残すなら同じ名前、
    /// 名前を変えるなら新しい名前、落とすなら <see langword="null"/> を返す。
    /// </param>
    /// <param name="append">作り直しの最後に足すもの。</param>
    /// <returns>書き換えられた場合は true。中断した場合は false。</returns>
    private static bool Rewrite(
        string archivePath,
        string? password,
        CancellationToken cancellationToken,
        Func<string, string?> keep,
        Action<EncryptedZipWriter>? append = null,
        string? writePassword = null,
        bool changingPassword = false)
        => VirusBlockedException.Guard(archivePath, () => RewriteCore(
            archivePath, password, cancellationToken, keep, append, writePassword, changingPassword));

    private static bool RewriteCore(
        string archivePath,
        string? password,
        CancellationToken cancellationToken,
        Func<string, string?> keep,
        Action<EncryptedZipWriter>? append,
        string? writePassword,
        bool changingPassword)
    {
        var temp = ZipArchiveWriter.WorkFilePathFor(archivePath);

        // 付け替えのときだけ、読むときと書くときで合言葉が変わる
        var outgoing = changingPassword ? writePassword : password;

        try
        {
            var comment = new VerbatimText();

            using (var source = ZipUpdate.Open(archivePath, password, comment))
            // AES の項目を開けなかったときに、パスワードが違うかを見分けるためだけに使う (#452)。開き直すまでは書庫を読み込まない
            using (var fallback = string.IsNullOrEmpty(password)
                       ? null
                       : new ZipMethodFallback(archivePath, NameReading.Default, password))
            using (var stream = new FileStream(temp, ZipArchiveWriter.WorkFileMode, FileAccess.ReadWrite, FileShare.None))
            using (var output = new ZipOutputStream(stream, StringCodec.Default.WithZipArchiveCommentEncoding(comment)))
            {
                output.Password = outgoing;
                output.UseZip64 = UseZip64.Dynamic;

                // 作り直しても書庫のコメントは残す。元のバイト列のまま書き戻す (#197)
                if (!string.IsNullOrEmpty(source.ZipFileComment))
                {
                    output.SetComment(source.ZipFileComment);
                }

                var writer = new EncryptedZipWriter(output, encrypt: outgoing is not null);
                var verifiedEncrypted = false;
                ZipEntry? smallestDropped = null;

                foreach (ZipEntry entry in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (keep(entry.Name) is not { } name)
                    {
                        if (!ZipEntryKind.IsFolder(entry) && entry.IsCrypted)
                        {
                            smallestDropped = BetterPasswordVerifier(smallestDropped, entry);
                        }

                        continue;
                    }

                    // 属性だけフォルダーで中身のあるエントリを、フォルダーとして
                    // 書き直すと中身が消える。名前だけで決める (#266)
                    if (ZipEntryKind.IsFolder(entry))
                    {
                        writer.WriteFolder(name);
                        continue;
                    }

                    // 残すエントリも一度復号して暗号化し直す。SharpZipLib には
                    // 暗号化されたままのデータを移す手立てが無い。
                    // 圧縮するかどうかは元の書庫での扱いを引き継ぐ (#38)。
                    // ただし SharpZipLib が書き出せない方式 (BZip2 など) は Deflate で書き直す (#459)。
                    // リンクは Stored で書き、リンクの印も写す (#366)
                    // 読めない項目、CRC や大きさが合わない項目があれば、作り直しを止める (#442)
                    using var content = KeptEntryStream.Open(source, entry, fallback, cancellationToken);
                    var writeMethod = entry.CompressionMethod == CompressionMethod.Stored || ZipLinks.IsLink(entry)
                        ? CompressionMethod.Stored
                        : CompressionMethod.Deflated;
                    writer.WriteFile(name, content, entry.DateTime, writeMethod,
                        written => ZipLinks.CopyMark(entry, written));

                    // AES は 0 バイトでも認証の値で確かめられる。旧方式 (ZipCrypto) は中身がある項目だけ
                    if (entry.IsCrypted && (entry.AESKeySize > 0 || entry.Size > 0))
                    {
                        verifiedEncrypted = true;
                    }
                }

                // 暗号化された項目を 1 つも読まない書き換え (全削除・全置換) では、打ち間違えたパスワードが
                // 確かめを偶然通ったときに残る項目を誤パスワードで暗号化し直すのを防ぐため、
                // 落とす暗号化項目のうち最も小さいものを最後まで読んでパスワードを確かめる (#464)
                if (!verifiedEncrypted && smallestDropped is not null)
                {
                    using var content = KeptEntryStream.Open(source, smallestDropped, fallback, cancellationToken);
                    CancellableCopy.Copy(content, Stream.Null, cancellationToken);
                }

                append?.Invoke(writer);
            }

            // 置き換えると MotW が消えるので、引き継ぐ (#211)
            AtomicFile.Replace(temp, archivePath);
            return true;
        }
        catch (OperationCanceledException)
        {
            // 中断したときは差し替えない。元の書庫はそのまま
            return false;
        }
        finally
        {
            ZipArchiveWriter.TryDelete(temp);
        }
    }

    /// <summary>SharpZipLib で復号・展開できる暗号化/圧縮の形式か。</summary>
    private static bool IsSharpZipLibReadable(ZipEntry entry)
        => (entry.Flags & (int)GeneralBitFlags.StrongEncryption) == 0
           && entry.CanDecompress
           && entry.AESKeySize is 0 or 128 or 256;

    /// <summary>
    /// 落とす暗号化項目のうち、パスワードの確かめに使う 1 件を選ぶ (#464)。
    /// SharpZipLib で読める項目を最優先し、その中で検証力のある項目 (AES または中身あり)、さらに最も小さいものを選ぶ。
    /// </summary>
    private static ZipEntry BetterPasswordVerifier(ZipEntry? current, ZipEntry candidate)
    {
        if (current is null)
        {
            return candidate;
        }

        var currentReadable = IsSharpZipLibReadable(current);
        var candidateReadable = IsSharpZipLibReadable(candidate);
        if (candidateReadable != currentReadable)
        {
            return candidateReadable ? candidate : current;
        }

        var currentStrong = current.AESKeySize > 0 || current.Size > 0;
        var candidateStrong = candidate.AESKeySize > 0 || candidate.Size > 0;
        if (candidateStrong != currentStrong)
        {
            return candidateStrong ? candidate : current;
        }

        var currentSize = current.Size >= 0 ? current.Size : long.MaxValue;
        var candidateSize = candidate.Size >= 0 ? candidate.Size : long.MaxValue;
        if (candidateSize != currentSize)
        {
            return candidateSize < currentSize ? candidate : current;
        }

        var currentCompressed = current.CompressedSize >= 0 ? current.CompressedSize : long.MaxValue;
        var candidateCompressed = candidate.CompressedSize >= 0 ? candidate.CompressedSize : long.MaxValue;
        return candidateCompressed < currentCompressed ? candidate : current;
    }

    /// <summary>書き出しの受け口。合言葉があるときは AES-256 で暗号化する。</summary>
    private sealed class EncryptedZipWriter(ZipOutputStream output, bool encrypt = true)
    {
        public void WriteFolder(string entryName)
        {
            var name = entryName.TrimEnd('/', '\\') + "/";
            output.PutNextEntry(new ZipEntry(name) { DateTime = DateTime.Now, IsUnicodeText = true });
            output.CloseEntry();
        }

        /// <param name="adjust">書き込む前に項目に手を加える。リンクの印を付けるのに使う (#366)。</param>
        public void WriteFile(
            string entryName, Stream content, DateTime lastWriteTime,
            CompressionMethod method = CompressionMethod.Deflated, Action<ZipEntry>? adjust = null)
        {
            var entry = new ZipEntry(entryName)
            {
                DateTime = lastWriteTime,

                // 合言葉が無いときに鍵長を指定すると、暗号化していないのに
                // AES の印だけが付いた書庫になってしまう
                AESKeySize = encrypt ? AesKeySize : 0,
                IsUnicodeText = true,
                CompressionMethod = method,
            };
            adjust?.Invoke(entry);
            output.PutNextEntry(entry);

            content.CopyTo(output);
            output.CloseEntry();
        }
    }

    /// <summary>
    /// 作り直しで残す項目を読む流れ (#442)。読み終えたときに大きさと CRC を照らし合わせ、読む側の失敗を
    /// <see cref="RewriteReadException"/> にする。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 照らし合わせないと、違うパスワードが旧方式の確かめ (1 バイト) を偶然通ったとき、壊れた中身のまま暗号化し直して
    /// 元の書庫を置き換える。項目ごとに別のパスワードが付いた書庫でも、打ち間違えたパスワードでも起きる。
    /// </para>
    /// <para>
    /// 包むのは読む側 (開くところと <see cref="Read"/>) だけ。書き出し先の失敗 (空き不足など) は、写す側の
    /// <c>output.Write</c> から包まれずに出るので、パスワードの違いと取り違えない。書庫のファイルそのものを読めない
    /// とき (型がちょうど <see cref="IOException"/> のもの) も包まない。パスワードを忘れさせないため。
    /// </para>
    /// <para>
    /// 大きさも比べる。AES (AE-2) は CRC の欄が 0 なので、中身は認証の値で確かめる。SharpZipLib (1.4.2) は
    /// Deflate が終わりの印で早く読み終わると認証の値まで読まない (暗号化された部分が 4096 バイトのちょうど倍数のときなど) ので、
    /// <see cref="ZipEntryReader"/> で開き、読み終えたときに必ず認証の値を確かめる (#452)。合わなければ読む側の失敗になり、
    /// 作り直しを止める。
    /// </para>
    /// <para>
    /// AES の項目は、開くときに SharpZipLib がパスワードの確かめの値 (2 バイト) を照らし合わせる。開けたあとに読めなければ、
    /// データが壊れているか書き換えられているとみなし、理由は「データが壊れている」にする (#452)。
    /// 違うパスワードが確かめの値を偶然通る見込みは 65536 分の 1 で、そのときも同じ理由になる。そのときも次の操作で
    /// 入力し直せるよう、画面の側で覚えたパスワードを忘れる (<see cref="RewriteReadException.ForgetsPassword"/>)。
    /// 旧方式 (ZipCrypto) の確かめは 1 バイトで、違うパスワードが通ることがよくあるので、今までどおりパスワードの側にする。
    /// </para>
    /// <para>
    /// AES の項目を開けなかったときは、確かめの値が合わなかったとは限らない。見出しの欄が食い違うなど、SharpZipLib が
    /// 確かめの値を比べる前に開くのをやめることもある。そこで展開と同じく SharpCompress で開き直し、開けたら「データが壊れている」、
    /// 開けなければ今までどおりパスワードの側にする (#452)。開き直した流れは読まずに閉じ、中身は使わない。
    /// </para>
    /// </remarks>
    private sealed class KeptEntryStream : Stream
    {
        private readonly Stream _inner;
        private readonly ZipEntry _entry;

        /// <summary>開けたあとに読めなかったときの理由の種類。開けなかったときは <see cref="KindOf"/> の種類を使う。</summary>
        private readonly RewriteReadFailure _kind;
        private readonly long _expectedCrc;
        private readonly ICSharpCode.SharpZipLib.Checksum.Crc32 _crc = new();
        private long _read;
        private bool _checked;

        private KeptEntryStream(Stream inner, ZipEntry entry, RewriteReadFailure kind)
        {
            _inner = inner;
            _entry = entry;
            _kind = kind == RewriteReadFailure.Password && entry.AESKeySize > 0 ? RewriteReadFailure.Damaged : kind;
            _expectedCrc = ZipEncryption.ExpectedCrc(entry);
        }

        /// <summary>項目を開く。開けなければ <see cref="RewriteReadException"/>。</summary>
        /// <param name="fallback">
        /// AES の項目を開けなかったときに、パスワードが違うかを見分けるための開き直し (#452)。中身は使わない。
        /// 読むときのパスワードが無いときは <see langword="null"/>。
        /// </param>
        public static KeptEntryStream Open(
            ICSharpCode.SharpZipLib.Zip.ZipFile source, ZipEntry entry, ZipMethodFallback? fallback,
            CancellationToken cancellationToken)
        {
            var kind = KindOf(entry);
            try
            {
                return new KeptEntryStream(ZipEntryReader.Open(source, entry, cancellationToken), entry, kind);
            }
            catch (ZipEntryReader.AesOpenException ex) when (ex.ArchiveUnreadable)
            {
                // 書庫のファイルそのものを読めない。包まずに元の失敗を投げ、パスワードを忘れさせない (#452)
                ex.Rethrow();
                throw;
            }
            catch (ZipEntryReader.AesOpenException ex) when (kind == RewriteReadFailure.Password)
            {
                // 見出しの欄が食い違うなどで、SharpZipLib が確かめの値を比べる前に開くのをやめたこともある。
                // 展開と同じく、開き直して見分ける (#452)
                throw new RewriteReadException(entry.Name, KindOfAesOpenFailure(fallback, entry.Name, (int)entry.ZipFileIndex), ex, entry.IsCrypted);
            }
            catch (Exception ex) when (Wraps(ex))
            {
                throw new RewriteReadException(entry.Name, kind, ex, entry.IsCrypted);
            }
        }

        /// <summary>
        /// SharpZipLib で開けなかった AES の項目の、読めなかった理由の種類 (#452)。
        /// </summary>
        /// <remarks>
        /// 開き直しで開けたとき (確かめの値は合っていて、見出しの欄が食い違うなど SharpZipLib が開くのをやめた理由がある) は、
        /// 展開 (<see cref="ZipMethodFallback.Open"/>) と同じく、データが壊れている側にする。それ以外 (パスワードが合わない、
        /// 書庫を読み込めない、項目を引き当てられない、予想外の失敗) は、今までどおりパスワードの側にする。どちらとも分からない
        /// ときに「壊れている」と言うと、項目ごとにパスワードが違うだけの書庫を、壊れたと思わせるため。
        /// どちらでも、画面の側で覚えたパスワードは忘れる。読むときのパスワードが無ければ、開き直さない
        /// (パスワードが無いと、開き直してもパスワードが合わないと見分けられないため)。
        /// </remarks>
        private static RewriteReadFailure KindOfAesOpenFailure(ZipMethodFallback? fallback, string entryName, int entryIndex)
        {
            if (fallback is null)
            {
                return RewriteReadFailure.Password;
            }

            try
            {
                return fallback.Recheck(entryName, out _, entryIndex) ? RewriteReadFailure.Damaged : RewriteReadFailure.Password;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                // 見分けられなかった。パスワードの側にする。呼ぶ側が RewriteReadException に包んで止め、画面の側で覚えたパスワードを忘れる
                return RewriteReadFailure.Password;
            }
        }

        /// <summary>
        /// 読めなかったときの種類を、項目の形で決める。例外の文では見分けない。
        /// </summary>
        /// <remarks>
        /// 暗号化された項目を開けないときはパスワードの側に入れる。旧方式 (ZipCrypto) は、違うパスワードか、データが壊れているかを
        /// 見分けられず、どちらでも「入力したパスワードで読めない」は正しいため。AES の項目を開けなかったときは、開き直して
        /// 見分け直す (<see cref="KindOfAesOpenFailure"/>)。AES の項目を開けたあとに読めなかったときは、データが壊れている側にする
        /// (<see cref="KeptEntryStream"/> の説明)。
        /// </remarks>
        private static RewriteReadFailure KindOf(ZipEntry entry)
        {
            // 強い暗号化 (PKWARE の Strong Encryption)、SharpZipLib が読めない方式 (LZMA など) や鍵長 (AES-192)
            if (!IsSharpZipLibReadable(entry))
            {
                return RewriteReadFailure.Unsupported;
            }

            return entry.IsCrypted ? RewriteReadFailure.Password : RewriteReadFailure.Damaged;
        }

        /// <summary>包む例外か。中止、メモリー不足、書庫のファイルそのものを読めないときは包まない。</summary>
        private static bool Wraps(Exception ex)
            => ex is not (OperationCanceledException or OutOfMemoryException or UnauthorizedAccessException)
               && ex.GetType() != typeof(IOException);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read;
            try
            {
                read = _inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (Wraps(ex))
            {
                throw new RewriteReadException(_entry.Name, _kind, ex, _entry.IsCrypted);
            }

            if (read > 0)
            {
                _crc.Update(new ArraySegment<byte>(buffer, offset, read));
                _read += read;
            }
            else if (!_checked && count > 0)
            {
                _checked = true;
                Verify();
            }

            return read;
        }

        private void Verify()
        {
            if (_entry.Size >= 0 && _read != _entry.Size)
            {
                throw new RewriteReadException(_entry.Name, _kind, new InvalidDataException(
                    $"Length mismatch: expected {_entry.Size}, got {_read}."), _entry.IsCrypted);
            }

            if (_expectedCrc >= 0 && _crc.Value != _expectedCrc)
            {
                throw new RewriteReadException(_entry.Name, _kind, new InvalidDataException(
                    $"CRC mismatch: expected {_expectedCrc:X8}, got {_crc.Value:X8}."), _entry.IsCrypted);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>元ファイルの更新日時。読めない場合は現在時刻。</summary>
    private static DateTime ReadLastWriteTime(string path)
    {
        try
        {
            return File.GetLastWriteTime(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException)
        {
            return DateTime.Now;
        }
    }
}

/// <summary>作り直しで残す項目を読めなかった理由の種類 (#442)。</summary>
internal enum RewriteReadFailure
{
    /// <summary>
    /// 暗号化された項目を、入力したパスワードで読めない。旧方式 (ZipCrypto) の項目を読めなかったとき (違うパスワードか、
    /// データが壊れているかは見分けられない) と、AES の項目を開けず、開き直しでも開けなかったとき (#452)。
    /// </summary>
    Password,

    /// <summary>書き換えに対応していない方式や鍵長。</summary>
    Unsupported,

    /// <summary>
    /// データが壊れている。次の 3 つ: 暗号化されていない項目、開けたあとに読めなかった AES の項目、SharpZipLib で開けず
    /// 開き直しでは開けた AES の項目 (#452)。
    /// </summary>
    Damaged,
}

/// <summary>
/// パスワード付きの書庫の作り直しで、残す項目を読めなかった (#442)。作り直しは止まり、元の書庫は残る。
/// </summary>
/// <remarks>
/// <see cref="IOException"/> から派生させ、書き換えの今ある受け口にそのまま乗せる。文は固定にする。
/// 画面には <see cref="Strings.Reason"/> で自前の文を出す。
/// </remarks>
internal sealed class RewriteReadException(
    string entryName, RewriteReadFailure kind, Exception inner, bool encrypted)
    : IOException("An item could not be read while rewriting the archive.", inner)
{
    /// <summary>読めなかった項目の、書庫の中の名前。</summary>
    public string EntryName { get; } = entryName;

    /// <summary>読めなかった理由の種類。</summary>
    public RewriteReadFailure Kind { get; } = kind;

    /// <summary>読めなかった項目が暗号化されているか。</summary>
    public bool Encrypted { get; } = encrypted;

    /// <summary>
    /// 書き換えを止めたあと、画面の側で覚えたパスワードを忘れるか。暗号化された項目を、入力したパスワードで読めなかったときと、
    /// データが壊れていて読めなかったときに忘れる。
    /// </summary>
    /// <remarks>
    /// 暗号化された項目が「データが壊れている」のは、開けたあとに読めなかった AES の項目 (#452)。違うパスワードが確かめの値を
    /// 偶然通ったときも同じ理由になるので、忘れて、次の操作で入力し直せるようにする。暗号化されていない項目が壊れているときは、
    /// パスワードとは関係ないので忘れない。対応していない方式のときも忘れない。
    /// </remarks>
    public bool ForgetsPassword => Kind == RewriteReadFailure.Password || (Kind == RewriteReadFailure.Damaged && Encrypted);
}
