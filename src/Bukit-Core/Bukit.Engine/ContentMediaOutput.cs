using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Bukit.Config;
using Bukit.Content.Media;
using Bukit.Engine.Abstractions.Content;
using Bukit.Shared;

namespace Bukit.Engine;

// Resolves this variant's published bodies before asset preflight, retaining exactly those results.
internal sealed partial class ContentMediaOutput(BuildVariantContext context) : IContentBodyStore
{
    [GeneratedRegex(@"(^|,)\s*(?<url>[^\s,]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SrcsetUrl();
    private readonly ConcurrentDictionary<(string Id, ContentBodyRef Body), Lazy<Task<ContentBody>>> _bodies = new();
    private readonly ConcurrentDictionary<string, byte> _references = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _sharedReferences = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _sharedMediaReuseCache = new(StringComparer.Ordinal);
    // Each variant has one configured placeholder. A page can reference both its root and local copies.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _placeholderPagesByOutputDir = new(StringComparer.Ordinal);
    private sealed record RenderedPage(string Destination, HashSet<string> RootPaths);
    // Computed once per variant; RewriteUrl runs for every link in every rendered page.
    private readonly MediaConfig _effective = ContentProviderFactory.BuildEffectiveMediaConfig(context.Config.Content.Media, context.RootDir, context.MediaDownloadDir);
    private readonly string _mediaPrefix = ContentProviderFactory.BuildEffectiveMediaConfig(context.Config.Content.Media, context.RootDir, context.MediaDownloadDir).UrlBase.TrimEnd('/');
    private readonly string _baseUrl = BuildPathUtils.NormalizeBaseUrl(context.BaseUrl).TrimEnd('/');
    private readonly string _rootBaseUrl = BuildPathUtils.NormalizeBaseUrl(context.RootBaseUrl ?? context.BaseUrl).TrimEnd('/');
    private readonly Uri? _siteUrl = Uri.TryCreate(context.Config.Site.Url, UriKind.Absolute, out var site) ? site : null;

    internal ContentDocument NormalizeDocument(ContentDocument document, bool collect = false)
    {
        var fields = document.CustomFields?.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Value = RewriteValue(pair.Value.Value, collect)
        }, StringComparer.OrdinalIgnoreCase);
        var html = document.Body.Html is null ? null : RewriteHtml(document.Body.Html, collect);
        return document with
        {
            Body = document.Body with { Html = html },
            CustomFields = fields,
            Record = document.Record with
            {
                Media = [.. document.Record.Media.Select(media => media with { Url = RewriteUrl(media.Url, collect) })],
                Presentation = document.Record.Presentation with { Body = html }
            }
        };
    }

    public Task<ContentBody> GetAsync(ContentDocument document, CancellationToken cancellationToken = default)
        => _bodies.GetOrAdd((document.Id, document.Body), _ => new Lazy<Task<ContentBody>>(async () =>
        {
            var html = await ContentBodyResolver.GetHtmlAsync(document, context.BodyStore, cancellationToken);
            return new ContentBody(RewriteHtml(html, collect: true));
        })).Value;

    internal async Task ResolveAsync(IEnumerable<ContentDocument> documents, CancellationToken cancellationToken)
    {
        foreach (var document in documents)
        {
            NormalizeDocument(document, collect: true);
            await GetAsync(document, cancellationToken);
        }
    }

    internal void NormalizeIndexedPages(Dictionary<string, object> pages)
    {
        foreach (var page in pages.Values.OfType<IDictionary<string, object>>())
        {
            if (!page.TryGetValue("fields", out var fieldsValue) || fieldsValue is not IDictionary<string, object> fields)
                continue;
            foreach (var field in fields.Values.OfType<IDictionary<string, object>>())
            {
                if (!field.TryGetValue("value", out var value)) continue;
                // A plugin's read-only list (not List or array) keeps its earlier treatment: text items only.
                field["value"] = value is IReadOnlyList<object> other and not List<object?> and not object?[] and not IReadOnlyList<string>
                    ? other.Select(item => item is string text ? RewriteUrl(text, collect: true) : item).ToArray()
                    : RewriteValue(value, collect: true)!;
            }
        }
    }

