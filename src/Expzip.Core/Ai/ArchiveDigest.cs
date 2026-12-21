using System.Globalization;
using System.IO;
using System.Text;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Ai;

/// <summary>
/// お手本書庫から、AI に見せる「形」だけを取り出したもの (#25)。
/// </summary>
/// <remarks>
/// <para>
/// **送るのはファイル名とフォルダ構成だけで、ファイルの中身は一切送らない**
/// (仕様書 10.4節、確定方針)。ここで作った文字列がそのまま送られるものであり、
/// 送る前に利用者にそのまま見せる。見せられない形では作らない。
/// </para>
/// <para>
/// **名前は JSON の文字列にして並べる** (#512)。名前は書庫を作った人が自由に付けられるので、
/// 改行を入れて見出しを装ったり、AI への指示のような文を書いたりできる。文字列の中に閉じ込め、
/// 制御文字と書式文字はエスケープして、一覧の形を名前の側から崩せないようにする。
/// 一覧がデータであって指示ではないことは、頼み方 (<c>RulePromptSystem</c>) にも書く。
/// </para>
/// <para>
/// **全部は送らない。**この PC にある zip 126 個を数えたところ、エントリ数は
/// 中央値 5、90% が 634 以下、96% が 1000 以下だが、最大は 21,238 個で、
/// 名前だけで 1.5MB になった。丸ごと送ると、ごく一部の書庫のために毎回の
/// やり取りが重くなる。
/// </para>
/// <para>
/// 削り方は「何を読み取ってほしいか」から決めている。
/// </para>
/// <list type="bullet">
///   <item>
///     **フォルダは全部出す**(<see cref="MaxFolders"/> まで)。読み取ってほしいのは
///     構成そのもので、フォルダは数が少ない。最大の書庫でも 183 個しかなかった。
///   </item>
///   <item>
///     **ルート直下のファイルは全部出す**。「ルート直下に README.txt が必須」の
///     ような規則は、ルートを端折ると読み取れない。
///   </item>
///   <item>
///     **深いところのファイルはフォルダごとに数個だけ**。命名の癖を見るのに
///     何百個も要らない。
///   </item>
///   <item>
///     **拡張子ごとの数は端折らない**。名前を間引いても分布は残る。
///   </item>
/// </list>
/// <para>
/// 端折った数は文中に書く。AI に「これで全部だ」と思わせると、出てこなかった
/// 名前を根拠に「この拡張子は含めない」と言い出す。
/// </para>
/// </remarks>
internal sealed record ArchiveDigest(string Text, int Folders, int Files, int Omitted)
{
    /// <summary>出すフォルダの上限。</summary>
    private const int MaxFolders = 200;

    /// <summary>出すファイル名の上限。</summary>
    private const int MaxFiles = 300;

    /// <summary>
    /// ルートより下で、1周目に1つのフォルダから出すファイル名の数。
    /// </summary>
    /// <remarks>
    /// **これは端折る理由ではなく、配る順番の決め方** (#99)。まず各フォルダから
    /// この数だけ取り、<see cref="MaxFiles"/> の枠が余っていれば端折った所へ配り直す。
    /// </remarks>
    private const int PerFolder = 5;

    /// <summary>出すファイル名の合計。端折った理由を画面に出すのに使う (#70)。</summary>
    public static int TotalLimit => MaxFiles;

    /// <summary>実際に送るバイト数。</summary>
    public int Bytes => Encoding.UTF8.GetByteCount(Text);

    /// <summary>書庫の中身から、送る形を組み立てる。</summary>
    public static ArchiveDigest Build(ArchiveContents contents)
    {
        var folders = new List<ArchiveFolder>();
        Collect(contents.Root, folders);
        folders.Sort(static (a, b) => string.CompareOrdinal(a.FullPath, b.FullPath));

        var writer = new Writer();
        writer.Line(Strings.RuleDigestArchive(Quote(Path.GetFileName(contents.FilePath))));
        writer.Line(Strings.RuleDigestCounts(contents.FileCount, folders.Count));
        writer.Line(string.Empty);

        var omitted = 0;

        // フォルダ。読み取ってほしいのは構成なので、ここは端折らない
        writer.Line(Strings.RuleDigestFolders(folders.Count));
        writer.Array([.. folders.Take(MaxFolders).Select(static folder => Quote(folder.FullPath))]);

        if (folders.Count > MaxFolders)
        {
            writer.Line(Strings.RuleDigestMoreFolders(folders.Count - MaxFolders));
        }

        // 拡張子ごとの数。名前を間引いても、ここに分布が残る
        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestExtensions);
        writer.Object([.. CountExtensions(contents.Root)
            .Select(static p => Quote(p.Key) + ": " + p.Value.ToString(CultureInfo.InvariantCulture))]);

