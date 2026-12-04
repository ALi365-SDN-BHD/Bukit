using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bukit.Config;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Engine.Plugins;
using Bukit.Engine.Tests.Infrastructure;
using Bukit.Routing;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Shared;
using Xunit;
using Xunit.Sdk;

namespace Bukit.Engine.Tests;

public sealed class BuildReporterTests
{
    [Fact]
    public void WriterPlan_PreservesEnabledAndDisabledExecutionOrder()
    {
        Assert.Equal(
            new[] { "build", "routes", "assets", "incremental", "publish-url-snapshot", "release-bundle", "artifact-manifest", "digest" },
            BuildReportWriterPlan.Create(enabled: true).Select(writer => writer.Name));
        Assert.Equal(
            new[] { "release-bundle", "artifact-manifest", "digest" },
            BuildReportWriterPlan.Create(enabled: false).Select(writer => writer.Name));
    }

    private sealed class DiagnosticProbeLogger : ILogger
    {
        private int _debugCount;
        private int _infoCount;
        private int _warningCount;
        private int _errorCount;

        internal int DebugCount => Volatile.Read(ref _debugCount);
        internal int InfoCount => Volatile.Read(ref _infoCount);
        internal int WarningCount => Volatile.Read(ref _warningCount);
        internal int ErrorCount => Volatile.Read(ref _errorCount);

        public void Debug(string message) => Interlocked.Increment(ref _debugCount);
        public void Info(string message) => Interlocked.Increment(ref _infoCount);
        public void Warn(string message) => Interlocked.Increment(ref _warningCount);
        public void Error(string message) => Interlocked.Increment(ref _errorCount);
    }

    [Fact]
    public void BuildDiagnosticLogger_ForwardsEveryLevelAndCountsDiagnostics()
    {
        var inner = new DiagnosticProbeLogger();
        var logger = new BuildDiagnosticLogger(inner);

        logger.Debug("debug");
        logger.Info("info");
        logger.Warn("warning");
        logger.Error("error");

        Assert.Equal(1, inner.DebugCount);
        Assert.Equal(1, inner.InfoCount);
        Assert.Equal(1, inner.WarningCount);
        Assert.Equal(1, inner.ErrorCount);
        Assert.Equal(1, logger.WarningCount);
        Assert.Equal(1, logger.ErrorCount);
    }

    [Fact]
    public void BuildDiagnosticLogger_ConcurrentForwardersShareAtomicCounts()
    {
        var root = new BuildDiagnosticLogger(new DiagnosticProbeLogger());
        var first = root.ForwardTo(new DiagnosticProbeLogger());
        var second = root.ForwardTo(new DiagnosticProbeLogger());

        Parallel.For(0, 1000, index =>
        {
            var logger = index % 2 == 0 ? first : second;
            logger.Warn($"warning-{index}");
            logger.Error($"error-{index}");
        });

        Assert.Equal(1000, root.WarningCount);
        Assert.Equal(1000, root.ErrorCount);
    }

    [Fact]
    public void BuildDiagnosticLogger_FilteredDuplicateWarningsStillCountOncePerCall()
    {
        using var stderr = new StringWriter();
        var original = Console.Error;
        var root = new BuildDiagnosticLogger(new ConsoleLogger(LogLevel.Error));
        try
        {
            Console.SetError(stderr);
            root.Warn("same event text");
            root.ForwardTo(new ConsoleLogger(LogLevel.Error)).Warn("same event text");
        }
        finally { Console.SetError(original); }
        Assert.Empty(stderr.ToString());
        Assert.Equal(2, root.WarningCount);
    }

    [Fact]
    public async Task SecurityGate_AfterReportDoesNotRewriteSnapshotOrBackfillCounts()
    {
        string root = CreateTempDir();
        try
        {
            var config = CreateConfig(enabled: true);
            config = config with { Build = config.Build with { Report = config.Build.Report with { SecurityFailMode = "warn" } } };
            var variant = CreateVariant(root);
            var result = CreateResult(config, root, variant);
            var sink = new DiagnosticProbeLogger();
            var counted = new BuildDiagnosticLogger(sink);
            await BuildReporter.WriteIfEnabledAsync(config, root, root, result, [variant], sink);
            string report = Path.Combine(root, ".bukit", "build-report.json");
            byte[] before = File.ReadAllBytes(report);
            var failed = new SecurityReportData("failed", "passed", "passed", "passed", "passed", [], ["failed"]);
            BuildReporter.EnforceSecurityGate(config, failed, false, sink);
            Assert.Equal(1, sink.WarningCount);
            Assert.Equal(0, counted.WarningCount);
            Assert.Equal(before, File.ReadAllBytes(report));
            config = config with { Build = config.Build with { Report = config.Build.Report with { SecurityFailMode = "strict" } } };
            Assert.Equal("BKT-BUILD-SECURITY-0001: security-report.json contains failed checks (mode=strict).",
                Assert.Throws<InvalidOperationException>(() => BuildReporter.EnforceSecurityGate(config, failed, false, sink)).Message);
            config = config with { Build = config.Build with { Report = config.Build.Report with { SecurityFailMode = "off" } } };
            BuildReporter.EnforceSecurityGate(config, failed, true, sink);
            Assert.Equal(1, sink.WarningCount);
        }
        finally { TestCleanup.DeleteDirectory(root); }
    }

