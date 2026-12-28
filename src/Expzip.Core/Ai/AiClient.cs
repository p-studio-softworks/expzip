using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Expzip.Localization;

namespace Expzip.Ai;

/// <summary>AI の API (#24)。</summary>
/// <remarks>
/// <para>
/// **OpenAI 互換の <c>/chat/completions</c> だけを話す** (#35)。主要な提供元は
/// どこもこの形の API を持っていて、ローカルで動かすツールもほぼ全部が同じ形のため、
/// 1つ実装すればどこへでも繋がる。どこを使うかは利用者が URL と鍵で決める。
/// </para>
/// <para>
/// 送るのはファイル名とフォルダ構成だけで、ファイルの中身は一切送らない
/// (仕様書 10.4節、確定方針)。何を送るかを決めるのはここではなく、
/// <see cref="ArchiveDigest"/> と <see cref="RuleEstimator"/> (#25)。
/// </para>
/// </remarks>
internal static class AiClient
{
    /// <summary>OpenAI 互換の API の、最後の部分。</summary>
    private const string Path = "chat/completions";

    /// <summary>繋がるか確かめるときの待ち時間。</summary>
    /// <remarks>
    /// **考えてから答えるモデルは、短いやり取りでも時間がかかる** (#76)。
    /// 30秒では `gemini-3.6-flash` が日によって間に合わず、繋がるのに
    /// 繋がらないと言う状態になっていた。
    /// </remarks>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 繋がるか確かめるときに許す答えの長さ。
    /// </summary>
    /// <remarks>
    /// **1 にしてはいけない** (#76)。考えてから答えるモデルは、考えた分も
    /// この予算から引く。1 では考える前に尽き、答えが返らない。
    /// 中身は見ないので短くてよいが、考える余地は残す。
    /// </remarks>
    private const int PingLimit = 16;

    /// <summary>尋ねるときの待ち時間。読んで考える分だけ長くとる (#25)。</summary>
    /// <remarks>2分では考えるモデルに足りなかった (#76)。</remarks>
    private static readonly TimeSpan Thinking = TimeSpan.FromMinutes(5);

    /// <summary>送り出す形。日本語をそのまま載せる。</summary>
    /// <remarks>
    /// デフォルトでは ASCII 以外が <c>\uXXXX</c> に開かれる。JSON としては正しいが、
    /// 1文字が 3バイトから 6バイトに膨らむ。送るのは書庫の中の名前で、日本語の
    /// ものが並ぶことになるため (#25)、そのまま載せる。
    /// 「Unsafe」と付くのは HTML に埋め込む場合の話で、JSON の本文では通例の選び。
    /// </remarks>
    private static readonly JsonSerializerOptions Wire = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>受け取る答えの大きさの上限 (#507)。超えたら読むのをやめる。</summary>
    /// <remarks>
    /// 答えは JSON で、ルールの推定でも数十 KB に収まる。上限が無いと、接続先が送り続ける限り
    /// メモリーに溜め続ける。
    /// </remarks>
    internal const int AnswerLimit = 4 * 1024 * 1024;

    /// <summary>入力された場所を、実際に叩く場所に整える。使えない場所なら <see langword="null"/>。</summary>
    /// <remarks>
    /// <para>
    /// 提供元の案内は <c>.../v1</c> までだったり <c>.../v1/</c> だったりする。
    /// 利用者が <c>/chat/completions</c> まで貼ることもある。どれで入れても
    /// 同じところへ届くようにする。
    /// </para>
    /// <para>
    /// <b>https と http だけを使う</b> (#507)。http は暗号化されず、APIキーと書庫の中の名前が途中で読まれるおそれがあるが、
    /// LAN の中で動かすツールもあるので断らない。この PC の外への http (<see cref="IsUnencrypted"/>) は、
    /// 保存するときに確かめ、送る前の画面にも示す (ブラウザの「保護されていない通信」と同じ考え)。
    /// ユーザー名とパスワード、クエリ、フラグメントの付いた URL は断る。<c>https://api.example.com@evil.example/</c>
    /// のように、宛先を読み違えさせる書き方ができるため。
    /// 設定を保存するとき、接続をテストするとき、送るときのどれもここを通す。
    /// </para>
    /// </remarks>
    public static string? ToRequestUri(string? endpoint)
        => Parse(endpoint) is { } uri ? uri.AbsoluteUri : null;

    /// <summary>
    /// 送り先の名前 (#507)。送る前の画面に出す。使えない場所なら <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 国際化ドメイン名は <c>xn--</c> の形で出す。見た目の似た文字で、別の宛先を本物に見せかけられないように。
    /// </remarks>
    public static string? DestinationHost(string? endpoint)
        => Parse(endpoint) is { } uri
            ? uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}"
            : null;

