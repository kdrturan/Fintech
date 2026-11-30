using System.Globalization;

namespace Banking.Modules.Audit.Domain;

/// <summary>
/// What an audit record is about, as one searchable value: <c>account:{id}</c>, <c>transfer:{id}</c>,
/// <c>session:{id}</c>, <c>user:{id}</c>. "Everything that happened to this account" is then one equality.
/// </summary>
public static class AuditSubject
{
    public static string Account(Guid id) => Of("account", id);

    public static string Transfer(Guid id) => Of("transfer", id);

    public static string Session(Guid id) => Of("session", id);

    public static string User(Guid id) => Of("user", id);

    private static string Of(string kind, Guid id) =>
        id == Guid.Empty
            ? throw new ArgumentException($"A {kind} with an empty id cannot be audited.", nameof(id))
            : string.Create(CultureInfo.InvariantCulture, $"{kind}:{id}");
}
