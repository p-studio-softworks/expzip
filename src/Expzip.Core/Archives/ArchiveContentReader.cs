using System.IO;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

// 標準ライブラリにも同じ名前の型があるため、こちら側の名前をはっきりさせる
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Expzip.Archives;

/// <summary>書庫の中のファイル 1 個。<see cref="ArchiveContentReader.Visit"/> が渡す。</summary>
/// <param name="Name">書庫の中のパス。一覧に出す <see cref="ArchiveEntry.FullPath"/> と同じ形。</param>
/// <param name="Size">展開後の大きさ。読むまで分からないものは -1。</param>
/// <param name="ExpectedCrc">書庫に書かれた CRC32。持たない形式では -1。</param>
/// <param name="Locked">パスワードが要るのに渡されていない。開いても読めない。</param>
/// <param name="Open">中身を読む流れを開く。流れは呼び出しの中で閉じる。次のファイルへ進むと読めなくなる。</param>
/// <param name="Index">形式の読み方での項目の番号 (<see cref="SequenceItem.Index"/> と同じ数え方)。数えない形式では -1。</param>
/// <param name="IsLink">中身に指す先が書かれたリンク (7z と RAR4 のシンボリックリンク、ZIP のリンク) か (#391)。</param>
/// <param name="Encrypted">
/// 渡したパスワードで復号して読む項目か (ZIP は #438、7z と RAR は #365)。読めなければ、パスワードが違う見込みがある。
/// </param>
internal sealed record ContentItem(
    string Name, long Size, long ExpectedCrc, bool Locked, Func<Stream> Open, int Index = -1, bool IsLink = false,
    bool Encrypted = false)
{
    /// <summary>
    /// 読めなかったときに、パスワードの間違いと壊れを見分けられない項目か (7z と RAR、#365)。
    /// 読み取りの失敗は <see cref="WrongPasswordOrDamagedException"/> で来る。CRC が合わないときも同じ理由で知らせる。
    /// </summary>
    public bool CannotTellDamage { get; init; }
}

