using Banking.Modules.Notifications.Application.Abstractions;

namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>
/// Stands in until 6.3, when the address is asked from Identity: an address made of the user's id, enough to see in
/// Mailpit whose e-mail it is. The domain ends in <c>.invalid</c>, which RFC 2606 reserves to never exist: pointed at a
/// real mail server by mistake, these e-mails reach nobody.
/// </summary>
internal sealed class PlaceholderRecipientDirectory : IRecipientDirectory
{
    public Task<string> EmailOfAsync(Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult($"{userId:N}@customers.banking.invalid");
}
