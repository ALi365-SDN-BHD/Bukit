using Bukit.Engine.Abstractions.Content;
using Bukit.Engine.Abstractions.Plugins;
using Bukit.Engine.Feeds;
using Bukit.Engine.Primitives;
using Bukit.Rendering;

namespace Bukit.Engine.Audit;

/// <summary>
/// Answers whether a route is included in each site-wide publish output: projection results
/// win when present, otherwise the output text is searched for the route URL or canonical.
/// An output text is scanned at most once, on its first lookup, for all routes together.
/// </summary>
internal sealed class PublishOutputInclusion
{
    private readonly Dictionary<string, Dictionary<string, PublishRepresentationOutput>> _projections;
    private readonly IReadOnlyList<PublishProjectionResult> _results;
    private readonly SeoIndexEntry[] _entries;
    private readonly Dictionary<string, HashSet<string>> _hitsByOutput = new(ReferenceEqualityComparer.Instance);
    private OrdinalIgnoreCaseMultiMatcher.CompiledPatterns? _routeNeedles;
    private HashSet<string>? _knownNeedles;

    internal PublishOutputInclusion(
        IEnumerable<SeoIndexEntry> entries,
        IReadOnlyList<PublishProjectionResult>? projectionResults)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = [.. entries];
        _results = projectionResults ?? [];
        _projections = BuildProjections(_results);
    }

    internal static string SitemapLocNeedle(string canonical) => $"<loc>{SitemapUri.Encode(canonical)}</loc>";

    /// <summary>
    /// Same result as <c>outputText.Contains(needle, StringComparison.OrdinalIgnoreCase)</c> for
    /// a route URL, canonical or <see cref="SitemapLocNeedle"/>; false when either is null.
    /// </summary>
    internal bool OutputContains(string? outputText, string? needle)
    {
        if (outputText is null || needle is null)
        {
            return false;
        }

        if (!_hitsByOutput.TryGetValue(outputText, out var hits))
        {
            EnsureRouteNeedles();
            hits = _routeNeedles!.FindPresent(outputText);
            _hitsByOutput[outputText] = hits;
        }

        // Needles outside the indexed routes are not in the finder; answer them directly.
        return _knownNeedles!.Contains(needle)
            ? hits.Contains(needle)
            : outputText.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    internal bool TryGetProjected(string kind, SeoIndexEntry entry, out bool included)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var output = FindProjected(kind, entry);
        included = output?.Exists ?? false;
        return output is not null;
    }

    internal PublishDocument BuildDocument(SeoIndexEntry entry, SeoModel? model, ContentRecord? record,
        IReadOnlyList<string> schemaTypes, string baseUrl, string? languageFallback, bool merged, string? projectionStem)
        => PublishDocumentBuilder.Build(entry, model, record, schemaTypes, baseUrl, DocumentOutputs(entry, merged), languageFallback, projectionStem);

    private IEnumerable<PublishRepresentationOutput> DocumentOutputs(SeoIndexEntry entry, bool merged)
    {
        foreach (var result in _results)
        {
            if (result.Representation.IsAggregate)
            {
                // Variant rows share one file, even for list routes absent from the projection.
                // Merged rows can point at different languages' files and must match the route.
                if (result.Outputs.Count == 0) continue;
                var output = merged ? FindProjected(result.Representation.Kind, entry) : result.Outputs[0];
                if (output is not null) yield return output;
            }
            else
            {
                foreach (var output in result.Outputs.Where(x =>
                    string.Equals(x.DocumentRoute, entry.Route.Url, StringComparison.OrdinalIgnoreCase)))
                    yield return output;
            }
        }
    }

    private PublishRepresentationOutput? FindProjected(string kind, SeoIndexEntry entry)
    {
        if (_projections.TryGetValue(kind, out var byUrl) &&
            (byUrl.TryGetValue(entry.Route.Url, out var output) || byUrl.TryGetValue(entry.Canonical, out output)))
            return output;
        return null;
    }

    private void EnsureRouteNeedles()
    {
        if (_routeNeedles is not null)
        {
            return;
        }

        _knownNeedles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            AddKnown(entry.Route?.Url);
            AddKnown(entry.Canonical);
            AddKnown(entry.Canonical is null ? null : SitemapLocNeedle(entry.Canonical));
        }

        _routeNeedles = OrdinalIgnoreCaseMultiMatcher.Compile(_knownNeedles);
    }

    private void AddKnown(string? needle)
    {
        if (needle is not null)
        {
            _knownNeedles!.Add(needle);
        }
    }

    private static Dictionary<string, Dictionary<string, PublishRepresentationOutput>> BuildProjections(
        IReadOnlyList<PublishProjectionResult> projectionResults)
    {
        var result = new Dictionary<string, Dictionary<string, PublishRepresentationOutput>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in projectionResults.SelectMany(x => x.Outputs).GroupBy(x => x.Kind, StringComparer.OrdinalIgnoreCase))
        {
            result[group.Key] = group
                .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                .GroupBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.Last(), StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }
}
