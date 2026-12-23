using System.IO;

namespace Expzip.Archives;

/// <summary>中身を読む前に 7z の見出しから読み取ったこと (#321、#365)。</summary>
/// <param name="FileCrcs">ファイルの番号ごとの、フォルダー側の CRC。無ければ -1。</param>
/// <param name="FileFolders">ファイルの番号ごとの、入っているフォルダーの番号。中身の無いファイルは -1。</param>
/// <param name="Folders">フォルダーの番号ごとの、暗号化されているかと伸長後の大きさ。</param>
/// <param name="Names">
/// ファイルの番号ごとの名前 (#539)。見出しを暗号化した書庫だけで読み、SharpCompress が読んだ項目と突き合わせる。
/// 見出しが暗号化されていなければ <see langword="null"/>。
/// </param>
internal sealed record SevenZipContent(
    long[] FileCrcs, int[] FileFolders, IReadOnlyList<SevenZipFolder> Folders, string[]? Names = null)
{
    /// <summary>見出しを暗号化した書庫で、Expzip が見出しを復号して読んだか (#539)。</summary>
    public bool HeaderEncrypted => Names is not null;

    /// <summary><paramref name="file"/> 番目のファイルの中身が暗号化されているか (#539)。中身の無いファイルは偽。</summary>
    public bool IsFileEncrypted(int file)
        => FileFolders[file] is var folder and >= 0 && folder < Folders.Count && Folders[folder].Encrypted;
}

/// <summary>7z のフォルダー (まとめて圧縮する単位) 1 個 (#365)。</summary>
/// <param name="Encrypted">AES で暗号化されているか。</param>
/// <param name="UnpackSize">伸長後の大きさ。</param>
internal readonly record struct SevenZipFolder(bool Encrypted, ulong UnpackSize);

/// <summary>
/// 7z の見出しを、SharpCompress に渡す前に確かめる (#294)。
/// </summary>
/// <remarks>
/// <para>
/// SharpCompress は見出しに書かれた数のぶんだけ、中身を確かめる前に部品やリストを作る。
/// 割り込む手段も無いので、数十バイトの書庫で何 GB でも使ってしまう。個数ではなく、作られる部品の
/// メモリを見積もって断る。部品ごとの大きさが違うので、個数の合計では実際のメモリを表せない。
/// </para>
/// <para>
/// <b>読めないものは断る</b>。任せると、この解析だけを失敗させて素通りできるため。
/// そのため読み方は SharpCompress に合わせてある (ID は可変長の数、知らない属性は読み飛ばす)。
/// 任せるのは、7z でないものだけ。SharpCompress はこの形式の読み方をしない。
/// </para>
/// <para>
/// 暗号化された見出し (名前まで暗号化した書庫、#539) は、パスワードを渡されたときに Expzip が自分で復号・伸長し、CRC を確かめてから
/// 同じ確かめにかける。認める部品の並びは「AES だけ」と「LZMA または LZMA2 → AES」だけ (7-Zip が作る形)。
/// パスワードが無ければ、復号の前に確かめられることを確かめてから <see cref="EncryptedHeaderException"/> で知らせ、
/// 画面がパスワードを尋ねる。
/// </para>
/// </remarks>
internal static class SevenZipHeader
{
    private const int SignatureHeaderLength = 32;

    /// <summary>見出しの伸長に使わせる辞書の上限。7-Zip の見出しの辞書は数 MB まで。</summary>
    private const uint MaxDictionary = 256u * 1024 * 1024;

    /// <summary>1 つのフォルダーのコーダーと入出力の数の上限 (7-Zip と同じ)。</summary>
    private const ulong MaxCoders = 32;

    // SharpCompress が作る部品の 1 個あたりの大きさ。実測した値 (.NET 10、64 ビット)
    private const long BytesPerFolder = 460;
    private const long BytesPerCoder = 70;
    private const long BytesPerCoderProperty = 2;
    private const long BytesPerBindPair = 50;
    private const long BytesPerFile = 380;
    private const long BytesPerStream = 16;
    private const long BytesPerDigest = 8;

    private const ulong End = 0x00;
    private const ulong Header = 0x01;
    private const ulong ArchiveProperties = 0x02;
    private const ulong AdditionalStreams = 0x03;
    private const ulong MainStreams = 0x04;
    private const ulong FilesInfo = 0x05;
    private const ulong PackInfo = 0x06;
    private const ulong UnpackInfo = 0x07;
    private const ulong SubStreamsInfo = 0x08;
    private const ulong Size = 0x09;
    private const ulong Crc = 0x0A;
    private const ulong Folder = 0x0B;
    private const ulong CodersUnpackSize = 0x0C;
    private const ulong NumUnpackStream = 0x0D;
    private const ulong EmptyStream = 0x0E;
    private const ulong EmptyFile = 0x0F;
    private const ulong Anti = 0x10;
    private const ulong Names = 0x11;
    private const ulong CreationTime = 0x12;
    private const ulong AccessTime = 0x13;
    private const ulong ModifiedTime = 0x14;
    private const ulong WinAttributes = 0x15;
    private const ulong EncodedHeader = 0x17;
    private const ulong StartPosition = 0x18;

    private static ReadOnlySpan<byte> AesMethod => [0x06, 0xF1, 0x07, 0x01];

    private static ReadOnlySpan<byte> Lzma2Method => [0x21];

    /// <summary>
    /// AES の鍵を作る繰り返しの回数 (2 の n 乗) の n の上限 (#365)。SharpCompress もこれより大きい値を受け付けない。
    /// </summary>
    internal const int MaxKeyPower = 24;

    /// <summary>回数の欄のこの値は、鍵をそのまま書く形。繰り返しが無いので時間はかからない。</summary>
    private const int DirectKeyPower = 0x3F;

    /// <summary>
    /// 書庫全体で鍵を作る繰り返しの回数の合計の上限 (#365)。2 の 32 乗。
    /// </summary>
    /// <remarks>
    /// SharpCompress は暗号化されたフォルダーを開くたびに鍵を作り直し、作った鍵を覚えない。1 回の繰り返しは開発用の PC で
    /// 約 160 ナノ秒 (パスワードの長さにほとんどよらない) なので、2 の 24 乗で約 3 秒、上限まで使うと約 12 分になる。
    /// 7-Zip は 2 の 19 乗で作るので、フォルダーが 8,192 個まではこの上限に届かない。まとめて圧縮した書庫は、TB 単位でも
    /// フォルダーは数百個に収まる。
    /// </remarks>
    internal const long MaxKeyRounds = 1L << 32;

