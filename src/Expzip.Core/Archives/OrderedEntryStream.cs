using System.IO;
using SharpCompress.Readers;

namespace Expzip.Archives;

/// <summary>
/// 先頭から順に読む道 (ソリッドの 7z と RAR) で、項目 1 個の中身を読む流れ (#547)。
/// 読めなかった項目があっても、後ろの無事な項目を読み進められるようにする。
/// </summary>
/// <remarks>
/// <para>
/// SharpCompress (0.51.0 で確認) は、読む途中で失敗した項目の流れを閉じると、読み手 (<see cref="IReader"/>) ごと取りやめにし、次の項目へ
/// 進めなくする。1 個が壊れているだけで、後ろの無事なファイルまで取り出せなくなるので、失敗した項目の流れは閉じずに手放す。
/// </para>
/// <para>
/// 7z は、塊を伸長する流れを読み手が持ち、次の塊へ移るときと読み手を閉じるときに閉じる。手放しても何も残らない。
/// 伸長に失敗した塊の残りは読めないが、次の塊は読める。
/// </para>
/// <para>
/// RAR は、次の見出しを読む位置が、項目の圧縮データの終わりで決まる。手放すのは、書かれた大きさまで読み終えて、照合の値だけが
/// 合わなかったときに限る。途中で失敗したときは、今の位置が分からないので、SharpCompress に任せて読み手を止める。
/// </para>
/// </remarks>
internal sealed class OrderedEntryStream : Stream
{
    private readonly Stream _inner;

    /// <summary>手放してよいのが、書かれた大きさまで読んだときだけなら、その大きさ。いつでもよければ -1。</summary>
    private readonly long _boundary;

    private long _read;

    private bool _abandon;

    private OrderedEntryStream(Stream inner, long boundary)
    {
        _inner = inner;
        _boundary = boundary;
    }

    /// <summary>7z の今の項目を開く。</summary>
    public static Stream OpenSevenZip(IReader reader) => new OrderedEntryStream(reader.OpenEntryStream(), -1);

    /// <summary>RAR の今の項目を開く。</summary>
    public static Stream OpenRar(IReader reader)
    {
        var size = Math.Max(0, reader.Entry.Size);
        return new OrderedEntryStream(reader.OpenEntryStream(), size);
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        try
        {
            var read = _inner.Read(buffer, offset, count);
            _read += read;
            return read;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _abandon = _boundary < 0 || _read == _boundary;
            throw;
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_abandon)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
