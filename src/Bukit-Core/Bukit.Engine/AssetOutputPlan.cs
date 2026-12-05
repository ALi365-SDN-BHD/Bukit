using Bukit.Shared;
using Bukit.Theme;

namespace Bukit.Engine;

internal enum AssetOutputCategory
{
    Static,
    Assets,
    Media,
    Tokens,
    Render,
    Projection,
    Plugin
}

internal enum AssetOutputOperation
{
    Copy,
    Render,
    Generate
}

internal sealed record AssetOutputItem(
    string Source,
    string Destination,
    AssetOutputCategory Category,
    string? PhysicalSourceRoot = null,
    DirectoryCopyOptions? CopyOptions = null,
    AssetOutputOperation Operation = AssetOutputOperation.Copy);

internal sealed class AssetOutputPlan
{
    private AssetOutputPlan(
        IReadOnlyList<AssetOutputItem> items,
        StringComparer destinationComparer,
        IReadOnlyList<AssetOutputItem> omittedSharedItems)
    {
        Items = items;
        DestinationComparer = destinationComparer;
        OmittedSharedItems = omittedSharedItems;
    }

    internal IReadOnlyList<AssetOutputItem> Items { get; }
    internal StringComparer DestinationComparer { get; }
    internal IReadOnlyList<AssetOutputItem> OmittedSharedItems { get; }

    internal static AssetOutputPlan Create(
        AssetPipelineContext context,
        DirectoryCopyOptions copyOptions,
        ThemeTokens? tokens,
        CancellationToken cancellationToken = default)
    {
        var comparer = OutputDestinationIdentityComparer.ForOutputRoot(context.OutputDir);
        var effectiveItems = new Dictionary<(AssetOutputCategory Category, string Destination), AssetOutputItem>(
            new ItemKeyComparer(comparer));
        var renderedStaticCopyDestinations = BuildRenderedStaticCopyDestinations(context, comparer);

        AddDirectoryItems(
            effectiveItems,
            context.ParentStaticDir,
            string.Empty,
            AssetOutputCategory.Static,
            copyOptions,
            context.Logger,
            cancellationToken,
            renderedStaticCopyDestinations);
        AddDirectoryItems(
            effectiveItems,
            context.StaticDir,
            string.Empty,
            AssetOutputCategory.Static,
            copyOptions,
            context.Logger,
            cancellationToken,
            renderedStaticCopyDestinations);
        AddDirectoryItems(effectiveItems, context.ParentAssetsDir, "assets", AssetOutputCategory.Assets, copyOptions, context.Logger, cancellationToken);
        AddDirectoryItems(
            effectiveItems,
            context.AssetsDir,
            "assets",
            AssetOutputCategory.Assets,
            copyOptions,
            context.Logger,
            cancellationToken,
            include: context.ScssConfig is { Enabled: true }
                ? static candidate => !string.Equals(
                    Path.GetExtension(candidate.RelativePath),
                    ".scss",
                    StringComparison.OrdinalIgnoreCase)
                : null);
        AddDirectoryItems(
            effectiveItems,
            context.ScssOutputDir,
            NormalizeOutputPrefix(context.ScssConfig?.OutputDir ?? "assets"),
            AssetOutputCategory.Assets,
            copyOptions,
            context.Logger,
            cancellationToken);

        var mediaOptions = new DirectoryCopyOptions
        {
            IgnoreDotPrefixedFiles = true,
            FollowSymlinks = false
        };
        if (context.MediaOutputs is null)
            AddDirectoryItems(effectiveItems, context.MediaDownloadDir, "assets/uploads", AssetOutputCategory.Media, mediaOptions, context.Logger, cancellationToken);
        else
            foreach (var item in context.MediaOutputs)
                effectiveItems[(AssetOutputCategory.Media, item.Destination)] = item;

        if (tokens is not null)
        {
            var destination = BuildPathUtils.NormalizeRelPath(Path.Combine("assets", "css", "theme-tokens.css"));
            effectiveItems[(AssetOutputCategory.Tokens, destination)] = new AssetOutputItem(
                context.ThemeRoot ?? "generated theme tokens",
                destination,
                AssetOutputCategory.Tokens,
                Operation: AssetOutputOperation.Generate);
        }

        if (context.RenderEntries is not null)
        {
            foreach (var entry in context.RenderEntries)
            {
                var destination = BuildPathUtils.NormalizeRelPath(entry.Route.OutputPath);
                var category = entry.Kind == RenderEntryKind.Static
                    ? AssetOutputCategory.Static
                    : AssetOutputCategory.Render;
                effectiveItems[(category, destination)] = new AssetOutputItem(
                    entry.SourcePath ?? $"{entry.Kind.ToString().ToLowerInvariant()} route {entry.Route.Url}",
                    destination,
                    category,
                    Operation: AssetOutputOperation.Render);
            }
        }

        var items = effectiveItems.Values.Concat((context.ProjectionOutputs ?? [])
            .Where(item => item.Destination != "robots.txt" || !effectiveItems.Values.Any(existing => existing.Category == AssetOutputCategory.Static && existing.Destination == "robots.txt")))
            .Where(item => item.Category != AssetOutputCategory.Projection || item.Destination != "robots.txt" ||
                context.Manifest.OwnedOutputs.Contains("robots.txt") || !File.Exists(Path.Combine(context.OutputDir, "robots.txt")))
            .OrderBy(item => item.Destination, comparer)
            .ThenBy(item => item.Category)
            .ThenBy(item => item.Source, StringComparer.Ordinal)
            .ToArray();

        var omittedSharedItems = new List<AssetOutputItem>();
        if (context.OmittedSharedAssets is { } scope)
        {
            var kept = new List<AssetOutputItem>(items.Length);
            foreach (var item in items)
            {
                if (ShouldOmitShared(item) && scope.Contains(item.Destination))
                {
                    omittedSharedItems.Add(item);
                }
                else
                {
                    kept.Add(item);
                }
            }

            items = [.. kept];
        }

        items = FilterRootOnlyStatic(items, context.OmittedRootOnlyStatic);

        foreach (var item in items) FileWriter.GetSafeFullPath(context.OutputDir, item.Destination);
        Validate(items, comparer);
        return new AssetOutputPlan(items, comparer, omittedSharedItems);
    }

