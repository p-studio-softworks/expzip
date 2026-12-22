using System.IO.Compression;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// ZIP のパスワードは長さを限らない (#365)。127 文字の上限は 7z だけのもので、ZIP は #365 の前と同じく
/// 128 文字以上のパスワードも付けられ、変えられ、尋ねられて読める。
/// </summary>
public sealed class ZipLongPasswordTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ExpzipCoreTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ZIPの形式には尋ねるときの長さの上限が無い()
    {
        Assert.Null(ArchivePasswords.MaxLengthFor(ArchiveFormat.Zip));
        Assert.Null(ArchivePasswords.MaxLengthFor(ArchiveFormat.Msix));
    }

    [Theory]
    [InlineData(128)]
    [InlineData(300)]
    public void 長いパスワードを付けて変えて読める(int length)
    {
        var first = Password(length, 'あ');
        var second = Password(length + 1, 'い');
        var archive = Path.Combine(_root, "long.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("a.txt").Open());
            writer.Write("contents of a");
        }

        // 付ける
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, null, first, null, CancellationToken.None));
        Assert.Equal(PasswordCheck.Correct, Check(archive, first));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, first[..127]));

        // 変える
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, first, second, null, CancellationToken.None));
        Assert.Equal(PasswordCheck.Correct, Check(archive, second));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, first));

        // 展開する
        var output = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Zip, NameReading.Default, null, output, false, null, CancellationToken.None,
            password: second);
        Assert.True(result.Failed.Count == 0 && result.Rejected.Count == 0 && !result.PasswordMismatch);
        Assert.Equal("contents of a", File.ReadAllText(Path.Combine(output, "a.txt")));
    }

    private static string Password(int length, char head) => head + new string('x', length - 1);

    private static PasswordCheck Check(string archive, string password)
        => ArchivePasswords.Check(archive, ArchiveFormat.Zip, password, NameReading.Default, null).Outcome;
}
