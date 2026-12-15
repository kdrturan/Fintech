using Microsoft.AspNetCore.Http.Features;

namespace Banking.Gateway;

/// <summary>
/// Drops the trace headers of requests from outside, so that every request starts a trace of the bank's own. A caller
/// who could send them would choose the trace id in our logs, mix its requests into another customer's trace, or switch
/// recording off for exactly the request we will want to see.
/// <para>
/// Why here and not in a middleware: ASP.NET Core and the OpenTelemetry SDK both read these headers when the request
/// begins, before the first middleware runs. The HTTP context is made before that.
/// </para>
/// </summary>
internal sealed class OwnTracesOnly(IServiceProvider services) : IHttpContextFactory
{
    private static readonly string[] TraceHeaders = ["traceparent", "tracestate", "baggage"];

    private readonly DefaultHttpContextFactory _factory = new(services);

    public HttpContext Create(IFeatureCollection featureCollection)
    {
        var headers = featureCollection.GetRequiredFeature<IHttpRequestFeature>().Headers;
        foreach (var name in TraceHeaders)
        {
            headers.Remove(name);
        }

        return _factory.Create(featureCollection);
    }

    public void Dispose(HttpContext httpContext) => _factory.Dispose(httpContext);
}
