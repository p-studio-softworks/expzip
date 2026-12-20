using System.Text;

namespace Expzip.Archives;

/// <summary>
/// 書庫の中のリンクの名前を集め、別の項目がそのリンクの下に置かれているかを判定する (#402)。
/// </summary>
/// <remarks>
/// <para>
/// フォルダーの印が付いたリンクも、ふつうのリンクも、書庫の中の並び順や選択範囲にかかわらずすべて登録する。
/// 大文字・小文字、区切り文字 (<c>/</c> と <c>\</c>)、末尾の <c>/</c>・ピリオド・空白、Unicode の合成/分解形 (FormC)、
/// 途中の <c>.</c> や <c>..</c> を揃えて比較する。
/// </para>
/// <para>
/// 判定はパス長に比例する時間で行う (登録されたリンクの最大段数を超えた先は文字列を連結せず深さだけ数える)。
/// </para>
/// </remarks>
internal sealed class LinkAncestors
{
    public static readonly LinkAncestors Empty = new();

    private readonly HashSet<string> _links = new(StringComparer.Ordinal);
    private int _maxDepth;

    public bool IsEmpty => _links.Count == 0;

    public static LinkAncestors FromNames(IEnumerable<string> linkNames)
    {
        var result = new LinkAncestors();
        foreach (var name in linkNames)
        {
            result.Add(name);
        }

        return result.IsEmpty ? Empty : result;
    }

    public static LinkAncestors FromSequence(IReadOnlyList<SequenceItem>? sequence)
    {
        if (sequence is null || sequence.Count == 0)
        {
            return Empty;
        }

        var result = new LinkAncestors();
        foreach (var item in sequence)
        {
            if (item.Link is not null)
            {
                result.Add(item.Name);
            }
        }

        return result.IsEmpty ? Empty : result;
    }

    /// <summary>リンクの名前を登録する。展開先の外へ出る名前は登録しない。新しく加わったとき <see langword="true"/>。</summary>
    public bool Add(string linkName)
    {
        if (string.IsNullOrEmpty(linkName))
        {
            return false;
        }

        var stack = new List<string>();
        foreach (var segment in Split(linkName))
        {
            if (segment == "..")
            {
                if (stack.Count == 0)
                {
                    return false;
                }

                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(Fold(segment));
        }

        if (stack.Count == 0)
        {
            return false;
        }

        var key = string.Join('/', stack);
        if (!_links.Add(key))
        {
            return false;
        }

        if (stack.Count > _maxDepth)
        {
            _maxDepth = stack.Count;
        }

        return true;
    }

    /// <summary>
    /// <paramref name="entryName"/> (書庫内のフルパス) が、登録されたリンクの下に置かれた項目かどうか。
    /// リンクと同じ名前の項目自身 (親区切りではないもの) は <see langword="false"/>。
    /// </summary>
    public bool IsUnderLink(string entryName)
    {
        if (_links.Count == 0 || string.IsNullOrEmpty(entryName))
        {
            return false;
        }

        var segments = Split(entryName);
        if (segments.Count < 2)
        {
            return false;
        }

        // 各段の累積パス。最大リンク段数を超えた段は空文字で深さだけ数え、O(N^2) の連結を防ぐ
        var prefixes = new List<string>(Math.Min(segments.Count, _maxDepth + 1));

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment == "..")
            {
                if (prefixes.Count > 0)
                {
                    var current = prefixes[^1];
                    if (current.Length > 0 && _links.Contains(current))
                    {
                        return true;
                    }

                    prefixes.RemoveAt(prefixes.Count - 1);
                }

                continue;
            }

            var nextDepth = prefixes.Count + 1;
            if (nextDepth <= _maxDepth)
            {
                var folded = Fold(segment);
                var prefix = prefixes.Count == 0 ? folded : prefixes[^1] + "/" + folded;
                prefixes.Add(prefix);

                if (i < segments.Count - 1 && _links.Contains(prefix))
                {
                    return true;
                }
            }
            else
            {
                prefixes.Add(string.Empty);
            }
        }

        return false;
    }

    private static List<string> Split(string name)
    {
        var result = new List<string>();
        foreach (var part in name.Split('/', '\\'))
        {
            var trimmed = part == ".." ? part : part.TrimEnd('.', ' ');
            if (trimmed.Length > 0 && part != ".")
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static string Fold(string segment)
        => segment.Normalize(NormalizationForm.FormC).ToUpperInvariant();
}
