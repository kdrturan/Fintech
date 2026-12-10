using Banking.Web.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Identity.Presentation;

/// <summary>
/// The public keys access tokens are signed with, for services that check tokens but must not be able to make them
/// (ADR 0038). Exactly the keys this API itself accepts: the signing key's first, then any added for a rotation.
/// </summary>
/// <remarks>
/// No MediatR request, unlike the other controllers: there is no use case here, only configuration made public.
/// Anyone may read it; public keys are meant to be public.
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route(".well-known/jwks.json")]
public sealed class JwksController(IOptions<JwtSettings> jwt) : ControllerBase
{
    [HttpGet]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any)]
    [ProducesResponseType<JsonWebKeySetDocument>(StatusCodes.Status200OK)]
    public JsonWebKeySetDocument Get() => JsonWebKeySetDocument.From(jwt.Value.LocalValidationKeys());
}
