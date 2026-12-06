using System.Collections.Concurrent;
using Bukit.Rendering;
using Xunit;
using Xunit.Sdk;

namespace Bukit.Engine.Tests;

public sealed class StaticFileServiceTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    [Theory]
    [InlineData("404.html", "/404.html")]
    [InlineData("docs/404.html", "/docs/404/")]
    [InlineData("index.html", "/")]
    [InlineData("about.html", "/about/")]
    [InlineData("about/team.html", "/about/team/")]
    [InlineData("docs/index.html", "/docs/")]
    [InlineData("reindex.html", "/reindex/")]
    [InlineData("docs/myindex.html", "/docs/myindex/")]
    public void RenderStaticFiles_StaticHtml_GeneratesExpectedUrl(string relativePath, string expectedUrl)
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var outputDir = Path.Combine(root, "dist");
        var sourcePath = Path.Combine(staticDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "<main>Static</main>");
        var renderer = new CaptureRenderer();
        var currentKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        StaticFileService.RenderStaticFiles(
            staticDir,
            outputDir,
            renderer,
            CreateSiteModel(),
            "pages/static.html",
            "/",
            currentKeys,
            CancellationToken.None);

        Assert.Equal(expectedUrl, renderer.PageUrls.Single());
        Assert.Equal(expectedUrl, Assert.Single(StaticFileService.BuildStaticHtmlRoutes(staticDir, "pages/static.html")).Url);
        var expectedOutput = relativePath == "404.html" ? "404.html" : expectedUrl.TrimStart('/') + "index.html";
        Assert.True(File.Exists(Path.Combine(outputDir, expectedOutput)));
        if (relativePath == "404.html")
        {
            Assert.True(File.Exists(Path.Combine(outputDir, "404.html")));
            Assert.False(Directory.Exists(Path.Combine(outputDir, "404")));
            Assert.Contains("404.html", currentKeys.Keys);
        }
    }

    [Fact]
    public void RenderStaticFiles_EmptyHtmlFileName_SkipsFileAndDoesNotPolluteCurrentKeys()
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var outputDir = Path.Combine(root, "dist");
        Directory.CreateDirectory(staticDir);
        File.WriteAllText(Path.Combine(staticDir, ".html"), "<main>Invalid</main>");
        var renderer = new CaptureRenderer();
        var currentKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        StaticFileService.RenderStaticFiles(
            staticDir,
            outputDir,
            renderer,
            CreateSiteModel(),
            "pages/static.html",
            "/",
            currentKeys,
            CancellationToken.None,
            warnings.Add);

        Assert.Empty(renderer.PageUrls);
        Assert.DoesNotContain(".html", currentKeys.Keys);
        Assert.Contains(warnings, warning => warning.Contains(".html", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RenderStaticFiles_PublishDotFilesFalse_SkipsDotPrefixedFiles()
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var outputDir = Path.Combine(root, "dist");
        Directory.CreateDirectory(staticDir);
        File.WriteAllText(Path.Combine(staticDir, ".hidden.html"), "<main>Hidden</main>");
        File.WriteAllText(Path.Combine(staticDir, "visible.html"), "<main>Visible</main>");
        File.WriteAllText(Path.Combine(staticDir, ".secret.txt"), "secret-txt");
        File.WriteAllText(Path.Combine(staticDir, "public.txt"), "public-txt");
        var renderer = new CaptureRenderer();
        var currentKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        StaticFileService.RenderStaticFiles(
            staticDir, outputDir, renderer, CreateSiteModel(),
            "pages/static.html", "/", currentKeys, CancellationToken.None,
            publishDotFiles: false);

        Assert.Single(renderer.PageUrls);
        Assert.Equal("/visible/", renderer.PageUrls[0]);
        Assert.False(File.Exists(Path.Combine(outputDir, ".secret.txt")));
        Assert.True(File.Exists(Path.Combine(outputDir, "public.txt")));
    }

    [Fact]
    public void RenderStaticFiles_PublishDotFilesTrue_SensitiveDotfilesStillDenied()
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var nestedDir = Path.Combine(staticDir, ".git");
        var outputDir = Path.Combine(root, "dist");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(staticDir, ".env"), "secret");
        File.WriteAllText(Path.Combine(staticDir, ".env.local"), "local-secret");
        File.WriteAllText(Path.Combine(staticDir, "server.pem"), "private-key");
        File.WriteAllText(Path.Combine(staticDir, ".npmrc"), "npmrc-data");
        File.WriteAllText(Path.Combine(staticDir, ".htaccess"), "htaccess-data");
        File.WriteAllText(Path.Combine(staticDir, "regular.txt"), "regular");
        File.WriteAllText(Path.Combine(nestedDir, "config"), "git-config");
        var renderer = new CaptureRenderer();
        var currentKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        StaticFileService.RenderStaticFiles(
            staticDir, outputDir, renderer, CreateSiteModel(),
            "pages/static.html", "/", currentKeys, CancellationToken.None,
            warnings.Add, publishDotFiles: true);

        Assert.False(File.Exists(Path.Combine(outputDir, ".env")));
        Assert.False(File.Exists(Path.Combine(outputDir, ".env.local")));
        Assert.False(File.Exists(Path.Combine(outputDir, "server.pem")));
        Assert.False(File.Exists(Path.Combine(outputDir, ".npmrc")));
        Assert.False(File.Exists(Path.Combine(outputDir, ".git")));
        Assert.False(File.Exists(Path.Combine(outputDir, ".git", "config")));
        Assert.True(File.Exists(Path.Combine(outputDir, ".htaccess")));
        Assert.Equal("htaccess-data", File.ReadAllText(Path.Combine(outputDir, ".htaccess")));
        Assert.True(File.Exists(Path.Combine(outputDir, "regular.txt")));
    }

    [Fact]
    public void RenderStaticFiles_PublishDotFilesTrue_WellKnownAllowed()
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var wellKnownDir = Path.Combine(staticDir, ".well-known");
        var outputDir = Path.Combine(root, "dist");
        Directory.CreateDirectory(wellKnownDir);
        File.WriteAllText(Path.Combine(wellKnownDir, "security.txt"), "security-content");
        File.WriteAllText(Path.Combine(staticDir, "index.html"), "<main>Home</main>");
        var renderer = new CaptureRenderer();
        var currentKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        StaticFileService.RenderStaticFiles(
            staticDir, outputDir, renderer, CreateSiteModel(),
            "pages/static.html", "/", currentKeys, CancellationToken.None,
            publishDotFiles: true);

        Assert.True(File.Exists(Path.Combine(outputDir, ".well-known", "security.txt")));
        Assert.Equal("security-content", File.ReadAllText(Path.Combine(outputDir, ".well-known", "security.txt")));
    }

    [Fact]
    public void StaticFileService_DoesNotRenderOrCopyFilesThroughDirectorySymlink()
    {
        var root = CreateTempRoot();
        var staticDir = Path.Combine(root, "static");
        var externalDir = Path.Combine(root, "external");
        var outputDir = Path.Combine(root, "dist");
        Directory.CreateDirectory(staticDir);
        Directory.CreateDirectory(externalDir);
        File.WriteAllText(Path.Combine(staticDir, "local.html"), "<main>Local</main>");
        File.WriteAllText(Path.Combine(externalDir, "secret.html"), "<main>Secret</main>");
        File.WriteAllText(Path.Combine(externalDir, "secret.txt"), "secret");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(staticDir, "linked-external"), externalDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw SkipException.ForSkip($"Directory symlinks are unavailable: {ex.GetType().Name}");
        }

        var renderer = new CaptureRenderer();
        StaticFileService.RenderStaticFiles(
            staticDir,
            outputDir,
            renderer,
            CreateSiteModel(),
            "pages/static.html",
            "/",
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.Equal("/local/", Assert.Single(renderer.PageUrls));
        Assert.False(File.Exists(Path.Combine(outputDir, "linked-external", "secret.html")));
        Assert.False(File.Exists(Path.Combine(outputDir, "linked-external", "secret.txt")));
    }

    [Fact]
    public async Task RootOnlyStatic_KeepsDeclaredStaticFilesOnlyAtRootInMultilingualBuild()
    {
        using var site = new Infrastructure.SiteBuilder("i18n-site");
        var siteYaml = File.ReadAllText(Path.Combine(site.Root, "site.yaml"))
            .Replace("defaultLanguageInSubdir: true", "defaultLanguageInSubdir: false", StringComparison.Ordinal)
            + """
                rootOnlyStatic:
                  - ./404.html
                  - insights/legacy-redirect/
              """;
        File.WriteAllText(Path.Combine(site.Root, "site.yaml"), siteYaml);
        site.Sandbox.Write("static/404.html", "<html><body>404</body></html>");
        site.Sandbox.Write("static/insights/legacy-redirect/index.html", "<html><head><meta http-equiv=\"refresh\" content=\"0;url=/insights/new/\"></head></html>");
        site.Sandbox.Write("static/per-lang.txt", "copied to all languages");

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "404.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "404.html")));
        Assert.True(File.Exists(Path.Combine(site.Output, "insights", "legacy-redirect", "index.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "insights", "legacy-redirect", "index.html")));
        Assert.True(File.Exists(Path.Combine(site.Output, "per-lang.txt")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "per-lang.txt")));
    }

    [Fact]
    public void RootOnlyStatic_RejectsTraversalAbsoluteBlankRootAndNonSequenceValues()
    {
        using var site = new Infrastructure.SiteBuilder("i18n-site");
        var baseYaml = File.ReadAllText(Path.Combine(site.Root, "site.yaml"));
        foreach (var badEntry in new[] { "../secret.txt", "\" /404.html\"", "\"\"", "\"   \"", ".", "./", "C:404.html",
                     "legacy/./gone.html", "./legacy/./gone.html", @"legacy\.\gone.html", "legacy/." })
        {
            File.WriteAllText(Path.Combine(site.Root, "site.yaml"), baseYaml + $"  rootOnlyStatic:\n    - {badEntry}\n");
            Assert.Throws<Bukit.Shared.ConfigException>(() =>
                Bukit.Config.ConfigValidator.Validate(Bukit.Config.ConfigLoader.Load(Path.Combine(site.Root, "site.yaml"))));
        }

        File.WriteAllText(Path.Combine(site.Root, "site.yaml"), baseYaml + "  rootOnlyStatic: 404.html\n");
        var nonSeq = Assert.Throws<Bukit.Shared.ConfigException>(() =>
            Bukit.Config.ConfigLoader.Load(Path.Combine(site.Root, "site.yaml")));
        Assert.Contains("theme.rootOnlyStatic", nonSeq.Message, StringComparison.Ordinal);

        Assert.True(AssetOutputPlan.MatchesRootOnlyStatic(["./404.html"], "404.html"));
    }

    [Fact]
    public async Task RootOnlyStatic_DoesNotDropFilesWhenDefaultLanguageInSubdirIsTrue()
    {
        using var site = new Infrastructure.SiteBuilder("i18n-site");
        var siteYaml = File.ReadAllText(Path.Combine(site.Root, "site.yaml"))
            + "  rootOnlyStatic:\n    - 404.html\n";
        File.WriteAllText(Path.Combine(site.Root, "site.yaml"), siteYaml);
        site.Sandbox.Write("static/404.html", "<html><body>404</body></html>");

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "en", "404.html")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "404.html")));
    }

    [Fact]
    public async Task RootOnlyStatic_WithStaticTemplate_NeitherRendersNorLeaksRawHtmlInNonRootVariant()
    {
        using var site = new Infrastructure.SiteBuilder("i18n-site");
        var siteYaml = File.ReadAllText(Path.Combine(site.Root, "site.yaml"))
            .Replace("defaultLanguageInSubdir: true", "defaultLanguageInSubdir: false", StringComparison.Ordinal)
            + """
                staticTemplate: pages/static.html
                rootOnlyStatic:
                  - legacy-a.html
                  - legacy-b/
              """;
        File.WriteAllText(Path.Combine(site.Root, "site.yaml"), siteYaml);
        site.Sandbox.Write("layouts/pages/static.html", "<main>{{ page.content }}</main>");
        site.Sandbox.Write("static/legacy-a.html", "<p>Legacy A</p>");
        site.Sandbox.Write("static/legacy-b.html", "<p>Legacy B</p>");

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "legacy-a", "index.html")));
        Assert.True(File.Exists(Path.Combine(site.Output, "legacy-b", "index.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "legacy-a", "index.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "legacy-a.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "legacy-b", "index.html")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "legacy-b.html")));
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "bukit-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _tempRoots.Add(root);
        return root;
    }

    private static SiteModel CreateSiteModel() => new()
    {
        Name = "site",
        Title = "Site",
        BaseUrl = "/",
        Language = "en"
    };

    private sealed class CaptureRenderer : ITemplateRenderer
    {
        public List<string> PageUrls { get; } = new();

        public string RenderPage(string templateRelativePath, PageModel model)
        {
            PageUrls.Add(model.Page.Url);
            return model.Page.Content;
        }

        public string RenderList(string templateRelativePath, ListPageModel model) => string.Empty;
    }
}
