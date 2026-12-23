namespace Expzip.Archives;

/// <summary>読み込んだ書庫の内容。</summary>
internal sealed class ArchiveContents
{
    /// <summary>書庫ファイルのパス。</summary>
    public required string FilePath { get; init; }

    /// <summary>書庫の形式 (#19)。書き換えられるかどうかの判断にも使う。</summary>
    public ArchiveFormat Format { get; init; } = ArchiveFormat.Zip;

    /// <summary>ルートフォルダ。</summary>
    public required ArchiveFolder Root { get; init; }

    /// <summary>書庫に含まれるファイル数(フォルダを除く)。</summary>
    public int FileCount { get; init; }

    /// <summary>展開後サイズの合計(バイト)。</summary>
    public long TotalLength { get; init; }

    /// <summary>圧縮後サイズの合計(バイト)。</summary>
    public long TotalCompressedLength { get; init; }

    /// <summary>
    /// パスが通常ではない項目の数(ファイルとフォルダの合計)。
    /// 0 より大きい場合、書庫を開いた時点で注意を促す (#36)。
    /// </summary>
    public int SuspiciousCount { get; init; }

    /// <summary>
    /// 暗号化されたエントリを含むかどうか (#19)。
    /// 一覧は読めても中身は取り出せないため、開いた時点で知らせる。
    /// </summary>
    public bool HasEncryptedEntries { get; init; }

    /// <summary>
    /// 中身を取り出すのにパスワードが要るか (#20)。
    /// 一覧は読めるので、開くこと自体はできる。
    /// </summary>
    public bool RequiresPassword { get; init; }

    /// <summary>AES で暗号化されているか。false のときは旧方式 (ZipCrypto)。</summary>
    public bool UsesAes { get; init; }

    /// <summary>
    /// 先頭に取り出すプログラムが付いた自己解凍書庫か (#32)。
    /// </summary>
    public bool IsSelfExtracting { get; init; }

    /// <summary>
    /// exe / dll の後ろに、開けない大きなデータが付いているか (#188)。
    /// 付いていなければ <see langword="null"/>。何のデータか分かれば その名前 (<c>Inno Setup</c> など)、
    /// 分からなければ空の文字。
    /// </summary>
    /// <remarks>
    /// 開けない形式のインストーラーは exe / dll として開き、区画と部品だけが並ぶ。
    /// 断りが無いと、壊れているのか対応していないのかが分からない。
    /// </remarks>
    public string? UnopenedTail { get; init; }

    /// <summary>
    /// 書庫全体のコメント (#258)。ZIP だけが持つ。無ければ空の文字、持たない形式や
    /// 読めなかったときは <see langword="null"/>。
    /// </summary>
    /// <remarks>そのままの文字。画面に出すときは <see cref="ZipComment.ForDisplay"/> を通す。</remarks>
    public string? Comment { get; init; }

    /// <summary>
    /// 分割された書庫の断片を結合して開いているか (#61)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 書き換えると断片に切り直すことになり、元の分割の大きさも分からない。
    /// 読み取りのみにする。
    /// </para>
    /// <para>
    /// パスだけで決まるので、形式ごとの読む側に持ち回らせない。ただし判定は
    /// ファイルを見に行くため、一度だけ数えて覚えておく。
    /// </para>
    /// </remarks>
    public bool IsSplit => _split ??= SplitVolumes.IsFirstVolume(FilePath);

    private bool? _split;

    /// <summary>
    /// リンクの項目の数 (#366)。ZIP だけが数える。自己解凍のプログラムはリンクを展開できないので (#368)、作る前に知らせるのに使う。
    /// </summary>
    public int LinkCount { get; set; }

    /// <summary>
    /// リンクの項目 (#367)。書庫の中の名前 (<see cref="ArchiveEntry.SourceName"/>) から引く。リンクを開くときに、指す先をたどるのに使う。
    /// 同じ名前の項目が後ろにあれば、そちらが残るので入れない (展開と同じ)。
    /// </summary>
    public IReadOnlyDictionary<string, ListedLink> Links { get; set; } = new Dictionary<string, ListedLink>();

    /// <summary>
    /// 書庫の並びのままの項目 (#391)。リンクが 1 つでもある書庫だけで持ち、無ければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 書庫の検査が、リンクの下や、リンクと同じ名前に書かれる項目を見つけるのに使う。<see cref="Links"/> と違い、
    /// 後ろの同じ名前の項目に消されたリンクも残す。書き込むときにリンクをたどるツールでは、そのリンクを通って書かれるため。
    /// </remarks>
    public IReadOnlyList<SequenceItem>? Sequence { get; set; }

    /// <summary>
    /// 索引 (中央ディレクトリ) が 2 つあり、読む部品によって別の中身が出る ZIP か (#396)。
    /// </summary>
    /// <remarks>
    /// 一覧だけを見せる。展開、ハッシュ値、中身の検査、書き換えはしない。中身を読む道は
    /// <see cref="ZipPrefix.Open"/> がそれぞれ部品がそろうかを確かめ直すので、開いたあとで索引が 2 つある書庫に
    /// 置き換わっても、その中身は読まない。
    /// </remarks>
    public bool HasSplitDirectory { get; set; }

    /// <summary>名前をどの読み方で読んだか (#335)。この書庫を読む処理には、これを渡す。</summary>
    public NameReading Names { get; set; } = NameReading.Default;

    /// <summary>
    /// 名前まで暗号化した書庫 (7z、RAR5) を、パスワードを入力して開いたか (#539)。読むたびに見出しの復号にパスワードが要るので、
    /// <see cref="RequiresPassword"/> も立つ。
    /// </summary>
    public bool HeaderEncrypted { get; set; }

    /// <summary>
    /// 読み方で読みが変わる名前のバイト列 (#335)。ZIP の UTF-8 の印の無い名前と、tar の名前。
    /// 名前の読み方を選び直すときの候補を作るのに使う。読むついでに、決まった量まで覚えたもの。
    /// </summary>
    public IReadOnlyList<byte[]> LegacyNameBytes { get; set; } = [];

    /// <summary>
    /// 中身を書き換えられるかどうか。
    /// パスワード付きの書庫も書き換えられるが、作り直しになる (#20)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 自己解凍書庫は読み取りのみ (#32)。書き換えは書庫の部分だけを作り直すことに
    /// なるが、前に付いたプログラムは書庫の位置を自分の中に覚えていることがあり、
    /// 書き換えると自己解凍できなくなる。壊す危険を冒す利点がない。
    /// </para>
    /// <para>
    /// 名前の読み方を選び直した書庫も読み取りのみ (#335)。選び直した読み方で書き換えると、
    /// 名前が元のバイト列に戻せなくなる。
    /// </para>
    /// <para>
    /// 索引が 2 つある書庫も読み取りのみ (#396)。書き換えの部品は一覧と別の索引を読むので、
    /// 一覧に出ていた項目が消え、隠れていた項目が残る書庫で置き換えてしまう。
    /// </para>
    /// </remarks>
    public bool IsEditable
        => ArchiveFormats.IsEditable(Format) && !IsSelfExtracting && !IsSplit && Names.IsDefault && !HasSplitDirectory;
}
