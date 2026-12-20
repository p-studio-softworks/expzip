using System.IO;
using System.IO.Compression;
using System.Text;

namespace Expzip.Archives;

/// <summary>書庫の読み込みの進捗。</summary>
/// <param name="DoneEntries">組み立て済みのエントリ数。</param>
/// <param name="TotalEntries">書庫に入っているエントリの総数。</param>
/// <param name="Share">
/// 件数で数えられないときの、読み終えた割合 (0〜1)。単体の圧縮ファイル (#256) は
/// 中身が 1 個だけで、伸長に時間がかかるため。
/// </param>
internal readonly record struct OpenProgress(int DoneEntries, int TotalEntries, double? Share = null)
{
    /// <summary>0〜100 の進捗率。</summary>
    public double Percent => Share is { } share
        ? share * 100.0
        : TotalEntries <= 0 ? 100 : (double)DoneEntries / TotalEntries * 100.0;
}

/// <summary>ZIP書庫を読み込み、フォルダ階層に組み立てる。</summary>
internal static class ZipArchiveReader
{
    /// <summary>ZIP書庫を開いて内容を読み取る。</summary>
    /// <param name="path">書庫ファイルのパス。</param>
    /// <param name="names">名前の読み方 (#335)。</param>
    /// <param name="progress">進捗の通知先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="format">中身が ZIP の形式のどれとして開くか (#182)。</param>
    /// <remarks>
    /// 中断できるのはエントリを組み立てる段階から。その手前の中央ディレクトリの
    /// 読み取りは <see cref="ZipArchive"/> の内部で一息に行われるため割り込めない。
    /// 30万エントリでこの部分が約0.3秒 (#14)。
    /// </remarks>
    /// <exception cref="InvalidDataException">書庫として解釈できない場合。</exception>
    /// <exception cref="IOException">ファイルを読めない場合。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static ArchiveContents Open(
        string path,
        NameReading names,
        IProgress<OpenProgress>? progress = null,
        CancellationToken cancellationToken = default,
        ArchiveFormat format = ArchiveFormat.Zip)
    {
        var builder = new ArchiveTreeBuilder(path);

        // 暗号化されているかを先に調べる (#20)。
        // 「開いてみて駄目なら暗号化」では旧方式 (ZipCrypto) を見逃す。あちらは
        // 圧縮方式が変わらないため開けてしまい、復号されない中身がそのまま出てくる。
        // 中央ディレクトリをもう一度なめる費用を払ってでも、確実に見分ける。
        // 索引が 2 つある書庫では SharpZipLib が別の索引を読むので、暗号化されていないとして扱い、パスワードを求めない (#396)
        var encryption = ZipEncryption.Inspect(path);

        // どのエントリが保護されているかを名前で引き当てるのは、
        // 一部だけが暗号化された書庫のときだけ (#20)
        var encryptedNames = encryption.IsPartial
            ? ZipEncryption.CollectEncryptedNames(path, names)
            : null;

        // 選び直すときの候補のために、UTF-8 の印の無い名前のバイト列を、読むついでに覚えておく (#335)。
        // もう 1 回読み直すと、#294 の守り (項目の数の上限など) の外で読むことになる
        var recorder = new NameBytesRecorder(names.Encoding);

        // 自己解凍書庫は先頭にプログラムが付いている。その分を隠して渡す (#32)。
        // 索引が 2 つある書庫も一覧は見せる。一覧は展開と同じ .NET の部品で読む (#396)
        using var stream = ZipPrefix.OpenForListing(path, out var split);

        // 先頭にずれのある書庫は、先頭が局所ヘッダーの署名で始まっていても自己解凍書庫として扱い、書き換えない。
        // 書き換えの部品は先頭を隠さずに読むので、ZIP64 では一覧と別の目録を読む (#396)
        var prefixed = stream is OffsetStream;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, recorder);

        var entries = zip.Entries;

        // 進捗通知が多すぎるとUI側が詰まるため、1%刻みに間引く
        var reportStep = Math.Max(1, entries.Count / 100);
        var done = 0;
        var links = 0;
        var linkTable = new Dictionary<string, ListedLink>();
        var sequence = new SequenceBuilder();

        foreach (var entry in entries)
        {
            if (++done % reportStep == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new OpenProgress(done, entries.Count));
            }

            var name = ArchiveFormats.EntryName(format, entry.FullName);

            // 末尾が区切り文字のエントリはフォルダそのものを表す。
            // 書庫検査やハッシュ値も同じ判定で読む (#266)
            if (ZipEntryKind.IsFolder(name))
            {
                builder.AddFolder(name, ReadLastWriteTime(entry));
                // フォルダーの印が付いたリンクも、検査とリンク配下拒否のために Sequence へ記録する (#402)
                ListedLink? folderLink = ZipLinks.IsLink(entry.ExternalAttributes)
                    ? new ListedLink(RarLinkKind.UnixSymbolicLink, null, null, Unsupported: true)
                    : null;
                if (folderLink is not null)
                {
                    links++;
                }

                sequence.Add(done - 1, name, folder: true, folderLink);
                continue;
            }

            // .NET の ZipArchive は作った OS を見せないので、外部属性だけで見る (#366)
            if (ZipLinks.IsLink(entry.ExternalAttributes))
            {
                links++;

                // 指す先は中身にあるので、開くときに読む (#367)
                var link = new ListedLink(RarLinkKind.UnixSymbolicLink, null, null);
                linkTable[name] = link;
                sequence.Add(done - 1, name, folder: false, link);
            }
            else
            {
                // 同じ名前の項目が後ろにあれば、そちらが残る
                linkTable.Remove(name);
                sequence.Add(done - 1, name, folder: false);
            }

            builder.AddFile(
                name,
                entry.Length,
                entry.CompressedLength,
                compressedLengthKnown: true,
                ReadLastWriteTime(entry),
                isEncrypted: encryption.IsEncrypted
                             && (encryptedNames is null
                                 || encryptedNames.Contains(ArchiveTreeBuilder.Trim(entry.FullName))));
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new OpenProgress(entries.Count, entries.Count));

        var contents = builder.Build(
            path, format,
            hasEncryptedEntries: encryption.IsEncrypted,
            requiresPassword: encryption.IsEncrypted,
            usesAes: encryption.UsesAes,
            isSelfExtracting: prefixed || ZipPrefix.HasPrefix(path),
            comment: ZipComment.Read(path, names));
        contents.Names = names;
        contents.HasSplitDirectory = split;
        contents.LegacyNameBytes = recorder.Recorded;
        contents.LinkCount = links;
        contents.Links = linkTable;
        contents.Sequence = sequence.Build();
        return contents;
    }

    /// <summary>
    /// 最終更新日時を読む。書庫によっては範囲外の日付が入っており、
    /// <see cref="ZipArchiveEntry.LastWriteTime"/> が例外を投げることがある。
    /// </summary>
    private static DateTime ReadLastWriteTime(ZipArchiveEntry entry)
    {
        try
        {
            return entry.LastWriteTime.LocalDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return default;
        }
    }
}
