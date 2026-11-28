using System.IO;
using System.IO.Compression;
using ICSharpCode.SharpZipLib.Zip;
using Expzip.Localization;

// 標準ライブラリにも同じ名前の型があるため、こちら側の名前をはっきりさせる
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Expzip.Archives;

/// <summary>パスワード付きZIPの扱い (#20)。</summary>
/// <remarks>
/// <para>
/// <see cref="System.IO.Compression"/> は暗号化されたZIPを復号できない。一覧
/// (エントリ名や大きさ) は読めるが、中身を開こうとすると「対応していない圧縮方式」
/// として例外になる。AES暗号化のエントリが圧縮方式99として記録されているため。
/// </para>
/// <para>
/// そこで読み書きの両方に対応している SharpZipLib (MIT) を、暗号化された書庫の
/// ときだけ使う。判定と展開の約束は通常のZIPと揃える。
/// </para>
/// </remarks>
internal static class ZipEncryption
{
    /// <summary>
    /// 書庫が暗号化されているかを調べる。
    /// </summary>
    /// <remarks>
    /// 中央ディレクトリをもう一度なめることになるため、いつでも行うわけにはいかない
    /// (30万件で0.3秒)。標準ライブラリで開けなかったときだけ呼ぶこと。
    /// </remarks>
    public static ZipEncryptionInfo Inspect(string path)
    {
        try
        {
            // 暗号化されているかを数えるだけで、名前は使わない
            using var zip = OpenSharp(path, NameReading.Default);

            var files = 0;
            var encrypted = 0;
            var aes = false;

            foreach (ZipEntry entry in zip)
            {
                // フォルダのエントリは暗号化されない。数に入れると
                // 「一部だけ暗号化」と見誤る。フォルダーかどうかは名前だけで決める (#266)
                if (ZipEntryKind.IsFolder(entry))
                {
                    continue;
                }

                files++;

                if (!entry.IsCrypted)
                {
                    continue;
                }

                encrypted++;
                aes |= entry.AESKeySize > 0;
            }

            return new ZipEncryptionInfo(encrypted > 0, encrypted, files, aes);
        }
        catch (Exception ex) when (ex is ZipException or IOException or UnauthorizedAccessException
                                   or InvalidDataException or NotSupportedException)
        {
            return new ZipEncryptionInfo(false, 0, 0, false);
        }
    }

    /// <summary>
    /// 暗号化されているエントリの名前を集める (#20)。
    /// </summary>
    /// <remarks>
    /// 中央ディレクトリをもう一度なめるうえ、エントリ名をもう一組抱えることになる。
    /// 一部だけが暗号化された書庫 (<see cref="ZipEncryptionInfo.IsPartial"/>) のときだけ
    /// 呼ぶこと。書庫まるごと暗号化されている場合は、名前を引き当てるまでもない。
    /// </remarks>
    /// <param name="reading">名前の読み方 (#335)。一覧と同じ名前で引き当てるため、一覧と同じものを渡す。</param>
    public static HashSet<string> CollectEncryptedNames(string path, NameReading reading)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            using var zip = OpenSharp(path, reading);

