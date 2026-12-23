using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal static partial class GeneratedRoutes
{
    [GeneratedRegex("base\\(requestAdapter, \"\\{\\+baseurl\\}([^\"]*)\"")]
    private static partial Regex Constructor();

    [GeneratedRegex(@"new RequestInformation\(Method\.([A-Z]+), ")]
    private static partial Regex Request();

    [GeneratedRegex(@"\{[^{}]+\}")]
    private static partial Regex Variable();

    private static string Shape(string path) => Variable().Replace(path, "{}");

    // Kiota can combine a parameterized JSON document and its children into one builder.
    // Match by verb and path shape because Kiota may rename parameter identifiers.
    internal static void VerifyAndRepair(string directory, JsonObject paths)
    {
        var routes = new Dictionary<(string Method, string Path), JsonObject>();
        foreach ((string path, JsonNode? methods) in paths)
            foreach ((string method, JsonNode? operation) in methods!.AsObject())
                routes.Add((method.ToUpperInvariant(), Shape(path)), operation!.AsObject());

        // Match explicit extensions before inferring a missing suffix on a shorter template.
        var builders = new List<(string File, string Template, string Path)>();
        foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            string code = File.ReadAllText(file);
            Match constructor = Constructor().Match(code);
            if (!constructor.Success)
                continue;
            string template = constructor.Groups[1].Value;
            string path = template.Split("{?", 2)[0].Split('?', 2)[0];
            builders.Add((file, template, path));
        }

        foreach ((string file, string template, string path) in builders.OrderByDescending(b => Shape(b.Path).Length))
        {
            string code = File.ReadAllText(file);
            string shape = Shape(path.Length == 0 ? "/" : path);
            string updated = code;
            foreach (Match request in Request().Matches(code))
            {
                string method = request.Groups[1].Value;
                string corrected = template;
                if (!routes.Remove((method, shape), out JsonObject? operation))
                {
                    var candidates = routes.Keys.Where(k => k.Method == method && k.Path.StartsWith(shape + ".", StringComparison.Ordinal)
                        && !k.Path[shape.Length..].Contains('/')).ToArray();
                    if (candidates.Length != 1 || !routes.Remove(candidates[0], out operation))
                        throw new InvalidDataException($"Unexpected generated route {method} {shape}.");
                    corrected = template.Insert(path.Length, candidates[0].Path[shape.Length..]);
                }

                if (operation["parameters"] is JsonArray parameters)
                {
                    foreach (JsonNode? parameter in parameters.Where(p => p!["x-multi-segment"] != null))
                    {
                        string key = parameter!["name"]!.GetValue<string>();
                        corrected = corrected.Replace("{" + key + "}", "{+" + key + "}", StringComparison.Ordinal);
                    }
                }

                if (corrected == template)
                    continue;
                string original = request.Value + "UrlTemplate,";
                if (!updated.Contains(original, StringComparison.Ordinal))
                    throw new InvalidDataException($"Cannot repair the generated route {method} {shape}.");
                updated = updated.Replace(original, request.Value + "\"{+baseurl}" + corrected + "\",", StringComparison.Ordinal);
            }
            if (updated != code)
                File.WriteAllText(file, updated);
        }
        if (routes.Count > 0)
            throw new InvalidDataException($"Missing generated operations: {string.Join(", ", routes.Keys)}");
    }
}
