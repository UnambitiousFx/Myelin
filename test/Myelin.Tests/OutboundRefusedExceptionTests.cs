namespace UnambitiousFx.Myelin.Tests;

public class OutboundRefusedExceptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)] // the refusal itself
    [InlineData(1)]
    [InlineData(3)] // wrapped by handlers above the one that refused
    public void Find_WithRefusalInTheChain_ReturnsIt(int wrappers)
    {
        // Arrange (Given)
        var refused = new OutboundRefusedException(RefusalReasons.AddressRefused, "api.example.com");
        Exception exception = refused;
        for (var i = 0; i < wrappers; i++)
        {
            exception = new HttpRequestException("Wrapped.", exception);
        }

        // Act (When)
        var found = OutboundRefusedException.Find(exception);

        // Assert (Then)
        Assert.Same(refused, found);
    }

    [Fact]
    public void Find_WithoutRefusalInTheChain_ReturnsNull()
    {
        // Arrange (Given): the server could not be reached.
        var exception = new HttpRequestException("Unreachable.", new IOException("Reset."));

        // Act (When)
        var found = OutboundRefusedException.Find(exception);

        // Assert (Then)
        Assert.Null(found);
    }

    [Fact]
    public void Find_WithNullException_Throws()
    {
        // Act (When) / Assert (Then)
        Assert.Throws<ArgumentNullException>("exception", () => OutboundRefusedException.Find(null!));
    }

    [Fact]
    public async Task Find_WithConnectionRefusedByTheBareHandler_ReturnsTheRefusal()
    {
        // Arrange (Given): no policy handler on top, so the transport wraps the refusal.
        using var client = new HttpClient(MyelinHandler.CreateHandler(new FixedResolver("169.254.169.254")));
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://api.example.com/", Ct));

        // Act (When)
        var found = OutboundRefusedException.Find(exception);

        // Assert (Then)
        Assert.NotNull(found);
        Assert.Equal(RefusalReasons.AddressRefused, found.Reason);
        Assert.Equal("api.example.com", found.Host);
    }
}
