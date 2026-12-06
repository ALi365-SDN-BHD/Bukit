using System.Text.Json;

namespace Bukit.Engine.PublishAuditRules;

internal static class RepresentationAuditRules
{
    internal const string MissingFileCode = "publish.representation_file_missing";
    private const string MissingFileSeparator = " representation but the file is missing: ";

    // Worker reports carry the diagnostic text. Scope only its file argument, never a route
    // substring inside a filename. The producer and the merge use the same separator.
    internal static string ScopeMissingFileMessage(string message, string outputPrefix)
    {
        var separator = message.IndexOf(MissingFileSeparator, StringComparison.Ordinal);
        return outputPrefix.Length == 0 || separator < 0
            ? message
            : message.Insert(separator + MissingFileSeparator.Length, BuildPathUtils.NormalizeRelPath(outputPrefix) + "/");
    }

    internal static void Analyze(PublishDocument document, string outputDir, List<PublishAuditIssue> issues)
    {
        using var agentManifest = new AgentManifestSnapshot(Path.Combine(outputDir, "agent-manifest.json"));
        Analyze(document, outputDir, issues, agentManifest);
    }

    /// <param name="agentManifest">Shared by every document of one audit run, so the manifest is parsed once.</param>
    internal static void Analyze(PublishDocument document, string outputDir, List<PublishAuditIssue> issues, AgentManifestSnapshot agentManifest)
    {
        var requiredKinds = PublishRepresentationRegistry.DocumentKinds();
        if (requiredKinds.Any(kind => !document.RepresentationKinds.Contains(kind, StringComparer.OrdinalIgnoreCase)))
        {
            issues.Add(new PublishAuditIssue("error", "publish.representation_missing", document.RouteUrl, "Published content is missing one or more required representations (html/semantic-html/json/markdown)."));
        }

        if (document.ContentRecord is null)
        {
            return;
        }

        AnalyzeProjectionFile(document, outputDir, "json", ".json", issues);
        AnalyzeProjectionFile(document, outputDir, "markdown", ".md", issues);
        AnalyzeJsonProjection(document, outputDir, issues);
        AnalyzeMarkdownProjection(document, outputDir, issues);
        AnalyzeAgentManifest(document, agentManifest, issues);
    }

