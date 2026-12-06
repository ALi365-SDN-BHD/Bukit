using System.Text.Json;
using System.Text.RegularExpressions;
using Bukit.Config;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Rendering;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Engine.Primitives;
using Bukit.Engine.PublishAuditRules;
using Bukit.Shared;

namespace Bukit.Engine;

internal static partial class SeoAuditReportWriter
{
    internal static SeoAuditReport Write(
        AppConfig config,
        string outputDir,
        IReadOnlyDictionary<string, SeoIndexEntry> seoIndex,
        IReadOnlyDictionary<string, SeoModel> seoModels,
        ILogger logger)
        => Write(config, outputDir, seoIndex, seoModels, null, logger);

    internal static SeoAuditReport Write(
        AppConfig config,
        string outputDir,
        IReadOnlyDictionary<string, SeoIndexEntry> seoIndex,
        IReadOnlyDictionary<string, SeoModel> seoModels,
        CanonicalContentGraph? contentGraph,
        ILogger logger,
        IReadOnlyList<PublishProjectionResult>? projectionResults = null,
        IReadOnlyDictionary<string, ContentDocument>? documentsByOutputPath = null,
        bool logIssues = true,
        string? reportDir = null,
        AuditOutputReadPaths? readPaths = null)
    {
        var result = MachineReadabilityTrustAuditBuilder.Build(config, outputDir, seoIndex, seoModels, contentGraph,
            requireHreflangTargets: false, projectionResults, documentsByOutputPath, readPaths);
        WriteReport(outputDir, result, logger, logIssues, reportDir);
        return result.SeoReport;
    }

    internal static SeoAuditReport WriteMerged(
        AppConfig config,
        string outputDir,
        IReadOnlyList<PublishedVariant> results,
        ILogger logger,
        IReadOnlyDictionary<string, string> outputPrefixes,
        IReadOnlyList<PublishProjectionResult>? projectionResults = null,
        IReadOnlyList<VariantAuditIssues>? variantIssues = null)
    {
        var seoIndex = new Dictionary<string, SeoIndexEntry>(StringComparer.OrdinalIgnoreCase);
        var seoModels = new Dictionary<string, SeoModel>(StringComparer.OrdinalIgnoreCase);
        var records = new List<ContentRecord>();
        var entities = new List<EntityRecord>();
        var documentsByOutputPath = new Dictionary<string, ContentDocument>(StringComparer.OrdinalIgnoreCase);
        var routeSources = new Dictionary<string, (string Language, string ProjectionStem)>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
        {
            foreach (var (key, document) in SearchIndexDocuments.BuildDocumentMap(result.RoutedDocuments.Concat(result.DerivedDocuments)))
            {
                documentsByOutputPath[BuildMergedKey(result.Language, key, outputPrefixes)] = document;
            }

            foreach (var (key, entry) in result.SeoIndex)
            {
                var mergedKey = BuildMergedKey(result.Language, key, outputPrefixes);
                routeSources[mergedKey] = (result.Language, BuildMergedKey(result.Language,
                    ContentProjectionPaths.GetContentProjectionRelativePath(entry.Route), outputPrefixes));
                seoIndex[mergedKey] = entry with
                {
                    Route = new RouteInfo(
                        CombineBaseUrl(result.BaseUrl, entry.Route.Url),
                        CombineOutputPath(result.Language, entry.Route.OutputPath, outputPrefixes),
                        entry.Route.Template)
                };
            }

            foreach (var (key, model) in result.SeoModels)
            {
                seoModels[BuildMergedKey(result.Language, key, outputPrefixes)] = model;
            }

            records.AddRange((result.ContentGraph ?? CanonicalContentGraph.Empty).Records);
            entities.AddRange((result.ContentGraph ?? CanonicalContentGraph.Empty).Entities);
        }

        var documentProjections = results.SelectMany(result => result.ProjectionResults.Where(x => !x.Representation.IsAggregate).Select(projection => projection with
        {
            Outputs = [.. projection.Outputs.Select(output => output with
            {
                Path = BuildPathUtils.NormalizeRelPath(CombineOutputPath(result.Language, output.Path, outputPrefixes)),
                DocumentRoute = output.DocumentRoute is null ? null : CombineBaseUrl(result.BaseUrl, output.DocumentRoute)
            })]
        }));
        var actualProjections = documentProjections.Concat(projectionResults ?? []).ToArray();
        // Record lookup matches a route's first segment to a language and otherwise falls back
        // to site.language, which a multilingual build does not use. Routes without a language
        // prefix belong to the language written at the output root, so fall back to that one.
        var rootLanguage = outputPrefixes.FirstOrDefault(prefix => string.IsNullOrEmpty(prefix.Value)).Key;
        var auditConfig = rootLanguage is null
            ? config
            : config with { Site = config.Site with { Language = rootLanguage } };
        var auditResult = MachineReadabilityTrustAuditBuilder.Build(auditConfig, outputDir, seoIndex, seoModels,
            new CanonicalContentGraph(records, entities), requireHreflangTargets: true, actualProjections, documentsByOutputPath,
            routeSources: routeSources,
            mergeIssues: issues => WithVariantIssues(issues, variantIssues ?? [], language => outputPrefixes[language], config.Site.SitemapMode));
        WriteReport(outputDir, auditResult, logger);
        return auditResult.SeoReport;
    }

