using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bukit.Config;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Rendering;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Engine.Primitives;

namespace Bukit.Engine;

internal interface IContentProjectionWriter
{
    Task<IReadOnlyList<PublishProjectionResult>> WriteAsync(PublishProjectionContext context, CancellationToken cancellationToken = default);
}

internal sealed class DefaultContentProjectionWriter : IContentProjectionWriter
{
    private readonly JsonContentDocumentProjection _jsonProjection;
    private readonly MarkdownContentDocumentProjection _markdownProjection;
    private readonly AgentManifestProjection _agentManifestProjection;
    private readonly IReadOnlyList<IPublishProjection> _aggregateProjections;

    internal DefaultContentProjectionWriter()
        : this(
            new JsonContentDocumentProjection(),
            new MarkdownContentDocumentProjection(),
            new AgentManifestProjection(),
            PublishProjectionAdapters.Aggregate())
    {
    }

    internal DefaultContentProjectionWriter(
        JsonContentDocumentProjection jsonProjection,
        MarkdownContentDocumentProjection markdownProjection,
        AgentManifestProjection agentManifestProjection,
        IReadOnlyList<IPublishProjection> aggregateProjections)
    {
        _jsonProjection = jsonProjection;
        _markdownProjection = markdownProjection;
        _agentManifestProjection = agentManifestProjection;
        _aggregateProjections = aggregateProjections;
    }

    public async Task<IReadOnlyList<PublishProjectionResult>> WriteAsync(PublishProjectionContext context, CancellationToken cancellationToken = default)
    {
        // Use the same provider/variant body as rendering, including when HTML was skipped.
        context = context with
        {
            RoutedDocuments = await ResolveBodiesAsync(context.RoutedDocuments),
            DerivedDocuments = await ResolveBodiesAsync(context.DerivedDocuments)
        };
        var results = new List<PublishProjectionResult>
        {
            _jsonProjection.Project(context),
            _markdownProjection.Project(context),
            _agentManifestProjection.Project(context)
        };
        foreach (var projection in _aggregateProjections)
        {
            results.Add(projection.Project(context));
        }

        return results;

        async Task<IReadOnlyList<RoutedContentDocument>> ResolveBodiesAsync(IReadOnlyList<RoutedContentDocument> documents)
        {
            var resolved = new List<RoutedContentDocument>(documents.Count);
            foreach (var routed in documents)
            {
                var document = routed.Document;
                var html = await ContentBodyResolver.GetHtmlAsync(document, context.BodyStore ?? NullContentBodyStore.Instance, cancellationToken);
                resolved.Add(routed with
                {
                    Document = document with
                    {
                        Body = document.Body with { Html = html },
                        Record = document.Record with { Presentation = document.Record.Presentation with { Body = html } }
                    }
                });
            }
            return resolved;
        }
    }

