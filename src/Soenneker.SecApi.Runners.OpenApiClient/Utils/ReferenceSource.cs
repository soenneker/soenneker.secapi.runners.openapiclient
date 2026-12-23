using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Soenneker.SecApi.Runners.OpenApiClient.Utils;

internal sealed partial class ReferenceSource(ILogger<ReferenceSource> logger)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        BaseAddress = new Uri("https://sec-api.io/"),
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    [GeneratedRegex(@"(?im)^##[ \t]+(?:API )?Reference[ \t]*\r?$([\s\S]*?)(?=^##[ \t]|\z)")]
    private static partial Regex ReferenceSection();

    [GeneratedRegex(@"\((?:https://sec-api\.io)?/([a-zA-Z0-9_-]+(?:/[a-zA-Z0-9_-]+)+)\.md\)")]
    private static partial Regex ReferenceLink();

    internal static string[] Discover(string index)
    {
        Match section = ReferenceSection().Match(index);
        string[] names = ReferenceLink().Matches(section.Groups[1].Value).Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 0)
            throw new InvalidDataException("No Markdown pages found in the API reference section of llms.txt.");
        return names;
    }

    public async Task<IReadOnlyDictionary<string, string>> Load(CancellationToken token)
    {
        string[] names = Discover(await Get("llms.txt", token));
        var pages = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(names, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (name, ct) => pages[name] = await Get($"{name}.md", ct));
        logger.LogInformation("Downloaded {Count} SEC API references", pages.Count);
        return pages;
    }

    private async Task<string> Get(string path, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(path, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string text = await response.Content.ReadAsStringAsync(token);
                if (!text.TrimStart().StartsWith('#'))
                    throw new InvalidDataException($"Expected Markdown at {path}.");
                return text.ReplaceLineEndings("\n");
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", path, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}
