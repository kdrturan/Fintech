namespace Banking.Modules.Identity.Contracts;

/// <summary>
/// Published when someone tries to sign in as an existing user and is refused. A sign-in with an unknown e-mail
/// address is not announced: there is no user to name, only an address someone typed, which is personal data
/// (KVKK). Rate limiting will deal with those (phase 5). See <see cref="UserRegistered"/> for the rules of a contract.
/// </summary>
/// <param name="UserId">The user whose sign-in was refused.</param>
/// <param name="Reason">
/// The error code the caller got: <c>auth.invalid_credentials</c> for a wrong password, <c>auth.locked_out</c>
/// once the user is locked out, also for the attempt that locked them out.
/// </param>
public sealed record SignInFailed(Guid UserId, string Reason)
{
    public const string EventType = "identity.sign_in_failed.v1";
}
