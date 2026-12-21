using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>中身の書き出し (<see cref="CancellableCopy.CopyContent"/>) で、書かれた大きさを超えたらその時点で止める (#515)。</summary>
public sealed class CancellableCopyTests
{
    [Fact]
    public void 書かれた大きさを超える中身はその時点で止めて超えた分を書かない()
    {
        // 終わらない中身。止めなければ、読める限り書き続ける
        using var source = new EndlessStream(readsBeforeFailing: 100);
        using var destination = new MemoryStream();

        Assert.Throws<DamagedDataException>(() => CancellableCopy.CopyContent(
            source, destination, CancellationToken.None, expectedCrc: -1, expectedLength: 10));

        Assert.Equal(1, source.Reads);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public void 何回か読んだ後で超えたときも超えた回の分は書かない()
    {
        using var source = new EndlessStream(readsBeforeFailing: 100, chunk: 1000);
        using var destination = new MemoryStream();

        Assert.Throws<DamagedDataException>(() => CancellableCopy.CopyContent(
            source, destination, CancellationToken.None, expectedCrc: -1, expectedLength: 2500));

        Assert.Equal(3, source.Reads);
        Assert.Equal(2000, destination.Length);
    }

    [Fact]
    public void 書かれた大きさちょうどなら書き出す()
    {
        var data = new byte[3000];
        new Random(1).NextBytes(data);
        using var destination = new MemoryStream();

        CancellableCopy.CopyContent(new MemoryStream(data), destination, CancellationToken.None, expectedCrc: -1, expectedLength: data.Length);

        Assert.Equal(data, destination.ToArray());
    }

    [Fact]
    public void 書かれた大きさより短ければ読み終えてから壊れていると言う()
    {
        using var destination = new MemoryStream();

        Assert.Throws<DamagedDataException>(() => CancellableCopy.CopyContent(
            new MemoryStream(new byte[100]), destination, CancellationToken.None, expectedCrc: -1, expectedLength: 101));
    }

    /// <summary>読むたびに同じ大きさを返し続ける流れ。決めた回数を超えて読まれたら落とす。</summary>
    private sealed class EndlessStream(int readsBeforeFailing, int chunk = 81920) : Stream
    {
        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Assert.True(++Reads <= readsBeforeFailing, "書かれた大きさを超えても読み続けた");
            var n = Math.Min(count, chunk);
            buffer.AsSpan(offset, n).Fill(0x41);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
