using System.Net;
using System.Net.Sockets;
using System.Text;
using Expzip.Ai;
using Expzip.Localization;

namespace Expzip.Tests;

/// <summary>
/// AI の送り先 (#507)。https に限り、http はこの PC の中だけ。転送に従わず、答えは上限まで読む。
/// </summary>
public sealed class AiClientTests
{
    [Theory]
    [InlineData("https://api.openai.com/v1/", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [InlineData(" https://api.openai.com/v1/chat/completions/ ", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai/", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("https://API.example.com:8443/v1", "https://api.example.com:8443/v1/chat/completions")]
    [InlineData("https://api.example.com", "https://api.example.com/chat/completions")]
    [InlineData("https://api.example.com/my%20v1", "https://api.example.com/my%20v1/chat/completions")]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:8971/v1", "http://127.0.0.1:8971/v1/chat/completions")]
    [InlineData("http://127.1.2.3/v1", "http://127.1.2.3/v1/chat/completions")]
    [InlineData("http://[::1]:8080/v1", "http://[::1]:8080/v1/chat/completions")]
    // この PC の外への http も使える。保存するときに確かめ、送る前の画面に示す
    [InlineData("http://10.0.0.5:11434/v1", "http://10.0.0.5:11434/v1/chat/completions")]
    [InlineData("http://api.example.com/v1/", "http://api.example.com/v1/chat/completions")]
    public void 使える場所は送り先に整える(string endpoint, string expected)
        => Assert.Equal(expected, AiClient.ToRequestUri(endpoint));

    [Theory]
    [InlineData("http://10.0.0.5:11434/v1", true)]
    [InlineData("http://api.example.com/v1", true)]
    [InlineData("http://localhost.evil.example/v1", true)]
    [InlineData("http://127.0.0.1.nip.io/v1", true)]
    [InlineData("http://localhost:11434/v1", false)]
    [InlineData("http://127.0.0.1:8971/v1", false)]
    [InlineData("http://[::1]:8080/v1", false)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("ftp://api.example.com/v1", false)]
    [InlineData("http://user@api.example.com/v1", false)]
    public void 外へのhttpを見分ける(string endpoint, bool expected)
        => Assert.Equal(expected, AiClient.IsUnencrypted(endpoint));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("api.openai.com/v1")]
    [InlineData("ftp://api.example.com/v1")]
    [InlineData("file:///C:/ai")]
    // 宛先を読み違えさせる書き方
    [InlineData("https://api.openai.com@evil.example/v1")]
    [InlineData("https://user:pass@api.openai.com/v1")]
    [InlineData("http://localhost@evil.example/v1")]
    [InlineData("https://api.openai.com/v1?redirect=https://evil.example")]
    [InlineData("https://api.openai.com/v1?")]
    [InlineData("https://api.openai.com/v1#frag")]
    [InlineData("https://api.openai.com/v1#")]
    public void 使えない場所は断る(string? endpoint)
    {
        Assert.Null(AiClient.ToRequestUri(endpoint));
        Assert.Null(AiClient.DestinationHost(endpoint));
        Assert.False(new AiOptions(endpoint ?? string.Empty, "model", string.Empty).IsConfigured);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/", "api.openai.com")]
    [InlineData("https://API.example.com:8443/v1", "api.example.com:8443")]
    [InlineData("http://localhost:11434/v1/", "localhost:11434")]
    public void 送り先の名前を出す(string endpoint, string expected)
        => Assert.Equal(expected, AiClient.DestinationHost(endpoint));

    [Fact]
    public void 国際化ドメイン名はxnの形で出す()
    {
        // 先頭の а はキリル文字。見た目の似た文字で、本物の宛先に見せかけられないようにする
        var host = AiClient.DestinationHost("https://\u0430pi.openai.com/v1");

        Assert.NotNull(host);
        Assert.StartsWith("xn--", host, StringComparison.Ordinal);
        Assert.EndsWith(".openai.com", host, StringComparison.Ordinal);
        Assert.Equal(new System.Globalization.IdnMapping().GetAscii("\u0430pi.openai.com"), host);
    }

    [Fact]
    public async Task 使えない場所には送らない()
    {
        var answer = await AiClient.AskAsync(
            new AiOptions("https://api.example.com@evil.example/v1", "model", "secret"), "instruction", "question", 16);

        Assert.False(answer.Ok);
        Assert.Equal(Strings.AiBadEndpoint, answer.Message);
    }

    [Fact]
    public async Task 転送には従わない()
    {
        // 転送先にも同じ待ち受けを置き、届いたら数える。APIキーと名前を別の場所へ送り直さない
        using var server = new OneShotServer(port => Response(
            "302 Found", $"Location: http://127.0.0.1:{port}/elsewhere\r\n", string.Empty));

        var answer = await AiClient.AskAsync(
            new AiOptions(server.Endpoint, "model", "secret"), "instruction", "question", 16);

        Assert.False(answer.Ok);
        Assert.Contains("302", answer.Message, StringComparison.Ordinal);
        await Task.Delay(300);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task 長さの見出しが無くても上限を超えた答えは読まない()
    {
        // 長さの見出しを付けず、閉じるまで送り続ける
        var body = new string('a', AiClient.AnswerLimit + 1);
        using var server = new OneShotServer(_ => Response("200 OK", "Connection: close\r\n", body, withLength: false));

        var answer = await AiClient.AskAsync(
            new AiOptions(server.Endpoint, "model", string.Empty), "instruction", "question", 16);

        Assert.False(answer.Ok);
        Assert.Equal(Strings.AiAnswerTooLarge, answer.Message);
    }

    [Fact]
    public async Task 長さの見出しが上限を超えていたら読まない()
    {
        using var server = new OneShotServer(_ => Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {AiClient.AnswerLimit + 1}\r\nConnection: close\r\n\r\n{{}}"));

        var answer = await AiClient.AskAsync(
            new AiOptions(server.Endpoint, "model", string.Empty), "instruction", "question", 16);

        Assert.False(answer.Ok);
        Assert.Equal(Strings.AiAnswerTooLarge, answer.Message);
    }

    [Fact]
    public async Task 上限までの答えは読む()
    {
        var body = """{"choices":[{"message":{"content":"こたえ"}}]}""";
        using var server = new OneShotServer(_ => Response("200 OK", "Connection: close\r\n", body));

        var answer = await AiClient.AskAsync(
            new AiOptions(server.Endpoint, "model", string.Empty), "instruction", "question", 16);

        Assert.True(answer.Ok, answer.Message);
        Assert.Equal("こたえ", answer.Text);
    }

    [Fact]
    public async Task 中止すると待つのをやめる()
    {
        // 要求を受け取っても、答えを返さない
        using var answering = new ManualResetEventSlim();
        using var server = new OneShotServer(_ =>
        {
            answering.Wait(TimeSpan.FromSeconds(10));
            return Response("200 OK", "Connection: close\r\n", string.Empty);
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AiClient.AskAsync(
            new AiOptions(server.Endpoint, "model", string.Empty), "instruction", "question", 16, stop.Token));
        answering.Set();
    }

    private static byte[] Response(string status, string headers, string body, bool withLength = true)
    {
        var content = Encoding.UTF8.GetBytes(body);
        var length = withLength ? $"Content-Length: {content.Length}\r\n" : string.Empty;
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\n{length}{headers}\r\n");
        return [.. head, .. content];
    }

    /// <summary>
    /// この PC の中だけで待ち受け、来た要求ごとに同じ答えを返す。HttpListener は権限の設定が要るので、ソケットで書く。
    /// </summary>
    private sealed class OneShotServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public OneShotServer(Func<int, byte[]> respond)
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Endpoint = $"http://127.0.0.1:{port}/v1";
            _ = Task.Run(() => ServeAsync(() => respond(port)));
        }

        public string Endpoint { get; }

        public int Requests => Volatile.Read(ref _requests);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }

        private async Task ServeAsync(Func<byte[]> respond)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    await ReadRequestAsync(stream);
                    Interlocked.Increment(ref _requests);

                    try
                    {
                        await stream.WriteAsync(respond(), _stop.Token);
                    }
                    catch (IOException)
                    {
                        // 上限を超えたところで、相手が読むのをやめて切る
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        /// <summary>見出しと、長さの見出しの分の本文を読み捨てる。</summary>
        private async Task ReadRequestAsync(NetworkStream stream)
        {
            var received = new List<byte>();
            var one = new byte[1];
            while (!EndsWithBlankLine(received) && await stream.ReadAsync(one, _stop.Token) == 1)
            {
                received.Add(one[0]);
            }

            var head = Encoding.ASCII.GetString([.. received]);
            var length = head.Split("\r\n")
                .Where(static line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(static line => int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture))
                .FirstOrDefault();

            var body = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }
        }

        private static bool EndsWithBlankLine(List<byte> bytes)
            => bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n';
    }
}
