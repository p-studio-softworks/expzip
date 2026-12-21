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
///     **拡張子ごとの数は、多い順に <see cref="MaxExtensions"/> 種類まで** (#513)。
///     名前を間引いても分布は残る。
///   </item>
/// </list>
/// <para>
/// **数のほかに、大きさにも上限を設ける** (#513)。数だけでは、名前 1 つを長くされると
/// 送る量がいくらでも膨らむ (zip の名前は 65,535 バイトまで書ける)。上限は、名前 1 つ
/// (<see cref="MaxNameBytes"/>) と全体 (<see cref="MaxBytes"/>) の 2 つ。
/// </para>
/// <para>
/// 端折った数は文中に書く。AI に「これで全部だ」と思わせると、出てこなかった
/// 名前を根拠に「この拡張子は含めない」と言い出す。
/// </para>
/// </remarks>
/// <param name="Text">送る文字列。</param>
/// <param name="Folders">書庫の中のフォルダーの数。</param>
/// <param name="Files">書庫の中のファイルの数。</param>
/// <param name="ByCount">名前の数の上限で送らなかったファイル名の数。</param>
/// <param name="BySize">全体の大きさの上限で送らなかったファイル名の数。</param>
/// <param name="TooLong">長すぎて送らなかったファイル名の数。長すぎるフォルダーの中のファイルも数える。</param>
internal sealed record ArchiveDigest(
    string Text, int Folders, int Files, int ByCount, int BySize, int TooLong)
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

    /// <summary>送る文字列全体の上限 (UTF-8 のバイト数) (#513)。</summary>
    /// <remarks>
    /// この PC にある zip 形式の書庫 1,192 個 (jar、nupkg、vsix を含む) で、数の上限だけで削ったときの
    /// 送る量は、中央値 1.0 KB、99% 点 16 KB、最大 30 KB だった。その倍を取る。名前が日本語なら
    /// 1 文字 3 バイトになるので、同じ書庫でも量は増える。超えた分は端折った数に入れて文中に書く。
    /// </remarks>
    public const int MaxBytes = 64 * 1024;

    /// <summary>名前 1 つの上限 (UTF-8 のバイト数) (#513)。超える名前は送らない。</summary>
    /// <remarks>
    /// 同じ 1,192 個で、ファイル名は最大 106 バイト (99.9% 点 82 バイト)、フォルダーのパスは
    /// 最大 139 バイト (99.9% 点 113 バイト) だった。日本語の名前 (1 文字 3 バイト) でも
    /// 約 170 文字まで通るように、512 バイトにする。途中で切って送ると、切れた名前を根拠に
    /// ルールを作られるので、切らずに送らない。
    /// </remarks>
    public const int MaxNameBytes = 512;

    /// <summary>出す拡張子の種類の上限 (#513)。多い順に出す。</summary>
    /// <remarks>
    /// 同じ 1,192 個で、拡張子の種類は中央値 7、99% 点 21、最大 33 だった。
    /// 名前を変えれば拡張子はいくらでも増やせるので、全部は出さない。
    /// </remarks>
    public const int MaxExtensions = 50;

    /// <summary>
    /// 見出しや「ほか N 個」の行のために、名前に使わずに残しておくバイト数。
    /// </summary>
    /// <remarks>
    /// 名前は <see cref="MaxBytes"/> からこれを引いた中に収め、決まった文はこの中に収める。
    /// 決まった文は見出し 4 つと端折りの知らせで、合わせても数百バイトに収まる。
    /// </remarks>
    private const int Reserve = 1024;

    /// <summary>出すファイル名の合計。端折った理由を画面に出すのに使う (#70)。</summary>
    public static int TotalLimit => MaxFiles;

    /// <summary>送らなかったファイル名の数。</summary>
    public int Omitted => ByCount + BySize + TooLong;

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

        int byCount = 0, bySize = 0, tooLong = 0;

        // フォルダー。読み取ってほしいのは構成なので、数では端折らない (上限まで)
        writer.Line(Strings.RuleDigestFolders(folders.Count));
        var shown = new List<ArchiveFolder>();
        var items = new List<string>();

        for (var at = 0; at < folders.Count; at++)
        {
            var folder = folders[at];

            // 出せなかったフォルダーの中身は、出せなかった訳で端折った数に入れる
            if (at >= MaxFolders)
            {
                byCount += folder.Files.Count;
            }
            else if (TooLongName(folder.FullPath))
            {
                tooLong += folder.Files.Count;
            }
            else if (!writer.TryTake(ItemBytes(Quote(folder.FullPath))))
            {
                bySize += folder.Files.Count;
            }
            else
            {
                shown.Add(folder);
                items.Add(Quote(folder.FullPath));
            }
        }

        writer.Array(items);

        if (folders.Count > shown.Count)
        {
            writer.Line(Strings.RuleDigestMoreFolders(folders.Count - shown.Count));
        }

        // 拡張子ごとの数。名前を間引いても、ここに分布が残る
        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestExtensions(MaxExtensions));
        items.Clear();
        int restKinds = 0, restFiles = 0;

        foreach (var (extension, count) in CountExtensions(contents.Root))
        {
            var item = Quote(extension) + ": " + count.ToString(CultureInfo.InvariantCulture);

            if (items.Count >= MaxExtensions || TooLongName(extension) || !writer.TryTake(ItemBytes(item)))
            {
                restKinds++;
                restFiles += count;
                continue;
            }

            items.Add(item);
        }

        writer.Object(items);

        if (restKinds > 0)
        {
            writer.Line(Strings.RuleDigestMoreExtensions(restKinds, restFiles));
        }

        // ルート直下のファイル。ここを端折ると「ルートに何が必須か」が読めない
        var budget = MaxFiles;
        var root = contents.Root.Files.Select(static f => f.Name)
            .OrderBy(static n => n, StringComparer.Ordinal).ToList();

        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestRoot(root.Count));
        items.Clear();

        foreach (var name in root)
        {
            if (TooLongName(name))
            {
                tooLong++;
            }
            else if (items.Count >= budget)
            {
                byCount++;
            }
            else if (!writer.TryTake(ItemBytes(Quote(name))))
            {
                bySize++;
            }
            else
            {
                items.Add(Quote(name));
            }
        }

        writer.Array(items);

        if (root.Count > items.Count)
        {
            writer.Line(Strings.RuleDigestMoreFiles(root.Count - items.Count));
        }

        budget -= items.Count;

        // 深いところは、まず各フォルダから数個ずつ。余ったら端折った所へ配り直す (#99)
        writer.Line(string.Empty);
        writer.Line(Strings.RuleDigestSamples);

        var names = new List<List<string>>(shown.Count);

        foreach (var folder in shown)
        {
            var usable = new List<string>(folder.Files.Count);

            foreach (var file in folder.Files)
            {
                if (TooLongName(file.Name))
                {
                    tooLong++;
                }
                else
                {
                    usable.Add(file.Name);
                }
            }

            usable.Sort(StringComparer.Ordinal);
            names.Add(usable);
        }

        var takes = Share(names, budget);

        for (var at = 0; at < shown.Count; at++)
        {
            var here = names[at];
            var take = takes[at];
            byCount += here.Count - take;

            if (take == 0)
            {
                continue;
            }

            var quoted = here.Take(take).Select(Quote).ToList();
            var path = Quote(shown[at].FullPath);

            // 全体の上限に掛かったら、この行に載せる名前を減らす
            while (take > 0 && !writer.TryTake(SampleBytes(path, quoted, take, here.Count - take)))
            {
                take--;
                bySize++;
            }

            if (take > 0)
            {
                writer.Taken(SampleLine(path, quoted, take, here.Count - take));
            }
        }

        var omitted = byCount + bySize + tooLong;

        if (omitted > 0)
        {
            writer.Line(string.Empty);
            writer.Line(Strings.RuleDigestOmitted(omitted));
        }

        return new ArchiveDigest(
            writer.ToString(), folders.Count, contents.FileCount, byCount, bySize, tooLong);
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

    private static bool TooLongName(string name) => Encoding.UTF8.GetByteCount(name) > MaxNameBytes;

    /// <summary>配列の 1 行 (字下げと「,」と改行を含む) のバイト数。</summary>
    private static int ItemBytes(string item) => Encoding.UTF8.GetByteCount(item) + 4;

    private static string SampleLine(string path, List<string> quoted, int take, int more)
    {
        var line = path + ": [" + string.Join(", ", quoted.Take(take)) + "]";
        return more > 0 ? line + " " + Strings.RuleDigestMoreHere(more) : line;
    }

    private static int SampleBytes(string path, List<string> quoted, int take, int more)
        => Encoding.UTF8.GetByteCount(SampleLine(path, quoted, take, more)) + 1;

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
    private static int[] Share(List<List<string>> folders, int budget)
    {
        var takes = new int[folders.Count];

        for (var at = 0; at < folders.Count && budget > 0; at++)
        {
            takes[at] = Math.Min(Math.Min(PerFolder, budget), folders[at].Count);
            budget -= takes[at];
        }

        var more = true;

        while (budget > 0 && more)
        {
            more = false;

            for (var at = 0; at < folders.Count && budget > 0; at++)
            {
                if (takes[at] >= folders[at].Count)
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

    /// <summary>
    /// 送る文字列を組み立てながら、名前に使ったバイト数を数える (#513)。
    /// </summary>
    /// <remarks>
    /// 名前は <see cref="TryTake"/> で枠を取ってから載せる。見出しなど決まった文は枠を見ずに載せるが、
    /// 数えてはおくので、そのぶん名前に使える枠が減る。名前が枠を使い切ったあとの決まった文は、
    /// <see cref="Reserve"/> の中に収まる。
    /// </remarks>
    private sealed class Writer
    {
        private readonly StringBuilder _text = new();
        private int _used;

        public void Line(string line)
        {
            _text.Append(line).Append('\n');
            _used += Encoding.UTF8.GetByteCount(line) + 1;
        }

        /// <summary>名前に使う枠を取る。取れなければ何もしない。</summary>
        public bool TryTake(int bytes)
        {
            if (_used + bytes > MaxBytes - Reserve)
            {
                return false;
            }

            _used += bytes;
            return true;
        }

        /// <summary><see cref="TryTake"/> で枠を取った 1 行を載せる。もう数えない。</summary>
        public void Taken(string line) => _text.Append(line).Append('\n');

        /// <summary><see cref="TryTake"/> で枠を取った名前を、JSON の配列として載せる。</summary>
        public void Array(List<string> items) => Block('[', ']', items);

        /// <summary><see cref="TryTake"/> で枠を取った「名前: 数」を、JSON のオブジェクトとして載せる。</summary>
        public void Object(List<string> items) => Block('{', '}', items);

        private void Block(char open, char close, List<string> items)
        {
            if (items.Count == 0)
            {
                Line($"{open}{close}");
                return;
            }

            Line(open.ToString());

            // 枠は 1 行あたり字下げ 2 つと「,」と改行で数えてある。最後の行の「,」は付けない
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