    // Localized media links are rewritten (and collected for copying) at any depth, so a link inside
    // an object field, such as days[0].photo, is published as one at the top level is. A mapping or
    // list is copied only when something in it changed.
    private object? RewriteValue(object? value, bool collect)
    {
        switch (value)
        {
            case string text:
                return RewriteUrl(text, collect);
            case IReadOnlyList<string> texts:
                return texts.Select(text => RewriteUrl(text, collect)).ToArray();
            case IDictionary<string, object?> map:
                Dictionary<string, object?>? mapCopy = null;
                foreach (var (key, item) in map)
                {
                    var rewritten = RewriteValue(item, collect);
                    if (!Equals(rewritten, item))
                    {
                        mapCopy ??= new Dictionary<string, object?>(map, (map as Dictionary<string, object?>)?.Comparer ?? StringComparer.Ordinal);
                        mapCopy[key] = rewritten;
                    }
                }

                return mapCopy ?? value;
            case List<object?> list:
                List<object?>? listCopy = null;
                for (var index = 0; index < list.Count; index++)
                {
                    var rewritten = RewriteValue(list[index], collect);
                    if (!Equals(rewritten, list[index]))
                    {
                        listCopy ??= [.. list];
                        listCopy[index] = rewritten;
                    }
                }

                return listCopy ?? value;
            case object?[] array:
                object?[]? arrayCopy = null;
                for (var index = 0; index < array.Length; index++)
                {
                    var rewritten = RewriteValue(array[index], collect);
                    if (!Equals(rewritten, array[index]))
                    {
                        arrayCopy ??= [.. array];
                        arrayCopy[index] = rewritten;
                    }
                }

                return arrayCopy ?? value;
            default:
                return value;
        }
    }

    internal IReadOnlyList<string> SharedMediaDestinations
        =>
        [
            .. _sharedReferences.Keys
                .Select(path => _mediaPrefix.TrimStart('/') + "/" + path)
                .OrderBy(path => path, StringComparer.Ordinal)
        ];

    internal IReadOnlyList<AssetOutputItem> Plan(ILogger logger, CancellationToken cancellationToken)
    {
        var effective = _effective;
        var options = new DirectoryCopyOptions { IgnoreDotPrefixedFiles = true, FollowSymlinks = false };
        var candidates = Directory.Exists(effective.DownloadDir)
            ? DirectoryCopy.EnumerateFilesForSync(effective.DownloadDir, options, logger, cancellationToken).ToDictionary(item => BuildPathUtils.NormalizeRelPath(item.RelativePath), StringComparer.Ordinal)
            : new Dictionary<string, DirectoryCopyItem>(StringComparer.Ordinal);
        var items = new List<AssetOutputItem>();
        foreach (var relative in _references.Keys.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (!candidates.TryGetValue(relative, out var source))
                throw new IOException($"Referenced localized media is missing or unsafe: {_mediaPrefix}/{relative}");
            items.Add(new AssetOutputItem(source.SourcePath, _mediaPrefix.TrimStart('/') + "/" + relative,
                AssetOutputCategory.Media, source.PhysicalSourceRoot, options));
        }
        return items;
    }

