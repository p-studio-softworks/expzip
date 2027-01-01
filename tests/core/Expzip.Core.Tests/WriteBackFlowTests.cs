using System.IO.Compression;
using Expzip.Archives;
using Expzip.Flows;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// 書き戻しの流れ (<see cref="WriteBackFlow"/>)。取り出したファイルを見張るか、書き戻してよいか、保存されたときの問い、暗号化の有無による書き方、古い名前の項目の削除、
/// 失敗したときの文、終わるときに書き戻していない編集をどうするか。画面を偽物にし、書庫は本物で確かめる。
/// </summary>
public sealed class WriteBackFlowTests : IDisposable
{
    private const string Archive = @"C:\Archives\sample.zip";

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ExpzipWriteBackFlow");

    public void Dispose() => _work.Delete(recursive: true);

    // ---- 書き戻してよいか (CanWriteBack) ----

    [Fact]
    public void 書き戻す先のタブが開いていて書き換えられれば尋ねずに書き戻す()
    {
        var (flow, prompts, _) = Make();

        Assert.True(flow.CanWriteBack(Session(), new WriteTarget(NamesAreDefault: true, IsEditable: true)));
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 書き戻す先のタブが閉じられていれば注意を出して書き戻さない()
    {
        // タブが開いていないと、パスワードが要るかどうかも分からない (#463)
        var (flow, prompts, _) = Make(PromptAnswer.Ok);

        Assert.False(flow.CanWriteBack(Session(), null));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.ApplyEditArchiveClosed("docs/a.txt", "sample.zip"), asked.Message);
        Assert.Equal(PromptButtons.Ok, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.None, asked.Default);
    }

