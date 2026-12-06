using Bukit.Config;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Engine.Audit;
using Bukit.Engine.Primitives;
using Bukit.Engine.PublishAuditRules;
using Bukit.Rendering;

namespace Bukit.Engine;

internal static partial class MachineReadabilityTrustAuditBuilder
{
    internal static MachineReadabilityTrustAuditResult BuildPublishAuditCore(
        AppConfig config,
        string outputDir,
        IReadOnlyDictionary<string, SeoIndexEntry> seoIndex,
        IReadOnlyDictionary<string, SeoModel> seoModels,
        CanonicalContentGraph? contentGraph = null,
        bool requireHreflangTargets = true,
        IReadOnlyList<PublishProjectionResult>? projectionResults = null,
        IReadOnlyDictionary<string, ContentDocument>? documentsByOutputPath = null,
        AuditOutputReadPaths? readPaths = null,
        IReadOnlyDictionary<string, (string Language, string ProjectionStem)>? routeSources = null,
        Func<IEnumerable<SeoAuditIssue>, IEnumerable<SeoAuditIssue>>? mergeIssues = null)
    {
        contentGraph ??= CanonicalContentGraph.Empty;
        var inclusion = new PublishOutputInclusion(seoIndex.Values, projectionResults);
        var paths = readPaths ?? AuditOutputReadPaths.ForOutputDirectory(outputDir, config.Site.Feed.Path);
        var sitemapText = ReadOptional(paths.Sitemap);
        var searchText = ReadOptional(paths.Search);
        var rssText = ReadOptional(paths.Rss);
        var atomFeedText = ReadOptional(paths.Atom);
        var jsonFeedText = ReadOptional(paths.JsonFeed);
        var agentManifestText = ReadOptional(paths.AgentManifest);
        var robotsText = ReadOptional(paths.Robots);
        var llmsText = ReadOptional(paths.Llms);
        var llmsFullText = ReadOptional(paths.LlmsFull);
        using var agentManifest = new AgentManifestSnapshot(paths.AgentManifest);

        var seoIssues = new List<SeoAuditIssue>();
        var publishIssues = new List<PublishAuditIssue>();
        AnalyzeSitemapXml(sitemapText, seoIssues);
        var routes = new List<SeoAuditRoute>();
        var documentTitles = new List<DocumentTitleAuditEntry>();
        var publishDocuments = new List<PublishDocument>();
        var routeMapBuilder = new SeoRouteMapBuilder(config.Site.Url, config.Site.BaseUrl);
        var modelByCanonical = new Dictionary<string, (SeoIndexEntry Entry, SeoModel Model)>(StringComparer.OrdinalIgnoreCase);
        var recordsById = contentGraph.Records
            .GroupBy(x => x.Identity.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.OrdinalIgnoreCase);
        var trustRequirements = TrustAuditRequirements.From(ContentModelSchemaFactory.FromConfig(config));
        var feedWindowRoutes = ResolveFeedWindowRoutes(config, paths, seoIndex, recordsById, documentsByOutputPath);
        var searchActionExpected = config.Site.Seo.Enabled &&
                                   config.Site.Seo.Schema.SearchAction &&
                                   !string.IsNullOrWhiteSpace(config.Site.Search.Route);

        var defaultLanguageFallback = PublishDocumentBuilder.LanguageFallback(config.Site);
        var isInSitemapScope = SeoCompatibilityAuditRules.CreateSitemapScopeCheck(config.Site.Url, config.Site.BaseUrl);
        var isInSitemap = SeoCompatibilityAuditRules.CreateSitemapPresenceCheck(sitemapText);
        foreach (var (key, entry) in seoIndex.OrderBy(x => x.Value.Route.Url, StringComparer.OrdinalIgnoreCase))
        {
            seoModels.TryGetValue(key, out var model);
            var record = ResolveRecordForEntry(recordsById, entry, config.Site.Language, config.Site.BaseUrl);
            var variantLanguage = defaultLanguageFallback;
            string? projectionStem = null;
            if (routeSources is not null)
            {
                routeSources.TryGetValue(key, out var source);
                (variantLanguage, projectionStem) = source;
            }

            routeMapBuilder.Add(entry, model, record, variantLanguage);
            var outputPath = Path.Combine(outputDir, entry.Route.OutputPath);
            var outputExists = File.Exists(outputPath);
            var html = outputExists ? File.ReadAllText(outputPath) : null;
            // Validate the model's JSON-LD only when the page actually publishes JSON-LD;
            // otherwise one "not rendered" issue replaces per-field schema noise.
            var jsonLdNotRendered = model is { JsonLd.Count: > 0 } &&
                                    html is not null &&
                                    !html.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase);
            if (jsonLdNotRendered)
            {
                seoIssues.Add(Warning("seo.json_ld_not_rendered", entry.Route.Url, "The SEO model has JSON-LD but the page HTML contains no application/ld+json script; the theme should output seo.json_ld."));
            }

            var schemaTypes = model is null
                ? Array.Empty<string>()
                : SeoSchemaValidator.ExtractSchemaTypes(model.JsonLd, entry.Route.Url, jsonLdNotRendered ? [] : seoIssues, searchActionExpected);
            schemaTypes = SeoSchemaValidator.AddKeptHeadSchemaTypes(schemaTypes, html, entry.Route.Url, seoIssues, searchActionExpected);

            var languageFallback = routeSources is not null || record is not null ? variantLanguage ?? defaultLanguageFallback : null;
            var document = inclusion.BuildDocument(entry, model, record, schemaTypes, config.Site.BaseUrl,
                languageFallback, merged: routeSources is not null, projectionStem);
            HtmlDocumentTitleInspection? titleInspection = null;
            if (!outputExists)
            {
                seoIssues.Add(Error("seo.output_file_missing", entry.Route.Url, $"Output file is missing for route {entry.Route.Url}."));
            }
            else if (html is not null)
            {
                titleInspection = HtmlDocumentTitleInspector.Inspect(html);
                var semanticInspection = SemanticLandmarkHeadingInspector.Inspect(html);
                document = document with { SemanticOutline = semanticInspection.PrimaryHeadings };
                AnalyzeHtmlOutput(config, entry, model, document, html, semanticInspection, titleInspection, seoIssues, publishIssues);
            }

            var rssExpected = paths.Rss is not null && IsFeedFormatEnabled(config, "rss") && feedWindowRoutes.Contains(entry.Route.Url);
            ContentDocument? sourceDocument = null;
            documentsByOutputPath?.TryGetValue(key, out sourceDocument);
            var searchExpected = paths.Search is not null && entry.Indexable && (sourceDocument is null || !SearchIndexDocuments.IsSearchExcluded(sourceDocument));
            var curation = sourceDocument is null ? null : LlmsCurationPolicyParser.Parse(sourceDocument);
            var llmsExcluded = curation is { IsExplicitlyExcluded: true };
            // Pages whose canonical points outside the site's sitemap location are left out of
            // the sitemap by design, so they must not be reported as missing from it.
            var sitemapExpected = paths.Sitemap is not null && entry.Indexable && isInSitemapScope(entry.Canonical);
            var sitemapIncluded = inclusion.TryGetProjected("sitemap", entry, out var projectedSitemap)
                ? projectedSitemap
                : entry.Indexable && (inclusion.OutputContains(sitemapText, PublishOutputInclusion.SitemapLocNeedle(entry.Canonical)) || isInSitemap(entry.Canonical));
            var searchIncluded = inclusion.TryGetProjected("search", entry, out var projectedSearch)
                ? projectedSearch
                : entry.Indexable && inclusion.OutputContains(searchText, entry.Route.Url);
            var rssIncluded = inclusion.TryGetProjected("feed", entry, out var projectedRss)
                ? projectedRss
                : entry.Indexable && rssExpected && inclusion.OutputContains(rssText, entry.Canonical);
            var atomFeedExpected = paths.Atom is not null && IsFeedFormatEnabled(config, "atom") && feedWindowRoutes.Contains(entry.Route.Url);
            var atomFeedIncluded = inclusion.TryGetProjected("atom", entry, out var projectedAtom)
                ? projectedAtom
                : entry.Indexable && atomFeedExpected && inclusion.OutputContains(atomFeedText, entry.Canonical);
            var jsonFeedExpected = paths.JsonFeed is not null && IsFeedFormatEnabled(config, "json") && feedWindowRoutes.Contains(entry.Route.Url);
            var jsonFeedIncluded = inclusion.TryGetProjected("jsonfeed", entry, out var projectedJsonFeed)
                ? projectedJsonFeed
                : entry.Indexable && jsonFeedExpected && inclusion.OutputContains(jsonFeedText, entry.Canonical);
            var llmsExpected = paths.Llms is not null && !llmsExcluded && IsLlmsContent(config, entry);
            var llmsKindExpected = paths.Llms is not null && !llmsExcluded && (llmsExpected || (entry.Indexable && llmsText is not null));
            var llmsIncluded = inclusion.TryGetProjected("llms", entry, out var projectedLlms)
                ? projectedLlms
                : entry.Indexable &&
                  (inclusion.OutputContains(llmsText, entry.Route.Url) || inclusion.OutputContains(llmsText, entry.Canonical));
            var llmsFullExpected = paths.LlmsFull is not null && !llmsExcluded && IsLlmsFullContent(config, entry);
            var llmsFullKindExpected = paths.LlmsFull is not null && !llmsExcluded && (llmsFullExpected || (entry.Indexable && llmsFullText is not null));
            var llmsFullIncluded = inclusion.TryGetProjected("llms-full", entry, out var projectedLlmsFull)
                ? projectedLlmsFull
                : entry.Indexable &&
                  (inclusion.OutputContains(llmsFullText, entry.Route.Url) || inclusion.OutputContains(llmsFullText, entry.Canonical));
            var robotsExpected = paths.Robots is not null && (config.Site.Seo.RobotsTxt.Enabled || robotsText is not null);
            var agentManifestExpected = paths.AgentManifest is not null && entry.Indexable;
            var manifestIncluded = inclusion.TryGetProjected("agent-manifest", entry, out var projectedManifest)
                ? projectedManifest
                : !entry.Indexable ||
                  (agentManifestText is not null &&
                   (inclusion.OutputContains(agentManifestText, entry.Route.Url) ||
                    inclusion.OutputContains(agentManifestText, entry.Canonical)));
            var robotsIncluded = inclusion.TryGetProjected("robots", entry, out var projectedRobots)
                ? projectedRobots
                : robotsText is not null;
            document = document with
            {
                RepresentationKinds = BuildAggregateRepresentationKinds(document.RepresentationKinds, new PublishRepresentationExpectation(
                    Feed: rssExpected,
                    Atom: atomFeedExpected,
                    JsonFeed: jsonFeedExpected,
                    Sitemap: sitemapExpected,
                    Search: searchExpected,
                    Llms: llmsKindExpected,
                    LlmsFull: llmsFullKindExpected,
                    Robots: robotsExpected,
                    AgentManifest: agentManifestExpected)),
                SitemapIncluded = sitemapIncluded,
                SearchIncluded = searchIncluded,
                RssIncluded = rssIncluded,
                AtomFeedIncluded = atomFeedIncluded,
                JsonFeedIncluded = jsonFeedIncluded,
                LlmsIncluded = llmsIncluded,
                LlmsFullIncluded = llmsFullIncluded,
                RobotsIncluded = robotsIncluded,
                ManifestIncluded = manifestIncluded
            };

            AnalyzeRouteSitemapAndCurationIssues(
                entry,
                sitemapText,
                sitemapExpected,
                sitemapIncluded,
                inclusion,
                isInSitemap,
                curation is { IsExplicitlyIncluded: true },
                llmsExcluded,
                llmsIncluded,
                llmsFullIncluded,
                seoIssues,
                publishIssues);

            if (model is not null)
            {
                AnalyzeRouteModel(config, entry, model, outputDir, paths, seoIssues);
                if (!string.Equals(model.Canonical, entry.Canonical, StringComparison.OrdinalIgnoreCase))
                {
                    seoIssues.Add(Warning("seo.canonical_sitemap_mismatch", entry.Route.Url, $"Model canonical does not match SeoIndex canonical: {model.Canonical} != {entry.Canonical}."));
                }

                modelByCanonical[model.Canonical] = (entry, model);
            }

            AnalyzePublishDocument(document, trustRequirements, outputDir, agentManifest, publishIssues);
            SeoCompatibilityAuditRules.Analyze(document, sitemapIncluded, sitemapExpected, searchIncluded, searchExpected, rssIncluded, rssExpected, atomFeedIncluded, atomFeedExpected, jsonFeedIncluded, jsonFeedExpected, llmsIncluded, llmsExpected, llmsFullIncluded, llmsFullExpected, manifestIncluded, agentManifestExpected, robotsText, publishIssues);
            publishDocuments.Add(document);

            var auditRoute = new SeoAuditRoute(
                Url: entry.Route.Url,
                OutputPath: entry.Route.OutputPath,
                Title: model?.Title,
                Description: model?.Description,
                Canonical: entry.Canonical,
                Robots: entry.Robots,
                Indexable: entry.Indexable,
                LastModified: PublishDocumentBuilder.NormalizeLastModified(entry.LastModified),
                ContentType: entry.ContentType,
                SourceItemId: entry.SourceItemId,
                SitemapIncluded: sitemapIncluded,
                SearchIncluded: searchIncluded,
                RssIncluded: rssIncluded,
                Alternates: model?.Alternates ?? Array.Empty<SeoAlternateModel>(),
                SchemaTypes: schemaTypes,
                Language: document.Language,
                Author: document.Author,
                Organization: document.Organization,
                Source: document.Source,
                OriginalSource: document.OriginalSource,
                ReviewStatus: document.ReviewStatus,
                EntityNames: document.EntityNames,
                RepresentationKinds: document.RepresentationKinds);
            routes.Add(auditRoute);

            if (titleInspection is { Count: 1, PrimaryTitle: { } actualTitle } &&
                !string.IsNullOrWhiteSpace(actualTitle))
            {
                documentTitles.Add(new DocumentTitleAuditEntry(auditRoute, actualTitle));
            }
        }

