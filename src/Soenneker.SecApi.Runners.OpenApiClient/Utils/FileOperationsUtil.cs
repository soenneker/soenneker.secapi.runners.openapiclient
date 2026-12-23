using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Git.Util.Abstract;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.SecApi.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal sealed class FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, ReferenceSource source,
    IGitUtil git, IDotnetUtil dotnet, IKiotaUtil kiota, IOpenApiFixer fixer) : IFileOperationsUtil
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, NewLine = "\n" };

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        var references = await source.Load(cancellationToken);
        string? local = configuration["SecApi:LocalDirectory"];
        bool publish = string.IsNullOrWhiteSpace(local);
        string root = publish
            ? await git.CloneToTempDirectory("https://github.com/soenneker/soenneker.secapi.openapiclient", cancellationToken: cancellationToken)
            : Path.GetFullPath(local!);
        string project = Path.Combine(root, "src", Constants.Library);
        string projectFile = Path.Combine(project, Constants.Library + ".csproj");
        if (!File.Exists(projectFile))
            throw new InvalidDataException("Missing SEC API client project.");

        string spec = Path.Combine(root, "openapi.json");
        JsonObject? previous = File.Exists(spec) ? JsonNode.Parse(await File.ReadAllTextAsync(spec, cancellationToken))!.AsObject() : null;
        if (publish && previous is null)
            throw new InvalidDataException("Refusing to publish without a baseline OpenAPI document.");

        JsonObject candidate = SecApiSpecification.Create(references, previous);
        ContractGuard.Validate(candidate, previous);
        logger.LogInformation("Validated {Count} SEC API paths", candidate["paths"]!.AsObject().Count);
        if (JsonNode.DeepEquals(candidate, previous) && File.Exists(Path.Combine(project, "SecApiOpenApiClient.cs")) &&
            File.Exists(Path.Combine(root, "openapi.fixed.json")))
        {
            logger.LogInformation("SEC API reference is unchanged. Skipping generation.");
            return;
        }

        // Build from an empty source tree. Stale files cannot mask a failed generator.
        string stage = Directory.CreateTempSubdirectory("secapi-").FullName;
        try
        {
            string generated = Path.Combine(stage, "src", Constants.Library);
            Directory.CreateDirectory(generated);
            string stagedProject = Path.Combine(generated, Constants.Library + ".csproj");
            File.Copy(projectFile, stagedProject);
            string input = Path.Combine(stage, "openapi.json");
            string fixedSpec = Path.Combine(stage, "openapi.fixed.json");
            await File.WriteAllTextAsync(input, candidate.ToJsonString(Options) + "\n", cancellationToken);
            await fixer.Fix(input, fixedSpec, cancellationToken);
            await kiota.Generate(fixedSpec, "SecApiOpenApiClient", Constants.Library, stage, cancellationToken);
            await fixer.RepairGeneratedClient(generated, cancellationToken);
            GeneratedRoutes.VerifyAndRepair(generated, candidate["paths"]!.AsObject());
            if (!File.Exists(Path.Combine(generated, "SecApiOpenApiClient.cs")))
                throw new InvalidDataException("Kiota did not produce the expected SEC API client and models.");

            await dotnet.Restore(stagedProject, cancellationToken: cancellationToken);
            if (!await dotnet.Build(stagedProject, true, "Release", false, cancellationToken: cancellationToken))
                throw new InvalidOperationException("Generated SEC API client did not build.");

            cancellationToken.ThrowIfCancellationRequested();
            CopyGenerated(generated, project);
            File.Copy(fixedSpec, Path.Combine(root, "openapi.fixed.json"), true);
            File.Copy(input, spec, true);
            if (publish)
                await git.CommitAndPush(root, "Update SEC API client from API reference", EnvironmentUtil.GetVariableStrict("GH__TOKEN"),
                    EnvironmentUtil.GetVariableStrict("GIT__NAME"), EnvironmentUtil.GetVariableStrict("GIT__EMAIL"), cancellationToken);
        }
        finally
        {
            Directory.Delete(stage, true);
        }
    }

    private static void CopyGenerated(string generated, string project)
    {
        foreach (string file in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(project, file);
            if (!IsBuildOutput(relative) && !File.Exists(Path.Combine(generated, relative)) &&
                File.ReadLines(file).Take(3).Any(line => line.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)))
                File.Delete(file);
        }
        foreach (string file in Directory.EnumerateFiles(generated, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(generated, file);
            if (IsBuildOutput(relative) || !(file.EndsWith(".cs", StringComparison.Ordinal) || Path.GetFileName(file) == "kiota-lock.json"))
                continue;
            string destination = Path.Combine(project, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }

    private static bool IsBuildOutput(string relative) => relative.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj";
}
