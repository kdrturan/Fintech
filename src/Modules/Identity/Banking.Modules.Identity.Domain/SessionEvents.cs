namespace Banking.Modules.Identity.Domain;

/// <summary>
/// Something that happened to a session, recorded by the session itself. Internal to the module: persistence turns
/// these into integration events (Identity.Contracts) in the same transaction as the change.
/// </summary>
public interface ISessionEvent;

/// <summary>A user signed in, and this session began.</summary>
public sealed record SessionStartedEvent : ISessionEvent;

/// <summary>A refresh token of this session was used a second time, and the session revoked itself.</summary>
public sealed record SessionRevokedForReuseEvent : ISessionEvent;