        AnalyzePublishDocumentDuplicates(publishDocuments, publishIssues);
        AnalyzeDuplicates(routes, seoIssues);
        AnalyzeDocumentTitleDuplicates(documentTitles, seoIssues);
        AnalyzeCanonicalTargets(routes, seoIssues);
        AnalyzeHreflang(routes, modelByCanonical, seoIssues, requireHreflangTargets);
        SeoCompatibilityAuditRules.AnalyzeRobotsTxt(robotsText, routes, seoIssues);

        var sortedRoutes = routes
            .OrderBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.OutputPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var geoEnhancedRoutes = sortedRoutes
            .Where(x => x.SchemaTypes.Any(SeoSchemaValidator.IsGeoEnhancedType))
            .ToArray();
        var llmsTxtGenerated = paths.Llms is not null && File.Exists(paths.Llms);
        var llmsFullTxtGenerated = paths.LlmsFull is not null && File.Exists(paths.LlmsFull);

        // No read path means another writer owns the file (the root writes llms files for a root
        // default language after every language), so this audit cannot report it as missing.
        if (config.Site.Seo.Geo.Enabled && config.Site.Seo.Geo.LlmsTxt && paths.Llms is not null && !llmsTxtGenerated)
        {
            seoIssues.Add(new SeoAuditIssue("warning", "geo.llms_txt_missing", null,
                "llms.txt was not generated. Ensure GEO is enabled and content has indexable routes."));
        }

