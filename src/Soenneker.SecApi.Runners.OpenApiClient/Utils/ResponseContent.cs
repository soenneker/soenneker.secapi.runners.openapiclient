using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal static partial class ResponseContent
{
    [GeneratedRegex(@"(?i)\b(?:application|text|audio|video|image|font|multipart)/[a-z0-9+.-]*[a-z0-9]")]
    private static partial Regex MediaType();

    [GeneratedRegex(@"(?i)\b([2-5]\d\d) response\b")]
    private static partial Regex ResponseCode();

    [GeneratedRegex(@"(?im)^Content-Type:\s*([^\n]+)")]
    private static partial Regex ContentType();

    internal static void AddRaw(JsonObject statuses, JsonObject success, string section, ReferenceField result, ReferenceField body)
    {
        string types = ContentType().Match(section).Groups[1].Value;
        if (types.Length == 0 && result.Children.TryGetValue("Content-Type", out ReferenceField? header))
            types = header.Description;

        var content = new JsonObject();
        foreach (Match match in MediaType().Matches(types))
        {
            var schema = new JsonObject { ["type"] = "string", ["description"] = body.Description };
            if (body.Type.Contains("binary", StringComparison.OrdinalIgnoreCase))
                schema["format"] = "binary";
            content[match.Value] = new JsonObject { ["schema"] = schema };
        }
        if (content.Count == 0)
            throw new InvalidDataException("Missing content type for a raw response.");
        success["content"] = content;

        var headers = new JsonObject();
        foreach ((string name, ReferenceField field) in result.Children)
        {
            if (field.Type.EndsWith("header", StringComparison.Ordinal) && name != "Content-Type")
                headers[name] = new JsonObject { ["description"] = field.Description, ["schema"] = new JsonObject { ["type"] = "string" } };

            Match code = ResponseCode().Match(field.Description);
            if (!code.Success || statuses[code.Groups[1].Value] is not JsonObject alternate)
                continue;
            alternate["content"] ??= JsonNode.Parse("""{"application/json":{"schema":{"type":"object","properties":{}}}}""");
            alternate["content"]!["application/json"]!["schema"]!["properties"]![name] = field.Schema();
        }
        if (headers.Count > 0)
            success["headers"] = headers;
    }

    internal static ReferenceField Read(ReferencePage page)
    {
        var root = new ReferenceField();
        string[] parts = page.ResponseParts().ToArray();
        root.Read(parts[0]);
        foreach (string section in parts.Skip(1))
        {
            var variant = new ReferenceField();
            variant.Read(section);
            // A form-specific section may describe the element of the envelope's result array.
            // Repeated envelope keys instead extend the envelope itself.
            ReferenceField[] arrays = root.Children.Values.Where(f => f.Type == "array of object").ToArray();
            bool extendsItem = arrays.Length == 1 && !variant.Children.Keys.Any(root.Children.ContainsKey);
            (extendsItem ? arrays[0] : root).Read(section);
        }
        if (root.Children.Count == 0)
            throw new InvalidDataException($"Missing response fields in {page.Source}.");
        return root;
    }
}
