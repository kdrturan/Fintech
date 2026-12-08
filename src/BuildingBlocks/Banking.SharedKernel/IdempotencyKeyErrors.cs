namespace Banking.SharedKernel;

/// <summary>
/// The one idempotency error a module can find on its own: an operation already done under a key, which the request
/// now asks to do differently. Shared so that a client sees the same code wherever the mismatch is caught.
/// </summary>
public static class IdempotencyKeyErrors
{
    public static Error Reused { get; } =
        new("idempotency.key_reused", "This Idempotency-Key was already used for a different request.");
}
