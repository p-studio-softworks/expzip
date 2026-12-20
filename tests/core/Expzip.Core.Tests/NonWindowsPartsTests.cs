using Expzip.Archives;

namespace Expzip.Tests;

/// <summary>
/// Windows でないとき (Mac 版) にだけ通る道のうち、OS を呼ばずに決まる部分を確かめる (#418)。
/// </summary>
/// <remarks>OS を呼ぶ部分 (<c>lstat</c> など) は、この PC では動かない。Mac 版での確認は #222 で行う。</remarks>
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
    public void 置き換えたファイルは持ち主が書き込めるようにする(string original, string expected)
    {
        // 「はい」と答えて置き換えた書き込み禁止のファイルを、また読み取り専用にしない。ほかの権限はそのまま写す
        var mode = (UnixFileMode)Convert.ToInt32(original, 8);

        Assert.Equal((UnixFileMode)Convert.ToInt32(expected, 8), AtomicFile.ModeForReplacement(mode));
    }
}
