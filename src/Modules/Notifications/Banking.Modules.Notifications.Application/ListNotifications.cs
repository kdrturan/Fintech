using Banking.Modules.Notifications.Application.Abstractions;
using Banking.SharedKernel;
using MediatR;

namespace Banking.Modules.Notifications.Application;

/// <param name="UserId">Who asks, from the access token: the only notifications they can get are their own.</param>
/// <param name="Limit">At most this many notifications, from 1 to <see cref="MaxLimit"/>.</param>
/// <param name="After">The previous page's <see cref="NotificationListResponse.NextCursor"/>, or null for the first page.</param>
public sealed record ListNotificationsQuery(Guid UserId, int Limit, string? After) : IRequest<Result<NotificationListResponse>>
{
    public const int DefaultLimit = 20;

    public const int MaxLimit = 100;
}

/// <param name="Items">Newest first.</param>
/// <param name="NextCursor">What to send as <c>after</c> for the next page; null when this is the last one.</param>
public sealed record NotificationListResponse(IReadOnlyList<NotificationResponse> Items, string? NextCursor);

/// <param name="Id">The notification.</param>
/// <param name="Kind">Such as <c>MoneyIn</c>; a client can pick an icon from it without reading the text.</param>
/// <param name="Text">What the user was told, in Turkish.</param>
/// <param name="CreatedAt">When it was stored. The order of the list, not this, says which came first.</param>
public sealed record NotificationResponse(Guid Id, string Kind, string Text, DateTimeOffset CreatedAt);

public sealed class ListNotificationsHandler(INotificationReader notifications)
    : IRequestHandler<ListNotificationsQuery, Result<NotificationListResponse>>
{
    public async Task<Result<NotificationListResponse>> Handle(ListNotificationsQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        long? before = null;
        if (request.After is not null)
        {
            if (!NotificationCursor.TryDecode(request.After, out var position))
            {
                return NotificationCursor.Invalid;
            }

            before = position;
        }

        // The user is part of the question, so someone else's cursor only moves through the caller's own list.
        // One more than asked for: it is not returned, it only tells whether there is a next page.
        var found = await notifications.ListAsync(request.UserId, before, request.Limit + 1, cancellationToken);
        var page = found.Take(request.Limit).ToList();
        var nextCursor = found.Count > request.Limit ? NotificationCursor.Encode(page[^1].Position) : null;

        return new NotificationListResponse(
            [.. page.Select(notification => new NotificationResponse(notification.Id, notification.Kind.ToString(), notification.Text, notification.CreatedAt))],
            nextCursor);
    }
}