    [Fact]
    public async Task OutputInventories_DoNotIncludeFilesThroughDirectorySymlink()
    {
        var tempDir = CreateTempDir();
        var assetsDir = Path.Combine(tempDir, "assets");
        var externalDir = CreateTempDir();
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "local.css"), "local");
        File.WriteAllText(Path.Combine(externalDir, "secret.css"), "secret");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(assetsDir, "linked-external"), externalDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw SkipException.ForSkip($"Directory symlinks are unavailable: {ex.GetType().Name}");
        }

        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        Assert.Equal(1, result.Summary.AssetCount);
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(tempDir, ".bukit", "assets.json")));
        Assert.DoesNotContain(
            assets.RootElement.GetProperty("assets").EnumerateArray(),
            item => item.GetProperty("path").GetString()!.Contains("linked-external", StringComparison.Ordinal));
        using var checksums = JsonDocument.Parse(File.ReadAllText(Path.Combine(tempDir, ".bukit", "release-bundle-checksums.json")));
        Assert.DoesNotContain(
            checksums.RootElement.GetProperty("files").EnumerateArray(),
            item => item.GetProperty("path").GetString()!.Contains("linked-external", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteIfEnabled_WritesBuildReportWithCoreFields()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var reportPath = Path.Combine(tempDir, ".bukit", "build-report.json");
        Assert.True(File.Exists(reportPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/build-report.v1.json");
        AssertExactProperties(
            root,
            "schema", "schemaVersion", "version", "startedAt", "endedAt", "durationMs",
            "environment", "project", "summary", "incremental", "generatedFiles");
        AssertExactProperties(root.GetProperty("environment"), "os", "runtime", "aot");
        AssertExactProperties(root.GetProperty("project"), "root", "output", "contentSource", "themeName");
        AssertExactProperties(
            root.GetProperty("summary"),
            "pageCount", "routeCount", "assetCount", "mediaCount", "pluginCount",
            "warningCount", "errorCount", "schemaErrorCount");
        AssertExactProperties(root.GetProperty("incremental"), "enabled", "cacheHitCount", "cacheMissCount");
        Assert.Equal(JsonValueKind.Array, root.GetProperty("generatedFiles").ValueKind);
        Assert.True(root.TryGetProperty("version", out _));
        Assert.True(root.TryGetProperty("startedAt", out _));
        Assert.True(root.TryGetProperty("endedAt", out _));
        Assert.True(root.GetProperty("durationMs").GetInt64() >= 0);
        Assert.Equal("sources", root.GetProperty("project").GetProperty("contentSource").GetString());
        Assert.Equal(1, root.GetProperty("summary").GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task WriteIfEnabled_WritesRoutesInStableOrder()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var routesPath = Path.Combine(tempDir, ".bukit", "routes.json");
        Assert.True(File.Exists(routesPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(routesPath));
        AssertArtifactContract(doc.RootElement, "https://bukit.dev/schemas/routes.v1.json");
        var routes = doc.RootElement.GetProperty("routes");
        Assert.Equal("/archive/2024/", routes[0].GetProperty("url").GetString());
        Assert.Equal("/blog/alpha/", routes[1].GetProperty("url").GetString());
        Assert.Equal("blog/alpha/index.html", routes[1].GetProperty("outputPath").GetString());
        Assert.Equal("pages/post.html", routes[1].GetProperty("template").GetString());
        Assert.Equal("post", routes[1].GetProperty("kind").GetString());
        Assert.Equal("zh-CN", routes[1].GetProperty("language").GetString());
        Assert.Equal("/blog/zeta/", routes[2].GetProperty("url").GetString());
    }

    [Fact]
    public async Task WriteIfEnabled_IncludesDerivedRoutes()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var routesPath = Path.Combine(tempDir, ".bukit", "routes.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(routesPath));
        var routes = doc.RootElement.GetProperty("routes").EnumerateArray().ToList();
        var archiveRoute = Assert.Single(routes, route => route.GetProperty("url").GetString() == "/archive/2024/");
        Assert.Equal("archive/2024/index.html", archiveRoute.GetProperty("outputPath").GetString());
        Assert.Equal("pages/archive.html", archiveRoute.GetProperty("template").GetString());
        Assert.Equal("derived", archiveRoute.GetProperty("kind").GetString());
        Assert.Equal("zh-CN", archiveRoute.GetProperty("language").GetString());
    }

    [Fact]
    public async Task WriteIfEnabled_PrefixesMultilingualRoutesAndRespectsNonRootBaseUrl()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        config = config with
        {
            Site = config.Site with
            {
                BaseUrl = "/docs/",
                Languages = ["zh-CN", "en"],
                DefaultLanguage = "zh-CN",
                DefaultLanguageInSubdir = false
            }
        };

        var zhVariant = CreateVariant(tempDir) with
        {
            Language = "zh-CN",
            BaseUrl = "/docs/",
            StaticRoutes = [new RouteInfo("/404.html", "404.html", "static")],
            PluginOutputs = [new PluginOutputTrackingInfo("search", "after-render", "search.json")]
        };
        var enVariant = CreateVariant(Path.Combine(tempDir, "en")) with
        {
            Language = "en",
            BaseUrl = "/docs/en/",
            StaticRoutes = [new RouteInfo("/404.html", "404.html", "static")],
            PluginOutputs = [new PluginOutputTrackingInfo("search", "after-render", "search.json")]
        };
        var result = CreateResult(config, tempDir, zhVariant);

        await BuildReporter.WriteIfEnabledAsync(
            config,
            tempDir,
            tempDir,
            result,
            [zhVariant, enVariant],
            new ConsoleLogger(LogLevel.Error));

        var routesPath = Path.Combine(tempDir, ".bukit", "routes.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(routesPath));
        var routes = doc.RootElement.GetProperty("routes").EnumerateArray().ToList();

        Assert.Equal(routes.Count, routes.Select(r => r.GetProperty("url").GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var zhPost = Assert.Single(routes, r => r.GetProperty("url").GetString() == "/docs/blog/alpha/");
        Assert.Equal("blog/alpha/index.html", zhPost.GetProperty("outputPath").GetString());
        Assert.Equal("zh-CN", zhPost.GetProperty("language").GetString());

        var enPost = Assert.Single(routes, r => r.GetProperty("url").GetString() == "/docs/en/blog/alpha/");
        Assert.Equal("en/blog/alpha/index.html", enPost.GetProperty("outputPath").GetString());
        Assert.Equal("en", enPost.GetProperty("language").GetString());

        var enDerived = Assert.Single(routes, r => r.GetProperty("url").GetString() == "/docs/en/archive/2024/");
        Assert.Equal("en/archive/2024/index.html", enDerived.GetProperty("outputPath").GetString());

        var enStatic = Assert.Single(routes, r => r.GetProperty("url").GetString() == "/docs/en/404.html");
        Assert.Equal("en/404.html", enStatic.GetProperty("outputPath").GetString());

        var enPlugin = Assert.Single(routes, r => r.GetProperty("url").GetString() == "/docs/en/search.json");
        Assert.Equal("en/search.json", enPlugin.GetProperty("outputPath").GetString());
    }

    [Fact]
    public async Task WriteIfEnabled_WritesAssetsWithHashAndSize()
    {
        var tempDir = CreateTempDir();
        var assetsDir = Path.Combine(tempDir, "assets", "css");
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "main.css"), "body{color:#111}");
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var assetsPath = Path.Combine(tempDir, ".bukit", "assets.json");
        Assert.True(File.Exists(assetsPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
        AssertArtifactContract(doc.RootElement, "https://bukit.dev/schemas/assets.v1.json");
        var asset = doc.RootElement.GetProperty("assets")[0];
        Assert.Equal("assets/css/main.css", asset.GetProperty("path").GetString());
        Assert.Equal("assets/css/main.css", asset.GetProperty("source").GetString());
        Assert.True(asset.GetProperty("size").GetInt64() > 0);
        Assert.StartsWith("sha256:", asset.GetProperty("hash").GetString());
    }

    [Fact]
    public async Task WriteIfEnabled_WritesIncrementalManifest()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var manifestPath = Path.Combine(tempDir, ".bukit", "incremental-manifest.json");
        Assert.True(File.Exists(manifestPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/incremental-manifest.v1.json");
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, root.GetProperty("cacheHitCount").GetInt32());
        Assert.Equal(1, root.GetProperty("cacheMissCount").GetInt32());
        Assert.Equal(1, root.GetProperty("renderReasons").GetProperty("full_render").GetInt32());
        var variantElement = Assert.Single(root.GetProperty("variants").EnumerateArray());
        Assert.Equal("zh-CN", variantElement.GetProperty("language").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedNoCleanBuilds_KeepArtifactAndDigestHashesCurrent(bool enabled)
    {
        using var site = new SiteBuilder();
        site.Markdown("page", "Page", "Fixed local Markdown body.");
        var config = site.Config;
        config = config with { Build = config.Build with { Report = config.Build.Report with { Enabled = enabled } } };
        var engine = new SiteEngine(new ConsoleLogger(LogLevel.Error));
        var reportDir = Path.Combine(site.Output, ".bukit");
        var artifactPath = Path.Combine(reportDir, "artifact-manifest.json");
        var digestPath = Path.Combine(reportDir, "build-manifest-digest.json");

        for (var build = 0; build < 2; build++)
        {
            if (build > 0) Assert.True(File.Exists(digestPath));
            await engine.BuildAsync(config, site.Root, new ConfigOverrides { Clean = false, Jobs = 1 });

            var reportPaths = Directory.EnumerateFiles(reportDir, "*.json")
                .Select(path => Path.GetFileName(path)!).ToArray();
            var artifactPaths = reportPaths.Where(path => path is not "artifact-manifest.json" and not "build-manifest-digest.json");
            Assert.Contains("security-report.json", artifactPaths);
            Assert.Contains("release-bundle-checksums.json", artifactPaths);
            if (enabled) Assert.Contains("analytics-report.json", artifactPaths);
            using var artifacts = JsonDocument.Parse(File.ReadAllText(artifactPath));
            ReportAssertions.Files(artifacts.RootElement, "artifacts", artifactPaths,
                path => File.ReadAllBytes(Path.Combine(reportDir, path)), "artifactCount", "artifactSetHash");

            using var digest = JsonDocument.Parse(File.ReadAllText(digestPath));
            ReportAssertions.Files(digest.RootElement, "reports", reportPaths.Where(path => path != "build-manifest-digest.json"),
                path => File.ReadAllBytes(Path.Combine(reportDir, path)), "reportCount", "reportSetHash");
            Assert.Equal(ReportAssertions.Hash(File.ReadAllBytes(artifactPath)),
                digest.RootElement.GetProperty("artifactManifestHash").GetString());
        }
    }

    [Fact]
    public async Task WriteIfEnabled_WritesArtifactManifestWithHashes()
    {
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "index.html"), "<html>home</html>");
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var manifestPath = Path.Combine(tempDir, ".bukit", "artifact-manifest.json");
        Assert.True(File.Exists(manifestPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/artifact-manifest.v1.json");
        Assert.StartsWith("sha256:", root.GetProperty("artifactSetHash").GetString());
        var artifacts = root.GetProperty("artifacts").EnumerateArray().ToList();
        Assert.Equal(root.GetProperty("artifactCount").GetInt32(), artifacts.Count);
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "build-report.json");
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "routes.json");
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "assets.json");
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "incremental-manifest.json");
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "release-bundle-checksums.json");
        Assert.Contains(artifacts, x => x.GetProperty("path").GetString() == "security-report.json");
        Assert.All(artifacts, x => Assert.StartsWith("sha256:", x.GetProperty("hash").GetString()));

        var buildReportArtifact = Assert.Single(
            artifacts,
            artifact => artifact.GetProperty("path").GetString() == "build-report.json");
        var buildReportPath = Path.Combine(tempDir, ".bukit", "build-report.json");
        var expectedBuildReportHash = "sha256:" + Convert.ToHexString(
            SHA256.HashData(File.ReadAllBytes(buildReportPath))).ToLowerInvariant();
        Assert.Equal(expectedBuildReportHash, buildReportArtifact.GetProperty("hash").GetString());
    }

    [Fact]
    public async Task WriteIfEnabled_IncludesSingleVariantAnalyticsReportInArtifactManifest()
    {
        var tempDir = CreateTempDir();
        var reportDir = Path.Combine(tempDir, ".bukit");
        Directory.CreateDirectory(reportDir);
        File.WriteAllText(Path.Combine(reportDir, "analytics-report.json"), "{}");
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, [variant], new ConsoleLogger(LogLevel.Error));

        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(reportDir, "artifact-manifest.json")));
        Assert.Contains(
            document.RootElement.GetProperty("artifacts").EnumerateArray(),
            artifact => artifact.GetProperty("path").GetString() == "analytics-report.json");
    }

    [Fact]
    public async Task WriteIfEnabled_IncludesMultiVariantAnalyticsReportsWithoutChangingTopLevelPaths()
    {
        var tempDir = CreateTempDir();
        var enDir = Path.Combine(tempDir, "en");
        var zhDir = Path.Combine(tempDir, "zh");
        Directory.CreateDirectory(Path.Combine(enDir, ".bukit"));
        Directory.CreateDirectory(Path.Combine(zhDir, ".bukit"));
        File.WriteAllText(Path.Combine(enDir, ".bukit", "analytics-report.json"), "{}");
        File.WriteAllText(Path.Combine(zhDir, ".bukit", "analytics-report.json"), "{}");
        var config = CreateConfig(enabled: true);
        var en = CreateVariant(enDir) with { Language = "en" };
        var zh = CreateVariant(zhDir) with { Language = "zh" };
        var result = CreateResult(config, tempDir, en);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, [en, zh], new ConsoleLogger(LogLevel.Error));

        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(tempDir, ".bukit", "artifact-manifest.json")));
        var paths = document.RootElement.GetProperty("artifacts").EnumerateArray()
            .Select(artifact => artifact.GetProperty("path").GetString()).ToArray();
        Assert.Contains("build-report.json", paths);
        Assert.Contains("en/.bukit/analytics-report.json", paths);
        Assert.Contains("zh/.bukit/analytics-report.json", paths);
        Assert.DoesNotContain("../en/.bukit/analytics-report.json", paths);
    }

    [Fact]
    public async Task WriteIfEnabled_DoesNotFollowVariantAnalyticsReportSymlinkOutsideOutputRoot()
    {
        var tempDir = CreateTempDir();
        var outsideDir = CreateTempDir();
        var variantDir = Path.Combine(tempDir, "en");
        var variantReportDir = Path.Combine(variantDir, ".bukit");
        Directory.CreateDirectory(variantReportDir);
        var outsideReport = Path.Combine(outsideDir, "analytics-report.json");
        File.WriteAllText(outsideReport, "{\"outside\":true}");
        var linkedReport = Path.Combine(variantReportDir, "analytics-report.json");
        File.CreateSymbolicLink(linkedReport, outsideReport);
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(variantDir) with { Language = "en" };
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, [variant], new ConsoleLogger(LogLevel.Error));

        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(tempDir, ".bukit", "artifact-manifest.json")));
        Assert.DoesNotContain(
            document.RootElement.GetProperty("artifacts").EnumerateArray(),
            artifact => artifact.GetProperty("path").GetString() == "en/.bukit/analytics-report.json");
    }

    [Fact]
    public async Task WriteIfEnabled_WritesBuildManifestDigest()
    {
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "index.html"), "<html>home</html>");
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var digestPath = Path.Combine(tempDir, ".bukit", "build-manifest-digest.json");
        Assert.True(File.Exists(digestPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(digestPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/build-manifest-digest.v1.json");
        Assert.StartsWith("sha256:", root.GetProperty("reportSetHash").GetString());
        Assert.True(root.GetProperty("reportCount").GetInt32() >= 3);
        var reports = root.GetProperty("reports").EnumerateArray().ToList();
        Assert.Contains(reports, x => x.GetProperty("path").GetString() == "artifact-manifest.json");
        Assert.Contains(reports, x => x.GetProperty("path").GetString() == "release-bundle-checksums.json");
        Assert.Contains(reports, x => x.GetProperty("path").GetString() == "security-report.json");
    }

    [Fact]
    public async Task WriteIfEnabled_WritesReleaseBundleChecksums()
    {
        var tempDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(tempDir, "assets", "css"));
        File.WriteAllText(Path.Combine(tempDir, "index.html"), "<html>home</html>");
        File.WriteAllText(Path.Combine(tempDir, "assets", "css", "main.css"), "body{color:#111}");
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var checksumsPath = Path.Combine(tempDir, ".bukit", "release-bundle-checksums.json");
        Assert.True(File.Exists(checksumsPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(checksumsPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/release-bundle-checksums.v1.json");
        Assert.StartsWith("sha256:", root.GetProperty("bundleHash").GetString());
        var files = root.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(root.GetProperty("fileCount").GetInt32(), files.Count);
        Assert.Contains(files, x => x.GetProperty("path").GetString() == "index.html");
        Assert.Contains(files, x => x.GetProperty("path").GetString() == "assets/css/main.css");
        Assert.DoesNotContain(files, x => x.GetProperty("path").GetString()!.StartsWith(".bukit/", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReleaseChecksums_ExcludeOnlyRootRecoveryState_AndMatchCompletedBytes(bool enabled)
    {
        using var sandbox = new SiteSandbox();
        sandbox.Write("index.html", "<html>home</html>");
        sandbox.Write("nested/.bukit-build-state.json", "public content");
        sandbox.Write(".bukit-output-marker", "bukit-output\n");
        sandbox.Write(".bukit/internal.json", "{}");
        BuildRecoveryTracker.MarkStarted(sandbox.Root);
        var config = CreateConfig(enabled);
        var variant = CreateVariant(sandbox.Root);
        var result = CreateResult(config, sandbox.Root, variant);

        await BuildReporter.WriteIfEnabledAsync(config, sandbox.Root, sandbox.Root, result, [variant], new ConsoleLogger(LogLevel.Error));
        BuildRecoveryTracker.MarkCompleted(sandbox.Root);

        using var state = JsonDocument.Parse(File.ReadAllText(sandbox.PathFor(".bukit-build-state.json")));
        Assert.Equal("completed", state.RootElement.GetProperty("status").GetString());
        using var report = JsonDocument.Parse(File.ReadAllText(sandbox.PathFor(".bukit/release-bundle-checksums.json")));
        ReportAssertions.Schema("release-bundle-checksums.json", report.RootElement);
        ReportAssertions.Files(report.RootElement, "files",
            [".bukit-output-marker", "index.html", "nested/.bukit-build-state.json"],
            path => File.ReadAllBytes(sandbox.PathFor(path)), "fileCount", "bundleHash");
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("warning")]
    [InlineData("failed")]
    [InlineData("not_checked")]
    [InlineData("not_applicable")]
    public void SecurityReportSchema_RequiresPrivacyCheck_AndRejectsUnknownOrInvalidFields(string status)
    {
        using var sandbox = new SiteSandbox();
        var path = sandbox.PathFor("security-report.json");
        var data = new SecurityReportData("passed", "passed", "not_applicable", "not_applicable", status, [], []);
        BuildReporterSecurity.WriteSecurityReport(path, CreateConfig(enabled: true), data);
        var report = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(status, report["checks"]!["publicOutputPrivacy"]!["status"]!.GetValue<string>());
        ReportAssertions.Schema("security-report.json", JsonSerializer.SerializeToElement(report));

        foreach (var mutation in new[] { "missing", "unknown-check", "unknown-field", "status", "severity" })
        {
            var mutant = report.DeepClone();
            var checks = mutant["checks"]!.AsObject();
            if (mutation == "missing") checks.Remove("publicOutputPrivacy");
            else if (mutation == "unknown-check") checks["unexpected"] = checks["publicOutputPrivacy"]!.DeepClone();
            else checks["publicOutputPrivacy"]![mutation == "unknown-field" ? "unexpected" : mutation] = "invalid";
            Assert.Throws<InvalidDataException>(() => ReportAssertions.Schema("security-report.json", JsonSerializer.SerializeToElement(mutant)));
        }
    }

    [Fact]
    public async Task WriteIfEnabled_WritesSecurityReport()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        var securityPath = Path.Combine(tempDir, ".bukit", "security-report.json");
        Assert.True(File.Exists(securityPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(securityPath));
        var root = doc.RootElement;
        AssertArtifactContract(root, "https://bukit.dev/schemas/security-report.v1.json");
        Assert.Equal("warning", root.GetProperty("status").GetString());
        var routeTraversal = root.GetProperty("checks").GetProperty("routeTraversal");
        Assert.Equal("not_checked", routeTraversal.GetProperty("status").GetString());
        Assert.Equal("error", routeTraversal.GetProperty("severity").GetString());
        Assert.Equal(1, root.GetProperty("warnings").GetArrayLength());
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
        Assert.False(root.TryGetProperty("externalPlugins", out _));
    }

    [Fact]
    public async Task WriteIfEnabled_WithSecurityData_WritesRealCheckResults()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: true);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);
        var securityData = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, new[] { variant });

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error), securityData);

        var securityPath = Path.Combine(tempDir, ".bukit", "security-report.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(securityPath));
        var root = doc.RootElement;
        Assert.Equal("passed", root.GetProperty("status").GetString());
        var checks = root.GetProperty("checks");
        Assert.Equal("passed", checks.GetProperty("routeTraversal").GetProperty("status").GetString());
        Assert.Equal("passed", checks.GetProperty("unsafeSlug").GetProperty("status").GetString());
        Assert.Equal("not_applicable", checks.GetProperty("pluginOutputPath").GetProperty("status").GetString());
        Assert.Equal("not_applicable", checks.GetProperty("remoteThemeLock").GetProperty("status").GetString());
        Assert.Equal("not_applicable", checks.GetProperty("publicOutputPrivacy").GetProperty("status").GetString());
        Assert.Equal(0, root.GetProperty("warnings").GetArrayLength());
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public void CreateSecurityReportData_FailsWhenPublicOutputContainsKnownNotionIdentifiersOrProviderMarkers()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var tempDir = CreateTempDir();
        var publicDir = Path.Combine(tempDir, "content");
        var internalDir = Path.Combine(tempDir, ".bukit");
        Directory.CreateDirectory(publicDir);
        Directory.CreateDirectory(internalDir);
        File.WriteAllText(
            Path.Combine(publicDir, "leak.json"),
            $$"""{"id":"posts:{{notionId}}","source":"notion"}""");
        File.WriteAllText(
            Path.Combine(internalDir, "publish-audit-report.json"),
            $$"""{"sourceItemId":"posts:{{notionId}}","source":"notion"}""");

        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
        var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

        Assert.Equal("failed", data.PublicOutputPrivacy);
        var error = Assert.Single(data.Errors, value => value.Contains("content/leak.json", StringComparison.Ordinal));
        Assert.DoesNotContain(notionId, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateSecurityReportData_IgnoresInternalReportsAndUnrelatedBusinessUuid()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        const string businessId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        var tempDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(tempDir, ".bukit"));
        File.WriteAllText(Path.Combine(tempDir, "public.json"), $$"""{"businessId":"{{businessId}}"}""");
        File.WriteAllText(
            Path.Combine(tempDir, ".bukit", "seo-report.json"),
            $$"""{"sourceItemId":"posts:{{notionId}}","source":"notion"}""");

        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
        var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

        Assert.Equal("passed", data.PublicOutputPrivacy);
        Assert.Empty(data.Errors);
    }

    [Fact]
    public void CreateSecurityReportData_DetectsCompactKnownIdentifierWithoutProviderMarker()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "public.txt"), notionId.Replace("-", string.Empty, StringComparison.Ordinal));
        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
        var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

        Assert.Equal("failed", data.PublicOutputPrivacy);
        Assert.Contains(data.Errors, error => error.Contains("public.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void CreateSecurityReportData_DetectsStructuredProviderMarkersAndRedactsUuidPath()
    {
        const string unknownUuid = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, unknownUuid + ".json"), """{"source":"not\u0069on"}""");
        File.WriteAllText(Path.Combine(tempDir, "metadata.yaml"), "sourceKey: notion\n");
        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion("db") };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [CreateVariant(tempDir)]);

        Assert.Equal("failed", data.PublicOutputPrivacy);
        Assert.Contains(data.Errors, error => error.Contains("[redacted-notion-id].json", StringComparison.Ordinal));
        Assert.Contains(data.Errors, error => error.Contains("metadata.yaml", StringComparison.Ordinal));
        Assert.DoesNotContain(data.Errors, error => error.Contains(unknownUuid, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CreateSecurityReportData_DetectsRelatedEntityAndRelationIdentifiers()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        const string entityId = "aaaaaaaa-1111-4222-8333-bbbbbbbbbbbb";
        const string relationId = "cccccccc-4444-4555-8666-dddddddddddd";
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "entity.txt"), entityId);
        File.WriteAllText(Path.Combine(tempDir, "relation.txt"), relationId);
        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion("db") };
        var variant = CreateVariant(tempDir) with
        {
            ContentGraph = CreateNotionGraph(notionId, entityId, relationId)
        };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

        Assert.Equal("failed", data.PublicOutputPrivacy);
        Assert.Contains(data.Errors, error => error.Contains("entity.txt", StringComparison.Ordinal));
        Assert.Contains(data.Errors, error => error.Contains("relation.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteIfEnabled_WhenDisabled_PreservesIntegrityReportSet()
    {
        var tempDir = CreateTempDir();
        var config = CreateConfig(enabled: false);
        var variant = CreateVariant(tempDir);
        var result = CreateResult(config, tempDir, variant);

        await BuildReporter.WriteIfEnabledAsync(config, tempDir, tempDir, result, new[] { variant }, new ConsoleLogger(LogLevel.Error));

        Assert.Equal(
            new[]
            {
                "artifact-manifest.json",
                "build-manifest-digest.json",
                "release-bundle-checksums.json",
                "security-report.json"
            },
            Directory.EnumerateFiles(Path.Combine(tempDir, ".bukit"), "*.json")
                .Select(Path.GetFileName)
                .OrderBy(file => file, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public void EnforceSecurityGate_AutoModeInCi_ThrowsOnFailedSecurityReport()
    {
        var config = CreateConfig(enabled: true);
        var securityData = new SecurityReportData(
            RouteTraversal: "failed",
            UnsafeSlug: "passed",
            PluginOutputPath: "not_applicable",
            RemoteThemeLock: "not_applicable",
            PublicOutputPrivacy: "not_applicable",
            Warnings: Array.Empty<string>(),
            Errors: new[] { "route traversal detected" });

        var ex = Assert.Throws<InvalidOperationException>(() => BuildReporter.EnforceSecurityGate(config, securityData, isCi: true, logger: new ConsoleLogger(LogLevel.Warn)));
        Assert.Contains("BKT-BUILD-SECURITY-0001", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnforceSecurityGate_StrictModeOutsideCi_ThrowsOnFailedSecurityReport()
    {
        var config = CreateConfig(enabled: true) with
        {
            Build = CreateConfig(enabled: true).Build with
            {
                Report = new BuildReportConfig { Enabled = true, SecurityFailMode = "strict" }
            }
        };
        var securityData = new SecurityReportData(
            RouteTraversal: "failed",
            UnsafeSlug: "passed",
            PluginOutputPath: "not_applicable",
            RemoteThemeLock: "not_applicable",
            PublicOutputPrivacy: "not_applicable",
            Warnings: Array.Empty<string>(),
            Errors: new[] { "route traversal detected" });

        Assert.Throws<InvalidOperationException>(() => BuildReporter.EnforceSecurityGate(config, securityData, isCi: false, logger: new ConsoleLogger(LogLevel.Warn)));
    }

    [Fact]
    public void EnforceSecurityGate_WarnMode_DoesNotThrow()
    {
        var config = CreateConfig(enabled: true) with
        {
            Build = CreateConfig(enabled: true).Build with
            {
                Report = new BuildReportConfig { Enabled = true, SecurityFailMode = "warn" }
            }
        };
        var securityData = new SecurityReportData(
            RouteTraversal: "failed",
            UnsafeSlug: "passed",
            PluginOutputPath: "not_applicable",
            RemoteThemeLock: "not_applicable",
            PublicOutputPrivacy: "not_applicable",
            Warnings: Array.Empty<string>(),
            Errors: new[] { "route traversal detected" });

        var ex = Record.Exception(() => BuildReporter.EnforceSecurityGate(config, securityData, isCi: true, logger: new ConsoleLogger(LogLevel.Warn)));
        Assert.Null(ex);
    }

    [Fact]
    public void CreateSecurityReportData_DetectsEscapedIdentifiersInAllJsonPositions()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var compact = notionId.Replace("-", string.Empty, StringComparison.Ordinal);
        var escaped = string.Concat(notionId.Select(ch => $"\\u{(int)ch:x4}"));
        var escapedCompact = string.Concat(compact.Select(ch => $"\\u{(int)ch:x4}"));
        var cases = new (string FileName, string Json)[]
        {
            ("partial.json", """{"reference":"39bf\u006139a-5013-81ae-9516-fbd448f3bd47"}"""),
            ("full.json", "{\"reference\":\"" + escaped + "\"}"),
            ("compact.json", "{\"reference\":\"" + escapedCompact + "\"}"),
            ("nested.json", "{\"a\":[{\"b\":\"" + escaped + "\"}]}"),
            ("property.json", "{\"" + escaped + "\":\"x\"}"),
            ("top-level.json", "\"" + escaped + "\""),
            ("projection.jsonld", "{\"reference\":\"" + escaped + "\"}")
        };

        foreach (var (fileName, json) in cases)
        {
            var tempDir = CreateTempDir();
            File.WriteAllText(Path.Combine(tempDir, fileName), json);
            var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
            var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

            var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

            Assert.Equal("failed", data.PublicOutputPrivacy);
            Assert.Contains(data.Errors, error => error.Contains(fileName, StringComparison.Ordinal));
            Assert.DoesNotContain(data.Errors, error => error.Contains(notionId, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void CreateSecurityReportData_TreatsInvalidAndOverDeepJsonAsIncomplete()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var escaped = string.Concat(notionId.Select(ch => $"\\u{(int)ch:x4}"));
        var depth64 = new string('[', 64) + "\"" + escaped + "\"" + new string(']', 64);
        var depth65 = new string('[', 65) + "\"" + escaped + "\"" + new string(']', 65);
        var cases = new (string FileName, string Json, bool ExpectLeak)[]
        {
            ("malformed-with-id.json", "{\"x\":\"" + notionId, true),
            ("malformed.json", "{\"x\":", false),
            ("depth64.json", depth64, true),
            ("depth65.json", depth65, false),
            ("depth65.jsonld", depth65, false)
        };

        foreach (var (fileName, json, expectLeak) in cases)
        {
            var tempDir = CreateTempDir();
            File.WriteAllText(Path.Combine(tempDir, fileName), json);
            var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
            var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

            var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

            Assert.Equal("failed", data.PublicOutputPrivacy);
            if (expectLeak)
            {
                Assert.True(
                    data.Errors.Any(error => error.Contains(fileName, StringComparison.Ordinal) &&
                        error.Contains("contains internal Notion provenance", StringComparison.Ordinal)),
                    string.Join(" | ", data.Errors));
            }
            else
            {
                Assert.True(
                    data.Errors.Any(error => error.Contains(fileName, StringComparison.Ordinal) &&
                        error.Contains("unable to complete", StringComparison.OrdinalIgnoreCase)),
                    string.Join(" | ", data.Errors));
            }

            Assert.DoesNotContain(data.Errors, error => error.Contains(notionId, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void CreateSecurityReportData_DepthBoundaryWithoutIdentifiersPassesInsideAndFailsIncompleteOutside()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var depth64 = new string('[', 64) + "\"ordinary text\"" + new string(']', 64);
        var depth65 = new string('[', 65) + "\"ordinary text\"" + new string(']', 65);

        foreach (var json in new[] { depth64 })
        {
            var tempDir = CreateTempDir();
            File.WriteAllText(Path.Combine(tempDir, "depth64-no-id.json"), json);
            var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
            var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

            var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

            Assert.Equal("passed", data.PublicOutputPrivacy);
            Assert.Empty(data.Errors);
        }

        foreach (var fileName in new[] { "depth65-no-id.json", "depth65-no-id.jsonld", "malformed-no-id.json" })
        {
            var tempDir = CreateTempDir();
            var json = fileName.StartsWith("depth65", StringComparison.Ordinal) ? depth65 : "{\"x\":";
            File.WriteAllText(Path.Combine(tempDir, fileName), json);
            var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
            var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

            var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

            Assert.Equal("failed", data.PublicOutputPrivacy);
            Assert.True(
                data.Errors.Any(error => error.Contains(fileName, StringComparison.Ordinal) &&
                    error.Contains("unable to complete", StringComparison.OrdinalIgnoreCase)),
                string.Join(" | ", data.Errors));
            Assert.DoesNotContain(data.Errors, error =>
                error.Contains("contains internal Notion provenance", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void CreateSecurityReportData_TreatsUnpairedSurrogatesAsIncompleteAndAllowsValidPairs()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var invalid = new (string FileName, string Json)[]
        {
            ("unpaired-value.json", """{"x":"\uD800"}"""),
            ("unpaired-name.json", """{"\uD800":"x"}"""),
            ("unpaired-array.json", """["\uDC00"]"""),
            ("unpaired-top.json", "\"\\uD800\"")
        };
        foreach (var (fileName, json) in invalid)
        {
            var tempDir = CreateTempDir();
            File.WriteAllText(Path.Combine(tempDir, fileName), json);
            var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
            var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

            var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

            Assert.Equal("failed", data.PublicOutputPrivacy);
            Assert.Contains(data.Errors, error => error.Contains(fileName, StringComparison.Ordinal) &&
                error.Contains("unable to complete", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(data.Errors, error => error.Contains("\\uD800", StringComparison.OrdinalIgnoreCase));
        }

        var validDir = CreateTempDir();
        File.WriteAllText(Path.Combine(validDir, "valid-pair.json"), """{"x":"\uD83D\uDE00"}""");
        var validConfig = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
        var validVariant = CreateVariant(validDir) with { ContentGraph = CreateNotionGraph(notionId) };
        var valid = BuildReporter.CreateSecurityReportData(validConfig, validDir, validDir, [validVariant]);
        Assert.Equal("passed", valid.PublicOutputPrivacy);
    }

    [Fact]
    public void CreateSecurityReportData_DoesNotMisreportUnknownUuidsTextOrLiteralBackslashes()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        const string businessId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        var tempDir = CreateTempDir();
        File.WriteAllText(Path.Combine(tempDir, "business.json"), $$"""{"businessId":"{{businessId}}"}""");
        File.WriteAllText(Path.Combine(tempDir, "plain.txt"), "ordinary published text");
        File.WriteAllText(Path.Combine(tempDir, "windows-path.json"), """{"path":"C:\\Users\\publisher\\site"}""");
        var config = CreateConfig(enabled: true) with { Content = TestContent.Notion(notionId) };
        var variant = CreateVariant(tempDir) with { ContentGraph = CreateNotionGraph(notionId) };

        var data = BuildReporter.CreateSecurityReportData(config, tempDir, tempDir, [variant]);

        Assert.Equal("passed", data.PublicOutputPrivacy);
        Assert.Empty(data.Errors);
    }

    private static string CreateTempDir()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "bukit-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        return tempDir;
    }

    private static void AssertArtifactContract(JsonElement root, string expectedSchema)
    {
        Assert.Equal(expectedSchema, root.GetProperty("schema").GetString());
        Assert.Equal("1.0", root.GetProperty("schemaVersion").GetString());
    }

    private static AppConfig CreateConfig(bool enabled)
    {
        return new AppConfig
        {
            Site = new SiteConfig
            {
                Name = "bukit",
                Title = "Bukit",
                BaseUrl = "/",
                Languages = ["zh-CN"]
            },
            Content = TestContent.Markdown(),
            Build = new BuildConfig
            {
                Output = "dist",
                Report = new BuildReportConfig
                {
                    Enabled = enabled
                }
            }
        };
    }

    private static BuildResult CreateResult(AppConfig config, string tempDir, BuildVariantResult variant)
    {
        return BuildResultFactory.Create(
            config,
            tempDir,
            tempDir,
            new ConfigOverrides(),
            DateTimeOffset.UtcNow.AddSeconds(-1),
            DateTimeOffset.UtcNow,
            1000,
            new[] { variant });
    }

    private static void AssertExactProperties(JsonElement element, params string[] expectedNames)
    {
        var actual = element.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var expected = expectedNames.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }

    private static BuildVariantResult CreateVariant(string tempDir)
    {
        var alpha = ContentDocument.Create(
            "alpha",
            "Alpha",
            "alpha",
            DateTimeOffset.UtcNow,
            "<p>Alpha</p>",
            ContentFieldReader.ToFieldMap(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "post",
                ["collection"] = "post"
            }));
        var zeta = ContentDocument.Create(
            "zeta",
            "Zeta",
            "zeta",
            DateTimeOffset.UtcNow,
            "<p>Zeta</p>",
            ContentFieldReader.ToFieldMap(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "post",
                ["collection"] = "post"
            }));

        var routed = new[]
        {
            (zeta, new RouteInfo("/blog/zeta/", "blog/zeta/index.html", "pages/post.html")),
            (alpha, new RouteInfo("/blog/alpha/", "blog/alpha/index.html", "pages/post.html"))
        };
        var archive = ContentDocument.Create(
            "archive-2024",
            "Archive 2024",
            "archive-2024",
            DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture),
            null,
            ContentFieldReader.ToFieldMap(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "derived",
                ["collection"] = "derived"
            }));

        return new BuildVariantResult(
            Language: "zh-CN",
            OutputDir: tempDir,
            BaseUrl: "/",
            SearchSnippetsEnabled: false,
            BodyStore: EmptyContentBodyStore.Instance,
            RoutedDocuments: routed.ToRoutedDocuments(),
            DerivedRoutes: new[]
            {
                (new RouteInfo("/archive/2024/", "archive/2024/index.html", "pages/archive.html"), DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture))
            },
            SeoIndex: new Dictionary<string, SeoIndexEntry>(StringComparer.OrdinalIgnoreCase),
            SeoModels: new Dictionary<string, Bukit.Rendering.SeoModel>(StringComparer.OrdinalIgnoreCase),
            PluginExecutions: new List<PluginExecutionInfo>(),
            RenderedCount: 1,
            SkippedCount: 0,
            RenderReasons: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["full_render"] = 1
            },
            StageMetrics: new BuildStageMetrics(
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)),
            DerivedDocuments: new[]
            {
                new RoutedContentDocument(
                    archive,
                    new RouteInfo("/archive/2024/", "archive/2024/index.html", "pages/archive.html"),
                    DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture))
            });
    }

    private static CanonicalContentGraph CreateNotionGraph(string notionId, string? entityId = null, string? relationId = null)
    {
        var record = new ContentRecord(
            new ContentIdentity($"posts:{notionId}", "safe-route", notionId, "post", "published"),
            new ContentPresentation("Safe title", null, null, "en", []),
            new ContentClassification("post", "posts", [], []),
            new ContentOwnership(null, null, null, null),
            new ContentLifecycle(DateTimeOffset.Parse("2026-07-13T00:00:00Z", CultureInfo.InvariantCulture), null, null, null),
            new ProvenanceRecord("notion", null, [], [], null),
            new TrustMetadata(null, "published", []),
            entityId is null ? [] : [new EntityRecord("page", entityId)],
            relationId is null ? [] : [new ContentRelation("related", relationId)],
            []);

        return new CanonicalContentGraph([record], [], [], []);
    }
}
