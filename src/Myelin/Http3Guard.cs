using System.Net;

namespace UnambitiousFx.Myelin;

/// <summary>
///     Keeps every request off HTTP/3. QUIC resolves and connects without the <see cref="SocketsHttpHandler.ConnectCallback" />
///     that holds the address checks, to the host of the URL or to the one an <c>Alt-Svc</c> answer names. A request that
///     accepts a lower version is sent with HTTP/2 at most; one that accepts only HTTP/3 is refused.
/// </summary>
/// <remarks>Must sit right above the primary handler: nothing below it may change the version again.</remarks>
internal sealed class Http3Guard : DelegatingHandler
{
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Apply(request);
        return base.Send(request, cancellationToken);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Apply(request);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static void Apply(HttpRequestMessage request)
    {
        if (request.Version.Major >= 3)
        {
            if (request.VersionPolicy != HttpVersionPolicy.RequestVersionOrLower)
            {
                throw new OutboundRefusedException(RefusalReasons.Http3Refused, UrlPolicy.HostOf(request.RequestUri));
            }

            request.Version = HttpVersion.Version20;
        }
        else if (request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher)
        {
            // "Or higher" is what lets an Alt-Svc answer move the request to HTTP/3: cap it at HTTP/2, the lower bound kept.
            request.VersionPolicy = request.Version.Major == 2 ? HttpVersionPolicy.RequestVersionExact : HttpVersionPolicy.RequestVersionOrLower;
            request.Version = HttpVersion.Version20;
        }
    }
}
