using System.Buffers;
using System.IO;
using ICSharpCode.SharpZipLib.Checksum;

namespace Expzip.Archives;

/// <summary>中断要求を見ながらストリームをコピーする。</summary>
internal static class CancellableCopy
{
    /// <summary><see cref="Stream.CopyTo(Stream)"/> のデフォルトと同じ大きさ。</summary>
    private const int BufferSize = 81920;

    /// <summary>同期ドラッグ展開などで実展開バイト数に上限を設けるためのスコープ (#494)。</summary>
    private static readonly AsyncLocal<ExtractByteBudget?> CurrentBudget = new();

    /// <summary>
    /// この実行フロー内での総書き出しバイト数に上限を設定する (#494)。
    /// 書庫ヘッダーの展開後サイズが偽装されていても、実展開量が上限を超えた時点で即打ち切る。
    /// </summary>
    public static ExtractByteBudget LimitOutput(long maxBytes)
    {
        var previous = CurrentBudget.Value;
        var budget = new ExtractByteBudget(maxBytes, () => CurrentBudget.Value = previous);
        CurrentBudget.Value = budget;
        return budget;
    }

    private static void ConsumeBudget(int bytes) => CurrentBudget.Value?.Consume(bytes);

    /// <summary>CAB / MSI など一時受け皿へ先に書き出す形式で、受け皿の累計書き出し量が上限を超えたら即打ち切る (#494)。</summary>
    internal static void CheckStagedBytes(long stagedBytes) => CurrentBudget.Value?.CheckStaged(stagedBytes);

