using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Expzip.Localization;
using Microsoft.Win32.SafeHandles;

namespace Expzip.Archives;

/// <summary>展開する 1 個のリンク (#336、#367)。</summary>
/// <param name="Name">書庫の中の名前。</param>
/// <param name="Kind">種類。</param>
/// <param name="Target">指す先。書庫に入っているまま (区切りは <c>/</c> か <c>\</c>)。</param>
/// <param name="ToFolder">
/// フォルダーを指すか。書庫に書いてない形式 (tar・ZIP・7z) では <see langword="null"/> にし、書庫の中身から決める。
/// </param>
/// <param name="Index">書庫の中の順番 (<see cref="LinkExtractor.Extract"/> に渡す項目の番号)。同じ名前の項目の後ろのものを決める。</param>
internal sealed record LinkRequest(string Name, RarLinkKind Kind, string Target, bool? ToFolder, int Index);

/// <summary>書庫の中の 1 個の項目 (#367)。リンクの指す先を書庫の中で解くのに使う。</summary>
/// <param name="Name">書庫の中の名前。</param>
/// <param name="IsFolder">フォルダーの項目か。</param>
internal readonly record struct LinkScopeEntry(string Name, bool IsFolder);

/// <summary>
/// 書庫に入っているリンクを、リンクのまま展開する (#336、#367)。
/// </summary>
/// <remarks>
/// <para>
/// リンクも書庫の中身の 1 つなので、ファイルと同じく元の形に戻す (#336 で決めた)。コピーで代わりにはしない。
/// ただし、書庫を作った人は、リンクに展開先の外を指させられる。そのリンクの下に後ろの項目を置かれると、
/// その項目を展開先の外に書いてしまう (7-Zip の CVE-2025-11001、CVE-2025-55188 と同じ攻撃)。そこで次を守る。
/// </para>
/// <list type="bullet">
/// <item><description>リンクは、全部のファイルを書き出したあとに展開する。後ろの項目がリンクを通って書かれることが無い。</description></item>
/// <item><description>
/// シンボリックリンクとジャンクションは、書庫の中を指す相対パスのものだけを展開する。指す先は、ディスクを見ずに文字の上で解く。
/// 絶対パス、ドライブ名、ネットワークのパス、<c>\\?\</c>、<c>\??\</c>、<c>:</c> を含むもの、書庫の外に出るもの、
/// 書庫に無い名前を指すものは展開しない。名前は、ファイルの書き出し先と同じ手順で整えてから解く (#367)。
/// </description></item>
/// <item><description>リンクを置く場所までの途中のフォルダーに、リンク (リパースポイント) があれば展開しない。</description></item>
/// <item><description>
/// ハードリンクとファイルのコピーの指す先は、今回この書庫から展開したファイルだけ。展開先に前からあったファイルは指させない。
/// </description></item>
/// <item><description>
/// フォルダーを指すリンクの指す先は、今回の展開で作ったフォルダーか、この展開で置いたリンクだけ (#392)。
/// 展開先に前からあるフォルダー、選んでいないフォルダー、途中に前からあるリンクを通るフォルダーは指させない。
/// 指す先がまだ無いリンクは後回しにし、ほかのリンクを置いてからもう一度確かめる。
/// </description></item>
/// <item><description>同じ名前の項目が書庫に 2 つ以上あれば、書庫でいちばん後ろのものだけを展開する (#367)。</description></item>
/// <item><description>同じ名前のものがあれば、ファイルを指すリンクは上書きの確認の結果に従う。フォルダーを指すリンクは展開しない (#372)。</description></item>
/// <item><description>
/// 既にあるファイルを置き換えるときは、ふつうのファイルと同じく、読み取り専用・隠し・システム・書き込みの禁止を確かめる。
/// 個別のアクセス権が付いたファイルは置き換えない (#508)。
/// </description></item>
/// <item><description>一時的な名前で作ってから、1 回の名前の変更で置く (#320)。MotW は付けない (付けると指す先に書かれる)。</description></item>
/// </list>
/// </remarks>
internal static class LinkExtractor
{
    /// <summary>リンクを指すリンクをたどる回数の上限。Windows がたどる回数と同じくらい。</summary>
    private const int MaxChain = 40;

