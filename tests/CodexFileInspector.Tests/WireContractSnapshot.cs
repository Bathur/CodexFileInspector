using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using Xunit;

namespace CodexFileInspector.Tests;

// Captured from a published 0.3.1 server (initialize instructions and tools/list).
// Review wire changes explicitly. Never regenerate the expected contract with the SDK under test.
internal static class WireContractSnapshot
{
    private static readonly JsonElement Contract = Load();

    public static void AssertMetadata(McpClient client, IList<McpClientTool> tools)
    {
        Assert.Equal(Contract.GetProperty("instructions").GetString(), client.ServerInstructions);
        JsonElement expectedTools = Contract.GetProperty("tools");
        Assert.Equal(expectedTools.GetArrayLength(), tools.Count);
        foreach (JsonElement expected in expectedTools.EnumerateArray())
        {
            string name = expected.GetProperty("name").GetString()!;
            var tool = Assert.Single(tools, candidate => candidate.Name == name);
            JsonElement actual = JsonSerializer.SerializeToElement(tool.ProtocolTool, McpJsonUtilities.DefaultOptions);
            Assert.True(JsonElement.DeepEquals(expected, actual), $"Wire contract changed for {name}: {actual}");
        }
    }

    public static void AssertOutput(string name, JsonElement content)
    {
        JsonElement expected = Contract.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == name);
        AssertShape(expected.GetProperty("outputSchema"), content, name);
    }

    // Check the object, array, primitive, nullable and enum shapes used by the pinned outputs.
    // Also flag unexpected fields, even when allowed by a general JSON Schema validator.
    private static void AssertShape(JsonElement schema, JsonElement value, string path)
    {
        string actualType = value.ValueKind switch
        {
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number when value.TryGetInt64(out _) => "integer",
            JsonValueKind.Null => "null",
            JsonValueKind.String => "string",
            _ => throw new InvalidOperationException($"Unexpected value at {path}: {value}"),
        };
        JsonElement types = schema.GetProperty("type");
        bool allowed = types.ValueKind == JsonValueKind.Array
            ? types.EnumerateArray().Any(type => type.GetString() == actualType)
            : types.GetString() == actualType;
        Assert.True(allowed, $"{path}: expected {types}, received {actualType}");
        if (schema.TryGetProperty("enum", out JsonElement choices))
        {
            Assert.Contains(choices.EnumerateArray(), choice => JsonElement.DeepEquals(choice, value));
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out JsonElement required))
            {
                foreach (JsonElement key in required.EnumerateArray())
                {
                    Assert.True(value.TryGetProperty(key.GetString()!, out _), $"{path}: missing {key}");
                }
            }

            JsonElement properties = schema.GetProperty("properties");
            foreach (JsonProperty property in value.EnumerateObject())
            {
                Assert.True(properties.TryGetProperty(property.Name, out JsonElement field),
                    $"{path}: unexpected field {property.Name}");
                AssertShape(field, property.Value, $"{path}.{property.Name}");
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                AssertShape(schema.GetProperty("items"), item, $"{path}[]");
            }
        }
    }

    private static JsonElement Load()
    {
        using Stream stream = typeof(WireContractSnapshot).Assembly.GetManifestResourceStream("WireContract.json")!;
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }
}
