using System.Net;
using Middt.Framework.Tests.Workflow;

namespace Middt.Framework.Tests.Agents;

/// <summary>Agent definitions hold system prompts, internal endpoints and static request headers: reading needs the admin role too.</summary>
public sealed class AgentCatalogAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("api/agents")]
    [InlineData("api/agents/catalog")]
    public async Task Reading_the_agent_catalog_needs_an_administrator(string uri)
    {
        await using var host = await WorkflowTestHost.StartAsync([]);

        using var clerkRequest = host.Request(HttpMethod.Get, uri, null, "bob", "clerk", "manager");
        using var clerk = await host.Client.SendAsync(clerkRequest, Ct);
        clerk.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var adminRequest = host.Request(HttpMethod.Get, uri, null, "ada", "ui-admin");
        using var admin = await host.Client.SendAsync(adminRequest, Ct);
        admin.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
