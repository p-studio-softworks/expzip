using System.Text;
using Expzip.Archives;
using Expzip.Inspection;
using Expzip.Localization;
using ICSharpCode.SharpZipLib.Zip;

namespace Expzip.Tests;

/// <summary>
/// 項目ごとに別のパスワードが付いた ZIP (#438)。合わない項目は失敗した項目にし (理由は「パスワードが違います。…」)、
/// ほかの項目は展開する。展開の外へ例外を出さない (前は SharpCompress の例外が出て「予期しないエラー」になった)。
/// </summary>
/// <remarks>
/// AES の場合は、SharpCompress の例外の文 (<c>bad password</c>) で見分けている。SharpCompress を更新して文が変わると、
/// AES の場合だけが落ちる (理由が「書庫のデータが壊れています」になる) ので、それで気付ける。
/// </remarks>
public sealed class MixedPasswordTests : IDisposable
{
    private readonly LinkPlace _place = new();

    public void Dispose() => _place.Dispose();

    /// <summary>項目の名前、中身、パスワード (null なら暗号化しない)、リンクか。</summary>
    private sealed record Item(string Name, string Content, string? Password, bool Link = false);

    /// <summary>
    /// 項目ごとにパスワードを変えた ZIP を作る。
    /// </summary>
    /// <remarks>
    /// 暗号化の見出しは乱数で作られ、別のパスワードでも照合を通ることがある (旧方式は 256 回に 1 回、AES は 65536 回に 1 回)。
    /// 通ると、パスワードが違うのではなく中身が壊れているとして失敗し、テストの結果が変わる。テストで使う別のパスワードで開けないことを確かめ、開けたら作り直す。
    /// </remarks>
    private string Mixed(string fileName, bool aes, bool deflate, params Item[] items)
    {
        var path = _place.PathOf(fileName);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Write(path, aes, deflate, items);
            if (items.Where(static i => i.Password is not null)
                .All(i => Others(i.Password!).All(other => !Opens(path, i.Name, other))))
            {
                return path;
            }
        }

