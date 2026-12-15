namespace Banking.ArchitectureTests;

public sealed class DependencyRulesTests
{
    public static TheoryData<string> ComponentNames => new(Solution.Components.Select(component => component.Name));

    [Fact]
    public void Discovery_finds_the_production_assemblies()
    {
        Solution.Components.Select(component => component.Name).ShouldContain("Banking.Modules.Ledger.Domain");
        Solution.Components.Select(component => component.Name).ShouldContain("Banking.Api");
        Solution.Components.Select(component => component.Name).ShouldContain("Banking.Notifications.Service");
        Solution.Components.Select(component => component.Name).ShouldContain("Banking.Gateway");
    }

    [Fact]
    public void A_module_is_hosted_by_one_process_only()
    {
        var api = Solution.Find("Banking.Api");
        var service = Solution.Find("Banking.Notifications.Service");
        var ledger = Solution.Find("Banking.Modules.Ledger.Infrastructure");
        var notifications = Solution.Find("Banking.Modules.Notifications.Infrastructure");

        DependencyRules.IsAllowed(api, ledger).ShouldBeTrue();
        DependencyRules.IsAllowed(service, notifications).ShouldBeTrue();
        DependencyRules.IsAllowed(api, notifications).ShouldBeFalse();
        DependencyRules.IsAllowed(service, ledger).ShouldBeFalse();
    }

    [Fact]
    public void The_gateway_knows_no_module()
    {
        var gateway = Solution.Find("Banking.Gateway");

        Solution.Components.Where(component => component.Module is not null)
            .ShouldAllBe(component => !DependencyRules.IsAllowed(gateway, component));
    }

    [Theory]
    [MemberData(nameof(ComponentNames))]
    public void Component_depends_only_on_what_the_architecture_allows(string name)
    {
        var component = Solution.Find(name);

        var violations = component.Dependencies
            .Select(Solution.Find)
            .Where(dependency => !DependencyRules.IsAllowed(component, dependency))
            .Select(dependency => dependency.Name)
            .ToList();

        violations.ShouldBeEmpty($"{name} has forbidden dependencies");
    }
}