        if (config.Site.Seo.Geo.Enabled && config.Site.Seo.Geo.LlmsFullTxt && paths.LlmsFull is not null && !llmsFullTxtGenerated)
        {
            seoIssues.Add(new SeoAuditIssue("warning", "geo.llms_full_txt_missing", null,
                "llms-full.txt was not generated. Check that llmsFullTxt is enabled and content is indexable."));
        }

        var sortedPublishIssues = publishIssues
            .OrderBy(x => SeverityRank(x.Severity))
            .ThenBy(x => x.Route ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Message, StringComparer.OrdinalIgnoreCase)
            .ToList();

        IEnumerable<SeoAuditIssue> allIssues = seoIssues.Concat(sortedPublishIssues.Select(x => x.ToSeoIssue()));
        if (mergeIssues is not null)
        {
            allIssues = mergeIssues(allIssues);
        }

        var sortedIssues = allIssues
            .OrderBy(x => SeverityRank(x.Severity))
            .ThenBy(x => x.Route ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Message, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hasValidArticleAuthor = seoModels.Values.Any(model =>
            !string.IsNullOrWhiteSpace(model.Article.Author) &&
            AuthorSchemaType.IsValid(model.Article.AuthorType));
        var geoScore = ComputeGeoScore(
            llmsTxtGenerated,
            llmsFullTxtGenerated,
            geoEnhancedRoutes,
            sortedRoutes,
            hasValidArticleAuthor);
        var publishIssueCount = sortedIssues.Count(x => x.Code.StartsWith("publish.", StringComparison.OrdinalIgnoreCase));
        var machineReadabilityIssueCount = sortedIssues.Count(x => IsMachineReadabilityIssue(x.Code));
        var trustIssueCount = sortedIssues.Count(x => IsTrustIssue(x.Code));
        var representationGapCount = sortedIssues.Count(x =>
            x.Code is "publish.representation_missing"
                or "publish.atom_feed_missing_route"
                or "publish.llms_full_missing_route"
                or "publish.representation_file_missing"
                or "publish.representation_json_mismatch"
                or "publish.representation_markdown_mismatch"
                or "publish.representation_json_invalid"
                or "publish.manifest_mismatch"
                or "publish.manifest_invalid");

        var summary = new SeoAuditSummary(
            RouteCount: sortedRoutes.Count,
            IndexableCount: sortedRoutes.Count(x => x.Indexable),
            NonIndexableCount: sortedRoutes.Count(x => !x.Indexable),
            ErrorCount: sortedIssues.Count(x => string.Equals(x.Severity, "error", StringComparison.OrdinalIgnoreCase)),
            WarningCount: sortedIssues.Count(x => string.Equals(x.Severity, "warning", StringComparison.OrdinalIgnoreCase)),
            LlmsTxtGenerated: llmsTxtGenerated,
            LlmsFullTxtGenerated: llmsFullTxtGenerated,
            GeoEnhancedCount: geoEnhancedRoutes.Length,
            GeoScore: geoScore,
            PublishIssueCount: publishIssueCount,
            MachineReadabilityIssueCount: machineReadabilityIssueCount,
            TrustIssueCount: trustIssueCount,
            RepresentationGapCount: representationGapCount);

        var seoReport = new SeoAuditReport(
            Schema: SeoAuditModels.ReportSchema,
            SchemaVersion: SeoAuditModels.ReportSchemaVersion,
            GeneratedAt: DateTimeOffset.UtcNow,
            SiteName: config.Site.Name,
            SiteUrl: config.Site.Url,
            BaseUrl: config.Site.BaseUrl,
            Routes: sortedRoutes,
            Issues: sortedIssues,
            Summary: summary);
        var mergedPublishIssues = mergeIssues is null
            ? sortedPublishIssues
            : MergePublishIssues(sortedPublishIssues, sortedIssues);
        return new MachineReadabilityTrustAuditResult(
            seoReport,
            PublishAuditBuilder.Build(seoReport, publishDocuments, outputDir, mergedPublishIssues),
            routeMapBuilder.Build(seoReport.GeneratedAt));
    }

