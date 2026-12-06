using Bukit.Config;
using Bukit.Content;
using Bukit.Content.Markdown;
using Bukit.Content.Notion;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine;
using Bukit.Engine.Incremental;
using Bukit.Routing;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Rendering;
using Bukit.Shared;
using Bukit.Engine.Tests.Infrastructure;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;

namespace Bukit.Engine.Tests;

public sealed partial class SiteEngineIntegrationTests
{
    private sealed class TestLogger : ILogger
    {
        public ConcurrentQueue<string> Debugs { get; } = new();
        public ConcurrentQueue<string> Infos { get; } = new();
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ConcurrentQueue<string> Errors { get; } = new();

        public void Debug(string message) => Debugs.Enqueue(message);
        public void Info(string message) => Infos.Enqueue(message);
        public void Warn(string message) => Warnings.Enqueue(message);
        public void Error(string message) => Errors.Enqueue(message);
    }

    [Fact]
    public void TestLogger_ConcurrentCalls_PreserveAllMessages()
    {
        const int count = 20_000;
        var logger = new TestLogger();

        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
        {
            var message = index.ToString();
            logger.Debug(message);
            logger.Info(message);
            logger.Warn(message);
            logger.Error(message);
        });

        foreach (var messages in new[] { logger.Debugs, logger.Infos, logger.Warnings, logger.Errors })
        {
            Assert.Equal(count, messages.Count);
            Assert.Equal(count, messages.Distinct().Count());
        }
    }

    private sealed class StaticContentProviderFactory : IContentProviderFactory
    {
        private readonly RawContentLoadResult _result;

        public StaticContentProviderFactory(RawContentLoadResult result)
        {
            _result = result;
        }

        public IContentProvider Create(AppConfig config, string rootDir, bool isCi, ILogger logger) => new StaticContentProvider(_result);

        public Task<RawContentLoadResult> LocalizeContentImagesAsync(RawContentLoadResult result, MediaConfig media, string rootDir, string cacheDir, ILogger logger, CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    private sealed class StaticContentProvider : IContentProvider
    {
        private readonly RawContentLoadResult _result;

        public StaticContentProvider(RawContentLoadResult result)
        {
            _result = result;
        }

        public Task<RawContentLoadResult> LoadRawAsync(CancellationToken cancellationToken = default) => Task.FromResult(ToRawResult(_result));
    }

    private sealed class BlockingContentProviderFactory : IContentProviderFactory
    {
        internal BlockingContentProvider Provider { get; } = new();

        public IContentProvider Create(AppConfig config, string rootDir, bool isCi, ILogger logger) => Provider;

        public Task<RawContentLoadResult> LocalizeContentImagesAsync(
            RawContentLoadResult result,
            MediaConfig media,
            string rootDir,
            string cacheDir,
            ILogger logger,
            CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    private sealed class BlockingContentProvider : IContentProvider
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Started => _started.Task;

        public async Task<RawContentLoadResult> LoadRawAsync(CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable after cancellation.");
        }
    }

    private static RawContentLoadResult ToRawResult(RawContentLoadResult result) => result;

    private static IReadOnlyList<RawContentDocument> ToRawDocuments(IEnumerable<ContentDocument> items)
        => items.Select(item => new RawContentDocument(
            Id: item.Id,
            Title: item.Title,
            Slug: item.Slug,
            PublishAt: item.PublishAt,
            Body: new RawBody(item.Body.Html, item.Body.BodyKey, item.Body.Markdown, item.Body.PlainText),
            Properties: RawContentValue.FromFields(item.CustomFields),
            Source: item.Source,
            CustomFields: item.CustomFields)).ToArray();

    private sealed class DictionaryContentBodyStore : IContentBodyStore
    {
        private readonly IReadOnlyDictionary<string, string> _bodies;

        public DictionaryContentBodyStore(IReadOnlyDictionary<string, string> bodies)
        {
            _bodies = bodies;
        }

        public Task<ContentBody> GetAsync(ContentDocument item, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContentBody(_bodies[item.Id]));
    }

    private sealed class RenderConcurrencyProbe
    {
        private int _current;
        private int _maxObserved;

        public int MaxObserved => _maxObserved;

        public void Enter()
        {
            var current = Interlocked.Increment(ref _current);
            int observed;
            do
            {
                observed = _maxObserved;
                if (current <= observed)
                {
                    break;
                }
            }
            while (Interlocked.CompareExchange(ref _maxObserved, current, observed) != observed);
        }

        public void Exit() => Interlocked.Decrement(ref _current);
    }

    private sealed class ProbeTemplateRenderer : ITemplateRenderer
    {
        private readonly RenderConcurrencyProbe _probe;

        public ProbeTemplateRenderer(RenderConcurrencyProbe probe)
        {
            _probe = probe;
        }

        public string RenderPage(string templateRelativePath, PageModel model)
        {
            _probe.Enter();
            try
            {
                Thread.Sleep(50);
                return "<html><body>page</body></html>";
            }
            finally
            {
                _probe.Exit();
            }
        }

        public string RenderList(string templateRelativePath, ListPageModel model)
            => "<html><body>list</body></html>";
    }

    [Fact]
    public async Task BuildAsync_MinimalSite_ProducesExpectedOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: test-site
                  title: Test Site
                  baseUrl: /
                  languages: [en]
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "hello.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Hello World
                slug: hello-world
                publishAt: 2024-06-01T00:00:00Z
                summary: A hello world post
                tags:
                  - test
                  - hello
                ---
                # Hello World

                This is a test post.
                """);

            File.WriteAllText(Path.Combine(root, "content", "about.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: About
                slug: about
                publishAt: 2024-06-02T00:00:00Z
                ---
                # About

                This is the about page.
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head>
                  <meta charset="utf-8">
                  <title>{{ site.title }}</title>
                </head>
                <body>
                  <h1>{{ site.title }}</h1>
                  {{ content }}
                </body>
                </html>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                {% layout "layouts/base.html" %}
                <h2>{{ page.title }}</h2>
                <p>{{ page.content }}</p>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), """
                {% layout "layouts/base.html" %}
                <h2>{{ page.title }}</h2>
                <p>{{ page.content }}</p>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                {% layout "layouts/base.html" %}
                <h2>Home</h2>
                <ul>
                {{ for page in pages }}
                  <li><a href="{{ page.url }}">{{ page.title }}</a></li>
                {{ end }}
                </ul>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), """
                {% layout "layouts/base.html" %}
                <h2>List: {{ pages.title }}</h2>
                <ul>
                {{ for page in pages.pages }}
                  <li><a href="{{ page.url }}">{{ page.title }}</a></li>
                {{ end }}
                </ul>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");

            File.WriteAllText(Path.Combine(root, "layouts", "sitegen.templates.yaml"), """
                templates:
                  pages/index.html:
                    capabilities:
                      needs_page_content: false
                      supports_pagination: false
                      supports_taxonomy: false
                      supports_search_snippets: false
                  pages/list.html:
                    capabilities:
                      needs_page_content: false
                      supports_pagination: false
                      supports_taxonomy: false
                      supports_search_snippets: false
                """);

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = TestCollections()
                },
                Content = ContentConfigFactory.FromSources(
                [
                    TestContent.MarkdownSource(collection: "post", includePaths: new[] { "hello.md" }),
                    TestContent.MarkdownSource(collection: "page", includePaths: new[] { "about.md" })
                ]),
                Build = new BuildConfig
                {
                    Output = "dist",
                    Clean = true,
                    Report = new BuildReportConfig
                    {
                        Enabled = true
                    }
                },
            };

            var logger = new TestLogger();
            var engine = new SiteEngine(logger);

            WriteTestThemeTemplates(root);

            var result = await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.Equal("dist", result.Project.Output);
            Assert.Equal(".", result.Project.Root);
            Assert.Equal("sources", result.Project.ContentSource);
            Assert.True(result.Summary.PageCount > 0);
            Assert.Single(result.Variants);

            var distDir = Path.Combine(root, "dist");
            Assert.True(Directory.Exists(distDir), "dist directory should exist");

            var blogPost = Path.Combine(distDir, "blog", "hello-world", "index.html");
            Assert.True(File.Exists(blogPost), $"Expected {blogPost}");

            var aboutPage = Path.Combine(distDir, "pages", "about", "index.html");
            Assert.True(File.Exists(aboutPage), $"Expected {aboutPage}");

            var indexPath = Path.Combine(distDir, "index.html");
            Assert.True(File.Exists(indexPath), $"Expected {indexPath}");

            var blogContent = File.ReadAllText(blogPost);
            Assert.Contains("Hello World", blogContent, StringComparison.Ordinal);

            var indexContent = File.ReadAllText(indexPath);
            Assert.Contains("Home", indexContent, StringComparison.Ordinal);

            var reportDir = Path.Combine(distDir, ".bukit");
            Assert.True(File.Exists(Path.Combine(reportDir, "build-report.json")));
            Assert.True(File.Exists(Path.Combine(reportDir, "routes.json")));
            Assert.True(File.Exists(Path.Combine(reportDir, "security-report.json")));
            Assert.True(File.Exists(Path.Combine(reportDir, "analytics-report.json")));
            using var analyticsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(reportDir, "analytics-report.json")));
            Assert.True(analyticsDoc.RootElement.GetProperty("processedHtml").GetInt32() > 0);
            Assert.True(analyticsDoc.RootElement.GetProperty("skippedByReason").GetProperty("no_providers").GetInt32() > 0);
            using var routesDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(reportDir, "routes.json")));
            Assert.Contains(routesDoc.RootElement.GetProperty("routes").EnumerateArray(), route => route.GetProperty("url").GetString() == "/blog/hello-world/");

            Assert.Empty(logger.Errors);

            CleanupDir(root);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_WritesPublishRepresentationsAndAuditArtifacts()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var root = Path.Combine(Path.GetTempPath(), "bukit-publish-projection-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            var contentFields = ContentFieldReader.ToFieldMap(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "post",
                ["collection"] = "post",
                ["title"] = "Hello World",
                ["slug"] = "hello-world",
                ["updatedAt"] = "2024-06-02T00:00:00Z",
                ["summary"] = "A hello world post",
                ["author"] = "Ali",
                ["source"] = "notion",
                ["review_status"] = "approved",
                ["entities"] = new[] { "Bukit" }
            });
            var rawDocument = new RawContentDocument(
                Id: notionId,
                Title: "Hello World",
                Slug: "hello-world",
                PublishAt: DateTimeOffset.Parse("2024-06-01T00:00:00Z"),
                Body: new RawBody(BodyKey: notionId),
                Properties: RawContentValue.FromFields(contentFields),
                Source: new ContentSourceInfo("notion", ExternalId: notionId),
                CustomFields: contentFields);
            var loadResult = new RawContentLoadResult(
                [rawDocument],
                new DictionaryContentBodyStore(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [notionId] = "<h1>Hello World</h1><p>This is a test post.</p>"
                }));

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head>
                  <meta charset="utf-8">
                  <title>{{ page.title }}</title>
                  <link rel="canonical" href="{{ page.url }}">
                </head>
                <body>{{ content }}</body>
                </html>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                <main>
                  <article>
                    <h1>{{ page.title }}</h1>
                    <p>{{ page.summary }}</p>
                    <time datetime="{{ page.publish_date | date.to_string "%Y-%m-%d" }}">{{ page.publish_date | date.to_string "%Y-%m-%d" }}</time>
                    {{ page.content }}
                  </article>
                </main>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "<main><article><h1>{{ page.title }}</h1>{{ page.content }}</article></main>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "<main><h1>{{ site.title }}</h1></main>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "<main><h1>{{ page.title }}</h1></main>");

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    Url = "https://example.com",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown(collection: "post"),
                Build = new BuildConfig
                {
                    Output = "dist",
                    Clean = true,
                    Report = new BuildReportConfig { Enabled = true }
                },
            };

            var logger = new TestLogger();
            var engine = new SiteEngine(logger, new StaticContentProviderFactory(loadResult), new DefaultSearchIndexBuilder());

            WriteTestThemeTemplates(root);

            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var distDir = Path.Combine(root, "dist");
            var jsonProjectionPath = Path.Combine(distDir, "content", "blog/hello-world/index.html.json");
            var markdownProjectionPath = Path.Combine(distDir, "content", "blog/hello-world/index.html.md");
            var agentManifestPath = Path.Combine(distDir, "agent-manifest.json");
            var publishAuditPath = Path.Combine(distDir, ".bukit", "publish-audit-report.json");

            Assert.True(File.Exists(jsonProjectionPath), $"Expected {jsonProjectionPath}");
            Assert.True(File.Exists(markdownProjectionPath), $"Expected {markdownProjectionPath}");
            Assert.True(File.Exists(agentManifestPath), $"Expected {agentManifestPath}");
            Assert.True(File.Exists(publishAuditPath), $"Expected {publishAuditPath}");

            using var projectionDoc = JsonDocument.Parse(File.ReadAllText(jsonProjectionPath));
            Assert.Equal("hello-world", projectionDoc.RootElement.GetProperty("id").GetString());
            Assert.Equal("hello-world", projectionDoc.RootElement.GetProperty("canonicalUrlKey").GetString());
            Assert.Equal("Hello World", projectionDoc.RootElement.GetProperty("title").GetString());
            Assert.Equal("Ali", projectionDoc.RootElement.GetProperty("author").GetString());
            Assert.Equal("approved", projectionDoc.RootElement.GetProperty("reviewStatus").GetString());
            Assert.False(projectionDoc.RootElement.TryGetProperty("source", out _));

            var markdownProjection = File.ReadAllText(markdownProjectionPath);
            Assert.Contains("# Hello World", markdownProjection, StringComparison.Ordinal);
            Assert.Contains("Review Status: approved", markdownProjection, StringComparison.Ordinal);
            Assert.DoesNotContain("Source: notion", markdownProjection, StringComparison.Ordinal);

            using var manifestDoc = JsonDocument.Parse(File.ReadAllText(agentManifestPath));
            var manifestDocuments = manifestDoc.RootElement.GetProperty("documents").EnumerateArray().ToArray();
            Assert.Contains(manifestDocuments, x =>
                (x.TryGetProperty("route", out var route) && route.GetString() == "/blog/hello-world/") ||
                (x.TryGetProperty("Route", out var routeUpper) && routeUpper.GetString() == "/blog/hello-world/"));
            var manifestDocument = manifestDocuments.Single(x => x.GetProperty("route").GetString() == "/blog/hello-world/");
            Assert.Equal("hello-world", manifestDocument.GetProperty("id").GetString());
            Assert.Equal("hello-world", manifestDocument.GetProperty("canonicalId").GetString());
            Assert.False(manifestDocument.TryGetProperty("source", out _));
            var manifestRepresentations = manifestDocument.GetProperty("representations").EnumerateArray().ToArray();
            foreach (var kind in PublishRepresentationRegistry.DocumentKinds(includeJsonLd: false))
            {
                var representation = manifestRepresentations.Single(x => x.GetProperty("kind").GetString() == kind);
                var representationUrl = representation.GetProperty("url").GetString();
                Assert.False(string.IsNullOrWhiteSpace(representationUrl));
                var expectedPath = kind is "html" or "semantic-html"
                    ? Path.Combine(distDir, representationUrl!.TrimStart('/'), "index.html")
                    : Path.Combine(distDir, representationUrl!.TrimStart('/'));
                Assert.True(File.Exists(expectedPath), $"Expected manifest {kind} representation to exist at {expectedPath}.");
            }

            using var publishAuditDoc = JsonDocument.Parse(File.ReadAllText(publishAuditPath));
            Assert.Equal("https://bukit.dev/schemas/publish-audit-report.v1.json", publishAuditDoc.RootElement.GetProperty("schema").GetString());
            var auditedDocument = publishAuditDoc.RootElement.GetProperty("documents").EnumerateArray()
                .Single(x => x.GetProperty("routeUrl").GetString() == "/blog/hello-world/");
            Assert.Equal("notion", auditedDocument.GetProperty("source").GetString());
            Assert.Equal(notionId, auditedDocument.GetProperty("sourceItemId").GetString());
            using var securityDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(distDir, ".bukit", "security-report.json")));
            Assert.Equal(
                "passed",
                securityDoc.RootElement.GetProperty("checks").GetProperty("publicOutputPrivacy").GetProperty("status").GetString());

            var publicTextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".css", ".csv", ".htm", ".html", ".js", ".json", ".jsonld", ".md", ".mjs",
                ".rss", ".svg", ".txt", ".xml", ".yaml", ".yml"
            };
            var publicFiles = Directory.EnumerateFiles(distDir, "*", SearchOption.AllDirectories)
                .Where(path =>
                {
                    var relativePath = Path.GetRelativePath(distDir, path).Replace('\\', '/');
                    return !relativePath.StartsWith(".bukit/", StringComparison.OrdinalIgnoreCase)
                           && !relativePath.Equals(".bukit-build-state.json", StringComparison.OrdinalIgnoreCase)
                           && !relativePath.Equals(".bukit-output-marker", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray();
            foreach (var publicFile in publicFiles)
            {
                var publicRelativePath = Path.GetRelativePath(distDir, publicFile).Replace('\\', '/');
                Assert.DoesNotContain(notionId, publicRelativePath, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var publicFile in publicFiles.Where(path => publicTextExtensions.Contains(Path.GetExtension(path))))
            {
                var publicText = File.ReadAllText(publicFile);
                Assert.DoesNotContain(notionId, publicText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("\"source\":\"notion\"", publicText.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("\"sourceKey\":\"notion\"", publicText.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Source: notion", publicText, StringComparison.OrdinalIgnoreCase);
            }

            var summary = publishAuditDoc.RootElement.GetProperty("summary");
            Assert.True(summary.GetProperty("publishIssueCount").GetInt32() >= 0);
            Assert.True(summary.GetProperty("machineReadabilityIssueCount").GetInt32() >= 0);
            Assert.True(summary.GetProperty("trustIssueCount").GetInt32() >= 0);
            Assert.True(summary.GetProperty("representationGapCount").GetInt32() >= 0);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_LocalThemeName_UsesResolvedThemeLayoutsAndAssets()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-theme-name-build-test", Guid.NewGuid().ToString("N"));

        try
        {
            var themeRoot = Path.Combine(root, "themes", "local-theme");
            Directory.CreateDirectory(Path.Combine(themeRoot, "layouts", "pages"));
            Directory.CreateDirectory(Path.Combine(themeRoot, "assets"));
            Directory.CreateDirectory(Path.Combine(themeRoot, "static"));

            File.WriteAllText(Path.Combine(themeRoot, "theme.yaml"), """
                name: local-theme
                version: 1.0.0
                engine: bukit
                """);
            File.WriteAllText(Path.Combine(themeRoot, "layouts", "pages", "page.html"), "<main>remote-page:{{ page.title }}</main>");
            File.WriteAllText(Path.Combine(themeRoot, "layouts", "pages", "index.html"), "<main>remote-index</main>");
            File.WriteAllText(Path.Combine(themeRoot, "layouts", "pages", "list.html"), "<main>remote-list</main>");
            File.WriteAllText(Path.Combine(themeRoot, "assets", "remote.css"), "body{color:green}");
            File.WriteAllText(Path.Combine(themeRoot, "static", "robots.txt"), "User-agent: *");

            var items = new[]
            {
                ContentDocument.Create(
                    "about",
                    "About Remote Theme",
                    "about",
                    DateTimeOffset.Parse("2024-06-01T00:00:00Z"),
                    null,
                    ContentFieldReader.ToFieldMap(new Dictionary<string, object> { ["type"] = "page", ["collection"] = "page", ["bodyFingerprint"] = "about-v1" }),
                    bodyKey: "about")
            };
            var loadResult = new RawContentLoadResult(ToRawDocuments(items), new DictionaryContentBodyStore(new Dictionary<string, string>
            {
                ["about"] = "<p>Body</p>"
            }));

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown(),
                Build = new BuildConfig { Output = "dist", Clean = true, Report = new BuildReportConfig { Enabled = false } },
                Theme = new ThemeConfig { Name = "local-theme" }
            };

            var logger = new TestLogger();
            var engine = new SiteEngine(logger, new StaticContentProviderFactory(loadResult), new DefaultSearchIndexBuilder());

            WriteTestThemeTemplates(root);

            await engine.BuildAsync(config, root, new ConfigOverrides { Incremental = false }, CancellationToken.None);

            var page = Path.Combine(root, "dist", "pages", "about", "index.html");
            Assert.True(File.Exists(page), $"Expected {page}");
            Assert.Contains("remote-page:About Remote Theme", File.ReadAllText(page));
            Assert.True(File.Exists(Path.Combine(root, "dist", "assets", "remote.css")));
            Assert.True(File.Exists(Path.Combine(root, "dist", "robots.txt")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ReportDisabled_WritesSecurityReportOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "content", "hello.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Hello World
                slug: hello-world
                publishAt: 2024-06-01T00:00:00Z
                ---
                # Hello World
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                <h2>{{ page.title }}</h2>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), """
                <h2>{{ page.title }}</h2>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                <h2>Home</h2>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), """
                <h2>List</h2>
                """);
            var staleReportDir = Path.Combine(root, "dist", ".bukit");
            Directory.CreateDirectory(staleReportDir);
            File.WriteAllText(Path.Combine(staleReportDir, "analytics-report.json"), "{\"stale\":true}");

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown(collection: "post"),
                Build = new BuildConfig { Output = "dist", Clean = false, Report = new BuildReportConfig { Enabled = false } },
            };

            var engine = new SiteEngine(new TestLogger());
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.False(File.Exists(Path.Combine(root, "dist", ".bukit", "build-report.json")));
            Assert.False(File.Exists(Path.Combine(root, "dist", ".bukit", "analytics-report.json")));
            Assert.True(File.Exists(Path.Combine(root, "dist", ".bukit", "security-report.json")));
            using var artifactManifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(root, "dist", ".bukit", "artifact-manifest.json")));
            Assert.DoesNotContain(
                artifactManifest.RootElement.GetProperty("artifacts").EnumerateArray(),
                artifact => artifact.GetProperty("path").GetString() == "analytics-report.json");

            CleanupDir(root);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SeoModel_RendersAdvancedHead()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: test-site
                  title: Test Site
                  description: Site fallback description
                  url: https://example.com/
                  baseUrl: /docs/
                  languages: [en]
                  collections:
                    post:
                      permalink: /blog/{slug}/
                      template: pages/post.html
                  seo:
                    defaultImage: /assets/default-og.png
                    twitterSite: "@bukit"
                    organization:
                      name: Example Inc
                      url: https://example.com/about
                      logo: https://example.com/logo.png
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "hello.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Hello World
                slug: hello-world
                publishAt: 2024-06-01T00:00:00Z
                update_time: 2024-06-02T00:00:00Z
                schema_type: BlogPosting
                summary: A hello world post
                seo_title: Custom SEO Title
                seo_desc: Custom SEO Description
                author: Ada
                robots: noindex,nofollow
                og_image: https://example.com/og.png
                categories:
                  - Docs
                ---
                # Hello World
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head>
                  <title>{{ page.seo.title }}</title>
                  <link rel="canonical" href="{{ page.seo.canonical }}" />
                  <meta name="description" content="{{ page.seo.description }}" />
                  <meta name="robots" content="{{ page.seo.robots }}" />
                  <meta property="og:image" content="{{ page.seo.og.image }}" />
                  <meta name="twitter:site" content="{{ page.seo.twitter.site }}" />
                  {{ for json in page.seo.json_ld }}<script type="application/ld+json">{{ json }}</script>{{ end }}
                </head>
                <body>{{ content }}</body>
                </html>
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{{ page.seo.canonical }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{{ page.seo.canonical }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var engine = new SiteEngine(new TestLogger());
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "blog", "hello-world", "index.html"));

            Assert.Contains("<title>Custom SEO Title</title>", html, StringComparison.Ordinal);
            Assert.Contains("https://example.com/docs/blog/hello-world/", html, StringComparison.Ordinal);
            Assert.Contains("Custom SEO Description", html, StringComparison.Ordinal);
            Assert.Contains("noindex,nofollow", html, StringComparison.Ordinal);
            Assert.Contains("https://example.com/og.png", html, StringComparison.Ordinal);
            Assert.Contains("@bukit", html, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"BlogPosting\"", html, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"BreadcrumbList\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("googletagmanager.com", html, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BuildAsync_NoIndexFlagReplacesPermissiveRobotsDirectiveInHtml()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: test-site
                  title: Test Site
                  url: https://example.com/
                  languages: [en]
                  collections:
                    post:
                      permalink: /blog/{slug}/
                      template: pages/post.html
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "hidden.md"), """
                ---
                type: post
                collection: post
                title: Hidden
                slug: hidden
                publishAt: 2024-06-01T00:00:00Z
                robots: index,follow,max-snippet:-1
                noindex: true
                ---
                # Hidden
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head><meta name="robots" content="{{ page.seo.robots }}" /></head>
                <body>{{ content }}</body>
                </html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{{ page.seo.canonical }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{{ page.seo.canonical }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            WriteTestThemeTemplates(root);
            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "blog", "hidden", "index.html"));

            Assert.Contains("<meta name=\"robots\" content=\"noindex,follow,max-snippet:-1\" />", html, StringComparison.Ordinal);
            Assert.DoesNotContain("index,follow,max-snippet:-1,noindex", html, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task BuildAsync_SeoInjectMode_InjectsHeadAndExcludesNoindexFromOutputs()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-seo-inject-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: test-site
                  title: Test "Site" & More
                  description: Site <fallback> & description
                  url: https://example.com/
                  baseUrl: /docs/
                  languages: [en-US]
                  feed:
                    formats: [rss, atom, json]
                  collections:
                    post:
                      permalink: /blog/{slug}/
                      template: pages/post.html
                  seo:
                    renderMode: inject
                    diagnostics: strict
                    defaultImage: /assets/default-og.png
                    robotsTxt:
                      enabled: true
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "visible.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Visible "Post" & News
                slug: visible
                publishAt: 2024-06-01T00:00:00Z
                summary: Visible <summary> & text
                ---
                # Visible
                """);

            File.WriteAllText(Path.Combine(root, "content", "hidden.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Hidden Post
                slug: hidden
                publishAt: 2024-06-02T00:00:00Z
                robots: noindex,nofollow
                ---
                # Hidden
                """);

            File.WriteAllText(Path.Combine(root, "content", "expired.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Expired Post
                slug: expired
                publishAt: 2024-06-03T00:00:00Z
                expires_at: 2024-06-04T00:00:00Z
                ---
                # Expired
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head>
                  <meta charset="utf-8" />
                  <title>{{ page.title }}</title>
                </head>
                <body>{{ content }}</body>
                </html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), """
                {% layout "layouts/base.html" %}
                {{ page.content }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                {% layout "layouts/base.html" %}
                Index
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), """
                {% layout "layouts/base.html" %}
                List
                """);

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var visibleHtml = File.ReadAllText(Path.Combine(root, "dist", "blog", "visible", "index.html"));
            Assert.True(File.Exists(Path.Combine(root, "dist", "blog", "hidden", "index.html")));
            Assert.True(File.Exists(Path.Combine(root, "dist", "blog", "expired", "index.html")));
            Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/docs/blog/visible/\"", visibleHtml, StringComparison.Ordinal);
            Assert.Contains("<meta name=\"description\" content=\"Visible &lt;summary&gt; &amp; text\"", visibleHtml, StringComparison.Ordinal);
            Assert.Contains("<meta property=\"og:title\" content=\"Visible &quot;Post&quot; &amp; News\"", visibleHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("googletagmanager.com", visibleHtml, StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(visibleHtml, "rel=\"canonical\""));

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("https://example.com/docs/blog/visible/", sitemap, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/hidden/", sitemap, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/expired/", sitemap, StringComparison.Ordinal);

            var search = File.ReadAllText(Path.Combine(root, "dist", "search.json"));
            Assert.Contains("/docs/blog/visible/", search, StringComparison.Ordinal);
            Assert.DoesNotContain("/docs/blog/hidden/", search, StringComparison.Ordinal);
            Assert.DoesNotContain("/docs/blog/expired/", search, StringComparison.Ordinal);

            var rss = File.ReadAllText(Path.Combine(root, "dist", "rss.xml"));
            Assert.Contains("https://example.com/docs/blog/visible/", rss, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/hidden/", rss, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/expired/", rss, StringComparison.Ordinal);

            var atom = File.ReadAllText(Path.Combine(root, "dist", "feed", "atom.xml"));
            Assert.Contains("https://example.com/docs/blog/visible/", atom, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/hidden/", atom, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/blog/expired/", atom, StringComparison.Ordinal);

            var manifest = File.ReadAllText(Path.Combine(root, "dist", "agent-manifest.json"));
            Assert.Contains("/docs/blog/visible/", manifest, StringComparison.Ordinal);
            Assert.DoesNotContain("/docs/blog/hidden/", manifest, StringComparison.Ordinal);
            Assert.DoesNotContain("/docs/blog/expired/", manifest, StringComparison.Ordinal);

            var robots = File.ReadAllText(Path.Combine(root, "dist", "robots.txt"));
            Assert.Contains("Sitemap: https://example.com/docs/sitemap.xml", robots, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SeoInjectMode_UsesResolvedDocumentTitlesAcrossHomeContentListAndPagination()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-document-title-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            for (var index = 1; index <= 3; index++)
            {
                var seoTitle = index == 1 ? "seo_title: Featured & Story" : string.Empty;
                File.WriteAllText(Path.Combine(root, "content", $"post{index}.md"), $$"""
                    ---
                    collection: post
                    title: Post {{index}}
                    slug: post-{{index}}
                    publishAt: 2024-06-0{{index}}T00:00:00Z
                    {{seoTitle}}
                    ---
                    # Post {{index}}
                    """);
            }

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!doctype html>
                <html><head><title>Legacy A</title><title>Legacy B</title></head>
                <body>{{ content }}<svg><title>Icon title</title></svg></body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nHome");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\n{{ for item in pages }}{{ item.title }}{{ end }}");

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    Url = "https://example.com",
                    Seo = new SeoConfig
                    {
                        RenderMode = "inject",
                        HomeTitleTemplate = "{siteTitle} Home",
                        PageTitleTemplate = "{pageTitle}{separator}{siteTitle}",
                        TitleSeparator = " :: "
                    },
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig { Enabled = true, PageSize = 2 }
                        }
                    }
                },
                Content = TestContent.Markdown(collection: "post") with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);
            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            AssertDocumentTitle(Path.Combine(root, "dist", "index.html"), "Test Site Home");
            AssertDocumentTitle(Path.Combine(root, "dist", "blog", "post-1", "index.html"), "Featured & Story :: Test Site");
            AssertDocumentTitle(Path.Combine(root, "dist", "blog", "index.html"), "Blog :: Test Site");
            AssertDocumentTitle(Path.Combine(root, "dist", "blog", "page", "2", "index.html"), "Blog - 第 2 页 :: Test Site");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SearchActionDeclaredRoute_EmitsValidatedTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-search-action-route-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: search-action
                  title: Search Action
                  url: https://example.com
                  baseUrl: /docs/
                  search:
                    route: /search/
                  collections:
                    page:
                      permalink: /{slug}/
                      template: pages/page.html
                  seo:
                    schema:
                      searchAction: true
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "search.md"), """
                ---
                title: Search
                slug: search
                publishAt: 2026-07-14T00:00:00Z
                ---
                # Search
                """);
            File.WriteAllText(Path.Combine(root, "content", "about.md"), """
                ---
                title: About
                slug: about
                publishAt: 2026-07-14T00:00:00Z
                ---
                # About
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"),
                "<!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"),
                "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"),
                "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            ConfigValidator.Validate(config);
            WriteTestThemeTemplates(root);
            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var searchOutput = Path.Combine(root, "dist", "search", "index.html");
            Assert.True(File.Exists(searchOutput));
            var aboutHtml = File.ReadAllText(Path.Combine(root, "dist", "about", "index.html"));
            Assert.Contains(
                "https://example.com/docs/search/?q={search_term_string}",
                aboutHtml,
                StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SearchActionRouteMissingFromFinalInventory_Throws()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-search-action-missing-route-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: search-action
                  title: Search Action
                  url: https://example.com
                  search:
                    route: /search/
                  collections:
                    page:
                      permalink: /{slug}/
                      template: pages/page.html
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "about.md"), """
                ---
                title: About
                slug: about
                publishAt: 2026-07-14T00:00:00Z
                ---
                # About
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"),
                "<!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"),
                "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"),
                "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            ConfigValidator.Validate(config);
            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>
                new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));

            Assert.Equal(DiagnosticCode.ConfigInvalidValue, ex.Code);
            Assert.Contains("does not match any final HTML route", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_StrongSeoSuite_CoversFinalRoutesAndCollectionSchemas()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-strong-seo-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: strong-seo
                  title: Strong SEO
                  description: Strong SEO fallback
                  url: https://example.com
                  baseUrl: /docs/
                  languages: [en-US]
                  collections:
                    post:
                      permalink: /articles/{slug}/
                      template: pages/post.html
                      listRoute: /articles/
                    page:
                      permalink: /{slug}/
                      template: pages/page.html
                  seo:
                    renderMode: inject
                    diagnostics: strict
                    schema:
                      webPage: true
                      collectionPage: true
                      searchAction: true
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "one.md"), """
                ---
                collection: post
                markdown:
                  dir: content
                title: One
                slug: one
                publishAt: 2024-06-01T00:00:00Z
                tags: [seo]
                ---
                # One
                """);
            File.WriteAllText(Path.Combine(root, "content", "two.md"), """
                ---
                collection: post
                markdown:
                  dir: content
                title: Two
                slug: two
                publishAt: 2024-06-02T00:00:00Z
                tags: [seo]
                ---
                # Two
                """);
            File.WriteAllText(Path.Combine(root, "content", "hidden.md"), """
                ---
                collection: post
                markdown:
                  dir: content
                title: Hidden
                slug: hidden
                publishAt: 2024-06-03T00:00:00Z
                tags: [seo]
                robots: noindex
                ---
                # Hidden
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html>
                <html>
                <head>
                  <meta charset="utf-8" />
                  <title>{{ page.title }}</title>
                  <link rel="canonical" href="https://duplicate.example/" />
                  <meta property="og:title" content="duplicate" />
                  <script type="application/ld+json">{"duplicate":true}</script>
                </head>
                <body>{{ content }}</body>
                </html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\nTaxonomy");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), "{% layout \"layouts/base.html\" %}\nTerm");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var indexHtml = File.ReadAllText(Path.Combine(root, "dist", "index.html"));
            Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/docs/\"", indexHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"WebPage\"", indexHtml, StringComparison.Ordinal);
            var generatedHtmlFiles = Directory.GetFiles(
                Path.Combine(root, "dist"),
                "*.html",
                SearchOption.AllDirectories);
            Assert.NotEmpty(generatedHtmlFiles);
            Assert.All(generatedHtmlFiles, path =>
                Assert.DoesNotContain(
                    "\"@type\":\"SearchAction\"",
                    File.ReadAllText(path),
                    StringComparison.Ordinal));
            Assert.Equal(1, CountOccurrences(indexHtml, "rel=\"canonical\""));
            Assert.DoesNotContain("duplicate.example", indexHtml, StringComparison.Ordinal);

            var listHtml = File.ReadAllText(Path.Combine(root, "dist", "articles", "index.html"));
            Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/docs/articles/\"", listHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"CollectionPage\"", listHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"ItemList\"", listHtml, StringComparison.Ordinal);

            var taxonomyHtml = File.ReadAllText(Path.Combine(root, "dist", "tags", "seo", "index.html"));
            Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/docs/tags/seo/\"", taxonomyHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"CollectionPage\"", taxonomyHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"ItemList\"", taxonomyHtml, StringComparison.Ordinal);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("https://example.com/docs/", sitemap, StringComparison.Ordinal);
            Assert.Contains("https://example.com/docs/articles/", sitemap, StringComparison.Ordinal);
            Assert.Contains("https://example.com/docs/tags/seo/", sitemap, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/docs/articles/hidden/", sitemap, StringComparison.Ordinal);

            var search = File.ReadAllText(Path.Combine(root, "dist", "search.json"));
            Assert.Contains("/docs/articles/one/", search, StringComparison.Ordinal);
            Assert.DoesNotContain("/docs/articles/hidden/", search, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SeoDiagnosticsStrict_FailsWhenThemeModeOmitsSeoTags()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-seo-strict-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: strict-seo
                  title: Strict SEO
                  url: https://example.com
                  collections:
                    post:
                      permalink: /blog/{slug}/
                      template: pages/post.html
                  seo:
                    renderMode: theme
                    diagnostics: strict
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "one.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: One
                slug: one
                ---
                # One
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);

            WriteTestThemeTemplates(root);
            var ex = await Assert.ThrowsAsync<ConfigException>(() => engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));
            Assert.Contains("seo.canonical_missing", ex.Message, StringComparison.Ordinal);
            Assert.NotEmpty(logger.Errors);
            Assert.False(File.Exists(Path.Combine(root, "dist", ".bukit", "build-report.json")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_CleanRefusesDirectoryWithoutBukitMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-clean-marker-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            Directory.CreateDirectory(Path.Combine(root, "dist"));
            File.WriteAllText(Path.Combine(root, "dist", "user-file.txt"), "keep");
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Languages = ["en"], BaseUrl = "/", Collections = TestCollections() },
                Content = TestContent.Markdown(collection: "post") with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("marker", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(root, "dist", "user-file.txt")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_MultiLanguageBuildRespectsGlobalConcurrencyBudget()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-i18n-concurrency", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var items = Enumerable.Range(1, 6)
                .Select(i => ContentDocument.Create(
                    $"item-{i}",
                    $"Item {i}",
                    $"item-{i}",
                    DateTimeOffset.UtcNow,
                    $"<p>Item {i}</p>",
                    ContentFieldReader.ToFieldMap(new Dictionary<string, object> { ["type"] = "page", ["collection"] = "page" })))
                .ToList();
            var bodyStore = new DictionaryContentBodyStore(items.ToDictionary(x => x.Id, x => x.Body.Html ?? string.Empty, StringComparer.Ordinal));
            var concurrency = new RenderConcurrencyProbe();
            var engine = new SiteEngine(
                new TestLogger(),
                new StaticContentProviderFactory(new RawContentLoadResult(ToRawDocuments(items), bodyStore)),
                new DefaultSearchIndexBuilder(),
                _ => new ProbeTemplateRenderer(concurrency));
            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Language = "en",
                    DefaultLanguage = "en",
                    Languages = new[] { "en", "fr", "de" },
                    BaseUrl = "/",
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await engine.BuildAsync(config, root, new ConfigOverrides { Jobs = 2 }, CancellationToken.None);

            Assert.True(concurrency.MaxObserved <= 2, $"Expected max concurrency <= 2, observed {concurrency.MaxObserved}.");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_LanguageJobs_ProducesIdenticalOutputRegardlessOfConcurrency()
    {
        var root1 = Path.Combine(Path.GetTempPath(), "bukit-langjobs-1", Guid.NewGuid().ToString("N"));
        var root2 = Path.Combine(Path.GetTempPath(), "bukit-langjobs-3", Guid.NewGuid().ToString("N"));

        try
        {
            foreach (var root in new[] { root1, root2 })
            {
                Directory.CreateDirectory(Path.Combine(root, "content"));
                Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
                Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

                File.WriteAllText(Path.Combine(root, "content", "page.en.md"), """
                    ---
                    type: page
                    collection: page
                    markdown:
                      dir: content
                    title: Hello
                    slug: hello
                    language: en
                    i18nKey: hello
                    date: 2026-01-01
                    publishAt: 2026-01-01T00:00:00Z
                    ---
                    # Hello
                    """);
                File.WriteAllText(Path.Combine(root, "content", "page.fr.md"), """
                    ---
                    type: page
                    collection: page
                    markdown:
                      dir: content
                    title: Bonjour
                    slug: bonjour
                    language: fr
                    i18nKey: hello
                    publishAt: 2026-01-01T00:00:00Z
                    ---
                    # Bonjour
                    """);
                File.WriteAllText(Path.Combine(root, "content", "page.de.md"), """
                    ---
                    type: page
                    collection: page
                    markdown:
                      dir: content
                    title: Hallo
                    slug: hallo
                    language: de
                    i18nKey: hello
                    publishAt: 2026-01-01T00:00:00Z
                    ---
                    # Hallo
                    """);

                File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                    <!DOCTYPE html>
                    <html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                    """);
                File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
                File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
                File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            }

            var logger1 = new TestLogger();
            var config1 = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Language = "en",
                    Languages = new[] { "en", "fr", "de" },
                    DefaultLanguage = "en",
                    BaseUrl = "/",
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true, LanguageJobs = 1 },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };
            WriteTestThemeTemplates(root1);
            await new SiteEngine(logger1).BuildAsync(config1, root1, new ConfigOverrides(), CancellationToken.None);

            var logger3 = new TestLogger();
            var config3 = config1 with { Build = config1.Build with { LanguageJobs = 3 } };
            WriteTestThemeTemplates(root2);
            await new SiteEngine(logger3).BuildAsync(config3, root2, new ConfigOverrides(), CancellationToken.None);

            Assert.True(logger1.Errors.Count == 0, string.Join(Environment.NewLine, logger1.Errors));
            Assert.Empty(logger3.Errors);

            var dist1 = Path.Combine(root1, "dist");
            var dist2 = Path.Combine(root2, "dist");
            Assert.True(Directory.Exists(dist1));
            Assert.True(Directory.Exists(dist2));

            var dirsMatch = DirectoriesMatch(dist1, dist2);
            Assert.True(dirsMatch, "Output directories should be identical regardless of languageJobs setting.");
        }
        finally
        {
            CleanupDir(root1);
            CleanupDir(root2);
        }
    }

    [Fact]
    public async Task BuildAsync_SharedAssets_BuildsDefaultLanguageBeforeOthers()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-shared-order", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "content", "page.en.md"), """
                ---
                type: page
                collection: page
                title: Hello
                slug: hello
                language: en
                publishAt: 2026-01-01T00:00:00Z
                ---
                # Hello
                """);
            File.WriteAllText(Path.Combine(root, "content", "page.zh-CN.md"), """
                ---
                type: page
                collection: page
                title: 你好
                slug: nihao
                language: zh-CN
                publishAt: 2026-01-01T00:00:00Z
                ---
                # 你好
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"),
                "<!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"),
                "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"),
                "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "{% layout \"layouts/base.html\" %}\nList");
            WriteTestThemeTemplates(root);

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Language = "en",
                    DefaultLanguage = "en",
                    Languages = ["zh-CN", "en"],
                    BaseUrl = "/",
                    Collections = TestCollections(),
                    SharedAssets = new SharedAssetsConfig { Enabled = true }
                },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true, LanguageJobs = 2 },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };
            var logger = new TestLogger();
            await new SiteEngine(logger).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var infos = logger.Infos.ToArray();
            var defaultDone = Array.FindIndex(infos, message =>
                message.Contains("event=build.variant.done language=en", StringComparison.Ordinal));
            var otherStart = Array.FindIndex(infos, message =>
                message.Contains("event=build.variant.start language=zh-CN", StringComparison.Ordinal));
            Assert.True(defaultDone >= 0, string.Join(Environment.NewLine, infos));
            Assert.True(otherStart >= 0, string.Join(Environment.NewLine, infos));
            Assert.True(defaultDone < otherStart, string.Join(Environment.NewLine, infos));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ScssEnabled_PreservesSourceAndCompilesOnceAcrossLanguages()
    {
        if (OperatingSystem.IsWindows())
        {
            throw SkipException.ForSkip("This probe uses a temporary Unix executable to isolate Sass discovery.");
        }

        var root = Path.Combine(Path.GetTempPath(), "bukit-scss-workspace", Guid.NewGuid().ToString("N"));
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalLogPath = Environment.GetEnvironmentVariable("BUKIT_TEST_SASS_LOG");

        try
        {
            var assetsDir = Path.Combine(root, "assets");
            var pagesDir = Path.Combine(root, "layouts", "pages");
            var toolsDir = Path.Combine(root, "tools");
            Directory.CreateDirectory(assetsDir);
            Directory.CreateDirectory(pagesDir);
            Directory.CreateDirectory(toolsDir);

            var stylesDir = Path.Combine(assetsDir, "styles");
            Directory.CreateDirectory(stylesDir);
            const string source = "$color: red;\nbody { color: $color; }\n";
            const string ignoredSource = "$color: blue;\nbody { color: $color; }\n";
            var scssPath = Path.Combine(stylesDir, "main.scss");
            var ignoredScssPath = Path.Combine(assetsDir, "ignored.scss");
            File.WriteAllText(scssPath, source);
            File.WriteAllText(ignoredScssPath, ignoredSource);
            File.WriteAllText(Path.Combine(pagesDir, "post.html"), "<html><body>{{ page.content }}</body></html>");
            File.WriteAllText(Path.Combine(pagesDir, "page.html"), "<html><body>{{ page.content }}</body></html>");
            File.WriteAllText(Path.Combine(pagesDir, "index.html"), "<html><body>Index</body></html>");
            File.WriteAllText(Path.Combine(pagesDir, "list.html"), "<html><body>List</body></html>");
            WriteTestThemeTemplates(root);

            var sassPath = Path.Combine(toolsDir, "sass");
            File.WriteAllText(sassPath, """
                #!/bin/sh
                if [ "$1" = "--version" ]; then
                  printf 'start tool=fixture-sass-v1\n' >> "${BUKIT_TEST_SASS_LOG}.probe.trace"
                  echo "test-sass 1.0"
                  printf 'exit code=0\n' >> "${BUKIT_TEST_SASS_LOG}.probe.trace"
                  exit 0
                fi
                printf 'start tool=fixture-sass-v1\n' >> "${BUKIT_TEST_SASS_LOG}.compile.trace"
                printf 'compile\n' >> "$BUKIT_TEST_SASS_LOG"
                printf 'body{color:red}' > "$2"
                code=$?
                printf 'exit code=%s\n' "$code" >> "${BUKIT_TEST_SASS_LOG}.compile.trace"
                exit "$code"
                """);
            File.SetUnixFileMode(
                sassPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var sassLogPath = Path.Combine(root, "sass.log");
            Environment.SetEnvironmentVariable("PATH", $"{toolsDir}{Path.PathSeparator}{originalPath}");
            Environment.SetEnvironmentVariable("BUKIT_TEST_SASS_LOG", sassLogPath);

            var logger = new TestLogger();
            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "scss-workspace",
                    Title = "SCSS workspace",
                    BaseUrl = "/",
                    Language = "en",
                    DefaultLanguage = "en",
                    Languages = ["en", "fr", "de"],
                    DefaultLanguageInSubdir = true,
                    Collections = TestCollections(),
                    Seo = new SeoConfig { Enabled = false },
                    Analytics = new AnalyticsConfig { Enabled = false }
                },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true, LanguageJobs = 3 },
                Theme = new ThemeConfig
                {
                    Layouts = "layouts",
                    Assets = "assets",
                    Scss = new ScssConfig
                    {
                        Enabled = true,
                        EntryPoint = "styles\\main.scss",
                        OutputDir = "stylesheets"
                    }
                }
            };

            var evidenceDir = Path.Combine(
                Environment.GetEnvironmentVariable("BUKIT_TEST_SCSS_EVIDENCE")
                    ?? Path.Combine(Path.GetTempPath(), "bukit-scss-diagnostics"),
                Guid.NewGuid().ToString("N"));
            string[] traceSuffixes = [string.Empty, ".probe.trace", ".compile.trace"];
            string[] languages = ["en", "fr", "de"];

            string Redact(string message) => message
                .Replace(root, "<fixture>", StringComparison.Ordinal)
                .Replace(Path.GetTempPath(), "<temp>/", StringComparison.Ordinal);

            void SaveDiagnostics(string phase, Exception? failure, long elapsedMs)
            {
                var destination = Path.Combine(evidenceDir, phase);
                Directory.CreateDirectory(destination);
                foreach (var suffix in traceSuffixes)
                {
                    if (File.Exists(sassLogPath + suffix))
                        File.Copy(sassLogPath + suffix, Path.Combine(destination, "sass.log" + suffix));
                }
                File.WriteAllText(Path.Combine(destination, "state.json"), JsonSerializer.Serialize(new
                {
                    phase,
                    failure = failure?.GetType().Name,
                    buildAndAssertionsElapsedMs = elapsedMs,
                    expectedTool = "fixture-sass-v1",
                    toolFileExists = File.Exists(sassPath),
                    toolUserExecutable = File.Exists(sassPath) && (File.GetUnixFileMode(sassPath) & UnixFileMode.UserExecute) != 0,
                    pathPrefixMatchesFixture = Environment.GetEnvironmentVariable("PATH")?.StartsWith(toolsDir + Path.PathSeparator, StringComparison.Ordinal) == true,
                    logTargetMatchesFixture = Environment.GetEnvironmentVariable("BUKIT_TEST_SASS_LOG") == sassLogPath,
                    environment = new[] { "PATH", "BUKIT_TEST_SASS_LOG", "BUKIT_TEST_SCSS_EVIDENCE" }.ToDictionary(
                        name => name, name => Environment.GetEnvironmentVariable(name) switch { null => "unset", "" => "empty", _ => "set" }),
                    debug = logger.Debugs.Select(Redact).ToArray(),
                    warnings = logger.Warnings.Select(Redact).ToArray(),
                    errors = logger.Errors.Select(Redact).ToArray(),
                    sourceUnchanged = File.Exists(scssPath) && File.ReadAllText(scssPath) == source,
                    ignoredSourceUnchanged = File.Exists(ignoredScssPath) && File.ReadAllText(ignoredScssPath) == ignoredSource,
                    css = languages.Select(language =>
                    {
                        var path = Path.Combine(root, "dist", language, "stylesheets", "styles", "main.css");
                        return new { language, exists = File.Exists(path), expected = "body{color:red}", actual = File.Exists(path) ? File.ReadAllText(path) : null };
                    }).ToArray(),
                    unobserved = new[] { "raw stderr content (intentionally fully redacted)", "exit/stderr for thrown runner attempts", "physical PATH resolution", "OS process scheduling latency" }
                }, new JsonSerializerOptions { WriteIndented = true }));
            }

            async Task WithDiagnosticsAsync(string phase, Func<Task> action)
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                Exception? failure = null;
                try { await action(); }
                catch (Exception ex) { failure = ex; throw; }
                finally
                {
                    stopwatch.Stop();
                    try { SaveDiagnostics(phase, failure, stopwatch.ElapsedMilliseconds); }
                    catch (Exception captureFailure) when (failure is not null)
                    {
                        throw new AggregateException("SCSS failure and diagnostic capture failure.", failure, captureFailure);
                    }
                }
            }

            // Exercise failure retention without another process or build, then remove only these synthetic inputs.
            foreach (var suffix in traceSuffixes) File.WriteAllText(sassLogPath + suffix, "capture-self-check\n");
            logger.Debug($"event=scss.diagnostic.self_check file={root}");
            var selfCheckFailure = new InvalidOperationException("diagnostic retention self-check");
            Assert.Same(selfCheckFailure, await Record.ExceptionAsync(() =>
                WithDiagnosticsAsync("self-check", () => Task.FromException(selfCheckFailure))));
            foreach (var suffix in traceSuffixes)
            {
                Assert.Equal("capture-self-check\n", File.ReadAllText(Path.Combine(evidenceDir, "self-check", "sass.log" + suffix)));
                File.Delete(sassLogPath + suffix);
            }
            using (var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(evidenceDir, "self-check", "state.json"))))
            {
                Assert.Equal(nameof(InvalidOperationException), saved.RootElement.GetProperty("failure").GetString());
                Assert.Equal("event=scss.diagnostic.self_check file=<fixture>", saved.RootElement.GetProperty("debug")[0].GetString());
                Assert.All(saved.RootElement.GetProperty("css").EnumerateArray(), css => Assert.False(css.GetProperty("exists").GetBoolean()));
            }
            Assert.True(logger.Debugs.TryDequeue(out _));

            await WithDiagnosticsAsync("build", async () =>
            {
                await CreateEmptySiteEngine(logger).BuildAsync(
                    config,
                    root,
                    new ConfigOverrides(),
                    CancellationToken.None);

                Assert.True(logger.Errors.Count == 0, string.Join(Environment.NewLine, logger.Errors));
                Assert.True(File.Exists(scssPath));
                Assert.Equal(source, File.ReadAllText(scssPath));
                Assert.Equal(ignoredSource, File.ReadAllText(ignoredScssPath));
                Assert.True(File.Exists(sassLogPath),
                    $"Sass log missing. Debug: {string.Join("; ", logger.Debugs)}; Warnings: {string.Join("; ", logger.Warnings)}");
                Assert.Equal(["compile"], File.ReadAllLines(sassLogPath));
                foreach (var language in languages)
                {
                    Assert.Equal(
                        "body{color:red}",
                        File.ReadAllText(Path.Combine(root, "dist", language, "stylesheets", "styles", "main.css")));
                    Assert.False(File.Exists(Path.Combine(root, "dist", language, "assets", "ignored.scss")));
                    Assert.False(File.Exists(Path.Combine(root, "dist", language, "assets", "ignored.css")));
                }
                foreach (var suffix in new[] { ".probe.trace", ".compile.trace" })
                    Assert.Equal(["start tool=fixture-sass-v1", "exit code=0"], File.ReadAllLines(sassLogPath + suffix));
                var attempts = logger.Debugs.Where(message => message.StartsWith("event=scss.tool.end ", StringComparison.Ordinal)).ToArray();
                Assert.Equal(2, attempts.Length);
                foreach (var phase in new[] { "probe", "compile" })
                    Assert.Contains(attempts, message => message.Contains($"phase={phase} tool=sass outcome=exit exit_code=0 ", StringComparison.Ordinal)
                        && message.Contains("stderr=empty stderr_chars=0 error=none", StringComparison.Ordinal));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("BUKIT_TEST_SASS_LOG", originalLogPath);
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task AssetSourceWorkspace_CancellationDuringCopy_CleansPartialWorkspace()
    {
        var sourceAssetsDir = Path.Combine(
            Path.GetTempPath(),
            "bukit-asset-workspace-cancellation",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceAssetsDir);
        File.WriteAllText(Path.Combine(sourceAssetsDir, "large.bin"), "content");

        using var cancellation = new CancellationTokenSource();
        var copyStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var prepareTask = AssetSourceWorkspace.PrepareAsync(
                sourceAssetsDir,
                scssConfig: null,
                imageConfig: new ImageOptimizationConfig { Enabled = true },
                logger: new TestLogger(),
                publishDotFiles: false,
                followSymlinks: false,
                cancellation.Token,
                copyFileAsync: async (_, destinationFile, token) =>
                {
                    copyStarted.TrySetResult(destinationFile);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                });

            var destinationFile = await copyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var workspaceRoot = Directory.GetParent(Path.GetDirectoryName(destinationFile)!)!.FullName;

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepareTask);
            Assert.False(Directory.Exists(workspaceRoot));
        }
        finally
        {
            if (Directory.Exists(sourceAssetsDir)) Directory.Delete(sourceAssetsDir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_SeoInjectMode_I18nPagesEmitMutualHreflang()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-seo-i18n-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: i18n-seo
                  title: I18n SEO
                  url: https://example.com
                  baseUrl: /
                  languages: [en-US, ms-MY]
                  defaultLanguage: en-US
                  defaultLanguageInSubdir: true
                  sitemapMode: merged
                  collections:
                    page:
                      permalink: /pages/{slug}/
                      template: pages/page.html
                  seo:
                    renderMode: inject
                    diagnostics: strict
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                taxonomy:
                  kinds:
                    - key: tags
                      kind: tags
                      routePrefix: /topics/tags
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "hello.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Hello
                slug: hello
                language: en-US
                i18nKey: hello
                tags: [shared]
                ---
                # Hello
                """);
            File.WriteAllText(Path.Combine(root, "content", "hello.ms.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Helo
                slug: helo
                language: ms-MY
                i18nKey: hello
                tags: [shared]
                ---
                # Helo
                """);
            File.WriteAllText(Path.Combine(root, "content", "solo.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Solo
                slug: solo
                language: en-US
                ---
                # Solo
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var enHtml = File.ReadAllText(Path.Combine(root, "dist", "en-US", "pages", "hello", "index.html"));
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en-US/pages/hello/\"", enHtml, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"en-US\" href=\"https://example.com/en-US/pages/hello/\"", enHtml, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/pages/helo/\"", enHtml, StringComparison.Ordinal);

            var soloHtml = File.ReadAllText(Path.Combine(root, "dist", "en-US", "pages", "solo", "index.html"));
            Assert.DoesNotContain("hreflang=", soloHtml, StringComparison.Ordinal);

            var tagHtml = File.ReadAllText(Path.Combine(root, "dist", "en-US", "topics", "tags", "shared", "index.html"));
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en-US/topics/tags/shared/\"", tagHtml, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"en-US\" href=\"https://example.com/en-US/topics/tags/shared/\"", tagHtml, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/topics/tags/shared/\"", tagHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/en-US/tags/shared/", tagHtml, StringComparison.Ordinal);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en-US/pages/hello/\"", sitemap, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/pages/helo/\"", sitemap, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/topics/tags/shared/\"", sitemap, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/ms-MY/tags/shared/", sitemap, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_TermI18nKey_PairsLocalizedTermPagesAcrossLanguages()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-term-i18n-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: i18n-seo
                  title: I18n SEO
                  url: https://example.com
                  baseUrl: /
                  languages: [en-US, ms-MY]
                  defaultLanguage: en-US
                  defaultLanguageInSubdir: true
                  sitemapMode: merged
                  collections:
                    page:
                      permalink: /pages/{slug}/
                      template: pages/page.html
                  seo:
                    renderMode: inject
                    diagnostics: strict
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                taxonomy:
                  kinds:
                    - key: tags
                      kind: tags
                      routePrefix: /topics/tags
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "hello.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Hello
                slug: hello
                language: en-US
                i18nKey: hello
                tags: [shared]
                ---
                # Hello
                """);
            File.WriteAllText(Path.Combine(root, "content", "hello.ms.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Helo
                slug: helo
                language: ms-MY
                i18nKey: hello
                tags: [kongsi]
                ---
                # Helo
                """);
            File.WriteAllText(Path.Combine(root, "content", "solo.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Solo
                slug: solo
                language: en-US
                ---
                # Solo
                """);

            foreach (var (slug, key) in new[] { ("shared", "shared-topic"), ("kongsi", "shared-topic") })
            {
                Directory.CreateDirectory(Path.Combine(root, "content", "_taxonomy", "tags", slug));
                File.WriteAllText(Path.Combine(root, "content", "_taxonomy", "tags", slug, "_index.md"), $"---\ni18nKey: {key}\n---\n");
            }

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var enTag = File.ReadAllText(Path.Combine(root, "dist", "en-US", "topics", "tags", "shared", "index.html"));
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en-US/topics/tags/shared/\"", enTag, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/topics/tags/kongsi/\"", enTag, StringComparison.Ordinal);
            var msTag = File.ReadAllText(Path.Combine(root, "dist", "ms-MY", "topics", "tags", "kongsi", "index.html"));
            Assert.Contains("hreflang=\"en-US\" href=\"https://example.com/en-US/topics/tags/shared/\"", msTag, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/topics/tags/kongsi/\"", msTag, StringComparison.Ordinal);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("hreflang=\"ms-MY\" href=\"https://example.com/ms-MY/topics/tags/kongsi/\"", sitemap, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_TaxonomyKindRoutePrefix_RendersBusinessPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-taxonomy-route-prefix-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: taxonomy-route-prefix
                  title: Taxonomy Route Prefix
                  collections:
                    post:
                      permalink: /insights/{slug}/
                      template: pages/post.html
                content:
                  sources:
                    - type: markdown
                      name: posts
                      collection: post
                      markdown:
                        dir: content
                build:
                  output: dist
                theme:
                  layouts: layouts
                taxonomy:
                  outputMode: pages
                  kinds:
                    - key: categories
                      kind: category
                      title: Categories
                      singularTitlePrefix: Category
                      routePrefix: /insights/category
                """);
            File.WriteAllText(Path.Combine(root, "content", "market.md"), """
                ---
                type: post
                collection: post
                title: Market Watch
                slug: market-watch
                categories: [市场观察]
                ---
                # Market Watch
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var indexPath = Path.Combine(root, "dist", "insights", "category", "index.html");
            var termPath = Path.Combine(root, "dist", "insights", "category", "市场观察", "index.html");
            Assert.True(File.Exists(indexPath));
            Assert.True(File.Exists(termPath));
            Assert.False(File.Exists(Path.Combine(root, "dist", "category", "市场观察", "index.html")));

            var indexHtml = File.ReadAllText(indexPath);
            Assert.Contains("/insights/category/市场观察/", indexHtml, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ParentUrlFrontMatter_BuildsBreadcrumbFromParentTrail()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-breadcrumb-parent-url-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content", "pages"));
            Directory.CreateDirectory(Path.Combine(root, "content", "routes"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: breadcrumb-parent-url
                  title: 南洋私旅
                  url: https://example.com
                  collections:
                    page:
                      permalink: /{slug}/
                      template: pages/post.html
                    route:
                      permalink: /routes/{slug}/
                      template: pages/post.html
                  seo:
                    renderMode: inject
                    schema:
                      breadcrumbHome: true
                content:
                  sources:
                    - type: markdown
                      name: pages
                      collection: page
                      markdown:
                        dir: content/pages
                    - type: markdown
                      name: routes
                      collection: route
                      markdown:
                        dir: content/routes
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "pages", "malaysia.md"), """
                ---
                title: 马来西亚
                slug: malaysia
                publishAt: 2024-06-01T00:00:00Z
                ---
                Malaysia
                """);
            File.WriteAllText(Path.Combine(root, "content", "pages", "malaysia-routes.md"), """
                ---
                title: 路线
                slug: malaysia-routes
                publishAt: 2024-06-01T00:00:00Z
                route:
                  url: /malaysia/routes
                ---
                Routes
                """);
            File.WriteAllText(Path.Combine(root, "content", "routes", "klang.md"), """
                ---
                title: 巴生谷三日游
                slug: klang
                publishAt: 2024-06-02T00:00:00Z
                parent_url: /malaysia/routes/
                ---
                Klang
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            WriteTestThemeTemplates(root);
            await new SiteEngine(logger).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "routes", "klang", "index.html"));
            var breadcrumb = ExtractJsonLdByType(html, "BreadcrumbList");
            var items = breadcrumb.GetProperty("itemListElement").EnumerateArray().ToArray();
            Assert.Equal(["马来西亚", "路线", "巴生谷三日游"], items.Skip(1).Select(item => item.GetProperty("name").GetString()));
            Assert.Equal(
                ["https://example.com/", "https://example.com/malaysia/", "https://example.com/malaysia/routes/", "https://example.com/routes/klang/"],
                items.Select(item => item.GetProperty("item").GetString()));
            Assert.Equal([1, 2, 3, 4], items.Select(item => item.GetProperty("position").GetInt32()));
            AssertBreadcrumbItemsResolveToHtmlFiles(Path.Combine(root, "dist"), breadcrumb);
            Assert.DoesNotContain(logger.Warnings, warning => warning.Contains("breadcrumb_parent", StringComparison.Ordinal));
            Assert.Empty(logger.Errors);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BuildAsync_TaxonomyTermTemplate_ExposesListCompatibleContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-taxonomy-list-context-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: taxonomy-list-context
                  title: Taxonomy List Context
                  url: https://example.com
                  collections:
                    post:
                      permalink: /insights/{slug}/
                      template: pages/post.html
                  seo:
                    renderMode: inject
                content:
                  sources:
                    - type: markdown
                      name: posts
                      collection: post
                      markdown:
                        dir: content
                build:
                  output: dist
                theme:
                  layouts: layouts
                taxonomy:
                  outputMode: pages
                  pageSize: 1
                  itemFields:
                    - cover
                    - categories
                    - summary
                    - date
                  kinds:
                    - key: categories
                      kind: category
                      title: Categories
                      singularTitlePrefix: Category
                      routePrefix: /insights/category
                      indexEnabled: false
                """);

            for (var i = 1; i <= 2; i++)
            {
                File.WriteAllText(Path.Combine(root, "content", $"market-{i}.md"), $$"""
                    ---
                    type: post
                    collection: post
                    title: Market {{i}}
                    slug: market-{{i}}
                    publishAt: 2024-06-0{{i}}T00:00:00Z
                    categories: [市场观察]
                    cover: /covers/market-{{i}}.jpg
                    summary: Summary {{i}}
                    ---
                    # Market {{i}}
                    """);
            }

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-index.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "taxonomy-term.html"), """
                {% layout "layouts/base.html" %}
                {{ taxonomy.kind }} page={{ pagination.page }} total={{ pagination.total_pages }} items={{ for item in items }}{{ item.title }}{{ end }} {{ for item in pages }}[{{ item.title }}|{{ item.fields.cover.value }}|{{ item.fields.summary.value }}|{{ item.fields.date.value }}]{{ end }}
                """);

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var page1 = File.ReadAllText(Path.Combine(root, "dist", "insights", "category", "市场观察", "index.html"));
            Assert.Contains("category page=1 total=2", page1, StringComparison.Ordinal);
            Assert.Contains("items=Market 2", page1, StringComparison.Ordinal);
            Assert.Contains("[Market 2|/covers/market-2.jpg|Summary 2|2024-06-02]", page1, StringComparison.Ordinal);
            Assert.DoesNotContain("Market 1", page1, StringComparison.Ordinal);

            var page2 = File.ReadAllText(Path.Combine(root, "dist", "insights", "category", "市场观察", "page", "2", "index.html"));
            Assert.Contains("category page=2 total=2", page2, StringComparison.Ordinal);
            Assert.Contains("items=Market 1", page2, StringComparison.Ordinal);
            Assert.Contains("[Market 1|/covers/market-1.jpg|Summary 1|2024-06-01]", page2, StringComparison.Ordinal);
            Assert.Contains("rel=\"canonical\" href=\"https://example.com/insights/category/市场观察/page/2/\"", page2, StringComparison.Ordinal);
            const string expectedDescription = "浏览Category“市场观察”下的内容，第 2 页，显示第 2 项，共 2 项。";
            Assert.Contains("<title>Category：市场观察 - 第 2 页</title>", page2, StringComparison.Ordinal);
            Assert.Contains($"<meta name=\"description\" content=\"{expectedDescription}\"", page2, StringComparison.Ordinal);
            Assert.DoesNotContain("Browse", page2, StringComparison.Ordinal);
            var collectionPage = ExtractJsonLdByType(page2, "CollectionPage");
            Assert.Equal(expectedDescription, collectionPage.GetProperty("description").GetString());
            var breadcrumb = ExtractJsonLdByType(page2, "BreadcrumbList");
            var breadcrumbItems = breadcrumb.GetProperty("itemListElement");
            Assert.DoesNotContain(
                breadcrumbItems.EnumerateArray(),
                item => item.GetProperty("item").GetString() == "https://example.com/insights/category/");
            Assert.DoesNotContain(
                breadcrumbItems.EnumerateArray(),
                item => item.GetProperty("item").GetString() == "https://example.com/insights/category/市场观察/page/");
            AssertBreadcrumbItemsResolveToHtmlFiles(Path.Combine(root, "dist"), breadcrumb);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("<loc>https://example.com/insights/category/%E5%B8%82%E5%9C%BA%E8%A7%82%E5%AF%9F/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Contains("<loc>https://example.com/insights/category/%E5%B8%82%E5%9C%BA%E8%A7%82%E5%AF%9F/page/2/</loc>", sitemap, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.com/category/%E5%B8%82%E5%9C%BA%E8%A7%82%E5%AF%9F/", sitemap, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SeoAuditReport_WritesRouteInventoryAndIssues()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-seo-report-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: seo-report
                  title: SEO Report
                  url: https://example.com
                  baseUrl: /docs/
                  collections:
                    post:
                      permalink: /blog/{slug}/
                      template: pages/post.html
                  seo:
                    renderMode: inject
                    diagnostics: warn
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "visible.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: This is a deliberately long SEO title that should be reported because it is over the normal search result length
                slug: visible
                summary: Visible post summary
                publishAt: 2024-01-01T00:00:00Z
                schema_type: BlogPosting
                ---
                # Visible
                """);
            File.WriteAllText(Path.Combine(root, "content", "hidden.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Hidden
                slug: hidden
                robots: noindex
                publishAt: 2024-01-02T00:00:00Z
                ---
                # Hidden
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var engine = new SiteEngine(new TestLogger());
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var reportPath = Path.Combine(root, "dist", ".bukit", "seo-report.json");
            Assert.True(File.Exists(reportPath));
            using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
            var rootElement = doc.RootElement;
            Assert.Equal("https://example.com", rootElement.GetProperty("siteUrl").GetString());
            Assert.True(rootElement.GetProperty("generatedAt").ValueKind == JsonValueKind.String);

            var routes = rootElement.GetProperty("routes").EnumerateArray().ToArray();
            var visible = routes.Single(x => x.GetProperty("url").GetString() == "/blog/visible/");
            Assert.True(visible.GetProperty("indexable").GetBoolean());
            Assert.True(visible.GetProperty("sitemapIncluded").GetBoolean());
            Assert.True(visible.GetProperty("searchIncluded").GetBoolean());
            Assert.True(visible.GetProperty("rssIncluded").GetBoolean());
            Assert.Contains("BlogPosting", visible.GetProperty("schemaTypes").EnumerateArray().Select(x => x.GetString()));

            var hidden = routes.Single(x => x.GetProperty("url").GetString() == "/blog/hidden/");
            Assert.False(hidden.GetProperty("indexable").GetBoolean());
            Assert.False(hidden.GetProperty("sitemapIncluded").GetBoolean());
            Assert.False(hidden.GetProperty("searchIncluded").GetBoolean());
            Assert.False(hidden.GetProperty("rssIncluded").GetBoolean());

            var issues = rootElement.GetProperty("issues").EnumerateArray().ToArray();
            Assert.Contains(issues, x => x.GetProperty("code").GetString() == "seo.title_too_long" &&
                                         x.GetProperty("severity").GetString() == "warning");
            Assert.True(rootElement.GetProperty("summary").GetProperty("warningCount").GetInt32() >= 1);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuild_SecondRunSkipsPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-incr", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "content", "home.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Home
                slug: home
                ---
                # Home
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), "<html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n<h1>{{ page.title }}</h1>{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\n<h2>Home</h2>");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\n<h2>List</h2><ul>{{ for p in pages.pages }}<li>{{ p.title }}</li>{{ end }}</ul>");

            File.WriteAllText(Path.Combine(root, "layouts", "sitegen.templates.yaml"), """
                templates:
                  pages/index.html:
                    capabilities:
                      needs_page_content: false
                      supports_pagination: false
                      supports_taxonomy: false
                      supports_search_snippets: false
                  pages/list.html:
                    capabilities:
                      needs_page_content: false
                      supports_pagination: false
                      supports_taxonomy: false
                      supports_search_snippets: false
                """);

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: t
                  title: T
                  baseUrl: /
                  languages: [en]
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", BaseUrl = "/", Languages = ["en"], Collections = TestCollections() },
                Content = TestContent.Markdown(),
                Build = new BuildConfig { Output = "dist", Clean = true },
            };

            var logger1 = new TestLogger();
            var engine1 = new SiteEngine(logger1);
            WriteTestThemeTemplates(root);
            await engine1.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            Assert.Empty(logger1.Errors);

            var logger2 = new TestLogger();
            var engine2 = new SiteEngine(logger2);
            WriteTestThemeTemplates(root);
            await engine2.BuildAsync(config, root, new ConfigOverrides { Clean = false }, CancellationToken.None);
            Assert.Empty(logger2.Errors);

            Assert.True(Directory.Exists(Path.Combine(root, ".cache")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalSeoConfigChangesRerenderHtml()
    {
        var (root, config) = CreateBuildReportHealthSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            File.WriteAllText(Path.Combine(root, "content", "home.md"), """
                ---
                title: Home
                slug: home
                type: page
                collection: page
                ---
                # Home
                """);
            var firstConfig = config with
            {
                Site = config.Site with
                {
                    Seo = new SeoConfig
                    {
                        Enabled = true,
                        Organization = new SeoOrganizationConfig
                        {
                            Name = "Old Org",
                            Url = "https://example.com"
                        },
                        Schema = new SeoSchemaConfig
                        {
                            WebPage = true,
                            CollectionPage = true,
                            SearchAction = true
                        }
                    }
                }
            };
            var first = await new SiteEngine(new TestLogger()).BuildAsync(
                firstConfig,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);
            var pageFile = Path.Combine(root, "dist", "pages", "home", "index.html");
            var firstHtml = File.ReadAllText(pageFile);
            Assert.Contains("Old Org", firstHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"WebPage\"", firstHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("SearchAction", firstHtml, StringComparison.Ordinal);

            var changedConfig = firstConfig with
            {
                Site = firstConfig.Site with
                {
                    Search = new SearchDetailConfig { Route = "/" },
                    Seo = firstConfig.Site.Seo with
                    {
                        Organization = new SeoOrganizationConfig
                        {
                            Name = "New Org",
                            Url = "https://example.com"
                        },
                        Schema = new SeoSchemaConfig
                        {
                            WebPage = false,
                            CollectionPage = true,
                            SearchAction = true
                        }
                    }
                }
            };
            var second = await new SiteEngine(new TestLogger()).BuildAsync(
                changedConfig,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);

            var secondHtml = File.ReadAllText(pageFile);
            Assert.True(second.Incremental.CacheMissCount > 0);
            Assert.NotEqual(firstHtml, secondHtml);
            Assert.Contains("New Org", secondHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("Old Org", secondHtml, StringComparison.Ordinal);
            Assert.Contains("\"@type\":\"SearchAction\"", secondHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("\"@type\":\"WebPage\"", secondHtml, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalCollectionIndexPolicyChangesRerenderHtml()
    {
        var (root, config) = CreateBuildReportHealthSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            var firstConfig = config with
            {
                Site = config.Site with
                {
                    Seo = new SeoConfig { Enabled = true }
                }
            };
            var first = await new SiteEngine(new TestLogger()).BuildAsync(
                firstConfig,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);
            var listFile = Path.Combine(root, "dist", "blog", "index.html");
            var firstHtml = File.ReadAllText(listFile);
            Assert.DoesNotContain("<meta name=\"robots\"", firstHtml, StringComparison.Ordinal);

            var collections = firstConfig.Site.Collections!;
            var changedCollections = new Dictionary<string, CollectionConfig>(collections, StringComparer.OrdinalIgnoreCase)
            {
                ["post"] = collections["post"] with { NoindexWhenEmpty = true }
            };
            var changedConfig = firstConfig with
            {
                Site = firstConfig.Site with { Collections = changedCollections }
            };
            var second = await new SiteEngine(new TestLogger()).BuildAsync(
                changedConfig,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);

            var secondHtml = File.ReadAllText(listFile);
            Assert.True(second.Incremental.CacheMissCount > 0);
            Assert.NotEqual(firstHtml, secondHtml);
            Assert.Contains("<meta name=\"robots\" content=\"noindex,follow\"", secondHtml, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_AnalyticsPluginDisabled_IgnoresProviderChangesUntilReenabled()
    {
        var (root, baseConfig) = CreateBuildReportHealthSite();

        try
        {
            var disabled = baseConfig with
            {
                Site = baseConfig.Site with
                {
                    Plugins = new Dictionary<string, PluginToggleConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["analytics"] = new() { Enabled = false }
                    },
                    Analytics = new AnalyticsConfig
                    {
                        Providers =
                        [
                            new AnalyticsProviderConfig
                            {
                                Type = "plausible",
                                Domain = "inactive.example",
                                SnippetMode = "legacy",
                                ScriptUrl = "https://plausible.io/js/script.js"
                            }
                        ]
                    }
                }
            };
            var inactiveProviderChanged = disabled with
            {
                Site = disabled.Site with
                {
                    Analytics = new AnalyticsConfig
                    {
                        Providers =
                        [
                            new AnalyticsProviderConfig
                            {
                                Type = "umami",
                                WebsiteId = "00000000-0000-0000-0000-000000000014",
                                ScriptUrl = "https://analytics.example.com/script.js"
                            }
                        ]
                    }
                }
            };

            var first = await CreateEmptySiteEngine(new TestLogger()).BuildAsync(
                disabled,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);
            var second = await CreateEmptySiteEngine(new TestLogger()).BuildAsync(
                inactiveProviderChanged,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);

            Assert.True(first.Incremental.CacheMissCount > 0);
            Assert.Equal(0, second.Incremental.CacheMissCount);
            Assert.Equal(first.Incremental.CacheMissCount, second.Incremental.CacheHitCount);

            var reenabled = inactiveProviderChanged with
            {
                Site = inactiveProviderChanged.Site with
                {
                    Plugins = new Dictionary<string, PluginToggleConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["analytics"] = new() { Enabled = true }
                    }
                }
            };
            var third = await CreateEmptySiteEngine(new TestLogger()).BuildAsync(
                reenabled,
                root,
                new ConfigOverrides { Clean = false, Incremental = true },
                CancellationToken.None);

            Assert.Equal(first.Incremental.CacheMissCount, third.Incremental.CacheMissCount);
            Assert.Equal(0, third.Incremental.CacheHitCount);
            string renderedHtml = Directory.EnumerateFiles(
                    Path.Combine(root, "dist"),
                    "*.html",
                    SearchOption.AllDirectories)
                .Select(File.ReadAllText)
                .First(html => html.Contains("<html", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("00000000-0000-0000-0000-000000000014", renderedHtml, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuildDeletesRemovedStaticFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-static-delete", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
            File.WriteAllText(Path.Combine(root, "static", "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(root, "static", "removed.txt"), "remove");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", BaseUrl = "/", Languages = ["en"], Collections = TestCollections() },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts", Static = "static" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var removedOutput = Path.Combine(root, "dist", "removed.txt");
            Assert.True(File.Exists(Path.Combine(root, "dist", "keep.txt")));
            Assert.True(File.Exists(removedOutput));

            File.Delete(Path.Combine(root, "static", "removed.txt"));
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, "dist", "keep.txt")));
            Assert.False(File.Exists(removedOutput));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuildDeletesRemovedThemeAssets()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-asset-delete", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            Directory.CreateDirectory(Path.Combine(root, "assets"));
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
            File.WriteAllText(Path.Combine(root, "assets", "keep.css"), "keep");
            File.WriteAllText(Path.Combine(root, "assets", "removed.css"), "remove");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", BaseUrl = "/", Languages = ["en"], Collections = TestCollections() },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts", Assets = "assets" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var removedOutput = Path.Combine(root, "dist", "assets", "removed.css");
            Assert.True(File.Exists(Path.Combine(root, "dist", "assets", "keep.css")));
            Assert.True(File.Exists(removedOutput));

            File.Delete(Path.Combine(root, "assets", "removed.css"));
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, "dist", "assets", "keep.css")));
            Assert.False(File.Exists(removedOutput));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalRerendersWhenParentLayoutChanges()
    {
        var root = CreateThemeInheritanceSite(createChildAssets: false, createChildStatic: false);
        try
        {
            File.WriteAllText(Path.Combine(root, "themes", "parent", "layouts", "pages", "page.html"), "Before {{ page.title }}");
            var config = CreateThemeInheritanceConfig();

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var outputPath = Path.Combine(root, "dist", "pages", "hello", "index.html");
            Assert.Contains("Before", File.ReadAllText(outputPath));

            File.WriteAllText(Path.Combine(root, "themes", "parent", "layouts", "pages", "page.html"), "After {{ page.title }}");
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.Contains("After", File.ReadAllText(outputPath));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalRerendersWhenUserLayoutOverrideChanges()
    {
        var root = CreateThemeInheritanceSite(createChildAssets: false, createChildStatic: false);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "Before {{ page.title }}");
            var config = CreateThemeInheritanceConfig();

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var outputPath = Path.Combine(root, "dist", "pages", "hello", "index.html");
            Assert.Contains("Before", File.ReadAllText(outputPath));

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "After {{ page.title }}");
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.Contains("After", File.ReadAllText(outputPath));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuildRerendersWhenPartialChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-partial-change", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "partials"));
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ include 'partials/badge.html' }} {{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
            File.WriteAllText(Path.Combine(root, "layouts", "partials", "badge.html"), "Before");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", BaseUrl = "/", Languages = ["en"], Collections = TestCollections() },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var outputPath = Path.Combine(root, "dist", "pages", "a", "index.html");
            Assert.Contains("Before", File.ReadAllText(outputPath));

            File.WriteAllText(Path.Combine(root, "layouts", "partials", "badge.html"), "After");
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.Contains("After", File.ReadAllText(outputPath));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuildDeletesRemovedPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-incr-delete", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, "content", "b.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: B
                slug: b
                ---
                # B
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html"
                        }
                    }
                },
                Content = TestContent.Markdown(collection: "post") with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var removedOutput = Path.Combine(root, "dist", "blog", "b", "index.html");
            Assert.True(File.Exists(removedOutput));

            File.Delete(Path.Combine(root, "content", "b.md"));
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.False(File.Exists(removedOutput));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncrementalBuildDeletesRemovedMediaFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-media-delete", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, ".cache", "media", "posts", "2026"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "content", "a.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: A
                slug: a
                ---
                # A
                """);
            File.WriteAllText(Path.Combine(root, ".cache", "media", "cover.png"), "cover");
            File.WriteAllText(Path.Combine(root, ".cache", "media", "posts", "2026", "article-cover.png"), "article");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", BaseUrl = "/", Languages = ["en"], Collections = TestCollections() },
                Content = TestContent.Markdown() with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            var removedOutput = Path.Combine(root, "dist", "assets", "uploads", "posts", "2026", "article-cover.png");
            Assert.True(File.Exists(Path.Combine(root, "dist", "assets", "uploads", "cover.png")));
            Assert.True(File.Exists(removedOutput));

            File.Delete(Path.Combine(root, ".cache", "media", "posts", "2026", "article-cover.png"));
            var incrementalConfig = config with { Build = config.Build with { Clean = false } };

            await new SiteEngine(new TestLogger()).BuildAsync(incrementalConfig, root, new ConfigOverrides { Clean = false }, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, "dist", "assets", "uploads", "cover.png")));
            Assert.False(File.Exists(removedOutput));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ContentSourceCollectionMappings_RenderCustomRoutesAndListTemplates()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "companies"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "companies", "one.md"), """
                ---
                title: Company One
                slug: company-one
                publishAt: 2024-06-01T00:00:00Z
                ---
                # Company One
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company.html"), "{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "Default list");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company-list.html"), "Companies {{ for p in pages }}{{ p.url }} {{ end }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "china-list.html"), "China {{ for p in pages }}{{ p.url }} {{ end }}");

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["companies"] = new()
                        {
                            Permalink = "/companies/{slug}/",
                            Template = "pages/company.html",
                            ListRoute = "/companies/",
                            ListTemplate = "pages/company-list.html"
                        },
                        ["china_companies"] = new()
                        {
                            Permalink = "/china-companies/{slug}/",
                            Template = "pages/company.html",
                            ListRoute = "/china-companies/",
                            ListTemplate = "pages/china-list.html"
                        }
                    }
                },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "companies",
                        Collection = "companies",
                        AddToCollections = new[] { "china_companies" },
                        Markdown = new MarkdownConfig { Dir = "companies" }
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, "dist", "companies", "company-one", "index.html")));
            Assert.True(File.Exists(Path.Combine(root, "dist", "china-companies", "company-one", "index.html")));
            Assert.Contains("Companies /companies/company-one/", File.ReadAllText(Path.Combine(root, "dist", "companies", "index.html")), StringComparison.Ordinal);
            Assert.Contains("China /china-companies/company-one/", File.ReadAllText(Path.Combine(root, "dist", "china-companies", "index.html")), StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DataSource_InjectsSiteDataBySourceNameAndKeepsModules()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "data", "menu.md"), """
                ---
                type: navigation
                title: Main Menu
                slug: main-menu
                label: Home
                order: 1
                ---
                ignored body
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                data={{ site.data.menu[0].fields.label.value }}
                module={{ site.modules.navigation[0].fields.label.value }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "menu",
                        Mode = "data",
                        Markdown = new MarkdownConfig { Dir = "data" }
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "index.html"));
            Assert.Contains("data=Home", html, StringComparison.Ordinal);
            Assert.Contains("module=Home", html, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DataIndex_InjectsScopedScalarIndexAndKeepsSourceArray()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "data", "contact-email.md"), """
                ---
                type: settings
                title: Contact email
                slug: contact-email
                scope: contact
                key: email
                value: contact@example.com
                value_type: email
                ---
                ignored body
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                indexed={{ site.data_index.settings.contact.email }}
                raw={{ site.data.settings[0].fields.value.value }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "settings",
                        Mode = "data",
                        Markdown = new MarkdownConfig { Dir = "data" },
                        DataIndex = new DataIndexConfig
                        {
                            RequiredKeys = ["contact.email"]
                        }
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "index.html"));
            Assert.Contains("indexed=contact@example.com", html, StringComparison.Ordinal);
            Assert.Contains("raw=contact@example.com", html, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DataIndexObjectValue_RendersNestedFieldsAndRerendersOnChange()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            const string trip = """
                ---
                type: settings
                title: Trip info
                slug: trip-info
                scope: trip
                key: info
                value_type: object
                value:
                  days: 5
                  title: Penang food trail
                  stops:
                    - name: George Town
                    - name: Balik Pulau
                ---
                """;
            var tripPath = Path.Combine(root, "data", "trip-info.md");
            File.WriteAllText(tripPath, trip);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                days={{ site.data_index.settings.trip.info.days }}
                title={{ site.data_index.settings.trip.info.title }}
                stops={{ for stop in site.data_index.settings.trip.info.stops }}[{{ stop.name }}]{{ end }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "settings",
                        Mode = "data",
                        Markdown = new MarkdownConfig { Dir = "data" },
                        DataIndex = new DataIndexConfig { RequiredKeys = ["trip.info"] }
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = false },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);
            var overrides = new ConfigOverrides { Clean = false, Incremental = true };

            var first = await new SiteEngine(new TestLogger()).BuildAsync(config, root, overrides, CancellationToken.None);
            var html = File.ReadAllText(Path.Combine(root, "dist", "index.html"));
            Assert.Contains("days=5", html, StringComparison.Ordinal);
            Assert.Contains("title=Penang food trail", html, StringComparison.Ordinal);
            Assert.Contains("stops=[George Town][Balik Pulau]", html, StringComparison.Ordinal);
            Assert.DoesNotContain("System.Collections", html, StringComparison.Ordinal);

            var unchanged = await new SiteEngine(new TestLogger()).BuildAsync(config, root, overrides, CancellationToken.None);
            Assert.Equal(0, unchanged.Incremental.CacheMissCount);

            // Only a nested value changes; the page that reads the index renders again.
            File.WriteAllText(tripPath, trip.Replace("days: 5", "days: 6", StringComparison.Ordinal));
            var changed = await new SiteEngine(new TestLogger()).BuildAsync(config, root, overrides, CancellationToken.None);

            Assert.True(first.Incremental.CacheMissCount > 0);
            Assert.True(changed.Incremental.CacheMissCount > 0);
            Assert.Contains("days=6", File.ReadAllText(Path.Combine(root, "dist", "index.html")), StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DataIndexObjectBooleansAndNumbers_AreTypedInTemplates()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            // A Markdown row gives YAML; a JSON-text row takes the same path as a Notion rich_text value.
            File.WriteAllText(Path.Combine(root, "data", "yaml.md"), """
                ---
                type: settings
                title: Yaml
                slug: yaml
                scope: shop
                key: yaml
                value_type: object
                value:
                  open: false
                  days: 5
                  price: 12.50
                  code: "0123"
                ---
                """);
            File.WriteAllText(Path.Combine(root, "data", "json.md"), """
                ---
                type: settings
                title: Json
                slug: json
                scope: shop
                key: json
                value_type: object
                value: '{"open":false,"days":5,"price":12.50,"code":"5"}'
                ---
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), """
                {{ for row in [site.data_index.settings.shop.yaml, site.data_index.settings.shop.json] }}
                open={{ if row.open }}yes{{ else }}no{{ end }} long={{ if row.days > 3 }}yes{{ else }}no{{ end }} next={{ row.days + 1 }} price={{ row.price }} code={{ row.code }}
                {{ end }}
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "settings",
                        Mode = "data",
                        Markdown = new MarkdownConfig { Dir = "data" },
                        DataIndex = new DataIndexConfig()
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };
            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var html = File.ReadAllText(Path.Combine(root, "dist", "index.html"));
            Assert.Contains("open=no long=yes next=6 price=12.50 code=0123", html, StringComparison.Ordinal);
            Assert.Contains("open=no long=yes next=6 price=12.50 code=5", html, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DataIndexTextValueGivenAnObject_Fails()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "data", "trip-info.md"), """
                ---
                type: settings
                title: Trip info
                slug: trip-info
                scope: trip
                key: info
                value_type: text
                value:
                  days: 5
                ---
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{{ site.data_index.settings.trip.info }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            var config = new AppConfig
            {
                Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
                Content = ContentConfigFactory.FromSources(
                [
                    new ContentSourceConfig
                    {
                        Type = "markdown",
                        Name = "settings",
                        Mode = "data",
                        Markdown = new MarkdownConfig { Dir = "data" },
                        DataIndex = new DataIndexConfig()
                    }
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };
            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));

            var content = ex as ContentException ?? ex.InnerException as ContentException;
            Assert.NotNull(content);
            Assert.Contains("key 'trip.info' has value type 'text' but its value is an object", content!.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DuplicateContentRouteUrl_FailsBeforeRendering()
    {
        var root = CreateRouteConflictSite();
        try
        {
            File.WriteAllText(Path.Combine(root, "content", "one.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: One
                slug: same
                ---
                # One
                """);
            File.WriteAllText(Path.Combine(root, "content", "two.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Two
                slug: same
                ---
                # Two
                """);

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(CreateRouteConflictConfig(), root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("Route conflict on url", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/blog/same", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DuplicateContentRouteOutputPath_IsRejectedBeforeRendering()
    {
        var root = CreateRouteConflictSite();
        try
        {
            File.WriteAllText(Path.Combine(root, "content", "one.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: One
                slug: one
                route:
                  url: /one/
                  outputPath: shared/index.html
                  template: pages/page.html
                ---
                # One
                """);
            File.WriteAllText(Path.Combine(root, "content", "two.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Two
                slug: two
                route:
                  url: /two/
                  outputPath: shared/index.html
                  template: pages/page.html
                ---
                # Two
                """);

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(CreateRouteConflictConfig(), root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("route.outputPath is removed in Bukit 1.0", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_StaticHtmlRouteConflictsWithContentRoute_FailsBeforeWrite()
    {
        var root = CreateRouteConflictSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(Path.Combine(root, "content", "about.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: About Content
                slug: about-content
                route:
                  url: /about/
                  template: pages/page.html
                ---
                # About Content
                """);
            File.WriteAllText(Path.Combine(root, "static", "about.html"), "<main>Static About</main>");

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(CreateRouteConflictConfig(), root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("Route conflict on url", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("static", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("content", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/about/", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_StaticHtmlOutputPathConflictsWithContentRoute_IsRejected()
    {
        var root = CreateRouteConflictSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(Path.Combine(root, "content", "about.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: About Content
                slug: about-content
                route:
                  url: /content-about/
                  outputPath: about/index.html
                  template: pages/page.html
                ---
                # About Content
                """);
            File.WriteAllText(Path.Combine(root, "static", "about.html"), "<main>Static About</main>");

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(CreateRouteConflictConfig(), root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("route.outputPath is removed in Bukit 1.0", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_StaticHtmlTemplateOutput_IsNotOverwrittenByRawCopy()
    {
        var root = CreateRouteConflictSite();
        try
        {
            var staticDir = Path.Combine(root, "static", "about");
            Directory.CreateDirectory(staticDir);
            File.WriteAllText(Path.Combine(staticDir, "index.html"), "<main>Static About</main>");
            File.WriteAllText(
                Path.Combine(root, "layouts", "pages", "static.html"),
                "<article data-rendered=\"true\">{{ page.content }}</article>");

            await new SiteEngine(new TestLogger()).BuildAsync(
                CreateRouteConflictConfig(),
                root,
                new ConfigOverrides { Incremental = true },
                CancellationToken.None);

            var output = File.ReadAllText(Path.Combine(root, "dist", "about", "index.html"));
            Assert.Contains("data-rendered=\"true\"", output, StringComparison.Ordinal);
            Assert.Contains("<main>Static About</main>", output, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_TrackedRawStaticHtml_IsDeletedWithoutDeletingUntrackedOutput()
    {
        var root = CreateRouteConflictSite();
        try
        {
            var staticDir = Path.Combine(root, "static");
            Directory.CreateDirectory(staticDir);
            File.WriteAllText(Path.Combine(staticDir, "raw.html"), "<main>Static Raw</main>");
            File.WriteAllText(
                Path.Combine(root, "layouts", "pages", "static.html"),
                "<article data-rendered=\"true\">{{ page.content }}</article>");

            var outputDir = Path.Combine(root, "dist");
            Directory.CreateDirectory(outputDir);
            var legacyRawOutput = Path.Combine(outputDir, "raw.html");
            var untrackedOutput = Path.Combine(outputDir, "user-kept.html");
            File.WriteAllText(legacyRawOutput, "legacy-owned");
            File.WriteAllText(untrackedOutput, "untracked-user-output");

            new BuildManifest
            {
                OutputRoot = Path.GetFullPath(outputDir),
                OwnedOutputs = new HashSet<string>(StringComparer.Ordinal) { "raw.html" },
                Static = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["raw.html"] = "legacy-fingerprint"
                }
            }.Save(Path.Combine(root, ".cache", "build-manifest.json"));

            var config = CreateRouteConflictConfig();
            config = config with { Build = config.Build with { Clean = false } };
            await new SiteEngine(new TestLogger()).BuildAsync(
                config,
                root,
                new ConfigOverrides { Incremental = true, Clean = false },
                CancellationToken.None);

            var renderedOutput = Path.Combine(outputDir, "raw", "index.html");
            Assert.Contains("data-rendered=\"true\"", File.ReadAllText(renderedOutput), StringComparison.Ordinal);
            Assert.False(File.Exists(legacyRawOutput));
            Assert.Equal("untracked-user-output", File.ReadAllText(untrackedOutput));

            var manifest = BuildManifest.Load(Path.Combine(root, ".cache", "build-manifest.json"));
            Assert.Contains("raw/index.html", manifest.Static.Keys);
            Assert.DoesNotContain("raw.html", manifest.Static.Keys);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_RenderedStaticAndAssetCollision_FailsBeforeAnyOutputWrite()
    {
        var root = CreateRouteConflictSite();
        try
        {
            var staticDir = Path.Combine(root, "static", "assets", "about");
            var assetsDir = Path.Combine(root, "assets", "about");
            Directory.CreateDirectory(staticDir);
            Directory.CreateDirectory(assetsDir);
            File.WriteAllText(Path.Combine(staticDir, "index.html"), "<main>Static About</main>");
            File.WriteAllText(Path.Combine(assetsDir, "index.html"), "asset-owner");

            var exception = await Assert.ThrowsAsync<BukitException>(() =>
                new SiteEngine(new TestLogger()).BuildAsync(
                    CreateRouteConflictConfig(),
                    root,
                    new ConfigOverrides { Incremental = true },
                    CancellationToken.None));

            Assert.Equal(DiagnosticCode.BuildAssetOutputCollision, exception.Code);
            Assert.Contains("assets/about/index.html", exception.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "dist", "assets", "about", "index.html")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ContentRenderAndAssetStructuralCollision_FailsBeforeAnyOutputWrite()
    {
        var root = CreateRouteConflictSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "assets"));
            File.WriteAllText(Path.Combine(root, "assets", "foo.css"), "asset-owner");
            File.WriteAllText(Path.Combine(root, "content", "asset-route.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Asset Route
                slug: asset-route
                route:
                  url: /assets/foo.css/
                  template: pages/page.html
                ---
                # Asset Route
                """);

            var exception = await Assert.ThrowsAsync<BukitException>(() =>
                new SiteEngine(new TestLogger()).BuildAsync(
                    CreateRouteConflictConfig(),
                    root,
                    new ConfigOverrides { Incremental = true },
                    CancellationToken.None));

            Assert.Equal(DiagnosticCode.BuildAssetOutputCollision, exception.Code);
            Assert.Contains("assets/foo.css", exception.Message, StringComparison.Ordinal);
            Assert.Contains("assets/foo.css/index.html", exception.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "dist", "assets", "foo.css")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Theory]
    [InlineData("/assets/foo.css/", "foo.css", "assets/foo.css", "assets/foo.css/index.html")]
    [InlineData("/assets/foo/", "foo/index.html", "assets/foo/index.html", "assets/foo/index.html")]
    [InlineData("/assets/foo/", "foo/index.html/bar.css", "assets/foo/index.html/bar.css", "assets/foo/index.html")]
    public async Task BuildAsync_StaleRenderOwnerTransitionsToAsset_PreflightsOwnerMigration(
        string routeUrl,
        string assetRelativePath,
        string assetOutputPath,
        string staleRenderOutputPath)
    {
        var root = CreateRouteConflictSite();
        try
        {
            var contentPath = Path.Combine(root, "content", "asset-route.md");
            File.WriteAllText(contentPath, $$"""
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Asset Route
                slug: asset-route
                route:
                  url: {{routeUrl}}
                  template: pages/page.html
                ---
                # Asset Route
                """);
            var config = CreateRouteConflictConfig();
            config = config with { Build = config.Build with { Clean = false } };
            var engine = new SiteEngine(new TestLogger());

            await engine.BuildAsync(
                config,
                root,
                new ConfigOverrides { Incremental = true },
                CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(root, "dist", staleRenderOutputPath)));

            File.Delete(contentPath);
            var assetSourcePath = Path.Combine(root, "assets", assetRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(assetSourcePath)!);
            File.WriteAllText(assetSourcePath, "asset-owner");

            await engine.BuildAsync(
                config,
                root,
                new ConfigOverrides { Incremental = true },
                CancellationToken.None);

            var outputPath = Path.Combine(root, "dist", assetOutputPath);
            Assert.True(File.Exists(outputPath));
            Assert.Equal("asset-owner", File.ReadAllText(outputPath));
            var manifest = BuildManifest.Load(Path.Combine(root, ".cache", "build-manifest.json"));
            Assert.Contains(assetOutputPath, manifest.Assets.Keys);
            Assert.DoesNotContain(
                manifest.Entries.Values,
                entry => string.Equals(entry.OutputPath, staleRenderOutputPath, StringComparison.Ordinal));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_PublishDotFilesTrue_DoesNotRenderSensitiveStaticHtml()
    {
        var root = CreateRouteConflictSite();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(
                Path.Combine(root, "static", ".env.local.html"),
                "<main>SECRET_VALUE</main>");
            var config = CreateRouteConflictConfig();
            config = config with
            {
                Build = config.Build with { PublishDotFiles = true }
            };

            await new SiteEngine(new TestLogger()).BuildAsync(
                config,
                root,
                new ConfigOverrides { Incremental = true },
                CancellationToken.None);

            Assert.False(File.Exists(Path.Combine(root, "dist", ".env.local", "index.html")));
            Assert.False(File.Exists(Path.Combine(root, "dist", ".env.local.html")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ChildThemeAssetsOverrideParentThemeAssets()
    {
        var root = CreateThemeInheritanceSite(createChildAssets: true, createChildStatic: false);
        try
        {
            File.WriteAllText(Path.Combine(root, "themes", "parent", "assets", "main.css"), "parent");
            File.WriteAllText(Path.Combine(root, "themes", "child", "assets", "main.css"), "child");

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(CreateThemeInheritanceConfig(), root, new ConfigOverrides(), CancellationToken.None);

            Assert.Equal("child", File.ReadAllText(Path.Combine(root, "dist", "assets", "main.css")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ChildThemeStaticOverrideParentThemeStatic()
    {
        var root = CreateThemeInheritanceSite(createChildAssets: false, createChildStatic: true);
        try
        {
            File.WriteAllText(Path.Combine(root, "themes", "parent", "static", "robots.txt"), "parent");
            File.WriteAllText(Path.Combine(root, "themes", "child", "static", "robots.txt"), "child");

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(CreateThemeInheritanceConfig(), root, new ConfigOverrides(), CancellationToken.None);

            Assert.Equal("child", File.ReadAllText(Path.Combine(root, "dist", "robots.txt")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_ParentThemeAssetsAreCopiedWhenChildHasNoAssets()
    {
        var root = CreateThemeInheritanceSite(createChildAssets: false, createChildStatic: false);
        try
        {
            File.WriteAllText(Path.Combine(root, "themes", "parent", "assets", "main.css"), "parent");

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(CreateThemeInheritanceConfig(), root, new ConfigOverrides(), CancellationToken.None);

            Assert.Equal("parent", File.ReadAllText(Path.Combine(root, "dist", "assets", "main.css")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DerivedPageContentConflict_FailsWithFailPolicy()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");

            for (var i = 1; i <= 3; i++)
            {
                File.WriteAllText(Path.Combine(root, "content", $"post{i}.md"), $$"""
                    ---
                    type: post
                    collection: post
                    markdown:
                      dir: content
                    title: Post {{i}}
                    slug: post-{{i}}
                    publishAt: 2024-06-0{{i}}T00:00:00Z
                    ---
                    # Post {{i}}
                    """);
            }

            File.WriteAllText(Path.Combine(root, "content", "conflict.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Conflict Page
                slug: conflict-page
                url: /blog/page/2/
                ---
                # Conflict
                """);

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            Pagination = new CollectionPaginationConfig { Enabled = true, PageSize = 2 }
                        },
                        ["page"] = new()
                        {
                            Permalink = "/pages/{slug}/",
                            Template = "pages/page.html"
                        }
                    }
                },
                Content = ContentConfigFactory.FromSources(
                [
                    TestContent.MarkdownSource(collection: "post", includePaths: new[] { "post1.md", "post2.md", "post3.md" }),
                    TestContent.MarkdownSource(collection: "page", includePaths: new[] { "conflict.md" })
                ],
                media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            var ex = await Assert.ThrowsAsync<ConfigException>(() =>

                new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));

            Assert.Contains("route conflict", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/blog/page/2", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_PaginationWithListTemplate_RendersBoth()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "Page: {{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "Blog List page={{ page.fields.pagination.value.page }} total={{ page.fields.pagination.value.total_pages }} {{ for item in pages }}[{{ item.title }}]{{ end }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "pagination.html"),
                "Page {{ pagination.page }} of {{ pagination.total_pages }}");

            for (var i = 1; i <= 5; i++)
            {
                File.WriteAllText(Path.Combine(root, "content", $"post{i}.md"), $$"""
                    ---
                    type: post
                    collection: post
                    markdown:
                      dir: content
                    title: Post {{i}}
                    slug: post-{{i}}
                    publishAt: 2024-06-0{{i}}T00:00:00Z
                    ---
                    # Post {{i}}
                    """);
            }

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig { Enabled = true, PageSize = 2 }
                        }
                    }
                },
                Content = TestContent.Markdown(collection: "post") with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, "dist", "blog", "index.html")));
            var listContent = File.ReadAllText(Path.Combine(root, "dist", "blog", "index.html"));
            Assert.Contains("Blog List", listContent, StringComparison.Ordinal);
            Assert.Contains("page=1 total=3", listContent, StringComparison.Ordinal);
            Assert.Contains("[Post 5][Post 4]", listContent, StringComparison.Ordinal);
            Assert.DoesNotContain("[Post 3]", listContent, StringComparison.Ordinal);

            var page2 = Path.Combine(root, "dist", "blog", "page", "2", "index.html");
            Assert.True(File.Exists(page2));
            var page2Content = File.ReadAllText(page2);
            Assert.Contains("page=2 total=3", page2Content, StringComparison.Ordinal);
            Assert.Contains("[Post 3][Post 2]", page2Content, StringComparison.Ordinal);
            Assert.DoesNotContain("[Post 5]", page2Content, StringComparison.Ordinal);

            var page3 = Path.Combine(root, "dist", "blog", "page", "3", "index.html");
            Assert.True(File.Exists(page3));
            var page3Content = File.ReadAllText(page3);
            Assert.Contains("page=3 total=3", page3Content, StringComparison.Ordinal);
            Assert.Contains("[Post 1]", page3Content, StringComparison.Ordinal);
            Assert.DoesNotContain("[Post 2]", page3Content, StringComparison.Ordinal);

            Assert.True(File.Exists(Path.Combine(root, "dist", "blog", "post-1", "index.html")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_PaginationUrlPatternAndFirstPagePolicy_RendersConfiguredRoutes()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "Page: {{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "List page={{ page.fields.pagination.value.page }} {{ for item in pages }}[{{ item.title }}]{{ end }}");

            for (var i = 1; i <= 3; i++)
            {
                File.WriteAllText(Path.Combine(root, "content", $"post{i}.md"), $$"""
                    ---
                    type: post
                    collection: post
                    title: Post {{i}}
                    slug: post-{{i}}
                    publishAt: 2024-06-0{{i}}T00:00:00Z
                    ---
                    # Post {{i}}
                    """);
            }

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig
                            {
                                Enabled = true,
                                PageSize = 2,
                                UrlPattern = "p/{page}/",
                                FirstPageUsesListRoute = false
                            }
                        }
                    }
                },
                Content = TestContent.Markdown(collection: "post") with
                {
                    Media = new MediaConfig { DownloadToLocal = false }
                },
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.False(File.Exists(Path.Combine(root, "dist", "blog", "index.html")));

            var page1 = Path.Combine(root, "dist", "blog", "p", "1", "index.html");
            Assert.True(File.Exists(page1));
            var page1Content = File.ReadAllText(page1);
            Assert.Contains("page=1", page1Content, StringComparison.Ordinal);
            Assert.Contains("[Post 3][Post 2]", page1Content, StringComparison.Ordinal);

            var page2 = Path.Combine(root, "dist", "blog", "p", "2", "index.html");
            Assert.True(File.Exists(page2));
            var page2Content = File.ReadAllText(page2);
            Assert.Contains("page=2", page2Content, StringComparison.Ordinal);
            Assert.Contains("[Post 1]", page2Content, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_MultiplePaginatedCollections_RendersAllCollectionPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "posts"));
            Directory.CreateDirectory(Path.Combine(root, "companies"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company.html"), "{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "Page: {{ page.title }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"),
                "{{ page.url }} page={{ page.fields.pagination.value.page }} {{ for item in pages }}[{{ item.title }}]{{ end }}");

            for (var i = 1; i <= 3; i++)
            {
                File.WriteAllText(Path.Combine(root, "posts", $"post{i}.md"), $$"""
                    ---
                    type: post
                    collection: post
                    title: Post {{i}}
                    slug: post-{{i}}
                    publishAt: 2024-06-0{{i}}T00:00:00Z
                    ---
                    # Post {{i}}
                    """);
                File.WriteAllText(Path.Combine(root, "companies", $"company{i}.md"), $$"""
                    ---
                    type: company
                    collection: company
                    title: Company {{i}}
                    slug: company-{{i}}
                    publishAt: 2024-07-0{{i}}T00:00:00Z
                    ---
                    # Company {{i}}
                    """);
            }

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "T",
                    Url = "https://example.com",
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig
                            {
                                Enabled = true,
                                PageSize = 2
                            }
                        },
                        ["company"] = new()
                        {
                            Permalink = "/companies/{slug}/",
                            Template = "pages/company.html",
                            ListRoute = "/companies/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig
                            {
                                Enabled = true,
                                PageSize = 2,
                                UrlPattern = "p/{page}/"
                            }
                        }
                    }
                },
                Content = ContentConfigFactory.FromSources(
                    [
                        TestContent.MarkdownSource("posts", "post"),
                        TestContent.MarkdownSource("companies", "company")
                    ],
                    media: new MediaConfig { DownloadToLocal = false }),
                Build = new BuildConfig { Output = "dist", Clean = true },
                Theme = new ThemeConfig { Layouts = "layouts" }
            };

            WriteTestThemeTemplates(root);

            await new SiteEngine(new TestLogger()).BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var blogPage1Path = Path.Combine(root, "dist", "blog", "index.html");
            Assert.True(File.Exists(blogPage1Path));
            var blogPage1 = File.ReadAllText(blogPage1Path);
            Assert.Contains("/blog/ page=1", blogPage1, StringComparison.Ordinal);
            Assert.Contains("[Post 3][Post 2]", blogPage1, StringComparison.Ordinal);
            Assert.DoesNotContain("[Company", blogPage1, StringComparison.Ordinal);

            var blogPage2Path = Path.Combine(root, "dist", "blog", "page", "2", "index.html");
            Assert.True(File.Exists(blogPage2Path));
            var blogPage2 = File.ReadAllText(blogPage2Path);
            Assert.Contains("/blog/page/2/ page=2", blogPage2, StringComparison.Ordinal);
            Assert.Contains("[Post 1]", blogPage2, StringComparison.Ordinal);

            var companyPage1Path = Path.Combine(root, "dist", "companies", "index.html");
            Assert.True(File.Exists(companyPage1Path));
            var companyPage1 = File.ReadAllText(companyPage1Path);
            Assert.Contains("/companies/ page=1", companyPage1, StringComparison.Ordinal);
            Assert.Contains("[Company 3][Company 2]", companyPage1, StringComparison.Ordinal);
            Assert.DoesNotContain("[Post", companyPage1, StringComparison.Ordinal);

            var companyPage2Path = Path.Combine(root, "dist", "companies", "p", "2", "index.html");
            Assert.True(File.Exists(companyPage2Path));
            var companyPage2 = File.ReadAllText(companyPage2Path);
            Assert.Contains("/companies/p/2/ page=2", companyPage2, StringComparison.Ordinal);
            Assert.Contains("[Company 1]", companyPage2, StringComparison.Ordinal);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("<loc>https://example.com/blog/page/2/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Contains("<loc>https://example.com/companies/p/2/</loc>", sitemap, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_FilteredLists_FromSiteYaml_RendersHtmlSitemapAndSeo()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-filtered-list-integration-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content", "companies"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: filtered-list-integration
                  title: Filtered List Integration
                  url: https://example.com
                  baseUrl: /
                  collections:
                    company:
                      permalink: /companies/{slug}/
                      template: pages/company.html
                      listRoute: /companies/
                      listTemplate: pages/company-list.html
                      pagination:
                        enabled: true
                        pageSize: 2
                      filteredLists:
                        - field: country
                          operator: equals
                          value: Malaysia
                          listRoute: /companies/malaysia/
                          listTemplate: pages/company-list.html
                          pageSize: 2
                          urlPattern: page/{page}/
                  seo:
                    renderMode: inject
                content:
                  sources:
                    - type: markdown
                      name: companies
                      collection: company
                      markdown:
                        dir: content/companies
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "companies", "malaysia-one.md"), """
                ---
                type: company
                collection: company
                title: Malaysia One
                slug: malaysia-one
                country: Malaysia
                publishAt: 2026-01-01T00:00:00Z
                ---
                # Malaysia One
                """);
            File.WriteAllText(Path.Combine(root, "content", "companies", "malaysia-two.md"), """
                ---
                type: company
                collection: company
                title: Malaysia Two
                slug: malaysia-two
                country: Malaysia
                publishAt: 2026-01-02T00:00:00Z
                ---
                # Malaysia Two
                """);
            File.WriteAllText(Path.Combine(root, "content", "companies", "singapore.md"), """
                ---
                type: company
                collection: company
                title: Singapore One
                slug: singapore-one
                country: Singapore
                publishAt: 2026-01-03T00:00:00Z
                ---
                # Singapore One
                """);
            File.WriteAllText(Path.Combine(root, "content", "companies", "malaysia-three.md"), """
                ---
                type: company
                collection: company
                title: Malaysia Three
                slug: malaysia-three
                country: Malaysia
                publishAt: 2026-01-04T00:00:00Z
                ---
                # Malaysia Three
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company.html"), "{% layout \"layouts/base.html\" %}\n{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company-list.html"), """
                {% layout "layouts/base.html" %}
                url={{ page.url }} collection={{ collection.key }} filter={{ filter.field }}:{{ filter.operator }}:{{ filter.value }} page={{ pagination.page }} total={{ pagination.total_pages }} prev={{ pagination.prev_url }} next={{ pagination.next_url }} items={{ for item in items }}[{{ item.title }}|{{ item.fields.country.value }}]{{ end }} legacy={{ for item in pages }}({{ item.title }}){{ end }}
                """);

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var filteredPage1 = File.ReadAllText(Path.Combine(root, "dist", "companies", "malaysia", "index.html"));
            Assert.Contains("url=/companies/malaysia/ collection=company filter=country:equals:Malaysia page=1 total=2", filteredPage1, StringComparison.Ordinal);
            Assert.Contains("next=/companies/malaysia/page/2/", filteredPage1, StringComparison.Ordinal);
            Assert.Contains("items=[Malaysia Three|Malaysia][Malaysia Two|Malaysia]", filteredPage1, StringComparison.Ordinal);
            Assert.Contains("legacy=(Malaysia Three)(Malaysia Two)", filteredPage1, StringComparison.Ordinal);
            Assert.DoesNotContain("Singapore One", filteredPage1, StringComparison.Ordinal);
            Assert.Contains("rel=\"canonical\" href=\"https://example.com/companies/malaysia/\"", filteredPage1, StringComparison.Ordinal);
            Assert.Contains("rel=\"next\" href=\"https://example.com/companies/malaysia/page/2/\"", filteredPage1, StringComparison.Ordinal);

            var filteredPage2 = File.ReadAllText(Path.Combine(root, "dist", "companies", "malaysia", "page", "2", "index.html"));
            Assert.Contains("page=2 total=2 prev=/companies/malaysia/", filteredPage2, StringComparison.Ordinal);
            Assert.Contains("items=[Malaysia One|Malaysia]", filteredPage2, StringComparison.Ordinal);
            Assert.DoesNotContain("Malaysia Two", filteredPage2, StringComparison.Ordinal);
            Assert.DoesNotContain("Singapore One", filteredPage2, StringComparison.Ordinal);
            Assert.Contains("rel=\"canonical\" href=\"https://example.com/companies/malaysia/page/2/\"", filteredPage2, StringComparison.Ordinal);
            Assert.Contains("rel=\"prev\" href=\"https://example.com/companies/malaysia/\"", filteredPage2, StringComparison.Ordinal);
            Assert.DoesNotContain("rel=\"next\"", filteredPage2, StringComparison.Ordinal);
            var filteredBreadcrumb = ExtractJsonLdByType(filteredPage2, "BreadcrumbList");
            Assert.Equal(
                [
                    "https://example.com/companies/",
                    "https://example.com/companies/malaysia/",
                    "https://example.com/companies/malaysia/page/2/"
                ],
                filteredBreadcrumb.GetProperty("itemListElement")
                    .EnumerateArray()
                    .Select(item => item.GetProperty("item").GetString()));
            AssertBreadcrumbItemsResolveToHtmlFiles(Path.Combine(root, "dist"), filteredBreadcrumb);

            var collectionPage = File.ReadAllText(Path.Combine(root, "dist", "companies", "index.html"));
            Assert.Contains("url=/companies/ collection=company", collectionPage, StringComparison.Ordinal);
            Assert.Contains("items=[Malaysia Three|Malaysia][Singapore One|Singapore]", collectionPage, StringComparison.Ordinal);
            Assert.Contains("legacy=(Malaysia Three)(Singapore One)", collectionPage, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(root, "dist", "companies", "malaysia-one", "index.html")));

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("<loc>https://example.com/companies/malaysia/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Contains("<loc>https://example.com/companies/malaysia/page/2/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Contains("<loc>https://example.com/companies/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_I18nFilteredListRoutes_EmitMutualHreflangInHtmlAndSitemap()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-filtered-list-i18n-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "content", "companies"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: filtered-list-i18n
                  title: Filtered List I18n
                  url: https://example.com
                  baseUrl: /
                  languages: [en, zh]
                  defaultLanguage: en
                  defaultLanguageInSubdir: true
                  sitemapMode: merged
                  collections:
                    company:
                      permalink: /companies/{slug}/
                      template: pages/company.html
                      listRoute: /companies/
                      listTemplate: pages/company-list.html
                      filteredLists:
                        - field: country
                          value: Malaysia
                          listRoute: /companies/malaysia/
                          pageSize: 2
                          urlPattern: page/{page}/
                  seo:
                    renderMode: inject
                content:
                  sources:
                    - type: markdown
                      name: companies
                      collection: company
                      markdown:
                        dir: content/companies
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            foreach (var language in new[] { "en", "zh" })
            {
                for (var i = 1; i <= 3; i++)
                {
                    File.WriteAllText(Path.Combine(root, "content", "companies", $"{language}-company-{i}.md"), $$"""
                        ---
                        type: company
                        collection: company
                        title: {{language.ToUpperInvariant()}} Company {{i}}
                        slug: {{language}}-company-{{i}}
                        country: Malaysia
                        language: {{language}}
                        publishAt: 2026-02-0{{i}}T00:00:00Z
                        ---
                        # {{language.ToUpperInvariant()}} Company {{i}}
                        """);
                }
            }

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company.html"), "{% layout \"layouts/base.html\" %}\n{{ page.title }} {{ page.url }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "company-list.html"), "{% layout \"layouts/base.html\" %}\n{{ page.url }} page={{ pagination.page }} {{ for item in items }}[{{ item.title }}]{{ end }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            var enPage2 = File.ReadAllText(Path.Combine(root, "dist", "en", "companies", "malaysia", "page", "2", "index.html"));
            Assert.Contains("/companies/malaysia/page/2/ page=2 [EN Company 1]", enPage2, StringComparison.Ordinal);
            Assert.DoesNotContain("ZH Company", enPage2, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en/companies/malaysia/page/2/\"", enPage2, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"en\" href=\"https://example.com/en/companies/malaysia/page/2/\"", enPage2, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"zh\" href=\"https://example.com/zh/companies/malaysia/page/2/\"", enPage2, StringComparison.Ordinal);
            var enBreadcrumb = ExtractJsonLdByType(enPage2, "BreadcrumbList");
            Assert.All(
                enBreadcrumb.GetProperty("itemListElement").EnumerateArray(),
                item => Assert.StartsWith("https://example.com/en/", item.GetProperty("item").GetString(), StringComparison.Ordinal));
            AssertBreadcrumbItemsResolveToHtmlFiles(Path.Combine(root, "dist"), enBreadcrumb);

            var zhPage2 = File.ReadAllText(Path.Combine(root, "dist", "zh", "companies", "malaysia", "page", "2", "index.html"));
            Assert.Contains("/companies/malaysia/page/2/ page=2 [ZH Company 1]", zhPage2, StringComparison.Ordinal);
            Assert.DoesNotContain("EN Company", zhPage2, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"en\" href=\"https://example.com/en/companies/malaysia/page/2/\"", zhPage2, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"zh\" href=\"https://example.com/zh/companies/malaysia/page/2/\"", zhPage2, StringComparison.Ordinal);
            var zhBreadcrumb = ExtractJsonLdByType(zhPage2, "BreadcrumbList");
            Assert.All(
                zhBreadcrumb.GetProperty("itemListElement").EnumerateArray(),
                item => Assert.StartsWith("https://example.com/zh/", item.GetProperty("item").GetString(), StringComparison.Ordinal));
            AssertBreadcrumbItemsResolveToHtmlFiles(Path.Combine(root, "dist"), zhBreadcrumb);

            var sitemap = File.ReadAllText(Path.Combine(root, "dist", "sitemap.xml"));
            Assert.Contains("<loc>https://example.com/en/companies/malaysia/page/2/</loc>", sitemap, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"x-default\" href=\"https://example.com/en/companies/malaysia/page/2/\"", sitemap, StringComparison.Ordinal);
            Assert.Contains("hreflang=\"zh\" href=\"https://example.com/zh/companies/malaysia/page/2/\"", sitemap, StringComparison.Ordinal);
            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_DefaultLanguageFilter_OrphanContentNotInDefaultOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-i18n-orphan-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: i18n-orphan
                  title: I18n Orphan
                  url: https://example.com
                  baseUrl: /
                  languages: [en, zh]
                  defaultLanguage: en
                  defaultLanguageInSubdir: true
                  sitemapMode: merged
                  search:
                    mode: merged
                  collections:
                    page:
                      permalink: /pages/{slug}/
                      template: pages/page.html
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "about.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: About
                slug: about
                language: en
                i18nKey: about
                ---
                # About
                """);
            File.WriteAllText(Path.Combine(root, "content", "about.zh.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: 关于
                slug: guanyu
                language: zh
                i18nKey: about
                ---
                # 关于
                """);
            File.WriteAllText(Path.Combine(root, "content", "solo.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Solo
                slug: solo
                language: en
                ---
                # Solo
                """);
            // zh-only orphan content — no i18nKey, only zh language
            File.WriteAllText(Path.Combine(root, "content", "orphan.zh.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: 孤儿
                slug: orphan
                language: zh
                ---
                # 孤儿
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            // en output should contain about, solo — NOT orphan (zh-only)
            var enPagesDir = Path.Combine(root, "dist", "en", "pages");
            Assert.True(Directory.Exists(enPagesDir), "en output directory should exist");
            Assert.True(Directory.Exists(Path.Combine(enPagesDir, "about")), "about (en) should exist in en output");
            Assert.True(Directory.Exists(Path.Combine(enPagesDir, "solo")), "solo (en) should exist in en output");
            Assert.False(Directory.Exists(Path.Combine(enPagesDir, "orphan")), "orphan (zh-only) should NOT exist in en output");

            // zh output should contain about (zh variant) and orphan — NOT solo (en-only)
            var zhPagesDir = Path.Combine(root, "dist", "zh", "pages");
            Assert.True(Directory.Exists(zhPagesDir), "zh output directory should exist");
            Assert.True(Directory.Exists(Path.Combine(zhPagesDir, "guanyu")), "guanyu (zh) should exist in zh output");
            Assert.True(Directory.Exists(Path.Combine(zhPagesDir, "orphan")), "orphan (zh) should exist in zh output");
            Assert.False(Directory.Exists(Path.Combine(zhPagesDir, "solo")), "solo (en-only) should NOT exist in zh output");

            // Merged sitemap should include all indexable routes
            var sitemapPath = Path.Combine(root, "dist", "sitemap.xml");
            Assert.True(File.Exists(sitemapPath), "merged sitemap should exist");
            var sitemap = File.ReadAllText(sitemapPath);
            Assert.Contains("hreflang=\"en\"", sitemap);
            Assert.Contains("hreflang=\"zh\"", sitemap);

            // Merged search index should exist
            var searchPath = Path.Combine(root, "dist", "search.json");
            Assert.True(File.Exists(searchPath), "merged search index should exist");

            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SearchMergedI18n_NoLanguageCrossContamination()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-search-i18n-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: i18n-search
                  title: I18n Search
                  url: https://example.com
                  baseUrl: /
                  languages: [en, zh]
                  defaultLanguage: en
                  defaultLanguageInSubdir: true
                  sitemapMode: merged
                  search:
                    mode: merged
                  collections:
                    page:
                      permalink: /pages/{slug}/
                      template: pages/page.html
                content:
                  sources:
                    - type: markdown
                      name: page
                      collection: page
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);
            File.WriteAllText(Path.Combine(root, "content", "alpha.en.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: Alpha
                slug: alpha
                language: en
                i18nKey: alpha
                ---
                # Alpha EN
                """);
            File.WriteAllText(Path.Combine(root, "content", "alpha.zh.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: 阿尔法
                slug: a-er-fa
                language: zh
                i18nKey: alpha
                ---
                # 阿尔法 ZH
                """);
            // zh-only content
            File.WriteAllText(Path.Combine(root, "content", "beta.zh.md"), """
                ---
                type: page
                collection: page
                markdown:
                  dir: content
                title: 贝塔
                slug: beta
                language: zh
                ---
                # 贝塔 ZH
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var logger = new TestLogger();
            var engine = new SiteEngine(logger);
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            // Verify en output
            var enPagesDir = Path.Combine(root, "dist", "en", "pages");
            Assert.True(Directory.Exists(Path.Combine(enPagesDir, "alpha")), "alpha (en) should exist in en output");
            Assert.False(Directory.Exists(Path.Combine(enPagesDir, "a-er-fa")), "a-er-fa (zh variant) should NOT exist in en output");
            Assert.False(Directory.Exists(Path.Combine(enPagesDir, "beta")), "beta (zh-only) should NOT exist in en output");

            // Verify zh output
            var zhPagesDir = Path.Combine(root, "dist", "zh", "pages");
            Assert.True(Directory.Exists(Path.Combine(zhPagesDir, "a-er-fa")), "a-er-fa (zh) should exist in zh output");
            Assert.True(Directory.Exists(Path.Combine(zhPagesDir, "beta")), "beta (zh) should exist in zh output");
            Assert.False(Directory.Exists(Path.Combine(zhPagesDir, "alpha")), "alpha (en) should NOT exist in zh output");

            // Merged search index should contain all pages from both languages
            var searchPath = Path.Combine(root, "dist", "search.json");
            Assert.True(File.Exists(searchPath), "merged search index should exist");
            using var doc = JsonDocument.Parse(File.ReadAllText(searchPath));
            var entries = doc.RootElement.EnumerateArray().ToArray();
            Assert.Contains(entries, e => e.GetProperty("url").GetString() == "/en/pages/alpha/");
            Assert.Contains(entries, e => e.GetProperty("url").GetString() == "/zh/pages/a-er-fa/");
            Assert.Contains(entries, e => e.GetProperty("url").GetString() == "/zh/pages/beta/");
            Assert.DoesNotContain(entries, e => e.GetProperty("url").GetString() == "/en/pages/beta/");

            // Merged sitemap should contain all routes
            var sitemapPath = Path.Combine(root, "dist", "sitemap.xml");
            Assert.True(File.Exists(sitemapPath), "merged sitemap should exist");

            Assert.Empty(logger.Errors);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_PaginationI18n_EachLanguageHasOnlyItsOwnContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-pagination-i18n-test", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "layouts"));
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));

            File.WriteAllText(Path.Combine(root, "site.yaml"), """
                site:
                  name: pagination-i18n
                  title: Pagination I18n
                  url: https://example.com
                  baseUrl: /
                  languages: [en, zh]
                  defaultLanguage: en
                  defaultLanguageInSubdir: true
                content:
                  sources:
                    - type: markdown
                      name: post
                      collection: post
                      markdown:
                        dir: content
                  media:
                    downloadToLocal: false
                build:
                  output: dist
                theme:
                  layouts: layouts
                """);

            File.WriteAllText(Path.Combine(root, "content", "a.en.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Alpha
                slug: a
                language: en
                publishAt: 2024-01-01T00:00:00Z
                ---
                # Alpha EN
                """);
            File.WriteAllText(Path.Combine(root, "content", "b.en.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: Beta
                slug: b
                language: en
                publishAt: 2024-02-01T00:00:00Z
                ---
                # Beta EN
                """);
            File.WriteAllText(Path.Combine(root, "content", "c.zh.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: 查理
                slug: c
                language: zh
                publishAt: 2024-01-15T00:00:00Z
                ---
                # 查理 ZH
                """);
            File.WriteAllText(Path.Combine(root, "content", "d.zh.md"), """
                ---
                type: post
                collection: post
                markdown:
                  dir: content
                title: 德尔塔
                slug: d
                language: zh
                publishAt: 2024-02-15T00:00:00Z
                ---
                # 德尔塔 ZH
                """);

            File.WriteAllText(Path.Combine(root, "layouts", "layouts", "base.html"), """
                <!DOCTYPE html><html><head><title>{{ page.title }}</title></head><body>{{ content }}</body></html>
                """);
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{% layout \"layouts/base.html\" %}\n{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "{% layout \"layouts/base.html\" %}\nIndex");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "{% layout \"layouts/base.html\" %}\nList");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "pagination.html"),
                "{% layout \"layouts/base.html\" %}\nPage {{ pagination.page }}");

            var config = ConfigLoader.Load(Path.Combine(root, "site.yaml"));
            var configWithPagination = config with
            {
                Site = config.Site with
                {
                    Collections = new Dictionary<string, CollectionConfig>
                    {
                        ["post"] = new()
                        {
                            Permalink = "/blog/{slug}/",
                            Template = "pages/post.html",
                            ListRoute = "/blog/",
                            ListTemplate = "pages/list.html",
                            Pagination = new CollectionPaginationConfig { Enabled = true, PageSize = 1 }
                        }
                    }
                }
            };

            var engine = new SiteEngine(new TestLogger());
            WriteTestThemeTemplates(root);
            await engine.BuildAsync(configWithPagination, root, new ConfigOverrides(), CancellationToken.None);

            // en pagination page 2 should exist (2 en posts with pageSize 1)
            var enPage2 = Path.Combine(root, "dist", "en", "blog", "page", "2", "index.html");
            Assert.True(File.Exists(enPage2), "en pagination page 2 should exist");

            // zh pagination page 2 should exist (2 zh posts with pageSize 1)
            var zhPage2 = Path.Combine(root, "dist", "zh", "blog", "page", "2", "index.html");
            Assert.True(File.Exists(zhPage2), "zh pagination page 2 should exist");

            // en pagination page 3 should NOT exist (only 2 en posts)
            var enPage3 = Path.Combine(root, "dist", "en", "blog", "page", "3", "index.html");
            Assert.False(File.Exists(enPage3), "en pagination page 3 should NOT exist");

            // zh pagination page 3 should NOT exist (only 2 zh posts)
            var zhPage3 = Path.Combine(root, "dist", "zh", "blog", "page", "3", "index.html");
            Assert.False(File.Exists(zhPage3), "zh pagination page 3 should NOT exist");

            // en posts exist in en output
            Assert.True(File.Exists(Path.Combine(root, "dist", "en", "blog", "a", "index.html")), "en post a should exist");
            Assert.True(File.Exists(Path.Combine(root, "dist", "en", "blog", "b", "index.html")), "en post b should exist");

            // zh posts exist in zh output
            Assert.True(File.Exists(Path.Combine(root, "dist", "zh", "blog", "c", "index.html")), "zh post c should exist");
            Assert.True(File.Exists(Path.Combine(root, "dist", "zh", "blog", "d", "index.html")), "zh post d should exist");

            // en posts do NOT leak into zh output
            Assert.False(File.Exists(Path.Combine(root, "dist", "zh", "blog", "a", "index.html")), "en post a should NOT be in zh output");
            Assert.False(File.Exists(Path.Combine(root, "dist", "zh", "blog", "b", "index.html")), "en post b should NOT be in zh output");

            // zh posts do NOT leak into en output
            Assert.False(File.Exists(Path.Combine(root, "dist", "en", "blog", "c", "index.html")), "zh post c should NOT be in en output");
            Assert.False(File.Exists(Path.Combine(root, "dist", "en", "blog", "d", "index.html")), "zh post d should NOT be in en output");
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_SameEngineReloadsSearchSnippetCapabilityManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-integration-template-capabilities", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.content }}");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
            WriteTestThemeTemplates(root);

            var fields = ContentFieldReader.ToFieldMap(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "post",
                ["collection"] = "post",
                ["summary"] = "Updated capability summary"
            });
            var item = new RawContentDocument(
                Id: "post-1",
                Title: "Post",
                Slug: "post",
                PublishAt: new DateTimeOffset(2024, 01, 01, 0, 0, 0, TimeSpan.Zero),
                Body: new RawBody(BodyKey: "post-1"),
                Properties: RawContentValue.FromFields(fields),
                Source: new ContentSourceInfo("test", ExternalId: "post-1"),
                CustomFields: fields);
            var loadResult = new RawContentLoadResult(
                [item],
                new DictionaryContentBodyStore(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["post-1"] = "<p>Body text</p>"
                }));
            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "test-site",
                    Title = "Test Site",
                    BaseUrl = "/",
                    Languages = ["en"],
                    Collections = TestCollections()
                },
                Content = TestContent.Markdown(collection: "post"),
                Build = new BuildConfig { Output = "dist", Clean = true }
            };
            var manifestPath = Path.Combine(root, "layouts", "bukit.templates.yaml");
            var engine = new SiteEngine(
                new TestLogger(),
                new StaticContentProviderFactory(loadResult),
                new DefaultSearchIndexBuilder());

            WriteSearchSnippetManifest(manifestPath, false);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            using (var initial = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "dist", "search.json"))))
            {
                var initialPost = initial.RootElement.EnumerateArray()
                    .Single(entry => entry.GetProperty("title").GetString() == "Post");
                Assert.False(initialPost.TryGetProperty("snippet", out _));
            }

            WriteSearchSnippetManifest(manifestPath, true);
            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
            using var updated = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "dist", "search.json")));
            var updatedPost = updated.RootElement.EnumerateArray()
                .Single(entry => entry.GetProperty("title").GetString() == "Post");
            Assert.Equal("Updated capability summary", updatedPost.GetProperty("snippet").GetString());
        }
        finally
        {
            CleanupDir(root);
        }

        static void WriteSearchSnippetManifest(string path, bool enabled)
        {
            File.WriteAllText(path, $"""
                templates:
                  pages/search.html:
                    capabilities:
                      supports_search_snippets: {enabled.ToString().ToLowerInvariant()}
                """);
        }
    }

    [Fact]
    public async Task BuildAsync_BuildReportCountsRealWarningAndResetsBetweenBuilds()
    {
        var (root, config) = CreateBuildReportHealthSite();

        try
        {
            var outputDir = Path.Combine(root, "dist");
            Directory.CreateDirectory(outputDir);
            File.WriteAllText(Path.Combine(outputDir, ".bukit-output-marker"), "bukit-output\n");
            File.WriteAllText(
                Path.Combine(outputDir, ".bukit-build-state.json"),
                "{\"status\":\"started\"}");

            var logger = new TestLogger();
            var engine = CreateEmptySiteEngine(logger);

            var first = await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.Contains(logger.Warnings, message => message.Contains("previousIncomplete=true", StringComparison.Ordinal));
            Assert.Equal(logger.Warnings.Count, first.Summary.WarningCount);
            Assert.Equal(logger.Errors.Count, first.Summary.ErrorCount);
            Assert.True(first.Summary.WarningCount > 0);
            AssertBuildReportCounts(outputDir, first.Summary.WarningCount, first.Summary.ErrorCount);

            var warningsBeforeSecondBuild = logger.Warnings.Count;
            var errorsBeforeSecondBuild = logger.Errors.Count;
            var second = await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            Assert.Equal(warningsBeforeSecondBuild, logger.Warnings.Count);
            Assert.Equal(errorsBeforeSecondBuild, logger.Errors.Count);
            Assert.Equal(0, second.Summary.WarningCount);
            Assert.Equal(0, second.Summary.ErrorCount);
            Assert.Equal(first.GeneratedFiles, second.GeneratedFiles);
            AssertBuildReportCounts(outputDir, 0, 0);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_BuildReportKeepsZeroCountsWhenNoDiagnosticsAreEmitted()
    {
        var (root, config) = CreateBuildReportHealthSite();

        try
        {
            var logger = new TestLogger();
            var result = await CreateEmptySiteEngine(logger).BuildAsync(
                config,
                root,
                new ConfigOverrides(),
                CancellationToken.None);

            Assert.Empty(logger.Warnings);
            Assert.Empty(logger.Errors);
            Assert.Equal(0, result.Summary.WarningCount);
            Assert.Equal(0, result.Summary.ErrorCount);
            AssertBuildReportCounts(Path.Combine(root, "dist"), 0, 0);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_MultiLanguageBuildAggregatesConcurrentVariantWarnings()
    {
        var (root, config) = CreateBuildReportHealthSite(multiLanguage: true, addStaticHtml: true);

        try
        {
            var result = await CreateEmptySiteEngine(new TestLogger()).BuildAsync(
                config,
                root,
                new ConfigOverrides(),
                CancellationToken.None);

            Assert.Equal(2, result.Summary.WarningCount);
            Assert.Equal(0, result.Summary.ErrorCount);
            AssertBuildReportCounts(Path.Combine(root, "dist"), 2, 0);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_GeneratedFilesMatchStablePublicOutputInventory()
    {
        var (root, config) = CreateBuildReportHealthSite();
        var outside = Path.Combine(Path.GetTempPath(), "bukit-build-report-health-outside", Guid.NewGuid().ToString("N"));

        try
        {
            var outputDir = Path.Combine(root, "dist");
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outputDir, "existing-public.txt"), "public");
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");

            try
            {
                File.CreateSymbolicLink(
                    Path.Combine(outputDir, "linked-secret.txt"),
                    Path.Combine(outside, "secret.txt"));
                Directory.CreateSymbolicLink(
                    Path.Combine(outputDir, "linked-outside"),
                    outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                throw SkipException.ForSkip($"Symbolic links are unavailable: {ex.GetType().Name}");
            }

            var result = await CreateEmptySiteEngine(new TestLogger()).BuildAsync(
                config,
                root,
                new ConfigOverrides(),
                CancellationToken.None);

            var expected = EnumeratePublicOutputFiles(outputDir);
            Assert.NotEmpty(expected);
            Assert.Contains("existing-public.txt", expected);
            Assert.DoesNotContain(expected, path => path.Contains("linked-", StringComparison.Ordinal));
            Assert.Equal(expected, result.GeneratedFiles);
            Assert.Equal(
                result.GeneratedFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal),
                result.GeneratedFiles);

            using var report = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(outputDir, ".bukit", "build-report.json")));
            var reported = report.RootElement.GetProperty("generatedFiles").EnumerateArray()
                .Select(item => Assert.IsType<string>(item.GetString()))
                .ToArray();
            Assert.Equal(expected, reported);
        }
        finally
        {
            CleanupDir(root);
            CleanupDir(outside);
        }
    }

    [Fact]
    public async Task BuildAsync_CancellationDoesNotWritePartialBuildReport()
    {
        var (root, config) = CreateBuildReportHealthSite();

        try
        {
            var providerFactory = new BlockingContentProviderFactory();
            var engine = new SiteEngine(
                new TestLogger(),
                providerFactory,
                new DefaultSearchIndexBuilder());
            using var cancellation = new CancellationTokenSource();

            var build = engine.BuildAsync(config, root, new ConfigOverrides(), cancellation.Token);
            await providerFactory.Provider.Started.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await build);
            Assert.False(File.Exists(Path.Combine(root, "dist", ".bukit", "build-report.json")));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static SiteEngine CreateEmptySiteEngine(ILogger logger)
        => new(
            logger,
            new StaticContentProviderFactory(new RawContentLoadResult([], EmptyContentBodyStore.Instance)),
            new DefaultSearchIndexBuilder());

    [Theory]
    [InlineData("strict", false)]
    [InlineData("warn", true)]
    public async Task BuildAsync_EscapedJsonIdentifier_StrictBlocksAndWarnCompletesWithFailedReport(string mode, bool expectCommit)
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, config) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "privacy-integration-token");
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(
                Path.Combine(root, "static", "escaped.json"),
                $$"""{"reference":"39bf\u006139a-5013-81ae-9516-fbd448f3bd47"}""");
            config = config with
            {
                Content = ContentConfigFactory.FromSources([TestContent.MarkdownSource(), TestContent.NotionSource(notionId, name: "notion-pages")]),
                Build = config.Build with
                {
                    Clean = mode == "warn",
                    Report = new BuildReportConfig { Enabled = true, SecurityFailMode = mode }
                }
            };

            var fields = new Dictionary<string, ContentField>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = new ContentField("text", "Notion Page"),
                ["slug"] = new ContentField("text", "notion-page"),
                ["type"] = new ContentField("text", "page"),
                ["collection"] = new ContentField("text", "page"),
                ["source"] = new ContentField("text", "notion"),
                ["notionPageId"] = new ContentField("text", notionId),
                ["language"] = new ContentField("text", "en")
            };
            var document = new RawContentDocument(
                Id: notionId,
                Title: "Notion Page",
                Slug: "notion-page",
                PublishAt: DateTimeOffset.UtcNow,
                Body: new RawBody(BodyKey: notionId),
                Properties: RawContentValue.FromFields(fields),
                Source: new ContentSourceInfo("notion", notionId, notionId, "loaded"),
                CustomFields: fields);
            var load = new RawContentLoadResult([document], new DictionaryContentBodyStore(new Dictionary<string, string> { [notionId] = "<p>body</p>" }));

            if (!expectCommit)
            {
                var outputDir = Path.Combine(root, "dist");
                Directory.CreateDirectory(outputDir);
                File.WriteAllText(Path.Combine(outputDir, ".bukit-output-marker"), "bukit-output\n");
                File.WriteAllText(Path.Combine(outputDir, "sentinel.txt"), "old output");
            }

            var engine = new SiteEngine(new TestLogger(), new StaticContentProviderFactory(load), new DefaultSearchIndexBuilder());
            WriteTestThemeTemplates(root);

            if (expectCommit)
            {
                await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);
                using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "dist", ".bukit", "security-report.json")));
                Assert.Equal("failed", report.RootElement.GetProperty("checks").GetProperty("publicOutputPrivacy").GetProperty("status").GetString());
                Assert.True(File.Exists(Path.Combine(root, "dist", "escaped.json")));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None));
                Assert.Equal("old output", File.ReadAllText(Path.Combine(root, "dist", "sentinel.txt")));
                Assert.False(File.Exists(Path.Combine(root, "dist", "escaped.json")));
                Assert.False(File.Exists(Path.Combine(root, "dist", ".bukit", "security-report.json")));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_IncompletePrivacyScan_StrictBlocksWithoutTouchingOutputCacheOrManifest()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, config) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "privacy-integration-token");
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(Path.Combine(root, "static", "undecodable.json"), "{\"\\uD800\":\"x\"}");
            config = config with
            {
                Content = ContentConfigFactory.FromSources([TestContent.MarkdownSource(), TestContent.NotionSource(notionId, name: "notion-pages")]),
                Build = config.Build with
                {
                    Clean = false,
                    Report = new BuildReportConfig { Enabled = true, SecurityFailMode = "strict" }
                }
            };
            var fields = new Dictionary<string, ContentField>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = new ContentField("text", "Notion Page"),
                ["slug"] = new ContentField("text", "notion-page"),
                ["type"] = new ContentField("text", "page"),
                ["collection"] = new ContentField("text", "page"),
                ["source"] = new ContentField("text", "notion"),
                ["notionPageId"] = new ContentField("text", notionId),
                ["language"] = new ContentField("text", "en")
            };
            var document = new RawContentDocument(
                Id: notionId, Title: "Notion Page", Slug: "notion-page", PublishAt: DateTimeOffset.UtcNow,
                Body: new RawBody(BodyKey: notionId), Properties: RawContentValue.FromFields(fields),
                Source: new ContentSourceInfo("notion", notionId, notionId, "loaded"), CustomFields: fields);
            var load = new RawContentLoadResult([document],
                new DictionaryContentBodyStore(new Dictionary<string, string> { [notionId] = "<p>body</p>" }));

            var outputDir = Path.Combine(root, "dist");
            Directory.CreateDirectory(outputDir);
            File.WriteAllText(Path.Combine(outputDir, ".bukit-output-marker"), "bukit-output\n");
            File.WriteAllText(Path.Combine(outputDir, "sentinel.txt"), "old output");
            var cacheDir = Path.Combine(root, ".cache");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(cacheDir, "build-manifest.json"), "old-manifest");
            var outputBefore = HashTree(outputDir);
            var cacheBefore = HashTree(cacheDir);

            var engine = new SiteEngine(new TestLogger(), new StaticContentProviderFactory(load), new DefaultSearchIndexBuilder());
            WriteTestThemeTemplates(root);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.BuildAsync(config, root, new ConfigOverrides { Clean = false }, CancellationToken.None));

            Assert.Equal(outputBefore, HashTree(outputDir));
            Assert.Equal(cacheBefore, HashTree(cacheDir));
            Assert.Equal("old output", File.ReadAllText(Path.Combine(outputDir, "sentinel.txt")));
            Assert.Equal("old-manifest", File.ReadAllText(Path.Combine(cacheDir, "build-manifest.json")));
            Assert.False(File.Exists(Path.Combine(outputDir, ".bukit", "security-report.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    [Theory]
    [InlineData("{\"a\":")]
    [InlineData("{\"\\uD800\":\"x\"}")]
    [InlineData("{\"x\":\"\\uD800\"}")]
    public async Task BuildAsync_IncompletePrivacyScan_FailsSecurityReportWithoutUnclassifiedException(string malformedOrUndecodableJson)
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, config) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "privacy-integration-token");
            Directory.CreateDirectory(Path.Combine(root, "static"));
            File.WriteAllText(Path.Combine(root, "static", "invalid.json"), malformedOrUndecodableJson);
            config = config with
            {
                Content = ContentConfigFactory.FromSources([TestContent.MarkdownSource(), TestContent.NotionSource(notionId, name: "notion-pages")]),
                Build = config.Build with
                {
                    Clean = true,
                    Report = new BuildReportConfig { Enabled = true, SecurityFailMode = "warn" }
                }
            };
            var fields = new Dictionary<string, ContentField>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = new ContentField("text", "Notion Page"),
                ["slug"] = new ContentField("text", "notion-page"),
                ["type"] = new ContentField("text", "page"),
                ["collection"] = new ContentField("text", "page"),
                ["source"] = new ContentField("text", "notion"),
                ["notionPageId"] = new ContentField("text", notionId),
                ["language"] = new ContentField("text", "en")
            };
            var document = new RawContentDocument(
                Id: notionId,
                Title: "Notion Page",
                Slug: "notion-page",
                PublishAt: DateTimeOffset.UtcNow,
                Body: new RawBody(BodyKey: notionId),
                Properties: RawContentValue.FromFields(fields),
                Source: new ContentSourceInfo("notion", notionId, notionId, "loaded"),
                CustomFields: fields);
            var load = new RawContentLoadResult([document], new DictionaryContentBodyStore(new Dictionary<string, string> { [notionId] = "<p>body</p>" }));
            var engine = new SiteEngine(new TestLogger(), new StaticContentProviderFactory(load), new DefaultSearchIndexBuilder());
            WriteTestThemeTemplates(root);

            await engine.BuildAsync(config, root, new ConfigOverrides(), CancellationToken.None);

            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "dist", ".bukit", "security-report.json")));
            Assert.Equal("failed", report.RootElement.GetProperty("checks").GetProperty("publicOutputPrivacy").GetProperty("status").GetString());
            var errors = report.RootElement.GetProperty("errors").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Assert.Contains(errors, error => error.Contains("unable to complete", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(errors, error => error.Contains(notionId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_MarkdownBodyChangedBetweenMetadataAndBody_FailsBeforeCommitAndKeepsOldOutput()
    {
        var (root, config) = CreateBuildReportHealthSite();
        var contentFile = Path.Combine(root, "content", "changing.md");
        Directory.CreateDirectory(Path.GetDirectoryName(contentFile)!);
        const string versionA = "---\ntitle: Changing\ncollection: page\n---\n# Version A\n\noriginal body";
        File.WriteAllText(contentFile, versionA);
        config = config with { Build = config.Build with { Clean = false } };
        try
        {
            var contentDir = Path.Combine(root, "content");
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "<html><body>{{ page.content }}</body></html>");
            WriteTestThemeTemplates(root);
            var firstEngine = new SiteEngine(new TestLogger(),
                new SingleProviderFactory(new MarkdownFolderProvider(new MarkdownFolderProviderOptions(contentDir))),
                new DefaultSearchIndexBuilder());

            await firstEngine.BuildAsync(config, root, new ConfigOverrides { Clean = true, Incremental = true });
            var outputHash = HashTree(Path.Combine(root, "dist"));
            var cacheHash = HashTree(Path.Combine(root, ".cache"));
            Assert.Contains("Version A", File.ReadAllText(Path.Combine(root, "dist", "pages", "changing", "index.html")), StringComparison.Ordinal);

            var secondEngine = new SiteEngine(new TestLogger(),
                new SingleProviderFactory(new SwappingProvider(
                    new MarkdownFolderProvider(new MarkdownFolderProviderOptions(contentDir)),
                    contentFile,
                    "---\ntitle: Changing\ncollection: page\n---\n# Version B\n\nchanged body")),
                new DefaultSearchIndexBuilder());

            // Force this build to render (template change) so the delayed body is read
            // while incremental mode is enabled.
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"),
                "<html><body><article>{{ page.content }}</article></body></html>");

            await Assert.ThrowsAsync<ContentException>(() =>
                secondEngine.BuildAsync(config, root, new ConfigOverrides { Clean = false, Incremental = true }));

            Assert.Equal(outputHash, HashTree(Path.Combine(root, "dist")));
            Assert.Equal(cacheHash, HashTree(Path.Combine(root, ".cache")));
            Assert.DoesNotContain("Version B", File.ReadAllText(Path.Combine(root, "dist", "pages", "changing", "index.html")), StringComparison.Ordinal);

            File.WriteAllText(contentFile, versionA);
            var restored = new SiteEngine(new TestLogger(),
                new SingleProviderFactory(new MarkdownFolderProvider(new MarkdownFolderProviderOptions(contentDir))),
                new DefaultSearchIndexBuilder());
            var restoredResult = await restored.BuildAsync(config, root, new ConfigOverrides { Clean = false, Incremental = true });
            Assert.Contains("Version A", File.ReadAllText(Path.Combine(root, "dist", "pages", "changing", "index.html")), StringComparison.Ordinal);
            var stable = await restored.BuildAsync(config, root, new ConfigOverrides { Clean = false, Incremental = true });
            Assert.True(stable.Incremental.CacheHitCount >= 1);
            Assert.Contains("Version A", File.ReadAllText(Path.Combine(root, "dist", "pages", "changing", "index.html")), StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task BuildAsync_NotionRenderContentModeSwitch_InvalidatesThenReusesInBothDirections()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, baseConfig) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "inc-09-token");
            var config = baseConfig with
            {
                Content = TestContent.Notion(notionId) with { Media = new MediaConfig { DownloadToLocal = false } },
                Build = baseConfig.Build with { Clean = true, Report = new BuildReportConfig { Enabled = false } }
            };
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "<html><body>{{ page.content }}</body></html>");
            WriteTestThemeTemplates(root);
            var pagePath = Path.Combine(root, "dist", "pages", "notion-page", "index.html");

            NotionContentSource CreateSource(bool renderContent)
            {
                var options = new NotionContentSourceOptions
                {
                    DatabaseId = "db-inc-09",
                    Token = "token",
                    FilterType = "none",
                    FieldPolicyMode = "all",
                    RenderContent = renderContent,
                    RenderConcurrency = 2,
                    MaxRps = 1000,
                    MaxRetries = 0
                };
                return new NotionContentSource(options, logger: null,
                    () => new NotionContentClient(options, new IncrementalNotionHandler(), static (_, _) => Task.CompletedTask));
            }

            var pageRenders = new List<int>();
            async Task<BuildResult> BuildAsync(bool renderContent, bool clean)
            {
                var counter = new CountingPageRenderer(new ScribanTemplateRendererAdapter(Path.Combine(root, "layouts")), "/pages/notion-page/");
                var engine = new SiteEngine(new TestLogger(), new SingleProviderFactory(CreateSource(renderContent)),
                    new DefaultSearchIndexBuilder(), _ => counter);
                var built = await engine.BuildAsync(config, root, new ConfigOverrides { Clean = clean, Incremental = true });
                pageRenders.Add(counter.PageRenders);
                return built;
            }

            async Task<string> BuildFullHtmlAsync(bool renderContent, string relativePath = "pages/notion-page/index.html")
            {
                var (fullRoot, fullBase) = CreateBuildReportHealthSite();
                try
                {
                    var fullConfig = fullBase with
                    {
                        Content = TestContent.Notion(notionId) with { Media = new MediaConfig { DownloadToLocal = false } },
                        Build = fullBase.Build with { Clean = true, Report = new BuildReportConfig { Enabled = false } }
                    };
                    File.WriteAllText(Path.Combine(fullRoot, "layouts", "pages", "page.html"), "<html><body>{{ page.content }}</body></html>");
                    WriteTestThemeTemplates(fullRoot);
                    var engine = new SiteEngine(new TestLogger(), new SingleProviderFactory(CreateSource(renderContent)), new DefaultSearchIndexBuilder());
                    await engine.BuildAsync(fullConfig, fullRoot, new ConfigOverrides { Clean = true, Incremental = false });
                    return File.ReadAllText(Path.Combine(fullRoot, "dist", relativePath));
                }
                finally
                {
                    CleanupDir(fullRoot);
                }
            }

            var first = await BuildAsync(renderContent: true, clean: true);
            Assert.Equal(0, first.Incremental.CacheHitCount);
            Assert.Equal(1, pageRenders[^1]);
            Assert.Contains("Notion body", File.ReadAllText(pagePath), StringComparison.Ordinal);

            var disabled = await BuildAsync(renderContent: false, clean: false);
            // The blog list reads no collection that depends on the content mode, so it may be reused;
            // its HTML must still match a full build.
            Assert.True(disabled.Incremental.CacheHitCount <= 1);
            Assert.Equal(1, pageRenders[^1]);
            Assert.DoesNotContain("Notion body", File.ReadAllText(pagePath), StringComparison.Ordinal);
            Assert.Equal(await BuildFullHtmlAsync(false, "blog/index.html"), File.ReadAllText(Path.Combine(root, "dist", "blog", "index.html")));

            var stableDisabled = await BuildAsync(renderContent: false, clean: false);
            Assert.True(stableDisabled.Incremental.CacheHitCount >= 1);
            Assert.Equal(0, pageRenders[^1]);
            var disabledHtml = File.ReadAllText(pagePath);
            Assert.DoesNotContain("Notion body", disabledHtml, StringComparison.Ordinal);
            Assert.Equal(await BuildFullHtmlAsync(false), disabledHtml);

            var enabled = await BuildAsync(renderContent: true, clean: false);
            Assert.True(enabled.Incremental.CacheHitCount <= 1);
            Assert.Equal(1, pageRenders[^1]);
            Assert.Contains("Notion body", File.ReadAllText(pagePath), StringComparison.Ordinal);
            Assert.Equal(await BuildFullHtmlAsync(true, "blog/index.html"), File.ReadAllText(Path.Combine(root, "dist", "blog", "index.html")));

            var stableEnabled = await BuildAsync(renderContent: true, clean: false);
            Assert.True(stableEnabled.Incremental.CacheHitCount >= 1);
            Assert.Equal(0, pageRenders[^1]);
            var enabledHtml = File.ReadAllText(pagePath);
            Assert.Contains("Notion body", enabledHtml, StringComparison.Ordinal);
            Assert.Equal(await BuildFullHtmlAsync(true), enabledHtml);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    // fix-notion-body-cache-contract: Notion records edits to the minute. A build that read
    // the database before the edit minute settled renders the page again once it settles,
    // judged by Notion's Date header even when the local clock runs ahead.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_NotionEditWithinFetchMinute_RendersAgainAfterTheMinuteSettles(bool localClockAhead)
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, baseConfig) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "minute-token");
            var config = baseConfig with
            {
                Content = TestContent.Notion(notionId) with { Media = new MediaConfig { DownloadToLocal = false } },
                Build = baseConfig.Build with { Clean = true, Report = new BuildReportConfig { Enabled = false } }
            };
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "<html><body>{{ page.content }}</body></html>");
            WriteTestThemeTemplates(root);
            var pagePath = Path.Combine(root, "dist", "pages", "notion-page", "index.html");
            var minute = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);
            var handler = new MinuteEditNotionHandler("2026-11-10T10:00:00.000Z");
            var localSkew = localClockAhead ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;

            var pageRenders = new List<int>();
            async Task<BuildResult> BuildAsync(bool clean)
            {
                var options = new NotionContentSourceOptions
                {
                    DatabaseId = "db-minute",
                    Token = "token",
                    FilterType = "none",
                    FieldPolicyMode = "all",
                    RenderContent = true,
                    MaxRps = 1000,
                    MaxRetries = 0
                };
                var serverTime = handler.ServerTime;
                var source = new NotionContentSource(options, logger: null,
                    () => new NotionContentClient(options, handler, static (_, _) => Task.CompletedTask, () => serverTime + localSkew));
                var counter = new CountingPageRenderer(new ScribanTemplateRendererAdapter(Path.Combine(root, "layouts")), "/pages/notion-page/");
                var engine = new SiteEngine(new TestLogger(), new SingleProviderFactory(source), new DefaultSearchIndexBuilder(), _ => counter);
                var built = await engine.BuildAsync(config, root, new ConfigOverrides { Clean = clean, Incremental = true });
                pageRenders.Add(counter.PageRenders);
                return built;
            }

            // Edited at 10:00:10, read at 10:00:30 (or 10:00:55 with the local clock 30 s ahead).
            handler.ServerTime = minute.AddSeconds(localClockAhead ? 55 : 30);
            handler.Body = "first edit";
            await BuildAsync(clean: true);
            Assert.Contains("first edit", File.ReadAllText(pagePath), StringComparison.Ordinal);

            // Edited again at 10:00:50: last_edited_time is still 10:00.
            handler.Body = "second edit";
            handler.ServerTime = minute.AddSeconds(66);
            await BuildAsync(clean: false);
            Assert.Equal(1, pageRenders[^1]);
            Assert.Contains("second edit", File.ReadAllText(pagePath), StringComparison.Ordinal);

            // Settled: the next build reuses the page.
            handler.ServerTime = minute.AddMinutes(5);
            var stable = await BuildAsync(clean: false);
            Assert.Equal(0, pageRenders[^1]);
            Assert.True(stable.Incremental.CacheHitCount >= 1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    // fix-notion-body-cache-contract: ContractVersion is a constant, so a bump is simulated by
    // rewriting what the previous build recorded (the cached body and the page fingerprint) to
    // an older contract. The next --no-clean build must refetch the body and render the page,
    // and the build after that reuses both again.
    [Fact]
    public async Task BuildAsync_NotionRendererContractBump_RefetchesBodyAndRendersAgain()
    {
        const string notionId = "39bfa39a-5013-81ae-9516-fbd448f3bd47";
        var (root, baseConfig) = CreateBuildReportHealthSite();
        var originalToken = Environment.GetEnvironmentVariable(EnvironmentHelper.NotionTokenKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, "contract-token");
            var config = baseConfig with
            {
                Content = TestContent.Notion(notionId) with { Media = new MediaConfig { DownloadToLocal = false } },
                Build = baseConfig.Build with { Clean = true, Report = new BuildReportConfig { Enabled = false } }
            };
            File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "<html><body>{{ page.content }}</body></html>");
            WriteTestThemeTemplates(root);
            var pagePath = Path.Combine(root, "dist", "pages", "notion-page", "index.html");
            var cacheDir = Path.Combine(root, ".notion-body-cache");
            var manifestPath = Path.Combine(root, ".cache", "build-manifest.json");
            var handler = new MinuteEditNotionHandler("2026-11-10T10:00:00.000Z")
            {
                ServerTime = new DateTimeOffset(2026, 11, 10, 10, 5, 0, TimeSpan.Zero),
                Body = "current render"
            };

            var pageRenders = new List<int>();
            async Task BuildAsync(bool clean)
            {
                var options = new NotionContentSourceOptions
                {
                    DatabaseId = "db-minute",
                    Token = "token",
                    FilterType = "none",
                    FieldPolicyMode = "all",
                    RenderContent = true,
                    CacheMode = "readwrite",
                    CacheDir = cacheDir,
                    MaxRps = 1000,
                    MaxRetries = 0
                };
                var serverTime = handler.ServerTime;
                var source = new NotionContentSource(options, logger: null,
                    () => new NotionContentClient(options, handler, static (_, _) => Task.CompletedTask, () => serverTime));
                var counter = new CountingPageRenderer(new ScribanTemplateRendererAdapter(Path.Combine(root, "layouts")), "/pages/notion-page/");
                var engine = new SiteEngine(new TestLogger(), new SingleProviderFactory(source), new DefaultSearchIndexBuilder(), _ => counter);
                await engine.BuildAsync(config, root, new ConfigOverrides { Clean = clean, Incremental = true });
                pageRenders.Add(counter.PageRenders);
            }

            await BuildAsync(clean: true);
            Assert.Contains("current render", File.ReadAllText(pagePath), StringComparison.Ordinal);
            await BuildAsync(clean: false);
            Assert.Equal(0, pageRenders[^1]);
            var blocksBeforeBump = handler.BlockRequests;

            var cacheFile = Assert.Single(Directory.GetFiles(Path.Combine(cacheDir, "pages"), "*.json"));
            var cached = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cacheFile))!.AsObject();
            // The fingerprint embeds the contract version, so a page built under the older
            // contract carries a different content hash.
            var manifest = BuildManifest.Load(manifestPath);
            var entry = Assert.Single(manifest.Entries.Values, e => e.Url == "/pages/notion-page/");
            entry.ContentHash = "built-under-older-renderer-contract";
            manifest.Save(manifestPath);
            cached["renderer"] = cached["renderer"]!.GetValue<int>() - 1;
            cached["html"] = "<p>old render</p>";
            File.WriteAllText(cacheFile, cached.ToJsonString());

            await BuildAsync(clean: false);
            Assert.Equal(1, pageRenders[^1]);
            Assert.True(handler.BlockRequests > blocksBeforeBump);
            var html = File.ReadAllText(pagePath);
            Assert.Contains("current render", html, StringComparison.Ordinal);
            Assert.DoesNotContain("old render", html, StringComparison.Ordinal);

            var blocksAfterBump = handler.BlockRequests;
            await BuildAsync(clean: false);
            Assert.Equal(0, pageRenders[^1]);
            Assert.Equal(blocksAfterBump, handler.BlockRequests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentHelper.NotionTokenKey, originalToken);
            CleanupDir(root);
        }
    }

    private sealed class MinuteEditNotionHandler(string lastEditedTime) : HttpMessageHandler
    {
        public DateTimeOffset ServerTime { get; set; }

        public string Body { get; set; } = string.Empty;

        public int BlockRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            string body;
            if (request.Method == HttpMethod.Get && url == "https://api.notion.com/v1/databases/db-minute")
            {
                body = """{"properties":{"Title":{},"Slug":{},"Type":{},"PublishAt":{},"Collection":{}}}""";
            }
            else if (request.Method == HttpMethod.Post && url == "https://api.notion.com/v1/databases/db-minute/query")
            {
                body = $$"""
                {
                  "has_more": false,
                  "results": [{
                    "id": "notion-page-id",
                    "created_time": "2026-01-02T03:04:05.000Z",
                    "last_edited_time": "{{lastEditedTime}}",
                    "properties": {
                      "Title": { "type": "title", "title": [{ "plain_text": "Notion Page" }] },
                      "Slug": { "type": "rich_text", "rich_text": [{ "plain_text": "notion-page" }] },
                      "Type": { "type": "select", "select": { "name": "page" } },
                      "PublishAt": { "type": "date", "date": { "start": "2026-05-15T10:30:00+00:00" } },
                      "Collection": { "type": "select", "select": { "name": "page" } }
                    }
                  }]
                }
                """;
            }
            else if (request.Method == HttpMethod.Get && url.Contains("/v1/blocks/", StringComparison.Ordinal))
            {
                BlockRequests++;
                body = $$$"""{"results":[{"type":"paragraph","paragraph":{"rich_text":[{"plain_text":"{{{Body}}}"}]}}],"has_more":false}""";
            }
            else
            {
                body = "{}";
            }

            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            response.Headers.Date = ServerTime;
            return Task.FromResult(response);
        }
    }

    private sealed class CountingPageRenderer(ITemplateRenderer inner, string pageUrl) : ITemplateRenderer
    {
        public int PageRenders { get; private set; }

        public string RenderPage(string templateRelativePath, PageModel model)
        {
            if (string.Equals(model.Page?.Url, pageUrl, StringComparison.Ordinal))
            {
                PageRenders++;
            }

            return inner.RenderPage(templateRelativePath, model);
        }

        public string RenderList(string templateRelativePath, ListPageModel model)
            => inner.RenderList(templateRelativePath, model);
    }

    private sealed class SwappingProvider(IContentProvider inner, string path, string replacement) : IContentProvider
    {
        public async Task<RawContentLoadResult> LoadRawAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.LoadRawAsync(cancellationToken);
            return new RawContentLoadResult(result.Documents, new SwappingBodyStore(result.BodyStore, path, replacement));
        }
    }

    private sealed class SwappingBodyStore(IContentBodyStore inner, string path, string replacement) : IContentBodyStore
    {
        private int _swapped;

        public async Task<ContentBody> GetAsync(ContentDocument document, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _swapped, 1) == 0)
            {
                File.WriteAllText(path, replacement);
            }

            return await inner.GetAsync(document, cancellationToken);
        }
    }

    private sealed class SingleProviderFactory(IContentProvider provider) : IContentProviderFactory
    {
        public IContentProvider Create(AppConfig config, string rootDir, bool isCi, ILogger logger) => provider;

        public Task<RawContentLoadResult> LocalizeContentImagesAsync(
            RawContentLoadResult result, MediaConfig media, string rootDir, string cacheDir, ILogger logger, CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    private sealed class IncrementalNotionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Get && url == "https://api.notion.com/v1/databases/db-inc-09")
            {
                return Json("""
                {"properties":{"Title":{},"Slug":{},"Type":{},"PublishAt":{},"Collection":{}}}
                """);
            }

            if (request.Method == HttpMethod.Post && url == "https://api.notion.com/v1/databases/db-inc-09/query")
            {
                return Json("""
                {
                  "has_more": false,
                  "results": [{
                    "id": "notion-page-id",
                    "created_time": "2026-01-02T03:04:05.000Z",
                    "last_edited_time": "2026-05-15T12:00:00.000Z",
                    "properties": {
                      "Title": { "type": "title", "title": [{ "plain_text": "Notion Page" }] },
                      "Slug": { "type": "rich_text", "rich_text": [{ "plain_text": "notion-page" }] },
                      "Type": { "type": "select", "select": { "name": "page" } },
                      "PublishAt": { "type": "date", "date": { "start": "2026-05-15T10:30:00+00:00" } },
                      "Collection": { "type": "select", "select": { "name": "page" } }
                    }
                  }]
                }
                """);
            }

            if (request.Method == HttpMethod.Get && url.Contains("/v1/blocks/", StringComparison.Ordinal))
            {
                return Json("""
                {"results":[{"type":"paragraph","paragraph":{"rich_text":[{"plain_text":"Notion body"}]}}],"has_more":false}
                """);
            }

            return Json("{}");
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }

    private static string HashTree(string directory)
        => string.Join("\n", Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + ":" +
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))));

    private static (string Root, AppConfig Config) CreateBuildReportHealthSite(
        bool multiLanguage = false,
        bool addStaticHtml = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-build-report-health", Guid.NewGuid().ToString("N"));
        var layoutsDir = Path.Combine(root, "layouts", "pages");
        Directory.CreateDirectory(layoutsDir);
        File.WriteAllText(Path.Combine(layoutsDir, "post.html"), "<html><head><title>{{ page.title }}</title></head><body><main><h1>{{ page.title }}</h1></main></body></html>");
        File.WriteAllText(Path.Combine(layoutsDir, "page.html"), "<html><head><title>{{ page.title }}</title></head><body><main><h1>{{ page.title }}</h1></main></body></html>");
        File.WriteAllText(Path.Combine(layoutsDir, "index.html"), "<html><head><title>{{ site.title }}</title></head><body><main><h1>{{ site.title }}</h1></main></body></html>");
        File.WriteAllText(Path.Combine(layoutsDir, "list.html"), "<html><head><title>{{ page.title }}</title></head><body><main><h1>{{ page.title }}</h1></main></body></html>");
        WriteTestThemeTemplates(root);

        if (addStaticHtml)
        {
            var staticDir = Path.Combine(root, "static");
            Directory.CreateDirectory(staticDir);
            File.WriteAllText(Path.Combine(staticDir, "legacy.html"), "<html><body>legacy</body></html>");
        }

        var config = new AppConfig
        {
            Site = new SiteConfig
            {
                Name = "build-report-health",
                Title = "Build Report Health",
                Url = "https://example.com",
                BaseUrl = "/",
                Language = "en",
                DefaultLanguage = multiLanguage ? "en" : null,
                Languages = multiLanguage ? ["en", "zh"] : null,
                DefaultLanguageInSubdir = multiLanguage,
                Collections = TestCollections(),
                Seo = new SeoConfig { Enabled = false },
                Analytics = new AnalyticsConfig { Enabled = false }
            },
            Content = TestContent.Markdown() with
            {
                Media = new MediaConfig { DownloadToLocal = false }
            },
            Build = new BuildConfig
            {
                Output = "dist",
                Clean = false,
                LanguageJobs = multiLanguage ? 2 : 1,
                Report = new BuildReportConfig { Enabled = true }
            },
            Theme = new ThemeConfig { Layouts = "layouts", Static = "static" }
        };

        return (root, config);
    }

    private static void AssertBuildReportCounts(string outputDir, int warningCount, int errorCount)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(outputDir, ".bukit", "build-report.json")));
        var summary = document.RootElement.GetProperty("summary");
        Assert.Equal(warningCount, summary.GetProperty("warningCount").GetInt32());
        Assert.Equal(errorCount, summary.GetProperty("errorCount").GetInt32());
    }

    private static string[] EnumeratePublicOutputFiles(string outputDir)
    {
        // Public() intentionally rejects links; this inventory test creates links to prove
        // they are not generated, so keep the link filter while aligning metadata rules.
        return Directory.EnumerateFiles(outputDir, "*", SearchOption.AllDirectories)
            .Where(path => !ContainsReparsePoint(outputDir, path))
            .Select(path => Path.GetRelativePath(outputDir, path).Replace('\\', '/'))
            .Where(path => !OutputSnapshot.IsMetadata(path, []))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool ContainsReparsePoint(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void CleanupDir(string dir)
    {
        TestCleanup.DeleteDirectory(dir);
    }

    private static string CreateThemeInheritanceSite(bool createChildAssets, bool createChildStatic)
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-theme-inheritance-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "content"));
        Directory.CreateDirectory(Path.Combine(root, "themes", "parent", "assets"));
        Directory.CreateDirectory(Path.Combine(root, "themes", "parent", "static"));
        Directory.CreateDirectory(Path.Combine(root, "themes", "parent", "layouts", "pages"));
        Directory.CreateDirectory(Path.Combine(root, "themes", "child", "layouts", "pages"));
        if (createChildAssets)
        {
            Directory.CreateDirectory(Path.Combine(root, "themes", "child", "assets"));
        }

        if (createChildStatic)
        {
            Directory.CreateDirectory(Path.Combine(root, "themes", "child", "static"));
        }

        File.WriteAllText(Path.Combine(root, "content", "hello.md"), """
            ---
            type: page
            collection: page
            markdown:
              dir: content
            title: Hello
            slug: hello
            ---
            # Hello
            """);
        File.WriteAllText(Path.Combine(root, "themes", "parent", "layouts", "pages", "page.html"), "{{ page.title }}");
        File.WriteAllText(Path.Combine(root, "themes", "parent", "layouts", "pages", "index.html"), "Index");
        File.WriteAllText(Path.Combine(root, "themes", "parent", "layouts", "pages", "list.html"), "List");
        File.WriteAllText(Path.Combine(root, "themes", "parent", "theme.yaml"), """
            name: parent
            version: 1.0.0
            engine: bukit
            """);
        File.WriteAllText(Path.Combine(root, "themes", "child", "theme.yaml"), """
            name: child
            version: 1.0.0
            engine: bukit
            extends: parent
            """);
        return root;
    }

    private static AppConfig CreateThemeInheritanceConfig()
        => new()
        {
            Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
            Content = TestContent.Markdown() with
            {
                Media = new MediaConfig { DownloadToLocal = false }
            },
            Build = new BuildConfig { Output = "dist", Clean = true },
            Theme = new ThemeConfig { Name = "child" }
        };

    private static string CreateRouteConflictSite()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-route-conflict-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "content"));
        Directory.CreateDirectory(Path.Combine(root, "layouts", "pages"));
        File.WriteAllText(Path.Combine(root, "layouts", "pages", "post.html"), "{{ page.title }}");
        File.WriteAllText(Path.Combine(root, "layouts", "pages", "page.html"), "{{ page.title }}");
        File.WriteAllText(Path.Combine(root, "layouts", "pages", "index.html"), "Index");
        File.WriteAllText(Path.Combine(root, "layouts", "pages", "list.html"), "List");
        File.WriteAllText(Path.Combine(root, "layouts", "pages", "static.html"), "{{ page.content }}");
        return root;
    }

    private static AppConfig CreateRouteConflictConfig()
        => new()
        {
            Site = new SiteConfig { Name = "t", Title = "T", Collections = TestCollections() },
            Content = TestContent.Markdown(collection: "post") with
            {
                Media = new MediaConfig { DownloadToLocal = false }
            },
            Build = new BuildConfig { Output = "dist", Clean = true },
            Theme = new ThemeConfig { Layouts = "layouts", StaticTemplate = "pages/static.html" }
        };

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static JsonElement ExtractJsonLdByType(string html, string type)
    {
        const string openingTag = "<script type=\"application/ld+json\">";
        const string closingTag = "</script>";
        var offset = 0;
        while (true)
        {
            var start = html.IndexOf(openingTag, offset, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            start += openingTag.Length;
            var end = html.IndexOf(closingTag, start, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            using var document = JsonDocument.Parse(html[start..end]);
            var root = document.RootElement;
            if (root.TryGetProperty("@type", out var typeElement) &&
                string.Equals(typeElement.GetString(), type, StringComparison.Ordinal))
            {
                return root.Clone();
            }

            offset = end + closingTag.Length;
        }

        throw new Xunit.Sdk.XunitException($"JSON-LD type '{type}' was not found.");
    }

    private static void AssertBreadcrumbItemsResolveToHtmlFiles(string outputDir, JsonElement breadcrumb)
    {
        foreach (var item in breadcrumb.GetProperty("itemListElement").EnumerateArray())
        {
            var itemUrl = Assert.IsType<string>(item.GetProperty("item").GetString());
            var routePath = Uri.UnescapeDataString(new Uri(itemUrl, UriKind.Absolute).AbsolutePath).Trim('/');
            var outputPath = string.IsNullOrWhiteSpace(routePath)
                ? Path.Combine(outputDir, "index.html")
                : Path.Combine(outputDir, routePath, "index.html");
            Assert.True(File.Exists(outputPath), $"Breadcrumb target does not resolve to HTML output: {itemUrl}");
        }
    }

    private static void AssertDocumentTitle(string path, string expected)
    {
        var html = File.ReadAllText(path);
        var inspection = HtmlDocumentTitleInspector.Inspect(html);
        Assert.True(inspection.HasHead, html);
        Assert.Single(inspection.Titles);
        Assert.Equal(expected, inspection.PrimaryTitle);
        Assert.Contains("<svg><title>Icon title</title></svg>", html, StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, CollectionConfig> TestCollections()
        => new Dictionary<string, CollectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["post"] = new()
            {
                Permalink = "/blog/{slug}/",
                Template = "pages/post.html",
                ListRoute = "/blog/",
                ListTemplate = "pages/list.html"
            },
            ["page"] = new()
            {
                Permalink = "/pages/{slug}/",
                Template = "pages/page.html"
            }
        };

    private static void WriteTestThemeTemplates(string root)
    {
        var localLayouts = Path.Combine(root, "layouts");
        if (Directory.Exists(localLayouts))
        {
            EnsureThemeYaml(localLayouts, "test");
        }

        foreach (var themesDir in new[] { Path.Combine(root, "themes"), Path.Combine(root, ".cache", "themes") })
        {
            if (!Directory.Exists(themesDir))
            {
                continue;
            }

            foreach (var themeRoot in Directory.GetDirectories(themesDir))
            {
                if (Directory.Exists(Path.Combine(themeRoot, "layouts")))
                {
                    EnsureThemeYaml(themeRoot, Path.GetFileName(themeRoot));
                }
            }
        }

        static void EnsureThemeYaml(string themeRoot, string name)
        {
            var pagesDir = Directory.Exists(Path.Combine(themeRoot, "layouts", "pages"))
                ? Path.Combine(themeRoot, "layouts", "pages")
                : Path.Combine(themeRoot, "pages");
            if (Directory.Exists(pagesDir))
            {
                EnsureFile(Path.Combine(pagesDir, "taxonomy-index.html"), "{{ page.content }}");
                EnsureFile(Path.Combine(pagesDir, "taxonomy-term.html"), "{{ page.content }}");
                EnsureFile(Path.Combine(pagesDir, "pagination.html"), "{{ page.content }}");
                EnsureFile(Path.Combine(pagesDir, "search.html"), "{{ page.title }}");
            }

            var path = Path.Combine(themeRoot, "theme.yaml");
            var existing = File.Exists(path)
                ? File.ReadAllText(path)
                : $"name: {name}\nversion: 1.0\nengine: bukit\n";
            if (existing.Contains("templates:", StringComparison.Ordinal))
            {
                return;
            }

            File.WriteAllText(path, existing.TrimEnd() + """

templates:
  home:
    template: pages/index.html
    required: true
  post:
    template: pages/post.html
    accepts:
      type: post
      collection: post
  page:
    template: pages/page.html
    accepts:
      type: page
      collection: page
  detail:
    template: pages/page.html
    accepts:
      kind: detail
  list:
    template: pages/list.html
    accepts:
      kind: list
  pagination:
    template: pages/pagination.html
    accepts:
      kind: pagination
  archive:
    template: pages/page.html
    accepts:
      kind: archive
  taxonomy_index:
    template: pages/taxonomy-index.html
    accepts:
      kind: taxonomy_index
  taxonomy_term:
    template: pages/taxonomy-term.html
    accepts:
      kind: taxonomy_term
  search:
    template: pages/search.html
    accepts:
      kind: search
""" + Environment.NewLine);
        }

        static void EnsureFile(string path, string content)
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, content);
            }
        }
    }

    private static bool DirectoriesMatch(string dir1, string dir2)
    {
        static bool ShouldIgnore(string relativePath)
        {
            var fileName = Path.GetFileName(relativePath);
            if (fileName is ".bukit-build-state.json" or ".bukit-output-marker") return true;
            if (relativePath.Split('/', '\\').Any(s => s == ".bukit")) return true;
            return false;
        }

        var files1 = Directory.GetFiles(dir1, "*", SearchOption.AllDirectories)
            .Select(f => (Relative: Path.GetRelativePath(dir1, f), Absolute: f, Content: File.ReadAllText(f)))
            .Where(f => !ShouldIgnore(f.Relative))
            .OrderBy(x => x.Relative, StringComparer.Ordinal)
            .ToList();

        var files2 = Directory.GetFiles(dir2, "*", SearchOption.AllDirectories)
            .Select(f => (Relative: Path.GetRelativePath(dir2, f), Absolute: f, Content: File.ReadAllText(f)))
            .Where(f => !ShouldIgnore(f.Relative))
            .OrderBy(x => x.Relative, StringComparer.Ordinal)
            .ToList();

        var rel1 = files1.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);
        var rel2 = files2.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);

        if (!rel1.SetEquals(rel2))
        {
            var onlyIn1 = rel1.Except(rel2).ToList();
            var onlyIn2 = rel2.Except(rel1).ToList();
            var diffs = new List<string>();
            if (onlyIn1.Count > 0) diffs.Add($"Only in dir1: [{string.Join(", ", onlyIn1)}]");
            if (onlyIn2.Count > 0) diffs.Add($"Only in dir2: [{string.Join(", ", onlyIn2)}]");
            Assert.Fail($"File sets differ: {string.Join("; ", diffs)}");
            return false;
        }

        for (var i = 0; i < files1.Count; i++)
        {
            if (!string.Equals(files1[i].Content, files2[i].Content, StringComparison.Ordinal))
            {
                Assert.Fail($"Content differs in file '{files1[i].Relative}'." +
                    $"\n  dir1 ({files1[i].Absolute}): [{files1[i].Content.Substring(0, Math.Min(500, files1[i].Content.Length))}]" +
                    $"\n  dir2 ({files2[i].Absolute}): [{files2[i].Content.Substring(0, Math.Min(500, files2[i].Content.Length))}]");
                return false;
            }
        }

        return true;
    }
}
