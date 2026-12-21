using Expzip.CommandLine;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 一覧ファイルで、同じ書庫を指す別の書き方を重複と見なす (#528)。
/// 見逃すと、後の行の書庫が前の行の書庫を置き換え、前の行の中身が黙って失われる。
/// </summary>
public sealed class CommandLineDuplicateTargetTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    [Fact]
    public void ジャンクションを通した書き方でも同じ書庫なら重複として何も作らない()
    {
        var (first, second) = Sources();
        var output = _place.Output;
        var link = _place.PathOf("link");
        Assert.SkipUnless(Junction.TryCreate(link, output), "ジャンクションを作れない");

        var direct = Path.Combine(output, "same.zip");
        var throughLink = Path.Combine(link, "same.zip");
        var (code, error) = RunList($"{first},{direct}\r\n{second},{throughLink}\r\n");

        Assert.Equal(CommandRunner.NotRun, code);
        Assert.Contains(Strings.CommandTargetDuplicate(throughLink, 1), error, StringComparison.Ordinal);
        Assert.False(File.Exists(direct));
    }

    [Fact]
    public void 大文字小文字と相対の書き方の違いも今までどおり重複にする()
    {
        var (first, second) = Sources();
        var direct = Path.Combine(_place.Output, "same.zip");
        var other = Path.Combine(_place.Output, "sub", "..", "SAME.ZIP");
        var (code, error) = RunList($"{first},{direct}\r\n{second},{other}\r\n");

        Assert.Equal(CommandRunner.NotRun, code);
        Assert.Contains(Strings.CommandTargetDuplicate(Path.GetFullPath(other), 1), error, StringComparison.Ordinal);
        Assert.False(File.Exists(direct));
    }

    [Fact]
    public void 別の書庫なら重複にせず両方作る()
    {
        var (first, second) = Sources();
        var one = Path.Combine(_place.Output, "one.zip");
        var two = Path.Combine(_place.Output, "two.zip");
        var (code, error) = RunList($"{first},{one}\r\n{second},{two}\r\n");

        Assert.True(code == CommandRunner.Succeeded, error);
        Assert.True(File.Exists(one));
        Assert.True(File.Exists(two));
    }

    private (string First, string Second) Sources()
    {
        var folder = _place.PathOf("src");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "a.txt");
        var second = Path.Combine(folder, "b.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        return (first, second);
    }

    private (int Code, string Error) RunList(string text)
    {
        var list = _place.PathOf("list.txt");
        File.WriteAllText(list, text, new System.Text.UTF8Encoding(false));
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CommandRunner.Run(["--list", list], output, error);
        return (code, error.ToString());
    }
}
