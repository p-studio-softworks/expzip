using System.IO;
using ICSharpCode.SharpZipLib.Zip;

// 標準ライブラリにも同じ名前の型があるため、こちら側の名前をはっきりさせる
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Expzip.Archives;

/// <summary>
/// ZIP書庫を書き換えるときの土台 (#38)。
/// </summary>
/// <remarks>
/// <para>
/// <b>なぜ <see cref="System.IO.Compression"/> を使わないか。</b>
/// <c>ZipArchiveMode.Update</c> は<b>書庫全体をメモリに載せる</b>。800MB の書庫から
/// 1件消すだけでヒープが 800MB まで伸び、数GB級では失敗する。実測では
/// SharpZipLib の更新が同じ操作を <b>1MB</b> で済ませた (#38)。
/// </para>
/// <para>
/// <b>変えないエントリは圧縮し直さない。</b> SharpZipLib は圧縮済みのデータを
/// そのまま写す。300件の書庫に1件足しても、元の300件は圧縮後サイズもCRCも
/// 変わらないことを確かめてある。
/// </para>
/// <para>
/// <b>元の書庫は書き換え終わるまで触らない。</b> SharpZipLib は別のファイルへ
/// 書いてから差し替える。途中で失敗しても元の書庫はバイト単位でそのまま残る。
/// 書き込みの失敗で書庫を壊すことが最も避けたい事態のため、この性質に頼る。
/// </para>
/// </remarks>
internal static class ZipUpdate
{
    /// <summary>
    /// 書き換えのために書庫を開く。
    /// </summary>
    /// <remarks>
    /// EFSフラグが立たないエントリ名の解釈に、一覧で使っているのと同じ判定器 (#13) を
    /// 渡す。こうしないと、従来の日本語書庫を書き換えたときに名前が化ける。
    /// 書庫のコメントは、読んだときのバイト列のまま書き戻す (#197)。
    /// </remarks>
    public static SharpZipFile Open(string archivePath, string? password = null)
        => Open(archivePath, password, new VerbatimText());

    /// <summary>
    /// 書き換えのために書庫を開く。書庫のコメントの読み方を指定する。
    /// </summary>
    /// <param name="comment">
    /// 書庫のコメントの読み方。別の書庫として作り直すときは、書き出す側にも同じものを渡す。
    /// 読んだときのバイト列のまま書き戻せる (#197)。
    /// </param>
    /// <exception cref="SplitDirectoryException">
    /// 索引が 2 つある書庫 (#396)。SharpZipLib は一覧と別の索引を読むので、書き換えると一覧の項目が消える。
    /// </exception>
    /// <exception cref="PrefixedZipEditException">
    /// 先頭にずれのある書庫 (#396)。SharpZipLib には先頭を隠さずに渡すので、ZIP64 では一覧と別の索引を読む。
    /// </exception>
    /// <remarks>
    /// 確かめてから SharpZipLib が開き直すまでのあいだに置き換わると、確かめは効かない。SharpZipLib の書き換えは
    /// パスで開く作りで、確かめた流れを渡せない。
    /// </remarks>
    public static SharpZipFile Open(string archivePath, string? password, VerbatimText comment)
    {
        ZipPrefix.EnsureEditable(archivePath);

        return new(archivePath)
        {
            Password = password,
            // 書き換えは、いつもの読み方の書庫だけ。選び直した書庫は書き換えない (#335)
            StringCodec = StringCodec.FromEncoding(NameReading.Default.Encoding)
                .WithZipArchiveCommentEncoding(comment),
        };
    }

    /// <summary>書き出す1件分のエントリを組み立てる。</summary>
    /// <param name="name">書庫内での名前。区切りは <c>/</c>。</param>
    /// <param name="method">圧縮方式。<see cref="CompressionChoice"/> が決める (#38)。</param>
    /// <param name="lastWriteTime">最終更新日時。</param>
    /// <remarks>
    /// 名前は UTF-8 + EFSフラグで書く。読み取りの CP932 判定 (#13) は古い書庫を
    /// 救うためのもので、こちらから書くものをあえて古い形式にする理由は無い。
    /// </remarks>
    public static ZipEntry NewEntry(string name, CompressionMethod method, DateTime lastWriteTime)
        => new(name)
        {
            CompressionMethod = method,
            IsUnicodeText = true,
            DateTime = lastWriteTime,
        };

    /// <summary>
    /// ディスク上のファイルを、中断を効かせながら渡す供給元。
    /// </summary>
    /// <remarks>
    /// SharpZipLib が中身を読むのは <c>CommitUpdate</c> の最中で、そこに割り込む
    /// 余地は無い。読み取りの側で中断を投げると書き換えが取りやめになり、元の書庫は
    /// そのまま残る。大きなファイルの追加を途中で止められるのはこのため。
    /// </remarks>
    /// <param name="path">読み出すファイル。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <param name="onRead">読んだバイト数の通知先。進捗に使う。</param>
    /// <param name="scope">読んでよい場所 (#366)。開いたあとで、実際の場所がこの中かを確かめる。</param>
    /// <param name="added">
    /// 追加で足すファイルか。足すファイルなら、読めなかったときに <see cref="AddSourceReadException"/> にして、
    /// どのファイルかを知らせる (#450)。Expzip の作業用のファイルでは、そのパスを見せないので包まない。
    /// </param>
    public sealed class FileSource(
        string path, CancellationToken cancellationToken, ReadScope? scope = null, Action<int>? onRead = null,
        bool added = false)
        : IStaticDataSource
    {
        public FileSource(string path, CancellationToken cancellationToken, Action<int>? onRead)
            : this(path, cancellationToken, null, onRead)
        {
        }

        public Stream GetSource()
        {
            if (!added)
            {
                return new WatchedStream(ReadScope.Open(scope, path), cancellationToken, onRead);
            }

            FileStream opened;
            try
            {
                opened = ReadScope.Open(scope, path);
            }
            catch (Exception ex) when (AddSourceReadException.Wraps(ex))
            {
                throw new AddSourceReadException(path, ex);
            }

            return new WatchedStream(new AddSourceStream(opened, path, cancellationToken), cancellationToken, onRead);
        }
    }

    /// <summary>メモリーの上のバイト列を渡す供給元。リンクの項目の中身 (指す先のパス) に使う (#366)。</summary>
    public sealed class BytesSource(byte[] content) : IStaticDataSource
    {
        public Stream GetSource() => new MemoryStream(content, writable: false);
    }

    /// <summary>読むたびに中断を確かめ、読んだ量を知らせる包み。</summary>
    private sealed class WatchedStream(
        Stream inner, CancellationToken cancellationToken, Action<int>? onRead) : Stream
    {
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
            cancellationToken.ThrowIfCancellationRequested();

            var read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                onRead?.Invoke(read);
            }

            return read;
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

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