    private static AssetOutputItem[] FilterRootOnlyStatic(
        AssetOutputItem[] items,
        IReadOnlyList<string>? rootOnlyStatic)
    {
        if (rootOnlyStatic is not { Count: > 0 })
        {
            return items;
        }

        return
        [
            .. items.Where(item => item.Category != AssetOutputCategory.Static ||
                                   (!MatchesRootOnlyStatic(rootOnlyStatic, item.Destination) &&
                                    !(item.Destination.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
                                      MatchesRootOnlyStatic(rootOnlyStatic, RenderEntry.BuildOutputPathFromStaticHtmlPath(item.Destination)))))
        ];
    }

    internal static bool MatchesRootOnlyStatic(IReadOnlyList<string> entries, string relativePath)
    {
        var normalizedPath = NormalizeStaticMatchPath(relativePath);
        foreach (var raw in entries)
        {
            var normalizedEntry = NormalizeStaticMatchPath(raw);
            if (string.IsNullOrEmpty(normalizedEntry))
            {
                continue;
            }

            if (normalizedEntry.EndsWith('/'))
            {
                if (normalizedPath.StartsWith(normalizedEntry, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (normalizedPath.Equals(normalizedEntry, StringComparison.OrdinalIgnoreCase) ||
                     normalizedPath.StartsWith(normalizedEntry + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeStaticMatchPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    private static bool ShouldOmitShared(AssetOutputItem item)
        => (item.Category is AssetOutputCategory.Assets or AssetOutputCategory.Tokens or AssetOutputCategory.Static) &&
           (item.Operation is AssetOutputOperation.Copy or AssetOutputOperation.Generate);

    internal IReadOnlyList<AssetOutputItem> ForCategory(AssetOutputCategory category)
        => Items.Where(item => item.Category == category).ToArray();

    internal IReadOnlyList<AssetOutputItem> ForCopyCategory(AssetOutputCategory category)
        => Items.Where(item => item.Category == category && item.Operation == AssetOutputOperation.Copy).ToArray();

    private static void AddDirectoryItems(
        Dictionary<(AssetOutputCategory Category, string Destination), AssetOutputItem> items,
        string? sourceDir,
        string destinationPrefix,
        AssetOutputCategory category,
        DirectoryCopyOptions options,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? excludedDestinations = null,
        Func<DirectoryCopyItem, bool>? include = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            return;
        }

        foreach (var candidate in DirectoryCopy.EnumerateFilesForSync(sourceDir, options, logger, cancellationToken))
        {
            if (include is not null && !include(candidate))
            {
                continue;
            }

            var destination = BuildPathUtils.NormalizeRelPath(Path.Combine(destinationPrefix, candidate.RelativePath));
            if (excludedDestinations?.Contains(destination) == true)
            {
                continue;
            }

            items[(category, destination)] = new AssetOutputItem(
                candidate.SourcePath,
                destination,
                category,
                candidate.PhysicalSourceRoot,
                options);
        }
    }

    private static string NormalizeOutputPrefix(string outputDir)
    {
        var normalized = BuildPathUtils.NormalizeRelPath(outputDir).Trim('/');
        return normalized == "." ? string.Empty : normalized;
    }

    private static IReadOnlySet<string>? BuildRenderedStaticCopyDestinations(
        AssetPipelineContext context,
        StringComparer comparer)
    {
        if (context.RenderEntries is null || string.IsNullOrWhiteSpace(context.StaticDir))
        {
            return null;
        }

        var destinations = new HashSet<string>(comparer);
        foreach (var entry in context.RenderEntries.Where(entry =>
                     entry.Kind == RenderEntryKind.Static && !string.IsNullOrWhiteSpace(entry.SourcePath)))
        {
            var relativePath = BuildPathUtils.NormalizeRelPath(
                Path.GetRelativePath(context.StaticDir, entry.SourcePath!));
            if (Path.IsPathRooted(relativePath) || relativePath == ".." || relativePath.StartsWith("../", StringComparison.Ordinal))
            {
                continue;
            }

            destinations.Add(relativePath);
        }

        return destinations;
    }

    internal static void Validate(IReadOnlyList<AssetOutputItem> items, StringComparer comparer)
    {
        var exactCollision = items
            .GroupBy(item => item.Destination, comparer)
            .Select(group => group.ToArray())
            .FirstOrDefault(group => group.Length > 1);
        if (exactCollision is not null)
        {
            ThrowExactCollision(exactCollision);
        }

        var byDestination = items.ToDictionary(item => item.Destination, comparer);
        foreach (var descendant in items)
        {
            var separator = descendant.Destination.IndexOf('/');
            while (separator >= 0)
            {
                var ancestorPath = descendant.Destination[..separator];
                if (byDestination.TryGetValue(ancestorPath, out var ancestor))
                {
                    ThrowStructuralCollision(ancestor, descendant);
                }

                separator = descendant.Destination.IndexOf('/', separator + 1);
            }
        }
    }

    private static void ThrowExactCollision(IReadOnlyList<AssetOutputItem> collision)
    {
        var destination = collision[0].Destination;
        var owners = string.Join("; ", collision.Select(Describe));
        throw new BukitException(
            $"Asset output collision at '{destination}': {owners}.",
            DiagnosticCode.BuildAssetOutputCollision);
    }

    private static void ThrowStructuralCollision(AssetOutputItem ancestor, AssetOutputItem descendant)
    {
        throw new BukitException(
            $"Asset output collision between file '{ancestor.Destination}' ({Describe(ancestor)}) " +
            $"and descendant '{descendant.Destination}' ({Describe(descendant)}).",
            DiagnosticCode.BuildAssetOutputCollision);
    }

    private static string Describe(AssetOutputItem item)
        => $"category={item.Category.ToString().ToLowerInvariant()} source={item.Source}";

    private sealed class ItemKeyComparer(StringComparer pathComparer)
        : IEqualityComparer<(AssetOutputCategory Category, string Destination)>
    {
        public bool Equals(
            (AssetOutputCategory Category, string Destination) x,
            (AssetOutputCategory Category, string Destination) y)
            => x.Category == y.Category && pathComparer.Equals(x.Destination, y.Destination);

        public int GetHashCode((AssetOutputCategory Category, string Destination) obj)
            => HashCode.Combine(obj.Category, pathComparer.GetHashCode(obj.Destination));
    }
}
