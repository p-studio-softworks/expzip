using System.IO;
using Expzip.Localization;

namespace Expzip.Archives;

/// <summary>扱える書庫の形式 (#19)。</summary>
internal enum ArchiveFormat
{
    /// <summary>書庫として認識できなかった。</summary>
    Unknown,

    /// <summary>ZIP。読み書きとも対応する。</summary>
    Zip,

    /// <summary>7z。読み取りのみ。</summary>
    SevenZip,

    /// <summary>tar。圧縮されたもの (tar.gz / tar.bz2 / tar.xz / tar.zst) を含む。読み取りのみ。</summary>
    Tar,

    /// <summary>
    /// gzip で圧縮したファイル 1 個 (#256)。中身 1 個の書庫として見せる。読み取りのみ。
    /// </summary>
    /// <remarks>中身が tar なら <see cref="Tar"/> として開く。</remarks>
    GZip,

    /// <summary>bzip2 で圧縮したファイル 1 個 (#256)。<see cref="GZip"/> と同じ扱い。</summary>
    BZip2,

    /// <summary>xz で圧縮したファイル 1 個 (#256)。<see cref="GZip"/> と同じ扱い。</summary>
    Xz,

    /// <summary>Zstandard で圧縮したファイル 1 個 (#257)。<see cref="GZip"/> と同じ扱い。</summary>
    Zstandard,

    /// <summary>NSIS インストーラー (#68)。一覧のみ。</summary>
    Nsis,

    /// <summary>
    /// アプリのパッケージ (MSIX / AppX、#182)。中身は ZIP。読み取りのみ。
    /// </summary>
    /// <remarks>
    /// 電子署名が付いていて、書き換えると入れられなくなる。
    /// </remarks>
    Msix,

    /// <summary>
    /// exe / dll (#183)。書庫ではないが、中の区画と埋め込みの部品 (アイコン、
    /// バージョン情報など) を並べて見せる。読み取りのみ。
    /// </summary>
    /// <remarks>
    /// 自己解凍書庫と NSIS インストーラーも exe だが、そちらは書庫として扱う。
    /// どれにも当たらない exe / dll だけがこれになる。
    /// </remarks>
    Pe,

    /// <summary>CAB (#182)。展開は Windows の cabinet.dll に任せる。読み取りのみ。</summary>
    Cab,

    /// <summary>
    /// MSI (#182)。表は Windows の msi.dll で読み、中身は CAB から取り出す。読み取りのみ。
    /// </summary>
    Msi,

    /// <summary>
    /// WiX Burn でまとめた exe (#182)。入れ物は CAB。読み取りのみ。
    /// </summary>
    Burn,

    /// <summary>
    /// MSI が入った exe (#182)。後ろに付け足された MSI を並べる。読み取りのみ。
    /// </summary>
    MsiExe,

    /// <summary>
    /// CAB が入った exe (#182)。IExpress で作ったものなど。中の CAB のファイルを並べる。読み取りのみ。
    /// </summary>
    CabExe,

    /// <summary>
    /// RAR (#336)。RAR 1.5 から RAR 7 までで作った書庫。読み取りのみ。UnRAR のライセンスは、UnRAR のソースを RAR の圧縮に
    /// 使うことを認めておらず、圧縮の方式も公開されていないので、RAR は作らない。
    /// 分割したもの (<c>.part1.rar</c>、<c>.rar</c> + <c>.r00</c>) と自己解凍の RAR (exe) も開く。
    /// </summary>
    Rar,
}

