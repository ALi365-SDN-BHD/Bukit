using System.Text.Json;
using Bukit.Config;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Engine.Plugins.BuiltIn;
using Bukit.Shared;
using Xunit;

namespace Bukit.Engine.Tests;

public sealed class I18nRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bukit-i18n-regression-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Published = DateTimeOffset.Parse("2026-06-05T00:00:00Z");

    public I18nRegressionTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("searchExclude")]
    [InlineData("excludeFromSearch")]
    [InlineData("publish-policy")]
    public void SearchExclusion_IsIdenticalInSplitAndMergedOutputs(string field)
    {
        var hidden = Document("hidden", "en") with
        {
            Publish = new ContentPublishPolicy(ExcludeFromSearch: field == "publish-policy"),
            CustomFields = ContentFieldReader.ToFieldMap(new Dictionary<string, object>
            {
                [field] = true
            })
        };
        var visible = Document("visible", "en");
        var variant = Variant("en", hidden, visible);
        SearchIndexBuilder.GenerateSingleSearchIndex(_root, "/en", false, false, 100,
            variant.RoutedDocuments, [], variant.SeoIndex, variant.BodyStore);
        Assert.Equal(new[] { "visible" }, SearchIds());
        SearchIndexBuilder.GenerateMergedSearchIndex(_root, [variant], false, 100);
        Assert.Equal(new[] { "visible" }, SearchIds());
    }

    [Theory]
    [InlineData("split")]
    [InlineData("merged")]
    [InlineData("index")]
    public void RootRobots_ReferencesTheSitemapsForTheSelectedMode(string mode)
    {
        var config = Config() with { Site = Config().Site with { SitemapMode = mode } };
        var variants = new[] { Variant("en", Document("a", "en")), Variant("zh", Document("a", "zh")) };
        foreach (var variant in variants)
        {
            Directory.CreateDirectory(variant.OutputDir);
            File.WriteAllText(Path.Combine(variant.OutputDir, "sitemap.xml"), "<urlset />");
        }
        I18nOutputMerger.GenerateRootOutputs(config, _root, "/docs", variants,
            new ConsoleLogger(LogLevel.Error), new DefaultSearchIndexBuilder());
        var sitemapLines = File.ReadAllLines(Path.Combine(_root, "robots.txt"))
            .Where(line => line.StartsWith("Sitemap:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(mode == "split"
            ? new[] { "Sitemap: https://example.com/docs/en/sitemap.xml", "Sitemap: https://example.com/docs/zh/sitemap.xml" }
            : new[] { "Sitemap: https://example.com/docs/sitemap.xml" }, sitemapLines);
        Assert.Equal(mode != "split", File.Exists(Path.Combine(_root, "sitemap.xml")));
    }

    [Fact]
    public async Task PagesIndex_SameIdTranslationsKeepTheirOwnMetadata()
    {
        var english = Document("shared", "en");
        var chinese = Document("shared", "zh");
        var variant = Variant("zh", chinese);
        var context = new BuildContext
        {
            RootDir = _root, OutputDir = _root, BaseUrl = variant.BaseUrl, LayoutsDir = _root,
            RoutedDocuments = variant.RoutedDocuments, StaticHtmlRoutes = [],
            ContentGraph = new CanonicalContentGraph([english.Record, chinese.Record], []),
            BodyStore = variant.BodyStore, Logger = new ConsoleLogger(LogLevel.Error)
        };
        await new PagesIndexPlugin(Config()).DerivePagesAsync(context);
        var index = Assert.IsType<Dictionary<string, object>>(context.Get(BuildDataKeys.PagesById));
        var page = Assert.IsType<Dictionary<string, object>>(index["shared"]);
        Assert.Equal(chinese.Title, page["title"]);
        Assert.Equal(chinese.Record.Presentation.Summary, page["summary"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullLlms_SameIdTranslationsKeepTheirOwnMetadata(bool asynchronous)
    {
        var english = Document("shared", "en");
        var chinese = Document("shared", "zh");
        var state = I18nMergedVariantState.Create([Variant("en", english), Variant("zh", chinese)], PrefixedLayout("en", "zh"));
        if (asynchronous)
            await LlmsTxtPlugin.WriteLlmsFullTxtAsync(Config(), _root, "/docs", state.RoutedDocuments,
                [], state.ContentGraph, state.SeoIndex, state.BodyStore);
        else
            LlmsTxtPlugin.WriteLlmsFullTxt(Config(), _root, "/docs", state.RoutedDocuments,
                [], state.ContentGraph, state.SeoIndex, state.BodyStore);
        var text = File.ReadAllText(Path.Combine(_root, "llms-full.txt"));
        Assert.Contains("# en title", text, StringComparison.Ordinal);
        Assert.Contains("# zh title", text, StringComparison.Ordinal);
        Assert.Contains("zh summary", text, StringComparison.Ordinal);
    }

    [Fact]
    public void MergedLlms_KeepsRootLanguageEntries()
    {
        var chinese = Document("zh-page", "zh");
        var english = Document("en-page", "en");
        var config = Config();
        var state = I18nMergedVariantState.Create([Variant("zh", chinese), Variant("en", english)], RootLayout("zh", "en"));

        Assert.Contains("zh-page/index.html", state.SeoIndex.Keys);
        Assert.Contains("en/en-page/index.html", state.SeoIndex.Keys);
        LlmsTxtPlugin.WriteLlmsTxt(config, _root, "/", state.RoutedDocuments, [], state.SeoIndex, state.SeoModels,
            config.Site.Seo.Geo);
        LlmsTxtPlugin.WriteLlmsFullTxt(config, _root, "/", state.RoutedDocuments, [], state.ContentGraph,
            state.SeoIndex, state.BodyStore);

        foreach (var file in new[] { "llms.txt", "llms-full.txt" })
        {
            var text = File.ReadAllText(Path.Combine(_root, file));
            Assert.Contains("/docs/zh/zh-page/", text, StringComparison.Ordinal);
            Assert.Contains("/docs/en/en-page/", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("search", "search.json", "[{\"url\":\"/docs/en/a/b/\",\"content\":\"/docs/en/a/\"}]")]
    [InlineData("sitemap", "sitemap.xml", "<urlset><url><loc>https://example.com/docs/en/a/b/</loc></url></urlset>")]
    [InlineData("feed", "rss.xml", "<rss><channel><item><link>https://example.com/docs/en/a/b/</link><description>/docs/en/a/</description></item></channel></rss>")]
    [InlineData("atom", "atom.xml", "<feed xmlns='http://www.w3.org/2005/Atom'><entry><link href='https://example.com/docs/en/a/b/'/><summary>/docs/en/a/</summary></entry></feed>")]
    [InlineData("jsonfeed", "feed.json", "{\"items\":[{\"url\":\"https://example.com/docs/en/a/b/\",\"content_text\":\"/docs/en/a/\"}]}")]
    [InlineData("agent-manifest", "agent-manifest.json", "{\"documents\":[{\"route\":\"/docs/en/a/b/\",\"entities\":[\"/docs/en/a/\"]}]}")]
    [InlineData("search", "search.json", "{\"documents\":[{\"url\":\"/docs/en/a/b/\"}]}")]
    [InlineData("agent-manifest", "agent-manifest.json", "[{\"route\":\"/docs/en/a/b/\"}]")]
    public void RootInventory_RequiresExactEntryUrl(string kind, string path, string contents)
    {
        File.WriteAllText(Path.Combine(_root, path), contents);
        var variant = Variant("en", Document("a", "en"), Document("a/b", "en"));
        var outputs = I18nRootProjectionInventory.BuildOutputs(_root, new PublishRepresentation(kind, path, true), [variant]);
        Assert.False(Assert.Single(outputs, output => output.Url == "/docs/en/a/").Exists);
        Assert.True(Assert.Single(outputs, output => output.Url == "/docs/en/a/b/").Exists);
    }

    [Fact]
    public void VariantPublishAudit_PreservesLocalAggregateUrlsForPagesWithoutProjectionRows()
    {
        var original = Config();
        var config = original with { Site = original.Site with { BaseUrl = "/en", Language = "en" } };
        var variant = Variant("en", Document("unlisted", "en"));
        var kinds = new[] { new PublishRepresentation("search", "search.json", true), new PublishRepresentation("llms", "llms.txt", true) };
        var projections = kinds.Select(rep => new PublishProjectionResult(rep, [
            new(rep.Kind, "/one/", rep.Path, true, true),
            new(rep.Kind, "/two/", rep.Path, true, true)
        ])).ToArray();
        // The variant inventory describes the shared files, but has no per-route row for this list page.
        File.WriteAllText(Path.Combine(_root, "llms.txt"), "- [List](/en/unlisted/)");
        SeoAuditReportWriter.Write(config, _root, variant.SeoIndex, variant.SeoModels, variant.ContentGraph,
            new AuditLogger(), projectionResults: projections);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "publish-audit-report.json")));
        var row = Assert.Single(json.RootElement.GetProperty("documents").EnumerateArray());
        var reps = row.GetProperty("representations").EnumerateArray().ToDictionary(x => x.GetProperty("kind").GetString()!);
        foreach (var rep in kinds)
        {
            Assert.Equal("/en/" + rep.Path, reps[rep.Kind].GetProperty("url").GetString());
            Assert.Equal(rep.Path, reps[rep.Kind].GetProperty("path").GetString());
        }
    }

    [Theory]
    [InlineData("en/search.json")]
    [InlineData("search.json")]
    public void MergedPublishAudit_UsesVariantLanguageAndPublishedAggregateLocations(string englishSearchPath)
    {
        var config = Config() with { Site = Config().Site with { BaseUrl = "/docs" } };
        var zh = Variant("zh", Document("home", "zh")) with { BaseUrl = "/docs", ContentGraph = CanonicalContentGraph.Empty };
        var en = Variant("en", Document("home", "en"), Document("absent", "en")) with { ContentGraph = CanonicalContentGraph.Empty };
        var variants = new[] { zh, en };
        var prefixes = new Dictionary<string, string> { ["zh"] = "", ["en"] = "en" };
        File.WriteAllText(Path.Combine(_root, "agent-manifest.json"), """
            {"documents":[{"route":"/docs/en/absent/","representations":[{"kind":"html","url":"/docs/home/"}]}],
             "lists":[{"route":"/home/","representations":[{"kind":"html","url":"/docs/en/home/"}]}]}
            """);
        Directory.CreateDirectory(Path.Combine(_root, "en"));
        const string rootSearch = """[{"url":"/docs/home/"},{"url":"/docs/en/home/"}]""";
        File.WriteAllText(Path.Combine(_root, "search.json"), rootSearch);
        File.WriteAllText(Path.Combine(_root, "en", "search.json"), """[{"url":"/docs/en/home/"}]""");
        var manifest = new PublishRepresentation("agent-manifest", "agent-manifest.json", true);
        var search = new PublishRepresentation("search", "search.json", true);
        var manifestRows = I18nRootProjectionInventory.BuildOutputs(_root, manifest, variants);
        var searchRows = I18nRootProjectionInventory.BuildOutputs(_root, search, variants,
            languagePath: language => language == "en" ? englishSearchPath : "search.json");
        SeoAuditReportWriter.WriteMerged(config, _root, variants.Select(x => x.ToPublishedVariant()).ToArray(),
            new AuditLogger(), prefixes, [new(manifest, manifestRows), new(search, searchRows)]);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "publish-audit-report.json")));
        var rows = json.RootElement.GetProperty("documents").EnumerateArray().ToDictionary(x => x.GetProperty("routeUrl").GetString()!);
        Assert.False(rows["/docs/en/absent/"].GetProperty("manifestIncluded").GetBoolean());
        foreach (var (route, language, path) in new[] { ("/docs/home/", "zh", "search.json"), ("/docs/en/home/", "en", englishSearchPath) })
        {
            var row = rows[route];
            Assert.Equal(language, row.GetProperty("language").GetString());
            Assert.True(row.GetProperty("manifestIncluded").GetBoolean());
            var reps = row.GetProperty("representations").EnumerateArray().ToDictionary(x => x.GetProperty("kind").GetString()!);
            Assert.True(reps["agent-manifest"].GetProperty("generated").GetBoolean());
            Assert.Equal(path, reps["search"].GetProperty("path").GetString());
            Assert.Equal("/docs/" + path, reps["search"].GetProperty("url").GetString());
        }
    }

    [Theory]
    [InlineData("search", "search.json", "split", "search.json", "en/search.json")]
    [InlineData("search", "search.json", "index", "search.json", "en/search.json")]
    [InlineData("sitemap", "sitemap.xml", "split", "sitemap.xml", "en/sitemap.xml")]
    [InlineData("sitemap", "sitemap.xml", "index", "zh/sitemap.xml", "en/sitemap.xml")]
    [InlineData("feed", "rss.xml", "split", "rss.xml", "en/rss.xml")]
    [InlineData("atom", "feed/atom.xml", "split", "feed/atom.xml", "en/feed/atom.xml")]
    public void RootInventory_PerLanguageArtifactsAreReadPerLanguage(
        string kind, string representationPath, string mode, string zhPath, string enPath)
    {
        WriteArtifact(kind, zhPath, "https://example.com/docs/zh/zh-page/");
        WriteArtifact(kind, enPath, "https://example.com/docs/en/en-page/");
        var baseConfig = Config();
        var site = baseConfig.Site with { Languages = ["zh", "en"], DefaultLanguage = "zh", DefaultLanguageInSubdir = false };
        site = kind switch
        {
            "search" => site with { Search = site.Search with { Mode = mode } },
            "sitemap" => site with { SitemapMode = mode },
            _ => site with { Feed = site.Feed with { Mode = mode } }
        };
        var context = new PublishProjectionContext(
            Config: baseConfig with { Site = site },
            OutputDir: _root,
            ContentGraph: CanonicalContentGraph.Empty,
            SeoIndex: new Dictionary<string, SeoIndexEntry>(),
            SeoModels: new Dictionary<string, Bukit.Rendering.SeoModel>(),
            RoutedDocuments: [],
            BaseUrl: "/",
            VariantResults: [Variant("zh", Document("zh-page", "zh")), Variant("en", Document("en-page", "en"))]);

        var outputs = I18nRootProjectionCoordinator.Project(context, new PublishRepresentation(kind, representationPath, true)).Outputs;

        var zh = Assert.Single(outputs, output => output.Url == "/docs/zh/zh-page/");
        var en = Assert.Single(outputs, output => output.Url == "/docs/en/en-page/");
        Assert.True(zh.Exists);
        Assert.True(en.Exists);
        // Index modes report the root index that leads to each language's file; split modes report that file.
        var rootPath = kind == "search" && mode == "index" ? "search.index.json" : representationPath;
        Assert.Equal(mode == "index" ? rootPath : zhPath, zh.Path);
        Assert.Equal(mode == "index" ? rootPath : enPath, en.Path);
    }

    private void WriteArtifact(string kind, string relativePath, string url)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, kind switch
        {
            "search" => $"[{{\"url\":\"{url}\"}}]",
            "sitemap" => $"<urlset><url><loc>{url}</loc></url></urlset>",
            "feed" => $"<rss><channel><item><link>{url}</link></item></channel></rss>",
            _ => $"<feed xmlns='http://www.w3.org/2005/Atom'><entry><link href='{url}'/></entry></feed>"
        });
    }

    [Fact]
    public void RootInventory_DecodesJsonEscapesAndKeepsPathCaseSensitive()
    {
        File.WriteAllText(Path.Combine(_root, "search.json"), "[{\"url\":\"/docs/en/\\u4e2d/\"},{\"url\":\"/docs/en/A/\"}]");
        var outputs = I18nRootProjectionInventory.BuildOutputs(_root, new PublishRepresentation("search", "search.json", true),
            [Variant("en", Document("中", "en"), Document("a", "en"))]);
        Assert.True(Assert.Single(outputs, output => output.Url == "/docs/en/中/").Exists);
        Assert.False(Assert.Single(outputs, output => output.Url == "/docs/en/a/").Exists);
    }

    [Theory]
    [InlineData("llms")]
    [InlineData("llms-full")]
    public void LlmsInventory_DoesNotTreatBodyOrSummaryLinksAsPublishedEntries(string kind)
    {
        var excluded = Document("a", "en") with
        {
            CustomFields = ContentFieldReader.ToFieldMap(new Dictionary<string, object>
            {
                ["geo"] = new Dictionary<string, object>
                {
                    ["llms"] = new Dictionary<string, object> { ["visibility"] = "exclude" }
                }
            })
        };
        const string missingUrl = "https://example.com/docs/en/a/";
        var visible = Document("a/b", "en");
        visible = visible with
        {
            Record = visible.Record with { Presentation = visible.Record.Presentation with { Summary = "See\n- [Mention](" + missingUrl + ")" } },
            Body = new ContentBodyRef("<p>URL: " + missingUrl + "</p>")
        };
        var config = Config() with { Site = Config().Site with { Seo = new SeoConfig { Geo = new SeoGeoConfig { Enabled = true, LlmsTxt = true, LlmsFullTxt = true } } } };
        var projection = I18nOutputMerger.GenerateRootOutputs(config, _root, "/docs",
            [Variant("en", excluded, visible)], new ConsoleLogger(LogLevel.Error), new DefaultSearchIndexBuilder())
            .Single(result => result.Representation.Kind == kind);
        Assert.Contains(missingUrl, File.ReadAllText(Path.Combine(_root, kind + ".txt")), StringComparison.Ordinal);
        Assert.False(Assert.Single(projection.Outputs, output => output.Url == "/docs/en/a/").Exists);
        Assert.True(Assert.Single(projection.Outputs, output => output.Url == "/docs/en/a/b/").Exists);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void FeedDispatch_ReadsEachPostOncePerEnabledFormat(bool allFormats, int expectedReads)
    {
        var store = new CountingBodyStore();
        var variant = Variant("en", Document("a", "en") with { Body = new ContentBodyRef(null, "a") }) with { BodyStore = store };
        var config = Config() with
        {
            Site = Config().Site with { Feed = new FeedConfig { Mode = "merged", Formats = allFormats ? ["rss", "atom", "json"] : ["rss"] } }
        };
        var context = new I18nRootProjectionWriterContext(config, _root, "/docs", [variant], new ConsoleLogger(LogLevel.Error));
        foreach (var entry in I18nRootProjectionWriterRegistry.CreateDefault().BuildPlan(PublishRepresentationRegistry.AggregateRepresentations()))
            if (entry.Writer is I18nRootFeedWriter)
            {
                entry.Writer.Write(context, entry.Representation);
                if (entry.Representation.Kind == "feed")
                {
                    Assert.False(File.Exists(Path.Combine(_root, "feed", "atom.xml")));
                    Assert.False(File.Exists(Path.Combine(_root, "feed", "feed.json")));
                }
            }
        Assert.Equal(expectedReads, store.Reads);
        Assert.True(File.Exists(Path.Combine(_root, "rss.xml")));
        Assert.Equal(allFormats, File.Exists(Path.Combine(_root, "feed", "atom.xml")));
        Assert.Equal(allFormats, File.Exists(Path.Combine(_root, "feed", "feed.json")));
    }

    private string[] SearchIds()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "search.json")));
        return json.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
    }

    [Theory]
    [InlineData("searchExclude", false)]
    [InlineData("excludeFromSearch", false)]
    [InlineData("publish-policy", false)]
    [InlineData("searchExclude", true)]
    [InlineData("excludeFromSearch", true)]
    [InlineData("publish-policy", true)]
    public void FinalReport_ExclusionsSuppressOnlyIntentionalMissingOutputs(string field, bool merged)
    {
        var excluded = Document("shared", "en") with
        {
            Publish = new ContentPublishPolicy(ExcludeFromSearch: field == "publish-policy"),
            CustomFields = ContentFieldReader.ToFieldMap(new Dictionary<string, object>
            {
                [field] = true,
                ["geo"] = new Dictionary<string, object>
                {
                    ["llms"] = new Dictionary<string, object> { ["visibility"] = "exclude" }
                }
            })
        };
        // Same ID, different language and policy: audit must resolve by output path.
        var variants = new[] { Variant("en", excluded), Variant("zh", Document("shared", "zh")) };
        var config = Config() with
        {
            Site = Config().Site with
            {
                BaseUrl = "/docs",
                Seo = new SeoConfig { Geo = new SeoGeoConfig { Enabled = true, LlmsTxt = true, LlmsFullTxt = true } }
            }
        };
        var logger = new ConsoleLogger(LogLevel.Error);
        foreach (var variant in variants)
        {
            Directory.CreateDirectory(variant.OutputDir);
            if (!merged)
            {
                new BuildReportPipeline().Execute(new BuildReportPipelineContext(
                    Config: config with { Site = config.Site with { Language = variant.Language, BaseUrl = variant.BaseUrl } },
                    Language: variant.Language, OutputDir: variant.OutputDir, BaseUrl: variant.BaseUrl,
                    SearchSnippetsEnabled: false, BodyStore: variant.BodyStore,
                    DerivedRoutes: [], SeoIndex: variant.SeoIndex, SeoModels: variant.SeoModels,
                    PluginExecutions: [], RenderedCount: 0, SkippedCount: 0,
                    RenderReasons: new Dictionary<string, int>(), StageMetrics: BuildStageMetrics.Empty,
                    Logger: logger, DefaultLanguage: "en", RoutedDocuments: variant.RoutedDocuments,
                    ContentGraph: variant.ContentGraph));
                AssertExclusionReport(variant.OutputDir, "/shared/", variant.Language == "en");
            }
        }
        if (merged)
        {
            SeoAuditReportWriter.WriteMerged(config, _root, variants.Select(variant => variant.ToPublishedVariant()).ToArray(), logger, LanguagePrefixes);
            AssertExclusionReport(_root, "/docs/en/shared/", excluded: true);
            AssertExclusionReport(_root, "/docs/zh/shared/", excluded: false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergedAudit_ResolvesSharedIdRecordsByEachRouteLanguage(bool rootDefaultLanguage)
    {
        // Translations share an ID. site.language is unused in a multilingual build and here
        // names the other language, so a fallback to it would pick the wrong translation.
        var en = Variant("en", Document("shared", "en"));
        var zh = Variant("zh", Document("shared", "zh"));
        if (rootDefaultLanguage)
        {
            en = en with { OutputDir = _root, BaseUrl = "/docs" };
        }

        var prefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = rootDefaultLanguage ? string.Empty : "en",
            ["zh"] = "zh"
        };
        var config = Config() with { Site = Config().Site with { BaseUrl = "/docs", Language = "zh" } };
        foreach (var variant in new[] { en, zh })
            Directory.CreateDirectory(variant.OutputDir);

        SeoAuditReportWriter.WriteMerged(config, _root, new[] { en, zh }.Select(variant => variant.ToPublishedVariant()).ToArray(),
            new ConsoleLogger(LogLevel.Error), prefixes);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "publish-audit-report.json")));
        var languages = json.RootElement.GetProperty("documents").EnumerateArray()
            .ToDictionary(item => item.GetProperty("routeUrl").GetString()!, item => item.GetProperty("language").GetString());
        Assert.Equal("en", languages[rootDefaultLanguage ? "/docs/shared/" : "/docs/en/shared/"]);
        Assert.Equal("zh", languages["/docs/zh/shared/"]);
    }

    [Fact]
    public void MergedAuditIssues_KeepDistinctMessagesAndScopeEveryVariantRoute()
    {
        var merged = new[]
        {
            new SeoAuditIssue("error", "seo.output_file_missing", "/en/a/", "Output file is missing for route /en/a/."),
            new SeoAuditIssue("warning", "seo.schema_field_missing", "/en/a/", "Schema is missing headline.")
        };
        var en = new VariantAuditIssues("en", "/en", [
            new SeoAuditIssue("error", "seo.output_file_missing", "/a/", "Output file is missing for route /a/."),
            new SeoAuditIssue("warning", "seo.schema_field_missing", "/a/", "Schema is missing image."),
            new SeoAuditIssue("error", "seo.sitemap_xml_invalid", "sitemap.xml", "sitemap.xml is not valid XML.")
        ]);
        var zh = en with { Language = "zh-CN", BaseUrl = "/zh-CN" };

        var issues = SeoAuditReportWriter.WithVariantIssues(merged, [en, zh], language => language, "split");

        Assert.Single(issues, issue => issue.Code == "seo.output_file_missing" && issue.Route == "/en/a/");
        Assert.Contains(issues, issue => issue.Route == "/en/a/" && issue.Message == "Schema is missing image.");
        Assert.Contains(issues, issue => issue.Route == "/zh-CN/a/" && issue.Message == "Output file is missing for route /zh-CN/a/.");
        Assert.Equal(["/en/sitemap.xml", "/zh-CN/sitemap.xml"],
            issues.Where(issue => issue.Code == "seo.sitemap_xml_invalid").Select(issue => issue.Route));
        Assert.Equal(issues.Count, issues.Distinct().Count());
    }

    [Fact]
    public void MergedAuditReportAndLog_IncludeIdenticalScopedIssuesAndCounts()
    {
        // Split sitemap mode: only the per-language audits read <lang>/sitemap.xml.
        var config = Config();
        var variants = new[] { Variant("en", Document("a", "en")), Variant("zh", Document("a", "zh")) };
        var logger = new AuditLogger();
        var variantIssues = new List<VariantAuditIssues>();
        foreach (var variant in variants)
        {
            Directory.CreateDirectory(variant.OutputDir);
            File.WriteAllText(Path.Combine(variant.OutputDir, "sitemap.xml"),
                "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\"></urlset>");
            var result = new BuildReportPipeline().Execute(new BuildReportPipelineContext(
                Config: config with { Site = config.Site with { Language = variant.Language, BaseUrl = variant.BaseUrl } },
                Language: variant.Language, OutputDir: variant.OutputDir, BaseUrl: variant.BaseUrl,
                SearchSnippetsEnabled: false, BodyStore: variant.BodyStore,
                DerivedRoutes: [], SeoIndex: variant.SeoIndex, SeoModels: variant.SeoModels,
                PluginExecutions: [], RenderedCount: 0, SkippedCount: 0,
                RenderReasons: new Dictionary<string, int>(), StageMetrics: BuildStageMetrics.Empty,
                Logger: logger, DefaultLanguage: "en", RoutedDocuments: variant.RoutedDocuments,
                ContentGraph: variant.ContentGraph));
            variantIssues.Add(new VariantAuditIssues(variant.Language, variant.BaseUrl, result.AuditIssues));
        }

        Assert.Empty(logger.Lines);
        SeoAuditReportWriter.WriteMerged(config, _root, variants.Select(variant => variant.ToPublishedVariant()).ToArray(), logger,
            LanguagePrefixes, variantIssues: variantIssues);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "seo-report.json")));
        var issues = json.RootElement.GetProperty("issues").EnumerateArray().ToArray();
        var expectedLines = issues.Select(issue =>
        {
            var code = issue.GetProperty("code").GetString()!;
            var prefix = code.Split('.')[0];
            return $"{prefix}.audit severity={issue.GetProperty("severity").GetString()} code={code} route={issue.GetProperty("route").GetString() ?? "-"} message={issue.GetProperty("message").GetString()}";
        });
        Assert.Equal(expectedLines, logger.Lines);
        var summary = json.RootElement.GetProperty("summary");
        foreach (var severity in new[] { "warning", "error" })
            Assert.Equal(issues.Count(issue => issue.GetProperty("severity").GetString() == severity),
                summary.GetProperty(severity + "Count").GetInt32());
        Assert.Equal(logger.Lines.Count, logger.Lines.Distinct(StringComparer.Ordinal).Count());
        using var publish = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "publish-audit-report.json")));
        foreach (var report in new[] { json, publish })
        {
            var missing = report.RootElement.GetProperty("issues").EnumerateArray()
                .Where(issue => issue.GetProperty("code").GetString() == "publish.representation_file_missing")
                .ToArray();
            Assert.Equal(4, missing.Length);
            foreach (var language in new[] { "en", "zh" })
            {
                var messages = missing.Where(issue => issue.GetProperty("route").GetString() == $"/docs/{language}/a/")
                    .Select(issue => issue.GetProperty("message").GetString()).ToArray();
                Assert.Contains(messages, message => message!.EndsWith($"{language}/content/a/index.html.json.", StringComparison.Ordinal));
                Assert.Contains(messages, message => message!.EndsWith($"{language}/content/a/index.html.md.", StringComparison.Ordinal));
            }
        }
        foreach (var language in new[] { "en", "zh" })
            Assert.Single(logger.Lines, line =>
                line.Contains($"code=seo.sitemap_missing_url route=/docs/{language}/a/ ", StringComparison.Ordinal));
    }

    [Fact]
    public void MergedPublishAuditReport_IncludesVariantOnlyPublishIssuesAndPreservesArticleDefaultImageWarning()
    {
        var config = Config() with
        {
            Site = Config().Site with
            {
                Seo = new SeoConfig { DefaultImage = "/assets/default.jpg" }
            }
        };
        var en = Variant("en", Document("a", "en"));
        var zh = Variant("zh", Document("a", "zh"));
        foreach (var variant in new[] { en, zh })
        {
            Directory.CreateDirectory(variant.OutputDir);
        }

        var variantIssues = new[]
        {
            new VariantAuditIssues("en", en.BaseUrl,
            [
                new SeoAuditIssue("warning", "seo.article_image_uses_site_default", "/a/", "Article SEO image falls back to the configured site default image; the image is generic and requires editorial review.")
            ]),
            new VariantAuditIssues("zh", zh.BaseUrl,
            [
                new SeoAuditIssue("error", "publish.manifest_mismatch", "/a/", "Variant agent manifest mismatch.")
            ])
        };

        SeoAuditReportWriter.WriteMerged(
            config,
            _root,
            [en.ToPublishedVariant(), zh.ToPublishedVariant()],
            new AuditLogger(),
            LanguagePrefixes,
            variantIssues: variantIssues);

        using var publishJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ".bukit", "publish-audit-report.json")));
        var publishIssues = publishJson.RootElement.GetProperty("issues").EnumerateArray().ToArray();
        Assert.Contains(publishIssues, issue =>
            issue.GetProperty("code").GetString() == "publish.manifest_mismatch" &&
            issue.GetProperty("route").GetString() == "/docs/zh/a/");
        Assert.Contains(publishIssues, issue =>
            issue.GetProperty("code").GetString() == "seo.article_image_uses_site_default" &&
            issue.GetProperty("route").GetString() == "/docs/en/a/");
        Assert.Equal(
            publishIssues.Count(issue => issue.GetProperty("code").GetString()!.StartsWith("publish.", StringComparison.OrdinalIgnoreCase)),
            publishJson.RootElement.GetProperty("summary").GetProperty("publishIssueCount").GetInt32());
    }

    [Fact]
    public void WithVariantIssues_DedupesSharedRootNullRouteIssuesWhilePreservingDistinctLanguageSitemaps()
    {
        var rootRobots = new SeoAuditIssue("warning", "seo.robots_txt_sitemap_missing", null, "robots.txt does not declare a Sitemap URL.");
        var invalidXml = new SeoAuditIssue("error", "seo.sitemap_xml_invalid", null, "sitemap.xml is not valid XML: Unexpected end of file.");

        // Root layout in split mode: en owns root robots.txt and root sitemap.xml, zh-CN owns /zh-CN/sitemap.xml.
        var splitEn = new VariantAuditIssues("en", "/", [rootRobots, invalidXml]);
        var splitZh = new VariantAuditIssues("zh-CN", "/zh-CN", [invalidXml]);
        var splitMerged = SeoAuditReportWriter.WithVariantIssues([rootRobots, invalidXml], [splitEn, splitZh], RootLayout("en", "zh-CN").RelativeOutputPrefix, "split");

        Assert.Single(splitMerged, issue => issue.Code == "seo.robots_txt_sitemap_missing");
        var splitSitemaps = splitMerged.Where(issue => issue.Code == "seo.sitemap_xml_invalid").ToArray();
        Assert.Equal(2, splitSitemaps.Length);
        Assert.Contains(splitSitemaps, issue => issue.Route is null);
        Assert.Contains(splitSitemaps, issue => issue.Route == "/zh-CN/sitemap.xml");

        // Root layout in index mode: root sitemap.xml (index), en/sitemap.xml, and zh-CN/sitemap.xml are 3 distinct files.
        var indexEn = new VariantAuditIssues("en", "/", [invalidXml]);
        var indexZh = new VariantAuditIssues("zh-CN", "/zh-CN", [invalidXml]);
        var indexMerged = SeoAuditReportWriter.WithVariantIssues([invalidXml], [indexEn, indexZh], RootLayout("en", "zh-CN").RelativeOutputPrefix, "index");

        var indexSitemaps = indexMerged.Where(issue => issue.Code == "seo.sitemap_xml_invalid").ToArray();
        Assert.Equal(3, indexSitemaps.Length);
        Assert.Contains(indexSitemaps, issue => issue.Route is null);
        Assert.Contains(indexSitemaps, issue => issue.Route == "/en/sitemap.xml");
        Assert.Contains(indexSitemaps, issue => issue.Route == "/zh-CN/sitemap.xml");
    }

    [Fact]
    public void FailedRootMerge_LogsTheVariantSitemapUnderItsLanguageDirectory()
    {
        var logger = new AuditLogger();
        var issue = new SeoAuditIssue("error", "seo.sitemap_xml_invalid", null, "Invalid XML.");
        SeoAuditReportWriter.LogVariantIssues([new VariantAuditIssues("en", "/docs", [issue])],
            logger, RootLayout("en", "zh-CN").RelativeOutputPrefix, "index");
        Assert.Contains("route=/docs/en/sitemap.xml ", Assert.Single(logger.Lines), StringComparison.Ordinal);
    }

    private sealed class AuditLogger : ILogger
    {
        internal List<string> Lines { get; } = [];
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => Add(message);
        public void Error(string message) => Add(message);

        private void Add(string message)
        {
            if (message.Contains(".audit severity=", StringComparison.Ordinal))
            {
                lock (Lines)
                {
                    Lines.Add(message);
                }
            }
        }
    }

    private static void AssertExclusionReport(string outputDir, string route, bool excluded)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(outputDir, ".bukit", "publish-audit-report.json")));
        var issues = json.RootElement.GetProperty("issues").EnumerateArray()
            .Where(issue => issue.GetProperty("route").GetString() == route)
            .Select(issue => issue.GetProperty("code").GetString()).ToArray();
        foreach (var code in new[] { "publish.search_missing_route", "publish.llms_missing_route", "publish.llms_full_missing_route" })
            Assert.Equal(!excluded, issues.Contains(code));
        var document = Assert.Single(json.RootElement.GetProperty("documents").EnumerateArray(),
            item => item.GetProperty("routeUrl").GetString() == route);
        var kinds = document.GetProperty("representationKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray();
        foreach (var kind in new[] { "search", "llms", "llms-full" })
            Assert.Equal(!excluded, kinds.Contains(kind));
        Assert.False(document.GetProperty("searchIncluded").GetBoolean());
        Assert.False(document.GetProperty("llmsIncluded").GetBoolean());
        Assert.False(document.GetProperty("llmsFullIncluded").GetBoolean());
    }

    private static ContentDocument Document(string id, string language) => ContentDocument.Create(
        id, language + " title", id, Published, "<p>body</p>",
        ContentFieldReader.ToFieldMap(new Dictionary<string, object>
        {
            ["language"] = language, ["summary"] = language + " summary", ["collection"] = "post", ["type"] = "post"
        }));

    private BuildVariantResult Variant(string language, params ContentDocument[] documents)
    {
        var baseUrl = "/docs/" + language;
        var routed = documents.Select(document => new RoutedContentDocument(document,
            new RouteInfo("/" + document.Slug + "/", document.Slug + "/index.html", "post.html"))).ToArray();
        return new BuildVariantResult(language, Path.Combine(_root, language), baseUrl, false,
            NullContentBodyStore.Instance, [], routed.ToDictionary(item => item.Route.OutputPath,
                item => new SeoIndexEntry(item.Route, "https://example.com" + baseUrl + item.Route.Url,
                    null, true, Published, item.Document.Id, "post", Collection: "post")),
            new Dictionary<string, Bukit.Rendering.SeoModel>(), [], documents.Length, 0,
            new Dictionary<string, int>(), BuildStageMetrics.Empty, routed,
            new CanonicalContentGraph(documents.Select(document => document.Record).ToArray(), []));
    }

    private static I18nOutputLayout PrefixedLayout(params string[] languages) => I18nOutputLayout.Create(
        new SiteConfig { Name = "prefixed", Title = "Prefixed", Languages = languages, DefaultLanguage = languages[0] },
        languages, "/", defaultLanguageInSubdir: true);

    private static I18nOutputLayout RootLayout(params string[] languages) => I18nOutputLayout.Create(
        new SiteConfig { Name = "root", Title = "Root", Languages = languages, DefaultLanguage = languages[0] },
        languages, "/", defaultLanguageInSubdir: false);

    private static readonly IReadOnlyDictionary<string, string> LanguagePrefixes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "en", ["zh"] = "zh" };

    private static AppConfig Config() => new()
    {
        Site = new SiteConfig
        {
            Name = "test", Title = "Test", Url = "https://example.com", Languages = ["en", "zh"],
            DefaultLanguageInSubdir = true,
            Collections = new Dictionary<string, CollectionConfig>
            {
                ["post"] = new() { Permalink = "/{slug}/", Output = new() { Rss = true } }
            },
            Seo = new SeoConfig { RobotsTxt = new SeoRobotsTxtConfig { Enabled = true } }
        },
        Content = TestContent.Markdown()
    };

    private sealed class CountingBodyStore : IContentBodyStore
    {
        internal int Reads { get; private set; }
        public Task<ContentBody> GetAsync(ContentDocument document, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(new ContentBody("<p>body</p>"));
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