        throw new InvalidOperationException("項目が、何度作ってもテストで使う別のパスワードで開けてしまう");
    }

    /// <summary>テストで使うパスワードのうち、<paramref name="password"/> でないもの。</summary>
    /// <remarks>
    /// どの項目にも付けない違うパスワード (zzz) も入れる。方式を確かめられない項目では、zzz が照合を偶然通ると
    /// 違うと分からず、確かめられないとして返るため (#537)。
    /// </remarks>
    private static IEnumerable<string> Others(string password) => new[] { "one", "two", "zzz" }.Where(p => p != password);

    /// <summary>
    /// 項目を <paramref name="password"/> で開けてしまうか。展開は SharpZipLib で開けないと SharpCompress で開き直し、
    /// SharpCompress は旧方式の照合に 2 通りの値を試すので、どちらかで開ければ開けるとみなす。
    /// </summary>
    private static bool Opens(string path, string name, string password)
        => OpensWithSharpZipLib(path, name, password) || OpensWithSharpCompress(path, name, password);

    private static void Write(string path, bool aes, bool deflate, Item[] items)
    {
        using var output = new ZipOutputStream(File.Create(path));
        foreach (var item in items)
        {
            output.Password = item.Password;
            var content = Encoding.UTF8.GetBytes(item.Content);
            var entry = new ZipEntry(item.Name)
            {
                CompressionMethod = deflate && !item.Link ? CompressionMethod.Deflated : CompressionMethod.Stored,
                DateTime = new DateTime(2026, 1, 1),
            };

            if (item.Link)
            {
                // Unix のシンボリックリンク (Info-ZIP の形)。中身が指す先
                entry.HostSystem = 3;
                entry.ExternalFileAttributes = unchecked((int)0xA1FF0000);
            }

            if (aes && item.Password is not null)
            {
                entry.AESKeySize = 256;
            }

            output.PutNextEntry(entry);
            output.Write(content);
            output.CloseEntry();
        }
    }

    private static bool OpensWithSharpZipLib(string path, string name, string password)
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

    private static bool OpensWithSharpCompress(string path, string name, string password)
    {
        try
        {
            using var zip = SharpCompress.Archives.Zip.ZipArchive.OpenArchive(
                File.OpenRead(path), new SharpCompress.Readers.ReaderOptions { Password = password });
            using var stream = zip.Entries.Single(e => e.Key == name).OpenEntryStream();
            return true;
        }
        catch (Exception ex) when (ex is SharpCompress.Common.SharpCompressException or IOException)
        {
            return false;
        }
    }

    private ExtractResult Extract(
        string archive, EntrySelection? selection = null, ExtractOverwrite? overwrite = null, string password = "one")
        => ArchiveExtractor.Extract(archive, ArchiveFormat.Zip, NameReading.Default, selection, _place.Output,
            overwrite ?? false, progress: null, cancellationToken: CancellationToken.None, password: password);

    private static PasswordCheck Check(string archive, string password, EntrySelection? scope = null)
        => ZipEncryption.CheckPassword(archive, password, NameReading.Default, scope).Outcome;

    private static ArchiveContents Open(string archive)
        => ArchiveReader.Open(archive, NameReading.Default, null, CancellationToken.None);

    private string ThreeItems(bool aes, bool deflate)
        => Mixed("mixed.zip", aes, deflate,
            new Item("a.txt", "A content", "one"),
            new Item("sub/b.txt", "B content", "two"),
            new Item("c.txt", "C content", "one"));

    public static TheoryData<bool, bool> Kinds() => new() { { true, false }, { true, true }, { false, false }, { false, true } };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void 別のパスワードの項目だけを失敗した項目にしてほかの項目は展開する(bool aes, bool deflate)
    {
        var archive = ThreeItems(aes, deflate);
        Assert.Equal(PasswordCheck.Correct, Check(archive, "one"));

        var result = Extract(archive);

        Assert.Equal(2, result.Extracted);
        Assert.Equal("A content", File.ReadAllText(_place.In("a.txt")));
        Assert.Equal("C content", File.ReadAllText(_place.In("c.txt")));
        var failed = Assert.Single(result.Failed);
        Assert.Equal(("sub/b.txt", Strings.WrongPasswordItem), failed);
        Assert.Empty(result.NotReplaced);
        Assert.Empty(result.Rejected);
        Assert.False(File.Exists(_place.In("sub/b.txt")));

        // 書庫にフォルダーの項目は無いので、失敗した項目のためだけに親のフォルダーを作らない
        Assert.False(Directory.Exists(_place.In("sub")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void 上書きを認めても既にあるファイルはそのまま残す(bool aes, bool deflate)
    {
        var archive = ThreeItems(aes, deflate);
        Directory.CreateDirectory(_place.In("sub"));
        File.WriteAllText(_place.In("sub/b.txt"), "既にある");

        var result = Extract(archive, overwrite: true);

        Assert.Equal("既にある", File.ReadAllText(_place.In("sub/b.txt")));
        Assert.Equal(("sub/b.txt", Strings.WrongPasswordItem), Assert.Single(result.Failed));
        Assert.Empty(result.NotReplaced);
        Assert.Equal("A content", File.ReadAllText(_place.In("a.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 別のパスワードの項目だけを選んでも例外にならない(bool aes)
    {
        // ドラッグと、選んだ項目から新しい書庫を作るときの選び方
        var archive = ThreeItems(aes, deflate: true);
        var root = Open(archive).Root;
        var b = root.Folders.Single(static f => f.Name == "sub").Files.Single();

        var file = Extract(archive, EntrySelection.From([b], []));
        Assert.Equal(("sub/b.txt", Strings.WrongPasswordItem), Assert.Single(file.Failed));
        Assert.Equal(0, file.Extracted);

        var folder = Extract(archive, EntrySelection.From([], [root.Folders.Single(static f => f.Name == "sub")]));
        Assert.Equal(("sub/b.txt", Strings.WrongPasswordItem), Assert.Single(folder.Failed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 別のパスワードのリンクは取り出さなかったリンクにする(bool aes)
    {
        var archive = Mixed("link.zip", aes, deflate: false,
            new Item("a.txt", "A content", "one"),
            new Item("l", "a.txt", "two", Link: true));

        var result = ArchiveExtractor.Extract(archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None, password: "one",
            links: new LinkOptions { Collect = true });

        Assert.Equal(("l", Strings.WrongPasswordItem), Assert.Single(result.LinkFailures));
        Assert.Empty(result.FailedExceptLinks());
        Assert.Empty(result.Links);
        Assert.Equal("A content", File.ReadAllText(_place.In("a.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 検査では読めなかった項目としてパスワードが違うと出す(bool aes)
    {
        var archive = ThreeItems(aes, deflate: true);

        var report = ArchiveInspector.Inspect(Open(archive), "one");

        Assert.False(report.Cancelled);
        var unreadable = Assert.Single(report.Findings, static f => f.Issue == InspectionIssue.Unreadable);
        Assert.Equal("sub/b.txt", unreadable.Target);
        Assert.Equal(Strings.WrongPasswordInspected, unreadable.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ハッシュ値の読み方でも別のパスワードの項目はパスワードが違う失敗にする(bool aes)
    {
        var archive = ThreeItems(aes, deflate: true);
        var opened = new Dictionary<string, Exception?>();

        ArchiveContentReader.Visit(archive, Open(archive), "one", item =>
        {
            try
            {
                using var stream = item.Open();
                stream.CopyTo(Stream.Null);
                opened[item.Name] = null;
            }
            catch (Exception ex)
            {
                opened[item.Name] = ex;
            }
        }, CancellationToken.None);

        Assert.Null(opened["a.txt"]);
        Assert.Null(opened["c.txt"]);
        Assert.IsType<WrongPasswordException>(opened["sub/b.txt"]);
        Assert.True(ArchiveContentReader.IsReadFailure(opened["sub/b.txt"]!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void パスワードの確かめは先頭の暗号化された項目で行う(bool aes)
    {
        // 前は先頭の中身のある項目で確かめていたので、先頭が暗号化されていないと、どのパスワードでも通った
        var archive = Mixed("plainfirst.zip", aes, deflate: true,
            new Item("plain.txt", "plain", null),
            new Item("a.txt", "A content", "one"));

        Assert.Equal(PasswordCheck.Correct, Check(archive, "one"));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "two"));
    }

    [Fact]
    public void 旧方式のDeflateで違うパスワードを確かめても例外を出さない()
    {
        // 違うパスワードで復号した中身は Deflate として読めず、SharpZipLib の例外や範囲外の例外になることがある。
        // 前は数百回に 1 回、確かめの受けを抜けて「予期しないエラー」になった (#438 の実装の確認)
        var archive = Mixed("deflate.zip", aes: false, deflate: true,
            new Item("a.txt", string.Concat(Enumerable.Repeat("A content ", 200)), "one"));

        for (var i = 0; i < 3000; i++)
        {
            _ = Check(archive, "wrong" + i);
        }

        Assert.Equal(PasswordCheck.Correct, Check(archive, "one"));
    }

    [Fact]
    public void 開き直しで壊れていると分かった項目はパスワードが違うとは言わずに失敗した項目にする()
    {
        // b の AES の拡張領域 (0x9901) の、ローカルの見出しの側の強さのバイトを、ありえない値にする。
        // 中央ディレクトリの側は正しいので、一覧と SharpZipLib での読み取りは AES-256 として扱い、パスワードが合わずに失敗し、
        // 開き直した SharpCompress がローカルの見出しで止まる
        var archive = ThreeItems(aes: true, deflate: true);
        var bytes = File.ReadAllBytes(archive);
        var local = IndexOf(bytes, Encoding.ASCII.GetBytes("sub/b.txt"), 0);
        var extra = IndexOf(bytes, [0x01, 0x99, 0x07, 0x00], local);
        Assert.True(local > 0 && extra > local && extra - local < 64);
        bytes[extra + 8] = 0x09;
        File.WriteAllBytes(archive, bytes);

        var result = Extract(archive);

        var failed = Assert.Single(result.Failed);
        Assert.Equal("sub/b.txt", failed.Name);
        Assert.NotEqual(Strings.WrongPasswordItem, failed.Reason);
        Assert.Equal(2, result.Extracted);

        var report = ArchiveInspector.Inspect(Open(archive), "one");
        Assert.Contains(report.Findings, static f => f.Issue == InspectionIssue.Unreadable && f.Target == "sub/b.txt");
    }

    // ------------------------------------------------------------------ 選んだ項目の中で確かめる (#438)

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 選んだ項目の中の暗号化された項目でパスワードを確かめる(bool aes)
    {
        var archive = ThreeItems(aes, deflate: true);

        var b = new EntrySelection(["sub/b.txt"]);
        Assert.Equal(PasswordCheck.Correct, Check(archive, "two", b));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "one", b));

        // 書庫の順で先にある a で確かめる
        var ab = new EntrySelection(["a.txt", "sub/b.txt"]);
        Assert.Equal(PasswordCheck.Correct, Check(archive, "one", ab));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "two", ab));

        // 書庫全体では先頭の a で確かめる。書き換えはこちら
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "two"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 別のパスワードの項目は選び直してそのパスワードで展開できる(bool aes)
    {
        var archive = ThreeItems(aes, deflate: true);

        var first = Extract(archive);
        Assert.True(first.PasswordMismatch);

        var again = Extract(archive, new EntrySelection(["sub/b.txt"]), overwrite: true, password: "two");
        Assert.Equal(1, again.Extracted);
        Assert.Empty(again.Failed);
        Assert.False(again.PasswordMismatch);
        Assert.Equal("B content", File.ReadAllText(_place.In("sub/b.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 選んだ中に確かめる項目が無ければ書庫全体で確かめる(bool aes)
    {
        var archive = Mixed("scope.zip", aes, deflate: true,
            new Item("plain.txt", "plain", null),
            new Item("a.txt", "A content", "one"),
            new Item("empty.txt", "", "two"),
            new Item("sub/b.txt", "B content", "two"));

        // 暗号化されていない項目だけ、大きさ 0 の項目だけを選ぶと、どのパスワードでも通るのではなく、書庫全体の a で確かめる
        foreach (var scope in new[] { new EntrySelection(["plain.txt"]), new EntrySelection(["empty.txt"]) })
        {
            Assert.Equal(PasswordCheck.Correct, Check(archive, "one", scope));
            Assert.Equal(PasswordCheck.Wrong, Check(archive, "two", scope));
            Assert.Equal(PasswordCheck.Wrong, Check(archive, "zzz", scope));
        }
    }

    [Fact]
    public void 確かめられない項目だけを選んでもどのパスワードでも通るわけではない()
    {
        // 攻撃の見本 (#438 の作業計画係の指摘)。旧方式で暗号化した b の方式を LZMA (14) と書き換えると、
        // SharpZipLib は読めず、SharpCompress も旧方式の LZMA に対応していないので、どのパスワードでも確かめられない。
        // 選んだ中で確かめられなければ書庫全体の a で確かめるので、違うパスワードは通らない
        var archive = ThreeItems(aes: false, deflate: true);
        var bytes = File.ReadAllBytes(archive);
        SetMethod(bytes, "sub/b.txt", 14);
        File.WriteAllBytes(archive, bytes);

        // SharpCompress はパスワードの照合を方式の確かめより先に行うので、違うパスワードはここで分かる。
        // 合うパスワード (two) は方式で読めず、書庫全体の a で確かめるので、通らない
        var b = new EntrySelection(["sub/b.txt"]);
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "zzz", b));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "one", b));
        Assert.Equal(PasswordCheck.Wrong, Check(archive, "two", b));
        Assert.Equal(PasswordCheck.Correct, Check(archive, "one"));

        // 書庫に確かめられる項目が 1 つも無ければ、合うパスワードは確かめられないとして返す (使うが覚えない)
        var only = Mixed("lzma.zip", aes: false, deflate: true, new Item("b.txt", "B content", "two"));
        var single = File.ReadAllBytes(only);
        SetMethod(single, "b.txt", 14);
        File.WriteAllBytes(only, single);
        Assert.Equal(PasswordCheck.Unverified, Check(only, "two"));
        Assert.Equal(PasswordCheck.Wrong, Check(only, "zzz"));
    }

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

    [Fact]
    public void 名前を選び直した書庫でも選んだ項目を名前で引き当てる()
    {
        // 名前を日本語 (cp932) で書いた書庫を、中国語 (簡体字) の読み方で開く。一覧の名前は、その読み方で読んだもの。
        // 読み方を渡さないと選んだ項目を引き当てられず、書庫全体の先頭 (one) で確かめてしまう
        var path = _place.PathOf("names.zip");
        using (var output = new ZipOutputStream(File.Create(path), StringCodec.FromCodePage(932)))
        {
            foreach (var (name, password) in new[] { ("甲.txt", "one"), ("乙.txt", "two") })
            {
                output.Password = password;
                output.PutNextEntry(new ZipEntry(name) { AESKeySize = 256, IsUnicodeText = false });
                output.Write(Encoding.UTF8.GetBytes(name));
                output.CloseEntry();
            }
        }

        var reading = NameReading.Chosen(936);
        var listed = ArchiveReader.Open(path, reading, null, CancellationToken.None).Root.Files.Select(static f => f.SourceName).ToList();
        Assert.Equal(2, listed.Distinct().Count());
        Assert.DoesNotContain("乙.txt", listed);

        // 書庫の 2 つ目 (乙、two) を、一覧と同じ読み方で読んだ名前
        string second;
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(File.OpenRead(path), false) { StringCodec = StringCodec.FromEncoding(reading.Encoding) })
        {
            second = zip[1].Name;
        }

        Assert.Contains(second, listed);
        var scope = new EntrySelection([second]);
        Assert.Equal(PasswordCheck.Correct, ZipEncryption.CheckPassword(path, "two", reading, scope).Outcome);
        Assert.Equal(PasswordCheck.Wrong, ZipEncryption.CheckPassword(path, "one", reading, scope).Outcome);
    }

    [Fact]
    public void 書庫を読めないときはパスワードが違うとは言わない()
    {
        var archive = ThreeItems(aes: true, deflate: true);
        using var hold = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = ZipEncryption.CheckPassword(archive, "one", NameReading.Default, null);

        Assert.Equal(PasswordCheck.Unreadable, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.Reason));
    }

    // ------------------------------------------------------------------ 忘れる印 (#438)

    [Fact]
    public void 正しいパスワードで暗号化されていない項目だけが壊れていても忘れない()
    {
        var archive = Mixed("plaindamaged.zip", aes: true, deflate: false,
            new Item("a.txt", "A content", "one"),
            new Item("plain.txt", "plain content", null));
        var bytes = File.ReadAllBytes(archive);
        var at = IndexOf(bytes, Encoding.ASCII.GetBytes("plain content"), 0);
        bytes[at] ^= 0xFF;
        File.WriteAllBytes(archive, bytes);

        var result = Extract(archive);

        Assert.Equal("plain.txt", Assert.Single(result.Failed).Name);
        Assert.False(result.PasswordMismatch);
    }

    [Fact]
    public void 打ち間違いが確かめを偶然通って中身が壊れたときも忘れる()
    {
        // パスワードが 1 つで項目も 1 つの旧方式の書庫では、打ち間違いが照合を偶然通ると、
        // 「パスワードが違います」の失敗は出ず、壊れた項目として失敗する。それでも忘れないと、入力し直せない
        var path = _place.PathOf("single.zip");
        Write(path, aes: false, deflate: false, [new Item("a.txt", "A content A content", "one")]);

        var typo = Enumerable.Range(0, 20000).Select(static i => "typo" + i)
            .First(p => Check(path, p) == PasswordCheck.Correct);

        var result = Extract(path, password: typo);

        Assert.Equal("a.txt", Assert.Single(result.Failed).Name);
        Assert.True(result.PasswordMismatch);
        Assert.False(File.Exists(_place.In("a.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 別のパスワードのリンクでも忘れる印を立てる(bool aes)
    {
        var archive = Mixed("linkmismatch.zip", aes, deflate: false,
            new Item("a.txt", "A content", "one"),
            new Item("l", "a.txt", "two", Link: true));

        var result = ArchiveExtractor.Extract(archive, ArchiveFormat.Zip, NameReading.Default, null, _place.Output,
            overwrite: false, progress: null, cancellationToken: CancellationToken.None, password: "one",
            links: new LinkOptions { Collect = true });

        Assert.True(result.PasswordMismatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 検査でも別のパスワードの項目があれば忘れる印を立てる(bool aes)
    {
        var mixed = ThreeItems(aes, deflate: true);
        Assert.True(ArchiveInspector.Inspect(Open(mixed), "one").PasswordMismatch);

        var same = Mixed("same.zip", aes, deflate: true, new Item("a.txt", "A content", "one"), new Item("c.txt", "C", "one"));
        Assert.False(ArchiveInspector.Inspect(Open(same), "one").PasswordMismatch);
    }

    [Fact]
    public void ハッシュ値の読み方では読み終えたときにCRCを照らし合わせる()
    {
        // 違うパスワードが照合を偶然通ると、中身は壊れたまま最後まで読める。照らし合わせないと、壊れた中身のハッシュ値が出る
        var path = _place.PathOf("single.zip");
        Write(path, aes: false, deflate: false, [new Item("a.txt", "A content A content", "one")]);
        var typo = Enumerable.Range(0, 20000).Select(static i => "typo" + i)
            .First(p => Check(path, p) == PasswordCheck.Correct);

        Exception? failure = null;
        ArchiveContentReader.Visit(path, Open(path), typo, item =>
        {
            Assert.True(item.Encrypted);
            try
            {
                using var stream = new CrcCheckedStream(item.Open(), item.ExpectedCrc);
                _ = FileHashes.Compute(stream, null, CancellationToken.None);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        Assert.IsType<DamagedDataException>(failure);

        // 正しいパスワードなら、照らし合わせても読める
        ArchiveContentReader.Visit(path, Open(path), "one", item =>
        {
            using var stream = new CrcCheckedStream(item.Open(), item.ExpectedCrc);
            _ = FileHashes.Compute(stream, null, CancellationToken.None);
        }, CancellationToken.None);
    }

    private static int IndexOf(byte[] data, byte[] pattern, int from)
    {
        for (var i = from; i <= data.Length - pattern.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        return -1;
    }
}
