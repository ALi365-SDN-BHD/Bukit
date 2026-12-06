using System.Text;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;
using Bukit.Routing;
using Bukit.Engine.Abstractions.Routing;
using Bukit.Engine.Abstractions.Plugins;
namespace Bukit.Engine.Plugins.BuiltIn;

internal static class TaxonomyPageCreator
{
    internal static IReadOnlyList<RoutedContentDocument> CreateKind(
        string baseUrlPrefix,
        string kind,
        string? routePrefix,
        string title,
        string? description,
        string singularTitlePrefix,
        Dictionary<string, TaxonomyTerm> terms,
        string indexTemplate,
        string termTemplate,
        bool emitContentHtml,
        int pageSize,
        bool indexEnabled,
        bool hierarchical,
        string? language,
        string outputPathEncoding,
        string emptyTerms = "render")
    {
        var hierarchy = hierarchical
            ? TaxonomyHierarchyBuilder.BuildHierarchy(terms)
            : new Dictionary<string, TaxonomyHierarchyBuilder.HierarchyInfo>(StringComparer.OrdinalIgnoreCase);
        var derived = new List<RoutedContentDocument>();
        var normalizedRoutePrefix = NormalizeRoutePrefix(kind, routePrefix);
        var items = terms.Values
            .OrderByDescending(x => x.Weight)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var emptyMode = NormalizeEmptyTerms(emptyTerms);
        if (emptyMode == "skip")
        {
            // Keep empty parents that still have child terms, so hierarchy links resolve.
            items =
            [
                .. items.Where(t => t.Pages.Count > 0 ||
                                    (hierarchy.TryGetValue(t.Slug, out var info) && info.Children.Count > 0))
            ];
        }

        var publishAt = items
            .SelectMany(t => t.Pages)
            .Select(p => p.PublishAt)
            .DefaultIfEmpty(DateTimeOffset.UnixEpoch)
            .Max();
        if (indexEnabled)
        {
            var visibleTerms = items.Where(t => t.IsVisible).ToList();
            derived.Add(CreateIndexPage(baseUrlPrefix, kind, normalizedRoutePrefix, title, description, visibleTerms, hierarchy, indexTemplate, publishAt, emitContentHtml, language, outputPathEncoding));
        }

        foreach (var term in items)
        {
            var hi = hierarchy.TryGetValue(term.Slug, out var h) ? h : null;
            if (term.Pages.Count == 0)
            {
                derived.Add(CreateTermPage(
                    baseUrlPrefix,
                    kind,
                    normalizedRoutePrefix,
                    singularTitlePrefix,
                    term,
                    hi,
                    termTemplate,
                    publishAt,
                    emitContentHtml,
                    pageSize,
                    page: 1,
                    totalPages: 1,
                    items: Array.Empty<TaxonomyPage>(),
                    language,
                    outputPathEncoding,
                    noindex: emptyMode == "noindex"));
                continue;
            }

            var totalPages = (int)Math.Ceiling(term.Pages.Count / (double)pageSize);
            for (var page = 1; page <= totalPages; page++)
            {
                var skip = (page - 1) * pageSize;
                var chunk = term.Pages.Skip(skip).Take(pageSize).ToList();
                var pagePublishAt = chunk.Count == 0 ? publishAt : chunk.Max(x => x.PublishAt);
                derived.Add(CreateTermPage(
                    baseUrlPrefix,
                    kind,
                    normalizedRoutePrefix,
                    singularTitlePrefix,
                    term,
                    hi,
                    termTemplate,
                    pagePublishAt,
                    emitContentHtml,
                    pageSize,
                    page,
                    totalPages,
                    chunk,
                    language,
                    outputPathEncoding));
            }
        }

        return derived;
    }

    internal static RoutedContentDocument CreateIndexPage(
        string baseUrlPrefix,
        string kind,
        string routePrefix,
        string title,
        string? description,
        IReadOnlyList<TaxonomyTerm> terms,
        IReadOnlyDictionary<string, TaxonomyHierarchyBuilder.HierarchyInfo> hierarchy,
        string template,
        DateTimeOffset publishAt,
        bool emitContentHtml,
        string? language,
        string outputPathEncoding)
    {
        var html = string.Empty;
        if (emitContentHtml)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<ul>");
            foreach (var term in terms)
            {
                var href = $"{baseUrlPrefix}{BuildTermUrl(routePrefix, term.Slug)}";
                sb.AppendLine($"  <li><a href=\"{EscapeAttr(href)}\">{EscapeHtml(term.DisplayName)}</a> <small>({term.Pages.Count})</small></li>");
            }
            sb.AppendLine("</ul>");
            html = sb.ToString();
        }

