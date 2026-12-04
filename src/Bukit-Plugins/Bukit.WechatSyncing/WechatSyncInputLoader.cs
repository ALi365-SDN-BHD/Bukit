using System.Text.Json;
using Bukit.Shared;

namespace Bukit.WechatSyncing;

public static class WechatSyncInputLoader
{
    private const string ManifestSchema = "https://bukit.dev/schemas/agent-manifest.v1.json";
    // Minor versions of the v1 manifest only add optional fields, so any 1.<n> reads the same; a new major does not.
    private const string ManifestSchemaMajorPrefix = "1.";

    public static async Task<WechatSyncContext> LoadAsync(
        string rootDir,
        string outputDir,
        string? manifestPath,
        string siteName,
        string? siteUrl,
        string baseUrl,
        string? mediaDownloadDir,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        rootDir = Path.GetFullPath(rootDir);
        outputDir = ResolveUnderRoot(rootDir, rootDir, outputDir, "--output");
        manifestPath = string.IsNullOrWhiteSpace(manifestPath)
            ? ResolveOutputPath(outputDir, "agent-manifest.json", "agent manifest")
            : ResolveUnderRoot(rootDir, rootDir, manifestPath, "--manifest");

        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException("wechat-sync requires agent-manifest.json. Run bukit build before syncing.", manifestPath);
        }

        await using var stream = File.OpenRead(manifestPath);
        var manifest = await JsonSerializer.DeserializeAsync(
            stream,
            WechatSyncInputJsonContext.Default.ContentProjectionAgentManifest,
            cancellationToken);
        if (manifest is null)
        {
            throw new InvalidOperationException($"wechat-sync manifest is empty or invalid: {manifestPath}");
        }

        ValidateManifest(manifest, manifestPath);

        var routed = new List<(WechatSyncItem Item, WechatSyncRoute Route)>();
        var documents = manifest.Documents;
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var jsonUrl = document.Representations
                .FirstOrDefault(x => x.Kind.Equals("json", StringComparison.OrdinalIgnoreCase))
                ?.Url;
            if (string.IsNullOrWhiteSpace(jsonUrl))
            {
                logger.Warn($"plugin wechat-sync manifest document has no json representation: {document.Id}");
                continue;
            }

            var jsonPath = ResolveOutputPath(outputDir, Uri.UnescapeDataString(NormalizeHtmlLocatorUrl(jsonUrl, baseUrl)), "content json");
            if (!File.Exists(jsonPath))
            {
                throw new InvalidDataException($"wechat-sync content json missing: {jsonUrl} ({jsonPath})");
            }

            await using var jsonStream = File.OpenRead(jsonPath);
            var content = await JsonSerializer.DeserializeAsync(
                jsonStream,
                WechatSyncInputJsonContext.Default.ContentProjectionDocument,
                cancellationToken);
            if (content is null)
            {
                throw new InvalidDataException($"wechat-sync content json invalid: {jsonUrl} ({jsonPath})");
            }

            ValidateContent(content, jsonUrl, jsonPath);

            var routeUrl = ResolveRouteUrl(document.Route, content.Route, baseUrl);
            var htmlUrl = document.Representations
                .FirstOrDefault(x => x.Kind.Equals("html", StringComparison.OrdinalIgnoreCase))
                ?.Url;
            var htmlLocatorUrl = ResolveHtmlLocatorUrl(htmlUrl, routeUrl, siteUrl);
            var outputPath = InferHtmlOutputPath(htmlLocatorUrl, baseUrl);
            var renderedHtml = TryReadRenderedHtml(outputDir, outputPath);
            var bodyHtml = !string.IsNullOrWhiteSpace(content.Body) ? content.Body : renderedHtml;

