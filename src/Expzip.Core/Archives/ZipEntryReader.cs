using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using ICSharpCode.SharpZipLib.Zip;
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Expzip.Archives;

/// <summary>
/// SharpZipLib で ZIP の項目の中身を開く入り口 (#452)。AES の項目は、読み終えたときに必ず認証の値を確かめる。
/// </summary>
/// <remarks>
/// <para>
/// SharpZipLib (1.4.2) は、AES の項目の認証の値を、暗号化された部分を最後まで読んだときにだけ確かめる
/// (<c>ZipAESStream</c> が先読みを満たせなくなったとき)。Deflate と BZip2 の項目では、展開が終わったところで
/// 読むのをやめるので、最後まで読まないことがある。いちばんよく起きるのは、暗号化された部分の大きさが
/// 4096 バイト (Deflate が下の流れから一度に読む大きさ) のちょうど倍数のとき。Deflate の終わりの後ろにデータを
/// 付け足された項目でも起きる。AE-2 は CRC の欄が 0 なので、CRC でも確かめられない。
/// </para>
/// <para>
/// そこで、展開の流れが 0 を返したときに、その下の <c>ZipAESStream</c> を最後まで読み捨てる。最後まで読むと
/// SharpZipLib が認証の値を確かめ、合わなければ <see cref="ZipException"/> を投げる。読むのは項目の圧縮後の
/// 大きさまでで、その先は読まない (SharpZipLib の <c>PartialInputStream</c> が区切る)。
/// </para>
/// <para>
/// <c>ZipAESStream</c> は SharpZipLib の internal の型で、展開の流れの private の欄 (1.4.2 では
/// <c>InflaterInputStream.baseInputStream</c> と <c>BZip2InputStream.baseStream</c>) に入っている。
/// リフレクションで読むので、SharpZipLib を上げて作りが変わると見つからなくなる。そのときは黙って確かめずに
/// 進まず、AES の項目を開かずに止める (<see cref="DamagedDataException"/>)。知らせは「壊れている」や
/// 「パスワードで読めない」になり原因と合わないが、テスト (<c>AesAuthenticationTests</c>) が落ちるので、出す前に気付ける。
/// </para>
/// </remarks>
internal static class ZipEntryReader
{
    /// <summary>SharpZipLib の AES の復号の流れ。internal の型なので名前で引く。</summary>
    private static readonly Type? AesStreamType =
        typeof(SharpZipFile).Assembly.GetType("ICSharpCode.SharpZipLib.Encryption.ZipAESStream");

    /// <summary>展開の流れの型ごとの、流れが入る欄。<c>ZipAESStream</c> はこのどれかに入る。並列の検査からも引く。</summary>
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> StreamFields = new();

    /// <summary>項目の中身を開く。AES の項目は、読み終えたときに認証の値を確かめる流れで包む。</summary>
    /// <remarks>
    /// 認証の値を確かめるのは、呼ぶ側が <see cref="Stream.Read(byte[], int, int)"/> で 0 を受け取ったとき。呼ぶ側は 0 が返るまで
    /// 読むこと。中身の大きさのぶんだけ読んでやめると、認証の値を確かめない。
    /// </remarks>
    /// <param name="zip">書庫。</param>
    /// <param name="entry">項目。</param>
    /// <param name="cancellationToken">読み捨ての途中で見る中止の印。</param>
    /// <exception cref="DamagedDataException">
    /// AES の項目で、<c>ZipAESStream</c> を見つけられなかった場合 (SharpZipLib の作りが変わったとき)。
    /// </exception>
    /// <exception cref="AesOpenException">
    /// SharpZipLib が扱える AES の項目を、SharpZipLib で開けなかった場合。<see cref="ZipMethodFallback"/> は開き直さない。
    /// </exception>
    public static Stream Open(SharpZipFile zip, ZipEntry entry, CancellationToken cancellationToken)
    {
        Stream stream;
        try
        {
            stream = zip.GetInputStream(entry);
        }
        catch (Exception ex) when (IsReadableAes(entry)
                                   && ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // 書庫のファイルそのものを読めないときも包む。包まないと ZipMethodFallback が SharpCompress で開き直して読む。
            // 受ける側は ArchiveUnreadable を見て元の例外に戻す。書き換えでパスワードを忘れさせないため
            throw new AesOpenException(ex);
        }

        return Authenticated(stream, entry, cancellationToken);
    }

