using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BlackBeaconLauncher;

internal sealed record ReleaseNewsItem(
    string TagName,
    string Name,
    DateTimeOffset? PublishedAt,
    bool Prerelease,
    string HtmlUrl,
    string BodyText);

internal static class NewsService
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/KoDPlayz/Monolith-WinHost/releases?per_page=10";
    public const string ReleasesPageUrl = "https://github.com/KoDPlayz/Monolith-WinHost/releases";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MonolithWinHostLauncher");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        return client;
    }

    public static async Task<(List<ReleaseNewsItem> Items, string Error)> FetchReleasesAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(ReleasesApiUrl, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (new List<ReleaseNewsItem>(), $"GitHub API returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (new List<ReleaseNewsItem>(), "Unexpected GitHub releases response format.");
            }

            var items = new List<ReleaseNewsItem>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string tag = el.TryGetProperty("tag_name", out var pTag) ? (pTag.GetString() ?? "") : "";
                string name = el.TryGetProperty("name", out var pName) ? (pName.GetString() ?? "") : "";
                string htmlUrl = el.TryGetProperty("html_url", out var pUrl) ? (pUrl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;
                bool prerelease = el.TryGetProperty("prerelease", out var pPre) && pPre.ValueKind == JsonValueKind.True;
                string bodyRaw = el.TryGetProperty("body", out var pBody) ? (pBody.GetString() ?? "") : "";

                DateTimeOffset? pub = null;
                if (el.TryGetProperty("published_at", out var pPub) && pPub.ValueKind == JsonValueKind.String)
                {
                    if (DateTimeOffset.TryParse(pPub.GetString(), out var parsed))
                        pub = parsed;
                }

                items.Add(new ReleaseNewsItem(
                    tag,
                    string.IsNullOrWhiteSpace(name) ? tag : name,
                    pub,
                    prerelease,
                    htmlUrl,
                    FormatMarkdownToPlainText(bodyRaw)));
            }

            return (items, "");
        }
        catch (OperationCanceledException)
        {
            return (new List<ReleaseNewsItem>(), "Request timed out while loading release notes.");
        }
        catch (Exception ex)
        {
            return (new List<ReleaseNewsItem>(), $"Failed to load release notes: {ex.Message}");
        }
    }

    public static string FormatMarkdownToPlainText(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "No release notes provided.";

        string text = markdown.Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = text.Split('\n');
        var sb = new StringBuilder();

        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            string trimmed = line.TrimStart();

            if (Regex.IsMatch(trimmed, @"^#{1,6}\s+"))
            {
                string heading = Regex.Replace(trimmed, @"^#{1,6}\s+", "").Trim();
                heading = StripInlineMarkdown(heading);
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine(heading.ToUpperInvariant());
            }
            else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
            {
                int indent = Math.Min(4, (line.Length - trimmed.Length) / 2);
                string content = StripInlineMarkdown(trimmed.Substring(2).Trim());
                sb.Append(new string(' ', indent * 2));
                sb.Append("• ");
                sb.AppendLine(content);
            }
            else if (trimmed.Length == 0)
            {
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine(StripInlineMarkdown(trimmed));
            }
        }

        // Collapse excessive blank lines
        string result = Regex.Replace(sb.ToString(), @"(\r?\n){3,}", Environment.NewLine + Environment.NewLine);
        return result.Trim();
    }

    private static string StripInlineMarkdown(string s)
    {
        s = Regex.Replace(s, @"\*\*(.+?)\*\*", "$1");
        s = Regex.Replace(s, @"__(.+?)__", "$1");
        s = Regex.Replace(s, @"`([^`]+)`", "$1");
        s = Regex.Replace(s, @"\[([^\]]+)\]\(([^)]+)\)", "$1 ($2)");
        return s;
    }
}
