using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Unicode;
using Expzip.Archives;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Inspection;

/// <summary>
/// ZIP の Info-ZIP Unicode パス追加欄 (0x7075) を検査する (#394)。
/// </summary>
/// <remarks>
/// <para>
/// Expzip は一覧・展開でふつうの名前だけを使うが、0x7075 欄を優先して展開するソフトがある。
/// 中央ディレクトリ (CDH) とローカルヘッダー (LFH) の双方にある 0x7075 ブロックを全件走査し、
/// ふつうの名前と異なる場合・形式や CRC が不正な場合に警告する。さらに異なる名前に対しては
/// <see cref="SafetyInspector"/> と同じ基準で書庫外パス・予約名・BiDi 偽装・実行拡張子も検査する。
/// </para>
/// </remarks>
internal static class ZipUnicodePathInspector
{
    private const uint CentralHeaderSignature = 0x02014b50;
    private const uint LocalHeaderSignature = 0x04034b50;
    private const ushort Zip64ExtraId = 0x0001;
    private const ushort UnicodePathExtraId = 0x7075;
    private const ushort Utf8Flag = 0x0800;
    private const int CentralHeaderFixedLength = 46;
    private const int LocalHeaderFixedLength = 30;

    public static void Inspect(InspectionContext context)
    {
        Stream? stream;
        ZipPrefix.CentralDirectoryInfo info;
        try
        {
            stream = ZipPrefix.OpenForCentralDirectory(context.ArchivePath, out info);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            context.Findings.Add(InspectionIssue.Unreadable, string.Empty, Strings.Reason(ex));
            return;
        }

        if (stream is null)
        {
            if (info.State == ZipDirectories.Split)
            {
                context.ReportSplitDirectory();
            }

            return;
        }

        using (stream)
        {
            try
            {
                InspectDirectory(context, stream, info);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                context.Findings.Add(InspectionIssue.Unreadable, string.Empty, Strings.Reason(ex));
            }
        }
    }