    internal void ValidateOutputs(IEnumerable<AssetOutputItem> items)
    {
        var planned = items.Select(item => item.Destination).ToHashSet(OutputDestinationIdentityComparer.ForOutputRoot(context.OutputDir));
        var rootPaths = SharedMediaDestinations.ToHashSet(StringComparer.Ordinal);
        // Include current rendered HTML (including incremental skips), not stale pages in the output tree.
        foreach (var item in items.Where(item => item.Operation == AssetOutputOperation.Render && item.Destination.EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
        {
            var path = FileWriter.GetSafeFullPath(context.OutputDir, item.Destination);
            if (!File.Exists(path)) continue;
            RewriteHtml(File.ReadAllText(path), collect: true, new RenderedPage(item.Destination, rootPaths));
        }
        foreach (var relative in _references.Keys.Select(path => _mediaPrefix.TrimStart('/') + "/" + path))
        {
            if (!planned.Contains(relative) || !File.Exists(FileWriter.GetSafeFullPath(context.OutputDir, relative)))
                throw new IOException($"Referenced localized media output is missing: {relative}");
        }
        if (context.SharedAssets is { } scope)
        {
            foreach (var relative in rootPaths)
            {
                if (!File.Exists(FileWriter.GetSafeFullPath(scope.OutputRoot, relative)))
                    throw new IOException(relative == _effective.DefaultImageUrl.TrimStart('/')
                        ? MissingPlaceholderMessage(relative)
                        : $"Referenced localized media output is missing: {relative}");
            }
        }
        var placeholder = _effective.DefaultImageUrl.TrimStart('/');
        foreach (var (outputDir, pages) in _placeholderPagesByOutputDir)
        {
            if ((outputDir == context.OutputDir && !planned.Contains(placeholder)) ||
                !File.Exists(FileWriter.GetSafeFullPath(outputDir, placeholder)))
                throw new IOException(MissingPlaceholderMessage(placeholder, pages.Keys));
        }
    }

    private const int MaxPagesInMessage = 5;

    // Keeps the "Referenced localized media output is missing: <path>" start, followed by a space,
    // so tools that read the path up to the first whitespace still find it.
    private static string MissingPlaceholderMessage(string relative, IEnumerable<string>? referringPages = null)
    {
        var pages = referringPages?.Order(StringComparer.Ordinal).ToArray() ?? [];
        var shown = string.Join(", ", pages.Take(MaxPagesInMessage));
        var more = pages.Length > MaxPagesInMessage ? $" and {pages.Length - MaxPagesInMessage} more" : string.Empty;
        var referencedBy = pages.Length == 0 ? string.Empty : $" Referenced by: {shown}{more}.";
        return $"Referenced localized media output is missing: {relative} (content.media.defaultImageUrl, the placeholder " +
            "that replaces an image that could not be downloaded or has no URL; the event=media.download_failed and " +
            $"event=media.localize_summary warnings name the remote images that failed).{referencedBy} To fix: add {relative} " +
            "to the theme or site (under assets/ or static/), or set content.media.onFailure: keep to link to the original " +
            "remote image instead.";
    }

    private string RewriteHtml(string html, bool collect, RenderedPage? page = null)
    {
        // Localized image links no longer have the remote href shape recognized by the source scanner.
        var references = HtmlMediaReferenceScanner.Find(html, includeAllAnchorHrefs: true);
        var result = new StringBuilder(html.Length);
        var last = 0;
        foreach (var reference in references)
        {
            var value = WebUtility.HtmlDecode(reference.Value);
            var rewritten = reference.Kind == HtmlMediaReferenceKind.Srcset
                ? SrcsetUrl().Replace(value, match => match.Value[..(match.Groups["url"].Index - match.Index)] + RewriteHtmlUrl(match.Groups["url"].Value, collect, page))
                : RewriteHtmlUrl(value, collect, page);
            result.Append(html, last, reference.ValueStart - last);
            result.Append(WebUtility.HtmlEncode(rewritten));
            last = reference.ValueStart + reference.ValueLength;
        }
        result.Append(html, last, html.Length - last);
        return result.ToString();
    }

    private string RewriteHtmlUrl(string value, bool collect, RenderedPage? page)
    {
        if (page is not null && value.StartsWith("//", StringComparison.Ordinal))
        {
            if (_siteUrl is null || _siteUrl.Scheme is not ("http" or "https") ||
                !Uri.TryCreate(_siteUrl, value, out var resolved) || resolved.Port != _siteUrl.Port ||
                !string.Equals(resolved.IdnHost, _siteUrl.IdnHost, StringComparison.OrdinalIgnoreCase)) return value;
            value = resolved.PathAndQuery + resolved.Fragment;
        }
        return RewriteUrl(value, collect, requireFallback: true, page);
    }

    private string RewriteUrl(string value, bool collect, bool requireFallback = false, RenderedPage? page = null)
    {
        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            if (_siteUrl is null ||
                !string.Equals(_siteUrl.GetLeftPart(UriPartial.Authority), absolute.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)) return value;
            path = absolute.PathAndQuery + absolute.Fragment;
        }
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal)) return value;
        var suffixAt = path.IndexOfAny(['?', '#']);
        var suffix = suffixAt < 0 ? string.Empty : path[suffixAt..];
        path = Uri.UnescapeDataString(suffixAt < 0 ? path : path[..suffixAt]);
        foreach (var prefix in new[] { _baseUrl + _mediaPrefix, _rootBaseUrl + _mediaPrefix, _mediaPrefix }.Distinct(StringComparer.Ordinal))
        {
            if (!path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            var relative = path[(prefix.Length + 1)..];
            FileWriter.GetSafeFullPath(context.MediaDownloadDir, relative);
            if (relative.Contains('\\')) throw new IOException("Localized media URL contains an invalid path separator.");
            if (page is not null && IsRootOutputUrl(prefix, _mediaPrefix))
            {
                page.RootPaths.Add(_mediaPrefix.TrimStart('/') + "/" + relative);
                return value;
            }
            var reuseShared = page is null && CanReuseRootSharedMedia(relative);
            if (collect)
            {
                if (reuseShared) _sharedReferences.TryAdd(relative, 0);
                else _references.TryAdd(relative, 0);
            }
            return (reuseShared ? _rootBaseUrl : _baseUrl) + _mediaPrefix + "/" + string.Join('/', relative.Split('/').Select(Uri.EscapeDataString)) + suffix;
        }
        var fallback = _effective.DefaultImageUrl;
        if (path == fallback || path == _baseUrl + fallback || path == _rootBaseUrl + fallback)
        {
            var outputUrl = (context.SharedAssets is { } sharedAssets && sharedAssets.ContainsSitePath(fallback)
                ? _rootBaseUrl
                : _baseUrl) + fallback;
            if (collect && requireFallback)
                CollectPlaceholder(path, outputUrl, page);
            return outputUrl + suffix;
        }
        return value;
    }

