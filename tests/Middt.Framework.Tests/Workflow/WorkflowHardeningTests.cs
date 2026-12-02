using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Middt.Framework.Common.Model.Data;
using Middt.Framework.Model.Enumerations;
using Middt.Framework.Workflow;
using Middt.Framework.Workflow.Definitions;
using Middt.Framework.Workflow.DependencyInjection;
using Middt.Framework.Workflow.Persistence;
using Middt.Framework.Workflow.Runtime;
using Middt.Framework.Workflow.Tasks;

namespace Middt.Framework.Tests.Workflow;

/// <summary>
/// Access rules that must hold on every path: the cross-workflow data query, task assignment, queued transitions,
/// task-selected transitions, event streams and the identifiers that reach generated SQL.
/// </summary>
public sealed class WorkflowHardeningTests
{
    private const string Base = "api/workflows";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string OwnedWorkflow = """
        {
          "key": "owned",
          "instanceAccess": { "mode": "owner", "supervisorRoles": [ "manager" ] },
          "start": { "key": "start", "target": "open" },
          "states": [
            { "key": "open", "transitions": [ { "key": "close", "target": "closed" } ] },
            { "key": "closed", "type": "Finish" }
          ]
        }
        """;

    private const string RestrictedWorkflow = """
        {
          "key": "restricted",
          "roles": [ "auditor" ],
          "start": { "key": "start", "target": "open" },
          "states": [ { "key": "open", "transitions": [ { "key": "close", "target": "closed" } ] }, { "key": "closed", "type": "Finish" } ]
        }
        """;