    /// <summary>リンクをまとめて展開する。ファイルを全部書き出したあとに呼ぶ。</summary>
    /// <param name="links">展開するリンク。書庫の順。</param>
    /// <param name="entries">書庫の中のすべての項目 (フォルダーを含む)。書庫の順。指す先が書庫の中か、ファイルかフォルダーかを決める。</param>
    /// <param name="state">展開の途中経過。結果をここに記録する。</param>
    /// <param name="zone">ファイルのコピーに付ける MotW。</param>
    /// <param name="cancellationToken">中断用。</param>
    public static void Extract(
        IReadOnlyList<LinkRequest> links, IReadOnlyList<LinkScopeEntry> entries, ExtractState state, string? zone,
        CancellationToken cancellationToken)
    {
        var index = new ArchiveIndex(entries, links, state.Links?.Roots);

        // 同じ名前の項目が後ろにあれば、そちらが残る (ファイルなら、リンクは置かない)
        var pending = links
            .Where(link => !(ArchiveLinks.Canonical(link.Name) is { } own && index.IsSuperseded(own, link.Index)))
            .ToList();

        // 指す先のフォルダーがまだ無いリンクは後回しにする (#392)。指す先が、書庫で後ろにあるリンクや、
        // リンクを置くときに初めてできるフォルダーのことがある。後回しの数が 1 回りで減らなくなったら止める。
        // 2 回り目からは、待っている指す先がまだ無いリンクを確かめ直さない (深い場所のリンクが多い書庫で、回るたびに重くならないように)
        var waiting = new Dictionary<LinkRequest, string>();
        for (var round = 0; round < MaxChain && pending.Count > 0; round++)
        {
            var later = new List<LinkRequest>();
            foreach (var link in pending)
            {
                if (state.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    state.Cancel();
                    return;
                }

                if (waiting.TryGetValue(link, out var awaited) && !Directory.Exists(awaited) && !File.Exists(awaited))
                {
                    later.Add(link);
                    continue;
                }

                if (Run(link, final: false) is { } waitFor)
                {
                    waiting[link] = waitFor;
                    later.Add(link);
                }

                if (state.Cancelled)
                {
                    return;
                }
            }

            if (later.Count == pending.Count)
            {
                break;
            }

            pending = later;
        }

        foreach (var link in pending)
        {
            if (state.Cancelled || cancellationToken.IsCancellationRequested)
            {
                state.Cancel();
                return;
            }

            Run(link, final: true);
            if (state.Cancelled)
            {
                return;
            }
        }

        // 1 個を展開する。指す先のフォルダーがまだ無くて後回しにしたときは、待っている指す先のパス
        string? Run(LinkRequest link, bool final)
        {
            try
            {
                var reason = ExtractOne(link, index, state, zone, final, out var waitFor, cancellationToken);
                if (ReferenceEquals(reason, NotYet))
                {
                    return waitFor;
                }

                if (reason is not null)
                {
                    state.FailLink(link.Name, reason);
                }
            }
            catch (OperationCanceledException)
            {
                state.Cancel();
            }
            catch (Exception ex) when (ExtractOverwrite.IsNotReplaced(ex, ArchiveExtractor.TargetFor(state.Root, link.Name, state.BasePath) ?? string.Empty))
            {
                state.NotReplaceLink(link.Name, Strings.Reason(ex));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or PathTooLongException)
            {
                state.FailLink(link.Name, Strings.Reason(ex));
            }

            return null;
        }
    }

    /// <summary>指す先のフォルダーがまだ無いので、後回しにする印 (#392)。</summary>
    private static readonly string NotYet = new('-', 1);

