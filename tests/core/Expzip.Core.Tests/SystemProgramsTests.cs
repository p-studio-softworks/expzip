namespace Expzip.Tests;

/// <summary>
/// Windows のプログラムは System32 のフルパスで起動する (#521)。
/// </summary>
/// <remarks>
/// 起動はしない。起動するときの指定だけを確かめる。
/// </remarks>
public sealed class SystemProgramsTests
{
    [Fact]
    public void プログラムから開くはSystem32のrundll32とshell32をフルパスで使う()
    {
        var system = Environment.SystemDirectory;
        var path = Path.Combine(Path.GetTempPath(), "a b", "x.unknownext");

        var start = SystemPrograms.OpenWith(path);

        Assert.Equal(Path.Combine(system, "rundll32.exe"), start.FileName, StringComparer.OrdinalIgnoreCase);
        Assert.True(Path.IsPathFullyQualified(start.FileName));
        Assert.StartsWith(Path.Combine(system, "shell32.dll") + ",OpenAs_RunDLL ", start.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith($"\"{path}\"", start.Arguments, StringComparison.Ordinal);
        Assert.False(start.UseShellExecute);
        Assert.Equal(system, start.WorkingDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(start.FileName));
    }
}
