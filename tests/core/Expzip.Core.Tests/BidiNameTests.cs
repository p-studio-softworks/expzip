using System.IO.Compression;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 文字の向きを変える制御文字 12 個を、自己解凍書庫の名前から除くこと (#380) と、書庫の検査が報告すること (#380、#373 の確認の内 5)。
/// </summary>
/// <remarks>
/// 偽装した名前の実行ファイルはディスクに作らない。Defender が止めて通知する (#373)。
/// 書庫の検査と最後の守りのテストで使う名前は、本当の拡張子を <c>.bin</c> にする。書庫のファイルそのものは普通の名前にする。
/// </remarks>
public sealed class BidiNameTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ExpzipBidi").FullName;

    public void Dispose()
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(_folder, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(entry, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        Directory.Delete(_folder, recursive: true);
    }

    private string CreateSampleZip(string name = "sample.zip")
    {
        var archive = Path.Combine(_folder, name);
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry("hello.txt").Open();
        stream.Write("DATA"u8);
        return archive;
    }

    // ------------------------------------------------------------------ 自己解凍書庫の最初の名前

    [Theory]
    [MemberData(nameof(JoinBatchTests.BidiControls), MemberType = typeof(JoinBatchTests))]
    public void 自己解凍書庫の最初の名前から向きを変える文字を除く(char control)
    {
        Assert.Equal("rtl txt.exe", SfxWriter.SuggestedName(Path.Combine("dir", $"rtl {control}txt.zip")));
    }

    [Fact]
    public void 自己解凍書庫の最初の名前は向きを変える文字を全部除く()
    {
        Assert.Equal("abc.exe", SfxWriter.SuggestedName(Path.Combine("dir", "‮a⁦b‏c؜.zip")));
    }

    [Fact]
    public void 向きを変える文字の無い名前は拡張子だけを変える()
    {
        Assert.Equal("資料.exe", SfxWriter.SuggestedName(Path.Combine("dir", "資料.zip")));
    }

    [Theory]
    [InlineData("العربية")]
    [InlineData("עברית")]
    [InlineData("zero​width⁠")]
    public void 自己解凍書庫の最初の名前でアラビア語やヘブライ語の文字とゼロ幅の文字は除かない(string name)
    {
        Assert.Equal(name + ".exe", SfxWriter.SuggestedName(Path.Combine("dir", name + ".zip")));
    }

    [Fact]
    public void 除くと名前が空になるなら最初の名前は空()
    {
        Assert.Equal(string.Empty, SfxWriter.SuggestedName(Path.Combine("dir", "‮‭.zip")));
    }

    // ------------------------------------------------------------------ 保存ウィンドウで選んだ名前の解決 (#380)

    [Theory]
    [MemberData(nameof(JoinBatchTests.BidiControls), MemberType = typeof(JoinBatchTests))]
    public void 保存ウィンドウで選んだ名前から向きを変える文字を除く(char control)
    {
        var chosen = Path.Combine(_folder, $"rtl {control}gpj.bin");

        var resolved = SfxWriter.ResolveDestination(chosen);

        Assert.True(resolved.Stripped);
        Assert.Equal(Path.Combine(_folder, "rtl gpj.bin"), resolved.Path);
    }

    [Fact]
    public void 選んだ名前に向きを変える文字が無ければ変えない()
    {
        var chosen = Path.Combine(_folder, "資料.exe");

        var resolved = SfxWriter.ResolveDestination(chosen);

        Assert.False(resolved.Stripped);
        Assert.Equal(chosen, resolved.Path);
    }

    [Fact]
    public void フォルダー名に向きを変える文字があってもファイル名だけを見る()
    {
        var chosen = Path.Combine(_folder, "dir\u202Esub", "資料.exe");

        var resolved = SfxWriter.ResolveDestination(chosen);

        Assert.False(resolved.Stripped);
        Assert.Equal(chosen, resolved.Path);
    }

    [Theory]
    [InlineData("العربية.exe")]
    [InlineData("עברית.exe")]
    [InlineData("zero\u200Bwidth\u2060.exe")]
    public void 選んだ名前でアラビア語やヘブライ語の文字とゼロ幅の文字は除かない(string name)
    {
        var chosen = Path.Combine(_folder, name);

        var resolved = SfxWriter.ResolveDestination(chosen);

        Assert.False(resolved.Stripped);
        Assert.Equal(chosen, resolved.Path);
    }

    [Theory]
    [InlineData("\u202E.exe")]
    [InlineData("\u202E\u202D.exe")]
    [InlineData(" \u202E .exe")]
    [InlineData("\u202E")]
    [InlineData(".\u202E")]
    [InlineData(".\u202E.")]
    public void 除くと拡張子の前が空になる名前は拒否する(string fileName)
    {
        var chosen = Path.Combine(_folder, fileName);

        var error = Assert.Throws<SfxNameException>(() => SfxWriter.ResolveDestination(chosen));

        Assert.Null(error.Taken);
        Assert.Equal(Strings.SfxNameOnlyBidi, Strings.Reason(error));
    }

    [Fact]
    public void 除いた名前が装置を指す場合は拒否する()
    {
        var chosen = Path.Combine(_folder, "N\u202EUL");

        var error = Assert.Throws<ReservedNameException>(() => SfxWriter.ResolveDestination(chosen));

        Assert.Equal(Path.Combine(_folder, "NUL"), error.TargetPath);
        Assert.Equal("Windows では使えない名前です。", Strings.Reason(error));
    }

    // ------------------------------------------------------------------ 最後の守りと上書き禁止 (#380)

    [Theory]
    [MemberData(nameof(JoinBatchTests.BidiControls), MemberType = typeof(JoinBatchTests))]
    public void 最後の守りは向きを変える文字が残った名前ではファイルを作らずに止める(char control)
    {
        var archive = CreateSampleZip();
        var outDir = Directory.CreateDirectory(Path.Combine(_folder, $"guard-{(int)control:X4}")).FullName;
        var bad = Path.Combine(outDir, $"x{control}gpj.bin");

        var error = Assert.Throws<BidiFileNameException>(() => SfxWriter.Create(archive, bad, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.EnumerateFileSystemEntries(outDir));
        Assert.Equal(Strings.BidiFileNameBlocked, Strings.Reason(error));
    }

    [Fact]
    public void 上書きしない指定で除いた名前にファイルがあれば上書きせず止める()
    {
        var archive = CreateSampleZip();
        var outDir = Directory.CreateDirectory(Path.Combine(_folder, "taken-file")).FullName;
        var destination = Path.Combine(outDir, "report.exe");
        File.WriteAllText(destination, "本人のファイル");

        var error = Assert.Throws<SfxNameException>(() => SfxWriter.Create(archive, destination, TestContext.Current.CancellationToken, overwrite: false));

        Assert.Equal("report.exe", error.Taken);
        Assert.Equal(Strings.SfxNameTaken("report.exe"), Strings.Reason(error));
        Assert.Equal("本人のファイル", File.ReadAllText(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(outDir));
    }

    [Fact]
    public void 上書きしない指定で除いた名前にフォルダーがあれば上書きせず止める()
    {
        var archive = CreateSampleZip();
        var outDir = Directory.CreateDirectory(Path.Combine(_folder, "taken-dir")).FullName;
        var destination = Path.Combine(outDir, "report.exe");
        Directory.CreateDirectory(destination);

        var error = Assert.Throws<SfxNameException>(() => SfxWriter.Create(archive, destination, TestContext.Current.CancellationToken, overwrite: false));

        Assert.Equal("report.exe", error.Taken);
        Assert.Equal(Strings.SfxNameTaken("report.exe"), Strings.Reason(error));
        Assert.True(Directory.Exists(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(outDir));
    }

    [Fact]
    public void 上書きしない指定で除いた名前に読み取り専用ファイルがあれば上書きせず止める()
    {
        var archive = CreateSampleZip();
        var outDir = Directory.CreateDirectory(Path.Combine(_folder, "taken-ro")).FullName;
        var destination = Path.Combine(outDir, "report.exe");
        File.WriteAllText(destination, "読み取り専用");
        File.SetAttributes(destination, FileAttributes.ReadOnly);

        var error = Assert.Throws<SfxNameException>(() => SfxWriter.Create(archive, destination, TestContext.Current.CancellationToken, overwrite: false));

        Assert.Equal("report.exe", error.Taken);
        Assert.Equal("読み取り専用", File.ReadAllText(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(outDir));
    }

    [Fact]
    public void 上書きしない指定でも同じ名前が無ければ作成できる()
    {
        var archive = CreateSampleZip();
        var outDir = Directory.CreateDirectory(Path.Combine(_folder, "fresh")).FullName;
        var destination = Path.Combine(outDir, "report.exe");

        SfxWriter.Create(archive, destination, TestContext.Current.CancellationToken, overwrite: false);

        Assert.True(File.Exists(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(outDir));
    }

    // ------------------------------------------------------------------ 書庫の検査

    private IReadOnlyList<InspectionFinding> InspectZipWith(string entryName)
    {
        var archive = Path.Combine(_folder, "sample.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry(entryName).Open();
            stream.Write("DATA"u8);
        }

        var contents = ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);
        var report = ArchiveInspector.Inspect(contents, null);
        Assert.False(report.Cancelled);
        return report.Findings;
    }

    [Theory]
    [MemberData(nameof(JoinBatchTests.BidiControls), MemberType = typeof(JoinBatchTests))]
    public void 書庫の検査は項目の名前の向きを変える文字を報告する(char control)
    {
        var name = $"rtl {control}gpj.bin";

        var findings = InspectZipWith(name);

        Assert.Contains(findings, f => f.Issue == InspectionIssue.BidiOverride && f.Target == name);
    }

    [Theory]
    [MemberData(nameof(JoinBatchTests.BidiControls), MemberType = typeof(JoinBatchTests))]
    public void 書庫の検査はフォルダーの名前の向きを変える文字も報告する(char control)
    {
        var findings = InspectZipWith($"a{control}b/x.bin");

        Assert.Contains(findings, f => f.Issue == InspectionIssue.BidiOverride);
    }

    [Theory]
    [InlineData("العربية.bin")]
    [InlineData("עברית.bin")]
    [InlineData("zero​width⁠.bin")]
    public void 書庫の検査はアラビア語やヘブライ語の文字とゼロ幅の文字を向きを変える文字として報告しない(string name)
    {
        var findings = InspectZipWith(name);

        Assert.DoesNotContain(findings, f => f.Issue == InspectionIssue.BidiOverride);
    }
}

/// <summary>
/// 自己解凍書庫を書き出している途中に同じ名前が置かれても、上書きせず作成失敗として知らせる (#380)。
/// </summary>
[Collection(nameof(TraceCollection))]
public sealed class SfxNameRaceTests
{
    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("readonly")]
    public void 書き出し中に除いた名前に置かれても置き換えずに止める(string kind)
    {
        using var trace = new TraceLog();
        var archive = trace.PathOf("sample.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("hello.txt").Open();
            stream.Write("DATA"u8);
        }

        // MotW を付けて一時ファイル作成時の "marked" を起こし、書き出し途中での割り込みを再現する
        Assert.True(MarkOfTheWeb.TryApply(archive, MarkOfTheWeb.Internet));

        var outDir = Directory.CreateDirectory(trace.PathOf("out")).FullName;
        var destination = Path.Combine(outDir, "report.exe");
        var placed = false;
        trace.OnEvent = (what, _) =>
        {
            if (what != "marked" || placed)
            {
                return;
            }

            placed = true;
            if (kind == "folder")
            {
                Directory.CreateDirectory(destination);
            }
            else
            {
                File.WriteAllText(destination, "あとから置かれた");
                if (kind == "readonly")
                {
                    File.SetAttributes(destination, FileAttributes.ReadOnly);
                }
            }
        };

        var error = Assert.Throws<SfxNameException>(() => SfxWriter.Create(archive, destination, TestContext.Current.CancellationToken, overwrite: false));

        Assert.True(placed);
        Assert.Equal("report.exe", error.Taken);
        Assert.Equal(Strings.SfxNameTaken("report.exe"), Strings.Reason(error));
        if (kind == "folder")
        {
            Assert.True(Directory.Exists(destination));
        }
        else
        {
            Assert.Equal("あとから置かれた", File.ReadAllText(destination));
        }

        Assert.Empty(Directory.EnumerateFiles(outDir, "~*.tmp"));
    }
}