    /// <summary>
    /// SharpZipLib が読める AES の項目か (鍵長が 128・256 ビットで、方式が格納・Deflate・BZip2)。
    /// </summary>
    /// <remarks>
    /// この項目を SharpZipLib で開けなかったとき、SharpCompress (0.51.0) で開き直して読ませない。SharpCompress は、Deflate の
    /// 終わりの後ろにデータが付いた AES の項目で、認証の値を流れを閉じるときまで確かめないことがある (#452)。開き直しが要るのは、
    /// SharpZipLib が扱えない鍵長 (AES-192) と方式 (AES の中の LZMA など) だけ。
    /// </remarks>
    internal static bool IsReadableAes(ZipEntry entry)
        => entry.IsCrypted && entry.AESKeySize is 128 or 256 && entry.CanDecompress;

    /// <summary>開いた流れを、AES の項目なら認証の値を確かめる流れで包む。見つけられなければ流れを閉じて投げる。</summary>
    internal static Stream Authenticated(Stream stream, ZipEntry entry, CancellationToken cancellationToken)
    {
        // SharpZipLib が AES で復号するのは、この 2 つがそろった項目 (ZipEntry.CompressionMethodForHeader)
        if (!entry.IsCrypted || entry.AESKeySize <= 0)
        {
            return stream;
        }

        // 格納の項目は ZipAESStream そのもの。0 を返す前に必ず認証の値を確かめる
        if (AesStreamType is not null && stream.GetType() == AesStreamType)
        {
            return stream;
        }

        var aes = FindAesStream(stream);
        if (aes is null)
        {
            stream.Dispose();
            throw new DamagedDataException(new NotSupportedException(
                "The AES stream of SharpZipLib was not found, so the authentication code cannot be checked."));
        }

        return new AuthenticatedStream(stream, aes, cancellationToken);
    }

    /// <summary>展開の流れの中の <c>ZipAESStream</c>。無ければ <see langword="null"/>。</summary>
    internal static Stream? FindAesStream(Stream stream)
    {
        if (AesStreamType is null)
        {
            return null;
        }

        var fields = StreamFields.GetOrAdd(stream.GetType(), static type =>
        {
            var found = new List<FieldInfo>();
            for (var t = type; t is not null && t != typeof(Stream); t = t.BaseType)
            {
                foreach (var candidate in t.GetFields(
                             BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (typeof(Stream).IsAssignableFrom(candidate.FieldType))
                    {
                        found.Add(candidate);
                    }
                }
            }

            return [.. found];
        });

        // 欄を覚えても、中身は流れごとに確かめる
        foreach (var field in fields)
        {
            if (field.GetValue(stream) is Stream value && value.GetType() == AesStreamType)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// SharpZipLib が読める AES の項目を、SharpZipLib で開けなかった (#452)。違うパスワード、または見出しの欄の食い違いなど。
    /// </summary>
    /// <remarks>
    /// <see cref="ZipMethodFallback.Open"/> は、これを受けたときは SharpCompress の中身を使わない。パスワードが違うかを
    /// 見分けるためだけに開き直す。<see cref="IOException"/> なので、呼ぶ側の受け口は変えずに済む。
    /// </remarks>
    internal sealed class AesOpenException(Exception inner)
        : IOException("The AES entry could not be opened.", inner)
    {
        /// <summary>
        /// 書庫のファイルそのものを読めなかった (型がちょうど <see cref="IOException"/> のもの、または
        /// <see cref="UnauthorizedAccessException"/>)。受ける側は開き直さず、<see cref="Rethrow"/> で元の例外に戻す。
        /// </summary>
        public bool ArchiveUnreadable { get; } =
            inner is UnauthorizedAccessException || inner.GetType() == typeof(IOException);

        /// <summary>元の例外を、元の呼び出しの記録のまま投げ直す。</summary>
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        public void Rethrow() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(InnerException!);
    }

    /// <summary>
    /// 展開の流れが 0 を返したときに、下の <c>ZipAESStream</c> を最後まで読み捨てて、認証の値を確かめさせる流れ。
    /// </summary>
    /// <remarks>
    /// 作るのは <see cref="Read(byte[], int, int)"/> だけ。<see cref="Stream"/> のほかの読み方 (Span、非同期、CopyTo) は
    /// 既定でここを通るので、読み捨てを抜けない。読み捨てで失敗したら、次に読まれたときも同じ失敗を投げる。
    /// </remarks>
    private sealed class AuthenticatedStream(Stream inner, Stream aes, CancellationToken cancellationToken) : Stream
    {
        private bool _verified;
        private Exception? _failure;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_failure);
            }

            var read = inner.Read(buffer, offset, count);
            if (read == 0 && count > 0 && !_verified)
            {
                try
                {
                    Drain();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _failure = ex;
                    throw;
                }

                _verified = true;
            }

            return read;
        }

        /// <summary>認証の値まで読む。SharpZipLib が最後の読みで確かめ、合わなければ投げる。</summary>
        private void Drain()
        {
            var scratch = new byte[4096];
            while (aes.Read(scratch, 0, scratch.Length) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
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
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