    internal static IReadOnlyList<ContentProjectionDocumentContext> BuildDocumentContexts(PublishProjectionContext context)
    {
        // Redirect pages (aliases, legacy language homes) are not content: no public projections.
        var routedDocuments = context.RoutedDocuments.Concat(context.DerivedDocuments)
            .Where(document => document.Route.Template != RedirectPageHtml.RouteTemplate)
            .ToList();
        if (routedDocuments.Count > 0)
        {
            var languageFallback = ContentLanguageFallback.ForSite(context.Config.Site);
            var timeZone = TimeZoneResolver.ResolveOrUtc(context.Config.Site.Timezone);
            var languagePrefix = I18nOutputLayout.For(context.Config.Site)
                .RelativeOutputPrefix(context.Config.Site.Language);
            return routedDocuments
                .Select(document =>
                {
                    var key = BuildPathUtils.NormalizeRelPath(document.Route.OutputPath);
                    context.SeoIndex.TryGetValue(key, out var entry);
                    context.SeoModels.TryGetValue(key, out var model);
                    var publicRoute = string.IsNullOrEmpty(languagePrefix)
                        ? document.Route.Url
                        : I18nRootProjectionPath.CombineBaseUrl("/" + languagePrefix, document.Route.Url);
                    var graphRoute = context.ListRouteGraph?.FindByOutputPath(document.Route.OutputPath);
                    string? titleOverride = null;
                    string? summaryOverride = null;
                    if (graphRoute is { Kind: ListRouteKind.TaxonomyIndex or ListRouteKind.TaxonomyTermPage, RouteMetadataApplied: true })
                    {
                        var pagination = ListPageMetadataBuilder.BuildPagination(graphRoute);
                        if (!string.IsNullOrWhiteSpace(graphRoute.Title))
                        {
                            var resolvedTitle = ListPageMetadataBuilder.BuildTitle(graphRoute, pagination, context.Config.Site.Language);
                            if (!string.IsNullOrWhiteSpace(resolvedTitle))
                            {
                                titleOverride = resolvedTitle;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(graphRoute.Summary))
                        {
                            var resolvedSummary = ListPageMetadataBuilder.BuildSummary(graphRoute, pagination, context.Config.Site.Language);
                            if (!string.IsNullOrWhiteSpace(resolvedSummary))
                            {
                                summaryOverride = resolvedSummary;
                            }
                        }
                    }

                    return new ContentProjectionDocumentContext(
                        context.OutputDir,
                        document.Document.Record,
                        document.Route,
                        entry,
                        model,
                        context.BaseUrl,
                        languageFallback,
                        timeZone,
                        publicRoute,
                        titleOverride,
                        summaryOverride);
                })
                .ToArray();
        }

        return [];
    }

    internal static IReadOnlyList<AgentManifestEntry> BuildAgentManifestEntries(PublishProjectionContext context)
    {
        var manifestEntries = new List<AgentManifestEntry>();
        foreach (var documentContext in BuildDocumentContexts(context))
        {
            var record = documentContext.Record;
            var route = documentContext.Route;
            var entry = documentContext.SeoIndexEntry;
            var model = documentContext.SeoModel;
            if (entry?.Indexable == false)
            {
                continue;
            }

            // Representation URLs are public URLs, so the page URL passed to them takes the base URL like the
            // json and markdown URLs do; the route itself stays relative to the base URL.
            manifestEntries.Add(new AgentManifestEntry(
                PublicContentProjectionPolicy.ResolvePublicId(record, route.Url),
                PublicContentProjectionPolicy.ResolvePublicId(record, route.Url),
                route.Url,
                documentContext.Language,
                record.Trust.ReviewStatus,
                PublicContentProjectionPolicy.SanitizeEntities(record).Select(x => x.Name).ToArray(),
                BuildAgentManifestRepresentationEntries(
                    route with { Url = I18nRootProjectionPath.CombineBaseUrl(context.BaseUrl, route.Url) },
                    entry,
                    model,
                    context.BaseUrl),
                record.Lifecycle.PublishedAt,
                record.Lifecycle.UpdatedAt));
        }

        return manifestEntries;
    }

    internal static IReadOnlyList<AgentManifestListEntry> BuildAgentManifestListEntries(PublishProjectionContext context)
        => AgentManifestListEntries.Build(
            context.Config,
            context.SeoIndex,
            context.ListRouteGraph,
            context.RoutedDocuments.Concat(context.DerivedDocuments),
            context.OutputDir,
            context.BaseUrl,
            context.Config.Site.Language,
            prefixRoutes: false,
            AgentManifestListEntries.CreateLocFilter(context.Config, context.BaseUrl),
            context.Logger);

    internal static IReadOnlyList<RepresentationEntry> BuildAgentManifestRepresentationEntries(
        RouteInfo route,
        SeoIndexEntry? entry,
        SeoModel? model,
        string baseUrl = "/")
    {
        var routeUrl = route.Url;
        var canonical = model?.Canonical ?? entry?.Canonical ?? routeUrl;
        return PublishRepresentationRegistry.DocumentRepresentationsFor(includeJsonLd: model?.JsonLd.Count > 0)
            .Select(representation => representation.Kind switch
            {
                "html" => new RepresentationEntry(representation.Kind, routeUrl),
                "semantic-html" => new RepresentationEntry(representation.Kind, routeUrl),
                "json" => new RepresentationEntry(representation.Kind, ContentProjectionPaths.GetContentProjectionUrl(route, ".json", baseUrl)),
                "markdown" => new RepresentationEntry(representation.Kind, ContentProjectionPaths.GetContentProjectionUrl(route, ".md", baseUrl)),
                "jsonld" => new RepresentationEntry(representation.Kind, canonical),
                _ => new RepresentationEntry(representation.Kind, routeUrl)
            })
            .ToArray();
    }

    internal sealed record AgentManifestEntry(
        string Id,
        string CanonicalId,
        string Route,
        string Language,
        string ReviewStatus,
        IReadOnlyList<string> Entities,
        IReadOnlyList<RepresentationEntry> Representations,
        DateTimeOffset PublishedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedAt);

    internal sealed record RepresentationEntry(string Kind, string Url);
}

internal sealed record ContentProjectionDocumentContext(
    string OutputDir,
    ContentRecord Record,
    RouteInfo Route,
    SeoIndexEntry? SeoIndexEntry,
    SeoModel? SeoModel,
    string BaseUrl = "/",
    string? LanguageFallback = null,
    TimeZoneInfo? TimeZone = null,
    string? PublicRoute = null,
    string? TitleOverride = null,
    string? SummaryOverride = null)
{
    /// <summary>The page language, or the site language for an undetermined page of a single-language site.</summary>
    internal string Language => ContentLanguageFallback.Resolve(Record.Presentation.Language, LanguageFallback)!;
}

internal sealed class JsonContentDocumentProjection : IPublishProjection
{
    public PublishRepresentation Representation => PublishRepresentationRegistry.Json;

