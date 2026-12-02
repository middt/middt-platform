using System.Globalization;
using System.Text.Json.Nodes;

namespace Middt.Framework.Expressions;

/// <summary>
/// RFC 6902 JSON Patch over JSON documents, shared by the backend and the .NET frontends (the TypeScript twin is
/// <c>jsonPatchDiff</c> in <c>@middt/ui-core</c>; both are checked by <c>spec/json-patch.conformance.json</c>).
/// <list type="bullet">
/// <item><see cref="Diff"/>: the operations that turn one object into another – objects are walked member by member,
/// arrays and scalars are replaced whole. Used by <c>history: delta</c>, background task merges and frontends that send
/// a form as a patch.</item>
/// <item><see cref="ApplyStrict"/>: applies a client patch exactly as RFC 6902 says (<c>add</c>, <c>remove</c>,
/// <c>replace</c>, <c>move</c>, <c>copy</c>, <c>test</c>; array indexes and <c>-</c>); any invalid operation fails the whole
/// patch and leaves the document unchanged.</item>
/// <item><see cref="Apply"/>: plays back patches produced by <see cref="Diff"/> (lenient: missing parents are created).</item>
/// </list>
/// </summary>
public static class JsonPatch
{
    /// <summary>Operations that turn <paramref name="from"/> into <paramref name="to"/> (empty when they are equal).</summary>
    public static JsonArray Diff(JsonObject from, JsonObject to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        var operations = new JsonArray();
        DiffObject(from, to, string.Empty, operations);
        return operations;
    }

