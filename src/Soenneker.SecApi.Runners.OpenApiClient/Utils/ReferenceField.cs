using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal sealed partial class ReferenceField(string type = "object", string description = "", bool required = false)
{
    public string Type { get; } = type;
    public string Description { get; } = description;
    public string? Example { get; private set; }
    public bool Required { get; } = required;
    public Dictionary<string, ReferenceField> Children { get; } = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^( *)[-*] `?([^:`]+)`?: (.+)$")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^(?:array of )?(?:string|integer|object|number|boolean|array|binary|null)(?: or (?:array of )?(?:string|integer|object|number|boolean|array|binary|null))+$")]
    private static partial Regex Alternatives();

    public void Read(string section)
    {
        var parents = new Stack<(int Indent, ReferenceField Field)>();
        parents.Push((-1, this));
        string[] lines = section.Replace("\t", "    ").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            Match match = Bullet().Match(lines[i]);
            if (!match.Success)
            {
                if (lines[i].TrimStart().StartsWith("- ", StringComparison.Ordinal))
                    throw new InvalidDataException($"Unrecognized field: {lines[i]}");
                continue;
            }

            int indent = match.Groups[1].Length;
            while (parents.Peek().Indent >= indent)
                parents.Pop();

            string name = match.Groups[2].Value.Trim();
            if (name.Length == 0)
                throw new InvalidDataException("A field is missing its name.");
            string declaration = match.Groups[3].Value.Trim();
            bool mandatory = declaration.StartsWith("required ", StringComparison.Ordinal);
            string kind = mandatory || declaration.StartsWith("optional ", StringComparison.Ordinal)
                ? declaration.Split(' ', 2)[1].TrimStart() : declaration;
            string[] parts = kind.Split(", ", 2);
            string details = i + 1 < lines.Length && lines[i + 1].StartsWith(' ') && !Bullet().IsMatch(lines[i + 1])
                ? lines[i + 1].Trim() : "";
            if (parts.Length == 2 && !Alternatives().IsMatch(parts[1]))
            {
                details = $"{details} {parts[1]}.".Trim();
                kind = parts[0];
            }

            ReferenceField parent = parents.Peek().Field;
            if (!parent.Children.TryGetValue(name, out ReferenceField? field))
            {
                field = new ReferenceField(kind, details, mandatory);
                parent.Children.Add(name, field);
            }
            else if (field.Required != mandatory || (field.Type != kind && !field.Type.Split(" or ").Contains(kind)))
                throw new InvalidDataException($"Conflicting definitions for {name}: {field.Type} vs {kind}.");

            if (i + 2 < lines.Length && lines[i + 2].TrimStart().StartsWith("Example ", StringComparison.Ordinal))
                field.Example = lines[i + 2].Trim()[8..].Trim('`');
            parents.Push((indent, field));
        }
    }

    internal void Merge(ReferenceField other)
    {
        foreach ((string name, ReferenceField child) in other.Children)
        {
            if (Children.TryAdd(name, child))
                continue;
            ReferenceField existing = Children[name];
            if (existing.Type != child.Type || existing.Required != child.Required)
                throw new InvalidDataException($"Incompatible variants of {name}.");
            existing.Merge(child);
        }
    }

    public JsonObject Schema()
    {
        JsonObject schema = Type switch
        {
            "integer or null" => new() { ["type"] = "integer", ["format"] = "int64", ["nullable"] = true },
            _ when Type.Contains(" or ", StringComparison.Ordinal) => Variants(Type.Replace(", ", " or ").Split(" or ")),
            _ => Single(Type)
        };
        if (Description.Length > 0)
            schema["description"] = Description;
        return schema;
    }

    private JsonObject Variants(params string[] kinds) =>
        new() { ["oneOf"] = new JsonArray(kinds.Select(Single).ToArray()) };

    private JsonObject Single(string kind)
    {
        if (kind.StartsWith("array of ", StringComparison.Ordinal))
            return new JsonObject { ["type"] = "array", ["items"] = Single(kind[9..]) };
        if (kind == "array")
            return new JsonObject { ["type"] = "array", ["items"] = new JsonObject() };
        if (kind == "integer")
            return new JsonObject { ["type"] = "integer", ["format"] = "int64" };
        if (kind is "number" or "boolean" or "string")
            return new JsonObject { ["type"] = kind };
        if (kind != "object")
            throw new InvalidDataException($"Unknown SEC field type: {kind}");

        var schema = new JsonObject { ["type"] = "object" };
        var properties = new JsonObject();
        var mandatory = new JsonArray();
        foreach ((string key, ReferenceField field) in Children)
        {
            if (key.StartsWith('{') || key.StartsWith('<'))
                schema["additionalProperties"] = field.Schema();
            else if (field.Type == "array of object" && field.Description.Contains("each item maps", StringComparison.OrdinalIgnoreCase)
                     && !field.Children.Keys.Any(k => k.StartsWith('<') || k.StartsWith('{')))
            {
                // A sort entry maps an arbitrary searchable field to { "order": "desc" }.
                properties[key] = new JsonObject
                {
                    ["type"] = "array", ["description"] = field.Description,
                    ["items"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = field.Children.Count > 0 ? field.Single("object") : field.Single("string") }
                };
            }
            else
                properties[key] = field.Schema();
            if (field.Required)
                mandatory.Add((JsonNode)key);
        }
        if (properties.Count > 0)
            schema["properties"] = properties;
        if (mandatory.Count > 0)
            schema["required"] = mandatory;
        return schema;
    }
}