    /// <summary>
    /// 暗号化されずに、この PC の外へ送る場所か (#507)。http で、ループバック (<c>localhost</c>、<c>127.0.0.1</c> など) でないもの。
    /// 使えない場所なら <see langword="false"/>。
    /// </summary>
    public static bool IsUnencrypted(string? endpoint)
        => Parse(endpoint) is { } uri && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback;

    /// <summary>入力された場所を確かめ、実際に叩く場所を組み立てる (#507)。</summary>
    private static Uri? Parse(string? endpoint)
    {
        var text = endpoint?.Trim();

        if (string.IsNullOrEmpty(text)
            || text.Contains('?') || text.Contains('#')
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var allowed = uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;

        if (!allowed || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');

        if (!path.EndsWith("/" + Path, StringComparison.OrdinalIgnoreCase))
        {
            path += "/" + Path;
        }

        // 確かめた部分だけで組み立て直す。入力の文字列は、そのまま送り先に使わない
        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.Port)
        {
            Path = Uri.UnescapeDataString(path),
        };

        return builder.Uri;
    }

    /// <summary>繋がるかどうかを確かめる。</summary>
    /// <remarks>
    /// いちばん短いやり取りを1回だけ投げる。答えの中身は見ない。繋がること、
    /// 鍵が通ること、その名前のモデルがあることの3つが分かればよい。
    /// </remarks>
    public static async Task<AiTestResult> TestAsync(
        AiOptions options, CancellationToken cancellationToken = default)
    {
        if (Refuse(options) is { } refusal)
        {
            return new AiTestResult(false, refusal);
        }

        var sent = await ExchangeAsync(options, "ping", null, PingLimit, Patience,
            cancellationToken);

        return sent.Ok
            ? new AiTestResult(true, Strings.AiReachable(options.Model))
            : new AiTestResult(false, sent.Message);
    }

    /// <summary>尋ねて、返ってきた文章を受け取る (#25)。</summary>
    /// <remarks>
    /// <para>
    /// **答えの形は指定しない。**OpenAI 互換の API には答えを JSON に縛る指定
    /// (<c>response_format</c>) があるが、**受け付ける先と受け付けない先がある**。
    /// 繋ぎ先を利用者が選ぶ作りなので、一部でしか通らない指定を送ると、
    /// 選んだ先によっては断られる。頼み方で JSON を書かせ、返ってきたものを
    /// こちら側で緩く読む (<see cref="RuleEstimator"/>)。
    /// </para>
    /// <para>
    /// 待ち時間は繋がるか試すときより長くとる。名前を並べて渡すため、
    /// 読んで考える分だけ掛かる。
    /// </para>
    /// </remarks>
    public static async Task<AiAnswer> AskAsync(
        AiOptions options, string instruction, string question, int limit,
        CancellationToken cancellationToken = default)
    {
        if (Refuse(options) is { } refusal)
        {
            return new AiAnswer(false, string.Empty, refusal);
        }

        var sent = await ExchangeAsync(options, question, instruction, limit, Thinking,
            cancellationToken);

        if (!sent.Ok)
        {
            return new AiAnswer(false, string.Empty, sent.Message);
        }

        var said = Said(sent.Body);

        return said.Length == 0
            ? new AiAnswer(false, string.Empty, Strings.AiEmptyAnswer)
            : new AiAnswer(true, said, string.Empty);
    }

    /// <summary>繋ぎ先が揃っていない理由。揃っていれば <see langword="null"/>。</summary>
    private static string? Refuse(AiOptions options)
    {
        if (ToRequestUri(options.Endpoint) is null)
        {
            return Strings.AiBadEndpoint;
        }

        return string.IsNullOrWhiteSpace(options.Model) ? Strings.AiNoModel : null;
    }

    /// <summary>答えの長さの上限を伝える名前。ほとんどの繋ぎ先が受け付ける。</summary>
    private const string LimitName = "max_tokens";

    /// <summary>
    /// 答えの長さの上限を伝える、新しい名前 (#159)。
    /// OpenAI の新しいモデル (Azure OpenAI を含む) は、こちらでないと断る。
    /// </summary>
    private const string NewLimitName = "max_completion_tokens";

    /// <summary>1回尋ねる。上限の名前で断られたら、求められた名前で送り直す (#159)。</summary>
    /// <remarks>
    /// <para>
    /// 新しい名前を最初から送らないのは、**受け付けるかを確かめていない繋ぎ先がある**ため
    /// (Google、Ollama や LM Studio などのローカルのツール)。古い名前は今まで
    /// どこでも通っている。断られたときの文に新しい名前が書かれていれば、
    /// そちらで送り直す。
    /// </para>
    /// <para>
    /// どちらの名前が通ったかは覚えない。断られるのは一瞬で、覚えておくと
    /// 設定を変えたときに古い答えを引きずる。
    /// </para>
    /// </remarks>
    private static async Task<(bool Ok, string Body, string Message)> ExchangeAsync(
        AiOptions options, string question, string? instruction, int limit, TimeSpan patience,
        CancellationToken cancellationToken)
    {
        var sent = await SendAsync(options, Body(options, question, instruction, limit, LimitName),
            patience, cancellationToken);

        if (sent.Status != 400 || !sent.Body.Contains(NewLimitName, StringComparison.Ordinal))
        {
            return (sent.Ok, sent.Body, sent.Message);
        }

        sent = await SendAsync(options, Body(options, question, instruction, limit, NewLimitName),
            patience, cancellationToken);

        return (sent.Ok, sent.Body, sent.Message);
    }

    /// <summary>送り出す中身を組み立てる。</summary>
    /// <param name="limitName">答えの長さの上限を伝える名前 (#159)。</param>
    private static string Body(
        AiOptions options, string question, string? instruction, int limit, string limitName)
    {
        var messages = new List<object>();

        if (instruction is not null)
        {
            messages.Add(new { role = "system", content = instruction });
        }

        messages.Add(new { role = "user", content = question });

        // 名前を入れ替えるので、決まった形の型ではなく名前と値の組で作る
        var body = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["messages"] = messages,
            [limitName] = limit,
        };

        return JsonSerializer.Serialize(body, Wire);
    }

