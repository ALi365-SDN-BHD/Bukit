using Bukit.Config;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Engine.Primitives;
using Bukit.Rendering;

namespace Bukit.Engine;

internal sealed record MachineReadabilityTrustAuditResult(
    SeoAuditReport SeoReport,
    PublishAuditReport PublishReport,
    SeoRouteMap RouteMap);

internal static partial class MachineReadabilityTrustAuditBuilder
{
    internal static MachineReadabilityTrustAuditResult Build(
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
        return BuildPublishAuditCore(
            config,
            outputDir,
            seoIndex,
            seoModels,
            contentGraph,
            requireHreflangTargets,
            projectionResults,
            documentsByOutputPath,
            readPaths,
            routeSources,
            mergeIssues);
    }
}
