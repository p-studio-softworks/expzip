using System.IO.Compression;
using Expzip.Ai;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>ルールの流れのテストに使う、書庫とルールの見本。</summary>
internal static class RuleSamples
{
    /// <summary>名前だけを決めた書庫を作って開く。</summary>
    public static ArchiveContents Open(DirectoryInfo folder, params string[] names)
    {
        var path = Path.Combine(folder.FullName, "sample-" + Guid.NewGuid().ToString("N") + ".zip");

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var name in names)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("x");
            }
        }

        return ArchiveReader.Open(path, NameReading.Default, null, CancellationToken.None);
    }

    /// <summary>この名前のものが必ずあるというルール。</summary>
    public static ArchiveRule Required(string name, string description = "d", RuleSource source = RuleSource.Ai)
        => Rule(RuleKind.RequiredEntry, name, description: description, source: source);

    public static ArchiveRule Rule(
        RuleKind kind, string value, RuleScope scope = RuleScope.All,
        string description = "d", string evidence = "e", RuleSource source = RuleSource.Ai, string where = "")
        => ArchiveRule.TryCreate(kind, scope, value, description, evidence, source, where)
            ?? throw new InvalidOperationException("ルールを作れなかった");
}
