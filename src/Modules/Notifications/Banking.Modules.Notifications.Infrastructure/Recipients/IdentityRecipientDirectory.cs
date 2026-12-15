using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Notifications.Application.Abstractions;

namespace Banking.Modules.Notifications.Infrastructure.Recipients;

/// <summary>
/// Asks Identity for a user's address each time an e-mail is about to go out (faz-6-kararlar §7). Nothing is kept: the
/// address lives in Identity alone, and a changed address is used from the next e-mail on. The request carries this
/// service's own token (<see cref="ServiceTokenHandler"/>).
/// </summary>
/// <remarks>
/// Like the mail server, Identity is a dependency that can be down for everyone or wrong about one notification:
/// <list type="bullet">
/// <item>Identity cannot be reached, is slow, refuses this service, or answers with an error: it would be so for every
/// notification. <see cref="DeliveryUnavailableException"/>: nothing is counted, sending waits.</item>
/// <item>The user does not exist (404): no later attempt will find them. <see cref="DeliveryRefusedException"/>: counted,
/// and set aside for a person after the last attempt.</item>
/// </list>
/// </remarks>
internal sealed class IdentityRecipientDirectory(HttpClient http) : IRecipientDirectory
{
    public async Task<string> EmailOfAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(new Uri(IdentityInternalApi.ContactPath(userId), UriKind.Relative), cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new DeliveryRefusedException("RecipientUnknown 404");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new DeliveryUnavailableException($"Identity answered {(int)response.StatusCode} when asked for an address.");
            }

            var contact = await response.Content.ReadFromJsonAsync<UserContact>(cancellationToken);
            return contact is { Email.Length: > 0 }
                ? contact.Email
                : throw new DeliveryUnavailableException("Identity's answer had no address in it.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException
                                          && !cancellationToken.IsCancellationRequested)
        {
            // Unreachable, timed out (HttpClient says so with a TaskCanceledException), no token, or an answer that is
            // not what Identity answers: nothing here is about this one user.
            throw new DeliveryUnavailableException("Identity cannot be asked for addresses at the moment.", exception);
        }
    }
}
