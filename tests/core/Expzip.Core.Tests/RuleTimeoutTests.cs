using System.IO;
using System.IO.Compression;
using Expzip.Ai;
using Expzip.Archives;
using Xunit;

namespace Expzip.Tests;

/// <summary>
/// 正規表現の時間切れを、違反にせず「調べられなかった」として数えるか (#519)。
/// </summary>
/// <remarks>
/// 後方参照 (<c>\2</c>) を入れると後戻りしない書き方で組めず、100ms の制限付きの
/// 書き方に落ちる。<c>(x+x+)+y</c> は x だけが並ぶ名前で後戻りが爆発するので、
/// 時間切れを確実に起こせる。<c>ok\d</c> や <c>lib</c> の側はすぐに決まる。
/// </remarks>
public sealed class RuleTimeoutTests : IDisposable
{
    private const string Slow = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "expzip-ruletimeout-" + Guid.NewGuid().ToString("N"));

    public RuleTimeoutTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void 名前の形で時間切れの項目は違反にせず数える()
    {
        var contents = Open("ok1", "bad", Slow);
        var rule = Rule(RuleKind.NamePattern, @"(ok\d|(x+x+)+y\2)");

        var result = RuleChecker.Check(rule, contents);

        Assert.Equal(3, result.Applied);
        Assert.Equal(["bad"], result.Violations);
        Assert.Equal(1, result.TimedOut);
        Assert.False(result.Satisfied);
    }

    [Fact]
    public void 名前の形で時間切れだけなら守られているが全部は確かめていない()
    {
        var contents = Open("ok1", Slow);
        var rule = Rule(RuleKind.NamePattern, @"(ok\d|(x+x+)+y\2)");

        var result = RuleChecker.Check(rule, contents);

        Assert.True(result.Satisfied);
        Assert.Equal(1, result.TimedOut);

        var audit = RuleAudit.Run([rule], contents);
        Assert.True(audit.Clean);
        Assert.Equal([rule], audit.TimedOut);
        Assert.Empty(audit.Skipped);
    }

    [Fact]
    public void この形のものがあるで時間切れは足りないと言わない()
    {
        // 以前は時間切れを「合わない」へ倒していたので、見つからない (違反) になっていた
        var contents = Open(Slow, "other");
        var rule = Rule(RuleKind.RequiredPattern, @"(found|(x+x+)+y\2)");

        var result = RuleChecker.Check(rule, contents);

        Assert.True(result.Satisfied);
        Assert.Empty(result.Violations);
        Assert.Equal(1, result.TimedOut);

        var audit = RuleAudit.Run([rule], contents);
        Assert.Empty(audit.Unmet);
        Assert.Equal([rule], audit.TimedOut);
    }

    [Fact]
    public void この形のものがあるで時間切れが無ければこれまでどおり見つからない()
    {
        var contents = Open("other", "more");
        var rule = Rule(RuleKind.RequiredPattern, @"(found|(x+x+)+y\2)");

        var result = RuleChecker.Check(rule, contents);

        Assert.False(result.Satisfied);
        Assert.Equal(0, result.TimedOut);
        Assert.Equal([rule], RuleAudit.Run([rule], contents).Unmet);
    }

    [Fact]
    public void この形のものがあるで場所ごとに見るときも時間切れは足りないと言わない()
    {
        var contents = Open("lib/" + Slow, "lib/z.txt", "src/other");
        var rule = Rule(RuleKind.RequiredPattern, @"(found|(x+x+)+y\2)", where: "(lib|src)");

        var result = RuleChecker.Check(rule, contents);

        // src には見つからないので違反。lib は時間切れで、足りないとは言わない
        Assert.Equal(["src"], result.Violations);
        Assert.Equal(1, result.TimedOut);
    }

    [Fact]
    public void 場所の時間切れは当てはまる場所が無いと混ぜずに数える()
    {
        var contents = Open(Slow + "/a.exe", "ok.txt");
        var rule = Rule(RuleKind.ForbiddenExtension, ".exe", where: @"(lib|(x+x+)+y\2)");

        var result = RuleChecker.Check(rule, contents);

        Assert.Equal(0, result.Applied);
        Assert.Empty(result.Violations);
        Assert.True(result.TimedOut > 0);

        var audit = RuleAudit.Run([rule], contents);
        Assert.Empty(audit.Skipped);
        Assert.Equal([rule], audit.TimedOut);
    }

    [Fact]
    public void 時間切れが無ければ時間切れの一覧は空()
    {
        var contents = Open("ok1", "bad");
        var rule = Rule(RuleKind.NamePattern, @"(ok\d|(x+x+)+y\2)");

        var audit = RuleAudit.Run([rule], contents);

        Assert.Empty(audit.TimedOut);
        Assert.Equal(0, audit.Results[0].TimedOut);
    }

    private static ArchiveRule Rule(RuleKind kind, string value, string where = "")
        => ArchiveRule.TryCreate(kind, RuleScope.All, value, "d", "e", RuleSource.Hand, where)
            ?? throw new InvalidOperationException("ルールを作れなかった");

    private ArchiveContents Open(params string[] names)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");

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
}
