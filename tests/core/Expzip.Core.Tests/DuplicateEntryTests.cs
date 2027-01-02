using System.IO.Compression;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// パスワードの無い書庫に、同じ名前の項目がもともと 2 個あるとき (#570)。ほかのツールで作った書庫や、前の版の Expzip で
/// 同じ名前を 2 個入れた書庫で起きる。書き換えの部品 (SharpZipLib) が書き換えを始められないので、
/// 理由の分かる失敗として、書庫を変えずに止める。
/// </summary>
public sealed class DuplicateEntryTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipDuplicateEntry");

    public void Dispose() => _work.Delete(recursive: true);

    public static TheoryData<string> Operations() => ["Rename", "Move", "Delete", "CreateFolder", "AddSerial"];

    [Theory]
    [MemberData(nameof(Operations))]
    public void 同じ名前の項目がもともと二個ある書庫の書き換えは書庫を変えずに止める(string operation)
    {
        var zip = Duplicated(serial: operation == "AddSerial");
        var before = File.ReadAllBytes(zip);

        var ex = Assert.Throws<DuplicateEntryException>(() => Run(operation, zip));

        Assert.Equal(Localization.Strings.DuplicateEntries, Localization.Strings.Reason(ex));
        Assert.Equal(before, File.ReadAllBytes(zip));
        Assert.Equal([zip], Directory.GetFiles(_work.FullName));
    }

    [Fact]
    public void 並列の道の追加とコメントは今までどおり書き換える()
    {
        // どちらも SharpZipLib の書き換えを通らないので、同じ名前がもともと 2 個あっても止まらない
        var zip = Duplicated(serial: false);
        var source = Path.Combine(Directory.CreateTempSubdirectory("ExpzipDuplicateEntrySource").FullName, "added.txt");
        File.WriteAllText(source, "added");
        try
        {
            Assert.Equal(1, ZipArchiveWriter.Add(zip, [source], string.Empty, replaceExisting: true, null, CancellationToken.None).Added);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(source)!, recursive: true);
        }

        ZipComment.Write(zip, "comment");

        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(["added.txt", "docs/a.txt", "dup.txt", "dup.txt", "top.txt"], archive.Entries.Select(static e => e.FullName).Order());
        Assert.Equal("comment", archive.Comment);
    }

    private void Run(string operation, string zip)
    {
        switch (operation)
        {
            case "Rename":
                ZipArchiveWriter.Rename(zip, "top.txt", "renamed.txt", isFolder: false, null, CancellationToken.None);
                break;
            case "Move":
                ZipArchiveWriter.Move(zip, [new PathChange("top.txt", "docs/top.txt", IsFolder: false)], null, CancellationToken.None);
                break;
            case "Delete":
                ZipArchiveWriter.Delete(zip, new HashSet<string> { "top.txt" }, [], CancellationToken.None);
                break;
            case "CreateFolder":
                ZipArchiveWriter.CreateFolder(zip, "new", CancellationToken.None);
                break;
            case "AddSerial":
                var source = Path.Combine(Directory.CreateTempSubdirectory("ExpzipDuplicateEntrySource").FullName, "added.txt");
                File.WriteAllText(source, "added");
                try
                {
                    ZipArchiveWriter.Add(zip, [source], string.Empty, replaceExisting: true, null, CancellationToken.None);
                }
                finally
                {
                    Directory.Delete(Path.GetDirectoryName(source)!, recursive: true);
                }

                break;
        }
    }

    /// <summary><c>dup.txt</c> が 2 個と、<c>top.txt</c>、<c>docs/a.txt</c> の入った書庫。</summary>
    /// <param name="serial">追加が 1 つずつ書く道を通るよう、方式の番号を写せないものにする。</param>
    private string Duplicated(bool serial)
    {
        var zip = Path.Combine(_work.FullName, "dup.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "dup.txt", "dup.txt", "top.txt", "docs/a.txt" })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.NoCompression).Open());
                writer.Write(name);
            }
        }

        if (serial)
        {
            SameNameAddTests.MarkUncarriable(zip);
        }

        return zip;
    }
}
