using System.IO;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Expzip.Archives;

/// <summary>
/// SharpCompress を使う形式 (7z / tar) の入口 (#19)。
/// </summary>
/// <remarks>
/// <para>
/// ZIP は <see cref="System.IO.Compression"/> のまま扱う。ZIPだけは書き換えを
/// 「一部の差し替え」で行っており (追加・削除・名前の変更・移動)、EFSフラグごとの
/// 文字コード判定 (#13) や MotW の扱いも作り込んであるため、置き換える利点がない。
/// </para>
/// <para>
/// エントリ名の文字コード判定は ZIP と同じ規則を使う。tar は名前をそのままの
/// バイト列で持つため、日本語圏の書庫では CP932 が入っていることがある。
/// </para>
/// </remarks>
internal static class SharpArchiveAccess
{
    /// <summary>読み取りの設定。名前の解釈を ZIP と揃える。</summary>
    /// <param name="names">
    /// 名前の読み方 (#335)。いつもの読み方は、ZIP で使っているのと同じ判定器 (UTF-8として厳密に妥当なら
    /// UTF-8、そうでなければ従来の日本語コードページ、#13)。
    /// </param>
    /// <param name="password">パスワード。</param>
    public static ReaderOptions Options(NameReading names, string? password = null)
        => Options(names.Encoding, password);

    private static ReaderOptions Options(System.Text.Encoding decoder, string? password, bool leaveStreamOpen = false) => new()
    {
        Password = password,
        LeaveStreamOpen = leaveStreamOpen,
        ArchiveEncoding = new ArchiveEncoding
        {
            CustomDecoder = (bytes, index, count, _) => decoder.GetString(bytes, index, count),
        },
    };

