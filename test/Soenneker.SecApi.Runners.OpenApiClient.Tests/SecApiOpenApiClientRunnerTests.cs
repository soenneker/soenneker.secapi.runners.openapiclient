using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.SecApi.Runners.OpenApiClient.Utils;

namespace Soenneker.SecApi.Runners.OpenApiClient.Tests;

public sealed class SecApiOpenApiClientRunnerTests
{
    private const string Page = """
        # Example
        POST`https://api.sec-api.io/future/path`
        ## Authentication
        - Authorization: required header
        ## Request body
        - filter: required string
        - flags: optional array of string
        ## Response
        - entries: array of object
          - code: integer
          - labels: optional array of string
        ## Status codes
        | `200` | Success |
        | `429` | Retry later |
        """;

    [Test]
    public async Task DiscoversOnlyDistinctFirstPartyReferencePages()
    {
        string[] references = ReferenceSource.Discover("""
            ## Docs
            - [guide](/guides/one.md)
            ## API Reference
            - [entry](/new/v2/subpage.md)
            - [duplicate](https://sec-api.io/new/v2/subpage.md)
            - [external](https://invalid.example/new/other.md)
            - [traversal](/new/../other.md)
            ## Datasets
            - [other](/datasets/one.md)
            """.ReplaceLineEndings("\r\n"));
        await Assert.That(references.Length).IsEqualTo(1);
        await Assert.That(references[0]).IsEqualTo("new/v2/subpage");
    }

    [Test]
    public async Task MapsUnknownRoutesAndNestedFields()
    {
        JsonObject spec = Parse(Page);
        JsonNode operation = spec["paths"]!["/future/path"]!["post"]!;
        JsonNode schemas = spec["components"]!["schemas"]!;
        await Assert.That(operation["responses"]!["429"]!["description"]!.GetValue<string>()).IsEqualTo("Retry later");
        await Assert.That(schemas["NewRequest"]!["required"]![0]!.GetValue<string>()).IsEqualTo("filter");
        JsonNode entry = schemas["NewResponse"]!["properties"]!["entries"]!["items"]!;
        await Assert.That(entry["properties"]!["labels"]!["items"]!["type"]!.GetValue<string>()).IsEqualTo("string");
        await Assert.That(JsonNode.DeepEquals(spec, Parse(Page.ReplaceLineEndings("\r\n")))).IsTrue();
    }

    [Test]
    public async Task DerivesMultipleRoutesAndMediaTypesFromSubsections()
    {
        const string page = """
            # Archive
            GET `https://files.sec-api.io/catalog`
            ## Authentication
            - Authorization: required header
            ## Path parameters
            - id: required string
            ## Response
            ### Public list
            GET /catalog returns a bare JSON array. No API key is needed.
            - name: string
            ### Detail
            GET /files/<id> streams the record.
            - body: binary
            - Content-Type: response header
              image/png or image/jpeg
            ## Status codes
            | 200 | Success |
            """;
        JsonNode paths = Parse(page)["paths"]!;
        await Assert.That(paths["/catalog"]!["get"]!["security"]!.AsArray().Count).IsEqualTo(0);
        JsonNode op = paths["/files/{id}"]!["get"]!;
        await Assert.That(op["parameters"]![0]!["required"]!.GetValue<bool>()).IsTrue();
        await Assert.That(op["responses"]!["200"]!["content"]!.AsObject().Count).IsEqualTo(2);
    }

    [Test]
    public async Task PreservesVariantsIndependentOfDownloadOrder()
    {
        string variant = Page.Replace("code: integer", "amount: number");
        var first = new Dictionary<string, string> { ["a"] = Page, ["b"] = variant };
        var second = new Dictionary<string, string> { ["b"] = variant, ["a"] = Page };
        JsonObject spec = SecApiSpecification.Create(first);
        await Assert.That(JsonNode.DeepEquals(spec, SecApiSpecification.Create(second))).IsTrue();
        JsonNode fields = spec["components"]!["schemas"]!["PostFuturePathResponse"]!["properties"]!["entries"]!["items"]!["properties"]!;
        await Assert.That(fields.AsObject().Count).IsEqualTo(3);
    }

    [Test]
    public async Task NewPageLocationsAndOperationsPreserveExistingModelNames()
    {
        JsonObject baseline = Parse(Page);
        var pages = new Dictionary<string, string>
        {
            ["moved/renamed"] = Page,
            ["moved/addition"] = Page.Replace("/future/path", "/added").Replace("200", "201")
        };
        JsonObject next = SecApiSpecification.Create(pages, baseline);
        ContractGuard.Validate(next, baseline);
        await Assert.That(next["paths"]!.AsObject().Count).IsEqualTo(2);
        await Assert.That(next["paths"]!["/future/path"]!["post"]!["operationId"]!.GetValue<string>()).IsEqualTo("New");
    }

    [Test]
    public void RejectsIncompleteOrIncompatibleUpdates()
    {
        JsonObject baseline = Parse(Page);
        ContractGuard.Validate(Parse(Page.Replace("code: integer", "code: integer\n  - extra: string")), baseline);
        Reject(() => ReferenceSource.Discover("<html>maintenance</html>"));
        Reject(() => Parse(Page.Split("## Status codes")[0]));
        Reject(() => Parse(Page.Replace("code: integer", "code: unknown")));
        Reject(() => ContractGuard.Validate(Parse(Page.Replace("code: integer", "code: number")), baseline));
        Reject(() => ContractGuard.Validate(Parse(Page.Replace("code: integer", "other: string")), baseline));
        Reject(() => ContractGuard.Validate(Parse(Page.Replace("future/path", "elsewhere")), baseline));
    }

    private static JsonObject Parse(string markdown) =>
        SecApiSpecification.Create(new Dictionary<string, string> { ["any/new"] = markdown });

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("Expected invalid reference data to be rejected.");
    }
}
