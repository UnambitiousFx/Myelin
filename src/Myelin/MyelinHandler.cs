using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace UnambitiousFx.Myelin;

/// <summary>Creates the connection handler at the bottom of every Myelin client.</summary>
public static class MyelinHandler
{
    private static readonly TimeSpan MaxRegisteredLifetime = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     Creates a handler that resolves each host itself, refuses it when any answer is an
    ///     address <see cref="AddressPolicy" /> refuses, and connects only to the addresses it checked, so a second,
    ///     different DNS answer (DNS rebinding) is never what the connection uses.
    /// </summary>
    /// <param name="resolver">The resolver; <see cref="DnsHostResolver" /> when <see langword="null" />.</param>
    /// <returns>
    ///     A handler with automatic redirects, cookies and proxies off: a redirect must be checked like the first request,
    ///     and a proxy would make the connection to an address this check never sees. HTTP/3 is off too, its connection (QUIC) being
    ///     one the check never sees: a request that accepts HTTP/2 is sent with it, one that accepts only HTTP/3 is refused.
    /// </returns>
    /// <remarks>
    ///     A refused connection surfaces as an <see cref="HttpRequestException" /> wrapping an <see cref="OutboundRefusedException" />, which
    ///     <see cref="OutboundRefusedException.Find" /> gets;
    ///     a request refused for HTTP/3, before any connection, throws the <see cref="OutboundRefusedException" /> itself.
    ///     With <c>IHttpClientFactory</c>, use <c>UseMyelin</c> instead of setting this as the primary handler: <c>UseSocketsHttpHandler</c>
    ///     would replace it, and the address checks with it.
    /// </remarks>
    public static HttpMessageHandler CreateHandler(IHostResolver? resolver = null)
    {
        return CreateHandler(resolver, null);
    }

    /// <summary>
    ///     Creates the handler of <see cref="CreateHandler(IHostResolver?)" />, letting the registered endpoints also reach
    ///     private-use, shared (CGNAT) and unique-local addresses (<see cref="AddressPolicy.IsAllowedForRegisteredEndpoint" />).
    /// </summary>
    /// <param name="resolver">The resolver; <see cref="DnsHostResolver" /> when <see langword="null" />.</param>
    /// <param name="registeredEndpoints">
    ///     The exact <c>https</c> host and port pairs exempted, asked on every new connection that needs the exemption;
    ///     <see langword="null" /> exempts none.
    /// </param>
    /// <returns>
    ///     The handler. With registered endpoints, pooled connections live one minute at most, so no new request reaches a
    ///     revoked endpoint after that time; a request already in progress is not cancelled.
    /// </returns>
    /// <remarks>
    ///     A refused connection surfaces as an <see cref="HttpRequestException" /> wrapping an <see cref="OutboundRefusedException" />, which
    ///     <see cref="OutboundRefusedException.Find" /> gets;
    ///     a request refused for HTTP/3, before any connection, throws the <see cref="OutboundRefusedException" /> itself.
    /// </remarks>
    public static HttpMessageHandler CreateHandler(IHostResolver? resolver, IRegisteredEndpoints? registeredEndpoints)
    {
        return new Http3Guard { InnerHandler = CreateSockets(resolver, registeredEndpoints) };
    }

    /// <summary>
    ///     Creates the handler of <see cref="CreateHandler(IHostResolver?, IRegisteredEndpoints?)" />, letting the caller tune the
    ///     sockets handler under it: timeouts, TLS, pooling.
    /// </summary>
    /// <param name="resolver">The resolver; <see cref="DnsHostResolver" /> when <see langword="null" />.</param>
    /// <param name="registeredEndpoints">
    ///     The registered endpoints, as in <see cref="CreateHandler(IHostResolver?, IRegisteredEndpoints?)" />; <see langword="null" />
    ///     exempts none.
    /// </param>
    /// <param name="configure">
    ///     Tunes the sockets handler, once, before the protections are set: whatever it does, redirects, cookies and proxies stay
    ///     off, <see cref="SocketsHttpHandler.ConnectCallback" /> is replaced by the address check, and with registered endpoints
    ///     <see cref="SocketsHttpHandler.PooledConnectionLifetime" /> is one minute at most. Do not keep the handler it receives.
    /// </param>
    /// <returns>The handler; HTTP/3 is never used.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    /// <remarks>Certificate validation is yours if you replace it: a callback that accepts everything removes the protection of HTTPS.</remarks>
    public static HttpMessageHandler CreateHandler(
        IHostResolver? resolver,
        IRegisteredEndpoints? registeredEndpoints,
        Action<SocketsHttpHandler> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return new Http3Guard { InnerHandler = CreateSockets(resolver, registeredEndpoints, configure) };
    }

