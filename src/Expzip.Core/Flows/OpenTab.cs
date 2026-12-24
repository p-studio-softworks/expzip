using Expzip.Archives;

namespace Expzip.Flows;

/// <summary>開いているタブのうち、流れが見る値。</summary>
/// <param name="FilePath">タブが開いている書庫。</param>
/// <param name="Nest">中の書庫を開いているタブなら、親の書庫との繋がり (#30)。ふつうに開いたタブでは <see langword="null"/>。</param>
internal readonly record struct OpenTab(string FilePath, NestSession? Nest);
