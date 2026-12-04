using Bukit.Config;

namespace Bukit.Engine.Primitives;

/// <summary>
/// Language for a page that declares none (<c>und</c>) in its per-page public projections, SEO route map,
/// and publish audit. Both single-language builds and multilingual language variants resolve undeclared
/// content to the owning variant's site language, matching search records, feeds, and JSON-LD.
/// </summary>
internal static class ContentLanguageFallback
{
    internal const string Undetermined = "und";

    /// <summary>The active site/variant language when configured; otherwise <see langword="null"/>.</summary>
    internal static string? ForSite(SiteConfig site)
    {
        return !string.IsNullOrWhiteSpace(site.Language)
            ? site.Language.Trim()
            : null;
    }

    /// <summary>Returns <paramref name="fallback"/> when <paramref name="language"/> is blank or <c>und</c>.</summary>
    internal static string? Resolve(string? language, string? fallback)
        => !string.IsNullOrWhiteSpace(fallback) &&
           (string.IsNullOrWhiteSpace(language) || string.Equals(language, Undetermined, StringComparison.OrdinalIgnoreCase))
            ? fallback
            : language;
}