    /// <summary>実際に送る。繋ぎ先とのやり取りは、ここ1箇所だけで行う。</summary>
    /// <returns>
    /// 返ってきた HTTP の状態 (届かなかったときは 0)、本文、断られたときに人に見せる一文。
    /// </returns>
    /// <remarks>
    /// <b>転送 (3xx) には従わない</b> (#507)。従うと、確かめた場所とは別の場所へ、APIキーと書庫の中の名前を送り直すことになる。
    /// 転送の答えは、断られたものとして扱う。
    /// </remarks>
    private static async Task<(bool Ok, int Status, string Body, string Message)> SendAsync(
        AiOptions options, string payload, TimeSpan patience,
        CancellationToken cancellationToken)
    {
        // 呼ぶ前に確かめているが、送る直前にもう一度通す。確かめていない場所には送らない
        if (ToRequestUri(options.Endpoint) is not { } target)
        {
            return (false, 0, string.Empty, Strings.AiBadEndpoint);
        }

        // 待ち時間は、答えを読み終えるまでに掛ける。HttpClient の Timeout は、見出しを受け取るまでしか効かない
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(patience);

        // どの OS でも同じ実装で送る。プロキシは既定のまま (OS の設定に従う)
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }

        try
        {
            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;

            if (await ReadLimitedAsync(response.Content, timeout.Token) is not { } body)
            {
                return (false, status, string.Empty, Strings.AiAnswerTooLarge);
            }

            return response.IsSuccessStatusCode
                ? (true, status, body, string.Empty)
                : (false, status, body, Strings.AiRefused(status, Explain(body)));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 待ち時間切れ。**繋がらなかったのとは違う** (#76)。
            // 相手には届いており、答えが返る前に上限に達しただけ
            return (false, 0, string.Empty, Strings.AiTimedOut((int)patience.TotalSeconds));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException
                                   or UriFormatException or IOException)
        {
            return (false, 0, string.Empty, Strings.Reason(ex));
        }
    }

