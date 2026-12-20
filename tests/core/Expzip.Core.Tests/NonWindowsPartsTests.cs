using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// Windows でないとき (Mac 版) にだけ通る道のうち、OS を呼ばずに決まる部分を確かめる (#418、#443)。
/// </summary>
/// <remarks>OS を呼ぶ部分 (<c>lstat</c>、<c>renamex_np</c> など) は、この PC では動かない。Mac 版での確認は #222 で行う。</remarks>
public sealed class NonWindowsPartsTests
{
    [Fact]
    public void macOSのlstatの結果から装置とinodeの番号を読む()
    {
        // macOS の struct stat: st_dev (4 バイト)、st_mode (2)、st_nlink (2)、st_ino (8)
        var stat = new byte[144];
        BitConverter.TryWriteBytes(stat.AsSpan(0), 0x01000004u);
        BitConverter.TryWriteBytes(stat.AsSpan(4), (ushort)0x81A4);
        BitConverter.TryWriteBytes(stat.AsSpan(6), (ushort)1);
        BitConverter.TryWriteBytes(stat.AsSpan(8), 0x123456789UL);

        Assert.Equal("1000004:0000000123456789", ExtractOverwrite.UnixKeyFrom(stat, macOS: true));
    }

    [Fact]
    public void Linuxのlstatの結果から装置とinodeの番号を読む()
    {
        // Linux の 64 ビットの struct stat: st_dev (8 バイト)、st_ino (8)
        var stat = new byte[144];
        BitConverter.TryWriteBytes(stat.AsSpan(0), 0x10303UL);
        BitConverter.TryWriteBytes(stat.AsSpan(8), 0xABCDEFUL);

        Assert.Equal("10303:0000000000ABCDEF", ExtractOverwrite.UnixKeyFrom(stat, macOS: false));
    }

    [Fact]
    public void macOSでは装置の番号の後ろの権限を番号に混ぜない()
    {
        // 権限やリンクの数が変わっても、同じファイルなら同じ値になる
        var first = new byte[144];
        var second = new byte[144];
        foreach (var stat in new[] { first, second })
        {
            BitConverter.TryWriteBytes(stat.AsSpan(0), 0x1000004u);
            BitConverter.TryWriteBytes(stat.AsSpan(8), 42UL);
        }

        BitConverter.TryWriteBytes(second.AsSpan(4), (ushort)0x8124);
        BitConverter.TryWriteBytes(second.AsSpan(6), (ushort)2);

        Assert.Equal(ExtractOverwrite.UnixKeyFrom(first, macOS: true), ExtractOverwrite.UnixKeyFrom(second, macOS: true));
    }

    [Fact]
    public void inodeの番号が0なら読めなかったものとする()
    {
        // どのファイルも同じに見えるので、同じとみなさない (置き換えずに飛ばす)
        var stat = new byte[144];
        BitConverter.TryWriteBytes(stat.AsSpan(0), 0x1000004u);

        Assert.Null(ExtractOverwrite.UnixKeyFrom(stat, macOS: true));
        Assert.Null(ExtractOverwrite.UnixKeyFrom(stat, macOS: false));
    }

    [Theory]
    [InlineData("444", "644")]
    [InlineData("400", "600")]
    [InlineData("600", "600")]
    [InlineData("640", "640")]
    [InlineData("755", "755")]
    [InlineData("555", "755")]
    [InlineData("4755", "755")]
    [InlineData("2644", "644")]
    [InlineData("1777", "777")]
    [InlineData("6555", "755")]
    public void 置き換えたファイルは持ち主が書き込めるようにする(string original, string expected)
    {
        // 「はい」と答えて置き換えた書き込み禁止のファイルを、また読み取り専用にしない。setuid・setgid・sticky は写さず、ほかの権限はそのまま写す
        var mode = (UnixFileMode)Convert.ToInt32(original, 8);

        Assert.Equal((UnixFileMode)Convert.ToInt32(expected, 8), AtomicFile.ModeForReplacement(mode));
    }

    // ------------------------------------------------------------------ リンク (#443)

    [Theory]
    [InlineData("link.txt", "a.txt", "a.txt")]
    [InlineData("sub/link.txt", "a.txt", "../a.txt")]
    [InlineData("a/b/link.txt", "a/x.txt", "../x.txt")]
    [InlineData("a/b/link.txt", "c/d/x.txt", "../../c/d/x.txt")]
    [InlineData("a/b/c/link", "a/b/c/d/e", "d/e")]
    [InlineData("a/b/link", "a/b", ".")]
    [InlineData("a/b/link", "a", "..")]
    [InlineData("フォルダー/下/link.txt", "フォルダー/a.txt", "../a.txt")]
    public void Windowsでないときの相対パスは段ごとに数える(string link, string resolved, string expected)
    {
        // \ に換えて計算すると、2 段以上の階層が 1 つの名前になり、.. の数がずれる
        Assert.Equal(expected, LinkExtractor.UnixRelativeTarget(link, resolved));
    }

    [Fact]
    public void Windowsでないときの相対パスは大文字と小文字を区別する()
    {
        // 区別するドライブでは、書いたとおりの名前のフォルダーしか無い。区別しないドライブでも同じ場所を指す
        Assert.Equal("../../dir/a.txt", LinkExtractor.UnixRelativeTarget("Dir/x/link.txt", "dir/a.txt"));
    }

    [Theory]
    [InlineData(45, true, true)]
    [InlineData(22, true, true)]
    [InlineData(78, true, true)]
    [InlineData(17, true, false)]
    [InlineData(13, true, false)]
    [InlineData(1, true, false)]
    [InlineData(38, false, true)]
    [InlineData(22, false, true)]
    [InlineData(95, false, true)]
    [InlineData(17, false, false)]
    [InlineData(13, false, false)]
    public void 確かめてから名前を変える道に移るのは使えない指定のときだけ(int errno, bool macOS, bool unsupported)
    {
        // 既にある (EEXIST) や権利が無いときに移ると、確かめたあとに置かれたものを置き換えることがある
        Assert.Equal(unsupported, LinkExtractor.IsUnsupportedRename(errno, macOS));
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(21, true)]
    [InlineData(66, true)]
    [InlineData(17, false)]
    [InlineData(21, false)]
    [InlineData(39, false)]
    public void 名前がふさがっているときは既にあるという理由にする(int errno, bool macOS)
    {
        var error = LinkExtractor.UnixMoveError(errno, macOS);

        Assert.Equal(Localization.Strings.Reason(new IOException("x", unchecked((int)0x800700B7))), Localization.Strings.Reason(error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void よくある名前の変更のエラーは日本語の理由になる種類にする(bool macOS)
    {
        Assert.IsType<UnauthorizedAccessException>(LinkExtractor.UnixMoveError(13, macOS));
        Assert.IsType<UnauthorizedAccessException>(LinkExtractor.UnixMoveError(1, macOS));
        Assert.IsType<PathTooLongException>(LinkExtractor.UnixMoveError(macOS ? 63 : 36, macOS));
        Assert.Equal(unchecked((int)0x80070070), LinkExtractor.UnixMoveError(28, macOS).HResult);

        // 一時的な名前を、例外にも理由にも入れない
        var missing = Assert.IsType<FileNotFoundException>(LinkExtractor.UnixMoveError(2, macOS));
        Assert.Null(missing.FileName);
    }
}
