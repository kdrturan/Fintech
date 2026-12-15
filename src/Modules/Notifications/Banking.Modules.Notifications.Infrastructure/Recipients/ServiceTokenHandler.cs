using System.Net;
using System.Net.Http.Headers;

namespace Banking.Modules.Notifications.Infrastructure.Recipients;

/// <summary>
/// Puts this service's token on every request to Identity. If Identity refuses a token that has not expired, it
/// fetches a new one and tries once more: Identity may have started signing with another key and stopped accepting
/// the old one. Refused twice, the answer stands.
/// </summary>
internal sealed class ServiceTokenHandler(ServiceTokenSource tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var token = await tokens.GetAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // A request without a body can be sent again as it is.
        response.Dispose();
        tokens.Forget(token);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(cancellationToken));
        return await base.SendAsync(request, cancellationToken);
    }
}
