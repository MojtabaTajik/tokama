using System.Net;
using Tokama.Shared.SafeHttp;

namespace Tokama.Tests.Shared.SafeHttp;

/// <summary><see cref="SafeHttpClient.PostAsync"/>. The guards it shares with GET have their own tests.</summary>
public sealed class SafeHttpPostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<SafeResponse> PostAsync(SafeHttpClient client, string url, int bytes = 10) =>
        client.PostAsync(new Uri(url), new byte[bytes], [("TTL", "60")], Ct);

    private sealed class Answer(Func<HttpResponseMessage> make) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(make());
        }
    }

    private sealed class Unreadable : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("read");

        protected override bool TryComputeLength(out long length)
        {
            length = 10_000_000;
            return true;
        }
    }

    [Fact]
    public async Task A_redirect_is_an_answer_and_is_not_followed()
    {
        using var answer = new Answer(() => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://other.example.net/") },
        });

        var response = await PostAsync(SafeHttpHarness.Create(stub: answer), "https://push.example.net/a");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(1, answer.Requests);
    }

    // Or a large or slow body turns a delivered message into a failure, and it is sent twice.
    [Fact]
    public async Task The_body_of_the_answer_is_not_read()
    {
        using var answer = new Answer(() => new HttpResponseMessage(HttpStatusCode.Created) { Content = new Unreadable() });

        var response = await PostAsync(SafeHttpHarness.Create(stub: answer), "https://push.example.net/a");

        Assert.True(response.IsSuccess);
    }

    // The real handler: the name resolves to an address that is not public, also where tests may reach this machine.
    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", false)]
    public async Task A_name_of_an_address_that_is_not_public_gets_no_connection(string address, bool allowLoopback)
    {
        var resolver = new FakeDnsResolver(FakeDnsResolver.Ips(address));

        var response = await PostAsync(SafeHttpHarness.Create(allowLoopback, resolver), "https://push.example.net/a");

        Assert.Equal(SafeHttpError.Blocked, response.Error);
    }

    [Theory]
    [InlineData("http://push.example.net/a")]
    [InlineData("https://push.example.net:80/a")]
    [InlineData("https://push.example.net:8443/a")]
    [InlineData("https://169.254.169.254/a")]
    [InlineData("https://nas.local/a")]
    public async Task Only_https_on_443_to_a_public_host_is_sent(string url)
    {
        using var answer = new Answer(() => new HttpResponseMessage(HttpStatusCode.Created));

        var response = await PostAsync(SafeHttpHarness.Create(stub: answer), url);

        Assert.Equal(SafeHttpError.Blocked, response.Error);
        Assert.Equal(0, answer.Requests);
    }

    [Fact]
    public async Task No_more_than_4_KB_is_sent() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PostAsync(SafeHttpHarness.Create(), "https://push.example.net/a", SafeHttpClient.MaxPostBytes + 1));
}