    /// <summary>
    /// 答えの本文を、<see cref="AnswerLimit"/> まで読む (#507)。超えたら <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 長さの見出しは当てにしない。無いこともあり、偽ることもできる。読んだ量で数える。
    /// </remarks>
    private static async Task<string?> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > AnswerLimit)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;

        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > AnswerLimit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, CharsetOf(content), detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    /// <summary>答えの文字コード。見出しに無いか、知らないものなら UTF-8。</summary>
    private static Encoding CharsetOf(HttpContent content)
    {
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');

        if (!string.IsNullOrEmpty(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8;
    }

    /// <summary>
    /// 答えの根を取り出す。
    /// </summary>
    /// <remarks>
    /// **配列で包んで返す提供元がある** (#69)。Google は断るときに
    /// <c>[{"error": {...}}]</c> の形で返すことがある。根がそのまま配列だと、
    /// 中の名前を引こうとした時点で例外になる。包まれていれば中の最初のものを見る。
    /// </remarks>
    private static JsonElement Root(JsonDocument document)
    {
        var root = document.RootElement;

        return root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
            ? root[0]
            : root;
    }

    /// <summary>返ってきた本文から、AI が言ったことを取り出す。</summary>
    private static string Said(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = Root(document);

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0
                && choices[0].ValueKind == JsonValueKind.Object
                && choices[0].TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                return content.GetString()?.Trim() ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return string.Empty;
    }

    /// <summary>返ってきた本文から、人に見せる一文を取り出す。</summary>
    /// <remarks>
    /// 提供元によって形が違うが、たいてい <c>error.message</c> に入っている。
    /// 配列で包まれていることもある (#69)。
    /// 見つからなければ本文の頭を切って出す。黙って「失敗しました」とだけ言うより、
    /// 相手の言い分を見せるほうが直しようがある。
    /// </remarks>
    private static string Explain(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = Root(document);

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? string.Empty;
                }

                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.String)
                {
                    return message.GetString() ?? string.Empty;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        var text = body.Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }
}

/// <summary>AI への繋ぎ先 (#24)。</summary>
/// <param name="Endpoint">OpenAI 互換の API。</param>
/// <param name="Model">使うモデルの名前。</param>
/// <param name="ApiKey">APIキー。ローカルのツールでは要らないことがある。</param>
internal sealed record AiOptions(string Endpoint, string Model, string ApiKey)
{
    /// <summary>繋ぎ先が揃っているか。揃っていなければ AI の機能を出さない。</summary>
    /// <remarks>
    /// 鍵は要らないことがある (ローカルで動かすツール)。場所とモデルの名前だけを見る。
    /// </remarks>
    public bool IsConfigured
        => AiClient.ToRequestUri(Endpoint) is not null && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>繋がるか確かめた結果 (#24)。</summary>
/// <param name="Reachable">繋がったか。</param>
/// <param name="Message">人に見せる一文。</param>
internal readonly record struct AiTestResult(bool Reachable, string Message);

/// <summary>尋ねた答え (#25)。</summary>
/// <param name="Ok">答えが返ってきたか。</param>
/// <param name="Text">AI が言ったこと。</param>
/// <param name="Message">返ってこなかったときに、人に見せる一文。</param>
internal readonly record struct AiAnswer(bool Ok, string Text, string Message);