    /// <summary>Logs the language variants' own issues when the merged audit cannot run.</summary>
    internal static void LogVariantIssues(
        IReadOnlyList<VariantAuditIssues> variantIssues, ILogger logger, Func<string, string> outputPrefix, string? sitemapMode)
        => LogIssues(WithVariantIssues([], variantIssues, outputPrefix, sitemapMode), logger);

    // Language variants write their reports without logging them. Some checks run only there
    // (for example on a per-language sitemap in split mode), so the merged audit adds those issues,
    // with the language prefix on the route, and reports every distinct issue once.
    internal static List<SeoAuditIssue> WithVariantIssues(
        IEnumerable<SeoAuditIssue> mergedIssues,
        IReadOnlyList<VariantAuditIssues> variantIssues,
        Func<string, string> outputPrefix,
        string? sitemapMode)
    {
        var seen = new HashSet<SeoAuditIssue>();
        var issues = new List<SeoAuditIssue>();
        issues.AddRange(mergedIssues.Where(seen.Add));
        var isIndexSitemap = string.Equals((sitemapMode ?? "split").Trim(), "index", StringComparison.OrdinalIgnoreCase);
        foreach (var variant in variantIssues)
        {
            var prefix = outputPrefix(variant.Language);
            var isRootVariant = prefix.Length == 0;
            foreach (var issue in variant.Issues)
            {
                var route = ScopeVariantIssueRoute(variant, issue, isRootVariant, isIndexSitemap);
                // Some messages embed the variant-relative route, so scope it there too.
                var scoped = issue with
                {
                    Route = route,
                    Message = issue.Code == RepresentationAuditRules.MissingFileCode
                        ? RepresentationAuditRules.ScopeMissingFileMessage(issue.Message, prefix)
                        : route is null ? issue.Message : ScopeMessage(issue.Message, issue.Route, route)
                };
                if (seen.Add(scoped))
                {
                    issues.Add(scoped);
                }
            }
        }

        return issues;
    }

