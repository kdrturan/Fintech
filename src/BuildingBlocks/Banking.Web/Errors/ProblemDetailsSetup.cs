using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Web.Errors;

/// <summary>
/// Problem details for every error, with an <c>errorCode</c> also on the ones the framework writes itself (ADR 0013).
/// A handler's error sets its own code (<see cref="ErrorResponses"/>). A 401 or 403 from the authorization middleware has
/// no handler behind it: it gets <c>auth.unauthenticated</c>, <c>auth.token_expired</c> or <c>auth.forbidden</c> here, so
/// a client knows whether to refresh its token, sign in again, or give up.
/// </summary>
public static class ProblemDetailsSetup
{
    public const string Unauthenticated = "auth.unauthenticated";

    public const string TokenExpired = "auth.token_expired";

    public const string Forbidden = "auth.forbidden";

    /// <summary>
    /// Where code that knows more than the status code, such as the token handler, leaves the <c>errorCode</c> for the
    /// problem response the framework will write.
    /// </summary>
    public const string ErrorCodeItem = "Banking.ErrorCode";

    public static IServiceCollection AddBankingProblemDetails(this IServiceCollection services)
    {
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            // Runs for every problem response, a handler's too: ErrorResponses sets the handler's own code right after
            // this, and that one wins.
            var code = context.HttpContext.Items[ErrorCodeItem] as string ?? context.ProblemDetails.Status switch
            {
                StatusCodes.Status401Unauthorized => Unauthenticated,
                StatusCodes.Status403Forbidden => Forbidden,
                _ => null,
            };

            if (code is not null)
            {
                context.ProblemDetails.Extensions[ErrorResponses.ErrorCodeKey] = code;
            }
        });

        return services;
    }
}
