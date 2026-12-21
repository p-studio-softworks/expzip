using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// CAB の取り出しで、中身をいったん受けずに書き出す側へそのまま流すこと (#516)。
/// 書き出しの上限は、実際に書き出した量だけを 1 つの累計で数える。
/// </summary>
public sealed class CabStreamingTests : IDisposable
{
    /// <summary>前は 16 MB を超えると一時ファイルに受けていた。それより大きくする。</summary>
    private const int BigLength = 20 * 1024 * 1024;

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
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 大きなファイルと小さなファイルを元と同じ中身で取り出す(bool compress)
    {
        var big = Random(BigLength, 1);
        var small = Encoding.ASCII.GetBytes("small file");
        var cab = MakeCab(compress, ("a.txt", small), ("big.bin", big), ("c.txt", small));
        var output = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;

        var result = Run(() => CabReader.Extract(cab, null, output, false, null, CancellationToken.None));

        Assert.True(result.Failed.Count == 0 && !result.Cancelled, string.Join(", ", result.Failed.Select(f => f.Reason)));
        Assert.Equal(3, result.Extracted);
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(output, "big.bin")));
        Assert.Equal(small, File.ReadAllBytes(Path.Combine(output, "a.txt")));
        Assert.Equal(small, File.ReadAllBytes(Path.Combine(output, "c.txt")));
        Assert.Empty(Directory.EnumerateFiles(output, "~*.tmp"));
    }

    [Fact]
    public void 飛ばしたファイルは書き出しの上限に数えない()
    {
        // 前は、受けた量を書き出した量と別に数えたので、飛ばしたファイルも数えて打ち切った
        var first = Random(3 * 1024 * 1024, 2);
        var second = Random(3 * 1024 * 1024, 3);
        var cab = MakeCab(compress: false, ("a.bin", first), ("b.bin", second));
        var output = Directory.CreateDirectory(Path.Combine(_root, "skip")).FullName;
        File.WriteAllText(Path.Combine(output, "a.bin"), "USER DATA");

        using var budget = CancellableCopy.LimitOutput(4 * 1024 * 1024);
        var result = Run(() => CabReader.Extract(cab, null, output, ExtractOverwrite.Only([]), null, CancellationToken.None));

        Assert.False(budget.Exceeded);
        Assert.False(result.Cancelled);
        Assert.Equal(["a.bin"], result.SkippedNames);
        Assert.Equal("USER DATA", File.ReadAllText(Path.Combine(output, "a.bin")));
        Assert.Equal(second, File.ReadAllBytes(Path.Combine(output, "b.bin")));
    }

    [Fact]
    public void 書き出した量が上限を超えたら打ち切り書きかけを残さない()
    {
        var cab = MakeCab(compress: true, ("a.bin", Random(3 * 1024 * 1024, 4)), ("b.bin", Random(3 * 1024 * 1024, 5)));
        var output = Directory.CreateDirectory(Path.Combine(_root, "limit")).FullName;

        using var budget = CancellableCopy.LimitOutput(4 * 1024 * 1024);
        var result = Run(() => CabReader.Extract(cab, null, output, false, null, CancellationToken.None));

        Assert.True(budget.Exceeded);
        Assert.True(result.Cancelled);
        Assert.False(File.Exists(Path.Combine(output, "b.bin")));
        Assert.Empty(Directory.EnumerateFiles(output, "~*.tmp"));
    }

    [Fact]
    public void 受け取る側が途中で読むのをやめても止まらずに次のファイルへ進む()
    {
        var cab = MakeCab(compress: true, ("a.bin", Random(BigLength, 6)), ("b.txt", "next"u8.ToArray()));
        var seen = new List<(string Name, long Read)>();

        Run(() =>
        {
            CabReader.Visit(cab, null, (entry, open) =>
            {
                using var content = open();
                var buffer = new byte[1000];
                seen.Add((entry.Name, content.Read(buffer)));
            }, CancellationToken.None);
            return 0;
        });

        Assert.Equal(["a.bin", "b.txt"], seen.Select(s => s.Name));
        Assert.Equal(4, seen[1].Read);
    }

    [Fact]
    public void 受け取る側の失敗は読み取りを打ち切って伝わる()
    {
        var cab = MakeCab(compress: true, ("a.bin", Random(BigLength, 7)), ("b.txt", "next"u8.ToArray()));
        var visited = new List<string>();

        var error = Assert.Throws<InvalidOperationException>(() => Run(() =>
        {
            CabReader.Visit(cab, null, (entry, _) =>
            {
                visited.Add(entry.Name);
                throw new InvalidOperationException("stop");
            }, CancellationToken.None);
            return 0;
        }));

        Assert.Equal("stop", error.Message);
        Assert.Equal(["a.bin"], visited);
    }

    /// <summary>止まらなくなったら落とす。</summary>
    private static T Run<T>(Func<T> action)
    {
        var task = Task.Run(action);
        Assert.True(((IAsyncResult)task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(60)), "終わらない");
        return task.GetAwaiter().GetResult();
    }

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);

        // 圧縮が効くように、前半は同じ並びにする
        Array.Fill(bytes, (byte)'x', 0, size / 2);
        return bytes;
    }

    /// <summary>makecab で CAB を作る。</summary>
    private string MakeCab(bool compress, params (string Name, byte[] Data)[] files)
    {
        var work = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var lines = new List<string>
        {
            ".Set CabinetNameTemplate=test.cab",
            $".Set DiskDirectoryTemplate={work}",
            ".Set Cabinet=on",
            $".Set Compress={(compress ? "on" : "off")}",
            ".Set MaxDiskSize=0",
        };

        foreach (var (entry, data) in files)
        {
            var source = Path.Combine(work, "src-" + entry);
            File.WriteAllBytes(source, data);
            lines.Add($"\"{source}\" \"{entry}\"");
        }

        var ddf = Path.Combine(work, "test.ddf");
        File.WriteAllLines(ddf, lines, Encoding.ASCII);
        SourceMarkTests.Run("makecab.exe", $"/F \"{ddf}\"", work);
        return Path.Combine(work, "test.cab");
    }
}
