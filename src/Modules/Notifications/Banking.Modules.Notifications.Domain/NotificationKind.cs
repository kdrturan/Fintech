namespace Banking.Modules.Notifications.Domain;

/// <summary>What a notification is about. Stored as text, so the values may be reordered but never renamed.</summary>
public enum NotificationKind
{
    /// <summary>Money came into one of the user's accounts.</summary>
    MoneyIn,

    /// <summary>Money left one of the user's accounts.</summary>
    MoneyOut,

    /// <summary>A transfer the user asked for was rejected; no money moved.</summary>
    TransferFailed,

    /// <summary>One of the user's sessions was closed because its refresh token was used twice.</summary>
    SessionRevoked,
}
