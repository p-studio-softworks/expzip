using System.Runtime.CompilerServices;
using System.Text;

namespace Expzip.Tests;

/// <summary>
/// テストの最初に、CP932 などの文字コードを使えるようにする (#532)。
/// </summary>
/// <remarks>
/// アプリは起動したときに登録する (<c>App.xaml.cs</c>)。テストでも、どのテストより先に登録しておく。
/// <see cref="Expzip.Archives.NameReading.Default"/> は初めて使われたときに一度だけ作られ、
/// そのときに登録されていなければ、プロセスが終わるまで UTF-8 で名前を読む。
/// テストの中で登録すると、先に走ったテストが Default を作っていたかどうかで結果が変わる。
/// </remarks>
internal static class CodePagesSetup
{
    [ModuleInitializer]
    internal static void Register() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}