/// <summary>書庫の形式を判別する。</summary>
internal static class ArchiveFormats
{
    /// <summary>拡張子から形式を引くための表。</summary>
    /// <remarks>
    /// 前から順に当てる。<c>.tar.gz</c> を <c>.gz</c> より先に置くこと。
    /// </remarks>
    private static readonly (string Extension, ArchiveFormat Format)[] ByExtension =
    [
        (".zip", ArchiveFormat.Zip),
        (".7z", ArchiveFormat.SevenZip),
        (".rar", ArchiveFormat.Rar),
        (".tar", ArchiveFormat.Tar),
        (".tar.gz", ArchiveFormat.Tar),
        (".tgz", ArchiveFormat.Tar),
        (".tar.bz2", ArchiveFormat.Tar),
        (".tbz", ArchiveFormat.Tar),
        (".tbz2", ArchiveFormat.Tar),
        (".tar.xz", ArchiveFormat.Tar),
        (".txz", ArchiveFormat.Tar),
        (".tar.zst", ArchiveFormat.Tar),
        (".tzst", ArchiveFormat.Tar),
        (".gz", ArchiveFormat.GZip),
        (".bz2", ArchiveFormat.BZip2),
        (".xz", ArchiveFormat.Xz),
        (".zst", ArchiveFormat.Zstandard),
        (".msix", ArchiveFormat.Msix),
        (".msixbundle", ArchiveFormat.Msix),
        (".appx", ArchiveFormat.Msix),
        (".appxbundle", ArchiveFormat.Msix),
        (".cab", ArchiveFormat.Cab),
        (".msi", ArchiveFormat.Msi),
    ];

    /// <summary>
    /// 使えない形式なら、その理由を返す。画面の側が差し替えられる。
    /// 差し替えていなければ、すべての形式を使える。
    /// </summary>
    /// <remarks>
    /// CAB や MSI は、動いている環境にある部品 (<c>cabinet.dll</c>、<c>msi.dll</c>) で読む。
    /// その部品が無い環境で開こうとすると、書庫が壊れているのか形式が使えないのかが
    /// 利用者には分からない。そこで、読む前に理由を添えて止める (#221)。
    /// </remarks>
    internal static Func<ArchiveFormat, string?>? UnavailableReason { get; set; }

    /// <summary>「開く」ダイアログで使う絞り込み。</summary>
    public static string OpenFilter => Strings.OpenFilter;