    /// <summary>1 個を展開する。展開しなかったときは理由を返す。後回しにするときは <see cref="NotYet"/>。</summary>
    /// <param name="final">最後の回りか。指す先のフォルダーがまだ無ければ、後回しにせずに展開しない。</param>
    /// <param name="waitFor">後回しにしたとき、待っている指す先のパス。</param>
    private static string? ExtractOne(
        LinkRequest link, ArchiveIndex index, ExtractState state, string? zone, bool final, out string? waitFor,
        CancellationToken cancellationToken)
    {
        waitFor = null;
        var path = ArchiveExtractor.TargetFor(state.Root, link.Name, state.BasePath);
        var linkInArchive = ArchiveLinks.Canonical(link.Name);
        if (path is null || linkInArchive is null)
        {
            state.Reject(link.Name);
            return null;
        }

        var options = state.Links;

        // ドラッグでは、ジャンクションは正しい場所を指したまま届かない (#367 で決めた)
        if (link.Kind == RarLinkKind.Junction && options?.JunctionsNotAllowed == true)
        {
            return Strings.LinkJunctionNotDragged;
        }

        if (link.Kind is RarLinkKind.HardLink or RarLinkKind.FileCopy)
        {
            // ZIP にはハードリンクを入れる決まりが無い。中身を写したファイルにはしない (#367 で決めた)
            if (options?.Collect == true)
            {
                return Strings.LinkHardLinkNotInZip;
            }

            if (HasLinkOnTheWay(Path.GetDirectoryName(path)!, state.Root))
            {
                return Strings.LinkThroughLink;
            }

            return ExtractCopyOrHardLink(link, linkInArchive, path, index, state, zone, cancellationToken);
        }

        // シンボリックリンクとジャンクション: 書庫の中を指す相対パスだけ。一部を選んで展開したときは、選んだ範囲の中を指すものだけ。
        // 範囲の外を指すと、選んだフォルダーを取り除いて置いたときに、展開先の外を指すことになる
        if (Resolve(linkInArchive, link.Target) is not { } resolved || index.Spelling(resolved) is not { } spelling
            || !InsideBase(spelling, state.BasePath))
        {
            return Strings.LinkPointsOutside;
        }

        // ドラッグと、選んだ項目から作るとき: 落とした先や新しい書庫では、取り出す項目どうしの位置が変わる。
        // 同じ項目の中を指すものだけにする
        if (index.Roots is { } roots && !SameRoot(linkInArchive, spelling, roots, index.RootsShareFolder))
        {
            return Strings.LinkPointsOutsideItems;
        }

        bool toFolder;
        if (link.Kind == RarLinkKind.Junction)
        {
            toFolder = true;
        }
        else if (link.ToFolder is { } given)
        {
            toFolder = given;
        }
        else if (index.PointsToFolder(spelling, linkInArchive) is { } decided
                 && !(EndsWithSeparator(link.Target) && !decided))
        {
            toFolder = decided;
        }
        else
        {
            return Strings.LinkKindUnknown;
        }

        var relative = RelativeTarget(linkInArchive, spelling);

        if (options?.Collect == true)
        {
            // 新しい書庫では、リンクの中を通る名前とリンクが重なる。書き込む側で外されると、黙って欠けた書庫になる
            if (index.HasItemsUnder(linkInArchive))
            {
                return Strings.LinkOverlapsFolder;
            }

            // tar は順に読むので、同じ名前の前のファイルを作業用のフォルダーに書いてしまっている。後ろのリンクが残るので消す。
            // 作業用のフォルダーは毎回新しく作るもので、今回書いたファイルしか無い
            if (File.Exists(path) && state.Overwrite.WasCreated(path))
            {
                File.Delete(path);
            }

            state.Collect(new CollectedLink(linkInArchive, relative.Replace('\\', '/'), toFolder));
            return null;
        }

        // リンクを置く場所までの途中にリンクがあれば、それを通って外に置かれることがある
        if (HasLinkOnTheWay(Path.GetDirectoryName(path)!, state.Root))
        {
            return Strings.LinkThroughLink;
        }

        // ファイルを指すリンクは、展開先にある指す先が、今回この書庫から展開したものか、この展開で置いたリンクのときだけ作る。
        // 上書きに「いいえ」と答えて残った本人のファイルを、書庫の中身のリンクが指さないようにする (#367)。
        // 指す先がまだ無いとき (リンクだけを選んだときなど) は作る
        if (!toFolder && ArchiveExtractor.TargetFor(state.Root, spelling, state.BasePath) is { } pointed
            && (File.Exists(pointed) || Directory.Exists(pointed))
            && !state.Overwrite.WasCreated(pointed) && !state.IsCreatedLink(pointed))
        {
            return Strings.LinkTargetNotExtracted;
        }

        // フォルダーを指すリンクは 1 回では置き換えられない (#372)。同じ書庫をもう一度展開したときは、
        // 指す先を確かめる前に「上書きできなかった」と知らせる (前に展開したフォルダーは、今回から見ると前からあるもの)
        if (toFolder && (Directory.Exists(path) || File.Exists(path)))
        {
            state.NotReplaceLink(link.Name, Strings.LinkNameTaken);
            return null;
        }

        // フォルダーを指すリンクは、指す先が今回の展開で作ったフォルダーか、この展開で置いたリンクのときだけ作る (#392)。
        // 展開先に前からある本人のフォルダーや、選んでいないフォルダーを、書庫の中身のリンクが指さないようにする
        if (toFolder && FolderTargetProblem(spelling, state, final, out waitFor) is { } problem)
        {
            return problem;
        }

        var decision = state.Overwrite.Decide(path);

        if (Directory.Exists(path) || File.Exists(path))
        {
            // フォルダーを指すリンクは 1 回では置き換えられない。ファイルを指すリンクは上書きの確認に従う (#372)
            if (toFolder || decision.Action is ExtractAction.Blocked)
            {
                state.NotReplaceLink(link.Name, Strings.LinkNameTaken);
                return null;
            }

            if (decision.Action is ExtractAction.Skip)
            {
                state.Skip(link.Name, ItemKind.Link);
                return null;
            }
        }

        if (ReplaceProblem(path, decision, state) is { } refused)
        {
            state.NotReplaceLink(link.Name, refused);
            return null;
        }

        // 一時的な名前で作ってから名前を変えるので、作る時点では装置の名前に当たらない。先に確かめる (#517)
        ReservedNameException.ThrowIfAnyReserved(path);
        state.Overwrite.CreateFolder(Path.GetDirectoryName(path)!);
        var temporary = AtomicFile.TemporaryPathFor(path);

        if (link.Kind == RarLinkKind.Junction)
        {
            // ジャンクションは絶対パスしか持てない。展開先の中の、指す先のフォルダーを指す
            var absolute = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, relative));
            CreateJunction(temporary, absolute);
        }
        else
        {
            CreateSymbolicLink(temporary, relative, toFolder);
        }

        try
        {
            PlaceLink(temporary, path, decision, state);
        }
        catch
        {
            RemoveLink(temporary, toFolder);
            throw;
        }

        state.LinkCreated(link.Name);
        return null;
    }

    /// <summary>
    /// フォルダーを指すリンクの指す先を確かめる (#392)。作ってよければ <see langword="null"/>、まだ無くて後回しにするなら <see cref="NotYet"/>。
    /// </summary>
    private static string? FolderTargetProblem(string spelling, ExtractState state, bool final, out string? waitFor)
    {
        waitFor = null;
        if (ArchiveExtractor.TargetFor(state.Root, spelling, state.BasePath) is not { } pointed)
        {
            return Strings.LinkFolderNotExtracted;
        }

        // 指す先までの途中に前からあるリンクがあると、その向きが変わったときに本人のフォルダーを指すことになる
        if (HasLinkOnTheWay(Path.GetDirectoryName(pointed)!, state.Root))
        {
            return Strings.LinkTargetThroughLink;
        }

        if (!Directory.Exists(pointed) && !File.Exists(pointed))
        {
            waitFor = pointed;
            return final ? Strings.LinkFolderNotExtracted : NotYet;
        }

        if (state.Overwrite.WasCreated(pointed) || state.IsCreatedLink(pointed))
        {
            return null;
        }

        return ExtractOverwrite.CanIdentify(pointed) ? Strings.LinkFolderNotExtracted : Strings.LinkFolderUnverifiable;
    }

    /// <summary>ハードリンクとファイルのコピー。指す先は、今回この書庫から展開したファイル。</summary>
    private static string? ExtractCopyOrHardLink(
        LinkRequest link, string linkInArchive, string path, ArchiveIndex index, ExtractState state, string? zone,
        CancellationToken cancellationToken)
    {
        // 指す先は書庫の中の名前。一部を選んで展開したときは、選んだ範囲の中のものだけ。
        // ドラッグのときは、同じ取り出す項目の中のものだけ
        var target = ArchiveLinks.Canonical(link.Target);
        if (target is not null && index.Roots is { } roots && !SameRoot(linkInArchive, target, roots, index.RootsShareFolder))
        {
            return Strings.LinkPointsOutsideItems;
        }

        var source = target is not null && InsideBase(target, state.BasePath)
            ? ArchiveExtractor.TargetFor(state.Root, target, state.BasePath)
            : null;
        if (source is null || !File.Exists(source) || !state.Overwrite.WasCreated(source))
        {
            return Strings.LinkTargetNotExtracted;
        }

        var decision = state.Overwrite.Decide(path);
        switch (decision.Action)
        {
            case ExtractAction.Blocked:
                state.NotReplaceLink(link.Name, Strings.ExtractBlocked(decision.Block!.Value));
                return null;
            case ExtractAction.Skip:
                state.Skip(link.Name, ItemKind.Link);
                return null;
        }

        // ファイルのコピーは、ふつうのファイルと同じく AtomicFile が確かめる
        if (link.Kind == RarLinkKind.HardLink && ReplaceProblem(path, decision, state) is { } refused)
        {
            state.NotReplaceLink(link.Name, refused);
            return null;
        }

        // リンクの名前も、NUL などの装置を指す名前なら置かない (#517)。フォルダーは CreateFolder が確かめる
        ReservedNameException.ThrowIfAnyReserved(path);
        state.Overwrite.CreateFolder(Path.GetDirectoryName(path)!);

        if (link.Kind == RarLinkKind.HardLink)
        {
            var temporary = AtomicFile.TemporaryPathFor(path);
            CreateHardLink(temporary, source);

            try
            {
                PlaceLink(temporary, path, decision, state);
            }
            catch
            {
                ZipArchiveWriter.TryDelete(temporary);
                throw;
            }

            state.LinkCreated(link.Name);
            return null;
        }

        // ファイルのコピー: 中身を写したふつうのファイル (UnRAR と同じ)。ほかのファイルと同じく MotW を付けて置き換える
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var file = AtomicFile.CreateForExtraction(
                   path, decision.Action != ExtractAction.Write, zone,
                   decision.Action == ExtractAction.ReplaceApproved ? state.Overwrite.IsApproved : null))
        {
            CancellableCopy.Copy(input, file.Stream, cancellationToken);
            if (!file.Commit(File.GetLastWriteTime(source)))
            {
                state.Skip(link.Name, ItemKind.Link);
                return null;
            }
        }

        state.Overwrite.Created(path);
        state.CountExtracted();
        return null;
    }

    /// <summary>
    /// 指す先を、書庫の中の名前として解く。書庫の外に出るもの、解けない形のものは <see langword="null"/>。
    /// </summary>
    /// <param name="link">リンクの書庫の中の名前 (<see cref="ArchiveLinks.Canonical"/> で整えたもの)。</param>
    /// <param name="target">書庫に入っている指す先。</param>
    internal static string? Resolve(string link, string target)
    {
        if (target.Length == 0 || target.Length > ArchiveLinks.MaxTarget || target.Any(char.IsControl))
        {
            return null;
        }

        var text = target.Replace('\\', '/');

        // 絶対パス、ドライブ名、ネットワーク、\\?\ と \??\、代替データストリーム
        if (text.StartsWith('/') || text.Contains(':') || text.StartsWith("??/", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = new List<string>();
        var folder = Parent(link);
        if (folder.Length > 0)
        {
            parts.AddRange(folder.Split('/'));
        }

        foreach (var part in text.Split('/'))
        {
            switch (part)
            {
                case "" or ".":
                    continue;
                case "..":
                    if (parts.Count == 0)
                    {
                        return null;
                    }

                    parts.RemoveAt(parts.Count - 1);
                    break;
                default:
                    // 末尾の点や空白、予約名など、Windows で別の名前になるものは扱わない
                    if (part.EndsWith('.') || part.EndsWith(' ') || ReservedNameException.IsReserved(@"C:\" + part))
                    {
                        return null;
                    }

                    parts.Add(part);
                    break;
            }
        }

        return parts.Count == 0 ? null : string.Join('/', parts);
    }

    private static bool EndsWithSeparator(string target) => target.EndsWith('/') || target.EndsWith('\\');

    /// <summary>書庫の中の名前が、選んだ範囲 (<paramref name="basePath"/>) の中か。範囲が無ければ常に中。</summary>
    private static bool InsideBase(string name, string? basePath)
    {
        if (string.IsNullOrEmpty(basePath))
        {
            return true;
        }

        var top = ArchiveLinks.Canonical(basePath) ?? basePath;
        return name.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>リンクと指す先が、取り出す項目 (<paramref name="roots"/>、整えた名前) の同じものの中にあるか (#367)。</summary>
    /// <param name="shareFolder">
    /// 取り出す項目がすべて同じフォルダーの中にあるか。そのときは、取り出す項目のどれかの中を指せばよい。
    /// 落とした先や新しい書庫でも、項目どうしは書庫の中と同じく隣どうしに並ぶので、相対パスはそのまま正しい (#367 で決めた)。
    /// </param>
    private static bool SameRoot(string link, string target, IReadOnlyList<string> roots, bool shareFolder)
    {
        if (shareFolder)
        {
            return roots.Any(top => Within(link, top)) && roots.Any(top => Within(target, top));
        }

        foreach (var top in roots)
        {
            if (Within(link, top))
            {
                return Within(target, top);
            }
        }

        return false;

        static bool Within(string name, string top)
            => name.Equals(top, StringComparison.OrdinalIgnoreCase)
               || name.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 書庫の中の名前の一覧。名前は整え、濁点を合わせた書き方 (FormC) にし、大文字と小文字を区別せずに引く (Windows で同じ場所になるため)。
    /// </summary>
    private sealed class ArchiveIndex
    {
        private readonly Dictionary<string, string> _spelling = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _last = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, LinkRequest> _links = new(StringComparer.OrdinalIgnoreCase);

        public ArchiveIndex(IReadOnlyList<LinkScopeEntry> entries, IReadOnlyList<LinkRequest> links, IReadOnlyList<string>? roots)
        {
            // 取り出す項目の名前は 1 回だけ整える。リンクごとに整え直すと、リンクが多い書庫で時間が 2 乗で増える
            Roots = roots?.Select(ArchiveLinks.Canonical).OfType<string>().ToList();
            RootsShareFolder = Roots is { Count: > 0 }
                               && Roots.Select(Parent).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

            var linkIndexes = links.Select(static l => l.Index).ToHashSet();
            for (var i = 0; i < entries.Count; i++)
            {
                if (ArchiveLinks.Canonical(entries[i].Name) is not { } canonical)
                {
                    continue;
                }

                // 置くときの相対パスは、ディスクに書いた名前と同じ書き方で作る (濁点を分けた名前のままにする)
                var key = Fold(canonical);
                _spelling.TryAdd(key, canonical);

                if (entries[i].IsFolder)
                {
                    // 同じ名前のリンクより後ろにあっても、リンクを外さない。中身の無いフォルダーより、リンクを展開する (#397)
                    _folders.Add(key);
                }
                else
                {
                    _last[key] = i;
                    if (!linkIndexes.Contains(i))
                    {
                        _files.Add(key);
                    }
                }

                for (var parent = Parent(canonical); parent.Length > 0; parent = Parent(parent))
                {
                    _spelling.TryAdd(Fold(parent), parent);
                    if (!_folders.Add(Fold(parent)))
                    {
                        break;
                    }
                }
            }

            foreach (var link in links)
            {
                if (ArchiveLinks.Canonical(link.Name) is { } canonical)
                {
                    // 同じ名前のリンクが 2 つあれば、後ろのもの
                    _links[Fold(canonical)] = link;
                }
            }
        }

        private static string Fold(string name) => name.Normalize(NormalizationForm.FormC);

        /// <summary>書庫にある名前なら、その書き方。無ければ <see langword="null"/>。</summary>
        public string? Spelling(string name) => _spelling.TryGetValue(Fold(name), out var spelling) ? spelling : null;

        /// <summary>同じ名前の項目が、<paramref name="index"/> より後ろにあるか。</summary>
        public bool IsSuperseded(string name, int index)
            => index >= 0 && _last.TryGetValue(Fold(name), out var last) && last > index;

        /// <summary>取り出す項目の整えた名前 (<see cref="LinkOptions.Roots"/>)。指定が無ければ <see langword="null"/>。</summary>
        public IReadOnlyList<string>? Roots { get; }

        /// <summary>取り出す項目がすべて同じフォルダーの中にあるか (ふつうの一覧から選んだとき)。検索の結果では違うことがある。</summary>
        public bool RootsShareFolder { get; }

        /// <summary>この名前の下 (<c>名前/…</c>) に項目があるか、同じ名前のフォルダーの項目があるか。</summary>
        /// <remarks>ほかの項目の親になる名前は、作るときにフォルダーとして覚えてあるので、引くだけで済む。</remarks>
        public bool HasItemsUnder(string name) => _folders.Contains(Fold(name));

        /// <summary>
        /// 書庫の中の名前がフォルダーかを決める。リンクならたどる。ファイルとしてもフォルダーとしてもあるもの、
        /// たどり切れないもの (輪になったもの、長すぎる鎖) は <see langword="null"/>。
        /// </summary>
        public bool? PointsToFolder(string name, string from)
        {
            var current = name;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Fold(from) };
            for (var depth = 0; depth < MaxChain; depth++)
            {
                if (_links.TryGetValue(Fold(current), out var link))
                {
                    if (!seen.Add(Fold(current)))
                    {
                        return null;
                    }

                    if (link.Kind == RarLinkKind.Junction)
                    {
                        return true;
                    }

                    if (link.ToFolder is { } given)
                    {
                        return given;
                    }

                    if (link.Kind is RarLinkKind.HardLink or RarLinkKind.FileCopy)
                    {
                        return false;
                    }

                    if (Resolve(current, link.Target) is not { } next || Spelling(next) is not { } spelling)
                    {
                        return null;
                    }

                    current = spelling;
                    continue;
                }

                var folder = _folders.Contains(Fold(current));
                var file = _files.Contains(Fold(current));
                return folder == file ? null : folder;
            }

            return null;
        }
    }

    /// <summary>ハードリンクを作る。作れない理由は Windows の答えで分ける。</summary>
    /// <exception cref="IOException">作れない場合。ドライブが対応していなければ、その理由の文。</exception>
    private static void CreateHardLink(string link, string existing)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (!UndoHistory.HardLink.TryCreate(link, existing))
            {
                throw new IOException(Strings.HardLinkNotSupported);
            }

            return;
        }

        if (CreateHardLinkW(AtomicFile.LongPathIfNeeded(link), AtomicFile.LongPathIfNeeded(existing), IntPtr.Zero))
        {
            return;
        }

        var error = Marshal.GetLastPInvokeError();

        // 関数が無い、対応していない、引数が正しくない (FAT32、exFAT、ネットワークのドライブなど)
        throw error is 1 or 50 or 87
            ? new HardLinkNotSupportedException()
            : new IOException(new System.ComponentModel.Win32Exception(error).Message, unchecked((int)0x80070000 | error));
    }

    /// <summary>リンクのあるフォルダーから、指す先への相対パス。区切りは、Windows では <c>\</c>、ほかの OS では <c>/</c>。</summary>
    private static string RelativeTarget(string link, string resolved)
    {
        if (!OperatingSystem.IsWindows())
        {
            return UnixRelativeTarget(link, resolved);
        }

        var from = Parent(link);
        var relative = Path.GetRelativePath(from.Length == 0 ? "." : from.Replace('/', '\\'), resolved.Replace('/', '\\'));
        return relative;
    }

    /// <summary>
    /// Windows でないときの相対パス (#443)。<c>\</c> は区切りでないので、Windows と同じく <c>\</c> に換えて計算すると、
    /// 2 段以上の階層が 1 つの名前になり、<c>..</c> の数がずれる。書庫の中の名前 (<c>/</c> 区切り) のまま段ごとに比べる。
    /// </summary>
    /// <remarks>
    /// どちらも <see cref="ArchiveLinks.Canonical"/> で整えた名前なので、<c>.</c> や <c>..</c>、空の段は無い。
    /// 大文字と小文字は区別する。区別するドライブでは、書いたとおりの名前のフォルダーしか無い。
    /// </remarks>
    internal static string UnixRelativeTarget(string link, string resolved)
    {
        var from = Parent(link) is { Length: > 0 } parent ? parent.Split('/') : [];
        var to = resolved.Split('/');
        var same = 0;
        while (same < from.Length && same < to.Length && from[same] == to[same])
        {
            same++;
        }

        var parts = Enumerable.Repeat("..", from.Length - same).Concat(to.Skip(same)).ToList();
        return parts.Count == 0 ? "." : string.Join('/', parts);
    }

    /// <summary>途中のフォルダー (展開先より下) にリンクがあるか。</summary>
    private static bool HasLinkOnTheWay(string folder, string root)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
             current.Length > top.Length;
             current = Path.GetDirectoryName(current)!)
        {
            if (DiskLinks.Describe(current) is { } item && (item.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    // ---------------------------------------------------------------- 作る、置く

    /// <summary>シンボリックリンクを作る。開発者モードなら管理者でなくても作れる指定を付ける。</summary>
    /// <exception cref="LinkPrivilegeException">この PC でシンボリックリンクを作る権限が無い場合。</exception>
    private static void CreateSymbolicLink(string path, string target, bool toFolder)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(path, target.Replace('\\', '/'));
            return;
        }

        const uint Directory = 0x1;
        const uint AllowUnprivileged = 0x2;
        if (!CreateSymbolicLinkW(AtomicFile.LongPathIfNeeded(path), target, (toFolder ? Directory : 0) | AllowUnprivileged))
        {
            var error = Marshal.GetLastPInvokeError();
            throw error == ErrorPrivilegeNotHeld
                ? new LinkPrivilegeException()
                : new IOException(new System.ComponentModel.Win32Exception(error).Message, unchecked((int)0x80070000 | error));
        }
    }

    /// <summary>ジャンクションを作る (フォルダーを作り、リパースのデータを書く)。管理者でなくても作れる。</summary>
    private static void CreateJunction(string path, string absoluteTarget)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, absoluteTarget);
            return;
        }

        Directory.CreateDirectory(path);
        try
        {
            using var handle = CreateFileW(
                AtomicFile.LongPathIfNeeded(path), GenericWrite, 0, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
            }

            // REPARSE_DATA_BUFFER (IO_REPARSE_TAG_MOUNT_POINT)。置き換え名は \??\ 付き、表示名はふつうのパス
            var substitute = Encoding.Unicode.GetBytes(@"\??\" + absoluteTarget);
            var print = Encoding.Unicode.GetBytes(absoluteTarget);
            var pathBuffer = substitute.Length + 2 + print.Length + 2;
            var data = new byte[8 + 8 + pathBuffer];
            BitConverter.TryWriteBytes(data.AsSpan(0), DiskLinks.MountPointTag);
            BitConverter.TryWriteBytes(data.AsSpan(4), (ushort)(8 + pathBuffer));
            BitConverter.TryWriteBytes(data.AsSpan(8), (ushort)0);
            BitConverter.TryWriteBytes(data.AsSpan(10), (ushort)substitute.Length);
            BitConverter.TryWriteBytes(data.AsSpan(12), (ushort)(substitute.Length + 2));
            BitConverter.TryWriteBytes(data.AsSpan(14), (ushort)print.Length);
            substitute.CopyTo(data, 16);
            print.CopyTo(data, 16 + substitute.Length + 2);

            if (!DeviceIoControl(handle, FsctlSetReparsePoint, data, data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
            }
        }
        catch
        {
            Directory.Delete(path);
            throw;
        }
    }

    /// <summary>
    /// 既にあるファイルをリンクで置き換えてよいかを、ふつうのファイルの書き出し (<see cref="AtomicFile"/>) と同じ判定で確かめる (#508)。
    /// 置き換えないときは理由を返す。読み取り専用・隠し・システム、書き込みの禁止では例外を投げ、呼び出し側が「上書きできなかった」に入れる。
    /// </summary>
    /// <remarks>
    /// 個別のアクセス権が付いたファイルは置き換えない。ふつうのファイルはアクセス権を写して置き換え、写せなければ置き換えない。
    /// リンクを通して見える中身は指す先のアクセス権で守られるので、リンクには写しても守れない。
    /// </remarks>
    private static string? ReplaceProblem(string path, ExtractDecision decision, ExtractState state)
    {
        if (decision.Action is not (ExtractAction.Replace or ExtractAction.ReplaceApproved) || !File.Exists(path))
        {
            return null;
        }

        AtomicFile.RefuseUnreplaceable(path, IsApproved(path, decision, state));
        return AtomicFile.HasOwnAccessRules(path) ? Strings.LinkAccessRulesNotCarried : null;
    }

    /// <summary>置き換える先が、確認に挙げて「はい」と答えたファイルか。差し替えられていないかを、呼ぶたびに番号で読み直す (#372)。</summary>
    private static bool IsApproved(string path, ExtractDecision decision, ExtractState state)
        => decision.Action == ExtractAction.ReplaceApproved && state.Overwrite.IsApproved(path);

    /// <summary>
    /// 作ったリンクを本来の名前に置く (#508)。置き換えるときは、名前を変える直前に読み取り専用・隠し・システムを確かめ直し、
    /// 「はい」と答えた読み取り専用のファイルは、ふつうのファイルと同じ道で置き換える。
    /// </summary>
    private static void PlaceLink(string temporary, string path, ExtractDecision decision, ExtractState state)
    {
        var replace = decision.Action is ExtractAction.Replace or ExtractAction.ReplaceApproved;
        if (replace && AtomicFile.CheckBeforeRename(path, IsApproved(path, decision, state), overwrite: true))
        {
            AtomicFile.MoveLinkOverReadOnly(temporary, path);
            return;
        }

        MoveLink(temporary, path, replace);
    }

    /// <summary>作ったリンクを本来の名前に置く。リンクそのものを動かし、指す先はたどらない。</summary>
    private static void MoveLink(string temporary, string path, bool replace)
    {
        if (!OperatingSystem.IsWindows())
        {
            MoveLinkUnix(Path.GetFullPath(temporary), Path.GetFullPath(path), replace);
            return;
        }

        const uint ReplaceExisting = 0x1;
        if (!MoveFileExW(AtomicFile.LongPathIfNeeded(temporary), AtomicFile.LongPathIfNeeded(path), replace ? ReplaceExisting : 0))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException(new System.ComponentModel.Win32Exception(error).Message, unchecked((int)0x80070000 | error));
        }
    }

    /// <summary>
    /// Windows でないときに、作ったリンクを本来の名前に置く (#443)。.NET の <see cref="File.Move(string, string, bool)"/> は
    /// 指す先を調べ、フォルダーを指すリンクで失敗する。名前の変更を直接呼び、リンクそのものを動かす。別のドライブへのコピーにも落とさない。
    /// </summary>
    /// <remarks>
    /// 置き換えないときは、既にあれば失敗する名前の変更 (macOS の <c>renamex_np</c> の <c>RENAME_EXCL</c>、Linux の <c>renameat2</c> の
    /// <c>RENAME_NOREPLACE</c>) を使う。それが使えない OS やドライブでだけ、何も無いことを確かめてから名前を変える。
    /// その一瞬の間に置かれたものは置き換わる (<see cref="AtomicFile"/> のハードリンクの無いドライブの道と同じ)。
    /// </remarks>
    private static void MoveLinkUnix(string from, string to, bool replace)
    {
        var macOS = OperatingSystem.IsMacOS();
        if (!replace)
        {
            var errno = TryRenameNoReplaceUnix(from, to);
            if (errno == 0)
            {
                return;
            }

            if (errno is { } error && !IsUnsupportedRename(error, macOS))
            {
                throw UnixMoveError(error, macOS);
            }

            // 壊れたリンクやフォルダーも「ある」とみなす。リンクはたどらない
            if (AtomicFile.Occupied(to))
            {
                throw new IOException("The file already exists.", AlreadyExists);
            }
        }

        if (RenameUnix(from, to) != 0)
        {
            throw UnixMoveError(Marshal.GetLastPInvokeError(), macOS);
        }
    }

    /// <summary>既にあれば失敗する名前の変更。できたら 0、失敗したらエラーの番号、関数が無ければ <see langword="null"/>。</summary>
    private static int? TryRenameNoReplaceUnix(string from, string to)
    {
        const uint RenameExclusive = 0x4;
        const uint RenameNoReplace = 0x1;
        const int CurrentDirectory = -100;
        try
        {
            var result = OperatingSystem.IsMacOS()
                ? RenameExclusiveMac(from, to, RenameExclusive)
                : RenameAt2(CurrentDirectory, from, CurrentDirectory, to, RenameNoReplace);
            return result == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>名前の変更の指定が、OS かドライブで使えないことを示すエラーか (#443)。既にある、権利が無いなどでは偽。</summary>
    internal static bool IsUnsupportedRename(int errno, bool macOS)
        => macOS
            ? errno is 45 or 22 or 78 // ENOTSUP、EINVAL、ENOSYS
            : errno is 38 or 22 or 95; // ENOSYS、EINVAL、EOPNOTSUPP

    /// <summary>
    /// 名前の変更のエラーを、.NET のファイルの関数と同じ種類の例外にする (#443)。<c>Strings.Reason</c> が日本語の理由を出せるように、
    /// よくあるものには番号を付ける。文にはパスを入れず、<see cref="FileNotFoundException"/> にも一時的な名前を渡さない。
    /// </summary>
    internal static Exception UnixMoveError(int errno, bool macOS)
    {
        var message = Marshal.GetPInvokeErrorMessage(errno);
        var nameTooLong = macOS ? 63 : 36;
        var notEmpty = macOS ? 66 : 39;
        return errno switch
        {
            1 or 13 => new UnauthorizedAccessException(message),
            2 => new FileNotFoundException(message),
            // 既にある。名前がフォルダーで置き換えられないものも同じに扱う (EISDIR、ENOTEMPTY)
            17 or 21 => new IOException(message, AlreadyExists),
            _ when errno == notEmpty => new IOException(message, AlreadyExists),
            28 => new IOException(message, unchecked((int)0x80070070)),
            _ when errno == nameTooLong => new PathTooLongException(message),
            _ => new IOException(message),
        };
    }

    private const int AlreadyExists = unchecked((int)0x800700B7);

    /// <summary>置けなかったリンクを消す。リンクそのものだけを消し、指す先には触れない。</summary>
    private static void RemoveLink(string path, bool toFolder)
    {
        try
        {
            // Windows でないときは、フォルダーを指すリンクもふつうのファイルと同じく unlink で消える。フォルダーとして消すと失敗する (#443)
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(path);
            }
            else if (toFolder || Directory.Exists(path))
            {
                Directory.Delete(path);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const int ErrorPrivilegeNotHeld = 1314;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FsctlSetReparsePoint = 0x000900A4;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CreateSymbolicLinkW(string link, string target, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string from, string to, uint flags);

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int RenameUnix(string from, string to);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameExclusiveMac(string from, string to, uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int fromDirectory, string from, int toDirectory, string to, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);
}

/// <summary>展開先のドライブがハードリンクに対応していない (#336)。FAT32、exFAT、ネットワークのドライブなど。</summary>
internal sealed class HardLinkNotSupportedException() : IOException("The destination drive does not support hard links.");

/// <summary>この PC でシンボリックリンクを作る権限が無い (#336)。管理者か開発者モードでないと作れない。</summary>
internal sealed class LinkPrivilegeException() : IOException("A required privilege is not held to create a symbolic link.");
