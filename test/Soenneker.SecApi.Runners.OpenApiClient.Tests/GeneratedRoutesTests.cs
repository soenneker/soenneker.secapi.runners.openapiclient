using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.SecApi.Runners.OpenApiClient.Utils;

namespace Soenneker.SecApi.Runners.OpenApiClient.Tests;

public sealed class GeneratedRoutesTests
{
    [Test]
    public async Task RepairsOnlyTheMissingSuffixWhenExtensionsShareAPath()
    {
        const string builder = """
            base(requestAdapter, "{+baseurl}/reports/{id}", pathParameters)
            new RequestInformation(Method.GET, UrlTemplate, PathParameters);
            """;
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string first = Path.Combine(directory, "Document.cs");
            string second = Path.Combine(directory, "Archive.cs");
            File.WriteAllText(first, builder);
            File.WriteAllText(second, builder.Replace("{id}", "{id}.zip"));
            JsonObject paths = JsonNode.Parse("""
                {"/reports/{name}.json":{"get":{}}, "/reports/{name}.zip":{"get":{}}}
                """)!.AsObject();
            GeneratedRoutes.VerifyAndRepair(directory, paths);
            await Assert.That(File.ReadAllText(first)).Contains("\"{+baseurl}/reports/{id}.json\"");
            await Assert.That(File.ReadAllText(second)).IsEqualTo(builder.Replace("{id}", "{id}.zip"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
