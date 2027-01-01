using System.IO;

namespace Expzip.Archives;

/// <summary>
/// 既存の書庫の書き換えが、ウイルス対策ソフトに止められた (#571)。書庫は元のまま残っている。
/// </summary>
/// <remarks>
/// <para>
/// 元の例外の文は Windows のもので、作業用ファイルのパスが入っている。アプリを使う人には見覚えの無い名前なので、
/// 画面には <see cref="Localization.Strings.Reason"/> で自前の文を出す。元の例外は <see cref="Exception.InnerException"/> に残す。
/// </para>
/// <para>
/// <see cref="IOException"/> から派生させ、書き換えの今ある受け口にそのまま乗せる。
/// </para>
/// </remarks>
internal sealed class VirusBlockedException(IOException inner)
    : IOException("Antivirus software blocked rewriting the archive.", inner)
{
    /// <summary>Windows の <c>ERROR_VIRUS_INFECTED</c> (225)。</summary>
    internal const int VirusInfected = unchecked((int)0x800700E1);

    /// <summary>
    /// 既存の書庫を書き換える。ウイルス対策ソフトに止められ、書庫が元のままなら <see cref="VirusBlockedException"/> にする。
    /// </summary>
    /// <remarks>
    /// 新しい書庫を作る処理や展開には使わない。「書庫は元のまま」という文が合わない。
    /// </remarks>
    /// <param name="archivePath">書き換える書庫。</param>
    /// <param name="rewrite">書き換える処理。</param>
    /// <exception cref="VirusBlockedException">止められて、書庫が元のままの場合。</exception>
    public static T Guard<T>(string archivePath, Func<T> rewrite)
    {
        var before = FileStamp.Read(archivePath);
        try
        {
            return rewrite();
        }
        catch (IOException ex) when (ex.HResult == VirusInfected)
        {
            // 書庫そのものが隔離されたときや、置き換えが済んだあとの失敗では、元のままとは言えない。元の例外のまま出す
            if (before == default || FileStamp.Read(archivePath) != before)
            {
                throw;
            }

            throw new VirusBlockedException(ex);
        }
    }
}
