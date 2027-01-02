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
            () => ZipEncryptedWriter.CreateFolder(archive, "new", "one", CancellationToken.None),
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

    // ------------------------------------------------------------------ 暗号化項目を 1 つも残さない書き換え (#464)

    [Fact]
    public void 暗号化項目を1つも残さない書き換えで打ち間違いが確かめを偶然通っても止める()
    {
        // 1 項目だけの旧方式 (ZipCrypto) 格納書庫: 打ち間違いが確かめを通っても全置換・全削除で止まる
        var single = _place.PathOf("single-replace.zip");
        Write(single, aes: false, deflate: false, [new Item("a.txt", "A content A content", "one")]);
        var typo = Enumerable.Range(0, 20000).Select(static i => "typo" + i)
            .First(p => ZipEncryption.CheckPassword(single, p, NameReading.Default, null).Outcome == PasswordCheck.Correct);

        var replacement = NewFile("a.txt", "replaced");
        var replaceEx = Refused(single, () => ZipEncryptedWriter.Add(single, [replacement], "", true, typo, null, CancellationToken.None));
        Assert.Equal(("a.txt", RewriteReadFailure.Password), (replaceEx.EntryName, replaceEx.Kind));
        Assert.True(replaceEx.ForgetsPassword);

        var deleteEx = Refused(single, () => Delete(single, "a.txt", typo));
        Assert.Equal(("a.txt", RewriteReadFailure.Password), (deleteEx.EntryName, deleteEx.Kind));
        Assert.True(deleteEx.ForgetsPassword);

        // 平文項目 + 暗号化項目の混在書庫: 暗号化項目を全削除するとき誤パスワードなら平文を誤暗号化せず止める
        var mixedPlain = _place.PathOf("plain-and-enc.zip");
        Write(mixedPlain, aes: false, deflate: false,
            [new Item("plain.txt", "plain content", null), new Item("secret.txt", "secret content", "one")]);
        var typoMixed = Enumerable.Range(0, 20000).Select(static i => "typo" + i)
            .First(p => ZipEncryption.CheckPassword(mixedPlain, p, NameReading.Default, null).Outcome == PasswordCheck.Correct);

        var mixEx = Refused(mixedPlain, () => Delete(mixedPlain, "secret.txt", typoMixed));
        Assert.Equal(("secret.txt", RewriteReadFailure.Password), (mixEx.EntryName, mixEx.Kind));
        Assert.True(mixEx.ForgetsPassword);

        // 正しいパスワードなら全置換も全削除もこれまでどおり成功する
        ZipEncryptedWriter.Add(single, [replacement], "", true, "one", null, CancellationToken.None);
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(single) { Password = "one" })
        using (var reader = new StreamReader(zip.GetInputStream(zip.GetEntry("a.txt"))))
        {
            Assert.Equal("replaced", reader.ReadToEnd());
        }
    }

    [Theory]
    [InlineData("secret content")]
    [InlineData("")]
    public void AESの1項目だけの書庫で認証値が合わないときは全置換と全削除を止める(string content)
    {
        // 確かめの値 (2 バイト) は通過しつつ認証値 (10 バイト) が一致しない状態 (誤パスワード偶然通過と同等)
        var path = _place.PathOf("aes-single-" + content.Length + ".zip");
        using (var output = new ZipOutputStream(File.Create(path)) { Password = "one", UseZip64 = UseZip64.Off })
        {
            output.PutNextEntry(new ZipEntry("a.txt")
            {
                CompressionMethod = CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
                AESKeySize = 256,
            });
            output.Write(Encoding.UTF8.GetBytes(content));
            output.CloseEntry();
        }

        long compSize;
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path))
        {
            compSize = zip.GetEntry("a.txt").CompressedSize;
        }

        var bytes = File.ReadAllBytes(path);
        var localNameLen = BitConverter.ToUInt16(bytes, 26);
        var localExtraLen = BitConverter.ToUInt16(bytes, 28);
        // ローカルデータの末尾 10 バイトが AES の認証コード。最後の 1 バイトを改ざんする
        bytes[30 + localNameLen + localExtraLen + (int)compSize - 1] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var replacement = NewFile("a.txt", "new content");
        var replaceEx = Refused(path, () => ZipEncryptedWriter.Add(path, [replacement], "", true, "one", null, CancellationToken.None));
        Assert.Equal(("a.txt", RewriteReadFailure.Damaged), (replaceEx.EntryName, replaceEx.Kind));
        Assert.True(replaceEx.ForgetsPassword);

        var deleteEx = Refused(path, () => Delete(path, "a.txt", "one"));
        Assert.Equal(("a.txt", RewriteReadFailure.Damaged), (deleteEx.EntryName, deleteEx.Kind));
        Assert.True(deleteEx.ForgetsPassword);
    }

    [Fact]
    public void 旧方式の0バイト項目と中身あり項目が混在するとき中身ありで確かめる()
    {
        var path = _place.PathOf("empty-and-secret.zip");
        Write(path, aes: false, deflate: false,
            [new Item("empty.txt", "", "one"), new Item("secret.txt", "secret content", "one")]);
        // empty.txt も secret.txt も 1 バイト照合を偶然通る誤パスワードを選ぶ。両方を通るのは 65536 個に 1 個なので、
        // 前の 20 万個までだと 5% ほどの回で見つからなかった (#537)。300 万個までなら見つからない回は無いに等しい
        // (e の -45 乗ほど)。見つかるまでに試す数の平均は 65536 個のままなので、ふだんかかる時間は変わらない
        var typo = Enumerable.Range(0, 3000000).Select(static i => "typo" + i)
            .First(p => Opens(path, "empty.txt", p) && Opens(path, "secret.txt", p));

        // empty.txt を残して secret.txt を削除: 0 バイト旧方式だけでは検証にならないため secret.txt を確かめて止まる
        var ex1 = Refused(path, () => Delete(path, "secret.txt", typo));
        Assert.Equal(("secret.txt", RewriteReadFailure.Password), (ex1.EntryName, ex1.Kind));

        // 両方削除: 0 バイトではなく中身ありの secret.txt を選んで止まる
        var ex2 = Refused(path, () => ZipEncryptedWriter.Delete(
            path, new HashSet<string>(StringComparer.Ordinal) { "empty.txt", "secret.txt" }, [], typo, CancellationToken.None));
        Assert.Equal(("secret.txt", RewriteReadFailure.Password), (ex2.EntryName, ex2.Kind));
    }

    [Fact]
    public void 小さい非対応の暗号化項目と大きい対応項目をまとめて消すとき対応項目で確かめて成功する()
    {
        var path = _place.PathOf("unsup-and-ok.zip");
        Write(path, aes: false, deflate: false,
            [new Item("tiny.lzma", "1234567890", "one"), new Item("bigger.txt", new string('B', 200), "one"), new Item("plain.txt", "plain", null)]);
        var bytes = File.ReadAllBytes(path);
        SetMethod(bytes, "tiny.lzma", 14);
        File.WriteAllBytes(path, bytes);

        // 暗号化 2 項目を正しいパスワードで全削除: tiny.lzma (非対応) ではなく bigger.txt (対応) で確かめるので成功する
        ZipEncryptedWriter.Delete(
            path, new HashSet<string>(StringComparer.Ordinal) { "tiny.lzma", "bigger.txt" }, [], "one", CancellationToken.None);

        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = "one" };
        var kept = Assert.Single(zip.Cast<ZipEntry>());
        Assert.Equal("plain.txt", kept.Name);
        Assert.True(kept.IsCrypted);
    }

    [Fact]
    public void 残る暗号化項目があるときは別のパスワードの項目を削除できる()
    {
        var archive = Mixed(aes: true, deflate: true);
        Delete(archive, "sub/b.txt", "one");

        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = "one" };
        Assert.Null(zip.GetEntry("sub/b.txt"));
        Assert.NotNull(zip.GetEntry("a.txt"));
        Assert.NotNull(zip.GetEntry("c.txt"));
    }

    // ------------------------------------------------------------------ BZip2 項目の書き換え (#459)

    /// <summary>BZip2 で圧縮した暗号化項目を含む書庫を作る (AES-256 または旧方式 ZipCrypto)。</summary>
    private string BuildWithBZip2(string fileName, bool aes, string bzip2Content)
    {
        var raw = Encoding.UTF8.GetBytes(bzip2Content);
        using var bzStream = new MemoryStream();
        using (var bz = new ICSharpCode.SharpZipLib.BZip2.BZip2OutputStream(bzStream) { IsStreamOwner = false })
        {
            bz.Write(raw);
        }

        var compressed = bzStream.ToArray();
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(raw);

        var path = _place.PathOf(fileName);
        using (var output = new ZipOutputStream(File.Create(path)) { Password = "one", UseZip64 = UseZip64.Off })
        {
            var entry = new ZipEntry("bz.txt")
            {
                CompressionMethod = CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
                AESKeySize = aes ? 256 : 0,
            };
            if (aes)
            {
                entry.Size = compressed.Length;
            }

            output.PutNextEntry(entry);
            output.Write(compressed);
            output.CloseEntry();

            var plain = new ZipEntry("keep.txt")
            {
                CompressionMethod = CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
                AESKeySize = aes ? 256 : 0,
            };
            output.PutNextEntry(plain);
            output.Write(Encoding.UTF8.GetBytes("keep content"));
            output.CloseEntry();
        }

        var bytes = File.ReadAllBytes(path);
        var central = IndexOf(bytes, [0x50, 0x4B, 0x01, 0x02]);
        Assert.True(central > 0);
        if (aes)
        {
            // bz.txt のローカル見出しの拡張領域と、中央ディレクトリ先頭 (bz.txt) の拡張領域の 2 箇所を BZip2 (12) に変える
            var localNameLen = BitConverter.ToUInt16(bytes, 26);
            var localExtraLen = BitConverter.ToUInt16(bytes, 28);
            var localAes = IndexOf(bytes.AsSpan(30 + localNameLen, localExtraLen).ToArray(), [0x01, 0x99, 0x07, 0x00]);
            Assert.True(localAes >= 0);
            BitConverter.TryWriteBytes(bytes.AsSpan(30 + localNameLen + localAes + 9, 2), (ushort)12);

            var centralNameLen = BitConverter.ToUInt16(bytes, central + 28);
            var centralExtraLen = BitConverter.ToUInt16(bytes, central + 30);
            var centralAes = IndexOf(bytes.AsSpan(central + 46 + centralNameLen, centralExtraLen).ToArray(), [0x01, 0x99, 0x07, 0x00]);
            Assert.True(centralAes >= 0);
            BitConverter.TryWriteBytes(bytes.AsSpan(central + 46 + centralNameLen + centralAes + 9, 2), (ushort)12);

            BitConverter.TryWriteBytes(bytes.AsSpan(22, 4), raw.Length);
            BitConverter.TryWriteBytes(bytes.AsSpan(central + 24, 4), raw.Length);
            if ((BitConverter.ToUInt16(bytes, 6) & 0x08) != 0)
            {
                var dataEnd = 30 + localNameLen + localExtraLen + BitConverter.ToInt32(bytes, central + 20);
                Assert.Equal(0x08074B50, BitConverter.ToInt32(bytes, dataEnd));
                BitConverter.TryWriteBytes(bytes.AsSpan(dataEnd + 12, 4), raw.Length);
            }
        }
        else
        {
            // ZipCrypto: データ記述子 (bit 3) ありで書いたため ModTime 照合になり CRC/Size 書換え後も正常復号できる
            Assert.True((BitConverter.ToUInt16(bytes, 6) & 0x08) != 0);
            BitConverter.TryWriteBytes(bytes.AsSpan(8, 2), (ushort)12);
            BitConverter.TryWriteBytes(bytes.AsSpan(14, 4), (uint)crc.Value);
            BitConverter.TryWriteBytes(bytes.AsSpan(22, 4), raw.Length);
            BitConverter.TryWriteBytes(bytes.AsSpan(central + 10, 2), (ushort)12);
            BitConverter.TryWriteBytes(bytes.AsSpan(central + 16, 4), (uint)crc.Value);
            BitConverter.TryWriteBytes(bytes.AsSpan(central + 24, 4), raw.Length);
            var dataEnd = 30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28)
                          + BitConverter.ToInt32(bytes, central + 20);
            Assert.Equal(0x08074B50, BitConverter.ToInt32(bytes, dataEnd));
            BitConverter.TryWriteBytes(bytes.AsSpan(dataEnd + 4, 4), (uint)crc.Value);
            BitConverter.TryWriteBytes(bytes.AsSpan(dataEnd + 12, 4), raw.Length);
        }

        File.WriteAllBytes(path, bytes);

        // 前提: SharpZipLib で BZip2 項目として復号・伸長できる
        using var verify = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = "one" };
        var bzEntry = verify.GetEntry("bz.txt");
        Assert.Equal(CompressionMethod.BZip2, bzEntry.CompressionMethod);
        using var reader = new StreamReader(verify.GetInputStream(bzEntry));
        Assert.Equal(bzip2Content, reader.ReadToEnd());

        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BZip2の項目を含むパスワード付き書庫をDeflateで書き換えられる(bool aes)
    {
        var text = string.Concat(Enumerable.Repeat("BZip2 payload line\n", 80));
        var archive = BuildWithBZip2(aes ? "bz-aes.zip" : "bz-zipcrypto.zip", aes, text);
        var added = NewFile("added.txt", "added");

        // 追加・フォルダー作成・移動・削除・パスワード変更のいずれも落ちずに成功する
        ZipEncryptedWriter.Add(archive, [added], "", false, "one", null, CancellationToken.None);
        Assert.Equal(FolderCreation.Created, ZipEncryptedWriter.CreateFolder(archive, "sub", "one", CancellationToken.None));
        ZipEncryptedWriter.Move(archive, [new PathChange("added.txt", "sub/added.txt", false)], "one", null, CancellationToken.None);
        Delete(archive, "keep.txt", "one");
        Assert.True(ZipEncryptedWriter.ChangePassword(archive, "one", "two", null, CancellationToken.None));

        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(archive) { Password = "two" };
        var bz = zip.GetEntry("bz.txt");
        Assert.NotNull(bz);
        Assert.True(bz.IsCrypted);
        Assert.Equal(256, bz.AESKeySize);
        Assert.Equal(CompressionMethod.Deflated, bz.CompressionMethod);
        using var reader = new StreamReader(zip.GetInputStream(bz));
        Assert.Equal(text, reader.ReadToEnd());
    }

    [Fact]
    public void NotImplementedExceptionも英語のまま出さず日本語の理由になる()
    {
        var reason = Strings.Reason(new NotImplementedException("Compression method not supported"));
        Assert.Equal(Strings.UnsupportedCompressionMethod, reason);
        Assert.DoesNotContain("Compression method", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void パスワード付き書庫へパスワード無しのAddを呼んでも平文で上書きせず止める(bool aes)
    {
        // #463 の Core 側防衛線: 暗号化された項目を含む書庫へパスワード無しの道で書き込めない
        var path = _place.PathOf(aes ? "guard-aes.zip" : "guard-zipcrypto.zip");
        Write(path, aes, deflate: false, [new Item("a.txt", "secret A", "one"), new Item("b.txt", "secret B", "one")]);
        var before = File.ReadAllBytes(path);
        var replacement = NewFile("a.txt", "PLAINTEXT");

        var ex = Assert.Throws<EncryptedArchiveRequiresPasswordException>(
            () => ZipArchiveWriter.Add(path, [replacement], "", replaceExisting: true, null, CancellationToken.None));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Contains("パスワード", Strings.Reason(ex));
        Assert.DoesNotContain("password-protected", Strings.Reason(ex), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DOSの円記号区切りを含むパスワード付き書庫を書き戻しても重複せず落ちない(bool aes)
    {
        // #459 の実装後確認: `sub\a.txt` を含むパスワード付き書庫へ `sub/a.txt` として書き戻しても重複しない
        var path = _place.PathOf(aes ? "dos-aes.zip" : "dos-zipcrypto.zip");
        Write(path, aes, deflate: false, [new Item(@"sub\a.txt", "old content", "one"), new Item("keep.txt", "keep", "one")]);
        var updated = NewFile("a.txt", "new content");

        var result = ZipEncryptedWriter.Add(path, [updated], "sub", replaceExisting: true, "one", null, CancellationToken.None);
        Assert.Equal(1, result.Replaced);

        // 旧名前削除を続けて呼んでも重複による ArgumentException で落ちない
        ZipEncryptedWriter.Delete(path, new HashSet<string>(StringComparer.Ordinal) { @"sub\a.txt" }, [], "one", CancellationToken.None);

        using var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(path) { Password = "one" };
        var names = zip.Cast<ZipEntry>().Select(static e => e.Name).ToList();
        Assert.Single(names, static n => n.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));
        var entry = zip.GetEntry("sub/a.txt");
        Assert.NotNull(entry);
        Assert.True(entry.IsCrypted);
        using var reader = new StreamReader(zip.GetInputStream(entry));
        Assert.Equal("new content", reader.ReadToEnd());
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