    private static ClaimsPrincipal Principal(string name, params string[] roles) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), .. roles.Select(r => new Claim(ClaimTypes.Role, r))], "Test"));

    private static async Task<T> QueryAsync<T>(WorkflowTestHost host, Func<WorkflowInstanceDataQuery, Task<T>> action)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<WorkflowInstanceDataQuery>());
    }

    // ───────────────────────────── cross-workflow data query ─────────────────────────────

    [Fact]
    public async Task Cross_workflow_entity_applies_roles_and_owner_access_to_lookups_lists_and_counts()
    {
        await using var host = await WorkflowTestHost.StartAsync([OwnedWorkflow, RestrictedWorkflow]);
        var alice = await host.StartInstanceAsync("owned", new { secret = "alice-data" }, key: "OWN-A", user: WorkflowTestHost.User("alice"));
        var bob = await host.StartInstanceAsync("owned", new { secret = "bob-data" }, key: "OWN-B", user: WorkflowTestHost.User("bob"));
        var restricted = await host.StartInstanceAsync("restricted", new { secret = "audit-data" }, key: "RES-1", user: WorkflowTestHost.User("carol", "auditor"));

        // by id and by business key: other users' rows and rows of workflows the caller has no role for do not exist
        foreach (var id in new[] { bob.Id.ToString(), "OWN-B", restricted.Id.ToString(), "RES-1" })
        {
            var foreign = await QueryAsync(host, q => q.GetByIdAsync("WorkflowInstance", id, Principal("alice"), Ct));
            foreign.Result.Should().Be(ResultEnum.Error, $"'{id}' is not readable by alice");
            foreign.Data.Should().BeNull();
        }

        var own = await QueryAsync(host, q => q.GetByIdAsync("WorkflowInstance", alice.Id.ToString(), Principal("alice"), Ct));
        own.Result.Should().Be(ResultEnum.Success);

        // lists: the total must not count rows the caller cannot read
        var all = await QueryAsync(host, q => q.GetAllAsync("WorkflowInstance", Principal("alice"), Ct));
        all.Count.Should().Be(1);
        all.Data!.Should().ContainSingle().Which["id"]!.ToString().Should().Be(alice.Id.ToString());

        var page = await QueryAsync(host, q => q.GetItemsAsync("WorkflowInstance", new JsonObject(), Principal("alice"), Ct));
        page.Count.Should().Be(1);

        // a supervisor of "owned" sees both owned rows, still not the role-restricted workflow
        var manager = await QueryAsync(host, q => q.GetAllAsync("WorkflowInstance", Principal("mia", "manager"), Ct));
        manager.Count.Should().Be(2);
        manager.Data!.Select(d => d["id"]!.ToString()).Should().BeEquivalentTo([alice.Id.ToString(), bob.Id.ToString()]);
    }

    [Fact]
    public async Task Cross_workflow_entity_refuses_data_filters_because_no_schema_says_what_is_masked()
    {
        await using var host = await WorkflowTestHost.StartAsync([OwnedWorkflow]);
        await host.StartInstanceAsync("owned", new { secret = "alice-data" }, user: WorkflowTestHost.User("alice"));

        var request = new JsonObject { ["requestModel"] = new JsonObject { ["secret"] = "alice" } };
        var result = await QueryAsync(host, q => q.GetItemsAsync("WorkflowInstance", request, Principal("mia", "manager"), Ct));

        result.Result.Should().Be(ResultEnum.Error);
        result.Count.Should().Be(0, "a count would turn the filter into a search oracle");
    }

    // ───────────────────────────── assignment ─────────────────────────────

    private const string ClaimWorkflow = """
        {
          "key": "claims",
          "start": { "key": "start", "target": "review" },
          "states": [
            { "key": "review", "transitions": [
                { "key": "note", "target": "$self" },
                { "key": "approve", "target": "done", "roles": [ "manager" ] },
                { "key": "finish", "target": "done", "roles": [ "$assignee" ] } ] },
            { "key": "done", "type": "Finish" }
          ]
        }
        """;

    [Fact]
    public async Task Claiming_a_task_does_not_grant_the_roles_of_its_transitions()
    {
        await using var host = await WorkflowTestHost.StartAsync([ClaimWorkflow]);
        var alice = WorkflowTestHost.User("alice");
        var instance = await host.StartInstanceAsync("claims", user: alice);

        var claimed = await host.WithEngineAsync(e => e.ClaimAsync("claims", instance.Id, alice, Ct));
        claimed.AssignedTo.Should().Be("alice");

        var approve = () => host.TransitionAsync(instance.Id, "approve", user: alice);
        await approve.Should().ThrowAsync<WorkflowForbiddenException>("'approve' needs the manager role, whoever holds the task");
        (await host.RowAsync(instance.Id)).State.Should().Be("review");

        // transitions without roles and transitions for "$assignee" stay available to the holder
        (await host.TransitionAsync(instance.Id, "note", user: alice)).State.Should().Be("review");
        (await host.TransitionAsync(instance.Id, "finish", user: alice)).State.Should().Be("done");
    }

    // ───────────────────────────── queued transitions ─────────────────────────────

    private const string SameKeyWorkflow = """
        {
          "key": "queued",
          "start": { "key": "start", "target": "first" },
          "states": [
            { "key": "first", "transitions": [ { "key": "go", "target": "second", "roles": [ "clerk" ] } ] },
            { "key": "second", "transitions": [ { "key": "go", "target": "third", "roles": [ "manager" ] } ] },
            { "key": "third", "type": "Finish" }
          ]
        }
        """;

    [Fact]
    public async Task Queued_transition_does_not_run_the_same_key_of_a_later_state()
    {
        await using var host = await WorkflowTestHost.StartAsync([SameKeyWorkflow]);
        var clerk = WorkflowTestHost.User("carl", "clerk");
        var instance = await host.StartInstanceAsync("queued", user: clerk);

        // both requests were authorised for "go" of the first state only
        await host.TransitionAsync(instance.Id, "go", user: clerk, runAsync: true);
        await host.TransitionAsync(instance.Id, "go", user: clerk, runAsync: true);
        await host.RunJobsAsync();
        await host.RunJobsAsync();

        (await host.RowAsync(instance.Id)).State.Should().Be("second", "the manager-only 'go' of the second state must not run for the clerk's request");
        (await host.JobsAsync(instance.Id)).Should().NotContain(j => j.Kind == WorkflowJobKind.Transition);
    }

    // ───────────────────────────── deferred work keeps its caller ─────────────────────────────

    private sealed class WhoAmITask : IWorkflowTask
    {
        public Task ExecuteAsync(WorkflowTaskContext context, CancellationToken cancellationToken)
        {
            var user = context.Scope.User;
            context.Data[context.Config["into"]!.GetValue<string>()] = new JsonObject
            {
                ["name"] = user.Name,
                ["isSystem"] = user.IsSystem,
                ["isClerk"] = user.IsInRole("clerk"),
                ["isManager"] = user.IsInRole("manager"),
            };
            return Task.CompletedTask;
        }
    }

    private const string DeferredWorkflow = """
        {
          "key": "deferred",
          "start": { "key": "start", "target": "first" },
          "states": [
            { "key": "first", "transitions": [
                { "key": "go", "target": "second", "onExecute": [ { "task": "whoami", "config": { "into": "queued" } } ] } ] },
            { "key": "second",
              "onEntry": [ { "task": "whoami", "key": "bg", "background": true, "config": { "into": "background" } } ],
              "transitions": [ { "key": "close", "target": "done" } ] },
            { "key": "done", "type": "Finish" }
          ]
        }
        """;

    [Fact]
    public async Task Queued_transitions_and_background_tasks_run_as_the_requesting_user_not_as_the_system()
    {
        await using var host = await WorkflowTestHost.StartAsync([DeferredWorkflow], o => o.AddTask<WhoAmITask>("whoami"));
        var clerk = WorkflowTestHost.User("carl", "clerk");
        var instance = await host.StartInstanceAsync("deferred", user: clerk);

        await host.TransitionAsync(instance.Id, "go", user: clerk, runAsync: true);
        await host.RunJobsAsync();
        await host.RunJobsAsync();

        var row = await host.RowAsync(instance.Id);
        row.State.Should().Be("second");
        var data = JsonNode.Parse(row.Data)!.AsObject();
        foreach (var path in new[] { "queued", "background" })
        {
            var who = data[path]!.AsObject();
            who["name"]!.GetValue<string>().Should().Be("carl", $"'{path}' work belongs to the requesting user");
            who["isSystem"]!.GetValue<bool>().Should().BeFalse($"'{path}' work must not pass every role check");
            who["isClerk"]!.GetValue<bool>().Should().BeTrue();
            who["isManager"]!.GetValue<bool>().Should().BeFalse();
        }
    }

    // ───────────────────────────── agent runs and masked fields ─────────────────────────────

    private const string MaskedWorkflow = """
        {
          "key": "masked",
          "dataSchema": { "type": "object", "properties": {
              "name": { "type": "string" },
              "riskNote": { "type": "string", "x-roles": [ "auditor" ] } } },
          "start": { "key": "start", "target": "open" },
          "states": [ { "key": "open", "type": "Finish" } ]
        }
        """;

    [Fact]
    public async Task Agent_run_payloads_are_withheld_from_callers_the_schema_hides_fields_from()
    {
        await using var host = await WorkflowTestHost.StartAsync([MaskedWorkflow]);
        var definition = host.Services.GetRequiredService<WorkflowRegistry>().GetLatest("masked");
        var runs = new List<Middt.Framework.Model.Workflow.WorkflowAgentRunModel>
        {
            new()
            {
                AgentName = "risk-agent",
                TaskKey = "assess",
                Output = JsonNode.Parse("""{ "summary": "riskNote says fraud" }"""),
                ToolCallCount = 1,
                ToolCalls =
                [
                    new()
                    {
                        Name = "lookup",
                        Arguments = JsonNode.Parse("""{ "riskNote": "fraud" }"""),
                        Result = JsonNode.Parse("""{ "score": 9 }"""),
                    },
                ],
            },
        };

        var forClerk = WorkflowEngine.VisibleAgentRuns(runs, definition, WorkflowTestHost.User("carl", "clerk"))!;
        var forAuditor = WorkflowEngine.VisibleAgentRuns(runs, definition, WorkflowTestHost.User("ann", "auditor"))!;

        forClerk.Should().ContainSingle();
        forClerk[0].AgentName.Should().Be("risk-agent");
        forClerk[0].Output.Should().BeNull();
        forClerk[0].ToolCalls.Should().ContainSingle().Which.Should().Match<Middt.Framework.Model.Workflow.WorkflowAgentToolCallModel>(
            c => c.Name == "lookup" && c.Arguments == null && c.Result == null);
        runs[0].Output.Should().NotBeNull("the stored runs are not modified");

        forAuditor.Should().BeSameAs(runs, "a caller who sees every field sees the runs as they are");
    }

    // ───────────────────────────── task-selected transitions ─────────────────────────────

    private sealed class SelectTransitionTask : IWorkflowTask
    {
        public Task ExecuteAsync(WorkflowTaskContext context, CancellationToken cancellationToken)
        {
            context.SelectTransition?.Invoke(context.Config["transition"]!.GetValue<string>());
            return Task.CompletedTask;
        }
    }

    private static string RoutingWorkflow(string selected) => $$"""
        {
          "key": "routing",
          "start": { "key": "start", "target": "decide" },
          "states": [
            { "key": "decide",
              "onEntry": [ { "task": "select", "config": { "transition": "{{selected}}" } } ],
              "transitions": [
                { "key": "approve", "target": "approved", "roles": [ "manager" ] },
                { "key": "auto-approve", "target": "approved", "trigger": "Automatic", "rule": "data.never == true" },
                { "key": "to-review", "target": "review", "trigger": "Automatic", "default": true } ] },
            { "key": "review", "transitions": [ { "key": "close", "target": "approved" } ] },
            { "key": "approved", "type": "Finish" }
          ]
        }
        """;

    [Fact]
    public async Task A_task_cannot_select_a_manual_transition_as_an_automatic_hop()
    {
        await using var host = await WorkflowTestHost.StartAsync([RoutingWorkflow("approve")], o => o.AddTask<SelectTransitionTask>("select"));

        var instance = await host.StartInstanceAsync("routing", user: WorkflowTestHost.User("alice"));

        instance.State.Should().Be("review", "the manager-only manual transition is not a routing option; the normal automatic rules apply");
    }

    [Fact]
    public async Task A_task_can_still_select_among_the_automatic_transitions()
    {
        await using var host = await WorkflowTestHost.StartAsync([RoutingWorkflow("auto-approve")], o => o.AddTask<SelectTransitionTask>("select"));

        var instance = await host.StartInstanceAsync("routing", user: WorkflowTestHost.User("alice"));

        instance.State.Should().Be("approved");
    }

    // ───────────────────────────── event streams ─────────────────────────────

    [Fact]
    public async Task Instance_event_stream_of_a_foreign_owner_only_instance_answers_404()
    {
        await using var host = await WorkflowTestHost.StartAsync([OwnedWorkflow]);
        var alice = await host.StartInstanceAsync("owned", user: WorkflowTestHost.User("alice"));

        using var request = host.Request(HttpMethod.Get, $"{Base}/owned/instances/{alice.Id}/events", null, "bob");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Engine_reports_instance_access_for_event_filtering()
    {
        await using var host = await WorkflowTestHost.StartAsync([OwnedWorkflow]);
        var alice = await host.StartInstanceAsync("owned", user: WorkflowTestHost.User("alice"));

        (await host.WithEngineAsync(e => e.CanAccessAsync(alice.Id, null, WorkflowTestHost.User("alice"), Ct))).Should().BeTrue();
        (await host.WithEngineAsync(e => e.CanAccessAsync(alice.Id, null, WorkflowTestHost.User("mia", "manager"), Ct))).Should().BeTrue();
        (await host.WithEngineAsync(e => e.CanAccessAsync(alice.Id, null, WorkflowTestHost.User("bob"), Ct))).Should().BeFalse();
        (await host.WithEngineAsync(e => e.CanAccessAsync(Guid.NewGuid(), null, WorkflowTestHost.User("alice"), Ct))).Should().BeFalse();
    }

    // ───────────────────────────── identifiers in generated SQL ─────────────────────────────

    private static List<string> ValidationErrors(string definition)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMiddtWorkflow(o =>
        {
            o.UseDbContext(db => db.UseSqlite("DataSource=:memory:"));
            o.EnableJobProcessor = false;
            o.AddDefinition(definition, "definition.json");
        });
        using var provider = services.BuildServiceProvider();
        try
        {
            provider.GetRequiredService<WorkflowRegistry>().EnsureLoaded();
            return [];
        }
        catch (WorkflowDefinitionException ex)
        {
            return [.. ex.Errors];
        }
    }

    [Theory]
    [InlineData("bad'key")]
    [InlineData("bad key")]
    [InlineData("bad$$key")]
    [InlineData("-leading")]
    [InlineData("semi;colon")]
    public void Workflow_keys_with_characters_outside_the_closed_set_are_rejected(string key)
    {
        var definition = $$"""
            { "key": "{{key}}", "start": { "key": "start", "target": "open" }, "states": [ { "key": "open", "type": "Finish" } ] }
            """;

        ValidationErrors(definition).Should().Contain(e => e.Contains("key must start with a letter or digit", StringComparison.Ordinal));
    }

    [Fact]
    public void Indexed_data_properties_must_be_plain_identifiers()
    {
        const string definition = """
            { "key": "indexed",
              "dataSchema": { "type": "object", "properties": {
                  "amount": { "type": "number", "x-index": true },
                  "x'))); DROP TABLE t; --": { "type": "string", "x-index": true } } },
              "start": { "key": "start", "target": "open" }, "states": [ { "key": "open", "type": "Finish" } ] }
            """;

        var errors = ValidationErrors(definition);

        errors.Should().ContainSingle(e => e.Contains("x-index", StringComparison.Ordinal))
            .Which.Should().Contain("DROP TABLE");
    }

    [Theory]
    [InlineData("customer-onboarding", "CustomerOnboarding")]
    [InlineData("a'); DROP TABLE x; --", "ADROPTABLEx")]
    [InlineData("$$", "Default")]
    [InlineData("ödeme-akışı", "DemeAk")]
    public void Partition_suffix_keeps_ascii_letters_and_digits_only(string key, string expected) =>
        WorkflowPartitionManager.PartitionSuffix(key).Should().Be(expected);
}
