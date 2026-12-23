using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal static class ContractGuard
{
    // Changes that remove or reinterpret a previously shipped contract need review.
    internal static void Validate(JsonObject candidate, JsonObject? previous)
    {
        JsonObject paths = candidate["paths"]!.AsObject();
        if (paths.Count == 0 || paths.Any(p => p.Value!.AsObject().Count == 0))
            throw new InvalidDataException("Incomplete SEC API operation set.");

        if (previous != null)
            Preserve(previous, candidate, "#");
    }

    private static void Preserve(JsonNode? before, JsonNode? after, string path)
    {
        if (before is JsonObject obj && after is JsonObject current)
        {
            if (obj["type"] is JsonValue && !obj.ContainsKey("required") && current["required"] is JsonArray)
                throw new InvalidDataException($"New required fields at {path}.");
            foreach ((string key, JsonNode? value) in obj)
            {
                if (key is "description" or "summary" && value is JsonValue)
                    continue;
                if (!current.ContainsKey(key))
                    throw new InvalidDataException($"Missing contract member {path}/{key}.");
                Preserve(value, current[key], $"{path}/{key}");
            }
            return;
        }

        if (before is JsonArray oldArray && after is JsonArray newArray)
        {
            if (path.EndsWith("/parameters", StringComparison.Ordinal))
            {
                if (newArray.Any(p => p!["required"]?.GetValue<bool>() == true &&
                    !oldArray.Any(q => JsonNode.DeepEquals(q!["name"], p["name"]) && JsonNode.DeepEquals(q["in"], p["in"]))))
                    throw new InvalidDataException($"New required parameter at {path}.");

                foreach (JsonNode? parameter in oldArray)
                {
                    JsonNode? found = newArray.SingleOrDefault(p => JsonNode.DeepEquals(p!["name"], parameter!["name"]) &&
                        JsonNode.DeepEquals(p["in"], parameter["in"]));
                    Preserve(parameter, found, $"{path}/{parameter!["name"]}");
                }
                return;
            }
            if (path.EndsWith("/x-references", StringComparison.Ordinal) && newArray.Count >= oldArray.Count)
                return;
        }

        if (!JsonNode.DeepEquals(before, after))
            throw new InvalidDataException($"Contract changed at {path}. Review before regenerating.");
    }
}
