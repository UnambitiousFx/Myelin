using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnambitiousFx.Myelin.Tests;

/// <summary>
///     HTTP/3 connects over QUIC, which resolves and connects without the <c>ConnectCallback</c> that holds the address
///     checks. No request may reach the primary handler in a form that lets it choose HTTP/3: version 3, or a policy that
///     allows a higher version (an <c>Alt-Svc</c> answer then picks the host). The only socket used is a loopback UDP listener.
/// </summary>
public class Http3Tests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, HttpVersionPolicy> Http3Only => new()
    {
        { "3.0", HttpVersionPolicy.RequestVersionExact },
        { "3.0", HttpVersionPolicy.RequestVersionOrHigher }
    };

    private static UdpClient Listen(out Uri url)
    {
        var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        url = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.Client.LocalEndPoint!).Port}/");
        return listener;
    }

    private static HttpRequestMessage Request(Uri url, string version, HttpVersionPolicy policy)
    {
        return new HttpRequestMessage(HttpMethod.Get, url) { Version = Version.Parse(version), VersionPolicy = policy };
    }

    private static ServiceProvider Factory(FixedResolver resolver, Action<IHttpClientBuilder>? more = null)
    {
        var services = new ServiceCollection().AddSingleton<IHostResolver>(resolver);
        var builder = services.AddHttpClient("webhooks", c => c.Timeout = TimeSpan.FromSeconds(5)).UseMyelin();
        more?.Invoke(builder);
        return services.BuildServiceProvider();
    }

    private static HttpClient Client(IServiceProvider provider)
    {
        return provider.GetRequiredService<IHttpClientFactory>().CreateClient("webhooks");
    }

    private static IOptionsMonitor<MyelinOptions> Monitor(IServiceProvider provider)
    {
        return provider.GetRequiredService<IOptionsMonitor<MyelinOptions>>();
    }

    [Theory]
    [MemberData(nameof(Http3Only))]
    public async Task CreateHandler_WithHttp3OnlyRequest_RefusesItBeforeAnyDatagram(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given)
        using var listener = Listen(out var url);
        var resolver = new FixedResolver("127.0.0.1");
        using var client = new HttpClient(MyelinHandler.CreateHandler(resolver));
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = Request(url, version, policy);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Empty(resolver.Lookups);
        Assert.Equal(0, listener.Available);
    }

    [Fact]
    public async Task CreateHandler_WithRegisteredEndpoints_StillRefusesHttp3()
    {
        // Arrange (Given): the exemption loosens addresses for one endpoint, never the protocol.
        using var listener = Listen(out var url);
        var registered = new RegisteredSet((url.Host, url.Port));
        using var client = new HttpClient(MyelinHandler.CreateHandler(new FixedResolver("10.0.0.1"), registered));
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = Request(url, "3.0", HttpVersionPolicy.RequestVersionExact);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Empty(registered.Asked);
        Assert.Equal(0, listener.Available);
    }

    [Theory]
    [InlineData("3.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("2.0", HttpVersionPolicy.RequestVersionOrHigher)]
    [InlineData("1.1", HttpVersionPolicy.RequestVersionOrHigher)]
    public async Task CreateHandler_WithRequestThatMayUseHttp3_SendsItWithNoWayToHttp3(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given)
        using var listener = Listen(out var url);
        var resolver = new FixedResolver("127.0.0.1");
        using var client = new HttpClient(MyelinHandler.CreateHandler(resolver));
        using var request = Request(url, version, policy);

        // Act (When)
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, Ct));

        // Assert (Then): it stopped at the address check, in a form an Alt-Svc answer could not have moved to HTTP/3.
        Assert.Equal(["127.0.0.1"], resolver.Lookups);
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.NotEqual(HttpVersionPolicy.RequestVersionOrHigher, request.VersionPolicy);
        Assert.Equal(0, listener.Available);
    }

    [Theory]
    [MemberData(nameof(Http3Only))]
    public async Task CreateGuarded_WithHttp3OnlyRequest_RefusesItBeforeAnyDatagram(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given)
        using var listener = Listen(out var url);
        using var provider = new ServiceCollection().AddOptions<MyelinOptions>().Services.BuildServiceProvider();
        var resolver = new FixedResolver("127.0.0.1");
        using var client = new HttpClient(MyelinHandler.CreateGuarded(Monitor(provider), Options.DefaultName, resolver));
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = Request(url, version, policy);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Equal("127.0.0.1", refusal.Host);
        Assert.Empty(resolver.Lookups);
        Assert.Equal(0, listener.Available);
    }

    [Theory]
    [MemberData(nameof(Http3Only))]
    public async Task UseMyelin_WithHttp3OnlyRequest_RefusesItBeforeAnyDatagram(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given)
        using var listener = Listen(out var url);
        var resolver = new FixedResolver("127.0.0.1");
        using var provider = Factory(resolver);
        using var request = Request(url, version, policy);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => Client(provider).SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Empty(resolver.Lookups);
        Assert.Equal(0, listener.Available);
    }

    [Fact]
    public async Task UseMyelin_WithHandlerAddedAfterItAskingForHttp3_StillRefusesIt()
    {
        // Arrange (Given): a handler added after UseMyelin runs closer to the primary handler than the URL policy.
        using var listener = Listen(out var url);
        using var provider = Factory(
            new FixedResolver("127.0.0.1"),
            b => b.AddHttpMessageHandler(() => new VersionHandler(HttpVersion.Version30, HttpVersionPolicy.RequestVersionExact)));

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => Client(provider).GetAsync(url, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Equal(0, listener.Available);
    }

    [Theory]
    [InlineData("3.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("2.0", HttpVersionPolicy.RequestVersionOrHigher)]
    [InlineData("1.1", HttpVersionPolicy.RequestVersionOrHigher)]
    public async Task UseMyelin_WithRequestThatMayUseHttp3_SendsItThroughTheAddressCheck(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given): UseSocketsHttpHandler tunes the primary handler, which must stay the checked one.
        using var listener = Listen(out var url);
        var resolver = new FixedResolver("127.0.0.1");
        using var provider = Factory(
            resolver,
            b => b.UseSocketsHttpHandler((handler, _) => handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5)));
        using var request = Request(url, version, policy);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => Client(provider).SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, refusal.Reason);
        Assert.Equal(["127.0.0.1"], resolver.Lookups);
        Assert.Equal(0, listener.Available);
    }

    [Theory]
    [InlineData("3.0", HttpVersionPolicy.RequestVersionOrLower, "2.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("2.0", HttpVersionPolicy.RequestVersionOrHigher, "2.0", HttpVersionPolicy.RequestVersionExact)]
    [InlineData("1.1", HttpVersionPolicy.RequestVersionOrHigher, "2.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("1.0", HttpVersionPolicy.RequestVersionOrHigher, "2.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("2.0", HttpVersionPolicy.RequestVersionOrLower, "2.0", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("2.0", HttpVersionPolicy.RequestVersionExact, "2.0", HttpVersionPolicy.RequestVersionExact)]
    [InlineData("1.1", HttpVersionPolicy.RequestVersionOrLower, "1.1", HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("1.1", HttpVersionPolicy.RequestVersionExact, "1.1", HttpVersionPolicy.RequestVersionExact)]
    public async Task Http3Guard_WithRequestAllowedWithoutHttp3_SendsItWithNoWayToHttp3(
        string version, HttpVersionPolicy policy, string sentVersion, HttpVersionPolicy sentPolicy)
    {
        // Arrange (Given)
        (Version, HttpVersionPolicy) sent = default;
        var stub = new StubHandler(r =>
        {
            sent = (r.Version, r.VersionPolicy);
            return Responses.Ok("body");
        });
        using var invoker = new HttpMessageInvoker(new Http3Guard { InnerHandler = stub });
        using var request = Request(new Uri("https://api.example.com/"), version, policy);
        using var synchronous = Request(new Uri("https://api.example.com/"), version, policy);

        // Act (When)
        using var response = await invoker.SendAsync(request, Ct);
        var sentAsynchronously = sent;
        using var synchronousResponse = invoker.Send(synchronous, Ct);

        // Assert (Then)
        Assert.Equal((Version.Parse(sentVersion), sentPolicy), sentAsynchronously);
        Assert.Equal(sentAsynchronously, sent);
        Assert.Equal(2, stub.Requested.Count);
    }

    [Theory]
    [MemberData(nameof(Http3Only))]
    [InlineData("4.0", HttpVersionPolicy.RequestVersionExact)]
    public async Task Http3Guard_WithHttp3OnlyRequest_SendsNothing(string version, HttpVersionPolicy policy)
    {
        // Arrange (Given)
        var stub = new StubHandler(_ => Responses.Ok("body"));
        using var invoker = new HttpMessageInvoker(new Http3Guard { InnerHandler = stub });
        using var request = Request(new Uri("https://api.example.com/hook?token=secret"), version, policy);

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => invoker.SendAsync(request, Ct));
        var synchronous = Assert.Throws<OutboundRefusedException>(() => invoker.Send(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Equal("api.example.com", refusal.Host);
        Assert.Equal(RefusalReasons.Http3Refused, synchronous.Reason);
        Assert.Empty(stub.Requested);
    }

    [Fact]
    public async Task Http3Guard_WithHttp3OnlyRequestWithoutUrl_RefusesItWithoutHost()
    {
        // Arrange (Given): a handler above may have cleared the URL.
        using var invoker = new HttpMessageInvoker(new Http3Guard { InnerHandler = new StubHandler(_ => Responses.Ok("body")) });
        using var request = new HttpRequestMessage { Version = HttpVersion.Version30, VersionPolicy = HttpVersionPolicy.RequestVersionExact };

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => invoker.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Empty(refusal.Host);
    }

    [Fact]
    public async Task SafeHttpClient_EveryMethod_SendsRequestsThatCannotUseHttp3()
    {
        // Arrange (Given)
        List<(Version, HttpVersionPolicy)> sent = [];
        var stub = new StubHandler(r =>
        {
            sent.Add((r.Version, r.VersionPolicy));
            return Responses.Ok("body");
        });
        var client = new SafeHttpClient(new HttpMessageInvoker(stub), new MyelinOptions(), NullLogger<SafeHttpClient>.Instance);
        var url = new Uri("https://api.example.com/");

        // Act (When)
        await client.GetAsync(url, 1024, Ct);
        await client.PostJsonAsync(url, "{}"u8.ToArray(), 1024, Ct);
        await client.SendOnceAsync(HttpMethod.Put, url, null, null, 1024, Ct);

        // Assert (Then)
        Assert.Equal(3, sent.Count);
        Assert.All(sent, s => Assert.Equal((HttpVersion.Version11, HttpVersionPolicy.RequestVersionOrLower), s));
    }

    /// <summary>Sets the HTTP version of every request, as a caller's own handler could.</summary>
    private sealed class VersionHandler(Version version, HttpVersionPolicy policy) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Version = version;
            request.VersionPolicy = policy;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
