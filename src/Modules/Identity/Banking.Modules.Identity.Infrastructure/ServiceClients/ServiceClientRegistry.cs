using System.Security.Cryptography;
using System.Text;
using Banking.Modules.Identity.Application.Abstractions;
using Banking.Modules.Identity.Domain;
using Banking.SharedKernel;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Identity.Infrastructure.ServiceClients;

/// <summary>Checks a client's secret against the hashes in <see cref="ServiceClientsOptions"/>.</summary>
internal sealed class ServiceClientRegistry(IOptions<ServiceClientsOptions> options) : IServiceClients
{
    public Result<ServiceClient> Authenticate(string clientId, string clientSecret)
    {
        ArgumentNullException.ThrowIfNull(clientSecret);

        if (!options.Value.Clients.TryGetValue(clientId, out var client))
        {
            return IdentityErrors.InvalidClient;
        }

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret));

        // Every hash is compared, and each comparison takes as long as the hash is: how long the answer takes says
        // nothing about how much of a guess was right.
        var matches = false;
        foreach (var hash in client.SecretHashes)
        {
            matches |= CryptographicOperations.FixedTimeEquals(presented, Convert.FromHexString(hash));
        }

        return matches ? new ServiceClient(clientId, [.. client.Scopes]) : IdentityErrors.InvalidClient;
    }
}
