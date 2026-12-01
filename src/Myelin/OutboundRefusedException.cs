namespace UnambitiousFx.Myelin;

/// <summary>An outbound request Myelin refused to send, or whose response it refused to read.</summary>
/// <param name="reason">Why: one of <see cref="RefusalReasons" />.</param>
/// <param name="host">The host of the refused request; never the path or query, which may hold secrets.</param>
public sealed class OutboundRefusedException(string reason, string host)
    : Exception($"Outbound request to '{host}' refused: {reason}.")
{
    /// <summary>Why the request was refused: one of <see cref="RefusalReasons" />.</summary>
    public string Reason { get; } = reason;

    /// <summary>The host of the refused request.</summary>
    public string Host { get; } = host;

    /// <summary>
    ///     Finds the refusal in an exception and its <see cref="Exception.InnerException" /> chain, at any depth, to tell
    ///     "refused by policy" from "the server could not be reached".
    /// </summary>
    /// <param name="exception">The exception a request threw.</param>
    /// <returns>The outermost refusal of the chain, or <see langword="null" /> when it holds none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception" /> is <see langword="null" />.</exception>
    /// <remarks>
    ///     <see cref="SafeHttpClient" />, <c>UseMyelin()</c> and <see cref="MyelinHandler.CreateGuarded" /> throw the refusal
    ///     itself. A client directly over <see cref="MyelinHandler.CreateHandler(IHostResolver?)" /> wraps it in an
    ///     <see cref="HttpRequestException" />, and a handler added on top of any of them may wrap it again.
    /// </remarks>
    public static OutboundRefusedException? Find(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OutboundRefusedException refused)
            {
                return refused;
            }
        }

        return null;
    }
}

/// <summary>The values of <see cref="OutboundRefusedException.Reason" />.</summary>
public static class RefusalReasons
{
    /// <summary>The URL is relative or not <c>https</c>.</summary>
    public const string NotHttps = "not_https";

    /// <summary>The URL carries credentials (<c>https://user:password@host</c>).</summary>
    public const string UserInfo = "user_info";

    /// <summary>The host is not in <see cref="MyelinOptions.AllowedHosts" />.</summary>
    public const string HostNotAllowed = "host_not_allowed";

    /// <summary>The host resolves to no address, or to at least one address <see cref="AddressPolicy" /> refuses.</summary>
    public const string AddressRefused = "address_refused";

    /// <summary>The request accepts only HTTP/3 or higher, whose connection (QUIC) the address checks never see.</summary>
    public const string Http3Refused = "http3_refused";

    /// <summary>The redirect chain is longer than <see cref="MyelinOptions.MaxRedirects" />.</summary>
    public const string TooManyRedirects = "too_many_redirects";

    /// <summary>A redirect response has no <c>Location</c> header.</summary>
    public const string RedirectWithoutLocation = "redirect_without_location";

    /// <summary>A redirect answered a request that is never redirected (any method but GET without extra headers).</summary>
    public const string RedirectRefused = "redirect_refused";

    /// <summary>The response body is larger than the limit of the call.</summary>
    public const string TooLarge = "too_large";
}
