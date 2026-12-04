using Bukit.Shared;
using Bukit.WechatSyncing;
using Xunit;

namespace Bukit.Plugin.WechatSync.Tests;

public sealed class WechatSyncInputLoaderTests : IDisposable
{
    private readonly string _rootDir;

    public WechatSyncInputLoaderTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "bukit-wechat-sync-loader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_JsonProjectionStripsBaseAndDecodesUnicodeOnce()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        var path = Path.Combine(outputDir, "en/content/news/企业/index.html.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteManifest(outputDir, "/docs/en/content/news/%E4%BC%81%E4%B8%9A/index.html.json", "/news/企业/");
        File.WriteAllText(path, ContentJson(body: "<p>company</p>", route: "/news/企业/"));
        var context = await LoadAsync(outputDir, baseUrl: "/docs");
        Assert.Equal("<p>company</p>", Assert.Single(context.Routed).Item.ContentHtml);
    }

    [Fact]
    public async Task LoadAsync_VariantManifestWithNonRootBaseUrl_DoesNotDoubleLanguagePrefix()
    {
        var outputDir = Path.Combine(_rootDir, "dist-zh");
        var path = Path.Combine(outputDir, "content/about/index.html.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteManifest(outputDir, "/docs/zh-CN/content/about/index.html.json", "/about/");
        File.WriteAllText(path, ContentJson(body: "<p>about zh</p>", route: "/zh-CN/about/"));

        var context = await LoadAsync(outputDir, baseUrl: "/docs/zh-CN/");

        var routed = Assert.Single(context.Routed);
        Assert.Equal("/about/", routed.Route.Url);
        Assert.Equal("https://example.com/docs/zh-CN/about/", WechatSyncHelpers.CombineAbsoluteUrl("https://example.com", "/docs/zh-CN/", routed.Route.Url));
    }

    [Fact]
    public async Task LoadAsync_RejectsJsonRepresentationEscapingOutputDirectory()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        WriteManifest(outputDir, "../secret.json", "/posts/hello/");
        File.WriteAllText(Path.Combine(_rootDir, "secret.json"), ContentJson(body: "<p>secret</p>", route: "/posts/hello/"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(outputDir));

        Assert.Contains("content json", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build output", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_RejectsRenderedHtmlRouteEscapingOutputDirectory()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        WriteManifest(outputDir, "content/post-1.json", "/posts/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), ContentJson(body: null, route: "../secret.html"));
        File.WriteAllText(Path.Combine(_rootDir, "secret.html"), "<main>secret</main>");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(outputDir));

        Assert.Contains("rendered html", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build output", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_UsesHtmlRepresentationAndStripsBaseUrlForRenderedHtmlFallback()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        Directory.CreateDirectory(Path.Combine(outputDir, "blog", "hello"));
        WriteManifest(outputDir, "content/post-1.json", "/docs/blog/hello/", "/docs/blog/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), ContentJson(body: null, route: "/docs/blog/hello/"));
        File.WriteAllText(Path.Combine(outputDir, "blog", "hello", "index.html"), "<main>rendered html</main>");

        var context = await LoadAsync(outputDir, baseUrl: "/docs");

        var (item, route) = Assert.Single(context.Routed);
        Assert.Equal("<main>rendered html</main>", item.ContentHtml);
        Assert.Equal("blog/hello/index.html", route.OutputPath.Replace('\\', '/'));
    }

    [Fact]
    public async Task LoadAsync_PublicProjectionWithoutProviderSource_UsesCollectionAsSyncSource()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        WriteManifest(outputDir, "content/post-1.json", "/posts/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), ContentJson(body: "<p>Hello</p>", route: "/posts/hello/"));

        var context = await LoadAsync(outputDir);

        var (item, _) = Assert.Single(context.Routed);
        Assert.Equal("posts", item.Metadata["sourceKey"]);
        Assert.Equal("posts", item.Metadata["source"]);
        Assert.Equal("post-1", item.Metadata["sourceId"]);
    }

    [Fact]
    public async Task LoadAsync_PreservesReviewExpiryAndSyncEligibilityMetadata()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        WriteManifest(outputDir, "content/post-1.json", "/posts/hello/", reviewStatus: "verified");
        File.WriteAllText(
            Path.Combine(outputDir, "content", "post-1.json"),
            ContentJson(
                body: "<p>Hello</p>",
                route: "/posts/hello/",
                reviewStatus: "verified",
                expiresAt: "2099-01-01T00:00:00Z",
                syncStatus: "synced"));

        var context = await LoadAsync(outputDir);

        var (item, _) = Assert.Single(context.Routed);
        Assert.Equal("verified", item.Metadata["manifestReviewStatus"]);
        Assert.Equal("verified", item.Metadata["reviewStatus"]);
        Assert.Equal(DateTimeOffset.Parse("2099-01-01T00:00:00Z"), item.Metadata["expiresAt"]);
        Assert.Equal("synced", item.Metadata["syncStatus"]);
    }

    [Fact]
    public async Task LoadAsync_IgnoresExternalHtmlRepresentationForRenderedHtmlFallback()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        Directory.CreateDirectory(Path.Combine(outputDir, "blog", "hello"));
        WriteManifest(outputDir, "content/post-1.json", "/docs/fallback/", "https://evil.example/docs/blog/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), ContentJson(body: null, route: "/docs/fallback/"));
        File.WriteAllText(Path.Combine(outputDir, "blog", "hello", "index.html"), "<main>external html</main>");

        var context = await LoadAsync(outputDir, baseUrl: "/docs");

        var (item, route) = Assert.Single(context.Routed);
        Assert.Null(item.ContentHtml);
        Assert.Equal("fallback/index.html", route.OutputPath.Replace('\\', '/'));
    }

    [Fact]
    public async Task LoadAsync_RejectsRenderedHtmlSymlinkEscapingOutputDirectory()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        Directory.CreateDirectory(Path.Combine(outputDir, "posts", "hello"));
        var outsideDir = Path.Combine(Path.GetTempPath(), "bukit-wechat-loader-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            WriteManifest(outputDir, "content/post-1.json", "/posts/hello/");
            File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), ContentJson(body: null, route: "/posts/hello/"));
            var outsideHtml = Path.Combine(outsideDir, "secret.html");
            File.WriteAllText(outsideHtml, "<main>secret</main>");
            File.CreateSymbolicLink(Path.Combine(outputDir, "posts", "hello", "index.html"), outsideHtml);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(outputDir));

            Assert.Contains("rendered html", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("build output", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsEmptyManifestObject()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "agent-manifest.json"), "{}");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(outputDir));

        Assert.Contains("manifest", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_RejectsMissingDeclaredContentJson()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        WriteManifest(outputDir, "content/missing.json", "/posts/hello/");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(outputDir));

        Assert.Contains("content json missing", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("content/missing.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsEmptyContentJsonObject()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        WriteManifest(outputDir, "content/post-1.json", "/posts/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), "{}");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(outputDir));

        Assert.Contains("content json", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("content/post-1.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsContentJsonWithoutReviewStatus()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(Path.Combine(outputDir, "content"));
        WriteManifest(outputDir, "content/post-1.json", "/posts/hello/");
        File.WriteAllText(Path.Combine(outputDir, "content", "post-1.json"), """
{
  "id": "post-1",
  "title": "Hello",
  "route": "/posts/hello/",
  "publishedAt": "2026-01-01T00:00:00Z"
}
""");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(outputDir));

        Assert.Contains("content json", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("content/post-1.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_AcceptsValidEmptyManifest()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "agent-manifest.json"), """
{
  "schema": "https://bukit.dev/schemas/agent-manifest.v1.json",
  "schemaVersion": "1.0",
  "generatedAt": "2026-01-01T00:00:00Z",
  "documents": []
}
""");

        var context = await LoadAsync(outputDir);

        Assert.Empty(context.Routed);
    }

    [Theory]
    [InlineData("1.1", true)]
    [InlineData("1.12", true)]
    [InlineData("2.0", false)]
    [InlineData("10.0", false)]
    [InlineData("1", false)]
    [InlineData("1.", false)]
    [InlineData("1.x", false)]
    public async Task LoadAsync_AcceptsAnyV1MinorVersionWithListsAndRejectsOtherMajors(string version, bool accepted)
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "agent-manifest.json"), $$"""
{
  "schema": "https://bukit.dev/schemas/agent-manifest.v1.json",
  "schemaVersion": "{{version}}",
  "generatedAt": "2026-01-01T00:00:00Z",
  "documents": [],
  "lists": [
    { "route": "/", "language": "zh", "kind": "home", "lastModified": "2026-01-01T00:00:00Z", "representations": [{ "kind": "html", "url": "/" }] }
  ]
}
""");

        if (accepted)
        {
            Assert.Empty((await LoadAsync(outputDir)).Routed);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(outputDir));
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsDefaultManifestSymlinkEscapingOutputDirectory()
    {
        var outputDir = Path.Combine(_rootDir, "dist");
        Directory.CreateDirectory(outputDir);
        var outsideDir = Path.Combine(Path.GetTempPath(), "bukit-wechat-manifest-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideManifest = Path.Combine(outsideDir, "agent-manifest.json");
            File.WriteAllText(outsideManifest, """
{
  "schema": "https://bukit.dev/schemas/agent-manifest.v1.json",
  "schemaVersion": "1.0",
  "generatedAt": "2026-01-01T00:00:00Z",
  "documents": []
}
""");
            File.CreateSymbolicLink(Path.Combine(outputDir, "agent-manifest.json"), outsideManifest);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(outputDir));

            Assert.Contains("agent manifest", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("build output", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    private Task<WechatSyncContext> LoadAsync(string outputDir, string baseUrl = "/")
        => WechatSyncInputLoader.LoadAsync(
            _rootDir,
            outputDir,
            null,
            "Bukit",
            "https://example.com",
            baseUrl,
            null,
            new ConsoleLogger(LogLevel.Error));

    private static void WriteManifest(
        string outputDir,
        string jsonUrl,
        string route,
        string? htmlUrl = null,
        string reviewStatus = "approved")
    {
        var htmlRepresentation = htmlUrl is null
            ? string.Empty
            : ",\n        { \"kind\": \"html\", \"url\": \"" + htmlUrl + "\" }";
        File.WriteAllText(Path.Combine(outputDir, "agent-manifest.json"), $$"""
{
  "schema": "https://bukit.dev/schemas/agent-manifest.v1.json",
  "schemaVersion": "1.0",
  "generatedAt": "2026-01-01T00:00:00Z",
  "documents": [
    {
      "id": "post-1",
      "canonicalId": "post-1",
      "route": "{{route}}",
      "language": "zh",
      "reviewStatus": "{{reviewStatus}}",
      "entities": [],
      "representations": [
        { "kind": "json", "url": "{{jsonUrl}}" }{{htmlRepresentation}}
      ],
      "publishedAt": "2026-01-01T00:00:00Z"
    }
  ]
}
""");
    }

    private static string ContentJson(
        string? body,
        string route,
        string reviewStatus = "approved",
        string? expiresAt = null,
        string? syncStatus = null)
        => $$"""
{
  "id": "post-1",
  "slug": "hello",
  "canonicalUrlKey": "hello",
  "route": "{{route}}",
  "title": "Hello",
  "summary": "Summary",
  "body": {{(body is null ? "null" : "\"" + body + "\"")}},
  "language": "zh",
  "type": "post",
  "collection": "posts",
  "tags": [],
  "sections": [],
  "author": "Ali",
  "organization": null,
  "publishedAt": "2026-01-01T00:00:00Z",
  "updatedAt": null,
  "expiresAt": {{(expiresAt is null ? "null" : "\"" + expiresAt + "\"")}},
  "reviewedAt": null,
  "originalSource": null,
  "citations": [],
  "references": [],
  "syncStatus": {{(syncStatus is null ? "null" : "\"" + syncStatus + "\"")}},
  "reviewStatus": "{{reviewStatus}}",
  "credibilityScore": null,
  "qualityFlags": [],
  "media": [],
  "canonical": null
}
""";
}
