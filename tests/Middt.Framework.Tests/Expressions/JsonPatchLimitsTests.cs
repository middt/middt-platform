using System.Text.Json.Nodes;
using Middt.Framework.Expressions;

namespace Middt.Framework.Tests.Expressions;

/// <summary>A client patch is small on the wire; what it produces must be bounded as well.</summary>
public sealed class JsonPatchLimitsTests
{
    private static JsonObject Op(string op, string path, string? from = null, JsonNode? value = null)
    {
        var operation = new JsonObject { ["op"] = op, ["path"] = path };
        if (from is not null)
        {
            operation["from"] = from;
        }

        if (op is "add" or "replace")
        {
            operation["value"] = value;
        }

        return operation;
    }

    [Fact]
    public void Copying_a_value_into_itself_again_and_again_is_stopped()
    {
        var document = new JsonObject { ["a"] = new JsonObject { ["x"] = new JsonArray(1, 2, 3, 4, 5, 6, 7, 8) } };
        var before = document.ToJsonString();
        var patch = new JsonArray();
        for (var i = 0; i < 30; i++)
        {
            patch.Add(Op("copy", $"/a/c{i}", from: "/a"));
        }

        var act = () => JsonPatch.ApplyStrict(document, patch);

        act.Should().Throw<JsonPatchException>().WithMessage("*copies more than*");
        document.ToJsonString().Should().Be(before, "a rejected patch leaves the document unchanged");
    }

    [Fact]
    public void A_few_copies_still_work()
    {
        var document = new JsonObject { ["a"] = new JsonObject { ["x"] = 1 } };

        JsonPatch.ApplyStrict(document, [Op("copy", "/b", from: "/a"), Op("copy", "/c", from: "/b")]);

        document.ToJsonString().Should().Be("""{"a":{"x":1},"b":{"x":1},"c":{"x":1}}""");
    }

    [Fact]
    public void Patches_with_too_many_operations_are_rejected()
    {
        var document = new JsonObject();
        var patch = new JsonArray();
        for (var i = 0; i <= JsonPatch.MaxOperations; i++)
        {
            patch.Add(Op("add", "/n", value: i));
        }

        var act = () => JsonPatch.ApplyStrict(document, patch);

        act.Should().Throw<JsonPatchException>().WithMessage("*at most*operations*");
        document.Should().BeEmpty();
    }

    [Fact]
    public void Nesting_deeper_than_the_limit_is_rejected()
    {
        var document = new JsonObject { ["a"] = new JsonObject() };
        var patch = new JsonArray();
        var path = "/a";
        for (var i = 0; i < JsonPatch.MaxDepth + 4; i++)
        {
            path += "/n";
            patch.Add(Op("add", path, value: new JsonObject()));
        }

        var act = () => JsonPatch.ApplyStrict(document, patch);

        act.Should().Throw<JsonPatchException>().WithMessage("*nested deeper*");
        document.ToJsonString().Should().Be("""{"a":{}}""");
    }
}