    public PublishProjectionResult Project(PublishProjectionContext context)
    {
        var outputs = DefaultContentProjectionWriter.BuildDocumentContexts(context)
            .Select(Project)
            .ToArray();
        return new PublishProjectionResult(Representation, outputs);
    }

    internal PublishRepresentationOutput Project(ContentProjectionDocumentContext context)
    {
        var record = context.Record;
        var route = context.Route;
        var entry = context.SeoIndexEntry;
        var model = context.SeoModel;
        var publicId = PublicContentProjectionPolicy.ResolvePublicId(record, route.Url);
        var publicRoute = context.PublicRoute ?? route.Url;
        var title = context.TitleOverride ?? record.Presentation.Title;
        var summary = context.SummaryOverride ?? record.Presentation.Summary;
        var path = ContentProjectionPaths.GetContentProjectionBasePath(context.OutputDir, route) + ".json";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var projection = new ContentProjectionDocument(
            Id: publicId,
            Slug: record.Identity.Slug,
            CanonicalUrlKey: publicId,
            Route: publicRoute,
            Title: title,
            Summary: summary,
            Body: record.Presentation.Body,
            Language: context.Language,
            Type: record.Identity.ContentType,
            Collection: record.Classification.Collection,
            Tags: record.Classification.Tags,
            Sections: record.Classification.Sections,
            Author: record.Ownership.Author,
            AuthorType: AuthorSchemaType.Resolve(record.Ownership.Author, record.Ownership.AuthorType),
            Organization: record.Ownership.Organization,
            PublishedAt: record.Lifecycle.PublishedAt,
            UpdatedAt: record.Lifecycle.UpdatedAt,
            ExpiresAt: record.Lifecycle.ExpiresAt,
            ReviewedAt: record.Lifecycle.ReviewedAt,
            OriginalSource: record.Provenance.OriginalSource,
            Citations: record.Provenance.Citations,
            References: record.Provenance.References,
            SyncStatus: record.Provenance.SyncStatus,
            ReviewStatus: record.Trust.ReviewStatus,
            CredibilityScore: record.Trust.CredibilityScore,
            QualityFlags: record.Trust.QualityFlags,
            Entities: PublicContentProjectionPolicy.SanitizeEntities(record),
            Relations: PublicContentProjectionPolicy.SanitizeRelations(record),
            Media: record.Media,
            Canonical: model?.Canonical ?? entry?.Canonical);

        var json = JsonSerializer.Serialize(projection, ContentProjectionJsonContext.Default.ContentProjectionDocument);
        FileWriter.WriteUtf8(context.OutputDir, ContentProjectionPaths.GetContentProjectionRelativePath(route, ".json"), json + Environment.NewLine);
        var relPath = ContentProjectionPaths.GetContentProjectionRelativePath(route, ".json");
        return new PublishRepresentationOutput(
            Representation.Kind,
            ContentProjectionPaths.GetContentProjectionUrl(route, ".json", context.BaseUrl),
            relPath,
            File.Exists(path),
            entry?.Indexable != false, route.Url);
    }
}

internal sealed class MarkdownContentDocumentProjection : IPublishProjection
{
    public PublishRepresentation Representation => PublishRepresentationRegistry.Markdown;