            var meta = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["sourceKey"] = content.Source ?? document.Source ?? content.Collection,
                ["source"] = content.Source ?? document.Source ?? content.Collection,
                ["sourceId"] = content.Id,
                ["summary"] = content.Summary ?? string.Empty,
                ["originalSource"] = content.OriginalSource ?? string.Empty,
                ["syncStatus"] = content.SyncStatus ?? string.Empty,
                ["manifestReviewStatus"] = document.ReviewStatus ?? string.Empty,
                ["reviewStatus"] = content.ReviewStatus ?? string.Empty
            };
            if (content.ExpiresAt is { } expiresAt)
            {
                meta["expiresAt"] = expiresAt;
            }

            var fields = new Dictionary<string, WechatSyncField>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = new("text", content.Type),
                ["collection"] = new("text", content.Collection),
                ["language"] = new("text", content.Language)
            };

            var media = content.Media ?? [];
            var cover = media.FirstOrDefault(x =>
                x.Kind.Equals("image", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(x.Url));
            if (cover is not null)
            {
                fields["cover"] = new WechatSyncField("text", cover.Url);
            }

            var item = new WechatSyncItem(
                content.Id,
                content.Title,
                content.Slug,
                content.PublishedAt,
                bodyHtml,
                meta,
                fields);
            routed.Add((item, new WechatSyncRoute(routeUrl, outputPath, string.Empty)));
        }

        return new WechatSyncContext
        {
            RootDir = rootDir,
            OutputDir = outputDir,
            BaseUrl = baseUrl,
            SiteName = siteName,
            SiteUrl = siteUrl,
            MediaDownloadDir = mediaDownloadDir,
            Routed = routed,
            Logger = logger
        };
    }

    private static bool IsSupportedSchemaVersion(string? version)
        => version is not null &&
           version.StartsWith(ManifestSchemaMajorPrefix, StringComparison.Ordinal) &&
           version.Length > ManifestSchemaMajorPrefix.Length &&
           version.AsSpan(ManifestSchemaMajorPrefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;

    private static void ValidateManifest(ContentProjectionAgentManifest manifest, string path)
    {
        if (!string.Equals(manifest.Schema, ManifestSchema, StringComparison.Ordinal) ||
            !IsSupportedSchemaVersion(manifest.SchemaVersion) ||
            manifest.GeneratedAt == default ||
            manifest.Documents is null)
        {
            throw new InvalidDataException($"wechat-sync manifest is invalid or unsupported: {path}");
        }

        foreach (var document in manifest.Documents)
        {
            if (document is null ||
                string.IsNullOrWhiteSpace(document.Id) ||
                string.IsNullOrWhiteSpace(document.CanonicalId) ||
                string.IsNullOrWhiteSpace(document.Route) ||
                document.Language is null ||
                document.ReviewStatus is null ||
                document.Entities is null ||
                document.Representations is null ||
                document.PublishedAt == default)
            {
                throw new InvalidDataException($"wechat-sync manifest document is invalid: {path}");
            }

            foreach (var representation in document.Representations)
            {
                if (representation is null ||
                    string.IsNullOrWhiteSpace(representation.Kind) ||
                    string.IsNullOrWhiteSpace(representation.Url))
                {
                    throw new InvalidDataException($"wechat-sync manifest representation is invalid: {path}");
                }
            }
        }
    }

    private static void ValidateContent(ContentProjectionDocument content, string jsonUrl, string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(content.Id) ||
            string.IsNullOrWhiteSpace(content.Title) ||
            string.IsNullOrWhiteSpace(content.ReviewStatus) ||
            content.PublishedAt == default)
        {
            throw new InvalidDataException($"wechat-sync content json invalid: {jsonUrl} ({jsonPath})");
        }
    }

    internal static string ResolveUnderRoot(string rootDir, string workingDir, string value, string name)
    {
        var combined = Path.IsPathRooted(value)
            ? value
            : Path.Combine(workingDir, value);
        var full = Path.GetFullPath(combined);
        var root = Path.GetFullPath(rootDir);
        if (!PathUtils.IsSameOrSubPathOf(full, root))
        {
            throw new InvalidOperationException($"{name} must stay under the project root.");
        }

        return full;
    }

    private static string ResolveRouteUrl(string manifestRoute, string? contentRoute, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(contentRoute))
        {
            return manifestRoute;
        }

        // Avoid doubling the language segment when a variant manifest (baseUrl ending in /<lang>)
        // pairs with a language-prefixed content projection route (/<lang>/...).
        var baseSegments = baseUrl.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (baseSegments.Length > 0 && !string.IsNullOrWhiteSpace(manifestRoute))
        {
            var lastSegment = baseSegments[^1];
            var normalizedContent = "/" + contentRoute.Trim().Trim('/') + "/";
            var normalizedManifest = manifestRoute.Trim() == "/" ? "/" : "/" + manifestRoute.Trim().Trim('/') + "/";
            var expectedPrefixed = normalizedManifest == "/"
                ? $"/{lastSegment}/"
                : $"/{lastSegment}{normalizedManifest}";
            if (string.Equals(normalizedContent, expectedPrefixed, StringComparison.OrdinalIgnoreCase))
            {
                return manifestRoute;
            }
        }

        return contentRoute;
    }

    private static string ResolveHtmlLocatorUrl(string? htmlUrl, string routeUrl, string? siteUrl)
    {
        if (string.IsNullOrWhiteSpace(htmlUrl))
        {
            return routeUrl;
        }

        var candidate = htmlUrl.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return candidate;
        }

        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var siteUri) ||
            !string.Equals(uri.Authority, siteUri.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return routeUrl;
        }

        return candidate;
    }

    internal static string InferHtmlOutputPath(string routeUrl, string? baseUrl = null)
    {
        var route = NormalizeHtmlLocatorUrl(routeUrl, baseUrl);
        if (route.Length == 0 || route == "/")
        {
            return "index.html";
        }

        route = route.TrimStart('/');
        if (route.EndsWith('/'))
        {
            return route + "index.html";
        }

        return Path.HasExtension(route)
            ? route
            : route + "/index.html";
    }

    private static string NormalizeHtmlLocatorUrl(string? url, string? baseUrl)
    {
        var route = (url ?? string.Empty).Trim();
        if (route.Length == 0)
        {
            return string.Empty;
        }

        if (Uri.TryCreate(route, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            route = uri.AbsolutePath;
        }

        var normalizedBase = string.IsNullOrWhiteSpace(baseUrl) ? "/" : baseUrl.Trim();
        if (!normalizedBase.StartsWith('/'))
        {
            normalizedBase = "/" + normalizedBase;
        }

        normalizedBase = normalizedBase.Length > 1 ? normalizedBase.TrimEnd('/') : "/";
        if (normalizedBase == "/")
        {
            return route;
        }

        if (route.Equals(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        return route.StartsWith(normalizedBase + "/", StringComparison.OrdinalIgnoreCase)
            ? route[normalizedBase.Length..]
            : route;
    }

    private static string ResolveOutputPath(string outputDir, string relativePath, string name)
    {
        var rel = (relativePath ?? string.Empty).Trim().TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(outputDir, rel));
        var root = Path.GetFullPath(outputDir);
        if (!PathUtils.IsSameOrSubPathOf(full, root))
        {
            throw new InvalidOperationException($"{name} must stay under the build output directory.");
        }

        return full;
    }

    private static string? TryReadRenderedHtml(string outputDir, string outputPath)
    {
        var path = ResolveOutputPath(outputDir, outputPath, "rendered html");
        if (!File.Exists(path))
        {
            return null;
        }

        return File.ReadAllText(path);
    }
}
