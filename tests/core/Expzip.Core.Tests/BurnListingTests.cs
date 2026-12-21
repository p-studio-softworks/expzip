using System.Buffers.Binary;
using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// WiX Burn でまとめた exe の一覧を出すときに、目録のほかは伸長しないこと。
/// CAB の 1 ファイルを伸長している途中でも中断できること (#506)。
/// </summary>
public sealed class BurnListingTests : IDisposable
{
    /// <summary>画面の部品の大きさ。伸長すれば、そのぶんの中身を受け取る側へ渡す。</summary>
    private const int UxLength = 12 * 1024 * 1024;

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

    [Fact]
    public void 一覧では目録だけを伸長する()
    {
        var manifest = """
            <BurnManifest xmlns="http://wixtoolset.org/schemas/v4/2008/Burn">
              <UX><Payload SourcePath="u0" FilePath="big.bin" /></UX>
            </BurnManifest>
            """;
        var cab = MakeCab("ux.cab", compress: true, ("0", Encoding.UTF8.GetBytes(manifest)), ("u0", new byte[UxLength]));
        var exe = MakeBurn(cab);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var payloads = BurnReader.ReadLayout(exe);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(["UX/BurnManifest.xml", "UX/big.bin"], payloads.Select(static p => p.Path));
        Assert.Equal(UxLength, payloads[1].Length);
        Assert.True(allocated < UxLength / 4, $"一覧を出すのに {allocated:N0} バイトを確保した");
    }

    [Fact]
    public void 一ファイルを伸長している途中でも中断できる()
    {
        // 圧縮しない CAB。1 MB を読んだところで中断する。前は中断をファイルの切れ目でしか確かめず、全部を読んだ
        var cab = MakeCab("big.cab", compress: false, ("big", new byte[UxLength]));
        using var cancellation = new CancellationTokenSource();
        long read = 0;
        long received = 0;
        Exception? stopped = null;

        Assert.ThrowsAny<OperationCanceledException>(() => CabReader.Visit(
            () => new WatchedStream(File.OpenRead(cab), count =>
            {
                read += count;
                if (read > 1024 * 1024)
                {
                    cancellation.Cancel();
                }
            }),
            siblingFolder: null,
            wanted: static _ => true,
            (_, open) =>
            {
                // 中身は伸長するそばから届く (#516)。中断されたら、終わりではなく中止として届く
                using var content = open();
                var buffer = new byte[81920];
                try
                {
                    int got;
                    while ((got = content.Read(buffer)) > 0)
                    {
                        received += got;
                    }
                }
                catch (Exception ex)
                {
                    stopped = ex;
                    throw;
                }
            },
            cancellation.Token));

        Assert.IsType<OperationCanceledException>(stopped);
        Assert.True(received < UxLength, $"中断したのに {received:N0} バイトを最後まで受け取った");
        Assert.True(read < UxLength / 2, $"中断までに {read:N0} バイトを読んだ");
    }

    /// <summary>makecab で CAB を作る。中の名前は渡したとおり。</summary>
    private string MakeCab(string name, bool compress, params (string Name, byte[] Data)[] files)
    {
        var work = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var lines = new List<string>
        {
            $".Set CabinetNameTemplate={name}",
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

        var ddf = Path.Combine(work, name + ".ddf");
        File.WriteAllLines(ddf, lines, Encoding.ASCII);
        SourceMarkTests.Run("makecab.exe", $"/F \"{ddf}\"", work);
        return Path.Combine(work, name);
    }

    /// <summary>CAB を最初の入れ物にした、WiX Burn の形の exe を作る。署名は無い。</summary>
    private string MakeBurn(string cab)
    {
        var wixburn = new byte[52];
        var (image, pointers) = PeSample.Build([new PeSample.Section(".wixburn", 0x1000, wixburn)]);
        var cabData = File.ReadAllBytes(cab);

        var head = image.AsSpan(pointers[0]);
        BinaryPrimitives.WriteUInt32LittleEndian(head, 0x00F14300);
        BinaryPrimitives.WriteUInt32LittleEndian(head[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(head[24..], (uint)image.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head[40..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head[44..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head[48..], (uint)cabData.Length);

        var path = Path.Combine(_root, "bundle.exe");
        File.WriteAllBytes(path, [.. image, .. cabData]);
        return path;
    }

    /// <summary>読んだ量を知らせる流れ。</summary>
    private sealed class WatchedStream(Stream inner, Action<int> onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            onRead(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