    public PublishProjectionResult Project(PublishProjectionContext context)
    {
        var outputs = DefaultContentProjectionWriter.BuildDocumentContexts(context)
            .Select(Project)
            .ToArray();
        return new PublishProjectionResult(Representation, outputs);
    }

    internal PublishRepresentationOutput Project(ContentProjectionDocumentContext context)
    {
        var record = context.Record;
        var route = context.Route;
        var entry = context.SeoIndexEntry;
        var path = ContentProjectionPaths.GetContentProjectionBasePath(context.OutputDir, route) + ".md";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder();
        var publicRoute = context.PublicRoute ?? route.Url;
        var title = context.TitleOverride ?? record.Presentation.Title;
        sb.AppendLine($"# {title}");
        sb.AppendLine();
        sb.AppendLine($"- Route: {publicRoute}");
        sb.AppendLine($"- Language: {context.Language}");
        sb.AppendLine($"- Type: {record.Identity.ContentType}");
        sb.AppendLine($"- Review Status: {record.Trust.ReviewStatus}");
        if (!string.IsNullOrWhiteSpace(entry?.Canonical))
        {
            sb.AppendLine($"- Canonical: {entry.Canonical}");
        }

        var timeZone = context.TimeZone ?? TimeZoneInfo.Utc;
        if (record.Lifecycle.PublishedAt != default)
        {
            sb.AppendLine($"- Published: {SeoDateFormat.Format(TimeZoneInfo.ConvertTime(record.Lifecycle.PublishedAt, timeZone))}");
        }

        if (record.Lifecycle.UpdatedAt is { } updated)
        {
            sb.AppendLine($"- Updated: {SeoDateFormat.Format(TimeZoneInfo.ConvertTime(updated, timeZone))}");
        }

        AppendHeaderLine(sb, "Author", record.Ownership.Author);
        // Only the public original source: "- Source:" is reserved, and the audit rejects it as leaked provenance.
        AppendHeaderLine(sb, "Original Source", record.Provenance.OriginalSource);

        var summary = context.SummaryOverride ?? record.Presentation.Summary;
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine();
            sb.AppendLine(summary);
        }

        var publicEntities = PublicContentProjectionPolicy.SanitizeEntities(record);
        if (publicEntities.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Entities");
            sb.AppendLine();
            foreach (var entity in publicEntities)
            {
                sb.AppendLine($"- {entity.Type}: {entity.Name}");
            }
        }

        if (!string.IsNullOrWhiteSpace(record.Presentation.Body))
        {
            sb.AppendLine();
            sb.AppendLine("## Body");
            sb.AppendLine();
            sb.AppendLine(MarkdownBodyProjection.FromHtml(record.Presentation.Body, SearchIndexBuilder.NormalizeSearchUrl(context.BaseUrl, route.Url)));
        }

        FileWriter.WriteUtf8(context.OutputDir, ContentProjectionPaths.GetContentProjectionRelativePath(route, ".md"), sb.ToString());
        var relPath = ContentProjectionPaths.GetContentProjectionRelativePath(route, ".md");
        return new PublishRepresentationOutput(
            Representation.Kind,
            ContentProjectionPaths.GetContentProjectionUrl(route, ".md", context.BaseUrl),
            relPath,
            File.Exists(path),
            entry?.Indexable != false, route.Url);
    }

