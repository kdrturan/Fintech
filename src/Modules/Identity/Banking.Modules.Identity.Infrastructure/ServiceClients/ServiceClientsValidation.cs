using System.Globalization;
using Banking.Modules.Identity.Contracts;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Identity.Infrastructure.ServiceClients;

/// <summary>
/// Checks the <c>ServiceClients</c> section when the application starts and names every client that is wrong. No
/// clients at all is allowed: then nobody gets a service token.
/// </summary>
internal sealed class ServiceClientsValidation : IValidateOptions<ServiceClientsOptions>
{
    private const int Sha256HexLength = 64;

    public ValidateOptionsResult Validate(string? name, ServiceClientsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        foreach (var (id, client) in options.Clients)
        {
            var section = string.Create(CultureInfo.InvariantCulture, $"{ServiceClientsOptions.SectionName}:{id}");

            if (client.SecretHashes.Count == 0)
            {
                failures.Add($"{section}:SecretHashes needs the SHA-256 of the client's secret. See the README.");
            }

            if (client.SecretHashes.Any(hash => !IsSha256Hex(hash)))
            {
                failures.Add($"{section}:SecretHashes must be SHA-256 hashes, {Sha256HexLength} hex characters each, never the secret itself.");
            }

            if (client.Scopes.Count == 0)
            {
                failures.Add($"{section}:Scopes must name at least one scope.");
            }

            if (client.Scopes.Except(IdentityInternalApi.Scopes, StringComparer.Ordinal).Any())
            {
                failures.Add($"{section}:Scopes may only name {string.Join(", ", IdentityInternalApi.Scopes)}.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsSha256Hex(string hash) => hash.Length == Sha256HexLength && hash.All(char.IsAsciiHexDigit);
}
