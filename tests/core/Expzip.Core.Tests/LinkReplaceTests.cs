using System.Security.AccessControl;
using Expzip.Archives;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// リンクで既にあるファイルを置き換えるときも、ふつうのファイルと同じ確かめを通す (#508)。
/// </summary>
/// <remarks>
/// どのテストも、書庫の l.txt をふつうのファイル・ハードリンク・シンボリックリンクにして、結果を比べる。
/// 開発者モードがオフの PC ではシンボリックリンクを作れない。置き換えるはずのときは「権限がありません」で失敗し、元のファイルが残ることを確かめる。
/// </remarks>
[Collection(nameof(TraceCollection))]
public sealed class LinkReplaceTests
{
    private const string Old = "OLD";
    private const FileAttributes Protected = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    private static string NoPrivilege => Strings.Reason(new LinkPrivilegeException());

    [Theory]
    [InlineData("file", FileAttributes.ReadOnly)]
    [InlineData("file", FileAttributes.Hidden)]
    [InlineData("file", FileAttributes.System)]
    [InlineData("hard", FileAttributes.ReadOnly)]
    [InlineData("hard", FileAttributes.Hidden)]
    [InlineData("hard", FileAttributes.System)]
    [InlineData("sym", FileAttributes.ReadOnly)]
    [InlineData("sym", FileAttributes.Hidden)]
    [InlineData("sym", FileAttributes.System)]
    public void すべて置き換える指定では保護属性のファイルをリンクでも置き換えない(string kind, FileAttributes attribute)
    {
        // 確認を出さない取り出しでは、読み取り専用・隠し・システムのファイルを置き換えない。名前の変更では置き換えられてしまう
        using var log = new TraceLog();
        var tar = MakeTar(log, kind);
        var (destination, target) = Prepare(log);
        File.SetAttributes(target, attribute);

        var result = Extract(tar, destination, true);

        Assert.Equal("l.txt", Assert.Single(result.NotReplaced).Name);
        Assert.Empty(result.Failed);
        Assert.Equal(attribute, File.GetAttributes(target) & Protected);
        AssertOld(target);
        AssertNoLeftovers(log);
    }

    [Theory]
    [InlineData("file", FileAttributes.ReadOnly, false)]
    [InlineData("file", FileAttributes.ReadOnly, true)]
    [InlineData("file", FileAttributes.Hidden, false)]
    [InlineData("file", FileAttributes.System, false)]
    [InlineData("hard", FileAttributes.ReadOnly, false)]
    [InlineData("hard", FileAttributes.ReadOnly, true)]
    [InlineData("hard", FileAttributes.Hidden, false)]
    [InlineData("hard", FileAttributes.System, false)]
    [InlineData("sym", FileAttributes.ReadOnly, false)]
    [InlineData("sym", FileAttributes.ReadOnly, true)]
    [InlineData("sym", FileAttributes.Hidden, false)]
    [InlineData("sym", FileAttributes.System, false)]
    public void はいと答えた保護属性のファイルはリンクでも置き換える(string kind, FileAttributes attribute, bool withoutIgnoreReadOnly)
    {
        // 確認に名前が出るので、それを見て「はい」と答えたなら置き換える (#372)。
        // 読み取り専用のまま 1 回で置き換えられない場所では、ふつうのファイルと同じく外してから置き換える
        using var log = new TraceLog();
        var tar = MakeTar(log, kind);
        var (destination, target) = Prepare(log);
        File.SetAttributes(target, attribute);
        var conflict = Assert.Single(ArchiveExtractor.FindConflicts(["a.txt", "l.txt"], destination, null));
        Assert.True(conflict.IsProtected);

        ExtractResult result;
        AtomicFile.IgnoreReadOnlyRenameDisabled = withoutIgnoreReadOnly;
        try
        {
            result = Extract(tar, destination, ExtractOverwrite.Only([conflict.Target]));
        }
        finally
        {
            AtomicFile.IgnoreReadOnlyRenameDisabled = false;
        }

        if (kind == "sym" && result.Failed.Count > 0)
        {
            Assert.Equal(NoPrivilege, Assert.Single(result.Failed).Reason);
            AssertOld(target);
            AssertNoLeftovers(log);
            return;
        }

        Assert.Empty(result.NotReplaced);
        Assert.Empty(result.Failed);
        Assert.Equal("A", File.ReadAllText(target));
        Assert.Equal(kind == "sym", File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint));