    /// <summary>Applies a patch produced by <see cref="Diff"/> to <paramref name="target"/> in place; missing parents are created.</summary>
    public static void Apply(JsonObject target, JsonArray patch)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(patch);
        foreach (var node in patch)
        {
            if (node is not JsonObject operation)
            {
                throw new FormatException("A JSON Patch operation must be an object.");
            }

            var op = operation["op"]?.GetValue<string>() ?? throw new FormatException("A JSON Patch operation needs 'op'.");
            var path = operation["path"]?.GetValue<string>() ?? throw new FormatException("A JSON Patch operation needs 'path'.");
            var segments = Parse(path);
            if (segments.Count == 0)
            {
                throw new FormatException("Replacing the whole document is not supported.");
            }

            var parent = target;
            foreach (var segment in segments.Take(segments.Count - 1))
            {
                if (parent[segment] is not JsonObject child)
                {
                    child = [];
                    parent[segment] = child;
                }

                parent = child;
            }

            var name = segments[^1];
            switch (op)
            {
                case "add" or "replace":
                    parent[name] = operation["value"]?.DeepClone();
                    break;
                case "remove":
                    parent.Remove(name);
                    break;
                default:
                    throw new FormatException($"Unsupported JSON Patch operation '{op}'.");
            }
        }
    }

    /// <summary>
    /// The structural problems of <paramref name="patch"/> (not an array, unknown <c>op</c>, missing <c>path</c> /
    /// <c>value</c> / <c>from</c>, invalid JSON Pointer), each prefixed with the operation index; empty when well formed.
    /// </summary>
    public static IReadOnlyList<string> Validate(JsonNode? patch)
    {
        var errors = new List<string>();
        if (patch is not JsonArray operations)
        {
            errors.Add("The body must be a JSON Patch: an array of operations.");
            return errors;
        }

        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not JsonObject operation)
            {
                errors.Add($"[{i}]: an operation must be an object.");
                continue;
            }

            var op = Text(operation, "op");
            if (op is not ("add" or "remove" or "replace" or "move" or "copy" or "test"))
            {
                errors.Add($"[{i}]: 'op' must be add, remove, replace, move, copy or test.");
                continue;
            }

            if (!IsPointer(Text(operation, "path")))
            {
                errors.Add($"[{i}]: 'path' must be a JSON Pointer (\"\" or starting with \"/\").");
            }

            if (op is "add" or "replace" or "test" && !operation.ContainsKey("value"))
            {
                errors.Add($"[{i}]: '{op}' needs a 'value'.");
            }

            if (op is "move" or "copy" && !IsPointer(Text(operation, "from")))
            {
                errors.Add($"[{i}]: '{op}' needs a 'from' JSON Pointer.");
            }
        }

        return errors;
    }

    /// <summary>
    /// Applies a client supplied <paramref name="patch"/> to <paramref name="document"/> following RFC 6902. The patch is
    /// atomic: on the first failing operation a <see cref="JsonPatchException"/> is thrown and <paramref name="document"/>
    /// is left as it was. The document root cannot be replaced or removed (it stays an object).
    /// </summary>
    public static void ApplyStrict(JsonObject document, JsonArray patch) =>
        ApplyStrict((JsonNode)document, patch);

    /// <summary>
    /// Applies a client supplied <paramref name="patch"/> to <paramref name="document"/> (<see cref="JsonObject"/> or
    /// <see cref="JsonArray"/>) following RFC 6902. The patch is atomic: on the first failing operation a
    /// <see cref="JsonPatchException"/> is thrown and <paramref name="document"/> is left as it was.
    /// </summary>
    public static void ApplyStrict(JsonNode document, JsonArray patch) =>
        ApplyStrict(document, patch, out _);

    /// <summary>
    /// Applies a client supplied <paramref name="patch"/> to <paramref name="document"/> (<see cref="JsonObject"/> or
    /// <see cref="JsonArray"/>) following RFC 6902 and collects values removed by <c>remove</c> operations in
    /// <paramref name="removed"/>. The patch is atomic: on the first failing operation a <see cref="JsonPatchException"/>
    /// is thrown and <paramref name="document"/> is left as it was.
    /// </summary>
    public static void ApplyStrict(JsonNode document, JsonArray patch, out JsonArray removed)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document is not (JsonObject or JsonArray))
        {
            throw new JsonPatchException("the target of a JSON Patch must be an object or an array.");
        }

        if (Validate(patch) is { Count: > 0 } errors)
        {
            throw new JsonPatchException(string.Join(" ", errors));
        }

        if (patch.Count > MaxOperations)
        {
            throw new JsonPatchException($"a JSON Patch may contain at most {MaxOperations} operations.");
        }

        removed = [];
        var working = document.DeepClone();
        long copiedNodes = 0;
        for (var i = 0; i < patch.Count; i++)
        {
            var operation = (JsonObject)patch[i]!;
            var op = Text(operation, "op")!;
            var pointer = Text(operation, "path")!;
            var path = Parse(pointer);
            try
            {
                switch (op)
                {
                    case "add":
                        EnsureDepth(path, operation["value"]);
                        Add(working, path, operation["value"]?.DeepClone());
                        break;
                    case "remove":
                        var removedNode = Get(working, path)?.DeepClone();
                        Remove(working, path);
                        if (removedNode is not null)
                        {
                            removed.Add(removedNode);
                        }

                        break;
                    case "replace":
                        EnsureDepth(path, operation["value"]);
                        Replace(working, path, operation["value"]?.DeepClone());
                        break;
                    case "move":
                        var from = Parse(Text(operation, "from")!);
                        if (path.Count > from.Count && from.SequenceEqual(path.Take(from.Count), StringComparer.Ordinal))
                        {
                            throw new JsonPatchException("a value cannot be moved into one of its own children.");
                        }

                        var moved = Get(working, from);
                        EnsureDepth(path, moved);
                        Remove(working, from);
                        Add(working, path, moved?.DeepClone());
                        break;
                    case "copy":
                        // "copy" is the only operation that grows the document beyond the size of the request: a few
                        // copies of a value into itself double it every time. The total is bounded.
                        var source = Get(working, Parse(Text(operation, "from")!));
                        var (sourceNodes, _) = Measure(source);
                        copiedNodes += sourceNodes;
                        if (copiedNodes > MaxCopiedNodes)
                        {
                            throw new JsonPatchException($"the patch copies more than {MaxCopiedNodes} values.");
                        }

                        EnsureDepth(path, source);
                        Add(working, path, source?.DeepClone());
                        break;
                    case "test":
                        if (!JsonNode.DeepEquals(Get(working, path), operation["value"]))
                        {
                            throw new JsonPatchException("the value is not the expected one.", isTestFailure: true);
                        }

                        break;
                }
            }
            catch (JsonPatchException ex)
            {
                throw new JsonPatchException($"[{i}] {op} '{pointer}': {ex.Message}", ex.IsTestFailure);
            }
        }

        if (document is JsonObject targetObj && working is JsonObject workingObj)
        {
            targetObj.Clear();
            foreach (var (name, value) in workingObj.ToList())
            {
                workingObj.Remove(name);
                targetObj[name] = value;
            }
        }
        else if (document is JsonArray targetArr && working is JsonArray workingArr)
        {
            targetArr.Clear();
            foreach (var item in workingArr.ToList())
            {
                workingArr.Remove(item);
                targetArr.Add(item);
            }
        }
    }

    // ───────────────────────────── strict helpers ─────────────────────────────

    /// <summary>Most operations of one client patch (<see cref="ApplyStrict(JsonNode, JsonArray, out JsonArray)"/>).</summary>
    public const int MaxOperations = 1000;

    /// <summary>Most values (objects, arrays and scalars) all <c>copy</c> operations of one client patch may duplicate.</summary>
    public const int MaxCopiedNodes = 100_000;

    /// <summary>Deepest nesting a client patch may produce (the default depth limit of System.Text.Json).</summary>
    public const int MaxDepth = 64;

    private static void EnsureDepth(List<string> path, JsonNode? value)
    {
        if (path.Count + Measure(value).Depth > MaxDepth)
        {
            throw new JsonPatchException($"the result would be nested deeper than {MaxDepth} levels.");
        }
    }

    /// <summary>Number of values in <paramref name="node"/> and its nesting depth; iterative, so depth cannot overflow the stack.</summary>
    private static (long Nodes, int Depth) Measure(JsonNode? node)
    {
        long nodes = 0;
        var depth = 0;
        var pending = new Stack<(JsonNode? Node, int Level)>();
        pending.Push((node, 1));
        while (pending.Count > 0)
        {
            var (current, level) = pending.Pop();
            nodes++;
            depth = Math.Max(depth, level);
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (_, child) in obj)
                    {
                        pending.Push((child, level + 1));
                    }

                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        pending.Push((child, level + 1));
                    }

                    break;
            }
        }

        return (nodes, depth);
    }

    private static JsonNode? Get(JsonNode root, List<string> path)
    {
        JsonNode? current = root;
        for (var i = 0; i < path.Count; i++)
        {
            var segment = path[i];
            current = current switch
            {
                JsonObject obj when obj.TryGetPropertyValue(segment, out var child) => child,
                JsonArray array when Index(segment, array.Count, allowEnd: false) is { } index => array[index],
                _ => throw new JsonPatchException($"'{Pointer(path.Take(i + 1))}' does not exist."),
            };
        }

        return current;
    }

    private static JsonNode Parent(JsonNode root, List<string> path)
    {
        if (path.Count == 0)
        {
            throw new JsonPatchException("the document root cannot be replaced or removed.");
        }

        return Get(root, path[..^1]) is { } parent and (JsonObject or JsonArray)
            ? parent
            : throw new JsonPatchException($"the parent of '{Pointer(path)}' is not an object or an array.");
    }

    private static void Add(JsonNode root, List<string> path, JsonNode? value)
    {
        var parent = Parent(root, path);
        var name = path[^1];
        if (parent is JsonObject obj)
        {
            obj[name] = value;
            return;
        }

        var array = (JsonArray)parent;
        var index = Index(name, array.Count, allowEnd: true)
            ?? throw new JsonPatchException($"'{name}' is not a valid index for an array of {array.Count}.");
        array.Insert(index, value);
    }

    /// <summary>Replaces an existing value in place (members keep their position).</summary>
    private static void Replace(JsonNode root, List<string> path, JsonNode? value)
    {
        var parent = Parent(root, path);
        var name = path[^1];
        if (parent is JsonObject obj)
        {
            if (!obj.ContainsKey(name))
            {
                throw new JsonPatchException($"'{Pointer(path)}' does not exist.");
            }

            obj[name] = value;
            return;
        }

        var array = (JsonArray)parent;
        var index = Index(name, array.Count, allowEnd: false) ?? throw new JsonPatchException($"'{Pointer(path)}' does not exist.");
        array[index] = value;
    }

    private static void Remove(JsonNode root, List<string> path)
    {
        var parent = Parent(root, path);
        var name = path[^1];
        if (parent is JsonObject obj)
        {
            if (!obj.Remove(name))
            {
                throw new JsonPatchException($"'{Pointer(path)}' does not exist.");
            }

            return;
        }

        var array = (JsonArray)parent;
        var index = Index(name, array.Count, allowEnd: false) ?? throw new JsonPatchException($"'{Pointer(path)}' does not exist.");
        array.RemoveAt(index);
    }

    /// <summary>An array index: digits without leading zeros below <paramref name="count"/> (or equal to it / <c>-</c> when appending).</summary>
    private static int? Index(string segment, int count, bool allowEnd)
    {
        if (segment == "-")
        {
            return allowEnd ? count : null;
        }

        if (segment.Length == 0 || (segment.Length > 1 && segment[0] == '0') || !segment.All(char.IsAsciiDigit)
            || !int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            return null;
        }

        return index < count || (allowEnd && index == count) ? index : null;
    }

    private static string? Text(JsonObject operation, string name) =>
        operation[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsPointer(string? pointer) => pointer is not null && (pointer.Length == 0 || pointer[0] == '/');

    private static string Pointer(IEnumerable<string> path) => string.Concat(path.Select(s => "/" + Escape(s)));

    // ───────────────────────────── diff ─────────────────────────────

    private static void DiffObject(JsonObject from, JsonObject to, string path, JsonArray operations)
    {
        foreach (var (name, fromValue) in from)
        {
            if (!to.ContainsKey(name))
            {
                operations.Add(new JsonObject { ["op"] = "remove", ["path"] = path + "/" + Escape(name) });
                continue;
            }

            var toValue = to[name];
            var childPath = path + "/" + Escape(name);
            if (fromValue is JsonObject fromObject && toValue is JsonObject toObject)
            {
                DiffObject(fromObject, toObject, childPath, operations);
            }
            else if (!JsonNode.DeepEquals(fromValue, toValue))
            {
                operations.Add(new JsonObject { ["op"] = "replace", ["path"] = childPath, ["value"] = toValue?.DeepClone() });
            }
        }

        foreach (var (name, toValue) in to)
        {
            if (!from.ContainsKey(name))
            {
                operations.Add(new JsonObject { ["op"] = "add", ["path"] = path + "/" + Escape(name), ["value"] = toValue?.DeepClone() });
            }
        }
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static List<string> Parse(string pointer)
    {
        if (pointer.Length == 0)
        {
            return [];
        }

        if (pointer[0] != '/')
        {
            throw new FormatException($"Invalid JSON Pointer '{pointer}'.");
        }

        return [.. pointer[1..].Split('/').Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))];
    }
}

/// <summary>A JSON Patch that cannot be applied; <see cref="IsTestFailure"/> marks a failed <c>test</c> operation (a conflict).</summary>
public sealed class JsonPatchException(string message, bool isTestFailure = false) : Exception(message)
{
    public bool IsTestFailure { get; } = isTestFailure;
}
