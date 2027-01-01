using System.IO;
using SharpCompress.Common;
using SharpCompress.Readers;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>7z / tar 書庫から実ファイルへ展開する (#19)。</summary>
/// <remarks>
/// <para>
/// 判定や後始末は ZIP の展開 (<see cref="ArchiveExtractor"/>) と揃えてある。
/// 書庫の外を指すパスは弾き、書き出したファイルには更新日時と MotW を移し、
/// 中断したら書きかけのファイルを消す。
/// </para>
/// <para>
/// 7z は<b>まとめて圧縮されている (ソリッド)</b> ため、エントリを1件ずつ開くと
/// そのたびに同じ塊を復号し直すことになる。2,000件の書庫で計測したところ
/// 1件ずつでは50.4秒かかり、先頭から順に読む方式では0.14秒だった (370倍)。
/// 2件以上を取り出すときは必ず順に読む。
/// </para>
/// </remarks>
internal static class SharpArchiveExtractor
{
    /// <summary>指定したエントリを展開する。引数の意味は <see cref="ArchiveExtractor.Extract"/> と同じ。</summary>
    /// <param name="password">7z のパスワード (#365)。要らない書庫と tar では <see langword="null"/>。</param>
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
        LinkOptions? links = null,
        string? password = null)
    {
        var sevenZipPassword = format == ArchiveFormat.SevenZip ? password : null;
        var state = new ExtractState(
            Path.GetFullPath(destinationDirectory), overwrite, zoneIdentifier, basePath, progress)
        {
            Links = links,
            PasswordGiven = sevenZipPassword is not null,
        };

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return state.ToResult();
        }

        try
        {
            if (format == ArchiveFormat.SevenZip)
            {
                ExtractSevenZip(archivePath, selection, state, zoneIdentifier, sevenZipPassword, cancellationToken);
            }
            else
            {
                ExtractTar(archivePath, names, selection, state, zoneIdentifier, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            state.Cancel();
        }
        catch (Exception ex) when (CancellableCopy.IsLibraryFailure(ex))
        {
            // 開く時点で壊れに気付くと、ライブラリの英語の文のまま画面に出る (#294)
            state.Fail(Path.GetFileName(archivePath), Strings.Reason(new DamagedDataException(ex)));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
        }

        return state.ToResult();
    }

    private static void ExtractSevenZip(
        string archivePath, EntrySelection? selection, ExtractState state, string? zone, string? password,
        CancellationToken cancellationToken)
    {
        // パスワードを渡すときは、鍵を作る繰り返しの回数も伸長の前に確かめる (#365)。
        // 名前まで暗号化した書庫は、見出しの復号にもパスワードを使い、読んだ項目を見出しと突き合わせる (#539)
        var content = SharpArchiveAccess.CheckSevenZipContent(
            archivePath, cancellationToken, decrypting: password is not null, password);

        using var archive = SharpArchiveAccess.OpenSevenZip(archivePath, password, content);

        var folderCrcs = SharpArchiveAccess.FolderCrcsByName(archive, content);

        // リンクの見分けは、その項目の属性で行う (#367)。名前で引くと、同じ名前のリンクとファイルを取り違える
        var entries = archive.Entries.ToList();
        var kinds = entries.Select(static e => ArchiveLinks.SevenZipKind(e)).ToList();
        // フォルダーの項目は、リンクの属性が付いていてもリンクとしては扱わない (一覧と同じ)。
        // 同じ名前の項目のどれを展開するかも、フォルダーの項目は数えない。同じ名前のリンクが前にあっても、リンクを展開する (#397)
        var linkFlags = entries.Select((e, i) => e.IsDirectory
            ? (string.Empty, false)
            : (e.Key ?? string.Empty, kinds[i] != SevenZipLink.None)).ToList();

        // 中身の無いフォルダーも作る (#397)。ファイルを全部書き出したあと、リンクの前に作る
        var folderIndexes = Enumerable.Range(0, entries.Count)
            .Where(i => entries[i].IsDirectory && entries[i].Key is { } key && EntrySelection.WantsFolder(selection, key))
            .ToList();
        var nonFolders = EmptyFolders.NonFolderNames(entries.Select(static e => (e.Key ?? string.Empty, e.IsDirectory)));
        var laterLink = ArchiveExtractor.LaterLinks(linkFlags);
        var superseded = ArchiveExtractor.Superseded(linkFlags);

        // 書庫全体のリンク (フォルダー印付きリンクと通常リンクの両方) を集め、配下の項目を拒否する (#402)
        var linkAncestors = LinkAncestors.FromNames(
            Enumerable.Range(0, entries.Count)
                .Where(i => kinds[i] != SevenZipLink.None && entries[i].Key is not null)
                .Select(i => entries[i].Key!));

        // リンクの指す先が、今回展開したファイルかを確かめられるように、書いたファイルを覚える (#367)
        if (linkFlags.Any(static k => k.Item2))
        {
            state.Overwrite.RecordCreated = true;
        }

        var wantedIndexes = new HashSet<int>();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.IsDirectory || e.Key is not { } key || !EntrySelection.WantsFile(selection, key))
            {
                continue;
            }

            // 展開先の外を指す名前は、ファイル・リンク・種類・上書き関係によらず最優先で拒否する (#440、#402)
            if (ArchiveExtractor.TargetFor(state.Root, key, state.BasePath) is null)
            {
                state.Reject(key, RejectReason.UnsafePath);
                continue;
            }

            // 書庫の中のリンクの下にある項目も、展開せず拒否する (#402)
            if (linkAncestors.IsUnderLink(key))
            {
                state.Reject(key, RejectReason.UnderLink);
                continue;
            }

            switch (kinds[i])
            {
                case SevenZipLink.WindowsReparse:
                    // 7-Zip の -snl で入れたリンク。中身は Windows の内部のデータなので、ファイルとしても書き出さない (#377)
                    if (!superseded.Contains(i))
                    {
                        state.FailLink(key, Strings.LinkKindNotExtracted);
                    }

                    continue;
                case SevenZipLink.Symbolic when superseded.Contains(i):
                    continue;
                case SevenZipLink.None when laterLink.Contains(i):
                    // 同じ名前のリンクが後ろにある。そちらが残る
                    continue;
            }

            wantedIndexes.Add(i);
        }

        state.TotalBytes = wantedIndexes.Where(i => kinds[i] == SevenZipLink.None).Sum(i => entries[i].Size);
        var linkTargets = new Dictionary<int, string>();

        void Take(int index, IEntry entry, Func<Stream> open)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return;
            }

            // パスワードで復号して読む項目か (#365)。読めなければ、パスワードの間違いか壊れとして知らせる
            var encrypted = password is not null && entry.IsEncrypted;

            if (kinds[index] == SevenZipLink.None)
            {
                state.Write(
                    entry.Key!, entry.Size, entry.LastModifiedTime, open, cancellationToken,
                    SharpArchiveAccess.SevenZipCrc(entry, folderCrcs), sizeIsExact: true, encrypted: encrypted);
            }
            else if (ArchiveLinks.ReadTarget(
                         open, entry.Size, SharpArchiveAccess.SevenZipCrc(entry, folderCrcs), cancellationToken,
                         out var reason) is { } target)
            {
                linkTargets[index] = target;
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
            }
            else
            {
                // 指す先を読めなかったのは、パスワードが違うためかもしれない。ZIP と同じく、次の操作で尋ね直す
                state.FailLink(entry.Key!, reason);
                if (encrypted)
                {
                    state.MarkPasswordMismatch();
                }
            }
        }

        // 1 件だけなら、その塊を復号するだけで済むので直接開く
        if (wantedIndexes.Count == 1)
        {
            var only = wantedIndexes.Single();
            Take(only, entries[only], () => entries[only].OpenEntryStream());
        }
        else if (wantedIndexes.Count > 1)
        {
            // 2 件以上は先頭から順に読む。塊ごとに一度だけ復号すれば済む。
            // 順に読む道の項目は別のオブジェクトなので、同じ名前の何番目かで一覧の項目と結び付ける。
            // フォルダーとそれ以外は分けて数える。順に読む道は、中身の無い項目を中身のある項目と違う順で返すことがある (#397)
            var byName = new Dictionary<(string, bool), List<int>>();
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Key is { } key)
                {
                    var slot = (key, entries[i].IsDirectory);
                    (byName.TryGetValue(slot, out var list) ? list : byName[slot] = []).Add(i);
                }
            }

            var seen = new Dictionary<(string, bool), int>();
            using var reader = archive.ExtractAllEntries();

            // 塊の復号に失敗すると、取り出しの手前 (次のエントリへ進む段階) で例外になる。
            // パスワード付きの書庫がこれに当たるため、1 件ずつの失敗と同じように報告する
            try
            {
                while (reader.MoveToNextEntry())
                {
                    if (state.Cancelled || cancellationToken.IsCancellationRequested)
                    {
                        state.Cancel();
                        return;
                    }

                    var entry = reader.Entry;
                    if (entry.Key is not { } key || !byName.TryGetValue((key, entry.IsDirectory), out var indexes))
                    {
                        continue;
                    }

                    var nth = seen.GetValueOrDefault((key, entry.IsDirectory));
                    seen[(key, entry.IsDirectory)] = nth + 1;
                    if (nth >= indexes.Count || !wantedIndexes.Contains(indexes[nth]) || entry.IsDirectory)
                    {
                        continue;
                    }

                    // 属性は、今読んでいる項目のもので決める
                    if (ArchiveLinks.SevenZipKind(entry) != kinds[indexes[nth]])
                    {
                        throw new DamagedDataException(new InvalidDataException("7z entry order differs."));
                    }

                    Take(indexes[nth], entry, () => OrderedEntryStream.OpenSevenZip(reader));
                }
            }
            catch (Exception ex) when (password is not null && content is { } known
                                       && known.Folders.Any(static f => f.Encrypted)
                                       && (IsReadFailure(ex) || CancellableCopy.IsLibraryFailure(ex))
                                       && SevenZipEncryption.IsWrongOrDamaged(ex))
            {
                // パスワードを渡した書庫の塊を読み進められない。どの項目とは言えず、パスワードの間違いと壊れも見分けられない (#365)
                state.FailWrongPasswordOrDamaged(Path.GetFileName(archivePath));
                return;
            }
            catch (Exception ex) when (IsReadFailure(ex) || ex is DamagedDataException)
            {
                state.Fail(Path.GetFileName(archivePath), Explain(ex));
                return;
            }
        }

        if (state.Cancelled || cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        foreach (var i in folderIndexes)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return;
            }

            var key = entries[i].Key!;
            // 展開先の外を指すフォルダー・フォルダー印リンクは IsShadowed より先に拒否する (#440)
            if (ArchiveExtractor.TargetFor(state.Root, key, state.BasePath) is null)
            {
                if (!ArchiveExtractor.IsDestinationItself(state.Root, key, state.BasePath))
                {
                    state.Reject(key, RejectReason.UnsafePath);
                }

                continue;
            }

            // リンクの下にあるフォルダー項目も IsShadowed より先に拒否する (#402)
            if (linkAncestors.IsUnderLink(key))
            {
                state.Reject(key, RejectReason.UnderLink);
                continue;
            }

            if (EmptyFolders.IsShadowed(key, nonFolders))
            {
                // 同じ名前のファイルやリンクを展開する
            }
            else if (kinds[i] != SevenZipLink.None)
            {
                // フォルダーの印の付いたリンク (7-Zip の -snl など)。空のフォルダーにはせず、展開しなかったことを知らせる (#397)
                state.FailLink(key, Strings.LinkKindNotExtracted);
            }
            else
            {
                state.CreateFolder(key);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        if (linkTargets.Count == 0)
        {
            return;
        }

        var requests = linkTargets.OrderBy(static p => p.Key)
            .Select(p => new LinkRequest(entries[p.Key].Key!, RarLinkKind.UnixSymbolicLink, p.Value, null, p.Key))
            .ToList();
        LinkExtractor.Extract(
            requests, entries.Select(static e => new LinkScopeEntry(e.Key ?? string.Empty, e.IsDirectory)).ToList(),
            state, zone, cancellationToken);
    }

    private static void ExtractTar(
        string archivePath, NameReading names, EntrySelection? selection, ExtractState state, string? zone,
        CancellationToken cancellationToken)
    {
        using var file = ArchiveFile.OpenRead(archivePath);
        using var stream = new CancellableReadStream(file, cancellationToken);

        // 1 パス目: 書庫全体のリンク名 (通常リンク・フォルダー印リンクの両方) を先に集める (#402)。
        // 子項目より後ろにリンクが置かれている tar でもすり抜けないようにするため。
        // 途中で壊れている tar でも、そこまでに読めたリンクを保って 2 パス目へ進み、壊れる前までの項目を残す (SPEC 4.3)
        var linkAncestors = new LinkAncestors();
        try
        {
            using var scan = SharpArchiveAccess.OpenTarReader(stream, names, leaveStreamOpen: true);
            while (scan.MoveToNextEntry())
            {
                if (state.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }

                var entry = scan.Entry;
                if (entry.Key is { } key && ArchiveLinks.TarKind(entry) != RarLinkKind.None)
                {
                    linkAncestors.Add(key);
                }
            }
        }
        catch (OperationCanceledException)
        {
            state.Cancel();
            return;
        }
        catch (Exception ex) when (IsTarScanFailure(ex))
        {
            // 2 パス目でも同じ壊れに当たって state.Fail で報告される
        }

        if (state.Cancelled || cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        file.Position = 0;
        using var reader = SharpArchiveAccess.OpenTarReader(stream, names, leaveStreamOpen: true);

        // ハードリンクの指す先が、今回展開したファイルかを確かめられるように、書いたファイルを覚える (#367)。
        // tar は順に読むので、リンクの項目が出てくるまでリンクがあるか分からない。リンクより前に書いたファイルも覚えておく
        state.Overwrite.RecordCreated = true;

        var all = new List<LinkScopeEntry>();
        var requests = new List<LinkRequest>();
        var folders = new List<(string Key, bool IsLink)>();
        var writtenNames = new List<string>();

        var readable = true;
        try
        {
            TarLoop(reader, selection, state, linkAncestors, all, requests, folders, writtenNames, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            state.Cancel();
            return;
        }
        catch (Exception ex) when (IsTarScanFailure(ex))
        {
            state.Fail(Path.GetFileName(archivePath), Explain(ex));
            readable = false;
        }

        if (state.Cancelled || cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        // 中身の無いフォルダーも作る (#397)。順に読むので、読みながら覚えたものを、ファイルを読み終えたあと、リンクの前に作る。
        // 途中で読めなくなったときも、そこまでに読んだフォルダーは作る (そこまでに書いたファイルが残るのと同じ)
        var nonFolders = EmptyFolders.NonFolderNames(all.Select(static e => (e.Name, e.IsFolder)));
        foreach (var (key, isLink) in folders)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return;
            }

            if (ArchiveExtractor.TargetFor(state.Root, key, state.BasePath) is null)
            {
                if (!ArchiveExtractor.IsDestinationItself(state.Root, key, state.BasePath))
                {
                    state.Reject(key, RejectReason.UnsafePath);
                }

                continue;
            }

            // リンクの下にあるフォルダー項目も IsShadowed より先に拒否する (#402)
            if (linkAncestors.IsUnderLink(key))
            {
                state.Reject(key, RejectReason.UnderLink);
                continue;
            }

            if (EmptyFolders.IsShadowed(key, nonFolders))
            {
                // 同じ名前のファイルやリンクを展開する
            }
            else if (isLink)
            {
                state.FailLink(key, Strings.LinkKindNotExtracted);
            }
            else
            {
                state.CreateFolder(key);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        if (!readable || requests.Count == 0)
        {
            return;
        }

        LinkExtractor.Extract(requests, all, state, zone, cancellationToken);
    }

    private static void TarLoop(
        IReader reader, EntrySelection? selection, ExtractState state, LinkAncestors linkAncestors,
        List<LinkScopeEntry> all, List<LinkRequest> requests, List<(string Key, bool IsLink)> folders,
        List<string> writtenNames, CancellationToken cancellationToken)
    {
        if (state.Cancelled || cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        while (SharpArchiveAccess.MoveToNextTarEntry(reader))
        {
            if (state.Cancelled || cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return;
            }

            var entry = reader.Entry;
            var index = all.Count;
            all.Add(new LinkScopeEntry(entry.Key ?? string.Empty, entry.IsDirectory));

            if (entry.Key is not { } key)
            {
                continue;
            }

            var kind = ArchiveLinks.TarKind(entry);

            // 分割ファイル等が 1 パス目と 2 パス目の間で書き換えられ新たなリンクが現れた場合に備える (#402)
            if (kind != RarLinkKind.None && linkAncestors.Add(key))
            {
                var newlyUnder = LinkAncestors.FromNames([key]);
                foreach (var written in writtenNames)
                {
                    if (newlyUnder.IsUnderLink(written))
                    {
                        state.Fail(written, Strings.RejectedUnderLinkReason);
                    }
                }
            }

            // フォルダーの項目とファイルの項目は、選んだものを分けて引く。末尾に / の無いフォルダーの項目は、同じ名前のファイルと同じ文字列になる (#401)
            if (entry.IsDirectory)
            {
                if (kind != RarLinkKind.None)
                {
                    if (EntrySelection.WantsFolder(selection, key) || EntrySelection.WantsFile(selection, key))
                    {
                        folders.Add((key, true));
                    }

                    continue;
                }

                if (EntrySelection.WantsFolder(selection, key))
                {
                    folders.Add((key, false));
                }

                continue;
            }

            if (!EntrySelection.WantsFile(selection, key))
            {
                continue;
            }

            // 展開先の外を指す名前は最優先で拒否する (#440)
            if (ArchiveExtractor.TargetFor(state.Root, key, state.BasePath) is null)
            {
                state.Reject(key, RejectReason.UnsafePath);
                continue;
            }

            // 書庫の中のリンクの下にある項目は展開せず拒否する (#402)
            if (linkAncestors.IsUnderLink(key))
            {
                state.Reject(key, RejectReason.UnderLink);
                continue;
            }

            // リンクは、ファイルを全部書き出したあとに展開する (#367)。種類は SharpCompress の中の値で決める
            if (kind != RarLinkKind.None)
            {
                if (kind == RarLinkKind.LegacyUnixSymbolicLink)
                {
                    // 種類を読めなかった。シンボリックリンクかハードリンクか分からないので展開しない
                    state.FailLink(key, Strings.LinkKindNotExtracted);
                }
                else if (entry.LinkTarget is not { Length: > 0 } target || !ArchiveLinks.FitsTarget(target))
                {
                    state.FailLink(key, Strings.LinkTargetUnreadable);
                }
                else
                {
                    requests.Add(new LinkRequest(key, kind, target, kind == RarLinkKind.HardLink ? false : null, index));
                }

                continue;
            }

            // tar は総量を先に知る手立てが無い。取り出した分を足しながら出す
            state.TotalBytes += entry.Size;
            writtenNames.Add(key);
            state.Write(key, entry.Size, entry.LastModifiedTime, reader.OpenEntryStream, cancellationToken, sizeIsExact: true);
        }
    }

    private static bool IsTarScanFailure(Exception ex)
        => IsReadFailure(ex) || (CancellableCopy.IsLibraryFailure(ex) && ex is not SharpCompress.Common.CryptographicException);

    /// <summary>書庫そのものを読み進められなくなる類の失敗か。</summary>
    /// <remarks>
    /// 壊れたデータでは、次のエントリへ進む段階で SharpCompress 独自の例外
    /// (ZlibException、DataErrorException など) になる。基の型で受ける (#167)。
    /// </remarks>
    private static bool IsReadFailure(Exception ex)
        => ex is System.Security.Cryptography.CryptographicException
            or SharpCompressException
            or IOException or InvalidDataException or NotSupportedException;

    /// <summary>失敗の理由を、画面に出せる言葉にする。</summary>
    private static string Explain(Exception ex)
        => ex is System.Security.Cryptography.CryptographicException
            or SharpCompress.Common.CryptographicException
            ? Strings.PasswordNotSupported
            : Strings.Reason(ex);
}
