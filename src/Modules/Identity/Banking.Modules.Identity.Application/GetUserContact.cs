using Banking.Modules.Identity.Application.Abstractions;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Domain;
using Banking.SharedKernel;
using MediatR;

namespace Banking.Modules.Identity.Application;

/// <summary>
/// A user's e-mail address, for a service that is about to write to them. Any user's: who may ask is decided by the
/// scope on the service's token, not by who the user is.
/// </summary>
public sealed record GetUserContactQuery(Guid UserId) : IRequest<Result<UserContact>>;

public sealed class GetUserContactHandler(IUserAccounts accounts) : IRequestHandler<GetUserContactQuery, Result<UserContact>>
{
    public async Task<Result<UserContact>> Handle(GetUserContactQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await accounts.FindAsync(request.UserId, cancellationToken);
        return profile is null ? IdentityErrors.UnknownUser : new UserContact(profile.Email);
    }
}
