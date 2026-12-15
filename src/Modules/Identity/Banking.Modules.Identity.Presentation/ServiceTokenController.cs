using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using Banking.Modules.Identity.Application;
using Banking.Modules.Identity.Contracts;
using Banking.SharedKernel;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Modules.Identity.Presentation;

/// <summary>
/// The OAuth 2.0 token endpoint, for the client credentials grant only (RFC 6749 §4.4). Answers in OAuth's own format,
/// not as problem details: any OAuth client library reads <c>access_token</c> and <c>error</c> from here.
/// </summary>
/// <remarks>
/// Anonymous for the bearer schemes: the caller authenticates with its client id and secret in a Basic header. Under
/// <c>/internal</c>, which the gateway never forwards (6.5).
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route(IdentityInternalApi.TokenPath)]
public sealed class ServiceTokenController(ISender sender) : ControllerBase
{
    [HttpPost]
    [Consumes("application/x-www-form-urlencoded")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<ServiceTokenDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<OAuthErrorDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<OAuthErrorDto>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Issue(
        [FromForm(Name = "grant_type")] string? grantType,
        [FromForm(Name = "scope")] string? scope,
        CancellationToken cancellationToken)
    {
        if (!TryReadClient(Request.Headers.Authorization, out var clientId, out var clientSecret))
        {
            return InvalidClient();
        }

        var result = await sender.Send(new IssueServiceTokenCommand(clientId, clientSecret, grantType, scope), cancellationToken);
        if (result.IsFailure)
        {
            // The module's error codes end in OAuth's: auth.invalid_client is invalid_client, and so on.
            var error = result.Error!;
            var code = error.Code[(error.Code.IndexOf('.', StringComparison.Ordinal) + 1)..];
            return error.Type == ErrorType.Unauthorized ? InvalidClient() : Error(StatusCodes.Status400BadRequest, code);
        }

        var issued = result.Value;
        return Ok(new ServiceTokenDto(issued.AccessToken, "Bearer", (int)issued.Lifetime.TotalSeconds, string.Join(' ', issued.Scopes)));
    }

    /// <summary>
    /// <c>Authorization: Basic base64(id:secret)</c>, where id and secret are each form-url-encoded first (RFC 6749
    /// §2.3.1): a secret may hold a colon, and the colon between the two must stay the only one.
    /// </summary>
    private static bool TryReadClient(string? header, out string clientId, out string clientSecret)
    {
        (clientId, clientSecret) = (string.Empty, string.Empty);
        if (!AuthenticationHeaderValue.TryParse(header, out var authorization)
            || !string.Equals(authorization.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || authorization.Parameter is null)
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Parameter));
        }
        catch (FormatException)
        {
            return false;
        }

        var colon = decoded.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return false;
        }

        // An empty secret needs no check of its own: it matches no hash, and gets the same invalid_client as a wrong one.
        clientId = WebUtility.UrlDecode(decoded[..colon]);
        clientSecret = WebUtility.UrlDecode(decoded[(colon + 1)..]);
        return true;
    }

    /// <summary>401 with a Basic challenge, as RFC 6749 §5.2 asks of a client that authenticated with a header.</summary>
    private JsonResult InvalidClient()
    {
        Response.Headers.WWWAuthenticate = "Basic realm=\"banking-internal\"";
        return Error(StatusCodes.Status401Unauthorized, "invalid_client");
    }

    private static JsonResult Error(int status, string error) => new(new OAuthErrorDto(error)) { StatusCode = status };
}

/// <summary>A successful token response (RFC 6749 §5.1).</summary>
public sealed record ServiceTokenDto(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string Scope);

/// <summary>A refused token request (RFC 6749 §5.2). The code only: what exactly was wrong is not the caller's business.</summary>
public sealed record OAuthErrorDto([property: JsonPropertyName("error")] string Error);