    private static void InspectDirectory(InspectionContext context, Stream stream, ZipPrefix.CentralDirectoryInfo info)
    {
        if (info.Offset < 0 || info.Size < 0 || info.Entries < 0 || info.Offset > stream.Length - info.Size)
        {
            context.Findings.Add(InspectionIssue.UnicodePathInvalid, string.Empty);
            return;
        }

        var cdhEnd = info.Offset + info.Size;
        var maxEntries = Math.Max(1, ArchiveLimits.MemoryBudget / ArchiveLimits.BytesPerEntry);
        var pos = info.Offset;
        long count = 0;
        var directoryTruncated = false;

        Span<byte> cdhFixed = stackalloc byte[CentralHeaderFixedLength];
        Span<byte> lfhFixed = stackalloc byte[LocalHeaderFixedLength];

        while (pos < cdhEnd && count < maxEntries)
        {
            context.Cancellation.ThrowIfCancellationRequested();

            if (cdhEnd - pos < CentralHeaderFixedLength)
            {
                directoryTruncated = true;
                break;
            }

            stream.Position = pos;
            stream.ReadExactly(cdhFixed);

            if (BinaryPrimitives.ReadUInt32LittleEndian(cdhFixed) != CentralHeaderSignature)
            {
                directoryTruncated = true;
                break;
            }

            var cdhFlags = BinaryPrimitives.ReadUInt16LittleEndian(cdhFixed[8..]);
            var compressedSize32 = BinaryPrimitives.ReadUInt32LittleEndian(cdhFixed[20..]);
            var uncompressedSize32 = BinaryPrimitives.ReadUInt32LittleEndian(cdhFixed[24..]);
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdhFixed[28..]);
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdhFixed[30..]);
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdhFixed[32..]);
            var localOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(cdhFixed[42..]);

            var entryEnd = pos + CentralHeaderFixedLength + nameLen + extraLen + commentLen;
            if (entryEnd > cdhEnd)
            {
                directoryTruncated = true;
                break;
            }

            var cdhNameBytes = nameLen > 0 ? new byte[nameLen] : [];
            if (nameLen > 0)
            {
                stream.ReadExactly(cdhNameBytes);
            }

            var cdhExtraBytes = extraLen > 0 ? new byte[extraLen] : [];
            if (extraLen > 0)
            {
                stream.ReadExactly(cdhExtraBytes);
            }

            var cdhNormalName = DecodeName(cdhNameBytes, cdhFlags, context.Contents.Names.Encoding);
            var target = FormatTarget(context.Contents.Format, cdhNormalName);
            var skipExt = ExecutableExtensionOfNormal(cdhNormalName);

            var reportedInvalid = false;
            HashSet<string>? reportedDiffs = null;
            HashSet<(InspectionIssue Issue, string? Detail)>? reportedSafety = null;

            if (extraLen > 0 && ContainsTag(cdhExtraBytes, UnicodePathExtraId))
            {
                InspectExtra(
                    context,
                    cdhExtraBytes,
                    cdhNameBytes,
                    cdhNormalName,
                    cdhNormalName,
                    target,
                    skipExt,
                    ref reportedInvalid,
                    ref reportedDiffs,
                    ref reportedSafety);
            }

            // ローカルヘッダー (LFH) 側の 0x7075 も確認する。1 件の破損で書庫全体の走査を止めない
            var localOffset = ResolveLocalOffset(localOffset32, uncompressedSize32, compressedSize32, cdhExtraBytes);
            if (localOffset >= 0 && localOffset <= stream.Length - LocalHeaderFixedLength)
            {
                stream.Position = localOffset;
                stream.ReadExactly(lfhFixed);

                if (BinaryPrimitives.ReadUInt32LittleEndian(lfhFixed) == LocalHeaderSignature)
                {
                    var lfhFlags = BinaryPrimitives.ReadUInt16LittleEndian(lfhFixed[6..]);
                    var lfhNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfhFixed[26..]);
                    var lfhExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfhFixed[28..]);

                    if (lfhExtraLen > 0 && localOffset + LocalHeaderFixedLength + lfhNameLen + lfhExtraLen <= stream.Length)
                    {
                        var lfhNameBytes = lfhNameLen > 0 ? new byte[lfhNameLen] : [];
                        if (lfhNameLen > 0)
                        {
                            stream.ReadExactly(lfhNameBytes);
                        }

                        var lfhExtraBytes = new byte[lfhExtraLen];
                        stream.ReadExactly(lfhExtraBytes);

                        if (ContainsTag(lfhExtraBytes, UnicodePathExtraId))
                        {
                            var lfhNormalName = DecodeName(lfhNameBytes, lfhFlags, context.Contents.Names.Encoding);
                            InspectExtra(
                                context,
                                lfhExtraBytes,
                                lfhNameBytes,
                                cdhNormalName,
                                lfhNormalName,
                                target,
                                skipExt,
                                ref reportedInvalid,
                                ref reportedDiffs,
                                ref reportedSafety);
                        }
                    }
                }
            }

            pos = entryEnd;
            count++;
        }

        // エントリ途中で CDH 境界を越えた場合や、終端レコードの件数と一致しない場合は異常として知らせる
        if (directoryTruncated || (count < maxEntries && count != info.Entries))
        {
            context.Findings.Add(InspectionIssue.UnicodePathInvalid, string.Empty);
        }
    }

    private static void InspectExtra(
        InspectionContext context,
        byte[] extra,
        byte[] headerNameBytes,
        string cdhNormalName,
        string headerNormalName,
        string target,
        string? skipExecutableExtension,
        ref bool reportedInvalid,
        ref HashSet<string>? reportedDiffs,
        ref HashSet<(InspectionIssue Issue, string? Detail)>? reportedSafety)
    {
        uint? headerNameCrc = null;
        var at = 0;

        while (at + 4 <= extra.Length)
        {
            var headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra.AsSpan(at));
            var dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra.AsSpan(at + 2));
            at += 4;

            if (headerId != UnicodePathExtraId)
            {
                if (dataSize > extra.Length - at)
                {
                    break;
                }

                at += dataSize;
                continue;
            }

            if (dataSize > extra.Length - at)
            {
                ReportInvalid(context, target, ref reportedInvalid);
                break;
            }

            var data = extra.AsSpan(at, dataSize);
            at += dataSize;

            if (dataSize < 5)
            {
                ReportInvalid(context, target, ref reportedInvalid);
                continue;
            }

            var version = data[0];
            var recordedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
            var nameSlice = data[5..];

            if (nameSlice.Length == 0)
            {
                ReportInvalid(context, target, ref reportedInvalid);
                continue;
            }

            headerNameCrc ??= ComputeCrc32(headerNameBytes);
            var validStructure = version == 1 && recordedCrc == headerNameCrc.Value && Utf8.IsValid(nameSlice);
            if (!validStructure)
            {
                ReportInvalid(context, target, ref reportedInvalid);
            }

            // Version 不一致・CRC 不一致・不正 UTF-8 混入でも、置換デコードで取り出せる名前が通常名と異なるなら
            // 差異報告と安全検査を必ず行う (不正バイト混入で Danger を Warning に下げさせない)
            var unicodeName = Encoding.UTF8.GetString(nameSlice);
            var differs = !string.Equals(unicodeName, cdhNormalName, StringComparison.Ordinal)
                          || !string.Equals(unicodeName, headerNormalName, StringComparison.Ordinal);
            if (!differs)
            {
                continue;
            }

            reportedDiffs ??= new HashSet<string>(StringComparer.Ordinal);
            if (!reportedDiffs.Add(unicodeName))
            {
                continue;
            }

            context.Findings.Add(InspectionIssue.UnicodePathDifferent, target, LinkInspector.Visible(unicodeName));
            reportedSafety ??= [];
            SafetyInspector.InspectExternalName(
                context, target, unicodeName, checkExecutable: true, skipExecutableExtension, reportedSafety);
        }
    }

    private static void ReportInvalid(InspectionContext context, string target, ref bool reportedInvalid)
    {
        if (!reportedInvalid)
        {
            reportedInvalid = true;
            context.Findings.Add(InspectionIssue.UnicodePathInvalid, target);
        }
    }

    /// <summary>拡張フィールド内に指定のタグが存在するか素早く調べる (余計な文字列化を避ける)。</summary>
    private static bool ContainsTag(ReadOnlySpan<byte> extra, ushort tag)
    {
        var at = 0;
        while (at + 4 <= extra.Length)
        {
            var headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra[at..]);
            var dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra[(at + 2)..]);
            at += 4;
            if (headerId == tag)
            {
                return true;
            }

            if (dataSize > extra.Length - at)
            {
                return false;
            }

            at += dataSize;
        }

        return false;
    }

    /// <summary>ローカルヘッダーの開始位置を返す。ZIP64 の場合は 0x0001 拡張フィールドから読む。範囲外は -1。</summary>
    private static long ResolveLocalOffset(
        uint localOffset32, uint uncompressedSize32, uint compressedSize32, ReadOnlySpan<byte> extra)
    {
        if (localOffset32 != uint.MaxValue)
        {
            return localOffset32;
        }

        // APPNOTE 4.5.3: 未圧縮サイズ (8B) → 圧縮サイズ (8B) → ローカルヘッダー相対オフセット (8B) の順で 0xFFFFFFFF の欄だけ並ぶ
        var skip = 0;
        if (uncompressedSize32 == uint.MaxValue)
        {
            skip += 8;
        }

        if (compressedSize32 == uint.MaxValue)
        {
            skip += 8;
        }

        var at = 0;
        while (at + 4 <= extra.Length)
        {
            var headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra[at..]);
            var dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra[(at + 2)..]);
            at += 4;
            if (dataSize > extra.Length - at)
            {
                return -1;
            }

            if (headerId == Zip64ExtraId)
            {
                if (dataSize < skip + 8)
                {
                    return -1;
                }

                var value = BinaryPrimitives.ReadUInt64LittleEndian(extra[(at + skip)..]);
                return value <= (ulong)long.MaxValue ? (long)value : -1;
            }

            at += dataSize;
        }

        return -1;
    }

    private static string DecodeName(byte[] rawBytes, ushort flags, Encoding legacyEncoding)
        => (flags & Utf8Flag) != 0
            ? Encoding.UTF8.GetString(rawBytes)
            : legacyEncoding.GetString(rawBytes);

    private static string FormatTarget(ArchiveFormat format, string cdhNormalName)
    {
        var shown = ArchiveTreeBuilder.Trim(ArchiveFormats.EntryName(format, cdhNormalName));
        return shown.Length > 0 ? shown : LinkInspector.Visible(cdhNormalName);
    }

    private static string? ExecutableExtensionOfNormal(string normalName)
    {
        // 通常名がフォルダー扱い (末尾 /) のときは SafetyInspector が ExecutableExtension を出していないため除外しない
        if (ZipEntryKind.IsFolder(normalName))
        {
            return null;
        }

        var normalized = ArchivePath.Normalize(normalName).TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        var leaf = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        return leaf.Length > 0 && RiskyFileTypes.IsExecutable(leaf) ? RiskyFileTypes.Extension(leaf) : null;
    }

    private static uint ComputeCrc32(byte[] bytes)
    {
        var crc = new Crc32();
        crc.Update(bytes);
        return (uint)crc.Value;
    }
}