            foreach (ZipEntry entry in zip)
            {
                if (!ZipEntryKind.IsFolder(entry) && entry.IsCrypted)
                {
                    names.Add(ArchiveTreeBuilder.Trim(entry.Name));
                }
            }
        }
        catch (Exception ex) when (ex is ZipException or IOException or UnauthorizedAccessException
                                   or InvalidDataException or NotSupportedException)
        {
            // 調べられなければ印を付けないだけ。書庫は開けている
        }

        return names;
    }

    /// <summary>
    /// 標準ライブラリで中身を読めるかどうかを、先頭の1件だけ試して確かめる。
    /// </summary>
    /// <remarks>
    /// 全件を調べると大きな書庫で費用がかさむ。暗号化はふつう書庫全体に掛かるため、
    /// 1件で足りる。混在している書庫は、実際に読めなかった時点で気付ける。
    /// </remarks>
    public static bool CanReadContent(ZipArchive zip)
    {
        var first = zip.Entries.FirstOrDefault(
            static e => e.Length > 0 && !ZipEntryKind.IsFolder(e.FullName));

        if (first is null)
        {
            return true;
        }

        try
        {
            using var stream = first.Open();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>パスワードが合っているかを確かめる。</summary>
    /// <remarks>
    /// 確かめるのは、中身のある暗号化された項目 1 つ (#438)。暗号化されていない項目で確かめると、
    /// どのパスワードでも通ってしまう。項目ごとに別のパスワードが付いた書庫では、ほかの項目で合わないことがあり、
    /// その項目は展開で「パスワードが違います」の理由で失敗する。
    /// <para>
    /// SharpZipLib が読める項目があれば、そのうち先頭のもので確かめる。SharpCompress は旧方式の照合に 2 通りの値を試すので、
    /// 開き直しで確かめると、違うパスワードが通りやすくなる。SharpZipLib が読める項目が無いとき (AES-192 や、
    /// LZMA などの方式だけ) は、先頭の暗号化された項目を開き直して確かめる。開き直しでも方式に対応していないなど、
    /// パスワードのほかの理由で読めないときは、確かめられないので通す。展開では項目ごとに照合し、CRC でも確かめるので、
    /// 中身の化けたファイルは書き出さない。
    /// </para>
    /// </remarks>
    public static bool TestPassword(string path, string password)
    {
        try
        {
            // 1 つを読んで確かめるだけで、名前は一覧と揃えなくてよい。開き直しも同じ読み方で開く
            using var zip = OpenSharp(path, NameReading.Default, password);

            var encrypted = zip.Cast<ZipEntry>().Where(e => !ZipEntryKind.IsFolder(e) && e.IsCrypted && e.Size > 0).ToList();
            if (encrypted.Count == 0)
            {
                return true;
            }

            // AES は復号の前に検査用の値を照合するため、開けた時点で合っている。
            // 旧方式 (ZipCrypto) は1バイト読むまで分からないので、実際に読む
            if (encrypted.FirstOrDefault(static e => e.CanDecompress && e.AESKeySize is 0 or 128 or 256) is { } readable)
            {
                using var stream = zip.GetInputStream(readable);
                return stream.ReadByte() >= 0;
            }

            // SharpZipLib が扱えない鍵長 (AES-192) や方式は、展開と同じく開き直して確かめる (#67、#438)
            using var fallback = new ZipMethodFallback(path, NameReading.Default, password);
            var entry = encrypted[0];
            try
            {
                using var stream = fallback.Open(entry.Name, () => zip.GetInputStream(entry));
                return stream.ReadByte() >= 0;
            }
            catch (WrongPasswordException)
            {
                return false;
            }
            catch (Exception ex) when (ex is ZipException or IOException or InvalidDataException
                                       or NotSupportedException or ICSharpCode.SharpZipLib.SharpZipBaseException
                                       || CancellableCopy.IsLibraryFailure(ex))
            {
                // 確かめられない。展開の項目ごとの確かめに任せる
                return true;
            }
        }
        catch (Exception ex) when (ex is ZipException or IOException or InvalidDataException
                                   or NotSupportedException or ICSharpCode.SharpZipLib.SharpZipBaseException
                                   || CancellableCopy.IsLibraryFailure(ex))
        {
            // 違うパスワードで復号した中身は、Deflate として読めずに SharpZipLib の例外や範囲外の例外になることがある (#438)
            return false;
        }
    }

    /// <summary>
    /// パスワード付きZIPから展開する。引数の意味は <see cref="ArchiveExtractor.Extract"/> と同じ。
    /// </summary>
    public static ExtractResult Extract(
        string archivePath,
        NameReading names,
        string password,
        EntrySelection? selection,
        string destinationDirectory,
        ExtractOverwrite overwrite,
        IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken,
        string? zoneIdentifier = null,
        string? basePath = null,
        LinkOptions? links = null)
    {
        var destinationRoot = Path.GetFullPath(destinationDirectory);

        var extracted = 0;
        var skipped = new List<string>();
        var marks = new MarkWatch();
        var rejected = new List<string>();
        var failed = new List<(string, string)>();
        var notReplaced = new List<(string, string)>();
        var cancelled = false;

        using var zip = OpenSharp(archivePath, names, password);

        // SharpZipLib が扱えない鍵長 (AES-192) のエントリ用 (#67)。要るまで開かない
        using var fallback = new ZipMethodFallback(archivePath, names, password);

        var all = zip.Cast<ZipEntry>().ToList();
        var targets = all
            .Where(e => !ZipEntryKind.IsFolder(e))
            .Where(e => EntrySelection.WantsFile(selection, e.Name))
            .ToList();

        // 中身の無いフォルダーも作る (#397)。ファイルを全部書き出したあと、リンクの前に作る
        var folderEntries = all
            .Where(e => ZipEntryKind.IsFolder(e) && EntrySelection.WantsFolder(selection, e.Name))
            .ToList();
        var nonFolders = EmptyFolders.NonFolderNames(all.Select(static e => (e.Name, ZipEntryKind.IsFolder(e))));

        // リンクは、ファイルを全部書き出したあとに展開する (#367)。見分けはパスワードの無い ZIP と同じく外部属性だけで行う
        // フォルダーの項目は、リンクの属性が付いていてもリンクとしては扱わない (一覧と同じ)。
        // 同じ名前の項目のどれを展開するかも、フォルダーの項目は数えない (#397)
        var kinds = all.Select(static e => ZipEntryKind.IsFolder(e)
            ? (string.Empty, false)
            : (e.Name, ZipLinks.IsLink(e))).ToList();

        // リンクの指す先が、今回展開したファイルかを確かめられるように、書いたファイルを覚える (#367)
        if (kinds.Any(static k => k.Item2))
        {
            overwrite.RecordCreated = true;
        }
        var laterLink = ArchiveExtractor.LaterLinks(kinds);
        var superseded = ArchiveExtractor.Superseded(kinds);
        var position = all.Select((e, i) => (e, i)).ToDictionary(static p => p.e, static p => p.i);
        var linkEntries = new List<ZipEntry>();

        var totalBytes = targets.Where(static e => !ZipLinks.IsLink(e)).Sum(static e => Math.Max(0, e.Size));
        long doneBytes = 0;

        foreach (var entry in targets)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            // 上書きの確認と同じ決め方で展開先を決め、書庫の外へ書き出そうとするエントリを弾く (Zip Slip 対策)
            var target = ArchiveExtractor.TargetFor(destinationRoot, entry.Name, basePath);
            if (target is null)
            {
                rejected.Add(entry.Name);
                continue;
            }

            if (ZipLinks.IsLink(entry))
            {
                linkEntries.Add(entry);
                continue;
            }

            // 同じ名前のリンクが後ろにあれば、そちらが残る
            if (laterLink.Contains(position[entry]))
            {
                continue;
            }

            try
            {
                var decision = overwrite.Decide(target);
                if (decision.Action is ExtractAction.Blocked or ExtractAction.Skip)
                {
                    if (decision.Block is { } block)
                    {
                        notReplaced.Add((entry.Name, Strings.ExtractBlocked(block)));
                    }
                    else
                    {
                        skipped.Add(entry.Name);
                    }

                    doneBytes += Math.Max(0, entry.Size);
                    continue;
                }

                // 親のフォルダーを作る前に開く。パスワードが違う項目など、開く時点で失敗が分かる項目のために、
                // 中身の無いフォルダーを残さない (#438。書庫にフォルダーの項目があれば、そちらで作る)
                using var source = fallback.Open(entry.Name, () => zip.GetInputStream(entry));

                var directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory))
                {
                    overwrite.CreateFolder(directory);
                }
                using var file = AtomicFile.CreateForExtraction(
                    target, decision.Action != ExtractAction.Write, zoneIdentifier,
                    decision.Action == ExtractAction.ReplaceApproved ? overwrite.IsApproved : null);

                CancellableCopy.CopyContent(source, file.Stream, cancellationToken, ExpectedCrc(entry));

                if (file.Commit(entry.DateTime))
                {
                    extracted++;
                    marks.Committed(file, target);
                    overwrite.Created(target);
                }
                else
                {
                    skipped.Add(entry.Name);
                }
            }
            catch (OperationCanceledException)
            {
                // 書きかけは AtomicFile が消す。同じ名前の既にあるファイルには触れていない (#320)
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ExtractOverwrite.IsNotReplaced(ex, target))
            {
                // 既にあるファイルを、アクセス権や使用中のために置き換えられなかった (#372)
                notReplaced.Add((entry.Name, Strings.Reason(ex)));
            }
            catch (Exception ex) when (ex is ZipException or IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException
                                       or PathTooLongException or InvalidDataException)
            {
                // 読めなかったものは残さない。中身が途中までのファイルは、
                // 見た目が正常なだけに何も残らないより悪い (#66、#167)
                failed.Add((entry.Name, Strings.Reason(ex)));
            }

            doneBytes += Math.Max(0, entry.Size);
            progress?.Report(new ExtractProgress(doneBytes, totalBytes, entry.Name));
        }

        var result = new ExtractResult(extracted, skipped.Count, rejected, failed, cancelled, marks.Lost, skipped)
        {
            NotReplaced = notReplaced,
        };

        if (cancelled)
        {
            return result;
        }

        var state = new ExtractState(destinationRoot, overwrite, zoneIdentifier, basePath, null) { Links = links };
        foreach (var entry in folderEntries)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return result.With(state.ToResult());
            }

            if (EmptyFolders.IsShadowed(entry.Name, nonFolders))
            {
                // 同じ名前のファイルやリンクを展開する
            }
            else if (ZipLinks.IsLink(entry))
            {
                // フォルダーの印の付いたリンク。空のフォルダーにはせず、展開しなかったことを知らせる (#397)
                state.FailLink(entry.Name, Strings.LinkKindNotExtracted);
            }
            else
            {
                state.CreateFolder(entry.Name);
            }
        }

        if (linkEntries.Count == 0)
        {
            return result.With(state.ToResult());
        }

        var requests = new List<LinkRequest>();
        foreach (var entry in linkEntries)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (superseded.Contains(position[entry]))
            {
                continue;
            }

            if (ArchiveLinks.ReadTarget(
                    () => fallback.Open(entry.Name, () => zip.GetInputStream(entry)), entry.Size, ExpectedCrc(entry),
                    cancellationToken, out var reason) is { } linkTarget)
            {
                requests.Add(new LinkRequest(entry.Name, RarLinkKind.UnixSymbolicLink, linkTarget, null, position[entry]));
            }
            else if (!cancellationToken.IsCancellationRequested)
            {
                state.FailLink(entry.Name, reason);
            }
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            LinkExtractor.Extract(
                requests, all.Select(static e => new LinkScopeEntry(e.Name, ZipEntryKind.IsFolder(e))).ToList(),
                state, zoneIdentifier, cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            state.Cancel();
        }

        return result.With(state.ToResult());
    }

    /// <summary>パスワード付きの ZIP の、リンクの項目の指す先を読む (#367)。読めなければ <see langword="null"/>。</summary>
    public static string? ReadLinkTarget(
        string path, NameReading names, string password, string name, CancellationToken cancellationToken)
    {
        using var zip = OpenSharp(path, names, password);
        using var fallback = new ZipMethodFallback(path, names, password);
        var entry = zip.Cast<ZipEntry>().LastOrDefault(e => e.Name == name);
        return entry is null || !ZipLinks.IsLink(entry)
            ? null
            : ArchiveLinks.ReadTarget(() => fallback.Open(entry.Name, () => zip.GetInputStream(entry)), entry.Size,
                ExpectedCrc(entry), cancellationToken, out _);
    }

    /// <summary>
    /// SharpZipLib 側の書庫を、一覧と同じ名前の読み方で開く。
    /// </summary>
    /// <remarks>
    /// EFSフラグが立たないエントリ名の解釈に、ZIP の一覧で使っているのと同じ
    /// 判定器 (#13) を渡す。こうしておかないと、従来の日本語書庫で名前が食い違い、
    /// 取り出す対象を引き当てられなくなる。
    /// </remarks>
    /// <remarks>
    /// 自己解凍書庫は先頭にプログラムが付いている。その分を隠した流れを渡す (#32)。
    /// 流れで開いた場合、閉じるときに元のファイルも一緒に閉じさせる。
    /// </remarks>
    private static SharpZipFile OpenSharp(string path, NameReading names, string? password = null)
        => new(ZipPrefix.Open(path), leaveOpen: false)
        {
            Password = password,
            StringCodec = StringCodec.FromEncoding(names.Encoding),
        };

    /// <summary>
    /// 突き合わせに使う CRC。分からない場合は -1。検査 (#54) と展開 (#168) で使う。
    /// </summary>
    /// <remarks>
    /// WinZip AES (AE-2) は仕様として CRC の欄を 0 で書く。復号しないと元の値が
    /// 分からないため、書庫には残さない決まりになっている。そのまま突き合わせると
    /// パスワード付き書庫のすべてが「壊れている」ことになってしまう。
    /// 中身が正しいかは、代わりに AES の認証コードで確かめられる。
    /// </remarks>
    internal static long ExpectedCrc(ZipEntry entry)
        => entry.AESKeySize > 0 && entry.Crc == 0 ? -1 : entry.Crc;
}

/// <summary>書庫の暗号化の状態。</summary>
/// <param name="IsEncrypted">暗号化されたエントリを含むか。</param>
/// <param name="EncryptedCount">暗号化されたエントリの数。</param>
/// <param name="FileCount">フォルダを除いたエントリの数。</param>
/// <param name="UsesAes">AES で暗号化されているか。false の場合は旧方式 (ZipCrypto)。</param>
internal readonly record struct ZipEncryptionInfo(
    bool IsEncrypted, int EncryptedCount, int FileCount, bool UsesAes)
{
    /// <summary>
    /// 一部のエントリだけが暗号化されているか (#20)。
    /// この場合だけ、どのエントリが保護されているかを名前で引き当てる必要がある。
    /// </summary>
    public bool IsPartial => EncryptedCount > 0 && EncryptedCount < FileCount;
}
