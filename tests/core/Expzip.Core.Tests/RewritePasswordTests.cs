using System.Text;
using Expzip.Archives;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;

namespace Expzip.Tests;

/// <summary>
/// パスワード付きの書庫の書き換え (作り直し) で、残す項目を読めないときは止めて、元の書庫を残す (#442)。
/// </summary>
/// <remarks>
/// 前は、残す項目の CRC を照らし合わせていなかった。違うパスワードが旧方式の照合 (1 バイト) を偶然通ると、
/// 壊れた中身のまま暗号化し直して元の書庫を置き換えた。照合が通らないときは SharpZipLib の例外が書き換えの外まで出て、
/// 画面には英語の文の「予期しないエラー」が出た。
/// </remarks>
public sealed class RewritePasswordTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    /// <summary>項目の名前、中身、パスワード (null なら暗号化しない)。</summary>
    private sealed record Item(string Name, string Content, string? Password);

    private static void Write(string path, bool aes, bool deflate, IEnumerable<Item> items)
    {
        using var output = new ZipOutputStream(File.Create(path));
        foreach (var item in items)
        {
            output.Password = item.Password;
            var entry = new ZipEntry(item.Name)
            {
                CompressionMethod = deflate ? CompressionMethod.Deflated : CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
            };
            if (aes && item.Password is not null)
            {
                entry.AESKeySize = 256;
            }

            output.PutNextEntry(entry);
            output.Write(Encoding.UTF8.GetBytes(item.Content));
            output.CloseEntry();
        }
    }

    /// <summary>SharpZipLib (書き換えで読む部品) が、項目を <paramref name="password"/> で開けるか。</summary>
    private static bool Opens(string path, string name, string password)
    {
        try
        {
            using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = password };
            using var stream = zip.GetInputStream(zip.GetEntry(name));
            return true;
        }
        catch (ZipException)
        {
            return false;
        }
    }

    /// <summary>
    /// a.txt と c.txt は one、sub/b.txt は two の書庫。<paramref name="oneOpensB"/> が true なら、one が b の照合を偶然通るまで、
    /// false なら通らないまで作り直す (照合の値は書庫を作るたびに乱数で決まる)。
    /// </summary>
    private string Mixed(bool aes, bool deflate, bool oneOpensB = false)
    {
        var path = _place.PathOf("mixed.zip");
        var b = deflate ? string.Concat(Enumerable.Repeat("B content ", 40)) : "B content B content";
        for (var attempt = 0; attempt < 20000; attempt++)
        {
            Write(path, aes, deflate,
                [new Item("a.txt", "A content", "one"), new Item("sub/b.txt", b, "two"), new Item("c.txt", "C content", "one")]);
            if (Opens(path, "sub/b.txt", "one") == oneOpensB)
            {
                return path;
            }
        }

        throw new InvalidOperationException("思う書庫を作れなかった");
    }

    /// <summary>書き換えを試し、出た例外を返す。書庫がバイト単位で元のままであることも確かめる。</summary>
    internal static RewriteReadException Refused(string path, Action rewrite)
    {
        var folder = Path.GetDirectoryName(path)!;
        var before = File.ReadAllBytes(path);
        var files = Directory.GetFiles(folder).Order().ToList();

        var ex = Assert.Throws<RewriteReadException>(rewrite);

        Assert.Equal(before, File.ReadAllBytes(path));

        // 作業用のファイルも残さない
        Assert.Equal(files, Directory.GetFiles(folder).Order().ToList());
        return ex;
    }

    private static void Delete(string path, string name, string password)
        => ZipEncryptedWriter.Delete(path, new HashSet<string>(StringComparer.Ordinal) { name }, [], password, CancellationToken.None);

    private string NewFile(string name, string content)
    {
        var path = _place.PathOf(name);
        File.WriteAllText(path, content);
        return path;
    }

    // ------------------------------------------------------------------ 攻撃の見本

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 別のパスワードの項目が照合を偶然通っても壊れた中身で置き換えない(bool deflate)
    {
        // 直す前は、格納なら削除が成功して b が壊れたまま one で暗号化し直され、Deflate なら範囲外の例外が外へ出た
        var archive = Mixed(aes: false, deflate, oneOpensB: true);

        var ex = Refused(archive, () => Delete(archive, "a.txt", "one"));

        Assert.Equal("sub/b.txt", ex.EntryName);
        Assert.Equal(RewriteReadFailure.Password, ex.Kind);
        Assert.True(ex.ForgetsPassword);
    }

    [Fact]
    public void 打ち間違いが確かめを偶然通ってもパスワードの変更と追加で中身を壊さない()
    {
        // パスワードが 1 つで項目も 1 つの書庫。打ち間違いが確かめを通ると、直す前は壊れた中身のまま作り直した
        var path = _place.PathOf("single.zip");
        Write(path, aes: false, deflate: false, [new Item("a.txt", "A content A content", "one")]);
        var typo = Enumerable.Range(0, 20000).Select(static i => "typo" + i)
            .First(p => ZipEncryption.CheckPassword(path, p, NameReading.Default, null).Outcome == PasswordCheck.Correct);

        var change = Refused(path, () => ZipEncryptedWriter.ChangePassword(path, typo, "new", null, CancellationToken.None));
        Assert.Equal(("a.txt", RewriteReadFailure.Password), (change.EntryName, change.Kind));

        var file = NewFile("added.txt", "added");
        var add = Refused(path, () => ZipEncryptedWriter.Add(path, [file], "", false, typo, null, CancellationToken.None));
        Assert.Equal(RewriteReadFailure.Password, add.Kind);
    }

    [Fact]
    public void AESの項目のデータが壊れていれば正しいパスワードでも止める()
    {
        var path = _place.PathOf("aes.zip");
        Write(path, aes: true, deflate: false,
            [new Item("a.txt", "A content", "one"), new Item("b.txt", string.Concat(Enumerable.Repeat("B content ", 50)), "one")]);
        var bytes = File.ReadAllBytes(path);
        // ローカルの見出しの名前のあとに、AES の拡張の欄 (11 バイト)、塩 (16 バイト)、確かめの値 (2 バイト)、暗号化された中身が続く
        var at = IndexOf(bytes, Encoding.ASCII.GetBytes("b.txt"));
        bytes[at + 5 + 11 + 18 + 200] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var ex = Refused(path, () => Delete(path, "a.txt", "one"));

        // AES は開く時点でパスワードを確かめるので、開けたあとに読めなければ壊れていると言う (#452)
        Assert.Equal(("b.txt", RewriteReadFailure.Damaged), (ex.EntryName, ex.Kind));
        Assert.True(ex.ForgetsPassword);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 暗号化されていない項目が壊れていれば壊れていると言って止める(bool partial)
    {
        // 一部だけ暗号化された書庫の削除と、暗号化されていない書庫にパスワードを付けるとき
        var path = _place.PathOf("plain.zip");
        Write(path, aes: true, deflate: false, partial
            ? [new Item("a.txt", "A content", "one"), new Item("plain.txt", "plain content", null)]
            : [new Item("a.txt", "A content", null), new Item("plain.txt", "plain content", null)]);
        var bytes = File.ReadAllBytes(path);
        bytes[IndexOf(bytes, Encoding.ASCII.GetBytes("plain content"))] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var ex = partial
            ? Refused(path, () => Delete(path, "a.txt", "one"))
            : Refused(path, () => ZipEncryptedWriter.ChangePassword(path, null, "new", null, CancellationToken.None));

        Assert.Equal(("plain.txt", RewriteReadFailure.Damaged), (ex.EntryName, ex.Kind));
        // パスワードとは関係ないので、覚えたパスワードは忘れない
        Assert.False(ex.ForgetsPassword);
    }

    [Fact]
    public void 読めない方式の項目があれば対応していないと言って止める()
    {
        // 暗号化されていない項目の方式の番号を 14 (LZMA) にする。暗号化された項目では方式の欄が AES の拡張の欄にあるので、こちらで試す
        var path = _place.PathOf("lzma.zip");
        Write(path, aes: false, deflate: false, [new Item("a.txt", "A content", null), new Item("b.txt", "B content", null)]);
        var bytes = File.ReadAllBytes(path);
        SetMethod(bytes, "b.txt", 14);
        File.WriteAllBytes(path, bytes);

        var ex = Refused(path, () => ZipEncryptedWriter.ChangePassword(path, null, "new", null, CancellationToken.None));

        Assert.Equal(("b.txt", RewriteReadFailure.Unsupported), (ex.EntryName, ex.Kind));
        Assert.False(ex.ForgetsPassword);
    }

    [Fact]
    public void AESの印だけで暗号化されていない項目はCRCで確かめる()
    {
        // 暗号化されていない項目は認証の値を持たない。AES の印だけを見て CRC を比べないと、壊れた中身を写す
        var entry = new ZipEntry("x") { AESKeySize = 256, Crc = 0 };
        Assert.False(entry.IsCrypted);
        Assert.Equal(0, ZipEncryption.ExpectedCrc(entry));
    }

    // ------------------------------------------------------------------ 項目ごとに別のパスワードの書庫

    public static TheoryData<bool, bool> Kinds() => new() { { true, false }, { true, true }, { false, false }, { false, true } };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void 別のパスワードの項目があればどの書き換えも止める(bool aes, bool deflate)
    {
        var archive = Mixed(aes, deflate);
        var file = NewFile("added.txt", "added");
        var replacing = NewFile("a.txt", "edited");

        var attempts = new Action[]
        {
            () => ZipEncryptedWriter.Add(archive, [file], "", false, "one", null, CancellationToken.None),
            () => Delete(archive, "a.txt", "one"),
            () => ZipEncryptedWriter.Move(archive, [new PathChange("a.txt", "d.txt", false)], "one", null, CancellationToken.None),
            () => ZipEncryptedWriter.CreateFolder(archive, "new", "one"),
            () => ZipEncryptedWriter.ChangePassword(archive, "one", "new", null, CancellationToken.None),

            // 開いたファイルの書き戻し (同じ名前で置き換える追加)
            () => ZipEncryptedWriter.Add(archive, [replacing], "", true, "one", null, CancellationToken.None),
        };

        foreach (var attempt in attempts)
        {
            var ex = Refused(archive, attempt);
            Assert.Equal(("sub/b.txt", RewriteReadFailure.Password), (ex.EntryName, ex.Kind));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void パスワードが1つの書庫は今までどおり書き換えられる(bool aes, bool deflate)
    {
        // 正しい入力を誤って拒まない
        var path = _place.PathOf("same.zip");
        var long1 = string.Concat(Enumerable.Repeat("B content ", 500));
        Write(path, aes, deflate,
            [new Item("a.txt", "A content", "one"), new Item("sub/b.txt", long1, "one"), new Item("empty.txt", "", "one")]);

        Delete(path, "a.txt", "one");
        ZipEncryptedWriter.Move(path, [new PathChange("sub/b.txt", "b.txt", false)], "one", null, CancellationToken.None);
        ZipEncryptedWriter.ChangePassword(path, "one", "two", null, CancellationToken.None);

        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = "two" };
        Assert.Null(zip.GetEntry("a.txt"));
        using (var reader = new StreamReader(zip.GetInputStream(zip.GetEntry("b.txt"))))
        {
            Assert.Equal(long1, reader.ReadToEnd());
        }

        Assert.Equal(0, zip.GetEntry("empty.txt").Size);
    }

    // ------------------------------------------------------------------ 理由の文

    [Fact]
    public void 理由は日本語の文で項目の名前を見える形で出す()
    {
        var archive = Mixed(aes: true, deflate: false);
        var ex = Assert.Throws<RewriteReadException>(() => Delete(archive, "a.txt", "one"));

        var reason = Strings.Reason(ex);
        Assert.Equal(Strings.RewriteUnreadable(RewriteReadFailure.Password, "sub/b.txt"), reason);
        Assert.Contains("sub/b.txt", reason);

        // SharpZipLib の英語の文 (Invalid password など) を出さない
        Assert.DoesNotContain("Invalid", reason, StringComparison.Ordinal);

        // 文字の向きを変える記号や U+2028 は、そのまま出さない
        var tricky = "a" + (char)0x202E + "txt.exe" + (char)0x2028 + "b";
        foreach (var kind in Enum.GetValues<RewriteReadFailure>())
        {
            var text = Strings.Reason(new RewriteReadException(tricky, kind, new InvalidDataException(), encrypted: true));
            Assert.DoesNotContain((char)0x202E, text);
            Assert.DoesNotContain((char)0x2028, text);
        }
    }

    // ------------------------------------------------------------------ 下回り

    /// <summary>項目の圧縮の方式を、ローカルの見出しと中央ディレクトリの両方で書き換える。</summary>
    private static void SetMethod(byte[] bytes, string name, short method)
    {
        var encoded = Encoding.ASCII.GetBytes(name);
        var count = 0;
        for (var i = 0; i + 46 < bytes.Length; i++)
        {
            var local = bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04;
            var central = bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02;
            if (local && bytes.AsSpan(i + 30, encoded.Length).SequenceEqual(encoded))
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i + 8, 2), method);
                count++;
            }
            else if (central && bytes.AsSpan(i + 46, encoded.Length).SequenceEqual(encoded))
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i + 10, 2), method);
                count++;
            }
        }

        Assert.Equal(2, count);
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var i = 0; i <= data.Length - pattern.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        return -1;
    }
}
