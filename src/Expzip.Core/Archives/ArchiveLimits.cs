using System.IO;

namespace Expzip.Archives;

/// <summary>開ける書庫の大きさの上限 (#294)。受け取った書庫を開いただけで落ちないようにする。</summary>
internal static class ArchiveLimits
{
    /// <summary>
    /// フォルダーの階層の上限。これより深い書庫は開かない。
    /// </summary>
    /// <remarks>
    /// 階層が深いとスタックが溢れる。スタックの溢れは受け止められず、ほかのタブごと落ちる。
    /// いちばん浅いところで溢れるのはツリーの表示で、入れ子のレイアウトが再帰になる
    /// (1 段ずつ開いて約 110 段、一気に開いて 192 段で落ちる実測)。
    /// 120 KB の ZIP でも 3 万段にできるので、書庫の大きさでは防げない。
    /// </remarks>
    public const int MaxFolderDepth = 64;

    /// <summary>
    /// 項目 1 個に使うメモリの目安 (名前を除く)。ZIP / 7z で 500 万個を開いて測った値から決めた。
    /// </summary>
    public const int BytesPerEntry = 500;

    /// <summary>一覧に使ってよいメモリの上限。PC のメモリが多くても、これより増やさない。</summary>
    private const long MaxMemoryBudget = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// 一覧に使ってよいメモリ。PC のメモリの半分まで。
    /// </summary>
    /// <remarks>
    /// 項目の数だけでは決めない。長い名前は圧縮が効くので、数が少なくてもメモリを使い切れる。
    /// </remarks>
    public static long MemoryBudget => Math.Min(MaxMemoryBudget, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2);

    /// <summary>
    /// 伸長に使わせる辞書の大きさの上限 (#336、#514)。1 GB、かつ PC のメモリーの 4 分の 1 まで。
    /// </summary>
    /// <remarks>
    /// SharpCompress は書庫に書かれた辞書の大きさを、伸長を始める時点でそのまま確保する。
    /// 数十バイトの書庫に 4 GB と書けば、それだけでメモリーを使い切れる。
    /// RAR、7z の本体、xz、NSIS で同じ上限を使う。
    /// </remarks>
    public static long DictionaryLimit
        => Math.Min(1L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);

    /// <summary>辞書の大きさが上限を超えていれば断る (#514)。</summary>
    /// <param name="size">書庫に書かれた辞書の大きさ。</param>
    /// <exception cref="ArchiveTooLargeException">上限を超えている場合。</exception>
    public static void CheckDictionary(long size)
    {
        if (size > DictionaryLimit)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.Memory);
        }
    }

    /// <summary>LZMA の設定 (5 バイト) に書かれた辞書の大きさを確かめる (#514)。</summary>
    /// <param name="properties">LZMA の設定。1 バイト目の後ろの 4 バイトが辞書の大きさ。</param>
    /// <exception cref="ArchiveTooLargeException">上限を超えている場合。</exception>
    public static void CheckLzmaProperties(ReadOnlySpan<byte> properties)
    {
        if (properties.Length >= 5)
        {
            CheckDictionary(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(properties[1..]));
        }
    }

    /// <summary>LZMA2 の設定 (1 バイト) が表す辞書の大きさ。40 は 4 GB - 1、それより大きい値は決まりに無い。</summary>
    public static long Lzma2Dictionary(byte property)
        => property >= 40 ? uint.MaxValue : (long)(2 | (property & 1)) << (property / 2 + 11);

    /// <summary>パスの階層が上限を超えていれば断る。</summary>
    /// <param name="path">書庫の中のパス。</param>
    /// <param name="isFolder">パスの最後もフォルダーかどうか。</param>
    /// <exception cref="ArchiveTooLargeException">上限を超えている場合。</exception>
    public static void CheckDepth(string path, bool isFolder)
    {
        if (path.AsSpan().Count('/') + (isFolder ? 1 : 0) > MaxFolderDepth)
        {
            throw new ArchiveTooLargeException(ArchiveLimit.Depth);
        }
    }

    /// <summary>書庫に書き込む名前の階層が上限を超えていれば断る。開けない書庫を作らない。</summary>
    /// <param name="entryName">書庫の中の名前。フォルダーは末尾が <c>/</c>。</param>
    /// <exception cref="ArchiveTooLargeException">上限を超えている場合。</exception>
    public static void CheckDepthToWrite(string entryName)
    {
        var name = entryName.TrimEnd('/');

        CheckDepth(name, isFolder: name.Length != entryName.Length);
    }
}

/// <summary>
/// ファイル名まで暗号化された書庫 (7z、RAR) で、一覧を読めない (#294、#336)。壊れているのではないので、壊れているとは言わない。
/// </summary>
/// <remarks>
/// 7z と RAR5 は、パスワードを渡せば開ける (#539)。そのときは <see cref="PasswordFormat"/> に形式が入り、画面がパスワードを尋ねて開き直す。
/// 形式は、見出しの確かめで分かったもの。尋ねても開けないもの (RAR4、暗号の版を知らない RAR5、CRC の無い 7z の見出し) では
/// <see langword="null"/> で、今までどおり開かない。
/// </remarks>
/// <param name="inner">元の例外。</param>
/// <param name="passwordFormat">パスワードを渡せば開ける書庫の形式 (#539)。開けなければ <see langword="null"/>。</param>
/// <param name="isRar4">RAR4 の書庫か (#539)。理由の文を変える。</param>
internal sealed class EncryptedHeaderException(Exception inner, ArchiveFormat? passwordFormat = null, bool isRar4 = false)
    : IOException(inner.Message, inner)
{
    /// <summary>パスワードを渡せば開ける書庫の形式 (#539)。開けなければ <see langword="null"/>。</summary>
    public ArchiveFormat? PasswordFormat { get; } = passwordFormat;

    /// <summary>RAR4 の書庫か (#539)。</summary>
    public bool IsRar4 { get; } = isRar4;
}

/// <summary>どの上限で断ったか (#294)。</summary>
internal enum ArchiveLimit
{
    /// <summary>項目が多すぎる。名前が長すぎる場合も含む。</summary>
    Entries,

    /// <summary>フォルダーの階層が深すぎる。</summary>
    Depth,

    /// <summary>読んでいる途中でメモリが足りなくなった。</summary>
    Memory,

    /// <summary>パスワードから鍵を作る繰り返しが多すぎて、復号の準備に時間がかかりすぎる (#365)。</summary>
    KeyDerivation,
}

/// <summary>書庫が大きすぎて開けない (#294)。壊れているのではないので、壊れているとは言わない。</summary>
internal sealed class ArchiveTooLargeException(ArchiveLimit limit) : IOException($"Archive limit exceeded: {limit}")
{
    /// <summary>どの上限で断ったか。</summary>
    public ArchiveLimit Limit { get; } = limit;
}