    private static void AnalyzeProjectionFile(
        PublishDocument document,
        string outputDir,
        string kind,
        string extension,
        List<PublishAuditIssue> issues)
    {
        if (!document.RepresentationKinds.Contains(kind, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var paths = BuildProjectionPathCandidates(document, outputDir, extension);
        if (paths.Any(File.Exists))
        {
            return;
        }

        var relativePath = Path.GetRelativePath(outputDir, paths[0]).Replace(Path.DirectorySeparatorChar, '/');
        issues.Add(new PublishAuditIssue("error", MissingFileCode, document.RouteUrl, $"Published content declares {kind}{MissingFileSeparator}{relativePath}."));
    }

    private static IReadOnlyList<string> BuildProjectionPathCandidates(PublishDocument document, string outputDir, string extension)
    {
        var kind = extension == ".json" ? "json" : "markdown";
        var actual = document.ProjectionOutputs.FirstOrDefault(x => x.Kind == kind);
        var relative = actual?.Path ?? document.ProjectionStem + extension;
        return [FileWriter.GetSafeFullPath(outputDir, relative)];
    }

    private static void AnalyzeJsonProjection(PublishDocument document, string outputDir, List<PublishAuditIssue> issues)
    {
        var path = FindProjectionPath(document, outputDir, ".json");
        if (path is null)
        {
            return;
        }

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            var publicId = document.ContentRecord is null
                ? null
                : PublicContentProjectionPolicy.ResolvePublicId(document.ContentRecord, document.RouteUrl);
            var publicEntities = document.ContentRecord is null
                ? document.EntityNames
                : PublicContentProjectionPolicy.SanitizeEntities(document.ContentRecord).Select(entity => entity.Name).ToArray();
            var mismatch = !RouteEquals(ReadString(root, "route"), document) ||
                           (publicId is not null && !StringEquals(ReadString(root, "id"), publicId)) ||
                           (publicId is not null && !StringEquals(ReadString(root, "canonicalUrlKey"), publicId)) ||
                           !StringEquals(ReadString(root, "language"), document.Language) ||
                           !StringEquals(ReadString(root, "reviewStatus"), document.ReviewStatus) ||
                           root.TryGetProperty("source", out _) ||
                           !ContainsEntities(root, publicEntities);
            if (mismatch)
            {
                issues.Add(new PublishAuditIssue("error", "publish.representation_json_mismatch", document.RouteUrl, "JSON content representation does not match the publish document identity, language, trust, provenance, or entities."));
            }
        }
        catch (JsonException ex)
        {
            issues.Add(new PublishAuditIssue("error", "publish.representation_json_invalid", document.RouteUrl, $"JSON content representation is invalid JSON: {ex.Message}"));
        }
    }

    private static void AnalyzeMarkdownProjection(PublishDocument document, string outputDir, List<PublishAuditIssue> issues)
    {
        var path = FindProjectionPath(document, outputDir, ".md");
        if (path is null)
        {
            return;
        }

        var markdown = File.ReadAllText(path).ReplaceLineEndings("\n");
        // Check only the metadata header, which ends at the writer's first own section:
        // body lists may legitimately contain "- Source:" text.
        var section = MarkdownSectionStart(markdown);
        if (section >= 0) markdown = markdown[..section];
        var route = ReadMarkdownValue(markdown, "- Route:");
        var mismatch = !RouteEquals(route, document) ||
                       (document.Language is not null && !markdown.Contains($"- Language: {document.Language}", StringComparison.Ordinal)) ||
                       (document.ReviewStatus is not null && !markdown.Contains($"- Review Status: {document.ReviewStatus}", StringComparison.Ordinal)) ||
                       markdown.Contains("- Source:", StringComparison.Ordinal);
        if (mismatch)
        {
            issues.Add(new PublishAuditIssue("error", "publish.representation_markdown_mismatch", document.RouteUrl, "Markdown content representation does not match the publish document route, language, review status, or provenance."));
        }
    }

    private static void AnalyzeAgentManifest(PublishDocument document, AgentManifestSnapshot manifest, List<PublishAuditIssue> issues)
    {
        if (!document.Indexable || !manifest.Exists)
        {
            return;
        }

        if (manifest.InvalidJsonMessage is not null)
        {
            issues.Add(new PublishAuditIssue("error", "publish.manifest_invalid", document.RouteUrl, $"Agent manifest is invalid JSON: {manifest.InvalidJsonMessage}"));
            return;
        }

        var documents = manifest.Documents;
        if (documents is null)
        {
            issues.Add(new PublishAuditIssue("error", "publish.manifest_invalid", document.RouteUrl, "Agent manifest is missing a documents array."));
            return;
        }

        var manifestDocument = FindManifestDocumentByRoute(documents, manifest, document);
        if (manifestDocument is null)
        {
            for (var i = 0; i < documents.Length; i++)
            {
                if (StringEquals(manifest.Id(i), document.SourceItemId) ||
                    StringEquals(manifest.CanonicalId(i), document.ContentRecord?.Identity.CanonicalUrlKey))
                {
                    if (ManifestLanguageMatches(manifest.Language(i), document))
                    {
                        manifestDocument = documents[i];
                        break;
                    }
                }
            }
        }

        if (manifestDocument is null)
        {
            return;
        }

        var value = manifestDocument.Value;
        var publicId = document.ContentRecord is null
            ? null
            : PublicContentProjectionPolicy.ResolvePublicId(document.ContentRecord, document.RouteUrl);
        var publicEntities = document.ContentRecord is null
            ? document.EntityNames
            : PublicContentProjectionPolicy.SanitizeEntities(document.ContentRecord).Select(entity => entity.Name).ToArray();
        var mismatch = !RouteEquals(ReadString(value, "route"), document) ||
                       (publicId is not null && !StringEquals(ReadString(value, "id"), publicId)) ||
                       (publicId is not null && !StringEquals(ReadString(value, "canonicalId"), publicId)) ||
                       !StringEquals(ReadString(value, "language"), document.Language) ||
                       !StringEquals(ReadString(value, "reviewStatus"), document.ReviewStatus) ||
                       value.TryGetProperty("source", out _) ||
                       !ContainsManifestEntities(value, publicEntities);
        if (mismatch)
        {
            issues.Add(new PublishAuditIssue("error", "publish.manifest_mismatch", document.RouteUrl, BuildManifestMismatchMessage(value, document)));
        }
    }

    private static JsonElement? FindManifestDocumentByRoute(JsonElement[] documents, AgentManifestSnapshot manifest, PublishDocument document)
    {
        // An exact route match always wins over a prefix-only match, wherever it appears in the manifest:
        // /posts/foo/ must not pick an earlier /foo/ entry through the first-segment fallback.
        for (var i = 0; i < documents.Length; i++)
        {
            var route = manifest.Route(i);
            if (!string.IsNullOrWhiteSpace(route) && StringEquals(route, document.RouteUrl))
            {
                return documents[i];
            }
        }

        for (var i = 0; i < documents.Length; i++)
        {
            // A route that matches only after adding the document's first output segment (a per-language
            // manifest with unprefixed routes) must also agree on language: the merged manifest of a root
            // default language lists /index/ (default language) next to /zh-CN/index/.
            if (RouteEquals(manifest.Route(i), document) && ManifestLanguageMatches(manifest.Language(i), document))
            {
                return documents[i];
            }
        }

        return null;
    }

    private static string? FindProjectionPath(PublishDocument document, string outputDir, string extension)
        => BuildProjectionPathCandidates(document, outputDir, extension).FirstOrDefault(File.Exists);

    internal static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;

    private static bool StringEquals(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right))
        {
            return true;
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ManifestLanguageMatches(string? language, PublishDocument document)
    {
        if (string.IsNullOrWhiteSpace(document.Language))
        {
            return true;
        }

        return string.Equals(language, document.Language, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildManifestMismatchMessage(JsonElement value, PublishDocument document)
        => "Agent manifest document does not match the publish-safe identity, language, trust, or entities. " +
           $"Expected route={document.RouteUrl}, language={document.Language ?? "-"}, reviewStatus={document.ReviewStatus ?? "-"}; " +
           $"actual route={ReadString(value, "route") ?? "-"}, language={ReadString(value, "language") ?? "-"}, reviewStatus={ReadString(value, "reviewStatus") ?? "-"}.";

    private static bool RouteEquals(string? actual, PublishDocument document)
    {
        if (StringEquals(actual, document.RouteUrl))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var normalizedActual = NormalizeRoute(actual);
        var normalizedExpected = NormalizeRoute(document.RouteUrl);
        var normalizedBaseUrl = NormalizeBasePrefix(document.ProjectionBaseUrl);
        if (!string.IsNullOrEmpty(normalizedBaseUrl))
        {
            // Merged audit with non-root baseUrl: document.RouteUrl carries baseUrl + language root.
            if (string.Equals(CombinePrefix(normalizedBaseUrl, normalizedActual), normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Variant audit: document.RouteUrl is variant-relative, actual carries the language root.
            var lastSegment = normalizedBaseUrl.Trim('/').Split('/')[^1];
            if (!string.IsNullOrEmpty(document.Language) &&
                string.Equals(lastSegment, document.Language.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CombinePrefix("/" + lastSegment, normalizedExpected), normalizedActual, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var normalizedOutputPath = document.OutputPath.Replace('\\', '/');
        var slash = normalizedOutputPath.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return false;
        }

        var firstSegment = normalizedOutputPath[..slash];
        if (string.Equals(firstSegment, "content", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var prefixedActual = CombinePrefix("/" + firstSegment.Trim('/'), normalizedActual);
        return string.Equals(prefixedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeBasePrefix(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }

        var trimmed = baseUrl.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    private static string CombinePrefix(string prefix, string normalizedRoute)
        => NormalizeRoute(prefix + (normalizedRoute == "/" ? "/" : normalizedRoute));

    private static string NormalizeRoute(string route)
    {
        var trimmed = route.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed == "/")
        {
            return "/";
        }

        return "/" + trimmed.Trim('/') + "/";
    }

    private static int MarkdownSectionStart(string markdown)
    {
        var entities = markdown.IndexOf("\n## Entities\n", StringComparison.Ordinal);
        var body = markdown.IndexOf("\n## Body\n", StringComparison.Ordinal);
        return entities < 0 || (body >= 0 && body < entities) ? body : entities;
    }

    private static string? ReadMarkdownValue(string markdown, string prefix)
    {
        using var reader = new StringReader(markdown);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return null;
    }

    private static bool ContainsEntities(JsonElement root, IReadOnlyList<string> expectedEntities)
    {
        if (expectedEntities.Count == 0)
        {
            return true;
        }

        if (!root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var names = entities.EnumerateArray()
            .Select(entity => ReadString(entity, "name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return expectedEntities.All(entity => names.Contains(entity));
    }

    private static bool ContainsManifestEntities(JsonElement root, IReadOnlyList<string> expectedEntities)
    {
        if (expectedEntities.Count == 0)
        {
            return true;
        }

        if (!root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var names = entities.EnumerateArray()
            .Where(entity => entity.ValueKind == JsonValueKind.String)
            .Select(entity => entity.GetString())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return expectedEntities.All(entity => names.Contains(entity));
    }
}

/// <summary>
/// <c>agent-manifest.json</c> read and parsed once for a whole audit run. The file is loaded
/// on first use, and the strings the per-document lookup compares are read once per entry,
/// in the same order the per-document scan first needs them, so failures surface at the
/// same point as before. A null path means the manifest is disabled and reported as absent.
/// </summary>
internal sealed class AgentManifestSnapshot(string? manifestPath) : IDisposable
{
    private bool _loaded;
    private bool _exists;
    private string? _invalidJsonMessage;
    private JsonDocument? _json;
    private JsonElement[]? _documents;
    private Field _route;
    private Field _id;
    private Field _canonicalId;
    private Field _language;

    internal bool Exists { get { Load(); return _exists; } }

    internal string? InvalidJsonMessage { get { Load(); return _invalidJsonMessage; } }

    /// <summary>The <c>documents</c> array entries, or null when the array is missing.</summary>
    internal JsonElement[]? Documents { get { Load(); return _documents; } }

    internal string? Route(int index) => _route.Get(_documents!, index, "route");

    internal string? Id(int index) => _id.Get(_documents!, index, "id");

    internal string? CanonicalId(int index) => _canonicalId.Get(_documents!, index, "canonicalId");

    internal string? Language(int index) => _language.Get(_documents!, index, "language");

    public void Dispose() => _json?.Dispose();

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        if (manifestPath is null)
        {
            _loaded = true;
            return;
        }

        var path = manifestPath;
        _exists = File.Exists(path);
        if (_exists)
        {
            try
            {
                _json = JsonDocument.Parse(File.ReadAllText(path));
                if (_json.RootElement.TryGetProperty("documents", out var documents) &&
                    documents.ValueKind == JsonValueKind.Array)
                {
                    _documents = [.. documents.EnumerateArray()];
                }
            }
            catch (JsonException ex)
            {
                _invalidJsonMessage = ex.Message;
            }
        }

        _loaded = true;
    }

    private struct Field
    {
        private string?[]? _values;
        private bool[]? _read;

        internal string? Get(JsonElement[] documents, int index, string property)
        {
            _values ??= new string?[documents.Length];
            _read ??= new bool[documents.Length];
            if (!_read[index])
            {
                _values[index] = RepresentationAuditRules.ReadString(documents[index], property);
                _read[index] = true;
            }

            return _values[index];
        }
    }
}
