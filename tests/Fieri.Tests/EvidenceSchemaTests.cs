using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-13: evidence has a published, versioned shape (docs/evidence-schema.json) that other tools
// can rely on. These tests validate the checked-in examples, the CLI's echo output and the
// self-check evidence against that schema, and pin the schema's structural shape to its version.
public sealed class EvidenceSchemaTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static JsonNode Load(params string[] relativeParts)
    {
        var path = Path.Combine(new[] { RepoRoot() }.Concat(relativeParts).ToArray());
        return JsonNode.Parse(File.ReadAllText(path))
            ?? throw new InvalidOperationException($"'{path}' did not contain a JSON value.");
    }

    static JsonNode Schema() => Load("docs", "evidence-schema.json");

    // A small JSON Schema validator for the subset of draft 2020-12 used by docs/evidence-schema.json:
    // type, const, required, properties, items and minItems. It is deliberately local to the tests so
    // the project keeps no new dependency (T-FIE-13 out of scope).
    static IReadOnlyList<string> Validate(JsonNode? schema, JsonNode? value)
    {
        var errors = new List<string>();
        Walk(schema, value, "$", errors);
        return errors;
    }

    static void Walk(JsonNode? schema, JsonNode? value, string path, List<string> errors)
    {
        if (schema is not JsonObject rule) return;

        if (rule["type"] is { } typeNode && !MatchesType(typeNode, value))
        {
            errors.Add($"{path}: expected {DescribeTypes(typeNode)}, found {Kind(value)}.");
            return;
        }

        if (rule["const"] is { } expected && !JsonNode.DeepEquals(expected, value))
            errors.Add($"{path}: expected {expected.ToJsonString()}, found {value?.ToJsonString() ?? "null"}.");

        if (rule["required"] is JsonArray required && value is JsonObject requiredObject)
        {
            foreach (var item in required)
            {
                var name = item?.GetValue<string>();
                if (name is not null && !requiredObject.ContainsKey(name))
                    errors.Add($"{path}: missing required property '{name}'.");
            }
        }

        if (rule["properties"] is JsonObject properties && value is JsonObject objectValue)
        {
            foreach (var property in properties)
                if (objectValue.TryGetPropertyValue(property.Key, out var propertyValue))
                    Walk(property.Value, propertyValue, $"{path}.{property.Key}", errors);
        }

        if (rule["items"] is { } items && value is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
                Walk(items, array[i], $"{path}[{i}]", errors);
        }

        if (rule["minItems"] is { } minItems && value is JsonArray counted && counted.Count < minItems.GetValue<int>())
            errors.Add($"{path}: expected at least {minItems.GetValue<int>()} items, found {counted.Count}.");
    }

    static bool MatchesType(JsonNode typeNode, JsonNode? value)
    {
        var names = typeNode is JsonArray types
            ? types.Select(t => t?.GetValue<string>()).ToArray()
            : [typeNode.GetValue<string>()];
        return names.Any(name => MatchesType(name, value));
    }

    static bool MatchesType(string? name, JsonNode? value) => name switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue s && s.GetValueKind() == JsonValueKind.String,
        "number" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue i && i.GetValueKind() == JsonValueKind.Number && i.TryGetValue<long>(out _),
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "null" => value is null,
        _ => false,
    };

    static string DescribeTypes(JsonNode typeNode) =>
        typeNode is JsonArray types
            ? string.Join(" or ", types.Select(t => t?.GetValue<string>()))
            : typeNode.GetValue<string>();

    static string Kind(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => v.GetValueKind().ToString(),
        },
        _ => "unknown",
    };

    // AC1: the published schema is a JSON Schema whose evidence object requires a string
    // schemaVersion and an array steps; every step requires name and result and may carry
    // error, tests and seconds.
    [Fact]
    public void Schema_RequiresStringSchemaVersionAndArrayOfNamedResultSteps()
    {
        var schema = Schema();
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        var required = schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("schemaVersion", required);
        Assert.Contains("steps", required);

        var version = schema["properties"]!["schemaVersion"]!;
        Assert.Equal("string", version["type"]!.GetValue<string>());

        var steps = schema["properties"]!["steps"]!;
        Assert.Equal("array", steps["type"]!.GetValue<string>());
        var step = steps["items"]!;
        Assert.Equal("object", step["type"]!.GetValue<string>());
        var stepRequired = step["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("name", stepRequired);
        Assert.Contains("result", stepRequired);
        foreach (var optional in new[] { "error", "tests", "seconds" })
            Assert.True(step["properties"]!.AsObject().ContainsKey(optional), $"The step schema should permit '{optional}'.");
    }

    // AC2: the checked-in self-check evidence carries schemaVersion 1.0 and validates, with at
    // least one step that has both a name and a result.
    [Fact]
    public void SelfCheckEvidence_HasVersion10_AndValidatesAgainstSchema()
    {
        var evidence = Load("docs", "self-check-evidence.json");
        Assert.Equal("1.0", evidence["schemaVersion"]!.GetValue<string>());
        Assert.Equal(EvidenceManifest.SchemaVersion, evidence["schemaVersion"]!.GetValue<string>());
        Assert.Empty(Validate(Schema(), evidence));

        var steps = evidence["steps"]!.AsArray();
        Assert.NotEmpty(steps);
        Assert.Contains(steps, s => s is JsonObject step
            && step["name"] is JsonValue name && name.GetValueKind() == JsonValueKind.String
            && step["result"] is JsonValue result && result.GetValueKind() == JsonValueKind.String);
    }

    // AC4: a checked-in run-evidence example (a captured `fieri run examples/echo.json` manifest)
    // validates against the same schema.
    [Fact]
    public void CheckedInRunEvidence_ValidatesAgainstSchema()
    {
        var evidence = Load("docs", "run-evidence.json");
        Assert.Equal("1.0", evidence["schemaVersion"]!.GetValue<string>());
        Assert.NotEmpty(evidence["steps"]!.AsArray());
        Assert.Empty(Validate(Schema(), evidence));
    }

    // AC3: the CLI's echo run prints schemaVersion 1.0 with a non-empty steps array that validates.
    [Fact]
    public async Task EchoRunOutput_HasVersion10_AndValidatesAgainstSchema()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["run", "examples/echo.json"], stdout, stderr, RepoRoot());
        Assert.True(exit == 0, stderr.ToString());

        var evidence = JsonNode.Parse(stdout.ToString())!;
        Assert.Equal("1.0", evidence["schemaVersion"]!.GetValue<string>());
        Assert.NotEmpty(evidence["steps"]!.AsArray());
        Assert.Empty(Validate(Schema(), evidence));
    }

    // AC4 (negative): evidence without a schemaVersion is rejected by the schema.
    [Fact]
    public void EvidenceWithoutSchemaVersion_IsRejected()
    {
        var evidence = Load("docs", "self-check-evidence.json").DeepClone().AsObject();
        evidence.Remove("schemaVersion");
        var errors = Validate(Schema(), evidence);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, error => error.Contains("schemaVersion", StringComparison.Ordinal));
    }

    // AC4 (negative): a step whose field has the wrong type, or that loses a required field, is rejected.
    [Fact]
    public void StepWithInvalidFields_IsRejected()
    {
        var schema = Schema();

        var wrongType = Load("docs", "self-check-evidence.json").DeepClone().AsObject();
        wrongType["steps"]!.AsArray()[0]!.AsObject()["result"] = 42;
        var typeErrors = Validate(schema, wrongType);
        Assert.NotEmpty(typeErrors);
        Assert.Contains(typeErrors, error => error.Contains("$.steps[0].result", StringComparison.Ordinal));

        var missingResult = Load("docs", "self-check-evidence.json").DeepClone().AsObject();
        missingResult["steps"]!.AsArray()[0]!.AsObject().Remove("result");
        var missingErrors = Validate(schema, missingResult);
        Assert.NotEmpty(missingErrors);
        Assert.Contains(missingErrors, error => error.Contains("missing required property 'result'", StringComparison.Ordinal));
    }

    // AC5: the structural shape of the versioned schema is pinned. Changing the shape while leaving
    // schemaVersion at 1.0 and the pinned hash untouched makes this test fail.
    static readonly IReadOnlyDictionary<string, string> PinnedShapeHashes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["1.0"] = "ca98f7407d3b521704e7eca26d9a8b27debf06ce64ece0e64d2e68f3816657c1",
    };

    [Fact]
    public void SchemaShape_IsPinnedToItsVersion()
    {
        var schema = Schema();
        var version = schema["properties"]!["schemaVersion"]!["const"]!.GetValue<string>();
        Assert.Equal(EvidenceManifest.SchemaVersion, version);
        Assert.True(PinnedShapeHashes.TryGetValue(version, out var pinned),
            $"No structural shape hash is pinned for evidence schema version '{version}'. Bump schemaVersion and add its hash.");
        Assert.Equal(pinned, StructuralShapeHash(schema));
    }

    // AC5: a structural change (here, dropping an optional step field) without a version change
    // produces a different hash than the pinned one, which is what makes the pin fail.
    [Fact]
    public void ChangingStructuralShape_ChangesThePinnedHash()
    {
        var schema = Schema().DeepClone().AsObject();
        var version = schema["properties"]!["schemaVersion"]!["const"]!.GetValue<string>();
        Assert.Equal("1.0", version);

        schema["properties"]!["steps"]!["items"]!["properties"]!.AsObject().Remove("seconds");
        var changed = StructuralShapeHash(schema);

        Assert.True(PinnedShapeHashes.TryGetValue(version, out var pinned));
        Assert.NotEqual(pinned, changed);
    }

    // Structural keywords only: titles, descriptions and identifiers are documentation, not shape.
    static readonly HashSet<string> StructuralKeywords = new(StringComparer.Ordinal)
    {
        "type", "const", "required", "properties", "items", "minItems", "minLength", "pattern", "enum", "additionalProperties",
    };

    static string StructuralShapeHash(JsonNode schema)
    {
        var canonical = StructuralShape(schema)!.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    static JsonNode? StructuralShape(JsonNode? node) => node switch
    {
        JsonObject obj => ShapeObject(obj),
        JsonArray array => ShapeArray(array),
        JsonValue value => value.DeepClone(),
        _ => null,
    };

    // T-FIE-35 AC1: Fieri.Core embeds docs/evidence-schema.json, and the built-in copy that fieri sign
    // checks against is exactly the published file, byte for byte.
    [Fact]
    public void EmbeddedSchemaEqualsPublishedFileByteForByte()
    {
        var assembly = typeof(EvidenceSchema).Assembly;
        Assert.Contains(EvidenceSchema.ResourceName, assembly.GetManifestResourceNames());

        using var stream = assembly.GetManifestResourceStream(EvidenceSchema.ResourceName);
        Assert.NotNull(stream);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var embedded = copy.ToArray();

        var published = File.ReadAllBytes(Path.Combine(RepoRoot(), "docs", "evidence-schema.json"));
        Assert.NotEmpty(published);
        Assert.Equal(published, embedded);
        Assert.Equal(published, EvidenceSchema.EmbeddedBytes());
    }

    static JsonObject ShapeObject(JsonObject obj)
    {
        var shape = new JsonObject();
        foreach (var key in obj.Select(p => p.Key).Where(StructuralKeywords.Contains).OrderBy(k => k, StringComparer.Ordinal))
            shape[key] = key == "properties" ? ShapeProperties(obj[key]!.AsObject()) : StructuralShape(obj[key]);
        return shape;
    }

    static JsonObject ShapeProperties(JsonObject properties)
    {
        var shape = new JsonObject();
        foreach (var property in properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            shape[property.Key] = StructuralShape(property.Value);
        return shape;
    }

    static JsonArray ShapeArray(JsonArray array)
    {
        var shape = new JsonArray();
        foreach (var item in array) shape.Add(StructuralShape(item));
        return shape;
    }
}
