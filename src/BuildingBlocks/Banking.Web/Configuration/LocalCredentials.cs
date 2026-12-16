using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Banking.Web.Configuration;

/// <summary>
/// The repository holds working passwords for a developer's machine: <c>banking</c>/<c>banking</c>,
/// <c>banking_app</c>/<c>banking_app</c>. Outside Development the application does not start with one of them, or a
/// forgotten setting would put the bank on the internet with a password anybody can read on GitHub.
/// <para>They all follow one rule, a password that is the user's name, so that is what is refused.</para>
/// </summary>
public static class LocalCredentials
{
    private static readonly string[] UserKeys = ["Username", "User Name", "User ID", "User"];

    private static readonly string[] PasswordKeys = ["Password", "PWD"];

    public static void RefuseLocalCredentials(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Environment.IsDevelopment())
        {
            return;
        }

        foreach (var connection in builder.Configuration.GetSection("ConnectionStrings").GetChildren())
        {
            // The message names the setting, never the value.
            if (connection.Value is { } value && HasUserNameAsPassword(value))
            {
                throw new InvalidOperationException($"{connection.Path} has a password that is the user's name, as on a developer's machine. Set a real one; only Development accepts it.");
            }
        }
    }

    internal static bool HasUserNameAsPassword(string connectionString)
    {
        var (user, password) = Uri.TryCreate(connectionString, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? FromUri(uri)
            : FromPairs(connectionString);

        return password is not null && string.Equals(user, password, StringComparison.OrdinalIgnoreCase);
    }

    private static (string? User, string? Password) FromUri(Uri uri)
    {
        var parts = uri.UserInfo.Split(':', 2);
        return (Uri.UnescapeDataString(parts[0]), parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : null);
    }

    private static (string? User, string? Password) FromPairs(string connectionString)
    {
        var pairs = new DbConnectionStringBuilder();
        try
        {
            pairs.ConnectionString = connectionString;
        }
        catch (ArgumentException)
        {
            // Not name=value pairs, such as Valkey's "host:6379": no user and no password in it.
            return (null, null);
        }

        return (Find(UserKeys), Find(PasswordKeys));

        string? Find(string[] keys) => keys.Select(key => pairs.TryGetValue(key, out var value) ? value.ToString() : null).FirstOrDefault(value => value is not null);
    }
}
