using Banking.SharedKernel;

namespace Banking.Modules.Identity.Domain;

public static class IdentityErrors
{
    /// <summary>
    /// The same answer for an unknown e-mail and a wrong password: a different answer would tell anyone which
    /// e-mail addresses have an account.
    /// </summary>
    public static Error InvalidCredentials { get; } =
        new("auth.invalid_credentials", "The e-mail address or the password is wrong.", ErrorType.Unauthorized);

    public static Error LockedOut { get; } =
        new("auth.locked_out", "Too many wrong passwords. Try again in 15 minutes.", ErrorType.Unauthorized);

    /// <summary>The same answer whether the token is unknown, expired, revoked or reused: a thief learns nothing from it.</summary>
    public static Error InvalidRefreshToken { get; } =
        new("auth.invalid_refresh_token", "The refresh token is not valid. Sign in again.", ErrorType.Unauthorized);

    public static Error EmailTaken { get; } =
        new("auth.email_taken", "An account with this e-mail address already exists.", ErrorType.Conflict);

    public static Error InvalidEmail { get; } =
        new("auth.invalid_email", "The e-mail address is not valid.", ErrorType.Validation);

    public static Error UserNotFound { get; } =
        new("auth.user_not_found", "The signed-in user no longer exists.", ErrorType.NotFound);

    /// <summary>Asked by a service, about any user: unlike <see cref="UserNotFound"/>, nobody is signed in.</summary>
    public static Error UnknownUser { get; } =
        new("auth.unknown_user", "There is no such user.", ErrorType.NotFound);

    /// <summary>
    /// A service client that is unknown or gave the wrong secret: the same answer for both. Client ids are not secret,
    /// but whoever guesses secrets should not learn which of the two was wrong.
    /// </summary>
    public static Error InvalidClient { get; } =
        new("auth.invalid_client", "The client is unknown, or its secret is wrong.", ErrorType.Unauthorized);

    // The service-token errors end in OAuth's own error codes (RFC 6749 §5.2): the token endpoint answers with them.
    public static Error InvalidScope { get; } =
        new("auth.invalid_scope", "The client asked for a scope it is not given.", ErrorType.Validation);

    public static Error InvalidRequest { get; } =
        new("auth.invalid_request", "The request names no grant type.", ErrorType.Validation);

    public static Error UnsupportedGrantType { get; } =
        new("auth.unsupported_grant_type", "Only the client credentials grant is supported.", ErrorType.Validation);

    public static Error PasswordTooWeak(string requirements) =>
        new("auth.password_too_weak", requirements, ErrorType.Validation);
}
