using System.Net;

namespace UnambitiousFx.Myelin.Tests;

/// <summary>The callback of <c>CreateHandler</c> tunes the sockets handler; it never turns a protection off.</summary>
public class ConfiguredHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SocketsHttpHandler SocketsOf(HttpMessageHandler handler)
    {
        return Handlers.PrimaryOf(handler);
    }

    [Fact]
    public void CreateHandler_WithConfigure_AppliesTheCallersSettings()
    {
        // Arrange (Given)
        var validated = false;

        // Act (When)
        using var handler = MyelinHandler.CreateHandler(null, null, sockets =>
        {
            sockets.ConnectTimeout = TimeSpan.FromSeconds(5);
            sockets.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => validated = true;
        });

        // Assert (Then)
        var sockets = SocketsOf(handler);
        Assert.Equal(TimeSpan.FromSeconds(5), sockets.ConnectTimeout);
        Assert.True(sockets.SslOptions.RemoteCertificateValidationCallback!(this, null, null, default));
        Assert.True(validated);
    }

    [Fact]
    public async Task CreateHandler_WithConfiguredConnectTimeout_EndsTheConnection()
    {
        // Arrange (Given): the resolver answers once the timeout has fired, so no connection is attempted.
        using var client = new HttpClient(MyelinHandler.CreateHandler(
            new TimedOutResolver("8.8.8.8"),
            null,
            sockets => sockets.ConnectTimeout = TimeSpan.FromMilliseconds(50)));

        // Act (When)
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("https://api.example.com/", Ct));

        // Assert (Then): a timeout is not a refusal.
        Assert.IsType<TaskCanceledException>(exception);
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Null(OutboundRefusedException.Find(exception));
    }

    [Fact]
    public void CreateHandler_WithConfigureTurningProtectionsOff_KeepsThemOn()
    {
        // Act (When)
        using var handler = MyelinHandler.CreateHandler(null, null, sockets =>
        {
            sockets.AllowAutoRedirect = true;
            sockets.UseCookies = true;
            sockets.UseProxy = true;
        });

        // Assert (Then)
        var sockets = SocketsOf(handler);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.False(sockets.UseProxy);
    }

    [Fact]
    public async Task CreateHandler_WithConfigureReplacingTheConnection_StillChecksTheAddress()
    {
        // Arrange (Given)
        var connected = false;
        var resolver = new FixedResolver("169.254.169.254");
        using var client = new HttpClient(MyelinHandler.CreateHandler(resolver, null, sockets =>
            sockets.ConnectCallback = (_, _) =>
            {
                connected = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            }));

        // Act (When)
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://api.example.com/", Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, OutboundRefusedException.Find(exception)?.Reason);
        Assert.Equal(["api.example.com"], resolver.Lookups);
        Assert.False(connected);
    }

    [Fact]
    public async Task CreateHandler_WithConfigureSettingAProxy_ChecksTheHostOfTheUrl()
    {
        // Arrange (Given): through a proxy, the connection checked would be the one to the proxy.
        var resolver = new FixedResolver("10.0.0.1");
        using var client = new HttpClient(MyelinHandler.CreateHandler(resolver, null, sockets =>
        {
            sockets.Proxy = new WebProxy("http://proxy.example:3128");
            sockets.UseProxy = true;
        }));

        // Act (When)
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://api.example.com/", Ct));

        // Assert (Then)
        Assert.Equal(["api.example.com"], resolver.Lookups);
    }

    [Fact]
    public async Task CreateHandler_WithConfigure_StillRefusesHttp3()
    {
        // Arrange (Given)
        var resolver = new FixedResolver("127.0.0.1");
        using var client = new HttpClient(MyelinHandler.CreateHandler(resolver, null, sockets => sockets.ConnectTimeout = TimeSpan.FromSeconds(5)));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.Http3Refused, refusal.Reason);
        Assert.Empty(resolver.Lookups);
    }

    [Fact]
    public async Task CreateHandler_WithConfigureAndRegisteredEndpoints_AsksThemForAPrivateAddress()
    {
        // Arrange (Given)
        var registered = new RegisteredSet();
        using var client = new HttpClient(MyelinHandler.CreateHandler(new FixedResolver("10.0.0.1"), registered, _ => { }));

        // Act (When)
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://worker.example:8443/", Ct));

        // Assert (Then)
        Assert.Equal([("worker.example", 8443)], registered.Asked);
    }

    [Theory]
    [InlineData(-1, 60_000)] // infinite
    [InlineData(60_001, 60_000)]
    [InlineData(60_000, 60_000)]
    [InlineData(10_000, 10_000)] // shorter is stricter: kept
    [InlineData(0, 0)]
    public void CreateHandler_WithConfigureAndRegisteredEndpoints_BoundsPooledConnectionLifetime(int requested, int expected)
    {
        // Act (When)
        using var handler = MyelinHandler.CreateHandler(
            null,
            new RegisteredSet(),
            sockets => sockets.PooledConnectionLifetime = TimeSpan.FromMilliseconds(requested));

        // Assert (Then)
        Assert.Equal(TimeSpan.FromMilliseconds(expected), SocketsOf(handler).PooledConnectionLifetime);
    }

    [Fact]
    public void CreateHandler_WithConfigureAndNoRegisteredEndpoints_KeepsThePooledConnectionLifetime()
    {
        // Act (When)
        using var handler = MyelinHandler.CreateHandler(null, null, sockets => sockets.PooledConnectionLifetime = TimeSpan.FromHours(1));

        // Assert (Then)
        Assert.Equal(TimeSpan.FromHours(1), SocketsOf(handler).PooledConnectionLifetime);
    }

    [Fact]
    public void CreateHandler_WithNullConfigure_Throws()
    {
        // Act (When) / Assert (Then)
        Assert.Throws<ArgumentNullException>("configure", () => MyelinHandler.CreateHandler(null, null, null!));
    }

    /// <summary>Answers only once the connection attempt is cancelled.</summary>
    private sealed class TimedOutResolver(string address) : IHostResolver
    {
        public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(cancelled.SetResult);
            await cancelled.Task;
            return [IPAddress.Parse(address)];
        }
    }
}
