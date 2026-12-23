using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal sealed partial record ReferencePage(string Source, string Method, string Host, string Path, string Title,
    Dictionary<string, string> Sections, string Response, bool SharedParameters = false)
{
    [GeneratedRegex(@"(?im)^[ \t]*`?(GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS)[ \t]*`?[ \t]*https://([a-z0-9.-]+\.sec-api\.io)([/a-zA-Z0-9_.{}<>-]*)(?:\?[^`\n ]+)?`?[ \t]*$")]
    private static partial Regex Endpoint();

    [GeneratedRegex(@"(?m)^##[ \t]+([^\n]+)\n")]
    private static partial Regex Headings();

    [GeneratedRegex(@"(?im)^[ \t]*`?(GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS)[ \t]+`?(/[a-zA-Z0-9_./{}<>-]+)`?(?:\s|$)")]
    private static partial Regex SubRoute();

    [GeneratedRegex(@"(?m)^###[ \t]+")]
    private static partial Regex Subheadings();

    internal static IEnumerable<ReferencePage> Parse(string source, string markdown)
    {
        string text = markdown.ReplaceLineEndings("\n");
        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        MatchCollection headings = Headings().Matches(text);
        for (int i = 0; i < headings.Count; i++)
        {
            Match heading = headings[i];
            int end = i + 1 == headings.Count ? text.Length : headings[i + 1].Index;
            string label = heading.Groups[1].Value.Trim().TrimEnd(':');
            if (!sections.TryAdd(label, text[(heading.Index + heading.Length)..end].Trim()))
                throw new InvalidDataException($"Duplicate heading {label} in {source}.");
        }

        Match endpoint = Endpoint().Match(text[..(headings.Count == 0 ? text.Length : headings[0].Index)]);
        if (!endpoint.Success || !sections.TryGetValue("Response", out string? response) ||
            !sections.ContainsKey("Status codes") || !sections.TryGetValue("Authentication", out string? auth) ||
            !auth.Contains("Authorization:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Incomplete or unsupported API reference: {source}.");

        string title = text.Split('\n', 2)[0].TrimStart('#', ' ').Split(" | ")[0].Replace(" API Reference", "");
        var page = new ReferencePage(source, endpoint.Groups[1].Value.ToLowerInvariant(), endpoint.Groups[2].Value.ToLowerInvariant(),
            Normalize(endpoint.Groups[3].Value), title, sections, response);

        // A subsection can describe another HTTP operation or a variant of the same payload.
        string[] parts = Subheadings().Split(response);
        if (parts.Length == 1 || !parts.Skip(1).Any(s => SubRoute().IsMatch(s)))
        {
            yield return page;
            yield break;
        }

        bool includesPrimary = false;
        foreach (string part in parts.Skip(1))
        {
            Match route = SubRoute().Match(part);
            if (!route.Success)
                throw new InvalidDataException($"Ambiguous operation subsection in {source}.");
            string path = Normalize(route.Groups[2].Value);
            string method = route.Groups[1].Value.ToLowerInvariant();
            includesPrimary |= path == page.Path && method == page.Method;
            yield return page with
            {
                Path = path, Method = method, SharedParameters = true,
                Title = part.Split('\n', 2)[0].Replace(" response", "").Trim(), Response = part
            };
        }
        if (!includesPrimary)
            throw new InvalidDataException($"Subsections omit the advertised operation in {source}.");
    }

    internal IEnumerable<string> ResponseParts() => Subheadings().Split(Response);

    private static string Normalize(string path) => path.Length == 0 ? "/" : path.Replace('<', '{').Replace('>', '}');
}
