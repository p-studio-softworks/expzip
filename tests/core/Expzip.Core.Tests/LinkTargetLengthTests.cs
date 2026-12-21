using System.Text;
using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// tar のリンクの指す先の長さも、中身から読む形式 (ZIP、7z) と同じく UTF-8 のバイト数で比べる (#518)。
/// </summary>
public sealed class LinkTargetLengthTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    /// <summary>書庫の中の ok.txt を指す長い指す先。<c>あ/../</c> を繰り返す (1 回で 5 文字、7 バイト)。</summary>
    private static string LongTarget(int repeat) => string.Concat(Enumerable.Repeat("あ/../", repeat)) + "ok.txt";

    [Fact]
    public void 文字数では上限の中でもバイト数で超える指す先は読み取れないとする()
    {
        // 3,506 文字、4,906 バイト。前は文字数で比べたので通っていた
        var target = LongTarget(700);
        Assert.True(target.Length <= ArchiveLinks.MaxTarget);
        Assert.True(Encoding.UTF8.GetByteCount(target) > ArchiveLinks.MaxTarget);

        var archive = Build(target);

        var contents = ArchiveReader.Open(archive, NameReading.Default);
        Assert.Null(contents.Links["link"].Target);

        var result = ArchiveExtractor.Extract(
            archive, ArchiveFormat.Tar, NameReading.Default, null, _place.Output, false, null, CancellationToken.None);

        Assert.Contains(result.Failed, f => f.Name == "link" && f.Reason == Localization.Strings.LinkTargetUnreadable);
        Assert.False(File.Exists(_place.In("link")) || Directory.Exists(_place.In("link")));
    }

    [Fact]
    public void バイト数で上限ちょうどの指す先は読める()
    {
        // 584 回と ok.txt で 4,094 バイト。残りの 2 バイトを ./ で埋める
        var target = "./" + LongTarget(584);
        Assert.Equal(ArchiveLinks.MaxTarget, Encoding.UTF8.GetByteCount(target));

        var contents = ArchiveReader.Open(Build(target), NameReading.Default);

        Assert.Equal(target, contents.Links["link"].Target);
    }

    [Fact]
    public void 上限の判定はバイト数で行う()
    {
        Assert.True(ArchiveLinks.FitsTarget(new string('a', ArchiveLinks.MaxTarget)));
        Assert.False(ArchiveLinks.FitsTarget(new string('a', ArchiveLinks.MaxTarget + 1)));
        Assert.True(ArchiveLinks.FitsTarget(new string('あ', ArchiveLinks.MaxTarget / 3)));
        Assert.False(ArchiveLinks.FitsTarget(new string('あ', (ArchiveLinks.MaxTarget / 3) + 1)));
    }

    /// <summary>指す先を PAX の linkpath で持つリンクと、指される ok.txt の tar。</summary>
    private string Build(string target)
        => new TarSample()
            .File("ok.txt", "ok")
            .Pax(new Dictionary<string, string> { ["linkpath"] = target })
            .Symlink("link", "placeholder")
            .Save(_place.PathOf($"{Guid.NewGuid():N}.tar"));
}