    // The handler under CreateHandler, without the Http3Guard: UseMyelin adds the guard itself, right above it.
    internal static SocketsHttpHandler CreateSockets(
        IHostResolver? resolver,
        IRegisteredEndpoints? registeredEndpoints,
        Action<SocketsHttpHandler>? configure = null)
    {
        var hosts = resolver ?? new DnsHostResolver();
        var handler = new SocketsHttpHandler();

        // First, so that the protections set below cannot be turned off by the caller.
        configure?.Invoke(handler);

        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.UseProxy = false;
        handler.ConnectCallback = async (context, cancellationToken) => await ConnectAsync(
            await ResolvePermittedAsync(context, hosts, registeredEndpoints, cancellationToken).ConfigureAwait(false),
            context.DnsEndPoint.Port,
            cancellationToken).ConfigureAwait(false);

        if (registeredEndpoints is not null
            && (handler.PooledConnectionLifetime < TimeSpan.Zero || handler.PooledConnectionLifetime > MaxRegisteredLifetime))
        {
            // The exemption is decided per connection: bound how long a pooled one (a negative lifetime has no end) outlives a revocation.
            handler.PooledConnectionLifetime = MaxRegisteredLifetime;
        }

        return handler;
    }

    /// <summary>
    ///     Creates the handler of an <see cref="HttpClient" /> built by hand: the URL policy (HTTPS, no credentials in the URL,
    ///     <see cref="MyelinOptions.AllowedHosts" />) and the <see cref="MyelinOptions.UserAgent" /> on top of
    ///     <see cref="CreateHandler(IHostResolver?, IRegisteredEndpoints?)" />. For a body too large to buffer, read with
    ///     <see cref="HttpCompletionOption.ResponseHeadersRead" />.
    /// </summary>
    /// <param name="options">The options, read on every request: a reloaded allow-list applies to the next one.</param>
    /// <param name="name">The options name; <see cref="Options.DefaultName" /> for those of <c>AddMyelin</c>.</param>
    /// <param name="resolver">The resolver; <see cref="DnsHostResolver" /> when <see langword="null" />.</param>
    /// <param name="registeredEndpoints">
    ///     The registered endpoints, as in <see cref="CreateHandler(IHostResolver?, IRegisteredEndpoints?)" />;
    ///     <see cref="MyelinOptions.AllowRegisteredEndpoints" /> does not apply here.
    /// </param>
    /// <returns>The handler; keep one <see cref="HttpClient" /> over it for the application's lifetime.</returns>
    /// <remarks>
    ///     A refusal throws <see cref="OutboundRefusedException" />, for a URL before any connection. Redirects are returned, not
    ///     followed. HTTP/3 is never used: a request that accepts HTTP/2 is sent with it, one that accepts only HTTP/3 is refused.
    ///     <see cref="MyelinOptions.Timeout" /> and <see cref="MyelinOptions.MaxRedirects" /> do not apply, and the body
    ///     size is not limited.
    /// </remarks>
    public static HttpMessageHandler CreateGuarded(
        IOptionsMonitor<MyelinOptions> options,
        string name,
        IHostResolver? resolver = null,
        IRegisteredEndpoints? registeredEndpoints = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(name);
        return new MyelinPolicyHandler(options, name) { InnerHandler = CreateHandler(resolver, registeredEndpoints) };
    }

    /// <summary>Resolves the host of a connection, and refuses it unless every address is permitted.</summary>
    private static async ValueTask<IPAddress[]> ResolvePermittedAsync(
        SocketsHttpConnectionContext context,
        IHostResolver resolver,
        IRegisteredEndpoints? registeredEndpoints,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var addresses = await resolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        if (!await IsPermittedAsync(host, port, context.InitialRequestMessage.RequestUri, addresses, registeredEndpoints, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new OutboundRefusedException(RefusalReasons.AddressRefused, host);
        }

        return addresses;
    }

    /// <summary>Connects to one of the addresses, which the caller has checked: nothing is resolved here.</summary>
    internal static async ValueTask<Stream> ConnectAsync(IPAddress[] addresses, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Whether a connection may use every resolved address: public ones, or private ones for a registered https endpoint.</summary>
    internal static async ValueTask<bool> IsPermittedAsync(
        string host,
        int port,
        Uri? requestUri,
        IPAddress[] addresses,
        IRegisteredEndpoints? registeredEndpoints,
        CancellationToken cancellationToken)
    {
        if (addresses.Length == 0)
        {
            return false;
        }

        if (addresses.All(AddressPolicy.IsAllowed))
        {
            return true;
        }

        return registeredEndpoints is not null
               && requestUri is { IsAbsoluteUri: true } && requestUri.Scheme == Uri.UriSchemeHttps
               && addresses.All(AddressPolicy.IsAllowedForRegisteredEndpoint)
               && await registeredEndpoints.IsRegisteredAsync(host, port, cancellationToken).ConfigureAwait(false);
    }
}
