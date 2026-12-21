using System.Runtime.InteropServices;

namespace Expzip.Archives;

/// <summary>
/// この Windows で装置を指す名前のファイルは取り出さない (#328)。
/// </summary>
/// <remarks>
/// <para>
/// その名前で開くと、ファイルではなく装置が開き、書庫の中身が装置へ送られて「展開した」と数えられる。
/// どの名前が装置になるかは Windows のバージョンで違う。Windows 11 では拡張子の無い <c>NUL</c> だけで、
/// <c>CON.txt</c> や <c>COM1</c> はふつうのファイルになる。古い Windows では拡張子が付いていても装置になる。
/// </para>
/// <para>
/// 一覧を持たず、名前を開くときに Windows 自身が使う判定 (<c>RtlIsDosDeviceName_U</c>) に尋ねる。
/// 開いて確かめると、シリアルポートなどの装置がそれだけで動くことがあるので、開かない。
/// 実際に開いたときの結果と同じになることを確かめた (Windows 11、16 の名前 × 6 つの形)。
/// </para>
/// </remarks>
internal sealed class ReservedNameException(string path)
    : IOException($"'{path}' is a reserved device name.")
{
    /// <summary>装置を指す名前と判定されたパス。</summary>
    public string TargetPath { get; } = path;

    /// <summary>この Windows で装置を指すパスか。ほかの OS では <see langword="false"/>。</summary>
    /// <remarks>Windows が見るのは最後の要素だけ。途中のフォルダーも確かめるときは <see cref="IsAnyReserved"/> を使う。</remarks>
    public static bool IsReserved(string fullPath)
        => OperatingSystem.IsWindows() && RtlIsDosDeviceName_U(fullPath) != 0;

    /// <summary>
    /// 途中のフォルダーを含め、パスのどれかの要素が、この Windows で装置を指す名前か (#517)。
    /// </summary>
    /// <remarks>
    /// <c>NUL\a.txt</c> の <c>NUL</c> は、Windows の判定では装置にならない (最後の要素ではないため)。
    /// それでも <c>\\?\</c> を付けて作ると <c>NUL</c> という名前のフォルダーができ、ふつうのパスでは開けも消せもしない
    /// (Windows 11 で確かめた)。付けずに作ると、分かりにくい理由で失敗する。どちらにもしないよう、要素ごとに尋ねる。
    /// </remarks>
    /// <param name="fullPath">
    /// フルパス。ドライブやネットワークの頭の部分は見ない。<see cref="Path.GetFullPath(string)"/> は通さずに渡す。
    /// 最後の要素が NUL のパスは <c>\\.\NUL</c> に読み替えられ、途中の要素が見えなくなる。
    /// </param>
    public static bool IsAnyReserved(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // 読み替えられて装置のパスになったもの
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) || IsReserved(fullPath))
        {
            return true;
        }

        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        foreach (var part in fullPath[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is not ("." or "..") && IsReserved(@"C:\" + part))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>パスのどれかの要素が装置を指す名前なら断る (#517)。</summary>
    /// <exception cref="ReservedNameException">装置を指す名前がある場合。</exception>
    public static void ThrowIfAnyReserved(string fullPath)
    {
        if (IsAnyReserved(fullPath))
        {
            throw new ReservedNameException(fullPath);
        }
    }

    [DllImport("ntdll.dll", CharSet = CharSet.Unicode)]
    private static extern uint RtlIsDosDeviceName_U(string path);
}
