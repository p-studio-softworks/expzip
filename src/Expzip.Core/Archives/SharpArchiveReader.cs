using System.IO;

namespace Expzip.Archives;

/// <summary>7z / tar 書庫を読み込み、ZIP と同じ形の内容に組み立てる (#19)。</summary>
internal static class SharpArchiveReader
{
    /// <summary>7z / tar 書庫を開いて内容を読み取る。</summary>
    /// <param name="path">書庫ファイルのパス。</param>
    /// <param name="format">書庫の形式。</param>
    /// <param name="names">名前の読み方 (#335)。tar だけが使う。7z は名前を Unicode で持つ。</param>
    /// <param name="progress">進捗の通知先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="password">名前まで暗号化した 7z を開くときのパスワード (#539)。</param>
    /// <exception cref="InvalidDataException">書庫として解釈できない場合。</exception>
    /// <exception cref="IOException">ファイルを読めない場合。</exception>
    /// <exception cref="DamagedDataException">書庫のデータが壊れている場合。</exception>
    /// <exception cref="EncryptedHeaderException">名前まで暗号化した 7z で、パスワードを渡されていない場合 (#539)。</exception>
    /// <exception cref="WrongPasswordOrDamagedException">名前まで暗号化した 7z を、渡されたパスワードで読めない場合 (#539)。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static ArchiveContents Open(
        string path,
        ArchiveFormat format,
        NameReading names,
        IProgress<OpenProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? password = null)
    {
        try
        {
            return format == ArchiveFormat.SevenZip
                ? OpenSevenZip(path, progress, cancellationToken, password)
                : OpenTar(path, names, progress, cancellationToken);
        }
        catch (EndOfStreamException ex)
        {
            // 途中で切れている。ファイルを読めないのではない (#294)
            throw new DamagedDataException(ex);
        }
        catch (SharpCompress.Common.CryptographicException ex) when (format == ArchiveFormat.SevenZip)
        {
            // 一覧を読むだけで出るのは、ファイル名まで暗号化された書庫 (#294)
            throw new EncryptedHeaderException(ex);
        }
        catch (SharpCompress.Common.SharpCompressException ex)
            when (ex is not SharpCompress.Common.CryptographicException)
        {
            // 圧縮された tar は、一覧を作るのにも中身を読み進める。壊れていると
            // SharpCompress 独自の例外 (ZlibException など) になり、受け止める側を
            // すり抜けて「処理中に問題が発生しました」と英語の文で出ていた (#167)
            throw new DamagedDataException(ex);
        }
        catch (Exception ex) when (CancellableCopy.IsLibraryFailure(ex))
        {
            throw new DamagedDataException(ex);
        }
    }

    private static ArchiveContents OpenSevenZip(
        string path, IProgress<OpenProgress>? progress, CancellationToken cancellationToken, string? password)
    {
        var builder = new ArchiveTreeBuilder(path, CheckSevenZipHeader(path, cancellationToken, password, out var decrypted));

        // 名前まで暗号化した書庫は、Expzip が見出しを確かめたあとで、パスワードを渡して SharpCompress に読ませる (#539)。
        // 見出しが暗号化されていなければ、今までどおりパスワードを渡さない
        using var archive = SharpArchiveAccess.OpenSevenZip(path, decrypted is null ? null : password);

        var entries = ReadSevenZipEntries(archive);

        // 読んだ項目が、Expzip が確かめた見出しと同じかを確かめる (#539)
        if (decrypted is not null)
        {
            SharpArchiveAccess.VerifySevenZip(entries, decrypted);
        }
        var reportStep = Math.Max(1, entries.Count / 100);
        var done = 0;
        var encrypted = false;
        var linkTable = new Dictionary<string, ListedLink>();
        var sequence = new SequenceBuilder();

        foreach (var entry in entries)
        {
            if (++done % reportStep == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new OpenProgress(done, entries.Count));
            }

            if (entry.Key is not { } key)
            {
                continue;
            }

            encrypted |= entry.IsEncrypted;

            if (entry.IsDirectory)
            {
                builder.AddFolder(key, ReadTime(entry.LastModifiedTime));
                // フォルダーの印が付いたリンク (7-Zip の -snl / Unix シンボリックリンク属性) も Sequence へ記録する (#402)
                ListedLink? folderLink = ArchiveLinks.SevenZipKind(entry) != SevenZipLink.None
                    ? new ListedLink(RarLinkKind.UnixSymbolicLink, null, null, Unsupported: true)
                    : null;
                sequence.Add(done - 1, key, folder: true, folderLink);
                continue;
            }

            // リンクも一覧ではファイルとして出す。指す先は中身にあるので、開くときに読む (#367)
            ListedLink? link = ArchiveLinks.SevenZipKind(entry) switch
            {
                SevenZipLink.Symbolic => new ListedLink(RarLinkKind.UnixSymbolicLink, null, null),
                SevenZipLink.WindowsReparse => new ListedLink(RarLinkKind.UnixSymbolicLink, null, null, Unsupported: true),
                _ => null,
            };

            if (link is null)
            {
                linkTable.Remove(key);
            }
            else
            {
                linkTable[key] = link;
            }

            sequence.Add(done - 1, key, folder: false, link);

            // 7z はまとめて圧縮する (ソリッド) ため、エントリごとの圧縮後サイズを持たない
            builder.AddFile(
                key, entry.Size, 0, compressedLengthKnown: false,
                ReadTime(entry.LastModifiedTime), entry.IsEncrypted);
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new OpenProgress(entries.Count, entries.Count));

        // エントリごとの内訳が無いので、書庫そのものの大きさを圧縮後の合計として出す。
        // 中身だけを暗号化した書庫は、ZIP と同じく操作のときにパスワードを尋ねて読む (#365)。
        // 名前まで暗号化した書庫は、中身の無いファイルだけでも、読み直すたびに見出しの復号にパスワードが要る (#539)
        var contents = builder.Build(
            path, ArchiveFormat.SevenZip, FileLength(path), encrypted, requiresPassword: encrypted || decrypted is not null,
            isSelfExtracting: SharpArchiveAccess.SevenZipOffset(path) > 0);
        contents.HeaderEncrypted = decrypted is not null;
        contents.Links = linkTable;
        contents.Sequence = sequence.Build();
        return contents;
    }

    /// <summary>
    /// 見出しに書かれた数が多すぎる 7z を、読み始める前に断る (#294)。
    /// SharpCompress は数のぶんの部品を先に作り、その間は中断もできない。
    /// </summary>
    /// <param name="path">書庫。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="password">見出しが暗号化されているときに使うパスワード (#539)。</param>
    /// <param name="decrypted">見出しを復号して読んだときの、ファイルとフォルダーのこと (#539)。</param>
    /// <returns>見出しの部品に使うメモリの見積もり。</returns>
    private static long CheckSevenZipHeader(
        string path, CancellationToken cancellationToken, string? password, out SevenZipContent? decrypted)
    {
        using var stream = SharpArchiveAccess.OpenSevenZipStream(path);

        return SevenZipHeader.Check(stream, ArchiveLimits.MemoryBudget, cancellationToken, password, out decrypted);
    }

    /// <summary>
    /// 7z の一覧を読む。見出しの数が食い違っていると、SharpCompress は独自の例外ではなく
    /// 範囲外や桁あふれなどの例外を投げる (#294)。どれも書庫の壊れであって、作りの誤りではない。
    /// </summary>
    private static List<SharpCompress.Archives.IArchiveEntry> ReadSevenZipEntries(
        SharpCompress.Archives.IArchive archive)
    {
        try
        {
            return archive.Entries.ToList();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException
                                       or SharpCompress.Common.SharpCompressException
                                       or InvalidDataException or IOException or UnauthorizedAccessException))
        {
            throw new DamagedDataException(ex);
        }
    }

    private static ArchiveContents OpenTar(
        string path, NameReading names, IProgress<OpenProgress>? progress, CancellationToken cancellationToken)
    {
        var builder = new ArchiveTreeBuilder(path);

        // 大きな中身を読み飛ばす間も中断できるように、読むたびに確かめる (#294)
        using var stream = new CancellableReadStream(ArchiveFile.OpenRead(path), cancellationToken);
        // 選び直すときの候補のために、名前のバイト列を読むついでに覚えておく (#335)
        var recorder = new NameBytesRecorder(names.Encoding);
        using var reader = SharpArchiveAccess.OpenTarReader(stream, names, recorder);

        // tar は中央の索引を持たないため、総数は最後まで読むまで分からない。
        // 進捗は「読んだ件数」だけを出し、割合は出せる範囲で近似する。
        var done = 0;
        var linkTable = new Dictionary<string, ListedLink>();
        var sequence = new SequenceBuilder();

        while (MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = reader.Entry;
            if (entry.Key is not { } key)
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                builder.AddFolder(key, ReadTime(entry.LastModifiedTime));
                // フォルダーの印が付いた tar リンクも TarKind で確認して Sequence へ記録する (#402)
                var folderKind = ArchiveLinks.TarKind(entry);
                ListedLink? folderLink = folderKind == RarLinkKind.None
                    ? null
                    : new ListedLink(
                        folderKind,
                        entry.LinkTarget is { } folderTarget && ArchiveLinks.FitsTarget(folderTarget) ? folderTarget : null,
                        folderKind == RarLinkKind.HardLink ? false : null,
                        Unsupported: folderKind == RarLinkKind.LegacyUnixSymbolicLink);
                sequence.Add(done, key, folder: true, folderLink);
            }
            else
            {
                // 圧縮された tar では、エントリ単位の圧縮後サイズは意味を持たない
                // (書庫全体をまとめて圧縮しているため)。ここでは展開後サイズを使う
                builder.AddFile(key, entry.Size, entry.Size, compressedLengthKnown: false, ReadTime(entry.LastModifiedTime));

                // リンクも一覧ではファイルとして出す。開くときに指す先をたどる (#367)
                var kind = ArchiveLinks.TarKind(entry);
                if (kind == RarLinkKind.None)
                {
                    linkTable.Remove(key);
                    sequence.Add(done, key, folder: false);
                }
                else
                {
                    var link = new ListedLink(
                        kind, entry.LinkTarget is { } target && ArchiveLinks.FitsTarget(target) ? target : null,
                        kind == RarLinkKind.HardLink ? false : null, Unsupported: kind == RarLinkKind.LegacyUnixSymbolicLink);
                    linkTable[key] = link;
                    sequence.Add(done, key, folder: false, link);
                }
            }

            if (++done % 100 == 0)
            {
                progress?.Report(new OpenProgress(done, done));
            }
        }

        progress?.Report(new OpenProgress(done, done));

        var contents = builder.Build(path, ArchiveFormat.Tar, FileLength(path));
        contents.Names = names;
        contents.LegacyNameBytes = recorder.Recorded;
        contents.Links = linkTable;
        contents.Sequence = sequence.Build();
        return contents;

        // 途中で切れた tar は、切れたところまでの項目を一覧に出す。切れる前のファイルは展開できる (#547)。
        // gzip と zstd の末尾の照合だけが合わないときも、読めた項目を出す。どちらも、展開と検査で知らせる。
        // 圧縮したデータを伸長できないものは、ここで断る
        bool MoveNext()
        {
            try
            {
                return reader.MoveToNextEntry();
            }
            catch (Exception ex) when (done > 0 && (ex is SharpCompress.Common.IncompleteArchiveException || IsChecksumMismatch(ex)))
            {
                return false;
            }
        }
    }

    /// <summary>
    /// gzip か zstd の末尾の照合の値が、合わないか途中で切れているという失敗か (#547)。伸長はできている。
    /// </summary>
    /// <remarks>
    /// gzip には、これを表す型が SharpCompress (0.51.0) に無いので、文で見分ける。文が変わると、照合の値だけが合わない tar.gz を
    /// 開かなくなる (テストの <c>DamagedItemTests</c> が落ちるので、そこで気付ける)。
    /// </remarks>
    private static bool IsChecksumMismatch(Exception ex) => ex switch
    {
        SharpCompress.Compressors.Deflate.ZlibException zlib
            => zlib.Message.StartsWith("Bad CRC32 in GZIP stream", StringComparison.Ordinal)
               || zlib.Message.StartsWith("Bad size in GZIP stream", StringComparison.Ordinal)
               || zlib.Message.StartsWith("Unexpected end-of-file reading GZIP trailer", StringComparison.Ordinal),
        SharpCompress.Compressors.ZStandard.ZstdException zstd
            => zstd.Code == SharpCompress.Compressors.ZStandard.Unsafe.ZSTD_ErrorCode.ZSTD_error_checksum_wrong,
        _ => false,
    };

    /// <summary>更新日時を読む。持たない書庫もある。</summary>
    private static DateTime ReadTime(DateTime? time) => time ?? default;

    /// <summary>書庫ファイルの大きさ。読めない場合は 0。</summary>
    private static long FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
