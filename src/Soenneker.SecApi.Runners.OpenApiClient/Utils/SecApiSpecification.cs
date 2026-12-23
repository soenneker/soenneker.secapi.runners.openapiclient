using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal static partial class SecApiSpecification
{
    [GeneratedRegex(@"(?m)^\|\s*`?([1-5]\d\d)`?\s*\|\s*(.+?)\s*\|\s*$")]
    private static partial Regex StatusRow();

    [GeneratedRegex(@"\{([\w-]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("[A-Za-z0-9]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"(?i)\bno api key\b|\bwithout (?:an? )?api key\b|\bno authentication\b")]
    private static partial Regex PublicAccess();

    [GeneratedRegex(@"(?i)\b(?:bare|top-level|root) (?:json )?array\b")]
    private static partial Regex BareArray();

    internal static JsonObject Create(IReadOnlyDictionary<string, string> sources, JsonObject? previous = null)
    {
        JsonObject document = JsonNode.Parse("""
        {
          "openapi":"3.0.3",
          "info":{"title":"SEC API","version":"1.0.0"},
          "servers":[{"url":"https://api.sec-api.io"}],
          "security":[{"ApiKey":[]}],
          "paths":{},
          "components":{
            "securitySchemes":{"ApiKey":{"type":"apiKey","in":"header","name":"Authorization"}},
            "schemas":{}
          }
        }
        """)!.AsObject();

        JsonObject paths = document["paths"]!.AsObject();
        JsonObject schemas = document["components"]!["schemas"]!.AsObject();
        var pages = sources.OrderBy(x => x.Key, StringComparer.Ordinal).SelectMany(x => ReferencePage.Parse(x.Key, x.Value));
        foreach (var group in pages.GroupBy(p => (p.Path, p.Method)).OrderBy(g => g.Key.Path, StringComparer.Ordinal))
        {
            ReferencePage page = group.First();
            try
            {
                paths[page.Path] ??= new JsonObject();
                // Keep public model names stable if a page moves or is split across multiple references.
                string? existingId = previous?["paths"]?[page.Path]?[page.Method]?["operationId"]?.GetValue<string>();
                paths[page.Path]![page.Method] = Operation(page, group.ToArray(), schemas, existingId);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new InvalidDataException($"Invalid reference for {page.Method} {page.Path} ({page.Source}): {e.Message}", e);
            }
        }
        return document;
    }

    private static JsonObject Operation(ReferencePage page, ReferencePage[] variants, JsonObject schemas, string? existingId)
    {
        if (variants.Any(v => v.Host != page.Host))
            throw new InvalidDataException("Conflicting service hosts for one route.");
        string id = variants.Length > 1 || page.SharedParameters ? page.Method + "-" + page.Path : page.Source.Split('/')[^1];
        string model = existingId ?? string.Concat(Words().Matches(id).Select(x => char.ToUpperInvariant(x.Value[0]) + x.Value[1..]));
        if (model.Length == 0 || char.IsDigit(model[0]))
            model = "Operation" + model;
        var statuses = new JsonObject();
        var operation = new JsonObject
        {
            ["operationId"] = model,
            ["summary"] = string.Join(" / ", variants.Select(v => v.Title)),
            ["responses"] = statuses,
            ["x-references"] = new JsonArray(variants.Select(p => (JsonNode)($"https://sec-api.io/{p.Source}")).ToArray())
        };
        if (page.Host != "api.sec-api.io")
            operation["servers"] = new JsonArray(new JsonObject { ["url"] = $"https://{page.Host}" });
        if (PublicAccess().IsMatch(page.Response.Split("\n- ", 2)[0]))
            operation["security"] = new JsonArray();

        var body = new ReferenceField();
        var result = new ReferenceField();
        JsonArray parameters = Parameters(page);
        foreach (ReferencePage variant in variants)
        {
            if (variant != page && !JsonNode.DeepEquals(parameters, Parameters(variant)))
                throw new InvalidDataException("Incompatible parameters on a shared route.");
            if (variant.Sections.TryGetValue("Request body", out string? request))
                body.Read(request);
            else if (variant.Method is "post" or "put" or "patch")
                throw new InvalidDataException("Missing request body.");

            result.Merge(ResponseContent.Read(variant));
            foreach (Match match in StatusRow().Matches(variant.Sections["Status codes"]))
                statuses[match.Groups[1].Value] ??= new JsonObject { ["description"] = match.Groups[2].Value };
        }

        JsonObject? success = statuses.Where(x => x.Key.StartsWith('2')).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Value!.AsObject()).FirstOrDefault();
        if (success == null)
            throw new InvalidDataException("Missing status codes or response fields.");

        if (page.Sections.ContainsKey("Request body"))
        {
            if (body.Children.Count == 0)
                throw new InvalidDataException("Missing request fields.");
            operation["requestBody"] = new JsonObject
            {
                ["required"] = true, ["content"] = Content("application/json", Model(schemas, model + "Request", body.Schema()))
            };
        }
        if (parameters.Count > 0)
            operation["parameters"] = parameters;

        if (result.Children.TryGetValue("body", out ReferenceField? raw) &&
            (raw.Type.Contains("binary", StringComparison.Ordinal) || page.Response.Contains("Content-Type:", StringComparison.OrdinalIgnoreCase)))
            ResponseContent.AddRaw(statuses, success, page.Response, result, raw);
        else
        {
            ReferenceField root = result.Children.GetValueOrDefault("[ ]") ?? result.Children.GetValueOrDefault("(root)") ?? result;
            JsonObject schema = root.Schema();
            if (BareArray().IsMatch(page.Response.Split("\n- ", 2)[0]) && schema["type"]!.GetValue<string>() != "array")
                schema = new JsonObject { ["type"] = "array", ["items"] = schema };
            if (schema["type"]?.GetValue<string>() == "array")
                schema["items"] = Model(schemas, model + "Item", schema["items"]!.DeepClone().AsObject());
            else
                schema = Model(schemas, model + "Response", schema);
            success["content"] = Content("application/json", schema);
        }

        return operation;
    }

    private static JsonArray Parameters(ReferencePage page)
    {
        var parameters = new JsonArray();
        var tokens = Placeholder().Matches(page.Path).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach (string location in new[] { "Path", "Query" })
        {
            if (!page.Sections.TryGetValue(location + " parameters", out string? section))
                continue;
            var fields = new ReferenceField();
            fields.Read(section);
            foreach ((string name, ReferenceField field) in fields.Children)
            {
                if (location == "Path" && !tokens.Remove(name))
                {
                    if (page.SharedParameters)
                        continue;
                    throw new InvalidDataException($"Unexpected path parameter {name}.");
                }
                var parameter = new JsonObject
                {
                    ["name"] = name, ["in"] = location.ToLowerInvariant(), ["required"] = location == "Path" || field.Required,
                    ["description"] = field.Description, ["schema"] = field.Schema()
                };
                if (location == "Path" && field.Example?.Contains('/') == true)
                    parameter["x-multi-segment"] = true;
                parameters.Add((JsonNode)parameter);
            }
        }
        if (tokens.Count > 0)
            throw new InvalidDataException("Missing request parameters.");
        return parameters;
    }

    private static JsonObject Model(JsonObject schemas, string name, JsonObject schema)
    {
        schemas.Add(name, schema);
        return new JsonObject { ["$ref"] = "#/components/schemas/" + name };
    }

    private static JsonObject Content(string type, JsonObject schema) =>
        new() { [type] = new JsonObject { ["schema"] = schema } };
}