    /// <summary>見出しを確かめる。使うメモリの見積もりを返す。</summary>
    /// <param name="archive">7z の本体が先頭に来る、読み取りと移動ができる流れ。</param>
    /// <param name="memoryBudget">見出しの部品に使ってよいメモリ。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="password">見出しが暗号化されているときに使うパスワード (#539)。</param>
    /// <param name="decrypted">
    /// 見出しを復号して読んだときの、ファイルとフォルダーのこと (#539)。SharpCompress の項目と突き合わせる。
    /// 見出しが暗号化されていなければ <see langword="null"/>。
    /// </param>
    /// <returns>見出しの部品に使うメモリの見積もり。一覧の予算から差し引く。</returns>
    /// <exception cref="ArchiveTooLargeException">
    /// 部品か、伸長に要るメモリが大きすぎる場合。見出しの鍵を作る繰り返しが多すぎる場合も (#539)。
    /// </exception>
    /// <exception cref="DamagedDataException">見出しを読めない場合。</exception>
    /// <exception cref="EncryptedHeaderException">見出しが暗号化されていて、パスワードを渡されていない場合 (#539)。</exception>
    /// <exception cref="WrongPasswordOrDamagedException">暗号化された見出しを、渡されたパスワードで読めない場合 (#539)。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static long Check(
        Stream archive, long memoryBudget, CancellationToken cancellationToken, string? password,
        out SevenZipContent? decrypted)
    {
        var budget = new Budget(memoryBudget);
        var streams = Inspect(archive, budget, collect: false, password, cancellationToken);
        decrypted = streams is { HeaderDecrypted: true } ? ContentOf(streams) : null;
        return budget.Used;
    }

    /// <summary>見出しを確かめる。使うメモリの見積もりを返す。見出しが暗号化されていれば、パスワードを渡されていないとして断る。</summary>
    public static long Check(Stream archive, long memoryBudget, CancellationToken cancellationToken)
        => Check(archive, memoryBudget, cancellationToken, password: null, out _);

    /// <summary>
    /// 中身を読む前に、圧縮データが途中で切れていないかを確かめる。
    /// </summary>
    /// <remarks>
    /// 本体の LZMA2 は SharpCompress が内側で範囲を切って読むので、入力を見張っても終わりに気付けない。
    /// 塊の見出しだけをたどるので、一覧を読むたびに行わず、中身を読むときだけ行う。別の部品の出力を読む形と
    /// 暗号化された形はたどれない。これらはウィンドウを閉じれば終了できることで受け止める。
    /// </remarks>
    /// <param name="archive">7z の本体が先頭に来る、読み取りと移動ができる流れ。</param>
    /// <param name="memoryBudget">見出しの部品に使ってよいメモリ。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="decrypting">
    /// パスワードを渡して読むか (#365)。渡すときは、鍵を作る繰り返しの回数を確かめる。渡さないときは暗号化されたフォルダーを
    /// SharpCompress が復号しないので、確かめない。
    /// </param>
    /// <exception cref="ArchiveTooLargeException">
    /// 部品か、伸長に要るメモリが大きすぎる場合。パスワードを渡すときは、鍵を作る繰り返しが多すぎる場合も (#365)。
    /// </exception>
    /// <param name="password">
    /// 見出しが暗号化されているときに使うパスワード (#539)。<paramref name="decrypting"/> が偽でも、見出しの復号には使う。
    /// </param>
    /// <exception cref="DamagedDataException">見出しを読めないか、データが切れている場合。</exception>
    /// <exception cref="EncryptedHeaderException">見出しが暗号化されていて、パスワードを渡されていない場合 (#539)。</exception>
    /// <exception cref="WrongPasswordOrDamagedException">暗号化された見出しを、渡されたパスワードで読めない場合 (#539)。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    /// <returns>ファイルとフォルダーのこと (#321、#365)。7z でなければ <see langword="null"/>。</returns>
    public static SevenZipContent? CheckContent(
        Stream archive, long memoryBudget, CancellationToken cancellationToken, bool decrypting = false,
        string? password = null)
    {
        if (Inspect(archive, new Budget(memoryBudget), collect: true, password, cancellationToken) is not { } streams)
        {
            return null;
        }

        // 鍵を作る間は中断できないので、伸長を始める前に断る。見出しの鍵は、Expzip と SharpCompress が 1 回ずつ作る (#539)
        if (decrypting)
        {
            CheckKeyRounds(streams.FolderList, streams.HeaderKeyRounds);
        }

        try
        {
            var position = checked(SignatureHeaderLength + (long)streams.PackPosition);
            var index = 0;

            foreach (var folder in streams.FolderList)
            {
                if (folder.PackStreams == 1 && folder.ReadsLzma2 && index < streams.PackSizes.Count)
                {
                    WalkLzma2(archive, position, checked((long)streams.PackSizes[index]), cancellationToken);
                }

                for (var i = 0UL; i < folder.PackStreams && index < streams.PackSizes.Count; i++)
                {
                    position = checked(position + (long)streams.PackSizes[index++]);
                }
            }
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw new DamagedDataException(ex);
        }

        return ContentOf(streams);
    }

    /// <summary>集めたことから、ファイルとフォルダーのことを作る。</summary>
    private static SevenZipContent ContentOf(Streams streams)
        => new(
            streams.FileCrcs!, streams.FileFolders!,
            [.. streams.FolderList.Select(static f => new SevenZipFolder(f.AesPowers.Length > 0, f.UnpackSize))],
            streams.Names);

    /// <summary>
    /// 鍵を作る繰り返しの回数を、伸長を始める前に確かめる (#365)。1 か所ずつの上限と、書庫全体の合計の上限。
    /// </summary>
    /// <remarks>
    /// 鍵は SharpCompress の中で作られ、その間は中断できない。暗号化されたフォルダーを開くたびに作り直す。
    /// </remarks>
    /// <param name="folders">本体のフォルダー。</param>
    /// <param name="headerRounds">暗号化された見出しの鍵を作る回数 (#539)。見出しが暗号化されていなければ 0。</param>
    /// <exception cref="ArchiveTooLargeException">回数が多すぎる場合。</exception>
    private static void CheckKeyRounds(IEnumerable<FolderInfo> folders, long headerRounds)
    {
        var total = headerRounds;

        foreach (var power in folders.SelectMany(static f => f.AesPowers))
        {
            if (power == DirectKeyPower)
            {
                continue;
            }

            if (power > MaxKeyPower)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
            }

            // 設定の無い AES は SharpCompress が読めずに止まる。鍵は作らない
            if (power < 0)
            {
                continue;
            }

            total += 1L << power;
            if (total > MaxKeyRounds)
            {
                throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
            }
        }
    }

    /// <summary>LZMA2 の塊の見出しを順にたどる。範囲の中で終わりの印に届かなければ切れている。</summary>
    private static void WalkLzma2(Stream archive, long position, long length, CancellationToken cancellationToken)
    {
        Span<byte> head = stackalloc byte[3];
        var left = length;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (left < 1)
            {
                throw new InvalidDataException();
            }

            archive.Position = position;
            var control = archive.ReadByte();
            if (control < 0)
            {
                throw new EndOfStreamException();
            }

            if (control == 0)
            {
                return;
            }

            long used;
            if (control is 1 or 2)
            {
                archive.ReadExactly(head[..2]);
                used = 3 + ((head[0] << 8) | head[1]) + 1;
            }
            else if (control >= 0x80)
            {
                archive.ReadExactly(head[..2]);
                archive.ReadExactly(head[..2]);
                used = (control >= 0xC0 ? 6 : 5) + ((head[0] << 8) | head[1]) + 1;
            }
            else
            {
                throw new InvalidDataException();
            }

            if (used > left)
            {
                throw new InvalidDataException();
            }

            position += used;
            left -= used;
        }
    }

    private static Streams? Inspect(
        Stream archive, Budget budget, bool collect, string? password, CancellationToken cancellationToken)
    {
        try
        {
            var start = new byte[SignatureHeaderLength];
            archive.Position = 0;
            archive.ReadExactly(start);

            // 7z でなければ、別の形式として SharpCompress が判断する (拡張子を変えただけの ZIP など)
            if (!start.AsSpan(0, 6).SequenceEqual<byte>([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
            {
                // xz だけは、SharpCompress の判断の中で伸長されて止まらなくなることがある。外から見張れないので断る
                archive.Position = 0;
                return SharpArchiveAccess.IsXz(archive) ? throw new InvalidDataException() : null;
            }

            var offset = BitConverter.ToInt64(start, 12);
            var length = BitConverter.ToInt64(start, 20);

            if (length == 0)
            {
                return null;
            }

            var room = archive.Length - SignatureHeaderLength;
            if (offset < 0 || length < 0 || length > int.MaxValue || offset > room || length > room - offset)
            {
                throw new InvalidDataException();
            }

            archive.Position = SignatureHeaderLength + offset;
            var reader = new Reader(
                new CancellableReadStream(new BoundedStream(archive, length), cancellationToken),
                budget);

            return CheckTop(archive, reader, budget, collect, password, cancellationToken);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw new DamagedDataException(ex);
        }
    }

    /// <summary>読み取りの失敗そのもの (ファイルを読めない) や中断ではなく、中身がおかしいとき。</summary>
    private static bool IsDamage(Exception ex)
        => ex is EndOfStreamException
           || ex is not (OperationCanceledException or OutOfMemoryException
               or UnauthorizedAccessException or IOException);

    private static Streams? CheckTop(
        Stream archive, Reader reader, Budget budget, bool collect, string? password,
        CancellationToken cancellationToken)
    {
        var id = reader.ReadId();

        if (id == Header)
        {
            return CheckHeader(reader, collect);
        }

        if (id != EncodedHeader)
        {
            throw new InvalidDataException();
        }

        // 暗号化された見出しでは、見出しの CRC で復号の結果を確かめる (#539)
        var streams = new Streams { KeepFolderCrc = true };
        ReadStreamsInfo(reader, streams);

        // フォルダーが無ければ、SharpCompress は空の書庫として扱う。2 個以上は SharpCompress も断る
        if (streams.Folders == 0)
        {
            return null;
        }

        if (streams.Folders != 1 || streams.PackSizeCount != 1 || !streams.SawPackInfo)
        {
            throw new InvalidDataException();
        }

        // SharpCompress は主な出力から圧縮データまでの部品だけを作る。どの順にたどるかを確かめる
        if (streams.FirstPath is not { } path)
        {
            throw new InvalidDataException();
        }

        // 暗号化された見出し (#539)。Expzip が自分で復号して確かめる
        if (path.Exists(static coder => IsAes(coder)))
        {
            return CheckEncryptedTop(archive, streams, path, budget, password, cancellationToken);
        }

        var position = checked(SignatureHeaderLength + (long)streams.PackPosition);
        var packedLength = checked((long)streams.FirstPackSize);
        var unpackedLength = checked((long)streams.UnpackSize);

        if (position > archive.Length || packedLength > archive.Length - position || unpackedLength > int.MaxValue)
        {
            throw new InvalidDataException();
        }

        // 伸長した見出しはメモリに読まれる
        budget.Charge((ulong)unpackedLength, 1);

        archive.Position = position;

        // SharpCompress と同じ読み方で最後まで読む。ここで終わりを超えなければ、同じバイト列を読む
        // SharpCompress も超えない。超えると SharpCompress は止まらなくなるので、ここで断る
        var packed = new EndGuardStream(new BoundedStream(archive, packedLength), allowedEndReads: 0);
        using var decoded = Decode(packed, unpackedLength, streams);
        var limited = new BoundedStream(decoded, unpackedLength);
        var inner = new Reader(new CancellableReadStream(limited, cancellationToken), budget);

        // 入れ子の見出しは SharpCompress も読まない
        if (inner.ReadId() != Header)
        {
            throw new InvalidDataException();
        }

        var result = CheckHeader(inner, collect);

        inner.ReadToEnd();
        if (limited.Position != unpackedLength)
        {
            throw new InvalidDataException();
        }

        decoded.ReadByte();

        return result;
    }

    private static Stream Decode(Stream packed, long unpackedLength, Streams streams)
    {
        switch (streams.Method)
        {
            case [0x00]:
                return new BoundedStream(packed, unpackedLength);

            case [0x03, 0x01, 0x01] when streams.Properties.Length == 5:
                CheckDictionary(BitConverter.ToUInt32(streams.Properties, 1));
                return SharpCompress.Compressors.LZMA.LzmaStream.Create(
                    streams.Properties, packed, packed.Length, unpackedLength, null, isLzma2: false, leaveOpen: true);

            case [0x21] when streams.Properties is [<= 40]:
                CheckDictionary((uint)ArchiveLimits.Lzma2Dictionary(streams.Properties[0]));
                return SharpCompress.Compressors.LZMA.LzmaStream.Create(
                    streams.Properties, packed, packed.Length, unpackedLength, null, isLzma2: true, leaveOpen: true);

            // 見出しに別の圧縮を使うツールは見つかっていない。使われると中身を確かめられない
            default:
                throw new InvalidDataException();
        }
    }

    private static bool IsAes(Coder coder) => coder.Method.AsSpan().SequenceEqual(AesMethod);

    private static bool IsLzma(Coder coder) => coder.Method is [0x03, 0x01, 0x01];

    private static bool IsLzma2(Coder coder) => coder.Method.AsSpan().SequenceEqual(Lzma2Method);

    /// <summary>
    /// 暗号化された見出しを確かめる (#539)。パスワードがあれば復号・伸長し、CRC を確かめてから、平文の見出しと同じ確かめにかける。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 復号の前に、読まなくても確かめられることを確かめる。部品の並び、AES の設定 (回数の n は 24 まで、塩と初期化ベクトルは
    /// 16 バイトまで)、見出しの CRC があること、圧縮データが書庫の中に収まること、伸長後の大きさ (メモリーの見積もりに数える)、
    /// 辞書の大きさ。パスワードが無ければ、ここまで確かめてから <see cref="EncryptedHeaderException"/> で知らせる。
    /// 尋ねても開けない書庫で、パスワードを尋ねないため。
    /// </para>
    /// <para>
    /// SharpCompress は確かめたあとで同じ見出しを自分で復号し、伸長した見出しをメモリーに置く。同じパスワードなら同じバイト列に
    /// なるので、ここで確かめたものを SharpCompress も読む。鍵は Expzip と SharpCompress が 1 回ずつ作るので、2 回分を数える。
    /// </para>
    /// </remarks>
    private static Streams CheckEncryptedTop(
        Stream archive, Streams top, List<Coder> path, Budget budget, string? password,
        CancellationToken cancellationToken)
    {
        // 7-Zip が作る並びだけを認める。AES だけか、LZMA (または LZMA2) の後ろに AES
        var shapeAllowed = path.Count switch
        {
            1 => IsAes(path[0]),
            2 => IsAes(path[1]) && (IsLzma(path[0]) || IsLzma2(path[0])),
            _ => false,
        };

        if (!shapeAllowed)
        {
            throw new InvalidDataException();
        }

        var aes = path[^1];
        if (SevenZipAes.Parse(aes.Properties) is not { } settings)
        {
            throw new InvalidDataException();
        }

        // 鍵をそのまま書く形 (0x3F) も、ここでは認めない。7-Zip は見出しに使わない
        if (settings.Power > MaxKeyPower)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.KeyDerivation);
        }

        // CRC が無いと、復号した結果が正しいかを確かめられない
        if (top.FolderHasCrc is not [true])
        {
            throw new EncryptedHeaderException(new InvalidDataException("The encrypted 7z header has no CRC."));
        }

        var position = checked(SignatureHeaderLength + (long)top.PackPosition);
        var packedLength = checked((long)top.FirstPackSize);

        if (position > archive.Length || packedLength > archive.Length - position
            || packedLength % SevenZipAes.BlockSize != 0)
        {
            throw new InvalidDataException();
        }

        // 出力の大きさは、部品の番号の順に並んでいる (1 入力 1 出力の部品だけなので、出力の番号は部品の番号と同じ)
        if (top.FirstUnpackSizes.Count != top.FirstCoderCount)
        {
            throw new InvalidDataException();
        }

        var headerLength = top.FirstUnpackSizes[path[0].Index];
        var aesLength = top.FirstUnpackSizes[aes.Index];

        if (headerLength > int.MaxValue || aesLength > (ulong)packedLength
            || (path.Count == 1 && headerLength != aesLength))
        {
            throw new InvalidDataException();
        }

        if (path.Count == 2)
        {
            CheckHeaderCompression(path[0]);
        }

        // 伸長した見出しはメモリーに置く。Expzip も SharpCompress も同じ大きさを置くが、続けては持たないので 1 回分
        budget.Charge(headerLength, 1);
        top.HeaderKeyRounds = 2L << settings.Power;

        if (password is null)
        {
            throw new EncryptedHeaderException(
                new InvalidDataException("The 7z header is encrypted."), ArchiveFormat.SevenZip);
        }

        var header = DecryptHeader(
            archive, position, packedLength, (long)aesLength, (int)headerLength, path, settings, password,
            top.FolderCrc[0], cancellationToken);

        var inner = new Reader(new CancellableReadStream(new MemoryStream(header, writable: false), cancellationToken), budget);

        // 入れ子の見出しは SharpCompress も読まない
        if (inner.ReadId() != Header)
        {
            throw new InvalidDataException();
        }

        // 復号した見出しにも、平文の見出しと同じ確かめをすべてかける。名前は SharpCompress の項目と突き合わせるために読む
        var result = CheckHeader(inner, collect: true, names: true);
        result.HeaderKeyRounds = top.HeaderKeyRounds;
        result.HeaderDecrypted = true;
        return result;
    }

    /// <summary>見出しの圧縮の設定を確かめる (#539)。平文の見出しの伸長 (<see cref="Decode"/>) と同じ形と上限。</summary>
    private static void CheckHeaderCompression(Coder coder)
    {
        if (IsLzma(coder) && coder.Properties.Length == 5)
        {
            CheckDictionary(BitConverter.ToUInt32(coder.Properties, 1));
        }
        else if (IsLzma2(coder) && coder.Properties is [<= 40])
        {
            CheckDictionary((uint)ArchiveLimits.Lzma2Dictionary(coder.Properties[0]));
        }
        else
        {
            throw new InvalidDataException();
        }
    }

    /// <summary>
    /// 暗号化された見出しを復号・伸長し、CRC を確かめる (#539)。
    /// </summary>
    /// <remarks>
    /// 伸長は書かれた大きさで止める。LZMA が AES の出力の終わりを超えて読もうとしたら断る (SharpCompress は止まらなくなる)。
    /// 復号や伸長で失敗したとき、CRC が合わないときは、パスワードの間違いと書庫の壊れを見分けられないので
    /// <see cref="WrongPasswordOrDamagedException"/> にする。書庫のファイルそのものを読めないときは、そのまま知らせる。
    /// </remarks>
    private static byte[] DecryptHeader(
        Stream archive, long position, long packedLength, long aesLength, int headerLength, List<Coder> path,
        SevenZipAes.Settings settings, string password, uint expectedCrc, CancellationToken cancellationToken)
    {
        var key = SevenZipAes.DeriveKey(password, settings, cancellationToken);
        var header = new byte[headerLength];

        try
        {
            archive.Position = position;
            var packed = new CancellableReadStream(new BoundedStream(archive, packedLength), cancellationToken);
            using var decrypted = new SevenZipAes.DecryptStream(packed, key, settings.Iv);
            var plain = new EndGuardStream(new BoundedStream(decrypted, aesLength), allowedEndReads: 0);

            using var decoded = path.Count == 1
                ? (Stream)new BoundedStream(plain, headerLength)
                : SharpCompress.Compressors.LZMA.LzmaStream.Create(
                    path[0].Properties, plain, aesLength, headerLength, null, isLzma2: IsLzma2(path[0]), leaveOpen: true);

            decoded.ReadExactly(header);

            // 平文の見出しと同じく、終わりの先まで読ませて、入力の終わりを超えないかを確かめる
            decoded.ReadByte();
        }
        catch (Exception ex) when (SevenZipEncryption.IsWrongOrDamaged(ex))
        {
            throw new WrongPasswordOrDamagedException(ex);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }

        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(header);
        if ((uint)crc.Value != expectedCrc)
        {
            throw new WrongPasswordOrDamagedException(new InvalidDataException("The 7z header CRC does not match."));
        }

        return header;
    }

    private static void CheckDictionary(uint size)
    {
        if (size > MaxDictionary)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.Memory);
        }
    }

    /// <summary>
    /// 本体の部品が伸長に使う辞書 (PPMd ではメモリー) の大きさを確かめる (#514)。
    /// </summary>
    /// <remarks>
    /// 見出しの辞書より大きなものが本物の書庫で使われるので、見出しの上限ではなく、RAR と同じ上限で断る。
    /// </remarks>
    private static void CheckBodyCoder(byte[] method, byte[] properties)
    {
        switch (method)
        {
            // LZMA と PPMd は、1 バイト目の後ろの 4 バイトが辞書 (PPMd ではメモリー) の大きさ
            case [0x03, 0x01, 0x01] or [0x03, 0x04, 0x01]:
                ArchiveLimits.CheckLzmaProperties(properties);
                break;

            case [0x21] when properties.Length >= 1:
                ArchiveLimits.CheckDictionary(ArchiveLimits.Lzma2Dictionary(properties[0]));
                break;
        }
    }

    private static Streams CheckHeader(Reader reader, bool collect, bool names = false)
    {
        var id = reader.ReadId();
        var streams = new Streams { Collect = collect, CollectNames = names };

        if (id == ArchiveProperties)
        {
            while (reader.ReadId() != End)
            {
                reader.SkipData();
            }

            id = reader.ReadId();
        }

        // 別の場所に見出しの一部を持つ形。SharpCompress はここで伸長を始める。使うツールは見つかっていない
        if (id == AdditionalStreams)
        {
            throw new InvalidDataException();
        }

        if (id == MainStreams)
        {
            ReadStreamsInfo(reader, streams);
            id = reader.ReadId();
        }

        var files = 0UL;
        if (id == FilesInfo)
        {
            files = reader.ReadCount(BytesPerFile);
            ReadFileProperties(reader, streams, files);
        }
        else if (id != End)
        {
            throw new InvalidDataException();
        }

        // 中身のある流れは、それぞれ 1 個のファイルに当たる。流れのほうが多ければ見出しが矛盾している
        if (streams.SubStreams > files)
        {
            throw new InvalidDataException();
        }

        if (collect)
        {
            (streams.FileCrcs, streams.FileFolders) = FileCrcs(streams, files);
        }

        // 名前を突き合わせるのに、すべてのファイルの名前が要る (#539)
        if (names)
        {
            streams.Names ??= files == 0 ? [] : throw new InvalidDataException();
            if (streams.Names.Length != (int)files)
            {
                throw new InvalidDataException();
            }
        }

        return streams;
    }

    /// <summary>
    /// ファイルの番号ごとに、フォルダー側の CRC を並べる (#321)。
    /// </summary>
    /// <remarks>
    /// ストリームが 1 個のフォルダーでは、この CRC がそのファイルの CRC になる。SharpCompress はこれをファイルに渡さないので、
    /// このままでは壊れていても照合されない。ストリームが 2 個以上のフォルダーの CRC は、ファイルごとには使えない。
    /// 中身のあるファイルの数とストリームの数が合わなければ、見出しが矛盾している。
    /// ファイルがどのフォルダーに入っているかも返す。パスワードを確かめるときに、小さなフォルダーのファイルを選ぶのに使う (#365)。
    /// </remarks>
    /// <returns>ファイルの番号ごとの CRC (無ければ -1) と、フォルダーの番号 (中身の無いファイルは -1)。</returns>
    private static (long[] Crcs, int[] Folders) FileCrcs(Streams streams, ulong files)
    {
        var result = new long[checked((int)files)];
        var folderOf = new int[result.Length];
        var empty = streams.EmptyStream;

        // SubStreamsInfo が無ければ、フォルダーごとに 1 個
        var counts = streams.StreamCounts;
        if (counts is null)
        {
            counts = new ulong[checked((int)streams.Folders)];
            Array.Fill(counts, 1UL);
        }

        var folder = 0;
        var left = 0UL;

        for (var i = 0; i < result.Length; i++)
        {
            result[i] = -1;
            folderOf[i] = -1;

            if (empty is not null && empty[i])
            {
                continue;
            }

            // ストリームが 0 個のフォルダーは飛ばす
            while (left == 0)
            {
                if (folder >= counts.Length)
                {
                    throw new InvalidDataException();
                }

                left = counts[folder++];
            }

            var current = folder - 1;
            folderOf[i] = current;
            if (counts[current] == 1 && current < streams.FolderHasCrc.Length && streams.FolderHasCrc[current])
            {
                result[i] = streams.FolderCrc[current];
            }

            left--;
        }

        // 余ったストリームがあれば、ファイルの数が足りない
        for (; folder < counts.Length; folder++)
        {
            left = checked(left + counts[folder]);
        }

        if (left != 0)
        {
            throw new InvalidDataException();
        }

        return (result, folderOf);
    }

    /// <summary>
    /// ファイルの属性を読み飛ばす。同じ属性が 2 回あれば断る。
    /// </summary>
    /// <remarks>
    /// SharpCompress は属性を読むたびにファイルの数だけ処理する。繰り返されると、小さな見出しで長い時間を使われ、
    /// その間は中断もできない。Dummy は 7-Zip が位置をそろえるために何度も書くが、長さのぶんしか時間を使わない。
    /// </remarks>
    private static void ReadFileProperties(Reader reader, Streams streams, ulong files)
    {
        var seen = new HashSet<ulong>();

        while (true)
        {
            var id = reader.ReadId();
            if (id == End)
            {
                return;
            }

            if (id is EmptyStream or EmptyFile or Anti or Names or CreationTime or AccessTime
                    or ModifiedTime or WinAttributes or StartPosition
                && !seen.Add(id))
            {
                throw new InvalidDataException();
            }

            if (id == EmptyStream && streams.Collect)
            {
                streams.EmptyStream = reader.ReadEmptyStream(files);
                continue;
            }

            if (id == Names && streams.CollectNames)
            {
                streams.Names = reader.ReadNames(files);
                continue;
            }

            reader.SkipData();
        }
    }

    private static void ReadStreamsInfo(Reader reader, Streams streams)
    {
        while (true)
        {
            var id = reader.ReadId();

            // 同じ節が 2 回あると、SharpCompress は後のものを使う。確かめたものと違うものが使われる
            switch (id)
            {
                case End:
                    return;

                case PackInfo when !streams.SawPackInfo:
                    ReadPackInfo(reader, streams);
                    break;

                case UnpackInfo when !streams.SawUnpackInfo:
                    ReadUnpackInfo(reader, streams);
                    break;

                case SubStreamsInfo when streams.SawUnpackInfo && !streams.SawSubStreams:
                    ReadSubStreams(reader, streams);
                    break;

                default:
                    throw new InvalidDataException();
            }
        }
    }

    private static void ReadPackInfo(Reader reader, Streams streams)
    {
        streams.SawPackInfo = true;
        streams.PackPosition = reader.ReadNumber();
        var count = reader.ReadCount(BytesPerStream);
        streams.PackSizeCount = count;

        reader.WaitFor(Size);
        for (var i = 0UL; i < count; i++)
        {
            var size = reader.ReadNumber();
            if (i == 0)
            {
                streams.FirstPackSize = size;
            }

            if (streams.Collect)
            {
                streams.PackSizes.Add(size);
            }
        }

        var sawCrc = false;
        while (true)
        {
            var id = reader.ReadId();
            if (id == End)
            {
                return;
            }

            if (id != Crc)
            {
                reader.SkipData();
            }
            else if (sawCrc)
            {
                throw new InvalidDataException();
            }
            else
            {
                sawCrc = true;
                reader.SkipDigests(count);
            }
        }
    }

    private static void ReadUnpackInfo(Reader reader, Streams streams)
    {
        streams.SawUnpackInfo = true;

        reader.WaitFor(Folder);
        var folders = reader.ReadCount(BytesPerFolder);
        streams.Folders = folders;

        // 別の場所から読む形。上と同じで、使うツールは見つかっていない
        if (reader.ReadByte() != 0)
        {
            throw new InvalidDataException();
        }

        var outputs = new List<(ulong Count, ulong Main)>();
        for (var i = 0UL; i < folders; i++)
        {
            outputs.Add(ReadFolder(reader, streams, isFirst: i == 0));
        }

        reader.WaitFor(CodersUnpackSize);
        for (var folder = 0; folder < outputs.Count; folder++)
        {
            var (count, main) = outputs[folder];
            for (var i = 0UL; i < count; i++)
            {
                var size = reader.ReadNumber();
                if (i == 0 && streams.UnpackSizeUnset)
                {
                    streams.UnpackSize = size;
                    streams.UnpackSizeUnset = false;
                }

                // 先頭のフォルダーの出力ごとの大きさ。暗号化された見出しで、部品ごとの大きさに使う (#539)
                if (folder == 0)
                {
                    streams.FirstUnpackSizes.Add(size);
                }

                // フォルダーの伸長後の大きさは、結び付けられていない出力の大きさ (SharpCompress と同じ決め方)
                if (i == main && streams.Collect && folder < streams.FolderList.Count)
                {
                    streams.FolderList[folder] = streams.FolderList[folder] with { UnpackSize = size };
                }
            }
        }

        var sawCrc = false;
        while (true)
        {
            var id = reader.ReadId();
            if (id == End)
            {
                return;
            }

            if (id != Crc)
            {
                reader.SkipData();
            }
            else if (sawCrc)
            {
                throw new InvalidDataException();
            }
            else
            {
                sawCrc = true;
                (streams.FolderHasCrc, streams.FolderCrc) = reader.ReadFolderDigests(
                    folders, streams.Collect || streams.KeepFolderCrc);
            }
        }
    }

    /// <summary>フォルダーの定義を 1 個読む。出力の流れの数と、結び付けられていない (フォルダーの) 出力の番号を返す。</summary>
    private static (ulong Count, ulong Main) ReadFolder(Reader reader, Streams streams, bool isFirst)
    {
        var coderCount = reader.ReadNumber();
        if (coderCount is 0 or > MaxCoders)
        {
            throw new InvalidDataException();
        }

        var coders = new List<Coder>((int)coderCount);
        var inputs = 0UL;
        var outputs = 0UL;

        for (var i = 0UL; i < coderCount; i++)
        {
            var flags = reader.ReadByte();
            if ((flags & 0x80) != 0 || (flags & 0x0F) > 8)
            {
                throw new InvalidDataException();
            }

            var id = reader.ReadBytes(flags & 0x0F);

            var coderInputs = 1UL;
            var coderOutputs = 1UL;
            if ((flags & 0x10) != 0)
            {
                coderInputs = reader.ReadNumber();
                coderOutputs = reader.ReadNumber();

                // 入出力の無い部品は、読み出しの経路に入らないまま定義だけを置ける
                if (coderInputs is 0 or > MaxCoders || coderOutputs is 0 or > MaxCoders)
                {
                    throw new InvalidDataException();
                }
            }

            inputs += coderInputs;
            outputs += coderOutputs;

            byte[] properties = [];
            if ((flags & 0x20) != 0)
            {
                var length = reader.ReadNumber();
                if (length > 64)
                {
                    throw new InvalidDataException();
                }

                properties = reader.ReadBytes((int)length);
            }

            reader.Charge(1, BytesPerCoder + (BytesPerCoderProperty * properties.Length));
            coders.Add(new Coder(id, coderInputs, coderOutputs, properties, coders.Count));

            // 本体の伸長で SharpCompress が確保する大きさ。中身を読む前の確認でだけ見る (#514)
            if (streams.Collect)
            {
                CheckBodyCoder(id, properties);
            }
        }

        if (outputs == 0 || inputs < outputs - 1)
        {
            throw new InvalidDataException();
        }

        var bindPairs = outputs - 1;
        reader.Charge(bindPairs, BytesPerBindPair);

        var pairs = new List<(ulong In, ulong Out)>((int)bindPairs);
        for (var i = 0UL; i < bindPairs; i++)
        {
            pairs.Add((reader.ReadNumber(), reader.ReadNumber()));
        }

        var packedStreams = inputs - bindPairs;
        reader.Charge(packedStreams, BytesPerStream);
        if (packedStreams != 1)
        {
            for (var i = 0UL; i < packedStreams; i++)
            {
                reader.ReadNumber();
            }
        }

        // 経路が要るのは見出しの先頭のフォルダーと、中身を読む前の確認だけ
        var path = isFirst || streams.Collect ? FindPath(coders, pairs) : null;

        if (isFirst)
        {
            streams.FirstPath = path;
            streams.FirstCoderCount = coders.Count;
            streams.Method = coders.Count == 1 ? coders[0].Method : [];
            streams.Properties = coders[0].Properties;
        }

        if (streams.Collect)
        {
            // 本体の AES の、鍵を作る繰り返しの回数 (#365)。設定の 1 バイト目の下位 6 ビット。設定が無ければ -1
            var aesPowers = coders
                .Where(static coder => coder.Method.AsSpan().SequenceEqual(AesMethod))
                .Select(static coder => coder.Properties.Length > 0 ? coder.Properties[0] & 0x3F : -1)
                .ToArray();

            streams.FolderList.Add(new FolderInfo(
                packedStreams,
                path is not null && path[^1].Method.AsSpan().SequenceEqual(Lzma2Method),
                aesPowers));
        }

        var main = 0UL;
        while (main < outputs && pairs.Exists(pair => pair.Out == main))
        {
            main++;
        }

        return (outputs, main);
    }

    /// <summary>
    /// 主な出力から圧縮データまでの部品を順に返す。1 入力 1 出力の部品が 1 列に並んだ形でなければ null。
    /// </summary>
    /// <remarks>
    /// 7-Zip の暗号化された見出しはこの形。結び付けの番号は、部品の入力と出力の番号そのもの。
    /// </remarks>
    private static List<Coder>? FindPath(List<Coder> coders, List<(ulong In, ulong Out)> pairs)
    {
        if (coders.Any(static coder => coder.Inputs != 1 || coder.Outputs != 1)
            || pairs.Count != coders.Count - 1
            || pairs.Any(pair => pair.In >= (ulong)coders.Count || pair.Out >= (ulong)coders.Count)
            || pairs.Select(static pair => pair.In).Distinct().Count() != pairs.Count
            || pairs.Select(static pair => pair.Out).Distinct().Count() != pairs.Count)
        {
            return null;
        }

        var main = 0;
        while (pairs.Any(pair => pair.Out == (ulong)main))
        {
            main++;
        }

        var path = new List<Coder>(coders.Count);
        var current = main;

        while (path.Count < coders.Count)
        {
            path.Add(coders[current]);

            var next = pairs.FindIndex(pair => pair.In == (ulong)current);
            if (next < 0)
            {
                break;
            }

            current = (int)pairs[next].Out;
        }

        // 輪になっている形や、たどれない部品が残る形は認めない
        return path.Count == coders.Count && !pairs.Exists(pair => pair.In == (ulong)current) ? path : null;
    }

    private static void ReadSubStreams(Reader reader, Streams streams)
    {
        streams.SawSubStreams = true;

        // フォルダーはここまでに読み終えているので、この数のぶんの見出しの中身がある
        var counts = new ulong[checked((int)streams.Folders)];
        Array.Fill(counts, 1UL);
        streams.StreamCounts = counts;
        var sawCounts = false;

        ulong id;
        while (true)
        {
            id = reader.ReadId();
            if (id == NumUnpackStream && !sawCounts)
            {
                sawCounts = true;
                for (var i = 0; i < counts.Length; i++)
                {
                    // 中身を読まずに、この数のリストが作られる
                    counts[i] = reader.ReadCount(BytesPerStream);
                }

                continue;
            }

            if (id == NumUnpackStream || id == Size || id == Crc || id == End)
            {
                if (id == NumUnpackStream)
                {
                    throw new InvalidDataException();
                }

                break;
            }

            reader.SkipData();
        }

        if (id == Size)
        {
            foreach (var count in counts)
            {
                for (var i = 1UL; i < count; i++)
                {
                    reader.ReadNumber();
                }
            }

            id = reader.ReadId();
        }

        var total = 0UL;
        var digests = 0UL;
        for (var i = 0; i < counts.Length; i++)
        {
            total = checked(total + counts[i]);
            var hasFolderCrc = i < streams.FolderHasCrc.Length && streams.FolderHasCrc[i];
            if (counts[i] != 1 || !hasFolderCrc)
            {
                digests = checked(digests + counts[i]);
            }
        }

        streams.SubStreams = total;

        var sawCrc = false;
        while (id != End)
        {
            if (id != Crc)
            {
                reader.SkipData();
            }
            else if (sawCrc)
            {
                throw new InvalidDataException();
            }
            else
            {
                sawCrc = true;
                reader.SkipDigests(digests);
            }

            id = reader.ReadId();
        }
    }

    /// <summary>フォルダーの部品 1 個。</summary>
    /// <param name="Index">フォルダーの中の部品の番号。</param>
    private sealed record Coder(byte[] Method, ulong Inputs, ulong Outputs, byte[] Properties, int Index);

    /// <summary>中身を読む前の確認に使う、フォルダーのこと。</summary>
    /// <param name="PackStreams">圧縮データの流れの数。</param>
    /// <param name="ReadsLzma2">圧縮データを LZMA2 が直接読むか。</param>
    /// <param name="AesPowers">AES の部品ごとの、鍵を作る繰り返しの回数の n (#365)。暗号化されていなければ空。</param>
    /// <param name="UnpackSize">伸長後の大きさ (#365)。</param>
    private readonly record struct FolderInfo(ulong PackStreams, bool ReadsLzma2, int[] AesPowers, ulong UnpackSize = 0);

    /// <summary>見出しから読み取ったこと。</summary>
    private sealed class Streams
    {
        public bool Collect { get; init; }

        /// <summary>フォルダーの CRC の値を覚えるか。暗号化された見出しの CRC に使う (#539)。</summary>
        public bool KeepFolderCrc { get; init; }

        /// <summary>ファイルの名前を読むか (#539)。</summary>
        public bool CollectNames { get; init; }

        /// <summary>ファイルの名前 (#539)。<see cref="CollectNames"/> のときだけ読む。</summary>
        public string[]? Names { get; set; }

        /// <summary>暗号化された見出しを Expzip が復号して読んだか (#539)。</summary>
        public bool HeaderDecrypted { get; set; }

        /// <summary>暗号化された見出しの鍵を作る繰り返しの回数 (#539)。Expzip と SharpCompress の 2 回分。</summary>
        public long HeaderKeyRounds { get; set; }

        /// <summary>先頭のフォルダーの部品の数 (#539)。</summary>
        public int FirstCoderCount { get; set; }

        /// <summary>先頭のフォルダーの出力ごとの伸長後の大きさ (#539)。</summary>
        public List<ulong> FirstUnpackSizes { get; } = [];

        public bool SawPackInfo { get; set; }

        public bool SawUnpackInfo { get; set; }

        public bool SawSubStreams { get; set; }

        public ulong PackPosition { get; set; }

        public ulong PackSizeCount { get; set; }

        public ulong FirstPackSize { get; set; }

        public ulong Folders { get; set; }

        public bool UnpackSizeUnset { get; set; } = true;

        public ulong UnpackSize { get; set; }

        public ulong SubStreams { get; set; }

        public bool[] FolderHasCrc { get; set; } = [];

        public uint[] FolderCrc { get; set; } = [];

        public ulong[]? StreamCounts { get; set; }

        public bool[]? EmptyStream { get; set; }

        public long[]? FileCrcs { get; set; }

        public int[]? FileFolders { get; set; }

        public List<Coder>? FirstPath { get; set; }

        public byte[] Method { get; set; } = [];

        public byte[] Properties { get; set; } = [];

        public List<ulong> PackSizes { get; } = [];

        public List<FolderInfo> FolderList { get; } = [];
    }

    /// <summary>部品に使うメモリの見積もり。超えたら読むのをやめる。</summary>
    private sealed class Budget(long limit)
    {
        public long Used { get; private set; }

        public void Charge(ulong count, long bytesEach)
        {
            var left = limit - Used;

            if (count > (ulong)(left / bytesEach))
            {
                throw new ArchiveTooLargeException(ArchiveLimit.Entries);
            }

            Used += (long)count * bytesEach;
        }
    }

    /// <summary>見出しの読み手。</summary>
    private sealed class Reader(Stream source, Budget budget)
    {
        private readonly BufferedStream _source = new(source, 64 * 1024);

        public int ReadByte()
        {
            var value = _source.ReadByte();
            return value < 0 ? throw new EndOfStreamException() : value;
        }

        public byte[] ReadBytes(int count)
        {
            var bytes = new byte[count];
            _source.ReadExactly(bytes);
            return bytes;
        }

        /// <summary>7z の可変長の数を読む。先頭の 1 バイトの上位ビットが、続くバイトの数を表す。</summary>
        public ulong ReadNumber()
        {
            var first = ReadByte();
            var mask = 0x80;
            var value = 0UL;

            for (var i = 0; i < 8; i++)
            {
                if ((first & mask) == 0)
                {
                    return value + ((ulong)(first & (mask - 1)) << (8 * i));
                }

                value |= (ulong)ReadByte() << (8 * i);
                mask >>= 1;
            }

            return value;
        }

        /// <summary>ID を読む。SharpCompress と同じく可変長の数として読む。</summary>
        public ulong ReadId() => ReadNumber();

        /// <summary>SharpCompress がそのぶんの部品を作る数を読み、見積もりに足す。</summary>
        public ulong ReadCount(long bytesEach)
        {
            var count = ReadNumber();
            Charge(count, bytesEach);
            return count;
        }

        public void Charge(ulong count, long bytesEach) => budget.Charge(count, bytesEach);

        public void WaitFor(ulong wanted)
        {
            while (true)
            {
                var id = ReadId();
                if (id == wanted)
                {
                    return;
                }

                if (id == End)
                {
                    throw new InvalidDataException();
                }

                SkipData();
            }
        }

        public void SkipData() => Skip(ReadNumber());

        /// <summary>最後まで読む。</summary>
        public void ReadToEnd()
        {
            Span<byte> buffer = stackalloc byte[4096];

            while (_source.Read(buffer) > 0)
            {
            }
        }

        /// <summary>CRC の並びを読み飛ばす。数は見出しの中身で裏付けられないので、配列を作らない。</summary>
        public void SkipDigests(ulong count)
        {
            Charge(count, BytesPerDigest);

            var present = count;

            if (ReadByte() == 0)
            {
                present = 0;
                var current = 0;
                for (var i = 0UL; i < count; i++)
                {
                    if (i % 8 == 0)
                    {
                        current = ReadByte();
                    }

                    if ((current & (0x80 >> (int)(i % 8))) != 0)
                    {
                        present++;
                    }
                }
            }

            Skip(checked(present * 4));
        }

        /// <summary>
        /// 中身の無いファイルの印を読む。上位のビットから順に、ファイルの数だけ並ぶ。長さが合わなければ見出しが矛盾している。
        /// </summary>
        public bool[] ReadEmptyStream(ulong files)
        {
            var length = ReadNumber();
            if (length != (files + 7) / 8)
            {
                throw new InvalidDataException();
            }

            var empty = new bool[checked((int)files)];
            var current = 0;
            for (var i = 0; i < empty.Length; i++)
            {
                if (i % 8 == 0)
                {
                    current = ReadByte();
                }

                empty[i] = (current & (0x80 >> (i % 8))) != 0;
            }

            return empty;
        }

        /// <summary>
        /// ファイルの名前を読む (#539)。外の場所を指す印が 0 で、UTF-16LE の 0 で終わる名前がファイルの数だけ、ちょうど並ぶこと。
        /// </summary>
        /// <remarks>名前の文字列は一覧を読むあいだ残るので、メモリーの見積もりに足す。</remarks>
        public string[] ReadNames(ulong files)
        {
            var length = ReadNumber();
            if (length is < 1 or > int.MaxValue)
            {
                throw new InvalidDataException();
            }

            Charge(length, 1);
            Charge(files, 32);

            if (ReadByte() != 0)
            {
                throw new InvalidDataException();
            }

            var bytes = ReadBytes((int)length - 1);
            var names = new string[checked((int)files)];
            var at = 0;

            for (var i = 0; i < names.Length; i++)
            {
                var end = at;
                while (end + 1 < bytes.Length && (bytes[end] | bytes[end + 1]) != 0)
                {
                    end += 2;
                }

                if (end + 1 >= bytes.Length)
                {
                    throw new InvalidDataException();
                }

                names[i] = System.Text.Encoding.Unicode.GetString(bytes, at, end - at);
                at = end + 2;
            }

            if (at != bytes.Length)
            {
                throw new InvalidDataException();
            }

            return names;
        }

        /// <summary>フォルダーの CRC を読む。どのフォルダーに CRC があるかと、<paramref name="keep"/> なら値を返す。</summary>
        public (bool[] Defined, uint[] Values) ReadFolderDigests(ulong count, bool keep)
        {
            Charge(count, BytesPerDigest);

            var defined = new bool[checked((int)count)];

            if (ReadByte() != 0)
            {
                Array.Fill(defined, true);
            }
            else
            {
                var current = 0;
                for (var i = 0; i < defined.Length; i++)
                {
                    if (i % 8 == 0)
                    {
                        current = ReadByte();
                    }

                    defined[i] = (current & (0x80 >> (i % 8))) != 0;
                }
            }

            if (!keep)
            {
                Skip((ulong)defined.Count(static d => d) * 4);
                return (defined, []);
            }

            var values = new uint[defined.Length];
            for (var i = 0; i < defined.Length; i++)
            {
                if (defined[i])
                {
                    values[i] = (uint)(ReadByte() | ReadByte() << 8 | ReadByte() << 16 | ReadByte() << 24);
                }
            }

            return (defined, values);
        }

        private void Skip(ulong count)
        {
            Span<byte> buffer = stackalloc byte[4096];

            while (count > 0)
            {
                var read = _source.Read(buffer[..(int)Math.Min(count, (ulong)buffer.Length)]);
                if (read == 0)
                {
                    throw new EndOfStreamException();
                }

                count -= (ulong)read;
            }
        }
    }
}
