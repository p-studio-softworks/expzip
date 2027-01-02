using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Flows;

/// <summary>
/// 一緒に書き込む項目どうしの同じ名前 (#570)。移動、追加、新しい書庫の作成で、書き込む前に断るために使う。
/// 別々のフォルダーの <c>A/x.txt</c> と <c>B/x.txt</c> を一緒に書き込むと、同じ名前の項目が 2 個できるか、片方の中身が失われる。
/// </summary>
/// <remarks>
/// <para>
/// 比べ方は、移す先との重なり (<see cref="RenameFlow.TakenNames"/>) と同じく、フォルダーとファイルを分けず、
/// 大文字と小文字の違いは同じ名前とみなす。同じ名前のフォルダーどうし (<c>A/docs</c> と <c>B/docs</c>) も断る。
/// </para>
/// <para>
/// 書き込む側も、付け替えたあとの名前で確かめて止める (<see cref="ZipArchiveWriter.CheckNameCollision"/>)。
/// こちらは画面で断るためのもので、何が同じ名前かを挙げる。
/// </para>
/// </remarks>
internal static class SameNames
{
    /// <summary>同じ名前を、最初に出てきた書き方で 1 回ずつ返す。無ければ空。</summary>
    /// <param name="names">一緒に書き込む項目の名前。</param>
    public static List<string> Of(IEnumerable<string> names)
        => [.. names.GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.First())];

    /// <summary>ダイアログに並べる名前。5 個まで並べ、残りは数で言う。</summary>
    /// <param name="names">並べる名前。</param>
    public static string List(IReadOnlyList<string> names)
        => string.Join(Environment.NewLine, names.Take(5).Select(static name => "  " + name))
           + (names.Count > 5 ? Strings.More(names.Count - 5) : string.Empty);

    /// <summary>
    /// 開いている書庫へ追加する前の断り。選んだファイルとフォルダーの、書庫に入れる名前に同じものがあれば、その文。
    /// 無ければ <see langword="null"/>。書庫にもともとある項目との重なりは、このあとで尋ねる。
    /// </summary>
    /// <param name="sourcePaths">追加するファイルとフォルダー。</param>
    public static string? BeforeAdd(IReadOnlyList<string> sourcePaths)
        => Of(NamesInArchive(sourcePaths)) is { Count: > 0 } same
            ? Strings.AddSameNames(List(same))
            : null;

    /// <summary>
    /// ファイルとフォルダーから新しい書庫を作る前の断り。書庫に入れる名前に同じものがあれば、その文。無ければ <see langword="null"/>。
    /// </summary>
    /// <param name="sourcePaths">入れるファイルとフォルダー。</param>
    public static string? BeforeCreate(IReadOnlyList<string> sourcePaths)
        => BeforeCreate(NamesInArchive(sourcePaths));

    /// <summary>
    /// 書庫の中で選んだ項目から新しい書庫を作る前の断り (#207)。選んだ項目はどれも新しい書庫のいちばん上に来るので、
    /// その名前に同じものがあれば、その文。無ければ <see langword="null"/>。
    /// </summary>
    /// <param name="items">選んだ項目。</param>
    public static string? BeforeCreate(IReadOnlyList<NewArchiveItem> items)
        => BeforeCreate(items.Select(static item => item.Name));

    /// <summary>ディスクから選んだものの、書庫に入れる名前。ドライブ全体のように名前が付かないものは、追加のときに別の理由で断るので数えない。</summary>
    private static IEnumerable<string> NamesInArchive(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Select(ZipArchiveWriter.NameInArchive).Where(static name => name.Length > 0);

    private static string? BeforeCreate(IEnumerable<string> names)
        => Of(names) is { Count: > 0 } same ? Strings.CreateSameNames(List(same)) : null;
}
