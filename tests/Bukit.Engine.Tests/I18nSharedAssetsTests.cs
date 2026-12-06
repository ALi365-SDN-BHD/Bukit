using Bukit.Config;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Tests.Infrastructure;
using SkiaSharp;
using Bukit.Shared;
using Xunit;

namespace Bukit.Engine.Tests;

public sealed class I18nSharedAssetsTests
{
    [Fact]
    public async Task SharingDisabled_KeepsPerLanguageAssetsAndTokens()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: false, clean: true);
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "style.css")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        var chinesePage = ReadFirstHtml(site.Output, "zh-CN");
        Assert.Contains("href=\"/zh-CN/assets/style.css\"", chinesePage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharingEnabled_LeavesOneSharedAssetCopyAndUsesRootAssetBaseUrl()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true);
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "style.css")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "logo.svg")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "logo.svg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "fonts", "a.woff2")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "fonts", "a.woff2")));

        var chinesePage = ReadFirstHtml(site.Output, "zh-CN");
        Assert.Contains("href=\"/assets/style.css\"", chinesePage, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/zh-CN/assets/style.css\"", chinesePage, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(site.Output, "search.json")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "search.json")));
    }

    [Fact]
    public async Task SharingEnabled_SharesASingleFilePathEntry()
    {
        using var site = CreateSite();
        site.Sandbox.Write("static/favicon.ico", "icon");
        site.Sandbox.Write("layouts/layouts/base.html", """
            {{ asset_base_url = site.asset_base_url }}
            {{ if asset_base_url == "/" }}{{ asset_base_url = "" }}{{ end }}
            <!DOCTYPE html>
            <html lang="{{ site.language }}"><head><link rel="icon" href="{{ asset_base_url }}/favicon.ico" /></head>
            <body>{{ content }}</body></html>
            """);
        WriteSite(site, enabled: true, clean: true, paths: "[assets/, favicon.ico]");
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "favicon.ico")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "favicon.ico")));
        Assert.Contains("href=\"/favicon.ico\"", ReadFirstHtml(site.Output, "zh-CN"), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
    }

    [Fact]
    public async Task SharingEnabled_GeneratesThemeTokensOnceAtRoot()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true);
        site.Sandbox.Write("layouts/theme.yaml", "name: shared-token-test\nversion: 1.0.0\nengine: bukit\n");
        site.Sandbox.Write("layouts/tokens.yaml", "colors:\n  brand: '#123456'\n");

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "css", "theme-tokens.css")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "css", "theme-tokens.css")));
    }

    [Fact]
    public async Task IncrementalPathsChange_RerendersBothLanguages()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: false);
        await site.BuildAsync(clean: true, incremental: true);

        var unchanged = await site.BuildAsync(clean: false, incremental: true);
        Assert.All(unchanged.Variants, variant => Assert.True(variant.SkippedCount > 0));

        WriteSite(site, enabled: true, clean: false, paths: "[assets/, fonts/]");
        var result = await site.BuildAsync(clean: false, incremental: true);

        Assert.All(result.Variants, variant =>
        {
            Assert.True(variant.RenderedCount > 0);
            Assert.Equal(0, variant.SkippedCount);
        });
        Assert.True(File.Exists(Path.Combine(site.Output, "fonts", "a.woff2")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "fonts", "a.woff2")));
    }

    [Fact]
    public async Task IncrementalOneLanguageChange_DoesNotRewriteSharedAssets()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: false);
        await site.BuildAsync(clean: true);
        var shared = Path.Combine(site.Output, "assets", "style.css");
        var beforeBytes = File.ReadAllBytes(shared);
        var beforeWrite = File.GetLastWriteTimeUtc(shared);

        site.Sandbox.Write("content/zh/index.md", """
            ---
            title: Chinese Page
            collection: page
            language: zh-CN
            ---
            Updated Chinese body.
            """);
        await site.BuildAsync(clean: false, incremental: true);

        var chineseHtml = string.Join("\n", Directory
            .GetFiles(Path.Combine(site.Output, "zh-CN"), "*.html", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Contains("Updated Chinese body.", chineseHtml, StringComparison.Ordinal);
        Assert.Equal(beforeBytes, File.ReadAllBytes(shared));
        Assert.Equal(beforeWrite, File.GetLastWriteTimeUtc(shared));
    }

    [Fact]
    public async Task DefaultLanguageFailure_DoesNotStartOtherLanguages()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true);
        var sitePath = Path.Combine(site.Root, "site.yaml");
        File.WriteAllText(sitePath, File.ReadAllText(sitePath).Replace(
            "    - en\n    - zh-CN",
            "    - zh-CN\n    - en",
            StringComparison.Ordinal));
        Assert.Equal<string>(["zh-CN", "en"], site.Config.Site.Languages ?? []);
        await site.BuildAsync(clean: true);
        var before = SnapshotOutput(site.Output);

        site.Sandbox.Write("content/en/reserved.md", """
            ---
            title: Reserved
            collection: page
            language: en
            route:
              url: /zh-CN/reserved/
            ---
            Reserved page.
            """);
        var logger = new RecordingLogger();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            new Bukit.Engine.SiteEngine(logger).BuildAsync(
                site.Config,
                site.Root,
                new ConfigOverrides { Incremental = false, Jobs = 2 }));

        Assert.Contains("reserved", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            logger.Infos,
            message => message.Contains("event=build.variant.start language=zh-CN", StringComparison.Ordinal));
        Assert.Equal(before, SnapshotOutput(site.Output));
    }

    [Fact]
    public void SharedPlaceholder_UsesRootBaseAndValidatesSharedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bukit-placeholder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "dist", "assets", "images"));
        Directory.CreateDirectory(Path.Combine(root, "dist", "zh-CN"));
        File.WriteAllText(Path.Combine(root, "dist", "assets", "images", "noneimg-news.jpg"), "placeholder");
        try
        {
            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "t",
                    BaseUrl = "/",
                    Url = "https://example.com",
                    Languages = ["en", "zh-CN"],
                    SharedAssets = new SharedAssetsConfig { Enabled = true }
                },
                Content = new ContentConfig
                {
                    Media = new MediaConfig { DownloadToLocal = true, OnFailure = "placeholder" }
                }
            };
            var scope = SharedAssetScope.TryCreate(config, ["en", "zh-CN"], Path.Combine(root, "dist"), null);
            Assert.NotNull(scope);
            var context = new BuildVariantContext(
                config,
                root,
                new ConfigOverrides(),
                [],
                CanonicalContentGraph.Empty,
                NullContentBodyStore.Instance,
                Path.Combine(root, "dist", "zh-CN"),
                "/zh-CN",
                root,
                root,
                root,
                Path.Combine(root, "media"),
                new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(),
                "/",
                "zh-CN",
                "en",
                DateTimeOffset.UnixEpoch,
                SharedAssets: scope);
            var output = new ContentMediaOutput(context);
            var document = ContentDocument.Create(
                "page",
                "Page",
                "page",
                DateTimeOffset.UnixEpoch,
                "<img src=\"/assets/images/noneimg-news.jpg\" />");
            var normalized = output.NormalizeDocument(document, collect: true);

            Assert.Contains("src=\"/assets/images/noneimg-news.jpg\"", normalized.Body.Html, StringComparison.Ordinal);
            output.ValidateOutputs([]);

            File.Delete(Path.Combine(root, "dist", "assets", "images", "noneimg-news.jpg"));
            Assert.Throws<IOException>(() => output.ValidateOutputs([]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SharedPlaceholder_DefaultLanguageStillRequiresPlannedOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bukit-placeholder-default-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "dist", "assets", "images"));
        File.WriteAllText(Path.Combine(root, "dist", "assets", "images", "noneimg-news.jpg"), "placeholder");
        try
        {
            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "t",
                    BaseUrl = "/",
                    Url = "https://example.com",
                    Languages = ["en", "zh-CN"],
                    SharedAssets = new SharedAssetsConfig { Enabled = true }
                },
                Content = new ContentConfig
                {
                    Media = new MediaConfig { DownloadToLocal = true, OnFailure = "placeholder" }
                }
            };
            var scope = SharedAssetScope.TryCreate(config, ["en", "zh-CN"], Path.Combine(root, "dist"), null);
            Assert.NotNull(scope);
            var context = new BuildVariantContext(
                config,
                root,
                new ConfigOverrides(),
                [],
                CanonicalContentGraph.Empty,
                NullContentBodyStore.Instance,
                Path.Combine(root, "dist"),
                "/",
                root,
                root,
                root,
                Path.Combine(root, "media"),
                new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(),
                "/",
                "en",
                "en",
                DateTimeOffset.UnixEpoch,
                SharedAssets: scope);
            var output = new ContentMediaOutput(context);
            var document = ContentDocument.Create(
                "page",
                "Page",
                "page",
                DateTimeOffset.UnixEpoch,
                "<img src=\"/assets/images/noneimg-news.jpg\" />");
            output.NormalizeDocument(document, collect: true);

            Assert.Throws<IOException>(() => output.ValidateOutputs([]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SharingDisabledWithRepoBaseUrl_KeepsLanguageAssetUrls()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: false, clean: true, baseUrl: "/repo");
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "style.css")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        Assert.Contains("href=\"/repo/zh-CN/assets/style.css\"", ReadFirstHtml(site.Output, "zh-CN"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RootBaseUrlChange_RerendersAndUsesRepoPrefix()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: false, baseUrl: "/");
        await site.BuildAsync(clean: true, incremental: true);

        WriteSite(site, enabled: true, clean: false, baseUrl: "/repo");
        var result = await site.BuildAsync(clean: false, incremental: true);

        Assert.All(result.Variants, variant => Assert.True(variant.RenderedCount > 0));
        var chinesePage = ReadFirstHtml(site.Output, "zh-CN");
        Assert.Contains("href=\"/repo/assets/style.css\"", chinesePage, StringComparison.Ordinal);
        Assert.DoesNotContain("/zh-CN/assets/style.css", chinesePage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/repo")]
    public async Task SharedWebp_IsGeneratedOnceAndReusedAcrossLanguages(string baseUrl)
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, baseUrl: baseUrl);
        var source = Path.Combine(site.Root, "assets", "hero.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        using (var image = new SKBitmap(1000, 8))
        {
            image.Erase(SKColors.SteelBlue);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90);
            File.WriteAllBytes(source, encoded.ToArray());
        }
        var sitePath = Path.Combine(site.Root, "site.yaml");
        File.WriteAllText(sitePath, File.ReadAllText(sitePath).Replace(
            "theme:\n  layouts: layouts",
            "theme:\n  layouts: layouts\n  images:\n    enabled: true\n    formats: [webp]\n    sizes: [480]",
            StringComparison.Ordinal));
        site.Sandbox.Write("layouts/layouts/base.html", """
            {{ asset_base_url = site.asset_base_url }}
            {{ if asset_base_url == "/" }}{{ asset_base_url = "" }}{{ end }}
            <!DOCTYPE html>
            <html lang="{{ site.language }}"><head><link rel="stylesheet" href="{{ asset_base_url }}/assets/style.css" /></head>
            <body><img src="{{ asset_base_url }}/assets/hero.jpg" alt="" /><img src="/images/a.jpg" alt="" />{{ content }}</body></html>
            """);

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "hero-480w.webp")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "hero-1000w.webp")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "hero-480w.webp")));
        var prefix = baseUrl.TrimEnd('/');
        foreach (var page in new[]
        {
            File.ReadAllText(Path.Combine(site.Output, "index.html")),
            File.ReadAllText(Path.Combine(site.Output, "zh-CN", "index.html"))
        })
        {
            Assert.Equal(1, page.Split("<picture>", StringSplitOptions.None).Length - 1);
            Assert.Contains($"{prefix}/assets/hero-480w.webp", page, StringComparison.Ordinal);
            Assert.Contains($"{prefix}/assets/hero-1000w.webp", page, StringComparison.Ordinal);
            Assert.Contains("src=\"/images/a.jpg\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain($"{prefix}/zh-CN/assets/hero", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SharingEnabled_MediaVariantsStayPerLanguage()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true);
        Directory.CreateDirectory(Path.Combine(site.Root, "assets", "uploads"));
        WriteJpeg(Path.Combine(site.Root, "assets", "uploads", "photo.jpg"), 1000);
        var sitePath = Path.Combine(site.Root, "site.yaml");
        File.WriteAllText(sitePath, File.ReadAllText(sitePath).Replace(
            "theme:\n  layouts: layouts",
            "theme:\n  layouts: layouts\n  images:\n    enabled: true\n    formats: [webp]\n    sizes: [480]",
            StringComparison.Ordinal));

        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "style.css")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "uploads", "photo.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "uploads", "photo-480w.webp")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "uploads", "photo.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "uploads", "photo-480w.webp")));
    }

    [Fact]
    public async Task ConfiguredStaticPrefix_SharesThatPrefixToo()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, paths: "[assets/, fonts/]");
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "fonts", "a.woff2")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "fonts", "a.woff2")));
    }

    [Fact]
    public async Task ConfiguredStaticPrefix_WithDotSegment_SharesThatPrefix()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, paths: "[./fonts/]");
        await site.BuildAsync(clean: true);

        Assert.True(File.Exists(Path.Combine(site.Output, "fonts", "a.woff2")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "fonts", "a.woff2")));
    }

    [Fact]
    public async Task SharingEnabledWithRepoBaseUrl_UsesRootAssetBaseUrl()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, baseUrl: "/repo");
        await site.BuildAsync(clean: true);

        var chinesePage = ReadFirstHtml(site.Output, "zh-CN");
        Assert.Contains("href=\"/repo/assets/style.css\"", chinesePage, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/repo/zh-CN/assets/style.css\"", chinesePage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncrementalToggle_RemovesAndRestoresNonDefaultCopies()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: false, clean: true);
        await site.BuildAsync(clean: true, incremental: true);
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));

        WriteSite(site, enabled: true, clean: false);
        await site.BuildAsync(clean: false, incremental: true);
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "style.css")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        Assert.Contains("href=\"/assets/style.css\"", ReadFirstHtml(site.Output, "zh-CN"), StringComparison.Ordinal);

        WriteSite(site, enabled: false, clean: false);
        await site.BuildAsync(clean: false, incremental: true);
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "style.css")));
        Assert.Contains("href=\"/zh-CN/assets/style.css\"", ReadFirstHtml(site.Output, "zh-CN"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharingEnabled_NonRootVariantSeoAuditResolvesSharedAndExternalImages()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true);
        var siteUrl = site.Config.Site.Url!.TrimEnd('/');
        WriteJpeg(Path.Combine(site.Root, "static", "assets", "social-default.jpg"), 600, 315);
        site.Sandbox.Write("content/zh/shared.md", $$"""
            ---
            title: Shared Social
            collection: page
            language: zh-CN
            seo_image: {{siteUrl}}/assets/social-default.jpg
            ---
            Shared image exists at root.
            """);
        site.Sandbox.Write("content/zh/missing.md", $$"""
            ---
            title: Missing Shared Social
            collection: page
            language: zh-CN
            seo_image: {{siteUrl}}/assets/missing-social.jpg
            ---
            Shared image does not exist.
            """);
        site.Sandbox.Write("content/zh/external.md", """
            ---
            title: External Social
            collection: page
            language: zh-CN
            seo_image: https://cdn.other.example/social.jpg
            ---
            Truly external image.
            """);

        await site.BuildAsync(clean: true);

        var zhSeoReport = Path.Combine(site.Output, "zh-CN", ".bukit", "seo-report.json");
        Assert.True(File.Exists(zhSeoReport));
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(zhSeoReport));
        var issues = doc.RootElement.GetProperty("issues").EnumerateArray()
            .Select(item => (
                Code: item.GetProperty("code").GetString() ?? string.Empty,
                Route: item.GetProperty("route").GetString() ?? string.Empty))
            .ToList();

        Assert.DoesNotContain(issues, item =>
            item.Route.Contains("/shared/", StringComparison.Ordinal) &&
            item.Code is "seo.og_image_external_unverified" or "seo.twitter_image_external_unverified"
                or "seo.og_image_missing_file" or "seo.twitter_image_missing_file");
        Assert.Contains(issues, item =>
            item.Route.Contains("/missing/", StringComparison.Ordinal) &&
            item.Code == "seo.og_image_missing_file");
        Assert.Contains(issues, item =>
            item.Route.Contains("/missing/", StringComparison.Ordinal) &&
            item.Code == "seo.twitter_image_missing_file");
        Assert.Contains(issues, item =>
            item.Route.Contains("/external/", StringComparison.Ordinal) &&
            item.Code == "seo.og_image_external_unverified");
        Assert.Contains(issues, item =>
            item.Route.Contains("/external/", StringComparison.Ordinal) &&
            item.Code == "seo.twitter_image_external_unverified");
    }

    [Fact]
    public void SharingEnabledWithIncludeMedia_ReusesIdenticalRootMediaAndKeepsDifferentOrVariantOnlyMedia()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bukit-shared-media-{Guid.NewGuid():N}");
        try
        {
            var mediaDir = Path.Combine(root, "media");
            var rootUploads = Path.Combine(root, "dist", "assets", "uploads");
            var zhUploads = Path.Combine(root, "dist", "zh-CN", "assets", "uploads");
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(rootUploads);
            Directory.CreateDirectory(zhUploads);

            var sharedBytes = "identical-photo-bytes"u8.ToArray();
            File.WriteAllBytes(Path.Combine(mediaDir, "shared-photo.jpg"), sharedBytes);
            File.WriteAllBytes(Path.Combine(rootUploads, "shared-photo.jpg"), sharedBytes);

            File.WriteAllBytes(Path.Combine(mediaDir, "localized.jpg"), "zh-localized-bytes"u8.ToArray());
            File.WriteAllBytes(Path.Combine(rootUploads, "localized.jpg"), "en-localized-bytes"u8.ToArray());

            File.WriteAllBytes(Path.Combine(mediaDir, "zh-only.jpg"), "zh-only-bytes"u8.ToArray());

            var config = new AppConfig
            {
                Site = new SiteConfig
                {
                    Name = "t",
                    Title = "t",
                    BaseUrl = "/",
                    Url = "https://example.com",
                    Languages = ["en", "zh-CN"],
                    DefaultLanguage = "en",
                    DefaultLanguageInSubdir = false,
                    SharedAssets = new SharedAssetsConfig { Enabled = true, IncludeMedia = true }
                },
                Content = new ContentConfig
                {
                    Media = new MediaConfig { DownloadToLocal = true, DownloadDir = mediaDir }
                }
            };
            var scope = SharedAssetScope.TryCreate(config, ["en", "zh-CN"], Path.Combine(root, "dist"), logger: null)!;
            var context = new BuildVariantContext(
                config with { Site = config.Site with { Language = "zh-CN", BaseUrl = "/zh-CN/" } },
                root,
                new ConfigOverrides(),
                [],
                CanonicalContentGraph.Empty,
                NullContentBodyStore.Instance,
                Path.Combine(root, "dist", "zh-CN"),
                "/zh-CN",
                root,
                root,
                root,
                mediaDir,
                new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(),
                "/",
                "zh-CN",
                "en",
                DateTimeOffset.UnixEpoch,
                SharedAssets: scope);

            var output = new ContentMediaOutput(context);
            var document = ContentDocument.Create(
                "story",
                "Story",
                "story",
                DateTimeOffset.UnixEpoch,
                "<img src=\"/assets/uploads/shared-photo.jpg\" /><img src=\"/assets/uploads/localized.jpg\" /><img src=\"/assets/uploads/zh-only.jpg\" />");

            var normalized = output.NormalizeDocument(document, collect: true);
            Assert.Contains("src=\"/assets/uploads/shared-photo.jpg\"", normalized.Body.Html, StringComparison.Ordinal);
            Assert.Contains("src=\"/zh-CN/assets/uploads/localized.jpg\"", normalized.Body.Html, StringComparison.Ordinal);
            Assert.Contains("src=\"/zh-CN/assets/uploads/zh-only.jpg\"", normalized.Body.Html, StringComparison.Ordinal);

            var planned = output.Plan(new RecordingLogger(), CancellationToken.None);
            Assert.DoesNotContain(planned, item => item.Destination.EndsWith("shared-photo.jpg", StringComparison.Ordinal));
            Assert.Contains(planned, item => item.Destination == "assets/uploads/localized.jpg");
            Assert.Contains(planned, item => item.Destination == "assets/uploads/zh-only.jpg");

            foreach (var item in planned)
            {
                File.Copy(item.Source, Path.Combine(root, "dist", "zh-CN", item.Destination), overwrite: true);
            }

            output.ValidateOutputs(planned);

            // Rendered HTML validation must check the URL prefix actually written in HTML:
            // root /assets/uploads/ passes against dist/assets/uploads/, while missing /zh-CN/assets/uploads/ fails.
            File.WriteAllBytes(Path.Combine(rootUploads, "root-only.jpg"), "root-only-bytes"u8.ToArray());
            var zhRootPage = Path.Combine(root, "dist", "zh-CN", "ok", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(zhRootPage)!);
            File.WriteAllText(zhRootPage, "<img src=\"/assets/uploads/root-only.jpg\" />");
            var okItem = new AssetOutputItem("page", "ok/index.html", AssetOutputCategory.Render, Operation: AssetOutputOperation.Render);
            output.ValidateOutputs([.. planned, okItem]);

            var zhBrokenPage = Path.Combine(root, "dist", "zh-CN", "broken", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(zhBrokenPage)!);
            File.WriteAllText(zhBrokenPage, "<img src=\"/zh-CN/assets/uploads/root-only.jpg\" />");
            var brokenItem = new AssetOutputItem("page", "broken/index.html", AssetOutputCategory.Render, Operation: AssetOutputOperation.Render);
            Assert.Throws<IOException>(() => output.ValidateOutputs([.. planned, brokenItem]));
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
    public async Task SharingEnabledWithIncludeMediaAndImageProcessing_KeepsResponsiveSrcsetAndWebpPicture()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, includeMedia: true);
        WriteJpeg(Path.Combine(site.Root, "media-cache", "shared-hero.jpg"), 1000, 500);
        WriteJpeg(Path.Combine(site.Root, "media-cache", "zh-only.jpg"), 1000, 500);
        site.Sandbox.Write("content/en/story.md", """
            ---
            title: English Story
            collection: page
            language: en
            ---
            ![Shared](/assets/uploads/shared-hero.jpg)
            """);
        site.Sandbox.Write("content/zh/story.md", """
            ---
            title: Chinese Story
            collection: page
            language: zh-CN
            ---
            ![Shared](/assets/uploads/shared-hero.jpg)
            ![OnlyZH](/assets/uploads/zh-only.jpg)
            """);
        var config = site.Config with
        {
            Content = site.Config.Content with
            {
                Media = new MediaConfig
                {
                    DownloadToLocal = true,
                    DownloadDir = "media-cache"
                }
            },
            Theme = site.Config.Theme with
            {
                Images = new ImageOptimizationConfig
                {
                    Enabled = true,
                    Formats = ["webp"],
                    Sizes = [640]
                }
            }
        };

        await new SiteEngine(new RecordingLogger()).BuildAsync(config, site.Root, new ConfigOverrides { Clean = true, Incremental = false });

        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "uploads", "shared-hero.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "uploads", "shared-hero-640w.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "assets", "uploads", "shared-hero-640w.webp")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "uploads", "shared-hero.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "assets", "uploads", "zh-only.jpg")));

        var zhHtml = File.ReadAllText(Path.Combine(site.Output, "zh-CN", "story", "index.html"));
        Assert.Contains("src=\"/assets/uploads/shared-hero.jpg\"", zhHtml, StringComparison.Ordinal);
        Assert.Contains("/assets/uploads/shared-hero-640w.jpg 640w", zhHtml, StringComparison.Ordinal);
        Assert.Contains("<picture>", zhHtml, StringComparison.Ordinal);
        Assert.Contains("/assets/uploads/shared-hero-640w.webp", zhHtml, StringComparison.Ordinal);
        Assert.Contains("src=\"/zh-CN/assets/uploads/zh-only.jpg\"", zhHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/", true, "assets/uploads/photo.jpg", false, "")]
    [InlineData("/repo", false, "assets/uploads/photo.jpg", false, "")]
    [InlineData("/repo", true, "assets/images/noneimg-news.jpg", false, "")]
    [InlineData("/repo", true, "assets/images/noneimg-news.jpg", true, "")]
    [InlineData("/repo", false, "assets/uploads/photo.jpg", false, "//example.test")]
    [InlineData("/", true, "assets/images/noneimg-news.jpg", true, "//EXAMPLE.test:443")]
    [InlineData("/repo", false, "assets/uploads/photo.jpg", false, "//example.test", "src={url}")]
    [InlineData("/", true, "assets/images/noneimg-news.jpg", true, "//example.test", "src=\" &#9;{url} &#10;\"")]
    [InlineData("/", true, "assets/images/noneimg-news.jpg", true, "//example.test", "srcset={url}")]
    public void RenderedMedia_ValidatesTheDestinationNamedByTheUrl(string baseUrl, bool includeMedia, string destination, bool shared, string authority, string childAttribute = "src=\"{url}\"")
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, paths: shared ? "[assets/]" : "[assets/css/]", baseUrl: baseUrl, includeMedia: includeMedia);
        site.Sandbox.Write($"dist/{destination}", "root copy");
        var config = site.Config;
        var scope = SharedAssetScope.TryCreate(config, ["en", "zh-CN"], site.Output, null);
        Assert.NotNull(scope);
        Assert.Equal(shared, scope.Contains(destination));
        var rootBase = baseUrl.TrimEnd('/');
        var childBase = rootBase + "/zh-CN";
        var context = new BuildVariantContext(config, site.Root, new ConfigOverrides(), [], CanonicalContentGraph.Empty,
            NullContentBodyStore.Instance, Path.Combine(site.Output, "zh-CN"), childBase, site.Root, site.Root, site.Root,
            site.Cache, new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(), baseUrl, "zh-CN", "en",
            SiteBuilder.BuildTime, SharedAssets: scope);
        var childFile = new AssetOutputItem("child", destination, AssetOutputCategory.Static);
        var page = new AssetOutputItem("page", "index.html", AssetOutputCategory.Render, Operation: AssetOutputOperation.Render);
        var attribute = childAttribute.Replace("{url}", $"{authority}{childBase}/{destination}", StringComparison.Ordinal);
        site.Sandbox.Write("dist/zh-CN/index.html", $"<img {attribute}>");
        // A root copy cannot satisfy the child URL, even if the child file was planned.
        Assert.Throws<IOException>(() => new ContentMediaOutput(context).ValidateOutputs([childFile, page]));
        site.Sandbox.Write($"dist/zh-CN/{destination}", "child copy");
        Assert.Throws<IOException>(() => new ContentMediaOutput(context).ValidateOutputs([page]));
        File.Delete(site.Sandbox.PathFor($"dist/{destination}"));
        new ContentMediaOutput(context).ValidateOutputs([childFile, page]);

        site.Sandbox.Write("dist/zh-CN/index.html", $"<img srcset=\"{authority}{rootBase}/{destination}?v=1#photo 2x\">");
        var error = Assert.Throws<IOException>(() => new ContentMediaOutput(context).ValidateOutputs([childFile, page]));
        Assert.Contains(destination, error.Message, StringComparison.Ordinal);

        File.Delete(site.Sandbox.PathFor($"dist/zh-CN/{destination}"));
        site.Sandbox.Write($"dist/{destination}", "root copy");
        var output = new ContentMediaOutput(context);
        output.ValidateOutputs([page]);
        Assert.Empty(output.SharedMediaDestinations);

        // Off-origin URLs and markup inside comments do not need a file in the child output.
        site.Sandbox.Write("dist/zh-CN/index.html",
            $"<!-- <img src=//example.test{childBase}/{destination}> --><img src=//cdn.example.test{childBase}/{destination}>" +
            $"<img srcset=\"//cdn.example.test{childBase}/{destination} 1x, //example.test:8443{childBase}/{destination} 2x\">");
        new ContentMediaOutput(context).ValidateOutputs([page]);
    }

    [Fact]
    public void RenderedMedia_RejectsBarePrefixMissingBaseUrlAndRootUrlInSubdirLayout()
    {
        using var site = CreateSite();
        WriteSite(site, enabled: true, clean: true, paths: "[assets/]", baseUrl: "/repo", includeMedia: true);
        var config = site.Config with
        {
            Site = site.Config.Site with { Language = "zh-CN", BaseUrl = "/repo/zh-CN/" },
            Content = site.Config.Content with { Media = new MediaConfig { DownloadToLocal = true, DownloadDir = "media" } }
        };
        Directory.CreateDirectory(site.Output);
        var scope = SharedAssetScope.TryCreate(site.Config, ["en", "zh-CN"], site.Output, logger: null);
        var context = new BuildVariantContext(config, site.Root, new ConfigOverrides(), [], CanonicalContentGraph.Empty,
            NullContentBodyStore.Instance, Path.Combine(site.Output, "zh-CN"), "/repo/zh-CN", site.Root, site.Root, site.Root,
            site.Cache, new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(), "/repo", "zh-CN", "en",
            SiteBuilder.BuildTime, SharedAssets: scope);
        var page = new AssetOutputItem("page", "index.html", AssetOutputCategory.Render, Operation: AssetOutputOperation.Render);
        var childMedia = new AssetOutputItem("child", "assets/uploads/photo.jpg", AssetOutputCategory.Media);
        var childPlaceholder = new AssetOutputItem("child", "assets/images/noneimg-news.jpg", AssetOutputCategory.Static);
        site.Sandbox.Write("dist/zh-CN/assets/uploads/photo.jpg", "child");
        site.Sandbox.Write("dist/zh-CN/assets/images/noneimg-news.jpg", "child");

        // Bare /assets/uploads/... and /assets/images/noneimg-news.jpg omit /repo and must fail even when child copies exist.
        site.Sandbox.Write("dist/zh-CN/index.html", "<img src=\"/assets/uploads/photo.jpg\">");
        var bareMediaError = Assert.Throws<IOException>(() => new ContentMediaOutput(context).ValidateOutputs([childMedia, page]));
        Assert.StartsWith("Referenced localized media output is missing: assets/uploads/photo.jpg ", bareMediaError.Message, StringComparison.Ordinal);

        site.Sandbox.Write("dist/zh-CN/index.html", "<img src=\"/assets/images/noneimg-news.jpg\">");
        var barePlaceholderError = Assert.Throws<IOException>(() => new ContentMediaOutput(context).ValidateOutputs([childPlaceholder, page]));
        Assert.Contains("Referenced by: index.html", barePlaceholderError.Message, StringComparison.Ordinal);

        // Properly prefixed /repo/zh-CN/... URLs pass against the child output.
        site.Sandbox.Write("dist/zh-CN/index.html",
            "<img src=\"/repo/zh-CN/assets/uploads/photo.jpg\"><img src=\"/repo/zh-CN/assets/images/noneimg-news.jpg\">");
        new ContentMediaOutput(context).ValidateOutputs([childMedia, childPlaceholder, page]);

        // Placeholder configured inside media.urlBase still reports referring pages when missing at root.
        var mediaPlaceholderContext = context with
        {
            Config = config with
            {
                Content = config.Content with
                {
                    Media = new MediaConfig
                    {
                        DownloadToLocal = true,
                        DownloadDir = "media",
                        DefaultImageUrl = "/assets/uploads/placeholder.jpg"
                    }
                }
            }
        };
        site.Sandbox.Write("dist/zh-CN/index.html", "<img src=\"/repo/assets/uploads/placeholder.jpg\">");
        var rootPlaceholderError = Assert.Throws<IOException>(() => new ContentMediaOutput(mediaPlaceholderContext).ValidateOutputs([page]));
        Assert.Contains("Referenced by: index.html", rootPlaceholderError.Message, StringComparison.Ordinal);

        // Subdir layout (defaultLanguageInSubdir: true) has no root language; root media/placeholder URLs cannot fall back to child output.
        var subdirConfig = config with
        {
            Site = config.Site with
            {
                BaseUrl = "/zh-CN/",
                DefaultLanguageInSubdir = true,
                SharedAssets = new SharedAssetsConfig { Enabled = false }
            }
        };
        var subdirContext = context with { Config = subdirConfig, BaseUrl = "/zh-CN", RootBaseUrl = "/", SharedAssets = null };
        site.Sandbox.Write("dist/zh-CN/index.html", "<img src=\"/assets/uploads/photo.jpg\">");
        Assert.Throws<IOException>(() => new ContentMediaOutput(subdirContext).ValidateOutputs([childMedia, page]));
        site.Sandbox.Write("dist/zh-CN/index.html", "<img src=\"/assets/images/noneimg-news.jpg\">");
        var subdirPlaceholderError = Assert.Throws<IOException>(() => new ContentMediaOutput(subdirContext).ValidateOutputs([childPlaceholder, page]));
        Assert.Contains("Referenced by: index.html", subdirPlaceholderError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("assets/uploads/stale.jpg", false)]
    [InlineData("assets/images/noneimg-news.jpg", true)]
    public async Task SharedAssetsIncrementalBuild_RejectsStaleUnownedRootMediaAndPlaceholder(string image, bool isPlaceholder)
    {
        using var site = CreateSite();
        site.Sandbox.Write($"static/{image}", "root-v1");
        site.Sandbox.Write("layouts/layouts/base.html", """
            <!DOCTYPE html>
            <html lang="{{ site.language }}"><head></head>
            <body>{{ content }}{{ if site.language == "zh-CN" }}<img src="/__IMAGE__">{{ end }}</body></html>
            """.Replace("__IMAGE__", image, StringComparison.Ordinal));
        WriteSite(site, enabled: true, clean: false, paths: "[assets/]", includeMedia: true);
        var config = site.Config with
        {
            Content = site.Config.Content with
            {
                Media = new MediaConfig { DownloadToLocal = true }
            }
        };

        await new SiteEngine(new RecordingLogger()).BuildAsync(config, site.Root, new ConfigOverrides { Clean = true, Incremental = true });
        Assert.True(File.Exists(Path.Combine(site.Output, image)));

        // Remove the source file; incremental build must reject the missing root reference.
        File.Delete(Path.Combine(site.Root, "static", image));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            new SiteEngine(new RecordingLogger()).BuildAsync(config, site.Root, new ConfigOverrides { Clean = false, Incremental = true }));
        Assert.Contains($"Referenced localized media output is missing: {image}", error.Message, StringComparison.Ordinal);

        // Even when a stale unowned file still exists on disk in scope.OutputRoot, ValidateDeferredRootMedia rejects it against root.PlannedOutputs.
        site.Sandbox.Write($"dist/{image}", "stale-unowned-file");
        site.Sandbox.Write("dist/zh-CN/index.html", $"<img src=\"/{image}\">");
        var scope = SharedAssetScope.TryCreate(config, ["en", "zh-CN"], site.Output, logger: null);
        var zhConfig = config with { Site = config.Site with { Language = "zh-CN", BaseUrl = "/zh-CN/" } };
        var zhContext = new BuildVariantContext(zhConfig, site.Root, new ConfigOverrides(), [], CanonicalContentGraph.Empty,
            NullContentBodyStore.Instance, Path.Combine(site.Output, "zh-CN"), "/zh-CN", site.Root, site.Root, site.Root,
            site.Cache, new Dictionary<string, IReadOnlyList<Bukit.Rendering.SeoAlternateModel>>(), "/", "zh-CN", "en",
            SiteBuilder.BuildTime, SharedAssets: scope);
        var page = new AssetOutputItem("page", "index.html", AssetOutputCategory.Render, Operation: AssetOutputOperation.Render);
        var mediaOutput = new ContentMediaOutput(zhContext);
        mediaOutput.ValidateOutputs([page]);
        Assert.NotNull(mediaOutput.DeferredRootMediaPages);
        var deferredConfig = config with
        {
            Content = config.Content with
            {
                // Empty DefaultImageUrl exercises NormalizeDefaultImageUrl in ValidateDeferredRootMedia.
                Media = config.Content.Media with { DefaultImageUrl = isPlaceholder ? "" : config.Content.Media.DefaultImageUrl }
            }
        };
        var rootVariant = new BuildVariantResult("en", site.Output, "/", false, NullContentBodyStore.Instance, [],
            new Dictionary<string, Bukit.Engine.Abstractions.Plugins.SeoIndexEntry>(), new Dictionary<string, Bukit.Rendering.SeoModel>(), [], 0, 0,
            new Dictionary<string, int>(), new BuildStageMetrics(new Dictionary<string, long>(), new Dictionary<string, int>()), []) { PlannedOutputs = [] };
        var zhVariant = rootVariant with
        {
            Language = "zh-CN",
            OutputDir = Path.Combine(site.Output, "zh-CN"),
            BaseUrl = "/zh-CN/",
            DeferredRootMediaPages = mediaOutput.DeferredRootMediaPages
        };
        var deferredError = Assert.Throws<IOException>(() => ContentMediaOutput.ValidateDeferredRootMedia(deferredConfig, [rootVariant, zhVariant]));
        Assert.StartsWith($"Referenced localized media output is missing: {image} ", deferredError.Message, StringComparison.Ordinal);
        if (isPlaceholder)
            Assert.Contains("Referenced by: zh-CN/index.html", deferredError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncrementalIncludeMediaSwitch_WhenMediaPrefixMovesFromExcludedToIncluded_RerendersAndCleansVariantCopy()
    {
        using var site = CreateSite();
        site.Sandbox.Write("static/uploads/og.jpg", "shared-og-bytes");
        site.Sandbox.Write("layouts/layouts/base.html", """
            <!DOCTYPE html>
            <html lang="{{ site.language }}"><head></head>
            <body>{{ content }}</body></html>
            """);
        site.Sandbox.Write("content/en/story.md", """
            ---
            title: English Story
            collection: page
            language: en
            image: /uploads/og.jpg
            ---
            English body.
            """);
        site.Sandbox.Write("content/zh/story.md", """
            ---
            title: Chinese Story
            collection: page
            language: zh-CN
            image: /uploads/og.jpg
            ---
            Chinese body.
            """);

        WriteSite(site, enabled: true, clean: false, paths: "[assets/]", includeMedia: false);
        var baseConfig = site.Config with
        {
            Content = site.Config.Content with
            {
                Media = new MediaConfig { UrlBase = "/uploads", DownloadToLocal = false }
            }
        };

        await new SiteEngine(new RecordingLogger()).BuildAsync(baseConfig, site.Root, new ConfigOverrides { Clean = true, Incremental = true });
        Assert.True(File.Exists(Path.Combine(site.Output, "uploads", "og.jpg")));
        Assert.True(File.Exists(Path.Combine(site.Output, "zh-CN", "uploads", "og.jpg")));
        var zhBefore = File.ReadAllText(Path.Combine(site.Output, "zh-CN", "story", "index.html"));
        Assert.Contains("/zh-CN/uploads/og.jpg", zhBefore, StringComparison.Ordinal);

        WriteSite(site, enabled: true, clean: false, paths: "[assets/, uploads/]", includeMedia: true);
        var updatedConfig = site.Config with
        {
            Content = site.Config.Content with
            {
                Media = new MediaConfig { UrlBase = "/uploads", DownloadToLocal = false }
            }
        };

        var result = await new SiteEngine(new RecordingLogger()).BuildAsync(updatedConfig, site.Root, new ConfigOverrides { Clean = false, Incremental = true });
        Assert.All(result.Variants, variant => Assert.True(variant.RenderedCount > 0));
        Assert.True(File.Exists(Path.Combine(site.Output, "uploads", "og.jpg")));
        Assert.False(File.Exists(Path.Combine(site.Output, "zh-CN", "uploads", "og.jpg")));
        var zhAfter = File.ReadAllText(Path.Combine(site.Output, "zh-CN", "story", "index.html"));
        Assert.Contains("https://example.test/uploads/og.jpg", zhAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("/zh-CN/uploads/og.jpg", zhAfter, StringComparison.Ordinal);
    }

    private static SiteBuilder CreateSite()
    {
        var site = new SiteBuilder("i18n-site");
        site.Sandbox.Write("assets/style.css", "body {}");
        site.Sandbox.Write("static/assets/logo.svg", "<svg/>");
        site.Sandbox.Write("static/fonts/a.woff2", "font");
        site.Sandbox.Write("layouts/layouts/base.html", """
            {{ base_url = site.base_url }}
            {{ if base_url == "/" }}{{ base_url = "" }}{{ end }}
            {{ asset_base_url = site.asset_base_url }}
            {{ if asset_base_url == "/" }}{{ asset_base_url = "" }}{{ end }}
            <!DOCTYPE html>
            <html lang="{{ site.language }}"><head><link rel="stylesheet" href="{{ asset_base_url }}/assets/style.css" /></head>
            <body>{{ content }}</body></html>
            """);
        site.Sandbox.Write(".site-base.yaml", File.ReadAllText(Path.Combine(site.Root, "site.yaml")));
        return site;
    }

    private static void WriteSite(SiteBuilder site, bool enabled, bool clean, string paths = "", string baseUrl = "/", bool includeMedia = false)
    {
        var path = Path.Combine(site.Root, "site.yaml");
        var yaml = File.ReadAllText(Path.Combine(site.Root, ".site-base.yaml"))
            .Replace("defaultLanguageInSubdir: true", "defaultLanguageInSubdir: false", StringComparison.Ordinal)
            .Replace("clean: false", $"clean: {clean.ToString().ToLowerInvariant()}", StringComparison.Ordinal)
            .Replace("  defaultLanguage: en", $$"""
                  defaultLanguage: en
                  baseUrl: "{{baseUrl}}"
                  sharedAssets:
                    enabled: {{enabled.ToString().ToLowerInvariant()}}
                    includeMedia: {{includeMedia.ToString().ToLowerInvariant()}}
                {{(string.IsNullOrEmpty(paths) ? string.Empty : $"    paths: {paths}")}}
                """, StringComparison.Ordinal);
        File.WriteAllText(path, yaml);
    }

    private static void WriteJpeg(string path, int width, int height = 8)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new SKBitmap(width, height);
        image.Erase(SKColors.SteelBlue);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        File.WriteAllBytes(path, encoded.ToArray());
    }

    private static Dictionary<string, string> SnapshotOutput(string output) =>
        Directory.Exists(output)
            ? Directory.GetFiles(output, "*", SearchOption.AllDirectories)
                .ToDictionary(
                    path => Path.GetRelativePath(output, path).Replace('\\', '/'),
                    path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
                    StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    private static string ReadFirstHtml(string output, string language)
    {
        var directory = Path.Combine(output, language);
        var index = Path.Combine(directory, "index.html");
        return File.Exists(index)
            ? File.ReadAllText(index)
            : File.ReadAllText(Directory.GetFiles(directory, "*.html", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .First());
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<string> Infos { get; } = [];

        public void Debug(string message)
        {
        }

        public void Info(string message) => Infos.Add(message);

        public void Warn(string message)
        {
        }

        public void Error(string message)
        {
        }
    }
}
