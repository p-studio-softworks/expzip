using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 末尾の点と空白を落とすと「..」や空になる要素を、自己解凍のプログラムが展開せず (#504)、
/// 作る側 (<see cref="SfxWriter"/>) もそのような名前の入った書庫からは自己解凍書庫を作らないこと。
/// </summary>
public sealed class SfxUnsafeNameTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 消せないものは一時フォルダーに残るだけ
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData(".. .")]
    [InlineData(".")]
    [InlineData(" ")]
    [InlineData(".. /x.txt")]
    [InlineData("... /x.txt")]
    [InlineData(".. ./x.txt")]
    [InlineData(@"a\.. \x.txt")]
    [InlineData("a/.../x.txt")]
    [InlineData("a/b/..")]
    [InlineData("a/b/.. ")]
    [InlineData("./x.txt")]
    [InlineData("a//x.txt")]
    [InlineData(" /x.txt")]
    [InlineData("/x.txt")]
    [InlineData(@"\x.txt")]
    [InlineData("C:x.txt")]
    [InlineData("a/b:c.txt")]
    [InlineData("..\0a.txt")]
    public void 自己解凍のプログラムが断る名前を断る(string name)
    {
        Assert.True(SfxWriter.IsUnsafeName(name));
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("e.txt.")]
    [InlineData("e.txt ")]
    [InlineData("dir/")]
    [InlineData(@"dir\sub\")]
    [InlineData("dir/sub/a.txt")]
    [InlineData("..a/b.txt")]
    [InlineData("a../b.txt")]
    [InlineData(".hidden")]
    [InlineData(" a/b.txt")]
    [InlineData("a b/c d.txt")]
    [InlineData("a.txt\0..")]
    public void ふつうの名前は断らない(string name)
    {
        Assert.False(SfxWriter.IsUnsafeName(name));
    }

    [Theory]
    [InlineData(".. /x.txt")]
    [InlineData("a/... /x.txt")]
    [InlineData("a/.. ./x.txt")]
    [InlineData("./x.txt")]
    public void 断る名前の入った書庫は自己解凍書庫にしない(string name)
    {
        var zip = MakeZip(("ok.txt", "OK"), (name, "BAD"));
        var contents = ArchiveReader.Open(zip, NameReading.Default, null, CancellationToken.None);

        Assert.Equal(SfxRejection.UnsafeName, SfxWriter.Reject(contents));
    }

    [Fact]
    public void 作る処理でも断る名前を確かめ直し書き出さない()
    {
        var zip = MakeZip(("ok.txt", "OK"), ("a/.. /x.txt", "BAD"));
        var exe = Path.Combine(_root, "made.exe");

        var error = Assert.Throws<SfxRejectedException>(() => SfxWriter.Create(zip, exe));

        Assert.Equal(SfxRejection.UnsafeName, error.Reason);
        Assert.False(File.Exists(exe));
    }

    [Fact]
    public void 二バイト目が区切りの文字を含む名前は断らない()
    {
        // CP932 の「表」「ソ」は 2 バイト目が 0x5C (\)。バイトのまま区切ると空の要素ができてしまう
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var shiftJis = Encoding.GetEncoding(932);
        var zip = Path.Combine(_root, "sjis.zip");
        using (var archive = new ZipArchive(File.Create(zip), ZipArchiveMode.Create, leaveOpen: false, shiftJis))
        {
            archive.CreateEntry("表/");
            using var writer = new StreamWriter(archive.CreateEntry("表/ソ.txt").Open());
            writer.Write("DATA");
        }

        var contents = ArchiveReader.Open(zip, NameReading.Chosen(932), null, CancellationToken.None);
        Assert.Null(SfxWriter.Reject(contents));

        var exe = Path.Combine(_root, "sjis.exe");
        SfxWriter.Create(zip, exe, names: shiftJis);
        Assert.True(File.Exists(exe));
    }

    [Fact]
    public void 自己解凍のプログラムは末尾の点と空白付きの親フォルダーの名前を展開しない()
    {
        // 作る側を通さずに、スタブの後ろに書庫を繋いで、スタブ自身の判定を確かめる
        var zip = MakeZip(
            ("ok.txt", "OK"),
            (".. /up1.txt", "BAD"),
            ("... /up2.txt", "BAD"),
            ("a/.. ./../up3.txt", "BAD"),
            ("b/.. ./up4.txt", "BAD"));
        var exe = Path.Combine(_root, "pack.exe");
        using (var output = File.Create(exe))
        {
            using (var stub = typeof(SfxWriter).Assembly.GetManifestResourceStream("Expzip.Resources.sfx-x86.exe")!)
            {
                stub.CopyTo(output);
            }

            using var source = File.OpenRead(zip);
            source.CopyTo(output);
        }

        File.Delete(zip);

        Assert.Equal(1, Run(exe));

        var unpacked = Path.Combine(_root, "pack");
        Assert.Equal("OK", File.ReadAllText(Path.Combine(unpacked, "ok.txt")));
        Assert.Equal(["ok.txt"], Directory.EnumerateFileSystemEntries(unpacked).Select(static p => Path.GetFileName(p)));
        Assert.Equal(
            ["pack", "pack.exe"],
            Directory.EnumerateFileSystemEntries(_root).Select(static p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase));
    }

    private string MakeZip(params (string Name, string Text)[] entries)
    {
        var zip = Path.Combine(_root, "pack.zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }

        return zip;
    }

    /// <summary>-q で動かし、終了コードを返す。</summary>
    private static int Run(string exe)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, "-q")
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        })!;
        Assert.True(process.WaitForExit(60_000), "自己解凍書庫が終わらない");
        return process.ExitCode;
    }
}
