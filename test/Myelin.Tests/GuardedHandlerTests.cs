using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace UnambitiousFx.Myelin.Tests;

public class GuardedHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider Provider(string name, Action<MyelinOptions> configure)
    {
        return new ServiceCollection().Configure(name, configure).BuildServiceProvider();
    }

    private static IOptionsMonitor<MyelinOptions> Monitor(IServiceProvider provider)
    {
        return provider.GetRequiredService<IOptionsMonitor<MyelinOptions>>();
    }

    [Theory]
    [InlineData("http://api.example.com/", RefusalReasons.NotHttps, 0)]
    [InlineData("https://evil.example/", RefusalReasons.HostNotAllowed, 0)]
    [InlineData("https://user:pw@api.example.com/", RefusalReasons.UserInfo, 0)]
    [InlineData("https://api.example.com/", RefusalReasons.AddressRefused, 1)]
    public async Task CreateGuarded_WithUnsafeRequest_RefusesIt(string url, string reason, int lookups)
    {
        // Arrange (Given)
        using var provider = Provider("downloads", o => o.AllowedHosts = ["api.example.com"]);
        var resolver = new FixedResolver("169.254.169.254");
        using var client = new HttpClient(MyelinHandler.CreateGuarded(Monitor(provider), "downloads", resolver));

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(
            () => client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, Ct));

        // Assert (Then): a refused URL is never even resolved.
        Assert.Equal(reason, refusal.Reason);
        Assert.Equal(lookups, resolver.Lookups.Count);
    }

    [Theory]
    [InlineData("http://api.example.com/", RefusalReasons.NotHttps)]
    [InlineData("https://evil.example/", RefusalReasons.HostNotAllowed)]
    [InlineData("https://user:pw@api.example.com/", RefusalReasons.UserInfo)]
    [InlineData("https://api.example.com/", RefusalReasons.AddressRefused)]
    public void CreateGuarded_WithUnsafeSynchronousRequest_RefusesIt(string url, string reason)
    {
        // Arrange (Given)
        using var provider = Provider("downloads", o => o.AllowedHosts = ["api.example.com"]);
        using var client = new HttpClient(MyelinHandler.CreateGuarded(Monitor(provider), "downloads", new FixedResolver("169.254.169.254")));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        // Act (When)
        var refusal = Assert.Throws<OutboundRefusedException>(() => client.Send(request, Ct));

        // Assert (Then)
        Assert.Equal(reason, refusal.Reason);
    }

    [Fact]
    public async Task CreateGuarded_WithOptionsChangedLater_AppliesTheNewAllowList()
    {
        // Arrange (Given)
        string[] allowed = ["api.example.com"];
        using var provider = Provider(Options.DefaultName, o => o.AllowedHosts = allowed);
        using var client = new HttpClient(
            MyelinHandler.CreateGuarded(Monitor(provider), Options.DefaultName, new FixedResolver("127.0.0.1")));
        var before = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.GetAsync("https://api.example.com/", Ct));

        // Act (When)
        allowed = ["other.example"];
        provider.GetRequiredService<IOptionsMonitorCache<MyelinOptions>>().Clear();
        var after = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.GetAsync("https://api.example.com/", Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, before.Reason);
        Assert.Equal(RefusalReasons.HostNotAllowed, after.Reason);
    }

    [Fact]
    public async Task CreateGuarded_WithRegisteredEndpoints_AsksThemForAPrivateAddress()
    {
        // Arrange (Given)
        using var provider = Provider(Options.DefaultName, _ => { });
        var registered = new RegisteredSet();
        using var client = new HttpClient(
            MyelinHandler.CreateGuarded(Monitor(provider), Options.DefaultName, new FixedResolver("10.0.0.1"), registered));

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => client.GetAsync("https://worker.example:8443/", Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.AddressRefused, refusal.Reason);
        Assert.Equal([("worker.example", 8443)], registered.Asked);
    }

    [Fact]
    public void CreateGuarded_WithNullArguments_Throws()
    {
        // Arrange (Given)
        using var provider = Provider(Options.DefaultName, _ => { });
        var monitor = Monitor(provider);

        // Act (When) / Assert (Then)
        Assert.Throws<ArgumentNullException>("options", () => MyelinHandler.CreateGuarded(null!, Options.DefaultName));
        Assert.Throws<ArgumentNullException>("name", () => MyelinHandler.CreateGuarded(monitor, null!));
    }

    [Theory]
    [InlineData(null, "MyApp/1.0")]
    [InlineData("Own/2.0", "Own/2.0")] // the caller's own header wins
    public async Task PolicyHandler_WithUserAgentOption_SendsItUnlessTheRequestHasOne(string? own, string expected)
    {
        // Arrange (Given)
        using var provider = Provider("downloads", o => o.UserAgent = "MyApp/1.0");
        string? sent = null;
        var stub = new StubHandler(r =>
        {
            sent = r.Headers.UserAgent.ToString();
            return Responses.Ok("body");
        });
        using var client = new HttpClient(new MyelinPolicyHandler(Monitor(provider), "downloads") { InnerHandler = stub });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/");
        if (own is not null)
        {
            request.Headers.UserAgent.ParseAdd(own);
        }

        // Act (When)
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);

        // Assert (Then)
        Assert.Equal(expected, sent);
    }

    [Fact]
    public void PolicyHandler_WithAllowedSynchronousRequest_SendsItWithTheUserAgent()
    {
        // Arrange (Given)
        using var provider = Provider("downloads", o => o.UserAgent = "MyApp/1.0");
        string? sent = null;
        var stub = new StubHandler(r =>
        {
            sent = r.Headers.UserAgent.ToString();
            return Responses.Ok("body");
        });
        using var client = new HttpClient(new MyelinPolicyHandler(Monitor(provider), "downloads") { InnerHandler = stub });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/");

        // Act (When)
        using var response = client.Send(request, Ct);

        // Assert (Then)
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("MyApp/1.0", sent);
        Assert.Equal([new Uri("https://api.example.com/")], stub.Requested);
    }

    [Fact]
    public async Task PolicyHandler_WithoutUrl_RefusesTheRequest()
    {
        // Arrange (Given): HttpClient would reject it first, an invoker does not.
        using var provider = Provider("downloads", _ => { });
        var stub = new StubHandler(_ => Responses.Ok("body"));
        using var invoker = new HttpMessageInvoker(new MyelinPolicyHandler(Monitor(provider), "downloads") { InnerHandler = stub });
        using var request = new HttpRequestMessage();

        // Act (When)
        var refusal = await Assert.ThrowsAsync<OutboundRefusedException>(() => invoker.SendAsync(request, Ct));

        // Assert (Then)
        Assert.Equal(RefusalReasons.NotHttps, refusal.Reason);
        Assert.Empty(refusal.Host);
        Assert.Empty(stub.Requested);
    }
}
