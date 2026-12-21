using System.Diagnostics;
using System.IO;

namespace Expzip;

/// <summary>
/// Windows のプログラムを起動するときの指定 (#521)。
/// </summary>
/// <remarks>
/// 名前だけで起動すると、今のフォルダーや PATH の途中に置かれた同じ名前のプログラムが動くことがある。
/// System32 のフルパスで起動し、今のフォルダーも System32 にして、書庫のあるフォルダーなどから DLL を探さないようにする。
/// </remarks>
internal static class SystemPrograms
{
    /// <summary>関連付けの無いファイルに、Windows の「プログラムから開く」を出す。</summary>
    /// <param name="path">開くファイル。</param>
    public static ProcessStartInfo OpenWith(string path)
    {
        var system = Environment.SystemDirectory;
        return new ProcessStartInfo(Path.Combine(system, "rundll32.exe"))
        {
            Arguments = $"{Path.Combine(system, "shell32.dll")},OpenAs_RunDLL \"{path}\"",
            UseShellExecute = false,
            WorkingDirectory = system,
        };
    }
}