    /// <summary>
    /// 7z 書庫を開く。tar と違って中身に random access が要るため、
    /// <see cref="IArchive"/> として開く。
    /// </summary>
    /// <remarks>
    /// <para>7z は名前を Unicode で持つので、名前の読み方は選び直さない (#335)。</para>
    /// <para>
    /// 形式の見分けを <c>ArchiveFactory</c> に任せない (#547)。SharpCompress 0.51.0 は、途中に ZIP があるファイルも ZIP と見分けるので、
    /// ZIP を圧縮せずに入れた 7z で、中の ZIP の一覧が出る。7z のしるしは SharpCompress が確かめないので、ここで確かめる。
    /// しるしが無いものは、見出しの確かめ (<see cref="SevenZipHeader"/>) も通らない。
    /// </para>
    /// </remarks>
    /// <exception cref="DamagedDataException">7z のしるしが無い場合。</exception>
    public static IArchive OpenSevenZip(string path, string? password = null)
    {
        var stream = OpenSevenZipStream(path);
        try
        {
            if (!StartsWith(stream, SevenZipSignature))
            {
                throw new DamagedDataException(new InvalidDataException("The file is not a 7z archive."));
            }

            return SharpCompress.Archives.SevenZip.SevenZipArchive.OpenArchive(stream, Options(NameReading.Default, password));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>指定したしるしで始まるか。読む位置は変えない。</summary>
    private static bool StartsWith(Stream stream, ReadOnlySpan<byte> signature)
    {
        Span<byte> head = stackalloc byte[signature.Length];
        var start = stream.Position;
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = start;

        return read == head.Length && head.SequenceEqual(signature);
    }

    /// <summary>7z のしるし。自己解凍書庫の中で本体が始まる位置を探すのに使う (#32)。</summary>
    private static ReadOnlySpan<byte> SevenZipSignature => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    /// <summary>
    /// 自己解凍部を読み飛ばして探す範囲。
    /// </summary>
    /// <remarks>
    /// 実物の自己解凍部は数百KBで収まる。書庫全体を舐めると、大きな書庫で
    /// 開くたびに何百MBも読むことになるため、頭の一定量だけを見る。
    /// </remarks>
    private const int SevenZipSearchLimit = 4 * 1024 * 1024;

    /// <summary>
    /// 7z 書庫の中身だけを見せる流れを開く。自己解凍書庫なら前の塊を隠す (#32)。
    /// </summary>
    public static Stream OpenSevenZipStream(string path)
    {
        var offset = SevenZipOffset(path);
        var stream = ArchiveFile.OpenRead(path);

        return new EndGuardStream(new SevenZipVersionStream(offset > 0 ? new OffsetStream(stream, offset) : stream));
    }

    /// <summary>7z の本体が始まる位置を返す。ふつうの 7z では 0。</summary>
    public static long SevenZipOffset(string path)
    {
        try
        {
            using var stream = ArchiveFile.OpenRead(path);

            var window = (int)Math.Min(stream.Length, SevenZipSearchLimit);

            if (window < SevenZipSignature.Length)
            {
                return 0;
            }

            var buffer = new byte[window];
            stream.ReadExactly(buffer);

            // 先頭にあるなら、ふつうの 7z
            var found = buffer.AsSpan().IndexOf(SevenZipSignature);
            return found > 0 ? found : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or EndOfStreamException)
        {
            return 0;
        }
    }

    /// <summary>
    /// tar 書庫を先頭から順に読む <see cref="IReader"/> を開く。
    /// </summary>
    /// <remarks>
    /// gzip / bzip2 / xz で圧縮された tar は、書庫の先頭に圧縮の層があるため
    /// <c>ArchiveFactory</c> では形式を判別できない。<see cref="ReaderFactory"/> は
    /// 圧縮の層を剥がしてから中の tar を読むので、こちらを使う。
    /// 先頭から順にしか読めないが、一覧も取り出しも一度なめれば済む。
    /// <para>
    /// 先に tar として見分けさせる (#547)。SharpCompress 0.51.0 は、途中に ZIP があるファイルも ZIP と見分けるので、
    /// 何も指定しないと、ZIP が入った tar の一覧が空になる。tar でないものも、ZIP で始まらなければ ZIP としては読まない。
    /// </para>
    /// </remarks>
    /// <param name="stream">書庫の流れ。</param>
    /// <param name="names">名前の読み方 (#335)。</param>
    /// <param name="recorder">名前のバイト列を覚えるもの (開くとき)。<paramref name="names"/> で読んで覚える。</param>
    /// <param name="leaveStreamOpen">リーダーを閉じるときに基の <paramref name="stream"/> を閉じずに残すか (#402)。</param>
    public static IReader OpenTarReader(
        Stream stream, NameReading names, NameBytesRecorder? recorder = null, bool leaveStreamOpen = false)
    {
        var input = leaveStreamOpen ? new LeaveOpenStream(stream) : stream;
        var options = Options((System.Text.Encoding?)recorder ?? names.Encoding, null, leaveStreamOpen);
        var start = input.Position;
        try
        {
            return new SharpCompress.Factories.TarFactory().OpenReader(Decode(input), options);
        }
        catch (InvalidFormatException)
        {
            input.Position = start;
        }

        var startsWithZip = StartsWith(input, "PK"u8);
        var reader = ReaderFactory.OpenReader(Decode(input), options);
        if (reader is SharpCompress.Readers.Zip.ZipReader && !startsWithZip)
        {
            reader.Dispose();
            throw new DamagedDataException(new InvalidDataException("The file is not a tar archive."));
        }

        return reader;

        static Stream Decode(Stream input) => IsXz(input) ? OpenXz(input) : IsBZip2(input) ? OpenBZip2(input) : input;
    }

    /// <summary>
    /// tar の次の項目へ進む。前の項目を読めずに読み手が止まっていれば、そこで終わりとする (#547)。
    /// </summary>
    /// <remarks>
    /// 止まるのは、途中で切れているか、圧縮の層が壊れているとき。後ろは読めず、読めなかったことは前の項目の失敗として知らせてある。
    /// </remarks>
    public static bool MoveToNextTarEntry(IReader reader)
    {
        try
        {
            return reader.MoveToNextEntry();
        }
        catch (ReaderCancelledException)
        {
            return false;
        }
    }

    /// <summary>基の流れを閉じずに委譲する流れ (#402)。tar の 2 パス読み取りで XZ/BZip2 層を閉じた後に巻き戻すために使う。</summary>
    private sealed class LeaveOpenStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// bzip2 を読む流れを開く。<see cref="ReaderFactory"/> に任せると、形式を見分けるのに 1 つ目の塊を伸長したあとで
    /// 巻き戻せず、塊が大きい正しい書庫 (元の大きさが 900 KB ほどより大きい tar.bz2) を読めない (#321)。
    /// </summary>
    private static Stream OpenBZip2(Stream stream)
        => SharpCompress.Compressors.BZip2.BZip2Stream.Create(
            stream, SharpCompress.Compressors.CompressionMode.Decompress,
            decompressConcatenated: true, leaveOpen: true, tolerateTruncatedStream: false);

    /// <summary>bzip2 のしるしで始まるか。読む位置は変えない。</summary>
    private static bool IsBZip2(Stream stream)
    {
        Span<byte> head = stackalloc byte[4];
        var start = stream.Position;
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = start;

        return read == head.Length && head[0] == (byte)'B' && head[1] == (byte)'Z' && head[2] == (byte)'h'
               && head[3] is >= (byte)'1' and <= (byte)'9';
    }

    /// <summary>
    /// xz を読む流れを開く。入力の終わりを超えて読もうとしたら例外にする (#294)。
    /// </summary>
    /// <remarks>
    /// SharpCompress の LZMA2 は入力の終わりで残りの長さを負にして、入力を読まずに回り続ける。その前に読むのは
    /// 2 回ほどなので、回数を許せない。<see cref="ReaderFactory"/> の中の xz には外から見張りを挟めないので、
    /// 先に xz を剥がして渡す。伸長を始める前に、すべてのブロックの辞書の大きさを確かめる (#514)。
    /// </remarks>
    /// <exception cref="ArchiveTooLargeException">辞書が上限を超えている場合。</exception>
    /// <exception cref="DamagedDataException">索引とブロックの並びが合わない場合。</exception>
    public static Stream OpenXz(Stream stream)
    {
        XzDictionary.Check(stream);
        return new SharpCompress.Compressors.Xz.XZStream(new EndGuardStream(stream, allowedEndReads: 0));
    }

    /// <summary>xz のしるしで始まるか。読む位置は変えない。</summary>
    public static bool IsXz(Stream stream)
    {
        return StartsWith(stream, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]);
    }

    /// <summary>
    /// 7z の中身を読む前に、見出しと圧縮データを確かめる (#294)。
    /// </summary>
    /// <param name="path">書庫。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="decrypting">パスワードを渡して読むか (#365)。渡すときは、鍵を作る繰り返しの回数も確かめる。</param>
    /// <param name="password">見出しが暗号化されているときに、見出しの復号に使うパスワード (#539)。</param>
    /// <exception cref="DamagedDataException">データが切れている場合。</exception>
    /// <exception cref="ArchiveTooLargeException">書庫が大きすぎる場合と、鍵を作る繰り返しが多すぎる場合。</exception>
    /// <exception cref="EncryptedHeaderException">見出しが暗号化されていて、パスワードを渡されていない場合 (#539)。</exception>
    /// <exception cref="WrongPasswordOrDamagedException">暗号化された見出しを、渡されたパスワードで読めない場合 (#539)。</exception>
    /// <returns>ファイルとフォルダーのこと。7z でなければ <see langword="null"/>。</returns>
    public static SevenZipContent? CheckSevenZipContent(
        string path, CancellationToken cancellationToken, bool decrypting = false, string? password = null)
    {
        using var stream = OpenSevenZipStream(path);

        return SevenZipHeader.CheckContent(stream, ArchiveLimits.MemoryBudget, cancellationToken, decrypting, password);
    }

    /// <summary>
    /// 7z 書庫を開き、見出しを暗号化した書庫なら、SharpCompress の項目を Expzip が読んだ見出しと突き合わせる (#539)。
    /// </summary>
    /// <param name="path">書庫。</param>
    /// <param name="password">パスワード。</param>
    /// <param name="content">Expzip が読んだ見出し。見出しが暗号化されていなければ突き合わせない (今までと同じ)。</param>
    /// <exception cref="DamagedDataException">項目が食い違う場合。</exception>
    public static IArchive OpenSevenZip(string path, string? password, SevenZipContent? content)
    {
        var archive = OpenSevenZip(path, password);
        if (content is not { Names: { } })
        {
            return archive;
        }

        try
        {
            VerifySevenZip(archive.Entries.ToList(), content);
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <summary>
    /// SharpCompress が読んだ項目が、Expzip が復号して確かめた見出しと同じかを確かめる (#539)。数、名前、暗号化されているか。
    /// </summary>
    /// <remarks>
    /// RAR の突き合わせ (<see cref="RarAccess"/>) と同じ考え。食い違えば、どちらかが読み違えていて、確かめたものと違うものを
    /// 読んでいるおそれがあるので、壊れているとして止める。
    /// </remarks>
    /// <exception cref="DamagedDataException">食い違う場合。</exception>
    internal static void VerifySevenZip(IReadOnlyList<IEntry> entries, SevenZipContent content)
    {
        if (content.Names is not { } names)
        {
            return;
        }

        if (entries.Count != names.Length || entries.Count != content.FileFolders.Length)
        {
            throw new DamagedDataException(new InvalidDataException("7z entry count differs."));
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (!string.Equals(
                    ArchivePath.Normalize(names[i]), ArchivePath.Normalize(entry.Key ?? string.Empty), StringComparison.Ordinal))
            {
                throw new DamagedDataException(new InvalidDataException("7z entry name differs."));
            }

            if (content.IsFileEncrypted(i) != entry.IsEncrypted)
            {
                throw new DamagedDataException(new InvalidDataException("7z encryption differs."));
            }
        }
    }

    /// <summary>
    /// フォルダー側の CRC を、書庫の中の名前で引けるようにする (#321)。
    /// </summary>
    /// <remarks>
    /// 順に読むときの項目は別のオブジェクトで、順番も違うことがあるので、名前で引く。
    /// 同じ名前が 2 回以上あるものには使わない。どちらの CRC か分からない。
    /// 項目の数が見出しのファイル数と違えば、こちらと SharpCompress の読み方がずれている。
    /// </remarks>
    /// <exception cref="DamagedDataException">項目の数が合わない場合。</exception>
    public static IReadOnlyDictionary<string, long> FolderCrcsByName(IArchive archive, SevenZipContent? content)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);

        if (content?.FileCrcs is not { } fileCrcs)
        {
            return result;
        }

        var entries = archive.Entries.ToList();
        if (entries.Count != fileCrcs.Length)
        {
            throw new DamagedDataException(new InvalidDataException());
        }

        var repeated = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Key is not { } key)
            {
                continue;
            }

            if (!result.TryAdd(key, fileCrcs[i]))
            {
                repeated.Add(key);
            }
        }

        foreach (var key in repeated)
        {
            result.Remove(key);
        }

        return result;
    }

    /// <summary>
    /// 7z の項目の CRC。項目に無ければフォルダー側の値。どちらも無ければ -1 (#168、#321)。
    /// </summary>
    public static long SevenZipCrc(IEntry entry, IReadOnlyDictionary<string, long> folderCrcs)
        => entry.Crc
            ?? (entry.Key is { } key && folderCrcs.TryGetValue(key, out var crc) ? crc : -1);
}