    /// <summary>
    /// パスの拡張子から形式を判別する。
    /// </summary>
    /// <remarks>
    /// 中身を見ないのは、まだ存在しないファイル (新規作成やドラッグ中の判定) にも
    /// 使うため。実際に開けるかどうかは開いた時点で分かる。
    /// </remarks>
    public static ArchiveFormat FromPath(string path)
    {
        var name = Path.GetFileName(path);

        foreach (var (extension, format) in ByExtension)
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return format;
            }
        }

        return ArchiveFormat.Unknown;
    }

    /// <summary>名前から見て、Expzip 自身で開けるかもしれないか (#206)。</summary>
    /// <remarks>
    /// 書庫の中の項目にも使うので中身は見ない。<c>.exe</c> と <c>.dll</c> は、
    /// 書庫でなくても中の部品を見せる (#183) ので含める。
    /// </remarks>
    public static bool MayOpen(string path)
        => FromPath(path) != ArchiveFormat.Unknown
           || path.EndsWith(Program, StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(Library, StringComparison.OrdinalIgnoreCase);

    /// <summary>自己解凍書庫でありうる拡張子。</summary>
    private const string Program = ".exe";

    /// <summary>中身を部品として見る (#183) だけの拡張子。書庫でありうるとは考えない。</summary>
    private const string Library = ".dll";

    /// <summary>直前に中身を見たファイルと、その答え。</summary>
    /// <remarks>
    /// ドラッグ中の判定は動かすたびに何度も呼ばれる。同じファイルを繰り返し
    /// 読みに行かないよう、1件だけ覚えておく。
    /// </remarks>
    private static (string Path, ArchiveFormat Format) _sniffed;

    /// <summary>
    /// 形式を判別する。名前で分からない場合は中身を見る (#32)。
    /// </summary>
    /// <remarks>
    /// 自己解凍書庫は拡張子が <c>.exe</c> なので、名前だけでは書庫と分からない。
    /// かといって <c>.exe</c> をすべて書庫扱いにはできないため、
    /// <c>.exe</c> のときだけ末尾に終端レコードがあるかを見る。
    /// どれにも当たらない <c>.exe</c> と <c>.dll</c> は、中の部品を見せる (#183)。
    /// </remarks>
    /// <param name="path">ファイルのパス。</param>
    /// <param name="cancellationToken">中断用。中身を見る間に確かめる (#503)。</param>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static ArchiveFormat Detect(string path, CancellationToken cancellationToken = default)
    {
        var byName = FromPath(path);

        // 分割された書庫は、番号を外した名前で見る (#61)。`foo.zip.001` のように
        // 元の名前が残っていれば、それだけで分かる
        if (byName == ArchiveFormat.Unknown && SplitVolumes.IsFirstVolume(path))
        {
            var stripped = FromPath(path[..^4]);

            return stripped != ArchiveFormat.Unknown
                ? Unwrap(path, stripped)
                : Sniff(path, path[..^4].EndsWith(Library, StringComparison.OrdinalIgnoreCase), cancellationToken);
        }

        if (byName != ArchiveFormat.Unknown)
        {
            return Unwrap(path, byName);
        }

        // 古い形の分割した RAR の 2 個目以降 (.r00 など、#336)。ZIP の分割 (.z01) も同じ形の名前なので、中身で確かめる
        if (RarVolumes.IsOldStyleContinuation(path) && StartsWithRar(path))
        {
            return ArchiveFormat.Rar;
        }

        if (path.EndsWith(Program, StringComparison.OrdinalIgnoreCase))
        {
            return Sniff(path, libraryOnly: false, cancellationToken);
        }

        return path.EndsWith(Library, StringComparison.OrdinalIgnoreCase)
            ? Sniff(path, libraryOnly: true, cancellationToken)
            : ArchiveFormat.Unknown;
    }

    /// <summary>RAR のしるしで始まるか (#336)。読めなければ偽。</summary>
    private static bool StartsWithRar(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return RarHeader.StartsWithSignature(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 単体の圧縮ファイル (#256) の中身が tar なら、tar として開く。
    /// </summary>
    /// <remarks>
    /// <c>.tar.gz</c> を <c>.gz</c> と付け替えて配っているものがある。中身 1 個の書庫として
    /// 見せると、取り出した tar をもう一度開くことになる。
    /// </remarks>
    private static ArchiveFormat Unwrap(string path, ArchiveFormat format)
    {
        if (!IsCompressedFile(format))
        {
            return format;
        }

        if (string.Equals(_sniffed.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return _sniffed.Format;
        }

        var unwrapped = CompressedFile.ContainsTar(path, format) ? ArchiveFormat.Tar : format;

        _sniffed = (path, unwrapped);
        return unwrapped;
    }

    /// <summary>
    /// ファイル 1 個を圧縮しただけのもの (#256) か。中身 1 個の書庫として見せる。
    /// </summary>
    public static bool IsCompressedFile(ArchiveFormat format)
        => format is ArchiveFormat.GZip or ArchiveFormat.BZip2
            or ArchiveFormat.Xz or ArchiveFormat.Zstandard;

    /// <summary>中身を見て形式を決める。</summary>
    /// <param name="path">ファイルのパス。</param>
    /// <param name="libraryOnly">dll のとき。書庫でありうるとは考えず、部品を見られるかだけを見る。</param>
    /// <remarks>
    /// NSIS が先。しるしが DEADBEEF + NullsoftInst と具体的なのに対し、ZIP の
    /// 見分けは「末尾に終端レコードがある」だけ。NSIS の中身に ZIP が入っていると、
    /// そちらを拾って中身をまるごと取り違える (実測で確認)。
    /// WiX Burn (#182) はその次。しるしが <c>.wixburn</c> 区画と具体的なので、ZIP / 7z より先に見る。
    /// IExpress で作った exe (#182) も、部品の名前が決まっていて具体的なので ZIP より先に見る。
    /// 中に入れた ZIP の終端レコードが末尾近くに見えることがある (実物で確認)。
    /// MSI が入った exe (#182) は、しるしが付け足されたデータの途中にあるので、ZIP / 7z の後。
    /// そのほかの CAB が入った exe (#182) はその後。MSI の中にも CAB が入っていて、MSI が入った exe の
    /// 頭の近くにたまたま出てくる (実物で確認)。
    /// exe / dll の部品 (#183) は最後。自己解凍書庫もインストーラーも exe なので、
    /// 先に見ると必ずこちらに当たってしまう。
    /// MSI が入った exe の見分けは、付け足されたデータを頭からなめるので、中断を確かめ、
    /// 見出しを読む量にも上限がある (#503)。
    /// </remarks>
    private static ArchiveFormat Sniff(string path, bool libraryOnly, CancellationToken cancellationToken)
    {
        if (string.Equals(_sniffed.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return _sniffed.Format;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var format = !libraryOnly && NsisReader.IsNsis(path)
            ? ArchiveFormat.Nsis
            : !libraryOnly && BurnReader.IsBurn(path)
                ? ArchiveFormat.Burn
            : !libraryOnly && CabExeReader.IsIExpress(path)
                ? ArchiveFormat.CabExe
            : !libraryOnly && ZipPrefix.LooksLikeZip(path)
                ? ArchiveFormat.Zip
                : !libraryOnly && SharpArchiveAccess.SevenZipOffset(path) > 0
                    ? ArchiveFormat.SevenZip
                : !libraryOnly && RarHeader.FindOffset(path) > 0
                    ? ArchiveFormat.Rar
                    : !libraryOnly && MsiExeReader.IsMsiExe(path, cancellationToken)
                        ? ArchiveFormat.MsiExe
                    : !libraryOnly && CabExeReader.IsCabExe(path)
                        ? ArchiveFormat.CabExe
                    : PeReader.IsPe(path)
                        ? ArchiveFormat.Pe
                        : ArchiveFormat.Unknown;

        _sniffed = (path, format);
        return format;
    }

    /// <summary>
    /// 中身を書き換えられる形式か。
    /// 追加・削除・名前の変更・移動・フォルダの作成が使えるかの判断に使う。
    /// </summary>
    /// <remarks>
    /// 7z と tar は読み取りのみ (#19)。SharpCompress は 7z と tar の書き込みにも
    /// 対応しているが、ZIP で行っているような「一部だけ差し替える」書き換えは
    /// できず、書庫全体を作り直すことになる。まず読み取りを確実にする。
    /// </remarks>
    public static bool IsEditable(ArchiveFormat format) => format == ArchiveFormat.Zip;

    /// <summary>中身が ZIP で、ZIP の読み方で読める形式か (#182)。</summary>
    public static bool IsZipBased(ArchiveFormat format)
        => format is ArchiveFormat.Zip or ArchiveFormat.Msix;

    /// <summary>
    /// 書庫の中の名前を、画面に出す・書き出すときの名前にする (#182)。
    /// </summary>
    /// <remarks>
    /// MSIX の中の名前は、空白や日本語などが <c>%20</c> のような形に置き換えられて
    /// 入っている (makeappx で作って確かめた)。元の名前に戻す。
    /// 戻した結果 <c>../</c> などが現れても、ほかの形式と同じ確認で弾かれる。
    /// </remarks>
    public static string EntryName(ArchiveFormat format, string rawName)
        => format == ArchiveFormat.Msix && rawName.Contains('%')
            ? Uri.UnescapeDataString(rawName)
            : rawName;

    /// <summary>画面に出す形式の名前。</summary>
    public static string DisplayName(ArchiveFormat format) => Strings.FormatName(format);
}
