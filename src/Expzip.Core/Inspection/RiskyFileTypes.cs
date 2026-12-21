using System.IO;

namespace Expzip.Inspection;

/// <summary>
/// ダブルクリックで開くと、内容を見るのではなくそのまま実行されてしまう拡張子 (#12)。
/// </summary>
/// <remarks>
/// 書庫の中身は差出人の分からないものが多い。一覧上は書類に見えても、実際には
/// 実行ファイルということがある。開く前に一度確認を挟むために使う。
/// なお <c>.docm</c> のようなマクロ付き文書は含めない。開いた先のアプリが
/// マクロの実行可否を自前で尋ねるため、こちらで重ねて聞く必要がない。
/// </remarks>
internal static class RiskyFileTypes
{
    private static readonly HashSet<string> Executable = new(StringComparer.OrdinalIgnoreCase)
    {
        // 実行形式
        ".exe", ".com", ".scr", ".pif", ".msi", ".msp", ".cpl", ".dll", ".ocx",
        // バッチ・スクリプト
        ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".ps1", ".psm1",
        ".hta", ".jar", ".msc",
        // 設定を書き換えるもの
        ".reg", ".inf",
        // 別のファイルを指すもの。指す先が実行ファイルでも一覧では分からない
        ".lnk", ".url",
        // 開くとアプリを入れたり動かしたりするもの (#522)。ClickOnce、ブラウザーで動くアプリ、アプリのパッケージ。
        // .msix などは Expzip が書庫として自分で開くので、開く前には確かめない。書庫の検査では挙げる
        ".application", ".appref-ms", ".xbap", ".appinstaller",
        ".msix", ".msixbundle", ".appx", ".appxbundle",
        // 開くとスクリプトやコマンドが動くもの (#522)。ヘルプ、エクスプローラーのコマンド、トラブルシューティングツール、設定へのショートカット
        ".chm", ".scf", ".diagcab", ".settingcontent-ms",
        // 開くとドライブとしてつながり、中のファイルに MotW が付かないもの (#522)
        ".iso", ".vhd", ".vhdx",
    };

    /// <summary>開くとドライブとしてつながるもの (#533)。確認と検査の文を分ける。</summary>
    private static readonly HashSet<string> DiskImage = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".vhd", ".vhdx",
    };

    /// <summary>開くとヘルプのウィンドウが出て、中のスクリプトが動くことがあるもの (#533)。</summary>
    private static readonly HashSet<string> Help = new(StringComparer.OrdinalIgnoreCase)
    {
        ".chm",
    };

    /// <summary>
    /// 拡張子を足す。画面の側が、起動したときに呼ぶ。開く前の確認と検査の両方に効く。
    /// </summary>
    internal static void Add(params string[] extensions) => Executable.UnionWith(extensions);

    /// <summary>開くと実行されうる種類のファイルか。</summary>
    /// <remarks>
    /// 名前の末尾の「.」と空白は、Windows と同じく落としてから比べる (#502)。
    /// <c>x.exe.</c> や <c>x.exe </c> は、展開すると <c>x.exe</c> になる。
    /// </remarks>
    public static bool IsExecutable(string fileName)
    {
        var extension = Extension(fileName);
        return extension.Length > 0 && Executable.Contains(extension);
    }

    /// <summary>
    /// 開くと何が起きる種類か (#533)。<see cref="IsExecutable"/> が真になる名前について、確認と検査の文を選ぶのに使う。
    /// </summary>
    /// <remarks>
    /// ディスクイメージとヘルプ以外は、設定を書き換えるもの (<c>.reg</c>) や別のファイルを指すもの (<c>.lnk</c>) も含めて
    /// <see cref="RiskyFileKind.Program"/> にする。
    /// </remarks>
    public static RiskyFileKind KindOf(string fileName)
    {
        var extension = Extension(fileName);
        return DiskImage.Contains(extension) ? RiskyFileKind.DiskImage
            : Help.Contains(extension) ? RiskyFileKind.Help
            : RiskyFileKind.Program;
    }

    /// <summary>
    /// 名前の末尾の「.」と空白を Windows と同じく落としたあとの拡張子 (#502)。
    /// 実行されうる種類かを報告するときは、この拡張子を見せる。
    /// </summary>
    public static string Extension(string fileName) => Path.GetExtension(fileName.TrimEnd('.', ' '));
}

/// <summary>開くと実行されうるファイルが、開くと何をする種類か (#533)。</summary>
internal enum RiskyFileKind
{
    /// <summary>プログラムとして実行されるもの。スクリプト、設定を書き換えるもの、別のファイルを指すものも含む。</summary>
    Program,

    /// <summary>開くとドライブとしてつながるディスクイメージ (<c>.iso</c> <c>.vhd</c> <c>.vhdx</c>)。</summary>
    DiskImage,

    /// <summary>開くと中のスクリプトが動くことがあるヘルプ (<c>.chm</c>)。</summary>
    Help,
}
