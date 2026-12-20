using System.IO;
using Expzip.Archives;
using ICSharpCode.SharpZipLib.Zip;
using Expzip.Localization;

// 標準ライブラリにも同じ名前の型があるため、こちら側の名前をはっきりさせる
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Expzip.Inspection;

/// <summary>
/// 書庫が壊れていないかを、中身を読まずに分かる範囲で調べる (#54)。
/// </summary>
/// <remarks>
/// CRCの照合だけは書庫を丸ごと読む必要があるため、マルウェア検査 (#56) と
/// 同じ読み出しに相乗りさせてある (<see cref="ContentInspector"/>)。
/// ここで行うのは索引とヘッダの照合まで。
/// </remarks>
internal static class StructureInspector
{
    public static void Inspect(InspectionContext context)
    {
        context.BeginPhase(InspectionPhase.Structure, 0.08);

        CheckDuplicateNames(context);

        if (ArchiveFormats.IsZipBased(context.Contents.Format))
        {
            CheckTail(context);

            // 索引が 2 つある書庫は、照合の部品 (SharpZipLib) が一覧と別の索引を読む。照合の結果は
            // 展開されるものを表さないので、照合せずに知らせる (#396)。開いたときと同じく、今のファイルで確かめる
            if (ZipPrefix.Examine(context.ArchivePath) == ZipDirectories.Split)
            {
                context.ReportSplitDirectory();
                return;
            }

            CheckHeaders(context);
            ZipUnicodePathInspector.Inspect(context);
        }
    }

    /// <summary>
    /// 同じ名前のエントリが2つ以上ないかを調べる。
    /// </summary>
    /// <remarks>
    /// 組み立て済みの一覧から調べるため、形式によらず同じ判定になる。
    /// 展開すると片方がもう片方を上書きするので、後から入れたほうしか残らない。
    /// </remarks>
    private static void CheckDuplicateNames(InspectionContext context)
    {
        void Walk(ArchiveFolder folder)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var file in folder.Files)
            {
                if (!seen.Add(file.Name))
                {
                    context.Findings.Add(InspectionIssue.DuplicateName, file.FullPath);
                }
            }