    private void CollectPlaceholder(string path, string outputUrl, RenderedPage? page)
    {
        var referencedUrl = page is null ? outputUrl : path;
        var outputDir = IsRootOutputUrl(referencedUrl, _effective.DefaultImageUrl) ? context.SharedAssets!.OutputRoot : context.OutputDir;
        var pages = _placeholderPagesByOutputDir.GetOrAdd(outputDir, _ => new(StringComparer.Ordinal));
        if (page is not null)
            pages.TryAdd(page.Destination, 0);
    }

    private bool IsRootOutputUrl(string path, string sitePath)
        => context.SharedAssets is not null &&
           !string.Equals(_baseUrl, _rootBaseUrl, StringComparison.Ordinal) &&
           string.Equals(path, _rootBaseUrl + sitePath, StringComparison.Ordinal);

    private bool CanReuseRootSharedMedia(string relative)
    {
        if (context.SharedAssets is not { IncludeMedia: true } sharedAssets ||
            string.Equals(_baseUrl, _rootBaseUrl, StringComparison.Ordinal))
        {
            return false;
        }

        if (_sharedMediaReuseCache.TryGetValue(relative, out var cached))
        {
            return cached;
        }

        var siteRelative = _mediaPrefix.TrimStart('/') + "/" + relative;
        if (!sharedAssets.Contains(siteRelative))
        {
            _sharedMediaReuseCache.TryAdd(relative, false);
            return false;
        }

        var sourcePath = FileWriter.GetSafeFullPath(context.MediaDownloadDir, relative);
        var rootOutputPath = FileWriter.GetSafeFullPath(sharedAssets.OutputRoot, siteRelative);
        var result = File.Exists(rootOutputPath) &&
            File.Exists(sourcePath) &&
            FilesEqual(sourcePath, rootOutputPath);
        _sharedMediaReuseCache.TryAdd(relative, result);
        return result;
    }

    private static bool FilesEqual(string leftPath, string rightPath)
    {
        var leftInfo = new FileInfo(leftPath);
        var rightInfo = new FileInfo(rightPath);
        if (leftInfo.Length != rightInfo.Length)
        {
            return false;
        }

        using var left = File.OpenRead(leftPath);
        using var right = File.OpenRead(rightPath);
        Span<byte> leftBuffer = stackalloc byte[4096];
        Span<byte> rightBuffer = stackalloc byte[4096];
        while (true)
        {
            var leftRead = left.ReadAtLeast(leftBuffer, leftBuffer.Length, throwOnEndOfStream: false);
            var rightRead = right.ReadAtLeast(rightBuffer, rightBuffer.Length, throwOnEndOfStream: false);
            if (leftRead != rightRead)
            {
                return false;
            }

            if (leftRead == 0)
            {
                return true;
            }

            if (!leftBuffer[..leftRead].SequenceEqual(rightBuffer[..rightRead]))
            {
                return false;
            }
        }
    }
}