    [Fact]
    public void 名前の読み方を選び直した書庫へは知らせて書き戻さない()
    {
        // 名前で引き当てるので、読み方が違うと別の項目を足してしまう (#335)
        var (flow, prompts, _) = Make(PromptAnswer.Ok);

        Assert.False(flow.CanWriteBack(Session(), new WriteTarget(NamesAreDefault: false, IsEditable: false)));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.NamesChosenReadOnly, asked.Message);
        Assert.Equal(PromptIcon.Information, asked.Icon);
    }

    [Fact]
    public void 読み取りのみの書庫へは注意を出して書き戻さない()
    {
        var (flow, prompts, _) = Make(PromptAnswer.Ok);

        Assert.False(flow.CanWriteBack(Session(), new WriteTarget(NamesAreDefault: true, IsEditable: false)));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(Strings.ApplyEditReadOnly("docs/a.txt", "sample.zip"), asked.Message);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
    }

    [Fact]
    public void 開いている書庫の中身から書き戻せるかを読み取る()
    {
        var zip = Zip("open.zip", ("a.txt", "a"));

        var target = WriteTarget.From(ArchiveReader.Open(zip, NameReading.Default));

        Assert.True(target.NamesAreDefault);
        Assert.True(target.IsEditable);
    }

    // ---- 見張るか (DecideWatch) ----

    [Fact]
    public void 書き換えられる書庫から開いたファイルは見張る()
        => Assert.Equal(
            new WatchDecision(Watch: true, Strings.OpenedWatching("a.txt")),
            WriteBackFlow.DecideWatch("a.txt", ArchiveFormat.Zip, isEditable: true, otherPassword: false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 別のパスワードでも、読み取りのみのことを先に言う
    public void 読み取りのみの書庫から開いたファイルは見張らず形式の名前を添えて知らせる(bool otherPassword)
        => Assert.Equal(
            new WatchDecision(Watch: false, Strings.OpenedReadOnly("a.txt", ArchiveFormats.DisplayName(ArchiveFormat.SevenZip))),
            WriteBackFlow.DecideWatch("a.txt", ArchiveFormat.SevenZip, isEditable: false, otherPassword));

    [Fact]
    public void ほかの項目と別のパスワードで取り出したファイルは見張らない()
        => Assert.Equal(
            new WatchDecision(Watch: false, Strings.OpenedOtherPassword("a.txt")),
            WriteBackFlow.DecideWatch("a.txt", ArchiveFormat.Zip, isEditable: true, otherPassword: true));

    // ---- 保存されたときに尋ねる (ConfirmApply) ----

    [Theory]
    [InlineData(PromptAnswer.Yes, true)]
    [InlineData(PromptAnswer.No, false)]
    [InlineData(PromptAnswer.None, false)]
    public void 書き戻せれば初めにはいを選んだ問いで反映するかを尋ねる(object answer, bool expected)
    {
        var (flow, prompts, _) = Make((PromptAnswer)answer);

        Assert.Equal(expected, flow.ConfirmApply(Session(), new WriteTarget(NamesAreDefault: true, IsEditable: true)));
        Assert.Equal(
            (Strings.ConfirmApplyEdit("docs/a.txt"), PromptButtons.YesNo, PromptIcon.Question, PromptAnswer.Yes),
            Assert.Single(prompts.Asked));
    }

    [Theory]
    [InlineData(false, true, true)] // タブが閉じられている
    [InlineData(true, false, true)] // 名前の読み方を選び直している
    [InlineData(true, true, false)] // 読み取りのみ
    public void 書き戻せなければ理由だけを知らせて反映するかは尋ねない(bool isOpen, bool namesAreDefault, bool isEditable)
    {
        var (flow, prompts, _) = Make(PromptAnswer.Ok);

        Assert.False(flow.ConfirmApply(Session(), isOpen ? new WriteTarget(namesAreDefault, isEditable) : null));

        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.Ok, asked.Buttons);
        Assert.NotEqual(Strings.ConfirmApplyEdit("docs/a.txt"), asked.Message);
    }

    // ---- 書き方 (Write) ----

    [Fact]
    public void パスワードの要らない書庫では同じ名前の項目を置き換える()
    {
        var zip = Zip("plain.zip", ("docs/a.txt", "old"), ("docs/b.txt", "b"));
        var session = Session(zip, "new content");

        var result = WriteBackFlow.Write(session, null, null, CancellationToken.None);

        Assert.False(result.Cancelled);
        Assert.Empty(result.Failed);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(2, archive.Entries.Count);
        using var reader = new StreamReader(archive.GetEntry("docs/a.txt")!.Open());
        Assert.Equal("new content", reader.ReadToEnd());
    }

    [Fact]
    public void パスワード付きの書庫では同じパスワードで暗号化して入れる()
    {
        var zip = Path.Combine(_work.FullName, "locked.zip");
        ZipArchiveWriter.CreateEmpty(zip);
        var session = Session(zip, "secret", destination: string.Empty, entryPath: "a.txt");

        var result = WriteBackFlow.Write(session, "pw", null, CancellationToken.None);

        Assert.Empty(result.Failed);
        using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(zip) { Password = "pw" };
        var entry = archive.GetEntry("a.txt");
        Assert.NotNull(entry);
        Assert.True(entry.IsCrypted || entry.AESKeySize > 0);
    }

    // ---- 失敗したときの文 (Failed、Judge) ----

    [Fact]
    public void 書き換えで例外が起きたら理由を出しパスワードは忘れない()
    {
        var (flow, _, passwords) = Make();
        passwords.Remember(Archive, "Kagi-2026");
        var ex = new IOException("disk");

        Assert.Equal(Strings.ApplyEditFailed("docs/a.txt", Strings.Reason(ex)), flow.Failed(Session(), ex));
        Assert.Equal("Kagi-2026", passwords.Get(Archive));
    }

    [Fact]
    public void 書き換えで読めない項目があれば別の場所に残すよう添えてパスワードを忘れる()
    {
        // 何度反映しても同じところで止まる (#442)
        var (flow, _, passwords) = Make();
        passwords.Remember(Archive, "Kagi-2026");
        var ex = new RewriteReadException("b.txt", RewriteReadFailure.Password, new IOException(), encrypted: true);

        var reason = Strings.Reason(ex) + Environment.NewLine + Environment.NewLine + Strings.ApplyEditKeepElsewhere;
        Assert.Equal(Strings.ApplyEditFailed("docs/a.txt", reason), flow.Failed(Session(), ex));
        Assert.Null(passwords.Get(Archive));
    }

    [Fact]
    public void 中の書庫の保存で読めない項目があれば名前を付けて保存するよう添える()
    {
        var (flow, _, _) = Make();
        var ex = new RewriteReadException("b.txt", RewriteReadFailure.Unsupported, new IOException(), encrypted: false);
        var nest = new NestSession(Archive, Entry("docs/inner.zip"), Temp("inner.zip", "zip"), "docs");

        var reason = Strings.Reason(ex) + Environment.NewLine + Environment.NewLine + Strings.NestSaveAsInstead;
        Assert.Equal(Strings.ApplyEditFailed("docs/inner.zip", reason), flow.Failed(nest, ex));
    }

    [Fact]
    public void 中断したらステータスバーに出す()
    {
        var outcome = WriteBackFlow.Judge(Session(), new AddResult(0, 0, 0, [], Cancelled: true));

        Assert.False(outcome.Written);
        Assert.Equal(Strings.ApplyEditCancelled, outcome.CancelledStatus);
        Assert.Null(outcome.Failure);
    }

    [Fact]
    public void 追加できなかったら初めの理由を出す()
    {
        var outcome = WriteBackFlow.Judge(Session(), new AddResult(0, 0, 0, [("a.txt", "使用中"), ("a.txt", "別")], Cancelled: false));

        Assert.Null(outcome.CancelledStatus);
        Assert.Equal(Strings.ApplyEditFailed("docs/a.txt", "使用中"), outcome.Failure);
    }

    [Fact]
    public void 置き換えられたら書き戻せた()
    {
        Assert.True(WriteBackFlow.Judge(Session(), new AddResult(0, 1, 0, [], Cancelled: false)).Written);
    }

    // ---- 古い名前の項目 (StaleName、DeleteStale) ----

    [Fact]
    public void 書き戻した名前が元の名前と同じなら消さない()
    {
        Assert.Null(WriteBackFlow.StaleName(Session()));
    }

    [Fact]
    public void いちばん上の項目でも名前が同じなら消さない()
    {
        Assert.Null(WriteBackFlow.StaleName(Session(destination: string.Empty, entryPath: "a.txt")));
    }

    [Fact]
    public void 区切りが円記号の書庫では元の名前の項目を消す()
    {
        var session = new EditSession(
            Archive, new ArchiveEntry { FullPath = "docs/a.txt", SourceName = @"docs\a.txt", Name = "a.txt" }, Temp("a.txt", "a"), "docs");

        Assert.Equal(@"docs\a.txt", WriteBackFlow.StaleName(session));
    }

    [Fact]
    public void 古い名前の項目だけを消す()
    {
        var zip = Zip("stale.zip", (@"docs\a.txt", "old"), ("docs/a.txt", "new"));

        WriteBackFlow.DeleteStale(zip, @"docs\a.txt", null);

        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal("docs/a.txt", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public void 古い名前の項目を消せなくても知らせない()
    {
        // 消せなくても書き戻し自体は済んでいる
        WriteBackFlow.DeleteStale(Path.Combine(_work.FullName, "missing.zip"), "a.txt", null);
    }

    // ---- 終わるとき (ConfirmPending) ----

    [Fact]
    public void 書き戻していない編集が無ければ尋ねずに閉じる()
    {
        var (flow, prompts, _) = Make();

        var decision = flow.ConfirmPending([null, Nest("inner.zip")], [Session()]);

        Assert.Equal(PendingNext.Close, decision.Next);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void 書き戻していない編集があれば初めにはいを選んだ注意で名前を並べて尋ねる()
    {
        var (flow, prompts, _) = Make(PromptAnswer.Cancel);
        var edit = Changed(Session());
        var nest = Nest("inner.zip");
        Touch(nest.TempPath, "changed!");

        var decision = flow.ConfirmPending([null, nest], [edit]);

        Assert.Equal(PendingNext.Stay, decision.Next);
        var asked = Assert.Single(prompts.Asked);
        Assert.Equal(PromptButtons.YesNoCancel, asked.Buttons);
        Assert.Equal(PromptIcon.Warning, asked.Icon);
        Assert.Equal(PromptAnswer.Yes, asked.Default);

        // 外のアプリで編集したファイルが先、中の書庫が後
        var names = Strings.Bullet + "docs/a.txt" + Environment.NewLine + Strings.Bullet + "docs/inner.zip";
        Assert.Equal(Strings.ConfirmPendingEdits(names), asked.Message);
    }

    [Fact]
    public void 親のタブが閉じられた中の書庫は尋ねない()
    {
        var (flow, prompts, _) = Make();
        var nest = Nest("inner.zip");
        nest.Orphan();
        Touch(nest.TempPath, "changed!");

        Assert.Equal(PendingNext.Close, flow.ConfirmPending([nest], []).Next);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public void いいえなら破棄して閉じ聞き直さない()
    {
        var (flow, _, _) = Make(PromptAnswer.No);
        var edit = Changed(Session());
        var nest = Nest("inner.zip");
        Touch(nest.TempPath, "changed!");

        var decision = flow.ConfirmPending([nest], [edit]);

        Assert.Equal(PendingNext.Close, decision.Next);
        Assert.False(edit.HasPendingChanges);
        Assert.False(nest.HasPendingChanges);
    }

    [Fact]
    public void はいなら外のアプリで編集したファイルだけを渡して書き戻してから閉じる()
    {
        // 中の書庫は、書き戻したあとで内側から順に探し直す (NestFlow.InnermostPending)
        var (flow, _, _) = Make(PromptAnswer.Yes);
        var edit = Changed(Session());
        var quiet = Session(entryPath: "docs/quiet.txt");
        var nest = Nest("inner.zip");
        Touch(nest.TempPath, "changed!");

        var decision = flow.ConfirmPending([nest], [edit, quiet]);

        Assert.Equal(PendingNext.Apply, decision.Next);
        Assert.Same(edit, Assert.Single(decision.Pending));
        Assert.True(edit.HasPendingChanges);
        Assert.True(nest.HasPendingChanges);
    }

    // ---- 部品 ----

    private (WriteBackFlow Flow, FakePrompts Prompts, PasswordMemory Passwords) Make(params PromptAnswer[] answers)
    {
        var passwords = new PasswordMemory();
        var prompts = new FakePrompts(answers);
        return (new WriteBackFlow(passwords, prompts), prompts, passwords);
    }

    private EditSession Session(
        string archive = Archive, string content = "content", string destination = "docs", string entryPath = "docs/a.txt")
    {
        var entry = Entry(entryPath);
        return new EditSession(archive, entry, Temp(entry.Name, content), destination);
    }

    private NestSession Nest(string name)
        => new(Archive, Entry("docs/" + name), Temp(name, "zip"), "docs");

    private static ArchiveEntry Entry(string fullPath)
    {
        var name = fullPath[(fullPath.LastIndexOf('/') + 1)..];
        return new ArchiveEntry { FullPath = fullPath, SourceName = fullPath, Name = name };
    }

    /// <summary>取り出した一時ファイルの代わり。名前が重ならないよう、毎回新しいフォルダーに作る。</summary>
    private string Temp(string name, string content)
    {
        var path = Path.Combine(_work.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>一時ファイルを書き換えて、書き戻していない編集にする。</summary>
    private static EditSession Changed(EditSession session)
    {
        Touch(session.TempPath, "changed!");
        Assert.True(session.DetectChange());
        return session;
    }

    /// <summary>大きさの違う中身で書き換える。書き換わったかは大きさと更新日時で見るため。</summary>
    private static void Touch(string path, string content)
    {
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
    }

    private string Zip(string name, params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_work.FullName, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entryName).Open());
            writer.Write(content);
        }

        return path;
    }

    /// <summary>決めた順に答える画面。尋ねられたことを控える。</summary>
    private sealed class FakePrompts(params PromptAnswer[] answers) : IUserPrompts
    {
        private readonly Queue<PromptAnswer> _answers = new(answers);

        public List<(string Message, PromptButtons Buttons, PromptIcon Icon, PromptAnswer Default)> Asked { get; } = [];

        public PromptAnswer Ask(string message, PromptButtons buttons, PromptIcon icon, PromptAnswer defaultAnswer)
        {
            Asked.Add((message, buttons, icon, defaultAnswer));
            Assert.True(_answers.Count > 0, "決めた答えより多く尋ねた");
            return _answers.Dequeue();
        }

        public string? ChooseFolder(string title) => throw new InvalidOperationException("フォルダーは選ばない");
    }
}
