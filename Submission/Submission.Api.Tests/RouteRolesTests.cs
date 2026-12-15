using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Submission.Api.Controllers;
using Xunit;

namespace Submission.Api.Tests;

/// <summary>Every route needs a role, except the few that are public on purpose.</summary>
public class RouteRolesTests
{
    private static readonly HashSet<string> Public = new() { "HealthCheckController.CheckHealth", "TaskServiceApiController.GetServiceInfo", "FederatedKeysController.Jwks" };

    [Fact]
    public void Every_route_needs_a_role_except_the_public_ones()
    {
        var open = typeof(HealthCheckController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null)
                .Select(m => (Name: $"{t.Name}.{m.Name}", Roles: NeedsRole(t, m))))
            .Where(r => !r.Roles && !Public.Contains(r.Name))
            .Select(r => r.Name)
            .OrderBy(n => n)
            .ToList();

        Assert.True(open.Count == 0, "Routes without a role: " + string.Join(", ", open));
    }

    // A route needs a role when it is not anonymous and the route or its controller names roles or a policy.
    private static bool NeedsRole(Type controller, MethodInfo route)
    {
        if (route.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            return false;
        return route.GetCustomAttributes<AuthorizeAttribute>().Concat(controller.GetCustomAttributes<AuthorizeAttribute>(true))
            .Any(a => !string.IsNullOrEmpty(a.Roles) || !string.IsNullOrEmpty(a.Policy));
    }
}
