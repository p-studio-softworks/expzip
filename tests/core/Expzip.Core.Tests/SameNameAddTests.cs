using System.IO.Compression;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// 一緒に入れる項目どうしに同じ名前があるときの、追加と新しい書庫の作成 (#570)。
/// 別々のフォルダーの <c>A/x.txt</c> と <c>B/x.txt</c> を一緒に入れると、同じ名前の項目が 2 個できるか、片方の中身が黙って失われる。
/// 書き込む側でも、書庫を変えずに止める。
/// </summary>
public sealed class SameNameAddTests : IDisposable
{
    private const string Password = "Kagi-2026";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipSameNameAdd");

    public void Dispose() => _work.Delete(recursive: true);

    /// <summary>書き方。並列の道、1 つずつ書く道、パスワード付きの書庫。</summary>
    public enum Way
    {
        Parallel,
        Serial,
        Encrypted,
    }

    // ---- 書き込む側 ----

    /// <summary>一緒に入れるもの (<c>|</c> で区切る。ソースのフォルダーからの相対パス)。</summary>
    public static TheoryData<Way, string> Collisions()
    {
        var data = new TheoryData<Way, string>();
        foreach (var way in Enum.GetValues<Way>())
        {
            data.Add(way, "A/x.txt|B/x.txt"); // 別々のフォルダーのファイルどうし
            data.Add(way, "A/sub|B/sub"); // 中身に同じ名前のファイルがあるフォルダーどうし
            data.Add(way, "A/x.txt|C/x.txt"); // ファイルと、同じ名前のフォルダー
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Collisions))]
    public void 同じ名前の行き先が二つできる追加は書庫を変えずに止める(Way way, string sources)
    {
        var (zip, password) = Archive(way);
        var before = File.ReadAllBytes(zip);

        Assert.Throws<NameCollisionException>(() => Add(zip, Sources(sources), replace: true, password));

        Assert.Equal(before, File.ReadAllBytes(zip));
        Assert.Equal([zip], Directory.GetFiles(Path.GetDirectoryName(zip)!));
    }

    [Theory]
    [InlineData("A/x.txt|B/x.txt")]
    [InlineData("A/sub|B/sub")]
    [InlineData("A/x.txt|C/x.txt")]
    public void 同じ名前の行き先が二つできる新しい書庫は作らない(string sources)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "new")).FullName;
        var zip = Path.Combine(folder, "new.zip");

        Assert.Throws<NameCollisionException>(() => ZipArchiveWriter.CreateWith(
            zip, Sources(sources), string.Empty, replaceExisting: true, null, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(folder));
    }

    [Theory]
    [InlineData(Way.Parallel)]
    [InlineData(Way.Serial)]
    [InlineData(Way.Encrypted)]
    public void 置き換えを選んだもともとある項目との重なりは今までどおり置き換える(Way way)
    {
        var (zip, password) = Archive(way);

        var result = Add(zip, [Source("A/keep.txt", "new")], replace: true, password);

        Assert.Equal(1, result.Replaced);
        Assert.Equal("new", Read(zip, password).Single(static e => e.Name == "keep.txt").Content);
    }

    [Theory]
    [InlineData(Way.Parallel)]
    [InlineData(Way.Serial)]
    [InlineData(Way.Encrypted)]
    public void 中身の名前が重ならない同じ名前のフォルダーはまとめて入る(Way way)
    {
        // 同じ名前のフォルダーを断るのは、入れる前の確かめ (画面)。書き込む側では、中身が失われないので止めない
        var (zip, password) = Archive(way);

        var result = Add(zip, [Folder("A/docs", "f.txt"), Folder("B/docs", "g.txt")], replace: true, password);

        Assert.Equal(2, result.Added);
        var entries = Read(zip, password);
        Assert.Equal("A/docs/f.txt", entries.Single(static e => e.Name == "docs/f.txt").Content);
        Assert.Equal("B/docs/g.txt", entries.Single(static e => e.Name == "docs/g.txt").Content);
    }

    // ---- 組み立て ----

    /// <summary>
    /// <c>keep.txt</c> (中身は <c>keep</c>) の入った書庫を作る。1 つずつ書く道では、並列の道で写せない方式の番号を付ける
    /// (中身は無圧縮のまま、方式の番号だけを 12 = BZip2 にする)。
    /// </summary>
    private (string Zip, string? Password) Archive(Way way)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work.FullName, "archive")).FullName;
        var zip = Path.Combine(folder, "sample.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("keep.txt", CompressionLevel.NoCompression).Open());
            writer.Write("keep");
        }

        switch (way)
        {
            case Way.Serial:
                MarkUncarriable(zip);
                return (zip, null);
            case Way.Encrypted:
                Assert.True(ZipEncryptedWriter.ChangePassword(zip, null, Password, null, CancellationToken.None));
                return (zip, Password);
            default:
                return (zip, null);
        }
    }

    /// <summary>書庫のすべての項目の方式の番号を 12 (BZip2) にする。並列の道は、この書庫を写せないので、1 つずつ書く道へ回す。</summary>
    internal static void MarkUncarriable(string zip)
    {
        var bytes = File.ReadAllBytes(zip);
        for (var i = 0; i + 12 < bytes.Length; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 3 && bytes[i + 3] == 4)
            {
                bytes[i + 8] = 12;
            }
            else if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 1 && bytes[i + 3] == 2)
            {
                bytes[i + 10] = 12;
            }
        }

        File.WriteAllBytes(zip, bytes);
    }

    private static AddResult Add(string zip, IReadOnlyList<string> sources, bool replace, string? password)
        => password is null
            ? ZipArchiveWriter.Add(zip, sources, string.Empty, replace, null, CancellationToken.None)
            : ZipEncryptedWriter.Add(zip, sources, string.Empty, replace, password, null, CancellationToken.None);

    /// <summary>
    /// 入れるもの。<c>A/x.txt</c> はファイル (中身はそのパス)、<c>A/sub</c> は <c>f.txt</c> の入ったフォルダー、
    /// <c>C/x.txt</c> は <c>y.txt</c> の入ったフォルダー。
    /// </summary>
    private List<string> Sources(string sources)
        => [.. sources.Split('|').Select(path => path switch
        {
            "A/sub" or "B/sub" => Folder(path, "f.txt"),
            "C/x.txt" => Folder(path, "y.txt"),
            _ => Source(path, path),
        })];

    private string Source(string relative, string content)
    {
        var path = Path.Combine(_work.FullName, "src", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Folder(string relative, string file)
    {
        Source(relative + "/" + file, relative + "/" + file);
        return Path.Combine(_work.FullName, "src", relative);
    }

    /// <summary>書庫の項目の名前と中身。<c>keep.txt</c> は 1 つずつ書く道の書庫では読めない方式なので、中身を読まない。</summary>
    private static List<(string Name, string Content)> Read(string zip, string? password)
    {
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = password };
        var entries = new List<(string, string)>();
        foreach (ICSharpCode.SharpZipLib.Zip.ZipEntry entry in archive)
        {
            if (entry.IsDirectory || (entry.Name == "keep.txt" && entry.CompressionMethod == (ICSharpCode.SharpZipLib.Zip.CompressionMethod)12))
            {
                entries.Add((entry.Name, string.Empty));
                continue;
            }

            using var reader = new StreamReader(archive.GetInputStream(entry));
            entries.Add((entry.Name, reader.ReadToEnd()));
        }

        return entries;
    }
}
