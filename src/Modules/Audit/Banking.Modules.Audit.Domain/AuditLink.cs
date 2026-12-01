namespace Banking.Modules.Audit.Domain;

/// <summary>What <see cref="AuditChain.Check"/> found at one record.</summary>
public enum AuditLink
{
    /// <summary>The record is the one its hash was made for, and it follows the record before it.</summary>
    Intact,

    /// <summary>
    /// The record has no hash. Before the first linked record this is a record from before the chain existed; after it,
    /// a record that was slipped in past the application.
    /// </summary>
    Unsealed,

    /// <summary>
    /// The record names another record as the one before it: a record in between was removed, or this one was slipped in
    /// or moved.
    /// </summary>
    Broken,

    /// <summary>The record no longer matches its hash: it was changed, or its hash was not made with the chain's key.</summary>
    Altered,
}
