using System.Text.Json;
using Bukit.Config;
using Bukit.Content;
using Bukit.Engine.Abstractions.Content;

namespace Bukit.Engine;

internal sealed class RoutesReportWriter : IBuildReportWriter
{
    public string Name => "routes";

    public void Write(BuildReportWriterContext context)
    {
        var entries = BuildRouteEntries(context.Config.Site, context.Variants);
        using var stream = File.Create(Path.Combine(context.ReportDir, "routes.json"));
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        BuildReporter.WriteArtifactContract(writer, BuildReporter.RoutesReportSchema);
        writer.WritePropertyName("routes");
        writer.WriteStartArray();
        foreach (var entry in entries)
        {
            writer.WriteStartObject();
            writer.WriteString("url", entry.Url);
            writer.WriteString("outputPath", BuildReporter.NormalizePath(entry.OutputPath));
            writer.WriteString("template", BuildReporter.NormalizePath(entry.Template));
            writer.WriteString("source", entry.Source);
            writer.WriteString("kind", entry.Kind);
            writer.WriteString("language", entry.Language);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static IReadOnlyList<RouteReportEntry> BuildRouteEntries(
        SiteConfig site,
        IReadOnlyList<BuildVariantResult> variants)
    {
        var layout = I18nOutputLayout.For(site);
        var entries = new List<RouteReportEntry>();
        foreach (var variant in variants)
        {
            var outputPrefix = layout.RelativeOutputPrefix(variant.Language);
            foreach (var route in variant.RoutedDocuments.Concat(variant.DerivedDocuments))
            {
                entries.Add(new RouteReportEntry(
                    I18nRootProjectionPath.CombineBaseUrl(variant.BaseUrl, route.Route.Url),
                    CombineOutputPath(outputPrefix, route.Route.OutputPath),
                    route.Route.Template,
                    GetSource(route.Document),
                    GetKind(route.Document),
                    variant.Language));
            }

            foreach (var route in variant.StaticRoutes)
            {
                entries.Add(new RouteReportEntry(
                    I18nRootProjectionPath.CombineBaseUrl(variant.BaseUrl, route.Url),
                    CombineOutputPath(outputPrefix, route.OutputPath),
                    route.Template,
                    null,
                    "static",
                    variant.Language));
            }

            foreach (var plugin in variant.PluginOutputs)
            {
                var pluginUrl = BuildPluginRouteUrl(plugin.Path);
                entries.Add(new RouteReportEntry(
                    string.IsNullOrEmpty(pluginUrl)
                        ? string.Empty
                        : I18nRootProjectionPath.CombineBaseUrl(variant.BaseUrl, pluginUrl),
                    CombineOutputPath(outputPrefix, plugin.Path),
                    string.Empty,
                    plugin.Plugin,
                    "plugin",
                    variant.Language));
            }
        }

        return
        [
            .. entries
                .OrderBy(entry => entry.Url, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Language, StringComparer.OrdinalIgnoreCase)
        ];
    }

    private static string CombineOutputPath(string outputPrefix, string path)
    {
        var normalized = BuildReporter.NormalizePath(path).TrimStart('/');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        var prefix = outputPrefix.Trim('/');
        return string.IsNullOrEmpty(prefix) ? normalized : $"{prefix}/{normalized}";
    }

    private static string BuildPluginRouteUrl(string outputPath)
    {
        var normalizedPath = BuildReporter.NormalizePath(outputPath);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return string.Empty;
        }

        return "/" + normalizedPath.TrimStart('/');
    }

    private static string? GetSource(ContentDocument document)
    {
        foreach (var key in new[] { "source", "sourcePath", "path", "file" })
        {
            var value = ContentFieldReader.GetText(document.CustomFields, key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string GetKind(ContentDocument document)
    {
        return ContentFieldReader.GetCollection(document);
    }

    private sealed record RouteReportEntry(
        string Url,
        string OutputPath,
        string Template,
        string? Source,
        string Kind,
        string Language);
}
