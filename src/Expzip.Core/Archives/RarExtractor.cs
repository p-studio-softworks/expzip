using System.IO;
using SharpCompress.Archives;
using SharpCompress.Common;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>RAR から実ファイルへ展開する (#336)。</summary>
/// <remarks>
/// <para>
/// 判定や後始末は ZIP や 7z の展開と揃えてある (<see cref="ExtractState"/>)。展開先の外に書き込もうとするパスは書き出さず、
/// 書き出したファイルには更新日時と MotW を移し、中断したら書きかけのファイルを消す。
/// </para>
/// <para>
/// まとめて圧縮した (ソリッド) 書庫は、7z と同じく、2 個以上を取り出すときは先頭から順に読む。1 個ずつ開くと、
/// そのたびに先頭から伸長し直す。SharpCompress も、ソリッドの書庫を順に読む道でしか読めない。ソリッドでない書庫は 1 個ずつ開く。
/// </para>
/// <para>
/// 中身が壊れていないかは、SharpCompress が取り出しの終わりに CRC32 か BLAKE2 で確かめる (合わなければ例外)。
/// Expzip が書き出したあとに CRC を確かめる処理 (#168) は使わない。RAR5 の BLAKE2 の書庫と暗号化した書庫では、
/// 項目の CRC に CRC32 ではない値が入っている。長さを確かめる処理にも頼らない (大きさが書かれていない項目があるため)。
/// </para>
/// <para>
/// 暗号化された項目は、SharpCompress が照合しないので、Expzip が読みながら確かめる (<see cref="RarEncryption.Opener"/>、#365)。
/// 合わなければ、パスワードの間違いか壊れとして、そのファイルを残さない。
/// </para>
/// <para>
/// リンクは、全部のファイルを書き出したあとに、<see cref="LinkExtractor"/> でリンクのまま展開する。
/// </para>
/// </remarks>
internal static class RarExtractor
{
    /// <summary>指定したエントリを展開する。引数の意味は <see cref="ArchiveExtractor.Extract"/> と同じ。</summary>
    /// <param name="password">パスワード (#365)。要らない書庫では <see langword="null"/>。</param>
    public static ExtractResult Extract(
        string archivePath,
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
        var state = new ExtractState(
            Path.GetFullPath(destinationDirectory), overwrite, zoneIdentifier, basePath, progress)
        {
            Links = links,
            PasswordGiven = password is not null,
        };

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return state.ToResult();
        }

        try
        {
            // パスワードを渡すときは、鍵を作る繰り返しの見積もりも開く前に確かめる (#365)
            using var session = RarAccess.Open(archivePath, names, password, cancellationToken);
            var keys = password is null ? null : new RarEncryption.KeyRing(password);
            Run(session, selection, state, zoneIdentifier, keys, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // SharpCompress の中で読み進めている間に中止された。書きかけは AtomicFile が消す
            state.Cancel();
        }
        catch (Exception ex) when (RarReader.Translate(ex) is { } translated)
        {
            state.Fail(Path.GetFileName(archivePath), Strings.Reason(translated));
        }
        catch (Exception ex) when (ex is DamagedDataException or EncryptedHeaderException or MissingVolumeException
                                       or ArchiveTooLargeException or UnsupportedRarException
                                       or IOException or UnauthorizedAccessException)
        {
            state.Fail(Path.GetFileName(archivePath), Strings.Reason(ex));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
        }

        return state.ToResult();
    }

    private static void Run(
        RarSession session, EntrySelection? selection, ExtractState state, string? zone, RarEncryption.KeyRing? keys,
        CancellationToken cancellationToken)
    {
        var entries = session.Entries;
        bool Wanted(int i) => !entries[i].IsDirectory && entries[i].Key is { } key
                              && EntrySelection.WantsFile(selection, key);

        // 書庫全体のリンク (フォルダー印付きリンクと通常リンクの両方) を集め、配下の項目を拒否する (#402)
        var linkAncestors = LinkAncestors.FromNames(
            Enumerable.Range(0, entries.Count)
                .Where(i => session.ItemAt(i).Link != RarLinkKind.None && entries[i].Key is not null)
                .Select(i => entries[i].Key!));

        var files = new List<int>();
        var links = new List<int>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (!Wanted(i))
            {
                continue;
            }

            var key = entries[i].Key!;
            // 展開先の外を指す名前とリンク配下の項目は、ソリッド書庫の後ろ側除外や上書き関係より前に拒否へ揃える (#440、#402)
            if (ArchiveExtractor.TargetFor(state.Root, key, state.BasePath) is null)
            {
                state.Reject(key, RejectReason.UnsafePath);
                continue;
            }

            if (linkAncestors.IsUnderLink(key))
            {
                state.Reject(key, RejectReason.UnderLink);
                continue;
            }

            if (session.ItemAt(i).Link == RarLinkKind.None)
            {
                files.Add(i);
            }
            else
            {
                links.Add(i);
            }
        }

        // 同じ名前のリンクが後ろにあるファイルは書かない。同じ名前の項目は、書庫でいちばん後ろのものだけを展開する (#367)。
        // フォルダーの項目は数えない (#397)
        var laterLink = ArchiveExtractor.LaterLinks(
            entries.Select((e, i) => e.IsDirectory
                ? (string.Empty, false)
                : (e.Key ?? string.Empty, session.ItemAt(i).Link != RarLinkKind.None)).ToList());
        files.RemoveAll(laterLink.Contains);

        // 中身の無いフォルダーも作る (#397)。中身を読まないので、大きさが書かれていない項目より後ろのものも作る
        var folders = Enumerable.Range(0, entries.Count)
            .Where(i => entries[i].IsDirectory && entries[i].Key is { } key && EntrySelection.WantsFolder(selection, key))
            .ToList();

        // まとめて圧縮した書庫では、大きさが書かれていない項目より後ろは読めない (読み飛ばすところで SharpCompress が失敗する)。
        // 読み始める前に理由を付けて外し、手前のものだけを展開する
        var stopAt = RarSizeUnknownException.FirstInSolid(session);
        if (stopAt >= 0)
        {
            bool Behind(int i) => i > stopAt && (session.ItemAt(i).Link is RarLinkKind.None or RarLinkKind.LegacyUnixSymbolicLink);
            foreach (var i in files.Concat(links).Where(Behind))
            {
                state.Fail(entries[i].Key!, Strings.Reason(new RarSizeUnknownException(after: true)));
            }

            files.RemoveAll(Behind);
            links.RemoveAll(Behind);
        }

        // リンクの指す先 (今回展開したファイル) を確かめられるように、書いたファイルを覚える
        if (links.Count > 0)
        {
            state.Overwrite.RecordCreated = true;
        }

        // 書庫に書かれた大きさは作った人が決められるので、合計は上限で止める (桁があふれると展開全体が止まる)
        state.TotalBytes = files.Aggregate(0L, (total, i) => total > long.MaxValue - KnownSize(session, i)
            ? long.MaxValue
            : total + KnownSize(session, i));
        var legacyTargets = new Dictionary<int, string>();
        var legacyWanted = links.Where(i => session.ItemAt(i).Link == RarLinkKind.LegacyUnixSymbolicLink).ToHashSet();

        if (session.Layout.IsSolid && files.Count + legacyWanted.Count > 1)
        {
            ExtractInOrder(session, files.ToHashSet(), legacyWanted, legacyTargets, state, keys, cancellationToken);
        }
        else
        {
            foreach (var i in files)
            {
                if (state.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }

                var entry = entries[i];
                state.Write(entry.Key!, KnownSize(session, i), entry.LastModifiedTime,
                    Opener(session, i, keys, entry.OpenEntryStream), cancellationToken,
                    encrypted: IsDecrypted(session, i, keys));
            }

            foreach (var i in legacyWanted)
            {
                if (state.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }

                if (LegacyTarget(session, i, keys, entries[i].OpenEntryStream, cancellationToken) is { } target)
                {
                    legacyTargets[i] = target;
                }
                else if (cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }
                else if (IsDecrypted(session, i, keys))
                {
                    // 指す先を読めなかったのは、パスワードが違うためかもしれない。7z と同じく、次の操作で尋ね直す
                    state.MarkPasswordMismatch();
                }
            }
        }

        if (state.Cancelled || cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
            return;
        }

        var all = entries.Select(static e => new LinkScopeEntry(e.Key ?? string.Empty, e.IsDirectory)).ToList();
        var nonFolders = EmptyFolders.NonFolderNames(all.Select(static e => (e.Name, e.IsFolder)));
        foreach (var i in folders)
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
            else if (session.ItemAt(i).Link != RarLinkKind.None)
            {
                // フォルダーの印の付いたリンク (RAR5 のリダイレクト)。空のフォルダーにはせず、展開しなかったことを知らせる (#397)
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

        if (links.Count == 0)
        {
            return;
        }

        var requests = new List<LinkRequest>();
        foreach (var i in links)
        {
            var item = session.ItemAt(i);
            var target = item.Link == RarLinkKind.LegacyUnixSymbolicLink
                ? legacyTargets.GetValueOrDefault(i)
                : item.LinkTarget;

            if (target is null)
            {
                // RAR4 のシンボリックリンクで、中身 (指す先) を読めなかった
                state.FailLink(entries[i].Key!, Strings.LinkTargetUnreadable);
                continue;
            }

            // RAR4 のシンボリックリンクは、ファイルかフォルダーかを書庫から決める (#367)
            requests.Add(new LinkRequest(entries[i].Key!, item.Link, target,
                item.Link == RarLinkKind.LegacyUnixSymbolicLink ? null : item.LinkToFolder, i));
        }

        LinkExtractor.Extract(requests, all, state, zone, cancellationToken);
    }

    /// <summary>ソリッドの書庫を先頭から順に読み、欲しいものだけを書き出す。</summary>
    private static void ExtractInOrder(
        RarSession session, HashSet<int> files, HashSet<int> legacyLinks, Dictionary<int, string> legacyTargets,
        ExtractState state, RarEncryption.KeyRing? keys, CancellationToken cancellationToken)
    {
        using var reader = session.Archive.ExtractAllEntries();
        var index = -1;

        // 欲しいものを読み終えたら、後ろは読まない (大きさが書かれていない項目を読み飛ばすと失敗するため)
        var last = files.Concat(legacyLinks).DefaultIfEmpty(-1).Max();

        try
        {
            while (reader.MoveToNextEntry())
            {
                index++;
                if (state.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }

                // 順に読む道の項目は、一覧の項目と同じ順に並ぶ。数が合わなければ読み違えている
                if (index >= session.Entries.Count)
                {
                    throw new DamagedDataException(new InvalidDataException("RAR entry order differs."));
                }

                var entry = reader.Entry;
                if (files.Contains(index))
                {
                    state.Write(entry.Key!, KnownSize(session, index), entry.LastModifiedTime,
                        Opener(session, index, keys, reader.OpenEntryStream), cancellationToken,
                        encrypted: IsDecrypted(session, index, keys));
                }
                else if (legacyLinks.Contains(index))
                {
                    if (LegacyTarget(session, index, keys, reader.OpenEntryStream, cancellationToken) is { } target)
                    {
                        legacyTargets[index] = target;
                    }
                    else if (cancellationToken.IsCancellationRequested)
                    {
                        state.Cancel();
                        return;
                    }
                    else if (IsDecrypted(session, index, keys))
                    {
                        state.MarkPasswordMismatch();
                    }
                }

                // リダイレクトの項目 (RAR5 のリンク) は中身を持たない。開くと SharpCompress が例外を投げるので開かない

                if (index >= last)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (keys is not null && session.Layout.Items.Any(static i => i.Encrypted)
                                   && (ex is SharpCompressException or IOException or InvalidDataException
                                          or System.Security.Cryptography.CryptographicException
                                       || CancellableCopy.IsLibraryFailure(ex))
                                   && SevenZipEncryption.IsWrongOrDamaged(ex))
        {
            // パスワードを渡した書庫の塊を読み進められない (#365)。次の項目の RAR5 の確かめの値が合わなければ、パスワードが違うと言い切る。
            // それ以外は、どの項目とも言えず、パスワードの間違いと壊れも見分けられない (7z と同じ)
            var name = Path.GetFileName(session.Layout.Volumes[0]);
            var next = index + 1;
            if (next < session.Entries.Count && session.ItemAt(next).Crypt is { Check: not null } crypt && !keys.Matches(crypt))
            {
                state.Fail(name, Strings.Reason(new WrongPasswordException(ex)));
                state.MarkPasswordMismatch();
            }
            else
            {
                // RAR4 で SharpCompress が正しく扱えないパスワードなら、対応していないと言う (#547)
                state.FailWrongPasswordOrDamaged(name, !session.Layout.IsRar5 && keys.Rar4Unsupported);
            }
        }
        catch (Exception ex) when (ex is SharpCompressException or IOException or InvalidDataException
                                       or System.Security.Cryptography.CryptographicException)
        {
            // 塊の伸長に失敗すると、次の項目へ進む段階で例外になる。パスワードを渡さずに読んだパスワード付きの書庫もこれに当たる
            state.Fail(Path.GetFileName(session.Layout.Volumes[0]),
                ex is System.Security.Cryptography.CryptographicException or SharpCompress.Common.CryptographicException
                    ? Strings.PasswordNotSupported
                    : Strings.Reason(new DamagedDataException(ex)));
        }
    }

    /// <summary>パスワードで復号して読む項目か (#365)。</summary>
    private static bool IsDecrypted(RarSession session, int index, RarEncryption.KeyRing? keys)
        => keys is not null && session.ItemAt(index).Encrypted;

    /// <summary>
    /// 進み具合に使う展開後の大きさ。書かれていないものは 0 にする。SharpCompress はとても大きな値を返すので、
    /// そのまま足すと桁があふれ、ほかのファイルまで展開できなくなる。
    /// </summary>
    private static long KnownSize(RarSession session, int index)
        => session.ItemAt(index).SizeUnknown ? 0 : Math.Max(0, session.Entries[index].Size);

    /// <summary>
    /// 中身を開くもの。展開後の大きさが書かれていない項目は、読み始める前に断る。SharpCompress は伸長し終えてから失敗するので、
    /// そのまま読むと展開先のドライブに全部書いてから消すことになる。
    /// </summary>
    /// <remarks>
    /// 暗号化された項目は、パスワードを渡していれば読みながら照合する (#365)。渡していなければ、暗号の例外にして「対応していません」と
    /// 知らせる。SharpCompress は RAR4 では違うパスワード (空) でも復号して、照合しないまま中身を出すため、開かない。
    /// </remarks>
    private static Func<Stream> Opener(RarSession session, int index, RarEncryption.KeyRing? keys, Func<Stream> open)
    {
        var item = session.ItemAt(index);
        if (item.SizeUnknown)
        {
            return static () => throw new RarSizeUnknownException();
        }

        if (!item.Encrypted)
        {
            return open;
        }

        return keys is null
            ? static () => throw new System.Security.Cryptography.CryptographicException()
            : RarEncryption.Opener(item, KnownSize(session, index), keys, open);
    }

    /// <summary>RAR4 の Unix のシンボリックリンクの指す先 (中身) を読む。長すぎるもの、読めないものは <see langword="null"/>。</summary>
    /// <remarks>
    /// 読み方は ZIP と 7z と同じ (<see cref="ArchiveLinks.ReadTarget"/>)。上限を超えたら残りは読まない (#367)。
    /// 上限までに終わるものは終わりまで読むので、SharpCompress が CRC を確かめる。
    /// </remarks>
    private static string? ReadLegacyTarget(Func<Stream> open, long size, CancellationToken cancellationToken)
        => ArchiveLinks.ReadTarget(open, size, expectedCrc: -1, cancellationToken, out _);

    /// <summary>
    /// RAR4 のシンボリックリンクの指す先。暗号化されていてパスワードを渡していなければ、読まずに <see langword="null"/> (#365)。
    /// 暗号化されていれば、読みながら照合する。
    /// </summary>
    private static string? LegacyTarget(
        RarSession session, int index, RarEncryption.KeyRing? keys, Func<Stream> open, CancellationToken cancellationToken)
        => session.ItemAt(index).Encrypted && keys is null
            ? null
            : ReadLegacyTarget(Opener(session, index, keys, open), session.Entries[index].Size, cancellationToken);
}
