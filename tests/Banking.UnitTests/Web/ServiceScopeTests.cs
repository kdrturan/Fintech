using System.Security.Claims;
using Banking.Web.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace Banking.UnitTests.Web;

/// <summary>What an endpoint marked <see cref="ServiceScopeAttribute"/> asks of the caller (6.3).</summary>
public sealed class ServiceScopeTests
{
    [Theory]
    [InlineData(new[] { "identity.contact.read" }, true)]
    [InlineData(new[] { "reports.read identity.contact.read" }, true)]
    [InlineData(new[] { "reports.read", "identity.contact.read" }, true)]
    [InlineData(new[] { "identity.contact.readall" }, false)]
    [InlineData(new[] { "identity.contact" }, false)]
    [InlineData(new[] { "IDENTITY.CONTACT.READ" }, false)]
    [InlineData(new string[0], false)]
    public async Task A_scope_is_met_only_by_that_exact_scope_among_the_callers(string[] claims, bool met)
    {
        var requirement = new ScopeRequirement("identity.contact.read");
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            claims.Select(value => new Claim(ServiceAuthentication.ScopeClaim, value)), ServiceAuthentication.Scheme));
        var context = new AuthorizationHandlerContext([requirement], caller, resource: null);

        await requirement.HandleAsync(context);

        context.HasSucceeded.ShouldBe(met);
    }

    [Fact]
    public void The_attribute_reads_the_token_with_the_service_scheme_only_and_asks_for_its_scope()
    {
        var attribute = new ServiceScopeAttribute("identity.contact.read");

        attribute.AuthenticationSchemes.ShouldBe(ServiceAuthentication.Scheme);
        attribute.GetRequirements().ShouldHaveSingleItem().ShouldBeOfType<ScopeRequirement>().Scope.ShouldBe("identity.contact.read");
    }
}