/// <summary>
/// 書庫の中のファイルを、形式ごとの読み方で 1 個ずつ、中身の流れとして渡す。
/// 書庫検査 (#53) とハッシュ値 (#265) で共通に使う。
/// </summary>
/// <remarks>
/// <para>
/// <b>ディスクには何も書かない。</b>取り出さずに中身を読むので、取り出すと何十 GB にもなる
/// 書庫 (ZIP 爆弾) でも、一時フォルダーのドライブをあふれさせない (#265)。
/// </para>
/// <para>
/// 書庫に入っている順に渡す。7z はまとめて圧縮されている (ソリッド) ため、先頭から順にしか読めない。
/// </para>
/// <para>
/// ZIP の検査はコアの数だけ並べて読むので、ここを通さず自前で読む (#199)。ここの ZIP は 1 本で読む。
/// </para>
/// </remarks>
internal static class ArchiveContentReader
{
    /// <summary>中身を 1 個ずつ渡す。</summary>
    /// <param name="archivePath">書庫ファイル。</param>
    /// <param name="contents">開いたときに読んだ一覧。形式と、単体の圧縮ファイルの名前に使う。</param>
    /// <param name="password">ZIP、7z、RAR のパスワード。要らなければ <see langword="null"/>。</param>
    /// <param name="visit">1 個ごとに呼ぶ。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    /// <remarks>書庫そのものが読めない場合は、読み方ごとの例外がそのまま出る。</remarks>
    public static void Visit(
        string archivePath, ArchiveContents contents, string? password, Action<ContentItem> visit,
        CancellationToken cancellationToken)
    {
        var format = contents.Format;

        if (ArchiveFormats.IsZipBased(format))
        {
            // 名前は、一覧を読んだのと同じ読み方で読む (#335)
            VisitZip(archivePath, format, contents.Names, password, visit, cancellationToken);
        }
        else if (format == ArchiveFormat.Pe)
        {
            var items = PeReader.ReadLayout(archivePath, cancellationToken);
            using var source = ArchiveFile.OpenRead(archivePath);

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visit(new ContentItem(ArchiveTreeBuilder.Trim(item.Path), item.Length, -1, false,
                    () => item.Open(source)));
            }
        }
        else if (format == ArchiveFormat.Nsis)
        {
            // 以前は tar の読み方に回っていて、壊れていないインストーラーでも読めなかった (#68)
            var layout = NsisReader.ReadLayout(archivePath, cancellationToken);

            NsisExtractor.Visit(archivePath, layout, layout.Files, (file, size, open) =>
                visit(new ContentItem(
                    ArchiveTreeBuilder.Trim(NsisReader.ToArchivePath(file.Name)), size, -1, false, open)),
                cancellationToken);
        }
        else if (format is ArchiveFormat.Cab or ArchiveFormat.CabExe)
        {
            // CAB は塊ごとに照合の値を持っていて、cabinet.dll が展開しながら確かめる。
            // 合わなければ読み取りが失敗する
            CabReader.Visit(archivePath, null, (entry, open) =>
                visit(new ContentItem(ArchiveTreeBuilder.Trim(entry.Name), entry.Length, -1, false, open)),
                cancellationToken, format);
        }
        else if (format == ArchiveFormat.Msi)
        {
            MsiReader.Visit(archivePath, null, (file, _, open) =>
                visit(new ContentItem(ArchiveTreeBuilder.Trim(file.Path), file.Length, -1, false, open)),
                cancellationToken);
        }
        else if (format == ArchiveFormat.Burn)
        {
            BurnReader.Visit(archivePath, null, (payload, _, open) =>
                visit(new ContentItem(ArchiveTreeBuilder.Trim(payload.Path), payload.Length, -1, false, open)),
                cancellationToken);
        }
        else if (format == ArchiveFormat.MsiExe)
        {
            // 中の MSI の中身までは見ない。書庫の中の書庫と同じく、開いた先で扱う
            var items = MsiExeReader.Find(archivePath, cancellationToken: cancellationToken);
            using var source = ArchiveFile.OpenRead(archivePath);

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visit(new ContentItem(ArchiveTreeBuilder.Trim(item.Name), item.Length, -1, false,
                    () => MsiExeReader.Slice(source, item)));
            }
        }
        else if (ArchiveFormats.IsCompressedFile(format))
        {
            // 照らし合わせる CRC はこちらでは持たない。検査値を持つ形式は伸長の部品が自分で確かめ、
            // 合わなければ読み取りが失敗する
            if (contents.Root.Files.FirstOrDefault() is { } entry)
            {
                visit(new ContentItem(entry.FullPath, entry.Length, -1, false,
                    () => CompressedFile.OpenContent(archivePath, format)));
            }
        }
        else if (format == ArchiveFormat.Rar)
        {
            VisitRar(archivePath, contents.Names, password, visit, cancellationToken);
        }
        else
        {
            VisitSharp(archivePath, format, contents.Names, password, visit, cancellationToken);
        }
    }

    /// <summary>
    /// RAR の中身を読む (#336)。ソリッドの書庫は先頭から順に読む。リンク (RAR5 のリダイレクト) は中身を持たないので渡さない。
    /// </summary>
    /// <remarks>
    /// 照らし合わせる CRC は渡さない。SharpCompress が CRC32 か BLAKE2 で確かめ、合わなければ読み取りが失敗する。
    /// SharpCompress は、暗号化された RAR5 の項目を確かめない。パスワードを渡したときは、RAR4 も含めて Expzip が読みながら確かめる (#365)。
    /// 合わないときも伸長で失敗したときも <see cref="WrongPasswordOrDamagedException"/> で知らせ、RAR5 で確かめの値が合わなければ
    /// <see cref="WrongPasswordException"/> で知らせる。
    /// </remarks>
    /// <param name="password">パスワード (#365)。要らなければ <see langword="null"/>。</param>
    private static void VisitRar(
        string archivePath, NameReading names, string? password, Action<ContentItem> visit, CancellationToken cancellationToken)
    {
        var keys = password is null ? null : new RarEncryption.KeyRing(password);
        try
        {
            // パスワードを渡すときは、鍵を作る繰り返しの見積もりも開く前に確かめる (#365)
            using var session = RarAccess.Open(archivePath, names, password, cancellationToken);
            if (session.Layout.IsSolid)
            {
                // 大きさが書かれていない項目を読み飛ばすと SharpCompress が失敗するので、そこで順に読むのをやめ、
                // 後ろのものは読めない理由を付けて渡す
                var stopAt = RarSizeUnknownException.FirstInSolid(session);
                using var reader = session.Archive.ExtractAllEntries();
                var index = -1;
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = reader.MoveToNextEntry();
                    }
                    catch (Exception ex) when (keys is not null && session.Layout.Items.Any(static i => i.Encrypted)
                                               && SevenZipEncryption.IsWrongOrDamaged(ex))
                    {
                        // 塊を読み進められない。どの項目とは言えず、パスワードの間違いと壊れも見分けられない (#365、7z と同じ)
                        throw new WrongPasswordOrDamagedException(ex);
                    }

                    if (!moved)
                    {
                        break;
                    }

                    index++;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (index < session.Entries.Count && IsContent(session, index) && reader.Entry.Key is { } key)
                    {
                        visit(Item(session, index, key, reader.Entry, () => OrderedEntryStream.OpenRar(reader)) with
                        {
                            Index = index, IsLink = IsLink(session, index),
                        });
                    }

                    if (index == stopAt)
                    {
                        break;
                    }
                }

                for (var i = stopAt + 1; stopAt >= 0 && i < session.Entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = session.Entries[i];
                    if (IsContent(session, i) && entry.Key is { } key)
                    {
                        visit(new ContentItem(ArchiveTreeBuilder.Trim(key), session.ItemAt(i).SizeUnknown ? -1 : Math.Max(0, entry.Size), -1,
                            entry.IsEncrypted && keys is null, static () => throw new RarSizeUnknownException(after: true), i, IsLink(session, i)));
                    }
                }

                return;
            }

            for (var i = 0; i < session.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = session.Entries[i];
                if (IsContent(session, i) && entry.Key is { } key)
                {
                    visit(Item(session, i, key, entry, entry.OpenEntryStream) with { Index = i, IsLink = IsLink(session, i) });
                }
            }
        }
        catch (Exception ex) when (RarReader.Translate(ex) is { } translated)
        {
            throw translated;
        }

        static bool IsContent(RarSession session, int index)
            => !session.Entries[index].IsDirectory
               && session.ItemAt(index).Link is RarLinkKind.None or RarLinkKind.LegacyUnixSymbolicLink;

        // RAR4 のシンボリックリンクは、指す先を中身に持つ
        static bool IsLink(RarSession session, int index) => session.ItemAt(index).Link == RarLinkKind.LegacyUnixSymbolicLink;

        // 展開後の大きさが書かれていないものは、大きさを不明 (-1) とし、読もうとしたら読む前に断る。
        // 暗号化された項目は、パスワードを渡していなければ読めない。渡していれば、読みながら照合する (#365)
        ContentItem Item(RarSession session, int index, string key, IEntry entry, Func<Stream> open)
        {
            var item = session.ItemAt(index);
            var locked = entry.IsEncrypted && keys is null;
            if (item.SizeUnknown)
            {
                return new ContentItem(ArchiveTreeBuilder.Trim(key), -1, -1, locked, static () => throw new RarSizeUnknownException());
            }

            var size = Math.Max(0, entry.Size);
            var decrypting = item.Encrypted && keys is not null;
            return new ContentItem(
                ArchiveTreeBuilder.Trim(key), size, -1, locked,
                decrypting ? RarEncryption.Opener(item, size, keys!, open) : open,
                Encrypted: decrypting) { CannotTellDamage = decrypting };
        }
    }

    /// <summary>
    /// 失敗が「書庫や中身を読めなかった」ことによるものか。読み方ごとに投げる例外が違う。
    /// </summary>
    public static bool IsReadFailure(Exception ex)
        => ex is System.Security.Cryptography.CryptographicException
            or SharpCompress.Common.CryptographicException
            or InvalidFormatException or ArchiveOperationException
            or IOException or InvalidDataException or NotSupportedException;

    /// <summary>
    /// 大きさと CRC を照らし合わせながら読む流れを開く (#363、#438)。ハッシュ値の計算で使う。
    /// </summary>
    /// <remarks>
    /// 開封時のライブラリ破損例外 (SharpZipLib・SharpCompress・ZstdSharp 等) も <see cref="DamagedDataException"/> に揃え、
    /// パスワード誤り・暗号非対応・ファイル読取エラー・中断はそのまま通す。
    /// </remarks>
    public static Stream OpenChecked(ContentItem item, CancellationToken cancellationToken = default)
    {
        Stream raw;
        try
        {
            raw = item.Open();
        }
        catch (Exception ex) when (IsDamageOnOpen(ex))
        {
            throw new DamagedDataException(ex);
        }

        var checkedStream = new CrcCheckedStream(raw, item.ExpectedCrc, item.Size, cancellationToken);

        // 7z の暗号化された項目は、CRC が合わないときも、パスワードの間違いか壊れとして知らせる (#365)
        return item.CannotTellDamage ? SevenZipEncryption.OpenWatched(() => checkedStream) : checkedStream;
    }

    internal static bool IsDamageOnOpen(Exception ex)
        => ex is not (OperationCanceledException or OutOfMemoryException
               or WrongPasswordException
               or System.Security.Cryptography.CryptographicException
               or SharpCompress.Common.CryptographicException)
           && (ex is ICSharpCode.SharpZipLib.SharpZipBaseException
               || CancellableCopy.IsLibraryFailure(ex)
               || CancellableCopy.IsDamage(ex));

    /// <summary>ZIP を 1 本で読む。</summary>
    private static void VisitZip(
        string archivePath, ArchiveFormat format, NameReading names, string? password, Action<ContentItem> visit,
        CancellationToken cancellationToken)
    {
        SharpZipFile zip;
        try
        {
            zip = OpenZip(archivePath, names, password);
        }
        catch (Exception ex) when (IsDamageOnOpen(ex))
        {
            throw new DamagedDataException(ex);
        }

        using (zip)
        {
            // 標準の実装が扱えないエントリ用 (#66、#67)。要るまで開かない
            using var fallback = new ZipMethodFallback(archivePath, names, password);

            var index = -1;
            foreach (ZipEntry entry in zip)
            {
                index++;
                cancellationToken.ThrowIfCancellationRequested();

                // フォルダーかどうかは一覧と同じく名前だけで決める (#266)
                if (ZipEntryKind.IsFolder(entry))
                {
                    continue;
                }

                var name = ArchiveTreeBuilder.Trim(ArchiveFormats.EntryName(format, entry.Name));
                var entryIndex = index;

                // SharpZipLib が扱えない方式 (LZMA、PPMd、Deflate64) や鍵長 (AES-192) は
                // 開き直して読む (#66、#67)
                visit(new ContentItem(
                    name, Math.Max(0, entry.Size), ZipEncryption.ExpectedCrc(entry),
                    entry.IsCrypted && password is null,
                    () => fallback.Open(entry.Name, () => ZipEntryReader.Open(zip, entry, cancellationToken), entryIndex),
                    index, ZipLinks.IsLink(entry.ExternalFileAttributes), entry.IsCrypted && password is not null));
            }
        }
    }

    /// <summary>ZIP を開く。</summary>
    /// <param name="archivePath">書庫ファイル。</param>
    /// <param name="names">名前の読み方 (#335)。</param>
    /// <param name="password">パスワード。</param>
    public static SharpZipFile OpenZip(string archivePath, NameReading names, string? password)
        // 自己解凍書庫は先頭にプログラムが付いている。その分を隠して渡す (#32)
        => new(ZipPrefix.Open(archivePath), leaveOpen: false)
        {
            Password = password,
            StringCodec = StringCodec.FromEncoding(names.Encoding),
        };

    /// <summary>7z と tar を、先頭から順に読む。</summary>
    private static void VisitSharp(
        string archivePath, ArchiveFormat format, NameReading names, string? password, Action<ContentItem> visit,
        CancellationToken cancellationToken)
    {
        IArchive? archive = null;
        Stream? file = null;
        IReader? reader = null;
        IReadOnlyDictionary<string, long> folderCrcs = new Dictionary<string, long>();

        // 7z の項目の番号は、一覧と同じく archive.Entries の並びで数える (#391)。ExtractAllEntries はフォルダーを先にまとめて返すので、
        // 読み出しの順で数えると一覧の番号とずれる。返ってくる項目は archive.Entries の部品そのものなので、参照で引く
        Dictionary<IEntry, int>? numbers = null;

        // パスワードで復号して読むか (#365)。読めなければ、パスワードの間違いか壊れとして知らせる
        var decrypting = format == ArchiveFormat.SevenZip && password is not null;
        var anyEncrypted = false;

        try
        {
            try
            {
                if (format == ArchiveFormat.SevenZip)
                {
                    // パスワードを渡すときは、鍵を作る繰り返しの回数も伸長の前に確かめる (#365)
                    // 名前まで暗号化した書庫は、見出しの復号にもパスワードを使い、読んだ項目を見出しと突き合わせる (#539)
                    var content = SharpArchiveAccess.CheckSevenZipContent(archivePath, cancellationToken, decrypting, password);
                    anyEncrypted = content?.Folders.Any(static f => f.Encrypted) == true;
                    archive = SharpArchiveAccess.OpenSevenZip(archivePath, password, content);
                    folderCrcs = SharpArchiveAccess.FolderCrcsByName(archive, content);
                    numbers = new Dictionary<IEntry, int>(ReferenceEqualityComparer.Instance);
                    foreach (var listed in archive.Entries)
                    {
                        numbers[listed] = numbers.Count;
                    }

                    reader = archive.ExtractAllEntries();
                }
                else
                {
                    file = ArchiveFile.OpenRead(archivePath);
                    reader = SharpArchiveAccess.OpenTarReader(file, names);
                }
            }
            catch (Exception ex) when (IsDamageOnOpen(ex))
            {
                throw new DamagedDataException(ex);
            }

            var index = -1;
            while (true)
            {
                bool moved;
                try
                {
                    moved = format == ArchiveFormat.SevenZip
                        ? reader.MoveToNextEntry()
                        : SharpArchiveAccess.MoveToNextTarEntry(reader);
                }
                catch (Exception ex) when (decrypting && anyEncrypted && SevenZipEncryption.IsWrongOrDamaged(ex))
                {
                    // 塊を読み進められない。どの項目とは言えず、パスワードの間違いと壊れも見分けられない (#365)
                    throw new WrongPasswordOrDamagedException(ex);
                }
                catch (Exception ex) when (IsDamageOnOpen(ex))
                {
                    throw new DamagedDataException(ex);
                }

                if (!moved)
                {
                    break;
                }

                index++;
                cancellationToken.ThrowIfCancellationRequested();

                var entry = reader.Entry;
                if (entry.IsDirectory || entry.Key is not { } key)
                {
                    continue;
                }

                // tar は CRC を持たない。7z の CRC の無いファイルも、照合せずに読む。
                // tar のリンクは指す先を見出しに持つので、中身からは読まない (#391)
                // 一覧の番号が引けなければ -1 にし、リンクの指す先は確かめられないとする
                var number = numbers is null ? index : numbers.GetValueOrDefault(entry, -1);

                // パスワードで復号して読む項目は、読めなかったときの例外を 1 つの型にそろえる (#365)
                var encrypted = decrypting && entry.IsEncrypted;
                IReader current = reader;
                Func<Stream> read = format == ArchiveFormat.SevenZip
                    ? () => OrderedEntryStream.OpenSevenZip(current)
                    : current.OpenEntryStream;
                var open = encrypted ? () => SevenZipEncryption.OpenWatched(read) : read;

                visit(new ContentItem(
                    ArchiveTreeBuilder.Trim(key), Math.Max(0, entry.Size), SharpArchiveAccess.SevenZipCrc(entry, folderCrcs),
                    entry.IsEncrypted && password is null, open, number,
                    format == ArchiveFormat.SevenZip && ArchiveLinks.SevenZipKind(entry) == SevenZipLink.Symbolic,
                    encrypted) { CannotTellDamage = encrypted });
            }
        }
        finally
        {
            reader?.Dispose();
            archive?.Dispose();
            file?.Dispose();
        }
    }
}