    private static List<PublishAuditIssue> MergePublishIssues(
        IReadOnlyList<PublishAuditIssue> localPublishIssues,
        IReadOnlyList<SeoAuditIssue> mergedSortedIssues)
    {
        var localSet = localPublishIssues
            .Select(x => x.ToSeoIssue())
            .ToHashSet();
        return
        [
            .. mergedSortedIssues
                .Where(x => localSet.Contains(x) ||
                            x.Code.StartsWith("publish.", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(x.Code, "seo.article_image_uses_site_default", StringComparison.OrdinalIgnoreCase))
                .Select(PublishAuditIssue.FromSeoIssue)
        ];
    }

    private static HashSet<string> ResolveFeedWindowRoutes(
        AppConfig config,
        AuditOutputReadPaths paths,
        IReadOnlyDictionary<string, SeoIndexEntry> seoIndex,
        IReadOnlyDictionary<string, ContentRecord[]> recordsById,
        IReadOnlyDictionary<string, ContentDocument>? documentsByOutputPath)
        => paths.Rss is not null || paths.Atom is not null || paths.JsonFeed is not null
            ? BuildFeedWindowRoutes(config, seoIndex, recordsById, documentsByOutputPath)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static void AnalyzeRouteSitemapAndCurationIssues(
        SeoIndexEntry entry,
        string? sitemapText,
        bool sitemapExpected,
        bool sitemapIncluded,
        PublishOutputInclusion inclusion,
        Func<string?, bool> isInSitemap,
        bool llmsExplicitlyIncluded,
        bool llmsExplicitlyExcluded,
        bool llmsIncluded,
        bool llmsFullIncluded,
        List<SeoAuditIssue> seoIssues,
        List<PublishAuditIssue> publishIssues)
    {
        if (sitemapExpected && sitemapText is not null && !sitemapIncluded)
        {
            seoIssues.Add(Warning("seo.sitemap_missing_url", entry.Route.Url, $"Indexable route is missing from sitemap: {entry.Canonical}."));
        }

        if (!entry.Indexable && sitemapText is not null &&
            (inclusion.OutputContains(sitemapText, PublishOutputInclusion.SitemapLocNeedle(entry.Canonical)) || isInSitemap(entry.Canonical)))
        {
            seoIssues.Add(Error("seo.noindex_in_sitemap", entry.Route.Url, $"Noindex route appears in sitemap: {entry.Canonical}."));
        }

        if (llmsExplicitlyIncluded && !entry.Indexable)
        {
            seoIssues.Add(Warning("geo.llms_include_nonindexable", entry.Route.Url,
                $"llms visibility include cannot override noindex; route stays excluded from llms output: {entry.Canonical}."));
        }

        if (llmsExplicitlyExcluded && (llmsIncluded || llmsFullIncluded))
        {
            publishIssues.Add(new PublishAuditIssue("warning", "publish.llms_excluded_route_present", entry.Route.Url,
                $"Route explicitly excluded from llms appears in llms output: {entry.Canonical}."));
        }
    }
}
