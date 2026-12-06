using System.Diagnostics;
using Bukit.Config;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Incremental;
using Bukit.Rendering;
using Bukit.Shared;
using Bukit.Theme;

namespace Bukit.Engine;

internal sealed class I18nPreparedBuild : IAsyncDisposable
{
    internal I18nPreparedBuild(
        string rootDir,
        string projectRootDir,
        string finalOutputDir,
        ConfigOverrides overrides,
        BuildPlan plan,
        ContentPipelineResult content,
        AssetSourceWorkspace assets,
        BuildDiagnosticLogger logger,
        IReadOnlyDictionary<string, IReadOnlyList<SeoAlternateModel>> seoAlternates)
    {
        RootDir = rootDir;
        ProjectRootDir = projectRootDir;
        FinalOutputDir = finalOutputDir;
        Overrides = overrides;
        Plan = plan;
        Content = content;
        Assets = assets;
        Logger = logger;
        SeoAlternates = seoAlternates;
    }

    internal string RootDir { get; }
    internal string ProjectRootDir { get; }
    internal string FinalOutputDir { get; }
    internal ConfigOverrides Overrides { get; }
    internal BuildPlan Plan { get; }
    internal ContentPipelineResult Content { get; }
    internal AssetSourceWorkspace Assets { get; }
    internal BuildDiagnosticLogger Logger { get; }
    internal IReadOnlyDictionary<string, IReadOnlyList<SeoAlternateModel>> SeoAlternates { get; }
    internal string AssetsDir => Assets.AssetsDir;
    internal string? ScssOutputDir => Assets.ScssOutputDir;

    public async ValueTask DisposeAsync()
    {
        Assets.Dispose();
        await SiteEngine.DisposeContentBodyStoreAsync(Content.BodyStore).ConfigureAwait(false);
    }
}

public sealed partial class SiteEngine
{
    internal async Task<I18nPreparedBuild> PrepareI18nWorktreeBuildAsync(
        AppConfig config,
        string rootDir,
        string projectRootDir,
        string finalOutputDir,
        ConfigOverrides overrides,
        CancellationToken cancellationToken,
        string? stagedMediaDir = null)
    {
        var buildLogger = new BuildDiagnosticLogger(_logger);
        var plan = BuildPlanner.Plan(
            config,
            rootDir,
            overrides,
            buildLogger,
            _timeProvider.GetUtcNow(),
            internalOutputDir: overrides.Output) with
        {
            EffectiveConfig = config
        };
        var contentConfig = stagedMediaDir is null ? config : config with
        {
            Content = config.Content with { Media = config.Content.Media with { DownloadDir = "assets/uploads" } }
        };
        var contentPipeline = new ContentPipeline(_contentProviderFactory, buildLogger);
        var content = await contentPipeline.ExecuteAsync(
            contentConfig,
            rootDir,
            overrides,
            stagedMediaDir ?? plan.MediaCacheDir,
            cancellationToken).ConfigureAwait(false);
        I18nLanguagePolicy.WarnIgnoredLegacyRedirects(config.Site, buildLogger);
        I18nLanguagePolicy.WarnDocumentLanguageIssues(content.Documents, config.Site, buildLogger);

        try
        {
            var seoAlternates = BuildWorktreeSeoAlternates(config, rootDir, content.Documents, buildLogger);
            var assets = await AssetSourceWorkspace.PrepareAsync(
                plan.AssetsDir,
                plan.EffectiveConfig.Theme.Scss,
                plan.EffectiveConfig.Theme.Images,
                buildLogger,
                plan.EffectiveConfig.Build.PublishDotFiles,
                plan.EffectiveConfig.Build.FollowSymlinks,
                cancellationToken).ConfigureAwait(false);
            return new I18nPreparedBuild(
                rootDir,
                projectRootDir,
                finalOutputDir,
                overrides,
                plan,
                content,
                assets,
                buildLogger,
                seoAlternates);
        }
        catch
        {
            await DisposeContentBodyStoreAsync(content.BodyStore).ConfigureAwait(false);
            throw;
        }
    }

    // Computed once in the parent so every language worker reuses the same hreflang groups.
    private static IReadOnlyDictionary<string, IReadOnlyList<SeoAlternateModel>> BuildWorktreeSeoAlternates(
        AppConfig config,
        string rootDir,
        IReadOnlyList<ContentDocument> documents,
        BuildDiagnosticLogger logger)
    {
        var languages = I18nOutputMerger.GetLanguages(config.Site);
        var defaultLanguage = I18nOutputMerger.GetDefaultLanguage(config.Site, languages);
        var resolvedTheme = ThemePathResolver.Resolve(rootDir, config.Theme, logger);
        var templateResolver = new ThemeTemplateResolver(
            ThemeBootstrapper.BootstrapRequired(config, rootDir, logger).Manifest);
        return SeoAlternatesService.BuildSeoAlternates(
            config,
            documents,
            languages,
            defaultLanguage,
            BuildPathUtils.NormalizeBaseUrl(config.Site.BaseUrl),
            templateResolver,
            rootDir,
            resolvedTheme.LayoutsDir);
    }

