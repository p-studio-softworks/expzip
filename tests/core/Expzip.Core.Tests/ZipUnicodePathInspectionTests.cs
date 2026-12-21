using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using ICSharpCode.SharpZipLib.Checksum;
using SharpCompress.Compressors.BZip2;

namespace Expzip.Tests;

/// <summary>
/// ZIP の Info-ZIP Unicode パス追加欄 (0x7075) の検査 (#394)。
/// 設計の確認 (#394 の係のノート) で挙がった攻撃見本を先に揃えて確かめる。
/// </summary>
public sealed class ZipUnicodePathInspectionTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    private static IReadOnlyList<InspectionFinding> Inspect(string archive, NameReading? names = null, string? password = null)
    {
        var contents = ArchiveReader.Open(archive, names ?? NameReading.Default, null, CancellationToken.None);
        var report = ArchiveInspector.Inspect(contents, password);
        Assert.False(report.Cancelled);
        return report.Findings;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = new Crc32();
        crc.Update(bytes.ToArray());
        return (uint)crc.Value;
    }

    /// <summary>0x7075 の拡張フィールドブロック (HeaderId + Size + Version + NameCRC32 + UnicodeName) を組み立てる。</summary>
    private static byte[] MakeUnicodeExtra(
        byte[] unicodeNameBytes,
        uint nameCrc32,
        byte version = 1)
    {
        var dataLen = 1 + 4 + unicodeNameBytes.Length;
        var block = new byte[4 + dataLen];
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(0), 0x7075);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2), (ushort)dataLen);
        block[4] = version;
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(5), nameCrc32);
        unicodeNameBytes.CopyTo(block, 9);
        return block;
    }

    private static byte[] MakeUnicodeExtra(string unicodeName, ReadOnlySpan<byte> headerNameBytes, byte version = 1)
        => MakeUnicodeExtra(Encoding.UTF8.GetBytes(unicodeName), ComputeCrc32(headerNameBytes), version);

    /// <summary>
    /// 生の ZIP を 1 バイト単位で組み立てる。CDH / LFH それぞれに任意のファイル名バイト列・フラグ・拡張領域を入れられる。
    /// </summary>
    private sealed class RawZipBuilder
    {
        private sealed record RawEntry(
            byte[] CdhName,
            byte[] LfhName,
            byte[] Content,
            byte[] CompressedContent,
            ushort CdhFlags,
            ushort LfhFlags,
            byte[] CdhExtra,
            byte[] LfhExtra,
            uint ExternalAttributes,
            byte[] CdhComment,
            ushort CompressionMethod);

        private readonly List<RawEntry> _entries = [];

        public RawZipBuilder Add(
            string name,
            string content = "hello",
            byte[]? cdhExtra = null,
            byte[]? lfhExtra = null,
            bool utf8Flag = false,
            Encoding? nameEncoding = null,
            string? lfhNameOverride = null,
            uint externalAttributes = 0x20,
            byte[]? cdhComment = null)
        {
            var enc = nameEncoding ?? Encoding.UTF8;
            var cdhNameBytes = enc.GetBytes(name);
            var lfhNameBytes = enc.GetBytes(lfhNameOverride ?? name);
            var data = Encoding.UTF8.GetBytes(content);
            ushort flags = utf8Flag ? (ushort)0x0800 : (ushort)0;
            _entries.Add(new RawEntry(
                cdhNameBytes,
                lfhNameBytes,
                data,
                data,
                flags,
                flags,
                cdhExtra ?? [],
                lfhExtra ?? [],
                externalAttributes,
                cdhComment ?? [],
                0));
            return this;
        }

        public RawZipBuilder AddRaw(
            byte[] cdhName,
            byte[] content,
            ushort flags = 0,
            byte[]? cdhExtra = null,
            byte[]? lfhExtra = null,
            byte[]? lfhName = null,
            uint externalAttributes = 0x20,
            byte[]? cdhComment = null,
            byte[]? compressedContent = null,
            ushort compressionMethod = 0)
        {
            _entries.Add(new RawEntry(
                cdhName,
                lfhName ?? cdhName,
                content,
                compressedContent ?? content,
                flags,
                flags,
                cdhExtra ?? [],
                lfhExtra ?? [],
                externalAttributes,
                cdhComment ?? [],
                compressionMethod));
            return this;
        }

        /// <param name="recordedEntries">終端レコードに書く項目の数。省くと実際の数。</param>
        public string Save(string path, byte[]? prefix = null, bool forceZip64 = false, int? recordedEntries = null)
        {
            using var ms = new MemoryStream();
            if (prefix is { Length: > 0 })
            {
                ms.Write(prefix);
            }

            var zipStart = ms.Position;
            var offsets = new List<long>();

            Span<byte> lfh = stackalloc byte[30];
            foreach (var e in _entries)
            {
                offsets.Add(ms.Position - zipStart);
                var crc = ComputeCrc32(e.Content);

                lfh.Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(lfh[0..], 0x04034b50);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[4..], 20);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[6..], e.LfhFlags);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[8..], e.CompressionMethod);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[10..], 0);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[12..], 0x5421);
                BinaryPrimitives.WriteUInt32LittleEndian(lfh[14..], crc);
                BinaryPrimitives.WriteUInt32LittleEndian(lfh[18..], (uint)e.CompressedContent.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(lfh[22..], (uint)e.Content.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[26..], (ushort)e.LfhName.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[28..], (ushort)e.LfhExtra.Length);
                ms.Write(lfh);
                ms.Write(e.LfhName);
                ms.Write(e.LfhExtra);
                ms.Write(e.CompressedContent);
            }

            var cdStart = ms.Position - zipStart;
            Span<byte> cdh = stackalloc byte[46];
            for (var i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                var crc = ComputeCrc32(e.Content);
                var cdhExtra = e.CdhExtra;
                uint offsetField = (uint)offsets[i];

                if (forceZip64)
                {
                    // ZIP64 拡張フィールド (0x0001) に Relative Header Offset を入れ、CDH 側を 0xFFFFFFFF にする
                    var zip64Block = new byte[4 + 8];
                    BinaryPrimitives.WriteUInt16LittleEndian(zip64Block.AsSpan(0), 0x0001);
                    BinaryPrimitives.WriteUInt16LittleEndian(zip64Block.AsSpan(2), 8);
                    BinaryPrimitives.WriteUInt64LittleEndian(zip64Block.AsSpan(4), (ulong)offsets[i]);
                    cdhExtra = [.. zip64Block, .. cdhExtra];
                    offsetField = uint.MaxValue;
                }

                cdh.Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[0..], 0x02014b50);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[4..], forceZip64 ? (ushort)45 : (ushort)20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[6..], forceZip64 ? (ushort)45 : (ushort)20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[8..], e.CdhFlags);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[10..], e.CompressionMethod);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[12..], 0);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[14..], 0x5421);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[16..], crc);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[20..], (uint)e.CompressedContent.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[24..], (uint)e.Content.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[28..], (ushort)e.CdhName.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[30..], (ushort)cdhExtra.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[32..], (ushort)e.CdhComment.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[34..], 0);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh[36..], 0);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[38..], e.ExternalAttributes);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh[42..], offsetField);
                ms.Write(cdh);
                ms.Write(e.CdhName);
                ms.Write(cdhExtra);
                ms.Write(e.CdhComment);
            }

            var cdSize = (ms.Position - zipStart) - cdStart;

            if (forceZip64)
            {
                var zip64EocdPos = ms.Position - zipStart;
                Span<byte> z64 = stackalloc byte[56];
                BinaryPrimitives.WriteUInt32LittleEndian(z64[0..], 0x06064b50);
                BinaryPrimitives.WriteUInt64LittleEndian(z64[4..], 44);
                BinaryPrimitives.WriteUInt16LittleEndian(z64[12..], 45);
                BinaryPrimitives.WriteUInt16LittleEndian(z64[14..], 45);
                BinaryPrimitives.WriteUInt32LittleEndian(z64[16..], 0);
                BinaryPrimitives.WriteUInt32LittleEndian(z64[20..], 0);
                BinaryPrimitives.WriteUInt64LittleEndian(z64[24..], (ulong)_entries.Count);
                BinaryPrimitives.WriteUInt64LittleEndian(z64[32..], (ulong)_entries.Count);
                BinaryPrimitives.WriteUInt64LittleEndian(z64[40..], (ulong)cdSize);
                BinaryPrimitives.WriteUInt64LittleEndian(z64[48..], (ulong)cdStart);
                ms.Write(z64);

                Span<byte> loc = stackalloc byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(loc[0..], 0x07064b50);
                BinaryPrimitives.WriteUInt32LittleEndian(loc[4..], 0);
                BinaryPrimitives.WriteUInt64LittleEndian(loc[8..], (ulong)zip64EocdPos);
                BinaryPrimitives.WriteUInt32LittleEndian(loc[16..], 1);
                ms.Write(loc);
            }

            Span<byte> eocd = stackalloc byte[22];
            BinaryPrimitives.WriteUInt32LittleEndian(eocd[0..], 0x06054b50);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd[4..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd[6..], 0);
            var recorded = recordedEntries ?? _entries.Count;
            BinaryPrimitives.WriteUInt16LittleEndian(eocd[8..], forceZip64 ? ushort.MaxValue : (ushort)recorded);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd[10..], forceZip64 ? ushort.MaxValue : (ushort)recorded);
            BinaryPrimitives.WriteUInt32LittleEndian(eocd[12..], forceZip64 ? uint.MaxValue : (uint)cdSize);
            BinaryPrimitives.WriteUInt32LittleEndian(eocd[16..], forceZip64 ? uint.MaxValue : (uint)cdStart);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd[20..], 0);
            ms.Write(eocd);

            File.WriteAllBytes(path, ms.ToArray());
            return path;
        }
    }

    // ------------------------------------------------------------------ 正常な書庫で誤検知しない

    [Fact]
    public void 通常の名前と一致する0x7075では警告を出さない_UTF8()
    {
        var nameBytes = Encoding.UTF8.GetBytes("docs/報告書.txt");
        var extra = MakeUnicodeExtra("docs/報告書.txt", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "OK"u8.ToArray(), flags: 0x0800, cdhExtra: extra, lfhExtra: extra)
            .Save(_place.PathOf("ok-utf8.zip"));

        var findings = Inspect(path);

        Assert.DoesNotContain(findings, f => f.Issue is InspectionIssue.UnicodePathDifferent or InspectionIssue.UnicodePathInvalid);
    }

    [Fact]
    public void CP932の通常名と一致する0x7075では誤検知しない()
    {
        var cp932 = Encoding.GetEncoding(932);
        var nameBytes = cp932.GetBytes("資料/日本語.txt");
        var extra = MakeUnicodeExtra("資料/日本語.txt", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "OK"u8.ToArray(), flags: 0, cdhExtra: extra, lfhExtra: extra)
            .Save(_place.PathOf("ok-cp932.zip"));

        var findings = Inspect(path);

        Assert.DoesNotContain(findings, f => f.Issue is InspectionIssue.UnicodePathDifferent or InspectionIssue.UnicodePathInvalid);
    }

    // ------------------------------------------------------------------ CDH / LFH の差異と安全検査

    [Fact]
    public void CDHの0x7075が書庫外パスなら差異と危険なパスを報告する()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var extra = MakeUnicodeExtra("../../evil.txt", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "EVIL"u8.ToArray(), cdhExtra: extra, lfhExtra: extra)
            .Save(_place.PathOf("cdh-escape.zip"));

        var findings = Inspect(path);

        // CDH と LFH に同じ差異があっても、同じ差異名は重複報告しない
        var diff = Assert.Single(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt");
        Assert.Equal("../../evil.txt", diff.Detail);
        Assert.Contains(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
        Assert.Equal(InspectionSeverity.Danger, InspectionIssues.SeverityOf(InspectionIssue.EscapingPath));
    }

    [Fact]
    public void LFHだけに書庫外パスの0x7075があっても検出する()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var lfhExtra = MakeUnicodeExtra("../../lfh-evil.txt", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "EVIL"u8.ToArray(), lfhExtra: lfhExtra)
            .Save(_place.PathOf("lfh-only.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt" && f.Detail == "../../lfh-evil.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
    }

    [Fact]
    public void CDHとLFHの0x7075が別の差異名なら両方報告する()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var cdhExtra = MakeUnicodeExtra("b.txt", nameBytes);
        var lfhExtra = MakeUnicodeExtra("c.txt", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "DATA"u8.ToArray(), cdhExtra: cdhExtra, lfhExtra: lfhExtra)
            .Save(_place.PathOf("cdh-lfh-diff.zip"));

        var diffs = Inspect(path).Where(f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt").ToList();

        Assert.Equal(2, diffs.Count);
        Assert.Contains(diffs, d => d.Detail == "b.txt");
        Assert.Contains(diffs, d => d.Detail == "c.txt");
    }

    [Theory]
    [InlineData(@"C:\Windows\win.ini", nameof(InspectionIssue.EscapingPath))]
    [InlineData("/etc/passwd", nameof(InspectionIssue.SuspiciousPath))]
    [InlineData("a/b/../c.txt", nameof(InspectionIssue.SuspiciousPath))]
    [InlineData(@"dir\CON.txt", nameof(InspectionIssue.ReservedName))]
    [InlineData(@"dir\name ", nameof(InspectionIssue.TrailingSpaceOrDot))]
    [InlineData("dir/name.", nameof(InspectionIssue.TrailingSpaceOrDot))]
    [InlineData("dir/a\0b.txt", nameof(InspectionIssue.EscapingPath))]
    [InlineData("dir/a\nb.txt", nameof(InspectionIssue.ControlCharacter))]
    [InlineData("dir/a*b.txt", nameof(InspectionIssue.InvalidCharacter))]
    [InlineData("report\u202Efdp.exe", nameof(InspectionIssue.BidiOverride))]
    [InlineData("setup.exe", nameof(InspectionIssue.ExecutableExtension))]
    [InlineData("disk.iso", nameof(InspectionIssue.DiskImageExtension))]
    [InlineData("help.chm", nameof(InspectionIssue.HelpExtension))]
    public void 追加欄側の名前にも安全検査を適用する(string unicodeName, string expectedIssueName)
    {
        var expectedIssue = Enum.Parse<InspectionIssue>(expectedIssueName);
        var nameBytes = "safe.txt"u8.ToArray();
        var extra = MakeUnicodeExtra(unicodeName, nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "DATA"u8.ToArray(), cdhExtra: extra)
            .Save(_place.PathOf("safety.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "safe.txt");
        Assert.Contains(findings, f => f.Issue == expectedIssue && f.Target == "safe.txt");
    }

    [Fact]
    public void BiDi文字を含む0x7075の補足は見える形にエスケープする()
    {
        var nameBytes = "safe.txt"u8.ToArray();
        var extra = MakeUnicodeExtra("doc\u202Etxt.exe", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "DATA"u8.ToArray(), cdhExtra: extra)
            .Save(_place.PathOf("bidi.zip"));

        var diff = Assert.Single(Inspect(path), f => f.Issue == InspectionIssue.UnicodePathDifferent);
        Assert.Contains("U+202E", diff.Detail);
        Assert.DoesNotContain('\u202E', diff.Detail!);
    }

    [Fact]
    public void フォルダー通常名から実行ファイル名への0x7075でもExecutableExtensionを報告する()
    {
        // セキュリティ設計確認 1-5: 通常名 evil.exe/ はフォルダー扱いのため SafetyInspector が ExecutableExtension を出さない
        var nameBytes = "evil.exe/"u8.ToArray();
        var extra = MakeUnicodeExtra("evil.exe", nameBytes);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, [], cdhExtra: extra, externalAttributes: 0x10)
            .Save(_place.PathOf("folder-to-exe.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent);
        Assert.Contains(findings, f => f.Issue == InspectionIssue.ExecutableExtension);
    }

    // ------------------------------------------------------------------ 細工・破損パターン

    [Fact]
    public void CRC不一致の0x7075は不正報告と同時に危険なパスの安全検査も行う()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var extra = MakeUnicodeExtra("../../evil.txt"u8.ToArray(), nameCrc32: 0xDEADBEEF);
        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "EVIL"u8.ToArray(), cdhExtra: extra)
            .Save(_place.PathOf("bad-crc.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathInvalid && f.Target == "a.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
    }

    [Fact]
    public void 不正UTF8バイト混入や非Version1でも危険なパスが注意だけに下がらない()
    {
        // セキュリティ設計確認 1-3: 末尾に不正 UTF-8 (0xFF) を混ぜたり Version=2 に変えても Danger が落ちないこと
        var nameBytes = "a.txt"u8.ToArray();
        byte[] badUtf8Name = [.. "../../evil"u8, 0xFF, .. ".txt"u8];
        var badUtf8Extra = MakeUnicodeExtra(badUtf8Name, ComputeCrc32(nameBytes), version: 1);
        var badVerExtra = MakeUnicodeExtra("doc\u202Etxt.exe"u8.ToArray(), ComputeCrc32(nameBytes), version: 2);

        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), cdhExtra: badUtf8Extra)
            .AddRaw("b.txt"u8.ToArray(), "B"u8.ToArray(), cdhExtra: badVerExtra)
            .Save(_place.PathOf("downgrade.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathInvalid && f.Target == "a.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathInvalid && f.Target == "b.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.BidiOverride && f.Target == "b.txt");
    }

    [Theory]
    [InlineData("short")]
    [InlineData("empty")]
    [InlineData("truncated")]
    public void 不正長さや空名前の0x7075はUnicodePathInvalidとして報告する(string kind)
    {
        var nameBytes = "a.txt"u8.ToArray();
        byte[] extra = kind switch
        {
            "short" => [0x75, 0x70, 0x03, 0x00, 0x01, 0x00, 0x00], // dataSize = 3 (< 5)
            "empty" => MakeUnicodeExtra([], ComputeCrc32(nameBytes)), // dataSize = 5 (空名前)
            _ => [0x75, 0x70, 0x20, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00], // dataSize=32 なのに途中で切れ
        };

        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), cdhExtra: extra)
            .Save(_place.PathOf($"malformed-{kind}.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathInvalid && f.Target == "a.txt");
    }

    [Fact]
    public void 同一ヘッダーに複数の0x7075ブロックがあっても2個目以降を見逃さない()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var first = MakeUnicodeExtra("a.txt", nameBytes);
        var second = MakeUnicodeExtra("../../second.txt", nameBytes);
        byte[] combined = [.. first, .. second];

        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), cdhExtra: combined)
            .Save(_place.PathOf("multi-7075.zip"));

        var findings = Inspect(path);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Detail == "../../second.txt");
        Assert.Contains(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
    }

    [Fact]
    public void 大量の0x7075ブロックがあっても重複排除され過大に膨らまない()
    {
        // セキュリティ設計確認 1-4: 1 エントリに大量の 0x7075 を詰めても短時間で終わり重複爆発しないこと
        var nameBytes = "a.txt"u8.ToArray();
        var one = MakeUnicodeExtra("../../x", nameBytes);
        using var ms = new MemoryStream();
        while (ms.Length + one.Length <= 65000)
        {
            ms.Write(one);
        }

        var path = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), cdhExtra: ms.ToArray())
            .Save(_place.PathOf("flood.zip"));

        var findings = Inspect(path);

        Assert.Single(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt");
        Assert.Single(findings, f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
    }

    [Fact]
    public void 終端レコードの項目の数と中央ディレクトリの数が合わなければUnicodePathInvalidとして報告する()
    {
        // セキュリティ設計確認 1-2: 記録された数と中央ディレクトリの項目の数が合わない書庫を黙って通さない。
        // 一覧の部品はこの食い違いで開くのを断るので、正しい書庫で一覧を作ってから、検査の前にファイルを差し替える
        RawZipBuilder Build() => new RawZipBuilder()
            .AddRaw("a.txt"u8.ToArray(), "A"u8.ToArray())
            .AddRaw("b.txt"u8.ToArray(), "B"u8.ToArray());

        var path = Build().Save(_place.PathOf("count-mismatch.zip"));
        var contents = ArchiveReader.Open(path, NameReading.Default, null, CancellationToken.None);
        Build().Save(path, recordedEntries: 1);

        var report = ArchiveInspector.Inspect(contents, null);

        Assert.Contains(report.Findings, f => f.Issue == InspectionIssue.UnicodePathInvalid);
    }

    [Fact]
    public void とても長い名前でも見える形は上限の長さに収まり末尾を残す()
    {
        // セキュリティ設計確認 1-4: 長い 0x7075 の名前でも、表示は先頭と末尾だけを残して短くする
        var shown = LinkInspector.Visible(new string('a', 60000) + "\u202E/../../evil.exe");

        Assert.True(shown.Length <= 201, $"長さ {shown.Length}");
        Assert.Contains("…", shown);
        Assert.EndsWith("U+202E/../../evil.exe", shown);
    }

    [Fact]
    public void 自己解凍ZIPとZIP64でも0x7075を検出する()
    {
        var nameBytes = "a.txt"u8.ToArray();
        var extra = MakeUnicodeExtra("../../sfx-z64.txt", nameBytes);
        var prefix = new byte[512];
        prefix[0] = (byte)'M';
        prefix[1] = (byte)'Z';

        var sfx = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), cdhExtra: extra, lfhExtra: extra)
            .Save(_place.PathOf("sfx.exe"), prefix: prefix);
        var zip64 = new RawZipBuilder()
            .AddRaw(nameBytes, "A"u8.ToArray(), lfhExtra: extra)
            .Save(_place.PathOf("z64.zip"), forceZip64: true);

        Assert.Contains(Inspect(sfx), f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
        Assert.Contains(Inspect(zip64), f => f.Issue == InspectionIssue.EscapingPath && f.Target == "a.txt");
    }

    [Fact]
    public void ZipMethodFallbackは0x7075名に惑わされずCDH順で正しいエントリを開く()
    {
        // セキュリティ設計確認 1-1:
        // エントリ 0 は通常名 a.txt / 0x7075 名 b.txt、エントリ 1 は通常名 b.txt (BZip2、標準 ZipArchive は開けず SharpCompress へフォールバック)
        var bPlain = "RIGHT-FROM-B"u8.ToArray();
        byte[] bCompressed;
        using (var compressed = new MemoryStream())
        {
            using (var bz2 = BZip2Stream.Create(compressed, SharpCompress.Compressors.CompressionMode.Compress, false, leaveOpen: true))
            {
                bz2.Write(bPlain);
            }

            bCompressed = compressed.ToArray();
        }

        var path = new RawZipBuilder()
            .AddRaw(
                "a.txt"u8.ToArray(),
                "WRONG-FROM-A"u8.ToArray(),
                cdhExtra: MakeUnicodeExtra("b.txt", "a.txt"u8),
                lfhExtra: MakeUnicodeExtra("b.txt", "a.txt"u8))
            .AddRaw(
                "b.txt"u8.ToArray(),
                bPlain,
                compressedContent: bCompressed,
                compressionMethod: 12)
            .Save(_place.PathOf("fallback-7075.zip"));

        // 展開と検査で b.txt が RIGHT-FROM-B として正しく読めること
        var result = ArchiveExtractor.Extract(
            path, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            ExtractOverwrite.Only([]), null, CancellationToken.None);

        Assert.Empty(result.Failed);
        Assert.Equal("WRONG-FROM-A", File.ReadAllText(_place.In("a.txt")));
        Assert.Equal("RIGHT-FROM-B", File.ReadAllText(_place.In("b.txt")));

        var findings = Inspect(path);
        Assert.Contains(findings, f => f.Issue == InspectionIssue.UnicodePathDifferent && f.Target == "a.txt" && f.Detail == "b.txt");
        Assert.DoesNotContain(findings, f => f.Issue == InspectionIssue.UnsupportedMethod);
        Assert.DoesNotContain(findings, f => f.Issue == InspectionIssue.CrcMismatch);
    }
}
