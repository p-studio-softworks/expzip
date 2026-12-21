using System.Buffers.Binary;
using System.IO;
using System.Text;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>自己解凍書庫を作る (#29)。</summary>
/// <remarks>
/// <para>
/// 取り出すプログラム (スタブ) の後ろに ZIP をそのまま繋ぐだけ。中央ディレクトリの
/// 位置は書き換えない。前に付いた分のずれは終端レコードから逆算できるため、
/// 読む側で辻褄が合う。読み取り (#32) も 7-Zip も、この形をそのまま開ける。
/// </para>
/// <para>
/// スタブは <c>tools/sfx</c> にある C のプログラムで、出来上がりを同梱してある。
/// 詳しくは仕様書 4.7節。
/// </para>
/// </remarks>
internal static class SfxWriter
{
    /// <summary>同梱してあるスタブの置き場。</summary>
    private const string StubResource = "Expzip.Resources.sfx-x86.exe";

    /// <summary>作った自己解凍書庫の拡張子。</summary>
    public const string Extension = ".exe";

    /// <summary>
    /// スタブが扱える最大の書庫。これを超えると ZIP64 になり、スタブが読めない。
    /// </summary>
    /// <remarks>
    /// 4GB の壁そのものではなく、中央ディレクトリの位置が 32bit に収まる範囲。
    /// 余裕を見て少し手前で断る。
    /// </remarks>
    public const long SizeLimit = 4L * 1024 * 1024 * 1024 - 64 * 1024;

    /// <summary>スタブが扱える最大の件数。これを超えると ZIP64 になる。</summary>
    public const int CountLimit = 0xFFFF - 1;

    /// <summary>中央ディレクトリの項目の、名前の前までの長さ。</summary>
    private const int CentralHeaderLength = 46;

    /// <summary>中央ディレクトリの項目の印。</summary>
    private const uint CentralHeaderSignature = 0x02014B50;

    /// <summary>名前が UTF-8 であることを示す印 (11 番目)。</summary>
    private const ushort Utf8Flag = 0x0800;

    /// <summary>
    /// 保存ウィンドウに最初に入れる名前。書庫の名前の拡張子を <c>.exe</c> に変え、文字の向きを変える制御文字を除く (#380)。
    /// </summary>
    /// <remarks>
    /// 書庫の名前に U+202E などがあると、そのままでは拡張子を偽装した名前の実行ファイルになる。
    /// 除くと名前が空になるときは空を返し、保存ウィンドウの名前の欄を空にする。
    /// </remarks>
    public static string SuggestedName(string archivePath)
    {
        var name = Inspection.BidiControl.Strip(Path.GetFileNameWithoutExtension(archivePath));
        return string.IsNullOrWhiteSpace(name) ? string.Empty : name + Extension;
    }

    /// <summary>
    /// 保存ウィンドウで選んだパスから、実際に書き出すパスを決める (#380)。
    /// ファイル名に文字の向きを変える制御文字があれば除き、名前を変えたことを返す。
    /// </summary>
    /// <remarks>
    /// フォルダーの名前は見ず、ファイル名だけを確認する。
    /// 向きを変える文字を除いた結果、拡張子の前の部分が空になる場合や、この Windows で装置を指す名前になる場合は作成しない。
    /// </remarks>
    /// <exception cref="SfxNameException">向きを変える文字を除くと名前が空になる場合。</exception>
    /// <exception cref="ReservedNameException">向きを変える文字を除いた名前が、この Windows で装置を指す場合。</exception>
    public static SfxDestination ResolveDestination(string chosenPath)
    {
        var fileName = Path.GetFileName(chosenPath);
        var stripped = Inspection.BidiControl.Strip(fileName);
        if (stripped == fileName)
        {
            return new SfxDestination(chosenPath, Stripped: false);
        }

        var stem = Path.GetFileNameWithoutExtension(stripped);
        if (stripped.TrimEnd(' ', '.').Length == 0 || string.IsNullOrWhiteSpace(stem))
        {
            throw new SfxNameException(null);
        }

        var directory = Path.GetDirectoryName(chosenPath) ?? string.Empty;
        var resolved = Path.Combine(directory, stripped);
        if (ReservedNameException.IsReserved(resolved))
        {
            throw new ReservedNameException(resolved);
        }

        return new SfxDestination(Inspection.BidiControl.GuardExecutableName(resolved), Stripped: true);
    }

    /// <summary>自己解凍書庫にできない理由。作れる場合は <see langword="null"/>。</summary>
    /// <remarks>
    /// 作ってから動かないと分かるのがいちばん困る。作る前に断る。
    /// </remarks>
    public static SfxRejection? Reject(ArchiveContents contents)
    {
        if (contents.Format != ArchiveFormat.Zip)
        {
            return SfxRejection.NotZip;
        }

        if (contents.IsSelfExtracting)
        {
            return SfxRejection.AlreadySelfExtracting;
        }

        // 1 つ目の分割ファイルしか写さないので、中身が途中までのものができる (#325)
        if (contents.IsSplit)
        {
            return SfxRejection.Split;
        }

        // 索引が 2 つある書庫を写すと、自己解凍のプログラムが一覧と別の中身を展開しうる (#396)
        if (contents.HasSplitDirectory)
        {
            return SfxRejection.SplitDirectory;
        }

        // 自己解凍のプログラムは ZIP64 の記録を読まない。位置の記録のある書庫では、目録の場所を取り違え、
        // 一覧に無い中身を展開しうる (#396)。正しく作られた書庫で位置の記録を持つものは、下の件数の上限にも当たる
        if (ZipPrefix.HasZip64Locator(contents.FilePath))
        {
            return SfxRejection.Zip64;
        }

        if (contents.RequiresPassword || contents.HasEncryptedEntries)
        {
            return SfxRejection.Encrypted;
        }

        if (contents.FileCount > CountLimit)
        {
            return SfxRejection.TooMany;
        }

        try
        {
            if (new FileInfo(contents.FilePath).Length > SizeLimit)
            {
                return SfxRejection.TooBig;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 大きさを見られないだけなら、作ってみる方が親切
        }

        // 自己解凍のプログラムが展開しない名前 (末尾の点と空白を落とすと .. になる要素など) があれば作らない (#504)
        try
        {
            if (HasUnsafeName(contents.FilePath, contents.Names.Encoding))
            {
                return SfxRejection.UnsafeName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めないだけなら、作る処理 (Create) で確かめ直す
        }

        return null;
    }

    /// <summary>
    /// 自己解凍のプログラム (<c>tools/sfx/sfx.c</c> の <c>SafeName</c>) が展開せずに断る名前か (#504)。
    /// </summary>
    /// <remarks>
    /// <c>SafeName</c> と同じ判定にする。空の名前、区切りで始まる名前、<c>:</c> を含む名前を断る。
    /// 区切り (<c>\</c> と <c>/</c>) ごとの要素は、Windows と同じく末尾の点と空白を落としてから見て、空になれば断る。
    /// <c>.</c>、<c>..</c>、<c>...</c>、<c>.. </c> はどれも空になる。名前の最後の区切りの後ろ (フォルダーの印) だけは空でよい。
    /// 自己解凍のプログラムは名前を NUL までと読むので、ここでも NUL より後ろは見ない。
    /// </remarks>
    public static bool IsUnsafeName(string name)
    {
        var nul = name.IndexOf('\0');
        if (nul >= 0)
        {
            name = name[..nul];
        }

        if (name.Length == 0 || name[0] is '\\' or '/' || name.Contains(':'))
        {
            return true;
        }

        var parts = name.Split('\\', '/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i == parts.Length - 1 && parts[i].Length == 0)
            {
                break;
            }

            if (parts[i].TrimEnd('.', ' ').Length == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 中央ディレクトリに、自己解凍のプログラムが断る名前があるか (#504)。
    /// </summary>
    /// <remarks>
    /// 一覧の木ではなく、自己解凍のプログラムと同じく中央ディレクトリの名前を順に読む。
    /// UTF-8 の印の無い名前は、自己解凍のプログラムでは受け取った人の PC のコードページで読まれる。
    /// ここでは書庫を開いたときの名前の読み方で読む。バイトのまま区切ると、2 バイト目が <c>\</c> の文字 (「表」など) を区切りと取り違える。
    /// 目録の場所が分からない書庫は、ほかの決まり (索引が 2 つ、ZIP64) で断るか、自己解凍のプログラムが読めないので、ここでは断らない。
    /// </remarks>
    private static bool HasUnsafeName(string archivePath, Encoding legacy)
    {
        using var stream = ZipPrefix.OpenForCentralDirectory(archivePath, out var info);
        if (stream is null || info.Offset < 0 || info.Size < 0 || info.Offset > stream.Length - info.Size)
        {
            return false;
        }

        var end = info.Offset + info.Size;
        var position = info.Offset;
        Span<byte> header = stackalloc byte[CentralHeaderLength];
        while (end - position >= CentralHeaderLength)
        {
            stream.Position = position;
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != CentralHeaderSignature)
            {
                break;
            }

            var flags = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);

            var raw = new byte[nameLength];
            stream.ReadExactly(raw);
            var name = ((flags & Utf8Flag) != 0 ? Encoding.UTF8 : legacy).GetString(raw);
            if (IsUnsafeName(name))
            {
                return true;
            }

            position += CentralHeaderLength + nameLength + extraLength + commentLength;
        }

        return false;
    }

    /// <summary>自己解凍書庫を書き出す。</summary>
    /// <param name="archivePath">元になる ZIP。</param>
    /// <param name="destinationPath">書き出す先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="overwrite">同じ名前の既にあるファイルを置き換えてよいか。名前から文字を除いて変えたときは <see langword="false"/> (#380)。</param>
    /// <param name="names">UTF-8 の印の無い名前の読み方。書庫を開いたときの読み方を渡す (#504)。省くと既定の読み方。</param>
    /// <returns>
    /// 書庫に付いていた区分 3 以上の MotW を、作った自己解凍書庫に保存できなかったら <see langword="true"/> (#523)。
    /// 取り出しと同じく作るのは止めず、呼んだ側が知らせる。
    /// </returns>
    /// <exception cref="IOException">読み書きに失敗した場合。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static bool Create(
        string archivePath,
        string destinationPath,
        CancellationToken cancellationToken = default,
        bool overwrite = true,
        Encoding? names = null)
    {
        // 最後の守り。名前を決める処理があとで壊れても、偽装した名前の実行ファイルを作らない (#380)
        Inspection.BidiControl.GuardExecutableName(destinationPath);

        // 上書きしない指定のとき (向きを変える文字を除いて名前を変えたとき) は、書き始める前に確認する (#380)。
        // 大きな書庫を書き終えてから作れないと分かるのを防ぐ
        if (!overwrite && AtomicFile.Occupied(destinationPath))
        {
            throw new SfxNameException(Path.GetFileName(destinationPath));
        }

        using var stub = typeof(SfxWriter).Assembly.GetManifestResourceStream(StubResource)
            ?? throw new InvalidOperationException(Strings.EmbeddedToolMissing(StubResource));

        using var source = File.OpenRead(archivePath);

        // 断るかを決めたあと、保存先を尋ねている間に置き換わっていることがある。写す流れの上で確かめ直す (#396)
        if (ZipPrefix.Agreement(source) == ZipDirectories.Split)
        {
            throw new SfxRejectedException(SfxRejection.SplitDirectory);
        }

        if (ZipPrefix.HasZip64Locator(source))
        {
            throw new SfxRejectedException(SfxRejection.Zip64);
        }

        // 名前も確かめ直す (#504)。source を開いている間は、書庫を置き換えられない
        if (HasUnsafeName(archivePath, names ?? NameReading.Default.Encoding))
        {
            throw new SfxRejectedException(SfxRejection.UnsafeName);
        }

        source.Position = 0;

        // 途中で止められても、書きかけは残らず、同じ名前の既にあるファイルも消えない (#320)。
        // 書庫に付いていた MotW は、書き出したものにも引き継ぐ (#12 と同じ考え方)。
        // 出所の分からないものから作った実行ファイルを、素性の確かなものに見せない
        AtomicFile output;
        try
        {
            output = AtomicFile.Create(destinationPath, overwrite, MarkOfTheWeb.TryRead(archivePath));
        }
        catch (Exception ex) when (!overwrite && ex is IOException or UnauthorizedAccessException
                                   && AtomicFile.Occupied(destinationPath))
        {
            throw new SfxNameException(Path.GetFileName(destinationPath));
        }

        using (output)
        {
            stub.CopyTo(output.Stream);
            CancellableCopy.Copy(source, output.Stream, cancellationToken);

            bool committed;
            try
            {
                committed = output.Commit();
            }
            catch (Exception ex) when (!overwrite && ex is IOException or UnauthorizedAccessException
                                       && AtomicFile.Occupied(destinationPath))
            {
                // 書き出している間に、除いた名前にファイル・フォルダー・リンクが置かれた (#380)
                throw new SfxNameException(Path.GetFileName(destinationPath));
            }

            if (!committed)
            {
                throw new SfxNameException(Path.GetFileName(destinationPath));
            }

            // 付けられなかった、または付けたように見えて残らなかった (#523)。取り出しと同じ見張りで確かめる
            var watch = new MarkWatch();
            watch.Committed(output, destinationPath);
            return watch.Lost;
        }
    }
}

/// <summary>自己解凍書庫の書き出し先 (#380)。</summary>
/// <param name="Path">実際に書き出すパス。</param>
/// <param name="Stripped">ファイル名から文字の向きを変える制御文字を除いたか。</param>
internal readonly record struct SfxDestination(string Path, bool Stripped);

/// <summary>
/// 自己解凍書庫の名前を使えない (#380)。
/// </summary>
/// <param name="taken">その名前に既にある、置き換えられないものの名前。向きを変える文字を除くと名前が空になるときは <see langword="null"/>。</param>
internal sealed class SfxNameException(string? taken)
    : IOException(taken is null ? "The name of the self-extracting archive would be empty." : $"'{taken}' already exists.")
{
    /// <summary>その名前に既にある、置き換えられないものの名前。</summary>
    public string? Taken { get; } = taken;
}

/// <summary>作り始めてから、自己解凍書庫にできないと分かった (#396)。</summary>
internal sealed class SfxRejectedException(SfxRejection reason)
    : IOException($"The archive cannot be made self-extracting: {reason}.")
{
    public SfxRejection Reason { get; } = reason;
}

/// <summary>自己解凍書庫にできない理由 (#29)。</summary>
internal enum SfxRejection
{
    /// <summary>ZIP ではない。作れるのは ZIP だけ。</summary>
    NotZip,

    /// <summary>分割された書庫。</summary>
    Split,

    /// <summary>索引が 2 つあり、読むソフトによって別の中身が出る (#396)。</summary>
    SplitDirectory,

    /// <summary>ZIP64 の形で書かれている。自己解凍のプログラムは ZIP64 の記録を読まない (#396)。</summary>
    Zip64,

    /// <summary>もう自己解凍書庫になっている。</summary>
    AlreadySelfExtracting,

    /// <summary>パスワードが掛かっている。スタブは復号を持たない。</summary>
    Encrypted,

    /// <summary>件数が多すぎる (ZIP64 になる)。</summary>
    TooMany,

    /// <summary>大きすぎる (ZIP64 になる)。</summary>
    TooBig,

    /// <summary>自己解凍のプログラムが展開しない名前の項目がある (#504)。</summary>
    UnsafeName,
}