            foreach (var child in folder.Folders)
            {
                Walk(child);
            }
        }

        Walk(context.Contents.Root);
    }

    /// <summary>書庫の末尾を調べる (#54)。</summary>
    private static void CheckTail(InspectionContext context)
    {
        var tail = ZipTail.Read(context.ArchivePath);

        if (!tail.Found)
        {
            // 一覧は読めているのに終端レコードが見つからないのは考えにくいが、
            // 見つからないまま先へ進むと後続の判定が意味を持たない
            context.Findings.Add(InspectionIssue.Truncated, string.Empty);
            return;
        }

        if (tail.CentralDirectoryTruncated)
        {
            context.Findings.Add(InspectionIssue.Truncated, string.Empty);
        }

        if (tail.TrailingBytes > 0)
        {
            context.Findings.Add(
                InspectionIssue.TrailingData, string.Empty, tail.TrailingBytes.ToString("N0"));
        }
    }

    /// <summary>
    /// 中央ディレクトリとローカルヘッダの食い違い、対応していない圧縮方式を調べる (#54)。
    /// </summary>
    /// <remarks>
    /// 照合そのものは SharpZipLib の <c>TestArchive</c> に任せる。名前・大きさ・CRC・
    /// 圧縮方式を1件ずつ突き合わせる処理で、手で書き起こしても同じものにしかならない。
    /// 中身は読ませない (第1引数が false)。読むのは <see cref="ContentInspector"/> の
    /// 1回だけにして、書庫を二度なめないようにする。
    /// </remarks>
    private static void CheckHeaders(InspectionContext context)
    {
        try
        {
            // 自己解凍書庫は先頭にプログラムが付いている。その分を隠して渡す (#32)
            using var zip = new SharpZipFile(ZipPrefix.Open(context.ArchivePath), leaveOpen: false)
            {
                // 名前は一覧と同じ読み方で読む (#335)
                StringCodec = StringCodec.FromEncoding(context.Contents.Names.Encoding),
            };

            var total = Math.Max(1, zip.Count);
            var done = 0L;

            zip.TestArchive(false, TestStrategy.FindAllErrors, (status, message) =>
            {
                // TestArchive は中断の仕組みを持たない。ここから抜けるしかない
                context.Cancellation.ThrowIfCancellationRequested();

                var name = status.Entry?.Name ?? string.Empty;

                // 画面に出すのは一覧と同じ名前。MSIX では元の名前に戻す (#182)
                var shown = ArchiveFormats.EntryName(context.Contents.Format, name);

                if (status.Operation == TestOperation.EntryComplete)
                {
                    context.Advance(++done / (double)total, shown);
                }

                // 名前そのものが Windows で使えない項目も、ここでは食い違いとして
                // 上がってくる。中身は同じことを安全性の検査 (#55) が拾うため、
                // 二重に報告しない
                if (message is null || !ZipNameTransform.IsValidName(name))
                {
                    return;
                }

                var kind = HeaderMismatchReasons.Classify(message);

                // 名前がファイルでも、属性がフォルダーなら SharpZipLib はフォルダーとして照合し、
                // 中身があると食い違いと見なす。Expzip はファイルとして扱うので当てはまらない。
                // 別の事柄として CheckFolderAttributes で出す (#268)
                if (kind == HeaderMismatchKind.FolderWithData && !ZipEntryKind.IsFolder(name))
                {
                    return;
                }

                // SharpZipLib の英語の文は出さない。種類だけを渡す (#268)
                context.Findings.Add(
                    InspectionIssue.HeaderMismatch, ArchiveTreeBuilder.Trim(shown), kind?.ToString());
            });

            CheckFolderAttributes(context, zip);
            CheckCompressionMethods(context, zip);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ZipException or IOException or UnauthorizedAccessException
                                   or InvalidDataException or NotSupportedException)
        {
            context.Findings.Add(InspectionIssue.Unreadable, string.Empty, Strings.Reason(ex));
        }
    }

    /// <summary>
    /// 名前はファイルなのに、属性にフォルダーの印が付いたエントリを拾う (#268)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Expzip はファイルとして一覧に出し、展開も検査もする (#266)。ただ、属性で
    /// フォルダーかを決めるソフトでは中身が読み飛ばされるので、中身があれば知らせる。
    /// </para>
    /// <para>
    /// <c>TestArchive</c> はこのエントリをフォルダーとして照合し、「フォルダーなのに中身がある」で
    /// 止まる。その後ろにある大きさの照合まで進まないので、ここで補う。<c>GetInputStream</c> は
    /// 開くときに、フォルダーの照合を含まない形で項目のヘッダーを確かめ、大きさも比べる。
    /// 中身は読まない。
    /// </para>
    /// </remarks>
    private static void CheckFolderAttributes(InspectionContext context, SharpZipFile zip)
    {
        foreach (ZipEntry entry in zip)
        {
            if (!entry.IsDirectory || ZipEntryKind.IsFolder(entry) || !ZipNameTransform.IsValidName(entry.Name))
            {
                continue;
            }

            var shown = ArchiveTreeBuilder.Trim(ArchiveFormats.EntryName(context.Contents.Format, entry.Name));

            if (entry.Size > 0)
            {
                context.Findings.Add(InspectionIssue.FolderAttribute, shown);
            }

            try
            {
                using var _ = zip.GetInputStream(entry);
            }
            catch (ZipException ex)
            {
                // パスワードが無い、方式に対応していないなど、ヘッダーと関係のない理由でも
                // 開けないことがある。それは別の検査が扱うので、大きさの食い違いだけを拾う
                if (HeaderMismatchReasons.Classify(ex.Message) == HeaderMismatchKind.Size)
                {
                    context.Findings.Add(
                        InspectionIssue.HeaderMismatch, shown, nameof(HeaderMismatchKind.Size));
                }
            }
        }
    }

    /// <summary>取り出せない圧縮方式で入っているエントリを拾う (#54)。</summary>
    /// <remarks>
    /// 使っているライブラリが扱えないだけの方式もある (LZMA、PPMd、Deflate64 など)。
    /// それらは開き直せば読めるため、指摘しない。読めないものだけを挙げる (#66)。
    /// </remarks>
    private static void CheckCompressionMethods(InspectionContext context, SharpZipFile zip)
    {
        using var fallback = new ZipMethodFallback(context.ArchivePath, context.Contents.Names, context.Password);

        foreach (ZipEntry entry in zip)
        {
            if (ZipEntryKind.IsFolder(entry) || entry.CanDecompress)
            {
                continue;
            }

            using var opened = fallback.TryOpen(entry.Name, out var failure, (int)entry.ZipFileIndex);

            // 開き直しても読めなかったもの (パスワードが合わない、壊れているなど) は、方式の問題ではない。
            // 中身の検査のほうで、読めなかった項目として理由と一緒に出る (#438)
            if (opened is not null || failure is not null)
            {
                continue;
            }

            context.Findings.Add(
                InspectionIssue.UnsupportedMethod,
                ArchiveTreeBuilder.Trim(ArchiveFormats.EntryName(context.Contents.Format, entry.Name)),
                entry.CompressionMethod.ToString());
        }
    }
}
