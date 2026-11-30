using System.ComponentModel.DataAnnotations;
using Banking.Modules.Notifications.Application;
using Banking.Web.Authentication;
using Banking.Web.Errors;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Modules.Notifications.Presentation;

[ApiController]
[Route("notifications")]
public sealed class NotificationsController(ISender sender) : ControllerBase
{
    /// <summary>The caller's own notifications, newest first, a page at a time.</summary>
    [HttpGet]
    [ProducesResponseType<NotificationListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> List(
        [FromQuery, Range(1, ListNotificationsQuery.MaxLimit)] int limit = ListNotificationsQuery.DefaultLimit,
        [FromQuery] string? after = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.Send(new ListNotificationsQuery(User.GetUserId(), limit, after), cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : this.Problem(result.Error!);
    }
}