    /// <summary>
    /// 中断要求を確認しながらコピーする。
    /// </summary>
    /// <remarks>
    /// <see cref="Stream.CopyTo(Stream)"/> は途中で止められないため、大きな
    /// ファイルを1つ処理している間ずっと中断できなくなってしまう (#37)。
    /// </remarks>
    /// <exception cref="OperationCanceledException">中断が要求された場合。</exception>
    public static void Copy(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ConsumeBudget(read);
                destination.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 書庫の中身を書き出す。中身を読んでいる途中の失敗は、データが壊れているものとして投げ直す (#167)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 開けた後で読めなくなったなら、圧縮方式には対応していて、データのほうがおかしい。
    /// 知らない方式は開く時点で断られる。
    /// </para>
    /// <para>
    /// 壊れたデータに当たったときの例外は、ライブラリと方式ごとにばらばら
    /// (標準の Deflate は「unsupported compression method」の
    /// <see cref="InvalidDataException"/>、SharpZipLib は <c>StreamDecodingException</c>、
    /// SharpCompress は <c>ZlibException</c> や <c>DataErrorException</c>)。型で追いかけると
    /// 拾い漏れて画面ごと止まり、文で見分けると「対応していない圧縮方式」と取り違える。
    /// </para>
    /// <para>
    /// 読めても壊れていることがある。標準の ZIP の実装は CRC を照合しないため、
    /// 格納 (圧縮しない) の項目は壊れていても最後まで読めてしまう (#168)。
    /// 書き出しながら CRC を計算し、書庫に書かれた値と照合する。
    /// 256 MB で 90 ms ほどで、書き出す時間より短い。
    /// </para>
    /// </remarks>
    /// <param name="source">項目の中身。</param>
    /// <param name="destination">書き出し先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="expectedCrc">
    /// 書庫に書かれた CRC。分からない場合は -1 で、照合しない
    /// (tar は持たない。AES の ZIP は欄を 0 で書く)。
    /// </param>
    /// <exception cref="DamagedDataException">中身を読めなかった場合、または CRC が合わなかった場合。</exception>
    /// <exception cref="OperationCanceledException">中断が要求された場合。</exception>
    /// <param name="expectedLength">
    /// 書庫に書かれた大きさ。分からない場合は -1 で、照合しない。途中で切れた tar は、読み手が黙って終わるので、
    /// 大きさで見つける (#320)。超える分は書き出さずに、その時点で止める (#515)。
    /// </param>
    public static void CopyContent(
        Stream source, Stream destination, CancellationToken cancellationToken, long expectedCrc,
        long expectedLength = -1)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var crc = new Crc32();
        long written = 0;
        try
        {
            int read;
            while ((read = ReadContent(source, buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 書かれた大きさを超えたら、その時点で止める (#515)。書き終えてから比べると、伸長し続ける中身で
                // 一時ファイルがディスクを使い切るまで書き続ける
                if (expectedLength >= 0 && read > expectedLength - written)
                {
                    throw new DamagedDataException(new InvalidDataException(
                        $"Length mismatch: expected {expectedLength}, read exceeded limit."));
                }

                ConsumeBudget(read);
                crc.Update(new ArraySegment<byte>(buffer, 0, read));
                destination.Write(buffer, 0, read);
                written += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (expectedLength >= 0 && written != expectedLength)
        {
            throw new DamagedDataException(new InvalidDataException(
                $"Length mismatch: expected {expectedLength}, got {written}."));
        }

        if (expectedCrc >= 0 && crc.Value != expectedCrc)
        {
            throw new DamagedDataException(new InvalidDataException(
                $"CRC mismatch: expected {expectedCrc:X8}, got {crc.Value:X8}."));
        }
    }

    private static int ReadContent(Stream source, byte[] buffer)
    {
        try
        {
            return source.Read(buffer, 0, buffer.Length);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            throw new DamagedDataException(ex);
        }
    }

    /// <summary>
    /// 書庫を開く途中でライブラリが投げる、データの壊れによる例外か (#294)。
    /// </summary>
    /// <remarks>
    /// 壊れたデータに当たると、SharpCompress は独自の例外のほかに範囲外や null 参照なども投げる。
    /// 受け口を抜けると、英語の文がそのまま画面に出る。
    /// </remarks>
    public static bool IsLibraryFailure(Exception ex)
        => ex is NullReferenceException or IndexOutOfRangeException or ArgumentException or ArithmeticException
            or InvalidOperationException or InvalidCastException or FormatException
           || (ex is SharpCompress.Common.SharpCompressException
               && ex is not SharpCompress.Common.CryptographicException);

    /// <summary>読み取りの失敗のうち、データが壊れていると見てよいもの。</summary>
    /// <remarks>
    /// 書庫のファイルそのものを読めない (ほかのプログラムが使用中など) ときは、
    /// そちらの理由のほうが役に立つので残す。途中で尽きた場合 (<see cref="EndOfStreamException"/>) は
    /// 書庫が途中で切れているので、壊れている側に入れる。
    /// パスワードの誤りは別の知らせ方があるので触らない (#20)。
    /// </remarks>
    internal static bool IsDamage(Exception ex)
        => ex is EndOfStreamException
           || ex is not (OperationCanceledException or OutOfMemoryException
               or IOException or UnauthorizedAccessException or NotSupportedException
               or System.Security.Cryptography.CryptographicException
               or SharpCompress.Common.CryptographicException);
}

/// <summary>
/// 読み終えたときに大きさと CRC を照らし合わせる流れ (#438、#363)。ハッシュ値のように、中身を読み通すだけの所で使う。
/// </summary>
/// <remarks>
/// 違うパスワードが確かめを偶然通ったり、壊れた書庫が途中で終わったりすると、壊れた中身や途中までのハッシュ値が出る。
/// 読んでいる途中の失敗および正常終了後の閉じ失敗は、<see cref="CancellableCopy.CopyContent"/> と同じく <see cref="DamagedDataException"/> にそろえる。
/// キャンセルやパスワード誤り等の既存例外が起きた後の <see cref="Dispose(bool)"/> では元の例外を上書きしない。
/// </remarks>
/// <param name="inner">項目の中身。</param>
/// <param name="expectedCrc">書庫に書かれた CRC。分からない場合は -1 で、照らし合わせない。</param>
/// <param name="expectedLength">書庫に書かれた大きさ。分からない場合は -1 で、照らし合わせない。</param>
/// <param name="cancellationToken">中断用。</param>
internal sealed class CrcCheckedStream(
    Stream inner, long expectedCrc, long expectedLength = -1, CancellationToken cancellationToken = default) : Stream
{
    private readonly Crc32 _crc = new();
    private long _read;
    private bool _checked;
    private bool _failed;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read;
        try
        {
            read = inner.Read(buffer, offset, count);
        }
        catch (Exception ex) when (CancellableCopy.IsDamage(ex))
        {
            _failed = true;
            throw new DamagedDataException(ex);
        }
        catch
        {
            _failed = true;
            throw;
        }

        if (read > 0)
        {
            if (expectedLength >= 0 && read > expectedLength - _read)
            {
                _failed = true;
                throw new DamagedDataException(new InvalidDataException(
                    $"Length mismatch: expected {expectedLength}, read exceeded limit."));
            }

            _read += read;
            _crc.Update(new ArraySegment<byte>(buffer, offset, read));
        }
        else if (!_checked && count > 0)
        {
            _checked = true;
            if (expectedLength >= 0 && _read != expectedLength)
            {
                _failed = true;
                throw new DamagedDataException(new InvalidDataException(
                    $"Length mismatch: expected {expectedLength}, got {_read}."));
            }

            if (expectedCrc >= 0 && _crc.Value != expectedCrc)
            {
                _failed = true;
                throw new DamagedDataException(new InvalidDataException(
                    $"CRC mismatch: expected {expectedCrc:X8}, got {_crc.Value:X8}."));
            }
        }

        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                inner.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && (_failed || cancellationToken.IsCancellationRequested))
            {
                // 既に中断・誤パスワード・読取エラーが起きているときは、後始末の例外で元の例外を上書きしない (#363)
            }
            catch (Exception ex) when (ex is not WrongPasswordException
                                       and not System.Security.Cryptography.CryptographicException
                                       and not SharpCompress.Common.CryptographicException
                                       && (CancellableCopy.IsLibraryFailure(ex) || CancellableCopy.IsDamage(ex)))
            {
                throw new DamagedDataException(ex);
            }
        }

        base.Dispose(disposing);
    }
}

/// <summary>書庫の中身を読んでいる途中で、データが壊れていると分かった (#167)。</summary>
/// <remarks>
/// <see cref="IOException"/> から派生させ、今ある受け止め方にそのまま乗せる
/// (<see cref="InvalidDataException"/> は派生できない)。展開の失敗を拾う所は、どこも
/// <see cref="IOException"/> を拾っている。
/// 文は固定にする。元の文をそのまま持つと、「compress」を含むかで方式の違いを
/// 見分けている所 (#66) に取り違えられる。
/// </remarks>
internal sealed class DamagedDataException(Exception inner)
    : IOException("The archive data is damaged.", inner);

/// <summary>
/// 書き出しバイト数の累計上限を見張る (#494)。並列展開からも安全に数え、上限を超えたら中断を投げる。
/// </summary>
internal sealed class ExtractByteBudget(long limit, Action restore) : IDisposable
{
    private long _written;
    private int _exceeded;
    private int _disposed;

    /// <summary>実書き出し量が上限を超えて打ち切ったか。</summary>
    public bool Exceeded => Volatile.Read(ref _exceeded) != 0;

    internal void Consume(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        if (Interlocked.Add(ref _written, bytes) > limit)
        {
            Interlocked.Exchange(ref _exceeded, 1);
            throw new OperationCanceledException();
        }
    }

    internal void CheckStaged(long stagedBytes)
    {
        if (stagedBytes > limit)
        {
            Interlocked.Exchange(ref _exceeded, 1);
            throw new OperationCanceledException();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            restore();
        }
    }
}