    private static string? ScopeVariantIssueRoute(
        VariantAuditIssues variant,
        SeoAuditIssue issue,
        bool isRootVariant,
        bool isIndexSitemap)
    {
        if (string.IsNullOrWhiteSpace(issue.Route) || issue.Route == "-")
        {
            if (isRootVariant &&
                string.Equals(issue.Code, "seo.robots_txt_sitemap_missing", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (issue.Code is "seo.sitemap_xml_invalid" or "seo.sitemap_xml_invalid_root")
            {
                if (isRootVariant && !isIndexSitemap)
                {
                    return null;
                }

                var sitemapPath = isRootVariant && isIndexSitemap
                    ? "/" + variant.Language.Trim() + "/sitemap.xml"
                    : "/sitemap.xml";
                return CombineBaseUrl(variant.BaseUrl, sitemapPath);
            }
        }

        return ScopeRoute(variant.BaseUrl, issue.Route);
    }

    private static string ScopeRoute(string baseUrl, string? route)
    {
        if (string.IsNullOrWhiteSpace(route) || route == "-")
        {
            return BuildPathUtils.NormalizeBaseUrl(baseUrl);
        }

        return IsAbsoluteHttpUrl(route) ? route : CombineBaseUrl(baseUrl, route);
    }

    private static string ScopeMessage(string message, string? route, string scopedRoute)
    {
        if (string.IsNullOrWhiteSpace(route) || route == "-" || string.Equals(route, scopedRoute, StringComparison.Ordinal))
        {
            return message;
        }

        // Replace the route only where it stands alone, so "/" does not match inside other paths.
        return Regex.Replace(
            message,
            $"(?<![\\w/.-]){Regex.Escape(route)}(?![\\w/-]|\\.\\w)",
            scopedRoute.Replace("$", "$$", StringComparison.Ordinal),
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    private static void WriteReport(
        string outputDir,
        MachineReadabilityTrustAuditResult result,
        ILogger logger,
        bool logIssues = true,
        string? reportDir = null)
    {
        var report = result.SeoReport;
        var json = JsonSerializer.Serialize(report, SeoAuditReportJsonContext.Default.SeoAuditReport);
        var directory = reportDir ?? Path.Combine(outputDir, BuildReportPaths.ReportDirectoryName);
        FileWriter.WriteUtf8(directory, "seo-report.json", json + Environment.NewLine);
        PublishAuditReportWriter.Write(outputDir, result.PublishReport, reportDir);
        SeoRouteMapWriter.Write(outputDir, result.RouteMap, reportDir);

        WriteGeoReport(outputDir, report, logger, reportDir);
        if (logIssues)
        {
            LogIssues(report.Issues, logger);
        }
    }

    private static void LogIssues(IEnumerable<SeoAuditIssue> issues, ILogger logger)
    {
        foreach (var issue in issues)
        {
            var message = $"{LogPrefix(issue.Code)} severity={issue.Severity} code={issue.Code} route={issue.Route ?? "-"} message={issue.Message}";
            if (string.Equals(issue.Severity, "error", StringComparison.OrdinalIgnoreCase))
            {
                logger.Error(message);
            }
            else
            {
                logger.Warn(message);
            }
        }
    }

    private static string LogPrefix(string code)
    {
        if (code.StartsWith("publish.", StringComparison.OrdinalIgnoreCase))
        {
            return "publish.audit";
        }

        if (code.StartsWith("geo.", StringComparison.OrdinalIgnoreCase))
        {
            return "geo.audit";
        }

        return "seo.audit";
    }

    private static void WriteGeoReport(string outputDir, SeoAuditReport report, ILogger logger, string? reportDir = null)
    {
        if (report.Summary is null)
        {
            return;
        }

        var geoReport = new GeoReport(
            Schema: "https://bukit.dev/schemas/geo-report.v1.json",
            SchemaVersion: "1.0",
            GeneratedAt: DateTimeOffset.UtcNow,
            GeoScore: report.Summary.GeoScore,
            LlmsTxtGenerated: report.Summary.LlmsTxtGenerated,
            LlmsFullTxtGenerated: report.Summary.LlmsFullTxtGenerated,
            GeoEnhancedCount: report.Summary.GeoEnhancedCount,
            GeoEnhancedRoutes: report.Routes
                .Where(r => r.SchemaTypes.Any(SeoSchemaValidator.IsGeoEnhancedType))
                .Select(r => new GeoRouteEntry(r.Url, r.SchemaTypes))
                .ToList());

        var json = JsonSerializer.Serialize(geoReport, GeoReportJsonContext.Default.GeoReport);
        var directory = reportDir ?? Path.Combine(outputDir, BuildReportPaths.ReportDirectoryName);
        FileWriter.WriteUtf8(directory, "geo-report.json", json + Environment.NewLine);
    }

    internal static SeoAuditReport Build(
        AppConfig config,
        string outputDir,
        IReadOnlyDictionary<string, SeoIndexEntry> seoIndex,
        IReadOnlyDictionary<string, SeoModel> seoModels,
        CanonicalContentGraph? contentGraph = null,
        bool requireHreflangTargets = true)
        => MachineReadabilityTrustAuditBuilder.Build(config, outputDir, seoIndex, seoModels, contentGraph, requireHreflangTargets).SeoReport;

    private static string CombineOutputPath(
        string language,
        string path,
        IReadOnlyDictionary<string, string> outputPrefixes)
    {
        if (!outputPrefixes.TryGetValue(language, out var prefix))
        {
            throw new InvalidOperationException($"No output prefix is defined for language '{language}'.");
        }

        return string.IsNullOrEmpty(prefix) ? path : Path.Combine(prefix, path);
    }
}