    internal async Task<(BuildVariantResult Result, int WarningCount, int ErrorCount)> ExecuteI18nWorktreeVariantAsync(
        I18nWorkerRequest request,
        I18nContentSnapshot snapshot,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (request.Schema != I18nWorktreeProtocol.RequestSchema ||
            snapshot.Schema != I18nWorktreeProtocol.ContentSchema ||
            !string.Equals(request.Head, snapshot.Head, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Worker request and content snapshot identities do not match.");
        }

        ConfigValidator.Validate(request.Config);
        var languages = I18nOutputMerger.GetLanguages(request.Config.Site);
        if (!languages.Contains(request.Language, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Worker language '{request.Language}' is not in the configured language set.");
        }

        var buildLogger = new BuildDiagnosticLogger(logger);
        var variantContext = CreateVariantContext(request, snapshot, languages, buildLogger);

        buildLogger.Info($"event=build.variant.start language={request.Language} baseUrl={variantContext.BaseUrl} outputDir={request.OutputDir}");
        var result = await BuildVariantAsync(
            variantContext,
            new DirectoryHashCache(buildLogger),
            cancellationToken,
            buildLogger).ConfigureAwait(false);
        buildLogger.FlushWarningSummary();
        buildLogger.Info($"event=build.variant.done language={request.Language} baseUrl={variantContext.BaseUrl} outputDir={request.OutputDir}");
        return (result, buildLogger.WarningCount, buildLogger.ErrorCount);
    }

    internal static SiteConfig VariantSite(SiteConfig site, string language, string baseUrl) =>
        SiteLanguageIdentity.Apply(site, language) with
        {
            Language = language,
            BaseUrl = baseUrl,
            // JSON gives the map back case-sensitive; the config reader builds it ignoring case.
            Collections = site.Collections is { } collections
                ? new Dictionary<string, CollectionConfig>(collections, StringComparer.OrdinalIgnoreCase)
                : null
        };

    private static BuildVariantContext CreateVariantContext(
        I18nWorkerRequest request,
        I18nContentSnapshot snapshot,
        IReadOnlyList<string> languages,
        BuildDiagnosticLogger buildLogger)
    {
        var resolved = ThemePathResolver.Resolve(request.RootDir, request.Config.Theme, buildLogger);
        var defaultLanguage = I18nOutputMerger.GetDefaultLanguage(request.Config.Site, languages);
        var rootBaseUrl = BuildPathUtils.NormalizeBaseUrl(request.Config.Site.BaseUrl);
        var seoAlternates = request.SeoAlternates;
        var layout = I18nOutputLayout.Create(request.Config.Site, languages, rootBaseUrl);
        var baseUrl = layout.BaseUrl(request.Language);
        var variantConfig = request.Config with
        {
            Site = VariantSite(request.Config.Site, request.Language, baseUrl),
            Content = request.Config.Content with { Media = request.Config.Content.Media with { DownloadDir = "assets/uploads" } }
        };
        var bodyStore = new DictionaryContentBodyStore(snapshot.Bodies);
        var contentGraph = CanonicalContentGraphBuilder.BuildFromDocuments(snapshot.Documents);
        var sharedAssets = request.SharedAssetsRoot is null
            ? null
            : SharedAssetScope.TryCreate(request.Config, languages, request.SharedAssetsRoot, logger: null);
        return new BuildVariantContext(
            variantConfig,
            request.RootDir,
            request.Overrides with
            {
                Output = request.OutputDir,
                CacheDir = request.CacheDir,
                Clean = false
            },
            I18nOutputMerger.FilterDocumentsByLanguage(snapshot.Documents, request.Language, defaultLanguage),
            contentGraph,
            bodyStore,
            request.OutputDir,
            baseUrl,
            resolved.LayoutsDir,
            request.AssetsDir,
            resolved.StaticDir,
            request.MediaDownloadDir,
            seoAlternates,
            rootBaseUrl,
            request.Language,
            defaultLanguage,
            snapshot.BuildStartedAt,
            resolved.ParentLayoutsDir,
            resolved.ParentAssetsDir,
            resolved.ParentStaticDir,
            resolved.UserLayoutsDir,
            request.ScssOutputDir,
            request.ProjectRootDir,
            SharedAssets: sharedAssets);
    }

    internal async Task<BuildResult> FinalizeI18nWorktreeBuildAsync(
        I18nPreparedBuild prepared,
        IReadOnlyList<BuildVariantResult> variants,
        int workerWarningCount,
        int workerErrorCount,
        CancellationToken cancellationToken)
    {
        var config = prepared.Plan.EffectiveConfig;
        var languages = I18nOutputMerger.GetLanguages(config.Site);
        if (variants.Count != languages.Count ||
            !variants.Select(x => x.Language).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(languages.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Worker results do not contain the complete configured language set.");
        }

        var (result, manifest) = await FinalizeMultiLanguageOutputsAsync(
            config,
            prepared.RootDir,
            prepared.Overrides,
            prepared.Plan.OutputDir,
            BuildPathUtils.NormalizeBaseUrl(config.Site.BaseUrl),
            prepared.Content.Documents.Count,
            variants,
            prepared.Plan.StartedAt,
            prepared.Plan.Stopwatch,
            prepared.Content.BodyCacheMetrics,
            prepared.Content.SchemaErrors,
            prepared.Logger,
            workerWarningCount,
            workerErrorCount,
            prepared.ProjectRootDir,
            prepared.FinalOutputDir,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var rootManifestPath = PublicOutputLifecycle.ManifestPath(prepared.RootDir, prepared.Overrides);
        foreach (var variant in variants)
        {
            if (variant.PendingManifest is { } pending && pending.ManifestPath != rootManifestPath)
            {
                pending.Manifest.Save(pending.ManifestPath);
            }
        }
        manifest.Save(rootManifestPath);
        WriteOutputMarker(prepared.Plan.OutputDir);
        BuildRecoveryTracker.MarkCompleted(prepared.Plan.OutputDir);
        prepared.Logger.FlushWarningSummary();
        prepared.Logger.Info($"Build completed: {Path.GetFullPath(prepared.FinalOutputDir)}");
        prepared.Logger.Info("event=build.done");
        return result;
    }

    // Language variants leave these diagnostics to the parent, which logs each distinct one once.
    private static void LogMergedDiagnostics(
        AppConfig config,
        string outputDir,
        IReadOnlyList<BuildVariantResult> variantResults,
        BuildDiagnosticLogger buildLogger,
        IReadOnlyList<PublishProjectionResult> projectionResults)
    {
        SignedLinkDiagnostics.ReportMerged(variantResults, buildLogger);
        var languages = I18nOutputMerger.GetLanguages(config.Site);
        var layout = I18nOutputLayout.For(config.Site);
        var prefixes = languages.ToDictionary(
            language => language,
            layout.RelativeOutputPrefix,
            StringComparer.OrdinalIgnoreCase);
        SeoAuditReportWriter.WriteMerged(
            config,
            outputDir,
            [.. variantResults.Select(variant => variant.ToPublishedVariant())],
            buildLogger,
            prefixes,
            projectionResults,
            ToVariantAuditIssues(variantResults));
    }

    private (BuildManifest Manifest, IReadOnlyList<PublishProjectionResult> Projections) WriteRootOutputs(
        AppConfig config,
        string rootDir,
        ConfigOverrides overrides,
        string outputDir,
        string rootBaseUrl,
        IReadOnlyList<BuildVariantResult> variantResults,
        BuildDiagnosticLogger buildLogger,
        ReportStageTimer reportTimer)
    {
        try
        {
            var previous = BuildManifest.Load(PublicOutputLifecycle.ManifestPath(rootDir, overrides), buildLogger);
            var staticRobots = I18nRootRobotsWriter.HasStaticRobots(config, variantResults);
            var rootOutputs = PublicOutputLifecycle.ProjectionPlan(config, [], root: true).ToList();
            if (staticRobots)
            {
                // The default language variant plans the static copy; the root plan must not own it.
                rootOutputs.RemoveAll(item => item.Destination == "robots.txt");
            }
            else
            {
                rootOutputs.RemoveAll(item => item.Destination == "robots.txt" && !previous.OwnedOutputs.Contains("robots.txt") &&
                    File.Exists(Path.Combine(outputDir, "robots.txt")));
            }

            var completedManifest = reportTimer.Step("collect-and-clean", () => PublicOutputLifecycle.CollectAndClean(
                rootDir, overrides, outputDir, variantResults, buildLogger, rootOutputs, config.Site));
            if (!staticRobots && rootOutputs.Any(x => x.Destination == "robots.txt") && PublicOutputLifecycle.SameRoot(previous, outputDir) && previous.OwnedOutputs.Contains("robots.txt"))
            {
                PublicOutputLifecycle.DeleteOwnedFile(outputDir, "robots.txt");
            }

            return (completedManifest, reportTimer.Step("root-outputs", () => I18nOutputMerger.GenerateRootOutputs(
                config, outputDir, rootBaseUrl, variantResults, buildLogger, _searchIndexBuilder, skipRootRobots: staticRobots)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The merged audit never runs, so log what the language variants handed back
            // (worktree staging output, and with it their report files, is deleted on failure).
            LogVariantDiagnostics(config, variantResults, buildLogger);
            throw;
        }
    }

    private static void LogVariantDiagnostics(AppConfig config, IReadOnlyList<BuildVariantResult> variantResults, ILogger logger)
    {
        SignedLinkDiagnostics.ReportMerged(variantResults, logger);
        SeoAuditReportWriter.LogVariantIssues(ToVariantAuditIssues(variantResults), logger,
            I18nOutputLayout.For(config.Site).RelativeOutputPrefix, config.Site.SitemapMode);
    }

    private static VariantAuditIssues[] ToVariantAuditIssues(IReadOnlyList<BuildVariantResult> variantResults)
        => [.. variantResults.Select(variant => new VariantAuditIssues(variant.Language, variant.BaseUrl, variant.AuditIssues))];

    private async Task<(BuildResult Result, BuildManifest Manifest)> FinalizeMultiLanguageOutputsAsync(
        AppConfig config,
        string rootDir,
        ConfigOverrides overrides,
        string outputDir,
        string rootBaseUrl,
        int documentCount,
        IReadOnlyList<BuildVariantResult> variantResults,
        DateTimeOffset buildStartedAt,
        Stopwatch buildStopwatch,
        BodyCacheMetrics? bodyCacheMetrics,
        IReadOnlyList<ContentValidationIssue> schemaErrors,
        BuildDiagnosticLogger buildLogger,
        int additionalWarningCount,
        int additionalErrorCount,
        string? reportedRootDir,
        string? reportedOutputDir,
        CancellationToken cancellationToken)
    {
        var reportTimer = new ReportStageTimer(buildLogger, ReportStageTimer.FinalizeScope);
        ContentMediaOutput.ValidateDeferredRootMedia(config, variantResults);
        var (completedManifest, projectionResults) = WriteRootOutputs(
            config, rootDir, overrides, outputDir, rootBaseUrl, variantResults, buildLogger, reportTimer);
        reportTimer.Step("seo-audit-merged", () => LogMergedDiagnostics(config, outputDir, variantResults, buildLogger, projectionResults));
        var reportVariants = reportedOutputDir is null
            ? variantResults
            : [.. variantResults.Select(variant => variant with
            {
                OutputDir = Path.Combine(
                    reportedOutputDir,
                    Path.GetRelativePath(outputDir, variant.OutputDir))
            })];
        if (!string.IsNullOrWhiteSpace(overrides.MetricsPath))
        {
            reportTimer.Step("metrics-write", () => MetricsWriter.WriteIfRequested(reportedRootDir ?? rootDir, overrides.MetricsPath, config, reportedOutputDir ?? outputDir, documentCount, reportVariants, bodyCacheMetrics));
        }
        var generatedFiles = reportTimer.Step("output-inventory", () => BuildOutputInventory.Create(outputDir));
        buildStopwatch.Stop();
        var buildResult = BuildResultFactory.Create(
            config,
            reportedRootDir ?? rootDir,
            outputDir,
            overrides,
            buildStartedAt,
            DateTimeOffset.UtcNow,
            buildStopwatch.ElapsedMilliseconds,
            reportVariants,
            schemaErrors,
            generatedFiles,
            warningCount: buildLogger.WarningCount + additionalWarningCount,
            errorCount: buildLogger.ErrorCount + additionalErrorCount,
            reportedOutputDir: reportedOutputDir);
        var securityData = reportTimer.Step("security-data", () => BuildReporter.CreateSecurityReportData(config, rootDir, outputDir, variantResults));
        await BuildReporter.WriteIfEnabledAsync(config, rootDir, outputDir, buildResult, variantResults, _logger, securityData, reportTimer, cancellationToken).ConfigureAwait(false);
        reportTimer.Step("security-gate", () => BuildReporter.EnforceSecurityGate(config, securityData, overrides.IsCI, _logger));
        reportTimer.Complete();
        return (buildResult, completedManifest);
    }

    internal static ValueTask DisposeContentBodyStoreAsync(IContentBodyStore bodyStore)
        => DisposeBodyStoreAsync(bodyStore);
}