        // ルート直下のファイル。ここを端折ると「ルートに何が必須か」が読めない
        var budget = MaxFiles;
        var root = contents.Root.Files.Select(static f => f.Name)
            .OrderBy(static n => n, StringComparer.Ordinal).ToList();

        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestRoot(root.Count));
        writer.Array([.. root.Take(budget).Select(Quote)]);

        if (root.Count > budget)
        {
            omitted += root.Count - budget;
            writer.Line(Strings.RuleDigestMoreFiles(root.Count - budget));
        }

        budget -= Math.Min(budget, root.Count);

        // 深いところは、まず各フォルダから数個ずつ。余ったら端折った所へ配り直す (#99)
        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestSamples);

        var deep = folders.Take(MaxFolders).ToList();
        var takes = Share(deep, budget);

        // 出せなかったフォルダの中身も、端折った数に入れる
        omitted += folders.Skip(MaxFolders).Sum(static folder => folder.Files.Count);

        for (var at = 0; at < deep.Count; at++)
        {
            var folder = deep[at];
            var take = takes[at];
            omitted += folder.Files.Count - take;

            if (take == 0)
            {
                continue;
            }

            var names = folder.Files.Select(static f => f.Name)
                .OrderBy(static n => n, StringComparer.Ordinal).Take(take).Select(Quote);
            var line = Quote(folder.FullPath) + ": [" + string.Join(", ", names) + "]";

            if (folder.Files.Count > take)
            {
                line += " " + Strings.RuleDigestMoreHere(folder.Files.Count - take);
            }

            writer.Line(line);
        }

        if (omitted > 0)
        {
            writer.Line(string.Empty);
            writer.Line(Strings.RuleDigestOmitted(omitted, MaxFiles));
        }

        return new ArchiveDigest(
            writer.ToString(), folders.Count, contents.FileCount, omitted);
    }

    /// <summary>
    /// 名前を JSON の文字列にする (#512)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>"</c> と <c>\</c> のほか、**制御文字、書式文字 (向きを変える文字や幅の無い文字)、行と段落の区切り、
    /// 対になっていないサロゲートは <c>\uXXXX</c> にする**。改行で一覧の行を装われないようにし、
    /// 送る前に見せる一覧で、見えない文字が並びを入れ替えて見せることも防ぐ。
    /// </para>
    /// <para>
    /// **日本語などはそのまま載せる** (仕様書 10.4 節)。<c>\uXXXX</c> に開くと 1 文字が 6 バイトになる。
    /// </para>
    /// </remarks>
    internal static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');

        for (var at = 0; at < value.Length; at++)
        {
            var c = value[at];

            if (c == '"' || c == '\\')
            {
                builder.Append('\\').Append(c);
            }
            else if (char.IsHighSurrogate(c) && at + 1 < value.Length && char.IsLowSurrogate(value[at + 1]))
            {
                builder.Append(c).Append(value[++at]);
            }
            else if (MustEscape(c))
            {
                builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.Append('"').ToString();
    }

    private static bool MustEscape(char c)
        => char.IsSurrogate(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Control
            or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>
    /// 残りの枠を、フォルダに配る (#99)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 1周目は、どのフォルダからも <see cref="PerFolder"/> 個まで。
    /// **先頭のフォルダが枠を食い尽くして、後ろが1個も出ない、ということにしない。**
    /// </para>
    /// <para>
    /// **配り終えて余っていたら、端折った所へ配り直す。**1周につき1個ずつ増やし、
    /// 増やせなくなるまで繰り返す。119ファイルの書庫で28個を端折っていたが、
    /// 枠は300個あって余っていた。**端折る理由が無いのに端折っていた。**
    /// </para>
    /// <para>
    /// この配り方だと、端折りが出るのは**枠を使い切ったときだけ**になる。
    /// 1フォルダあたりの数は、もう端折る理由ではなく、配る順番の決め方でしかない。
    /// </para>
    /// </remarks>
    /// <returns><paramref name="folders"/> と同じ並びの、フォルダごとに出す数。</returns>
    private static int[] Share(List<ArchiveFolder> folders, int budget)
    {
        var takes = new int[folders.Count];

        for (var at = 0; at < folders.Count && budget > 0; at++)
        {
            takes[at] = Math.Min(Math.Min(PerFolder, budget), folders[at].Files.Count);
            budget -= takes[at];
        }

        var more = true;

        while (budget > 0 && more)
        {
            more = false;

            for (var at = 0; at < folders.Count && budget > 0; at++)
            {
                if (takes[at] >= folders[at].Files.Count)
                {
                    continue;
                }

                takes[at]++;
                budget--;
                more = true;
            }
        }

        return takes;
    }

    /// <summary>ルートを除く全フォルダを、深さ優先で集める。</summary>
    private static void Collect(ArchiveFolder folder, List<ArchiveFolder> into)
    {
        foreach (var child in folder.Folders)
        {
            into.Add(child);
            Collect(child, into);
        }
    }

    /// <summary>拡張子ごとのファイル数。多い順、同数なら名前順。</summary>
    private static List<KeyValuePair<string, int>> CountExtensions(ArchiveFolder root)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Walk(root);

        return [.. counts.OrderByDescending(static p => p.Value)
            .ThenBy(static p => p.Key, StringComparer.Ordinal)];

        void Walk(ArchiveFolder folder)
        {
            foreach (var file in folder.Files)
            {
                var extension = Path.GetExtension(file.Name);
                var key = extension.Length == 0 ? Strings.RuleDigestNoExtension : extension;
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }

            foreach (var child in folder.Folders)
            {
                Walk(child);
            }
        }
    }

    /// <summary>送る文字列を組み立てる。</summary>
    private sealed class Writer
    {
        private readonly StringBuilder _text = new();

        public void Line(string line) => _text.Append(line).Append('\n');

        /// <summary>名前を JSON の配列として載せる。</summary>
        public void Array(List<string> items) => Block('[', ']', items);

        /// <summary>「名前: 数」を JSON のオブジェクトとして載せる。</summary>
        public void Object(List<string> items) => Block('{', '}', items);

        private void Block(char open, char close, List<string> items)
        {
            if (items.Count == 0)
            {
                Line($"{open}{close}");
                return;
            }

            Line(open.ToString());

            // 最後の行の「,」は付けない
            for (var at = 0; at < items.Count; at++)
            {
                _text.Append("  ").Append(items[at]);
                _text.Append(at + 1 < items.Count ? ",\n" : "\n");
            }

            Line(close.ToString());
        }

        public override string ToString() => _text.ToString();
    }
}