        var url = BuildIndexUrl(routePrefix);
        var outputPath = RoutePathBuilder.BuildOutputPathFromUrl(url, outputPathEncoding);
        var route = new RouteInfo(url, outputPath, template);
        var meta = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "derived",
            ["collection"] = "page",
            ["summary"] = TaxonomyMetadataFormatter.FormatIndexSummary(title, description, language)
        };

        var termsValue = new List<object>(terms.Count);
        foreach (var term in terms)
        {
            var entry = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = term.DisplayName,
                ["slug"] = term.Slug,
                ["url"] = BuildTermUrl(routePrefix, term.Slug),
                ["count"] = term.Pages.Count
            };
            if (!string.IsNullOrWhiteSpace(term.Description))
            {
                entry["description"] = term.Description;
            }
            if (!string.IsNullOrWhiteSpace(term.Image))
            {
                entry["image"] = term.Image;
            }
            if (term.Weight != 0)
            {
                entry["weight"] = term.Weight;
            }
            if (!string.IsNullOrWhiteSpace(term.ParentSlug))
            {
                entry["parent"] = term.ParentSlug;
            }
            if (term.Aliases is { Count: > 0 })
            {
                entry["aliases"] = term.Aliases;
            }
            if (hierarchy.TryGetValue(term.Slug, out var hi))
            {
                if (hi.Children.Count > 0)
                {
                    entry["children"] = hi.Children;
                }
                if (hi.Ancestors.Count > 0)
                {
                    entry["ancestors"] = hi.Ancestors;
                }
            }
            termsValue.Add(entry);
        }

        var fields = new Dictionary<string, ContentField>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = new ContentField("text", "derived"),
            ["collection"] = new ContentField("text", "page"),
            ["summary"] = new ContentField("text", meta["summary"]),
            ["taxonomy"] = new ContentField("object", new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["kind"] = kind,
                ["is_index"] = true,
                ["route_prefix"] = routePrefix,
                ["routePrefix"] = routePrefix,
                ["url"] = url
            }),
            ["terms"] = new ContentField("list", termsValue)
        };

        var document = DerivedContentDocumentFactory.Create(
            id: $"{kind}-index",
            title: title,
            slug: kind,
            publishAt: publishAt,
            body: new ContentBodyRef(Html: html),
            customFields: fields,
            language: language);

        return new RoutedContentDocument(document, route, publishAt);
    }

    internal static RoutedContentDocument CreateTermPage(
        string baseUrlPrefix,
        string kind,
        string routePrefix,
        string singularTitlePrefix,
        TaxonomyTerm term,
        TaxonomyHierarchyBuilder.HierarchyInfo? hierarchyInfo,
        string template,
        DateTimeOffset publishAt,
        bool emitContentHtml,
        int pageSize,
        int page,
        int totalPages,
        IReadOnlyList<TaxonomyPage> items,
        string? language,
        string outputPathEncoding,
        bool noindex = false)
    {
        var html = string.Empty;
        if (emitContentHtml)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<ul>");

            foreach (var pageItem in items)
            {
                var href = $"{baseUrlPrefix}{pageItem.Url}";
                sb.AppendLine($"  <li><a href=\"{EscapeAttr(href)}\">{EscapeHtml(pageItem.Title)}</a></li>");
            }

            sb.AppendLine("</ul>");
            html = sb.ToString();
        }

        var isFirstPage = page <= 1;
        var url = isFirstPage
            ? BuildTermUrl(routePrefix, term.Slug)
            : BuildTermPageUrl(routePrefix, term.Slug, page);
        var outputPath = RoutePathBuilder.BuildOutputPathFromUrl(url, outputPathEncoding);
        var route = new RouteInfo(url, outputPath, template);
        var meta = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "derived",
            ["collection"] = "page",
            ["summary"] = TaxonomyMetadataFormatter.FormatTermSummary(kind, singularTitlePrefix, term, page, pageSize, totalPages, language)
        };

        var itemsValue = new List<object>(items.Count);
        foreach (var pageItem in items)
        {
            var obj = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = pageItem.Id,
                ["title"] = pageItem.Title,
                ["url"] = pageItem.Url,
                ["publish_date"] = pageItem.PublishAt.DateTime
            };
            if (!string.IsNullOrWhiteSpace(pageItem.Summary))
            {
                obj["summary"] = pageItem.Summary!;
            }

            if (pageItem.Extra is not null)
            {
                var fieldsValue = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in pageItem.Extra)
                {
                    if (!obj.ContainsKey(kv.Key))
                    {
                        obj[kv.Key] = kv.Value;
                    }

                    fieldsValue[kv.Key] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["type"] = InferContentFieldType(kv.Value),
                        ["value"] = kv.Value
                    };
                }

                if (fieldsValue.Count > 0)
                {
                    obj["fields"] = fieldsValue;
                }
            }

            itemsValue.Add(obj);
        }

        var taxonomyValue = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = kind,
            ["term"] = term.DisplayName,
            ["slug"] = term.Slug,
            ["route_prefix"] = routePrefix,
            ["routePrefix"] = routePrefix,
            ["url"] = url,
            ["count"] = term.Pages.Count
        };
        if (!string.IsNullOrWhiteSpace(term.Description))
        {
            taxonomyValue["description"] = term.Description;
        }
        if (!string.IsNullOrWhiteSpace(term.I18nKey))
        {
            taxonomyValue["i18n_key"] = term.I18nKey;
        }
        if (!string.IsNullOrWhiteSpace(term.Image))
        {
            taxonomyValue["image"] = term.Image;
        }
        if (term.Weight != 0)
        {
            taxonomyValue["weight"] = term.Weight;
        }
        if (!string.IsNullOrWhiteSpace(term.ParentSlug))
        {
            taxonomyValue["parent"] = term.ParentSlug;
        }
        if (term.Aliases is { Count: > 0 })
        {
            taxonomyValue["aliases"] = term.Aliases;
        }
        if (hierarchyInfo is not null)
        {
            if (hierarchyInfo.Children.Count > 0)
            {
                taxonomyValue["children"] = hierarchyInfo.Children;
            }
            if (hierarchyInfo.Ancestors.Count > 0)
            {
                taxonomyValue["ancestors"] = hierarchyInfo.Ancestors;
            }
        }

        var paginationValue = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["page"] = page,
            ["page_size"] = pageSize,
            ["total"] = term.Pages.Count,
            ["total_items"] = term.Pages.Count,
            ["total_pages"] = totalPages,
            ["has_prev"] = page > 1,
            ["has_next"] = page < totalPages,
            ["prev_url"] = page > 1
                ? page == 2
                    ? BuildTermUrl(routePrefix, term.Slug)
                    : BuildTermPageUrl(routePrefix, term.Slug, page - 1)
                : null,
            ["next_url"] = page < totalPages
                ? BuildTermPageUrl(routePrefix, term.Slug, page + 1)
                : null
        };

        var fields = new Dictionary<string, ContentField>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = new ContentField("text", "derived"),
            ["collection"] = new ContentField("text", "page"),
            ["summary"] = new ContentField("text", meta["summary"]),
            ["items"] = new ContentField("list", itemsValue),
            ["taxonomy"] = new ContentField("object", taxonomyValue),
            ["pagination"] = new ContentField("object", paginationValue)
        };
        if (noindex)
        {
            // Read by ContentDocument as publish.NoIndex: robots noindex and no sitemap entry.
            fields["noindex"] = new ContentField("bool", true);
        }

        var document = DerivedContentDocumentFactory.Create(
            id: page <= 1 ? $"{kind}-{term.Slug}" : $"{kind}-{term.Slug}-page-{page}",
            title: TaxonomyMetadataFormatter.FormatTermTitle(
                singularTitlePrefix,
                term.DisplayName,
                page,
                pageSize,
                totalPages,
                term.Pages.Count,
                language),
            slug: term.Slug,
            publishAt: publishAt,
            body: new ContentBodyRef(Html: html),
            customFields: fields,
            language: language);

        return new RoutedContentDocument(document, route, publishAt);
    }

    internal static string NormalizeEmptyTerms(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "noindex" or "skip" ? normalized : "render";
    }

    internal static string EscapeHtml(string value)
    {
        return (value ?? string.Empty)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&#39;", StringComparison.Ordinal);
    }

    internal static string EscapeAttr(string value)
    {
        return EscapeHtml(value);
    }

    private static string InferContentFieldType(object? value)
    {
        return value switch
        {
            null => "object",
            string => "text",
            bool => "boolean",
            int or long or float or double or decimal => "number",
            DateTime or DateTimeOffset => "date",
            IReadOnlyDictionary<string, object> or IDictionary<string, object> => "object",
            IEnumerable<object> => "list",
            _ => "object"
        };
    }

    internal static string NormalizeRoutePrefix(string kind, string? routePrefix)
    {
        var value = string.IsNullOrWhiteSpace(routePrefix)
            ? "/" + (kind ?? string.Empty).Trim().Trim('/')
            : routePrefix.Trim();

        if (!value.StartsWith("/", StringComparison.Ordinal))
        {
            value = "/" + value;
        }

        value = value.TrimEnd('/');
        return string.IsNullOrWhiteSpace(value) ? "/" : value;
    }

    internal static string BuildIndexUrl(string routePrefix)
    {
        return routePrefix == "/" ? "/" : routePrefix + "/";
    }

    internal static string BuildTermUrl(string routePrefix, string termSlug)
    {
        var prefix = routePrefix == "/" ? string.Empty : routePrefix;
        return $"{prefix}/{termSlug}/";
    }

    internal static string BuildTermPageUrl(string routePrefix, string termSlug, int page)
    {
        var prefix = routePrefix == "/" ? string.Empty : routePrefix;
        return $"{prefix}/{termSlug}/page/{page}/";
    }
}