    // Header values are front-matter text; a line break would start a forged header line.
    private static void AppendHeaderLine(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.AppendLine($"- {label}: {value.ReplaceLineEndings(" ").Trim()}");
        }
    }
}

internal sealed class AgentManifestProjection : IPublishProjection
{
    public PublishRepresentation Representation => PublishRepresentationRegistry.AggregateRepresentations()
        .Single(x => x.Kind == "agent-manifest");

    public PublishProjectionResult Project(PublishProjectionContext context)
    {
        if (PublicOutputLifecycle.IsRootOwnedAggregate(context.Config, Representation.Kind, context.Config.Site.Language))
        {
            return new PublishProjectionResult(
                Representation,
                [new PublishRepresentationOutput(Representation.Kind, "/" + Representation.Path, Representation.Path, Exists: false, Indexable: false)]);
        }

        var path = Project(
            context.OutputDir,
            DefaultContentProjectionWriter.BuildAgentManifestEntries(context),
            DefaultContentProjectionWriter.BuildAgentManifestListEntries(context));
        return new PublishProjectionResult(
            Representation,
            [new PublishRepresentationOutput(Representation.Kind, "/" + Representation.Path, Representation.Path, File.Exists(path), Indexable: false)]);
    }

    internal string Project(
        string outputDir,
        IReadOnlyList<DefaultContentProjectionWriter.AgentManifestEntry> entries,
        IReadOnlyList<AgentManifestListEntry> lists)
    {
        // generatedAt is the latest change: an edit moves it, as it did before publishedAt held the publish date.
        var generatedAt = entries.Count == 0
            ? DateTimeOffset.UnixEpoch
            : entries.Max(x => x.UpdatedAt ?? x.PublishedAt);
        var orderedEntries = entries.OrderBy(x => x.Route, StringComparer.OrdinalIgnoreCase).ToArray();
        var manifest = new ContentProjectionAgentManifest(
            Schema: "https://bukit.dev/schemas/agent-manifest.v1.json",
            SchemaVersion: "1.1",
            GeneratedAt: generatedAt,
            Documents: orderedEntries,
            Lists: [.. lists.OrderBy(x => x.Route, StringComparer.OrdinalIgnoreCase)]);

        var json = JsonSerializer.Serialize(manifest, ContentProjectionJsonContext.Default.ContentProjectionAgentManifest);
        // No BOM: llms.txt points agents here, and JSON parsers may reject a leading BOM (RFC 8259).
        FileWriter.WriteUtf8(outputDir, "agent-manifest.json", json + Environment.NewLine);
        return Path.Combine(outputDir, "agent-manifest.json");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ContentProjectionDocument))]
[JsonSerializable(typeof(ContentProjectionAgentManifest))]
internal sealed partial class ContentProjectionJsonContext : JsonSerializerContext;

internal sealed record ContentProjectionDocument(
    string Id,
    string Slug,
    string CanonicalUrlKey,
    string Route,
    string Title,
    string? Summary,
    string? Body,
    string Language,
    string Type,
    string Collection,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Sections,
    string? Author,
    string? AuthorType,
    string? Organization,
    DateTimeOffset PublishedAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? ReviewedAt,
    string? OriginalSource,
    IReadOnlyList<string> Citations,
    IReadOnlyList<string> References,
    string? SyncStatus,
    string ReviewStatus,
    double? CredibilityScore,
    IReadOnlyList<string> QualityFlags,
    IReadOnlyList<EntityRecord> Entities,
    IReadOnlyList<ContentRelation> Relations,
    IReadOnlyList<MediaAsset> Media,
    string? Canonical);

internal sealed record ContentProjectionAgentManifest(
    string Schema,
    string SchemaVersion,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<DefaultContentProjectionWriter.AgentManifestEntry> Documents,
    IReadOnlyList<AgentManifestListEntry> Lists);
