using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnambitiousFx.Myelin.Tests;

public class MyelinHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SafeHttpClient Client(HttpMessageHandler handler)
    {
        return new SafeHttpClient(new HttpMessageInvoker(handler), new MyelinOptions(), NullLogger<SafeHttpClient>.Instance);
    }

    private static async Task<OutboundRefusedException> RefusalOf(Task task)
    {
        return await Assert.ThrowsAsync<OutboundRefusedException>(() => task);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("8.8.8.8", "10.0.0.1")] // one refused answer is enough
    public async Task CreateHandler_WithNameResolvingToRefusedAddress_RefusesTheConnection(params string[] answers)
    {
        // Arrange (Given)
        using var handler = MyelinHandler.CreateHandler(new FixedResolver(answers));

        // Act (When)
        var refusal = await RefusalOf(Client(handler).GetAsync(new Uri("https://api.example.com/"), 1024, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, refusal.Reason);
        Assert.Equal("api.example.com", refusal.Host);
    }

    [Fact]
    public async Task CreateHandler_WithNameResolvingToNothing_RefusesTheConnection()
    {
        // Arrange (Given)
        using var handler = MyelinHandler.CreateHandler(new FixedResolver());

        // Act (When)
        var refusal = await RefusalOf(Client(handler).GetAsync(new Uri("https://api.example.com/"), 1024, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, refusal.Reason);
    }

    [Fact]
    public async Task CreateHandler_ResolvesTheHostExactlyOnceThroughItsResolver()
    {
        // Arrange (Given): the connection target comes from the one lookup that was checked, never from a
        // second resolution by the socket layer, which is what DNS rebinding relies on.
        var resolver = new FixedResolver("127.0.0.1");
        using var handler = MyelinHandler.CreateHandler(resolver);

        // Act (When)
        await RefusalOf(Client(handler).GetAsync(new Uri("https://rebind.example.com/"), 1024, Ct));

        // Assert (Then)
        Assert.Equal(["rebind.example.com"], resolver.Lookups);
    }

    [Theory]
    [InlineData("https://localhost/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://0x7f000001/")] // 127.0.0.1 in hexadecimal
    [InlineData("https://2130706433/")] // 127.0.0.1 as a decimal integer
    public async Task CreateHandler_WithSystemResolver_RefusesLoopbackAndMetadataTargets(string url)
    {
        // Arrange (Given)
        using var handler = MyelinHandler.CreateHandler();

        // Act (When)
        var refusal = await RefusalOf(Client(handler).GetAsync(new Uri(url), 1024, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, refusal.Reason);
    }

    [Fact]
    public async Task ConnectAsync_WithListeningAddress_ReturnsAStreamToIt()
    {
        // Arrange (Given): a loopback listener, the only socket involved.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Act (When)
        await using var stream = await MyelinHandler.ConnectAsync([IPAddress.Loopback], port, Ct);
        using var accepted = await listener.AcceptTcpClientAsync(Ct);
        await stream.WriteAsync("x"u8.ToArray(), Ct);

        // Assert (Then)
        var received = new byte[1];
        await accepted.GetStream().ReadExactlyAsync(received, Ct);
        Assert.Equal("x"u8.ToArray(), received);
    }

    [Fact]
    public async Task ConnectAsync_WithCancelledToken_DoesNotConnect()
    {
        // Arrange (Given)
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Act (When)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await MyelinHandler.ConnectAsync([IPAddress.Loopback], port, new CancellationToken(true)));

        // Assert (Then)
        Assert.False(listener.Pending());
    }

    [Fact]
    public void CreateHandler_DisablesRedirectsCookiesAndProxies()
    {
        // Act (When)
        using var handler = MyelinHandler.CreateHandler();
        var sockets = Handlers.PrimaryOf(handler);

        // Assert (Then)
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.False(sockets.UseProxy);
        Assert.NotNull(sockets.ConnectCallback);
    }
}
