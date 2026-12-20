using System.IO;

namespace Expzip.Archives;

/// <summary>形式を問わず書庫を読み込む入口 (#19)。</summary>
internal static class ArchiveReader
{
    /// <summary>書庫を開いて内容を読み取る。形式は拡張子から判断する。</summary>
    /// <param name="path">書庫ファイルのパス。</param>
    /// <param name="names">
    /// 名前の読み方 (#335)。ZIP と tar だけが使う。ほかの形式は名前を Unicode で持つか、別の決まりがあるので、
    /// いつもの読み方で開く。
    /// </param>
    /// <param name="progress">進捗の通知先。</param>
    /// <param name="cancellationToken">中断用。</param>
    /// <exception cref="InvalidDataException">書庫として解釈できない場合。</exception>
    /// <exception cref="IOException">ファイルを読めない場合。</exception>
    /// <exception cref="FormatUnavailableException">この環境では使えない形式の場合 (#221)。</exception>
    /// <exception cref="ArchiveTooLargeException">書庫が大きすぎて開けない場合 (#294)。</exception>
    /// <exception cref="OperationCanceledException">中断された場合。</exception>
    public static ArchiveContents Open(
        string path,
        NameReading names,
        IProgress<OpenProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // 自己解凍書庫は名前が .exe なので、中身も見て判断する (#32)
            var format = ArchiveFormats.Detect(path, cancellationToken);

            if (ArchiveFormats.UnavailableReason?.Invoke(format) is { } reason)
            {
                throw new FormatUnavailableException(reason);
            }

            return format switch
            {
                ArchiveFormat.Nsis => NsisReader.Open(path, progress, cancellationToken),
                ArchiveFormat.Pe => PeReader.Open(path, progress, cancellationToken),
                ArchiveFormat.Cab => CabReader.Open(path, progress, cancellationToken),
                ArchiveFormat.Msi => MsiReader.Open(path, progress, cancellationToken),
                ArchiveFormat.Burn => BurnReader.Open(path, progress, cancellationToken),
                ArchiveFormat.MsiExe => MsiExeReader.Open(path, progress, cancellationToken),
                ArchiveFormat.CabExe => CabReader.Open(path, progress, cancellationToken, format),
                ArchiveFormat.SevenZip => SharpArchiveReader.Open(path, format, NameReading.Default, progress, cancellationToken),
            ArchiveFormat.Rar => RarReader.Open(path, names, progress, cancellationToken),
                ArchiveFormat.Tar => SharpArchiveReader.Open(path, format, names, progress, cancellationToken),
                ArchiveFormat.GZip or ArchiveFormat.BZip2 or ArchiveFormat.Xz or ArchiveFormat.Zstandard
                    => CompressedFile.Open(path, format, progress, cancellationToken),

                // MSIX は名前を UTF-8 で持つ決まり
                ArchiveFormat.Msix => ZipArchiveReader.Open(path, NameReading.Default, progress, cancellationToken, format),

                // 拡張子で判別できなかったものは ZIP として試す。
                // 拡張子を変えただけの ZIP は珍しくなく、開けるなら開く
                _ => ZipArchiveReader.Open(path, names, progress, cancellationToken),
            };
        }
        catch (OutOfMemoryException)
        {
            // 組み立てかけの一覧はここで手放される。ほかのタブの中身には触っていない (#294)
            throw new ArchiveTooLargeException(ArchiveLimit.Memory);
        }
    }
}

/// <summary>
/// この環境では使えない形式を開こうとした (#221)。文は <see cref="ArchiveFormats.UnavailableReason"/> が返したもの。
/// </summary>
/// <remarks>壊れているのではないので、<see cref="InvalidDataException"/> とは分ける。</remarks>
internal sealed class FormatUnavailableException(string message) : IOException(message);
