using Banking.Modules.Identity.Application;
using Banking.Modules.Identity.Contracts;
using Banking.Web.Authentication;
using Banking.Web.Errors;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Banking.Modules.Identity.Presentation;

/// <summary>
/// What services may ask about users, in their own name (<see cref="IdentityInternalApi"/>). A user's token is refused
/// here, even the user's own: these answers are for the bank's services, not for people.
/// </summary>
[ApiController]
[Route("internal/users")]
public sealed class InternalUsersController(ISender sender) : ControllerBase
{
    /// <summary>
    /// The address to write to. Not rate limited: Notifications asks once for every e-mail it sends, and a campaign
    /// sends thousands. Only a service holding the scope gets past the token check.
    /// </summary>
    [HttpGet("{userId:guid}/contact")]
    [ServiceScope(IdentityInternalApi.ReadContactScope)]
    [DisableRateLimiting]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<UserContact>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Contact(Guid userId, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetUserContactQuery(userId), cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : this.Problem(result.Error!);
    }
}