        // 元の属性は付け直さない
        Assert.Equal(0, (int)(File.GetAttributes(target) & Protected));
        var readOnly = (attribute & FileAttributes.ReadOnly) != 0;
        Assert.Equal(readOnly && withoutIgnoreReadOnly, log.Names.Contains("unreadonly", StringComparison.Ordinal));
        AssertNoLeftovers(log);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("hard")]
    [InlineData("sym")]
    public void はいと答えてもアクセス権で書き込みを禁じたファイルはリンクでも置き換えない(string kind)
    {
        using var log = new TraceLog();
        var tar = MakeTar(log, kind);
        var (destination, target) = Prepare(log);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.WriteData, AccessControlType.Deny);
        var rules = new FileInfo(target).GetAccessControl();
        rules.AddAccessRule(deny);
        new FileInfo(target).SetAccessControl(rules);

        try
        {
            var conflict = Assert.Single(ArchiveExtractor.FindConflicts(["a.txt", "l.txt"], destination, null));
            var result = Extract(tar, destination, ExtractOverwrite.Only([conflict.Target]));

            Assert.Equal("l.txt", Assert.Single(result.NotReplaced).Name);
            Assert.Empty(result.Failed);
        }
        finally
        {
            rules.RemoveAccessRule(deny);
            new FileInfo(target).SetAccessControl(rules);
        }

        AssertOld(target);
        AssertNoLeftovers(log);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("hard")]
    [InlineData("sym")]
    public void 個別のアクセス権が付いたファイルはリンクで置き換えない(string kind)
    {
        // ふつうのファイルはアクセス権を引き継いで置き換える。リンクでは、見える中身が指す先のアクセス権で守られるので、引き継げない
        using var log = new TraceLog();
        var tar = MakeTar(log, kind);
        var (destination, target) = Prepare(log);
        var rules = new FileInfo(target).GetAccessControl();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        new FileInfo(target).SetAccessControl(rules);
        var wanted = Sddl(target);
        var conflict = Assert.Single(ArchiveExtractor.FindConflicts(["a.txt", "l.txt"], destination, null));

        var result = Extract(tar, destination, ExtractOverwrite.Only([conflict.Target]));

        Assert.Empty(result.Failed);
        if (kind == "file")
        {
            Assert.Empty(result.NotReplaced);
            Assert.Equal("A", File.ReadAllText(target));
        }
        else
        {
            var (name, reason) = Assert.Single(result.NotReplaced);
            Assert.Equal("l.txt", name);
            Assert.Equal(Strings.LinkAccessRulesNotCarried, reason);
            AssertOld(target);
        }

        Assert.Equal(wanted, Sddl(target));
        AssertNoLeftovers(log);
    }

    [Theory]
    [InlineData("hard")]
    [InlineData("sym")]
    public void 受け継いだアクセス権だけのファイルはリンクで置き換える(string kind)
    {
        // 個別のアクセス権が無ければ、今までどおり置き換える
        using var log = new TraceLog();
        var tar = MakeTar(log, kind);
        var (destination, target) = Prepare(log);
        var conflict = Assert.Single(ArchiveExtractor.FindConflicts(["a.txt", "l.txt"], destination, null));

        var result = Extract(tar, destination, ExtractOverwrite.Only([conflict.Target]));

        if (kind == "sym" && result.Failed.Count > 0)
        {
            Assert.Equal(NoPrivilege, Assert.Single(result.Failed).Reason);
            AssertOld(target);
            return;
        }

        Assert.Empty(result.Failed);
        Assert.Empty(result.NotReplaced);
        Assert.Equal("A", File.ReadAllText(target));
        AssertNoLeftovers(log);
    }

    private static string MakeTar(TraceLog log, string kind)
    {
        var tar = new TarSample().File("a.txt", "A");
        _ = kind switch
        {
            "file" => tar.File("l.txt", "A"),
            "hard" => tar.HardLink("l.txt", "a.txt"),
            _ => tar.Symlink("l.txt", "a.txt"),
        };
        return tar.Save(log.PathOf(kind + ".tar"));
    }

    private static (string Destination, string Target) Prepare(TraceLog log)
    {
        var destination = Directory.CreateDirectory(log.PathOf("out")).FullName;
        var target = Path.Combine(destination, "l.txt");
        File.WriteAllText(target, Old);
        return (destination, target);
    }

    private static ExtractResult Extract(string tar, string destination, ExtractOverwrite overwrite)
        => ArchiveExtractor.Extract(tar, ArchiveFormat.Tar, NameReading.Default, null, destination, overwrite, null,
            CancellationToken.None);

    /// <summary>元のファイルが、リンクにならずに元の中身で残っている。</summary>
    private static void AssertOld(string target)
    {
        Assert.False(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint), "リンクに置き換わっていない");
        File.SetAttributes(target, FileAttributes.Normal);
        Assert.Equal(Old, File.ReadAllText(target));
    }

    private static string Sddl(string path)
        => new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    private static void AssertNoLeftovers(TraceLog log)
        => Assert.Empty(Directory.EnumerateFileSystemEntries(log.Root, "~*.tmp", SearchOption.AllDirectories));
}
