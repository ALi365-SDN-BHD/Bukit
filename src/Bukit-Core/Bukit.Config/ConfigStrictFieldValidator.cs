using Bukit.Shared;
using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace Bukit.Config;

internal static class ConfigStrictFieldValidator
{
    private static readonly HashSet<string> RootKeys = Set("site", "content", "build", "theme", "taxonomy", "logging", "deploy", "miniprogram");
    private static readonly HashSet<string> SiteKeys = Set(
        "name", "title", "url", "description", "seo", "analytics", "autoSummary", "autoSummaryMaxLength",
        "baseUrl", "outputPathEncoding", "languages", "defaultLanguage",
        "defaultLanguageInSubdir", "defaultLanguageRedirect", "defaultLanguageLegacyRedirects", "sitemapMode",
        "searchIncludeDerived", "pluginFailMode", "deriveConflictPolicy",
        "timezone", "permalinks", "collections", "plugins", "feed",
        "sitemapDetail", "pagination", "search", "related", "queries", "menus", "sharedAssets", "i18n");
    private static readonly HashSet<string> ContentKeys = Set("sources", "media", "modelSchema", "routeMetadata", "ordering", "links", "derivedFields");
    private static readonly HashSet<string> ContentLinkKeys = Set("collection", "field", "target", "select", "backref");
    private static readonly HashSet<string> ContentLinkTargetKeys = Set("collection", "key");
    private static readonly HashSet<string> ContentLinkBackrefKeys = Set("name", "limit", "select");
    private static readonly HashSet<string> BuildKeys = Set(
        "output", "clean", "draft", "listPageContentMode", "schemaFailMode", "fingerprintMode",
        "publishDotFiles", "followSymlinks", "languageJobs", "templateLoopLimit", "report");
    private static readonly HashSet<string> BuildReportKeys = Set("enabled", "securityFailMode");
    private static readonly HashSet<string> ThemeKeys = Set(
        "name", "layouts", "assets", "static", "staticTemplate", "rootOnlyStatic", "params", "shortcodes",
        "components", "scss", "images", "componentValidation");
    private static readonly HashSet<string> TaxonomyKeys = Set(
        "kinds", "outputMode", "itemFields", "pageSize", "indexEnabled", "pinField", "pinOrderField", "emptyTerms", "tieBreakField", "tieBreakOrder",
        "pinFieldBySource", "pinOrderFieldBySource");
    private static readonly HashSet<string> LoggingKeys = Set("level");
    private static readonly HashSet<string> MiniProgramKeys = Set("enabled", "outputDir", "maxListItems", "datasets");
    private static readonly HashSet<string> MiniProgramDatasetKeys = Set(
        "name", "kind", "source", "module", "scope", "menu", "taxonomy", "fields", "listFields", "detailFields", "sort", "required", "types");
    private static readonly HashSet<string> MiniProgramSortKeys = Set("field", "order");
    private static readonly HashSet<string> DeployKeys = Set("provider", "branch", "message", "repo", "cname", "keepHistory");

    internal static void Validate(YamlMappingNode root)
    {
        RequireOnly(root, RootKeys, "root");

        if (Map(root, "site", "site") is { } site) ValidateSite(site);
        if (Map(root, "content", "content") is { } content) ValidateContent(content);
        if (Map(root, "build", "build") is { } build) ValidateBuild(build);
        if (Map(root, "theme") is { } theme) ValidateTheme(theme);
        if (Map(root, "taxonomy") is { } taxonomy) ValidateTaxonomy(taxonomy);
        if (Map(root, "logging") is { } logging) RequireOnly(logging, LoggingKeys, "logging");
        if (Map(root, "deploy") is { } deploy) RequireOnly(deploy, DeployKeys, "deploy");
        if (Map(root, "miniprogram") is { } miniProgram) ValidateMiniProgram(miniProgram);
    }

    private static void ValidateMiniProgram(YamlMappingNode miniProgram)
    {
        RequireOnly(miniProgram, MiniProgramKeys, "miniprogram");
        RequireBooleanIfPresent(miniProgram, "enabled", "miniprogram.enabled");
        RequireIntegerIfPresent(miniProgram, "maxListItems", "miniprogram.maxListItems");
        RequireScalarIfPresent(miniProgram, "outputDir", "miniprogram.outputDir");
        if (Seq(miniProgram, "datasets", "miniprogram.datasets") is not { } datasets)
        {
            return;
        }

        ValidateSequenceMappings(datasets, MiniProgramDatasetKeys, "miniprogram.datasets", ValidateMiniProgramDataset);
    }

    private static void ValidateMiniProgramDataset(YamlMappingNode dataset, string path)
    {
        if (Map(dataset, "sort", $"{path}.sort") is { } sort)
        {
            RequireOnly(sort, MiniProgramSortKeys, $"{path}.sort");
        }

        if (Map(dataset, "types", $"{path}.types") is { } types)
        {
            ValidateMiniProgramTypes(types, $"{path}.types");
        }
    }

    // A type is a scalar name or { type, fields }, where fields nests more types for object and object[].
    private static void ValidateMiniProgramTypes(YamlMappingNode types, string path)
    {
        foreach (var child in types.Children)
        {
            var childPath = $"{path}.{KeyName(child.Key, path)}";
            switch (child.Value)
            {
                case YamlScalarNode:
                    break;
                case YamlMappingNode type:
                    // Checked here rather than with RequireOnly: types is a dynamic map, so its paths have no fixed whitelist.
                    if (type.Children.Keys.Select(key => KeyName(key, childPath)).FirstOrDefault(key => key is not ("type" or "fields")) is { } unknown)
                    {
                        throw new ConfigException($"Unknown config field '{childPath}.{unknown}'.", DiagnosticCode.ConfigInvalidValue);
                    }

                    RequireScalarIfPresent(type, "type", $"{childPath}.type");
                    if (Map(type, "fields", $"{childPath}.fields") is { } fields)
                    {
                        ValidateMiniProgramTypes(fields, $"{childPath}.fields");
                    }

                    break;
                default:
                    throw KindMismatch(childPath, "scalar or mapping", child.Value);
            }
        }
    }

    private static void ValidateSite(YamlMappingNode site)
    {
        if (site.Children.ContainsKey(new YamlScalarNode("language")))
        {
            throw new ConfigException(
                "site.language was removed; write languages: [<code>] instead, for example languages: [en].",
                DiagnosticCode.ConfigInvalidValue);
        }

        RequireOnly(site, SiteKeys, "site");
        if (Map(site, "sharedAssets") is { } sharedAssets)
        {
            RequireOnly(sharedAssets, Set("enabled", "paths", "includeMedia"), "site.sharedAssets");
            RequireBooleanIfPresent(sharedAssets, "enabled", "site.sharedAssets.enabled");
            RequireBooleanIfPresent(sharedAssets, "includeMedia", "site.sharedAssets.includeMedia");
            _ = Seq(sharedAssets, "paths", "site.sharedAssets.paths");
        }

        if (Map(site, "i18n") is { } i18n) ValidateSiteI18n(i18n);

        if (Map(site, "collections") is { } collections) ValidateCollections(collections);
        if (Map(site, "queries", "site.queries") is { } queries) ValidateSiteQueries(queries);

        if (Map(site, "seo") is { } seo) ValidateSeo(seo);
        if (site.Children.TryGetValue(new YamlScalarNode("analytics"), out var analyticsNode))
        {
            if (analyticsNode is not YamlMappingNode analytics)
            {
                throw new ConfigException("site.analytics must be a mapping.", DiagnosticCode.ConfigInvalidValue);
            }

            RequireOnly(analytics, Set("enabled", "productionOnly", "consent", "csp", "providers"), "site.analytics");
            RequireBooleanIfPresent(analytics, "enabled", "site.analytics.enabled");
            RequireBooleanIfPresent(analytics, "productionOnly", "site.analytics.productionOnly");
            ValidateAnalyticsConsent(analytics);
            ValidateAnalyticsCsp(analytics);
            if (analytics.Children.TryGetValue(new YamlScalarNode("providers"), out var providersNode))
            {
                if (providersNode is not YamlSequenceNode providers)
                {
                    throw new ConfigException("site.analytics.providers must be a sequence.", DiagnosticCode.ConfigInvalidValue);
                }

                ValidateSequenceMappings(
                    providers,
                    Set("type", "measurementId", "containerId", "domain", "snippetMode", "websiteId", "scriptUrl"),
                    "site.analytics.providers",
                    ValidateAnalyticsProviderFields);
            }
        }
        if (site.Children.TryGetValue(new YamlScalarNode("plugins"), out var pluginsNode))
        {
            if (pluginsNode is not YamlMappingNode plugins)
            {
                throw new ConfigException("site.plugins must be a mapping.", DiagnosticCode.ConfigInvalidValue);
            }

            ValidatePluginToggles(plugins);
        }
        if (Map(site, "feed") is { } feed) RequireOnly(feed, Set("mode", "formats", "limit", "path"), "site.feed");
        if (Map(site, "search") is { } search) RequireOnly(search, Set("mode", "route", "ui", "uiTheme", "placeholderText", "maxContentLength"), "site.search");
        if (Map(site, "related") is { } related)
        {
            RequireOnly(related, Set("enabled", "threshold", "limit", "indices", "collections"), "site.related");
            if (Seq(related, "indices") is { } indices)
            {
                ValidateSequenceMappings(indices, Set("name", "field", "weight"), "site.related.indices");
            }

            if (Map(related, "collections", "site.related.collections") is { } relatedCollections)
            {
                foreach (var (collection, rules) in MappingChildren(relatedCollections, "site.related.collections"))
                {
                    RequireOnly(rules, Set("threshold", "limit", "indices"), $"site.related.collections.{collection}");
                    if (Seq(rules, "indices", $"site.related.collections.{collection}.indices") is { } collectionIndices)
                    {
                        ValidateSequenceMappings(collectionIndices, Set("name", "field", "weight"), $"site.related.collections.{collection}.indices");
                    }
                }
            }
        }

        if (Map(site, "sitemapDetail") is { } sitemap) RequireOnly(sitemap, Set("defaultPriority", "defaultChangefreq", "imageEnabled", "videoEnabled"), "site.sitemapDetail");
        if (Map(site, "pagination") is { } pagination) RequireOnly(pagination, Set("enabled", "pageSize"), "site.pagination");
        if (Map(site, "menus") is { } menus) ValidateMenus(menus);
    }

    private static void ValidateAnalyticsCsp(YamlMappingNode analytics)
    {
        if (!analytics.Children.TryGetValue(new YamlScalarNode("csp"), out var cspNode))
        {
            return;
        }

        if (cspNode is not YamlMappingNode csp)
        {
            throw new ConfigException(
                "site.analytics.csp must be a mapping.",
                DiagnosticCode.ConfigInvalidValue);
        }

        RequireOnly(csp, Set("mode"), "site.analytics.csp");
        RequireScalarIfPresent(csp, "mode", "site.analytics.csp.mode");
    }

    private static void ValidateAnalyticsConsent(YamlMappingNode analytics)
    {
        if (!analytics.Children.TryGetValue(new YamlScalarNode("consent"), out var consentNode))
        {
            return;
        }

        if (consentNode is not YamlMappingNode consent)
        {
            throw new ConfigException(
                "site.analytics.consent must be a mapping.",
                DiagnosticCode.ConfigInvalidValue);
        }

        RequireOnly(consent, Set("google"), "site.analytics.consent");
        if (!consent.Children.TryGetValue(new YamlScalarNode("google"), out var googleNode))
        {
            return;
        }

        if (googleNode is not YamlMappingNode google)
        {
            throw new ConfigException(
                "site.analytics.consent.google must be a mapping.",
                DiagnosticCode.ConfigInvalidValue);
        }

        RequireOnly(google, Set("mode", "defaults", "waitForUpdateMs"), "site.analytics.consent.google");
        RequireScalarIfPresent(google, "mode", "site.analytics.consent.google.mode");
        RequireIntegerIfPresent(google, "waitForUpdateMs", "site.analytics.consent.google.waitForUpdateMs");
        if (!google.Children.TryGetValue(new YamlScalarNode("defaults"), out var defaultsNode))
        {
            return;
        }

        if (defaultsNode is not YamlMappingNode defaults)
        {
            throw new ConfigException(
                "site.analytics.consent.google.defaults must be a mapping.",
                DiagnosticCode.ConfigInvalidValue);
        }

        RequireOnly(
            defaults,
            Set("adStorage", "analyticsStorage", "adUserData", "adPersonalization"),
            "site.analytics.consent.google.defaults");
        RequireScalarIfPresent(defaults, "adStorage", "site.analytics.consent.google.defaults.adStorage");
        RequireScalarIfPresent(defaults, "analyticsStorage", "site.analytics.consent.google.defaults.analyticsStorage");
        RequireScalarIfPresent(defaults, "adUserData", "site.analytics.consent.google.defaults.adUserData");
        RequireScalarIfPresent(defaults, "adPersonalization", "site.analytics.consent.google.defaults.adPersonalization");
    }

    private static void ValidateAnalyticsProviderFields(YamlMappingNode provider, string path)
    {
        var type = provider.Children.TryGetValue(new YamlScalarNode("type"), out var typeNode) &&
                   typeNode is YamlScalarNode typeScalar
            ? typeScalar.Value
            : null;
        var allowedFields = type switch
        {
            "google-analytics" => Set("type", "measurementId"),
            "google-tag-manager" => Set("type", "containerId"),
            "plausible" => Set("type", "domain", "snippetMode", "scriptUrl"),
            "umami" => Set("type", "websiteId", "scriptUrl"),
            _ => null
        };

        if (allowedFields is not null)
        {
            RequireOnly(provider, allowedFields, path);
        }
    }

    private static void ValidatePluginToggles(YamlMappingNode plugins)
    {
        foreach (var child in plugins.Children)
        {
            var name = KeyName(child.Key, "site.plugins");
            if (child.Value is YamlMappingNode plugin)
            {
                var path = $"site.plugins.{name}";
                RequireOnly(plugin, Set("enabled", "options"), path);
                RequireBooleanIfPresent(plugin, "enabled", $"{path}.enabled");
                if (plugin.Children.TryGetValue(new YamlScalarNode("options"), out var options) &&
                    options is not YamlMappingNode)
                {
                    throw new ConfigException($"{path}.options must be a mapping.", DiagnosticCode.ConfigInvalidValue);
                }

                if (options is YamlMappingNode optionsMap)
                {
                    ValidateObjectMap(optionsMap, $"{path}.options");
                }

                continue;
            }

            if (child.Value is YamlScalarNode scalar &&
                bool.TryParse(scalar.Value?.Trim(), out _))
            {
                continue;
            }

            throw new ConfigException(
                $"site.plugins.{name} must be a mapping or boolean.",
                DiagnosticCode.ConfigInvalidValue);
        }
    }

    private static void RequireBooleanIfPresent(YamlMappingNode node, string key, string path)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var child))
        {
            return;
        }

        if (child is YamlScalarNode scalar && bool.TryParse(scalar.Value?.Trim(), out _))
        {
            return;
        }

        throw new ConfigException($"{path} must be a boolean.", DiagnosticCode.ConfigInvalidValue);
    }

    private static void RequireScalarIfPresent(YamlMappingNode node, string key, string path)
    {
        if (node.Children.TryGetValue(new YamlScalarNode(key), out var child) && child is not YamlScalarNode)
        {
            throw new ConfigException($"{path} must be a scalar.", DiagnosticCode.ConfigInvalidValue);
        }
    }

    private static void RequireIntegerIfPresent(
        YamlMappingNode node,
        string key,
        string path,
        DiagnosticCode code = DiagnosticCode.ConfigInvalidValue)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var child))
        {
            return;
        }

        if (child is YamlScalarNode scalar &&
            int.TryParse(scalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return;
        }

        throw new ConfigException($"{path} must be an integer.", code);
    }

    private static void ValidateSeo(YamlMappingNode seo)
    {
        RequireOnly(seo, Set(
            "enabled", "renderMode", "diagnostics",
            "homeTitleTemplate", "pageTitleTemplate", "titleSeparator",
            "defaultImage", "twitterSite", "defaultAuthor", "defaultAuthorType",
            "organization", "robotsTxt", "schema", "geo", "authors"), "site.seo");
        if (Map(seo, "authors") is { } authors)
        {
            foreach (var (name, author) in MappingChildren(authors, "site.seo.authors"))
            {
                RequireOnly(author, Set("name", "type", "url", "image", "sameAs"), $"site.seo.authors.{name}");
            }
        }

        if (Map(seo, "organization") is { } organization) RequireOnly(organization, Set("type", "name", "url", "logo", "sameAs"), "site.seo.organization");
        if (Map(seo, "robotsTxt") is { } robots)
        {
            RequireOnly(robots, Set("enabled", "contentSignal"), "site.seo.robotsTxt");
            if (Map(robots, "contentSignal") is { } contentSignal) RequireOnly(contentSignal, Set("search", "aiInput", "aiTrain"), "site.seo.robotsTxt.contentSignal");
        }
        if (Map(seo, "schema") is { } schema) RequireOnly(schema, Set("webPage", "collectionPage", "searchAction", "breadcrumbHome", "breadcrumbParent", "articleType"), "site.seo.schema");
        if (Map(seo, "geo") is { } geo)
        {
            RequireOnly(geo, Set(
                "enabled", "llmsTxt", "llmsFullTxt", "llmsTxtMaxArticles", "aiBotMode",
                "aiBotAllowList", "aiBotBlockList", "llmsTxtOptionalLinks"), "site.seo.geo");
            if (Seq(geo, "llmsTxtOptionalLinks") is { } optionalLinks)
            {
                ValidateSequenceMappings(optionalLinks, Set("title", "url", "description"), "site.seo.geo.llmsTxtOptionalLinks");
            }
        }
    }

    private static void ValidateContent(YamlMappingNode content)
    {
        RequireOnly(content, ContentKeys, "content");
        if (Seq(content, "sources", "content.sources") is { } sources)
        {
            var index = 0;
            foreach (var source in sources.Children)
            {
                if (source is not YamlMappingNode sourceMap)
                {
                    index++;
                    continue;
                }

                var path = $"content.sources[{index}]";
                var sourceType = sourceMap.Children.TryGetValue(new YamlScalarNode("type"), out var typeNode) &&
                    typeNode is YamlScalarNode typeScalar
                        ? typeScalar.Value
                        : null;
                var sourceCode = string.Equals(sourceType, "cloudbase", StringComparison.OrdinalIgnoreCase)
                    ? DiagnosticCode.CloudBaseConfigInvalid
                    : DiagnosticCode.ConfigInvalidValue;
                RequireOnly(sourceMap, Set("type", "name", "mode", "collection", "addToCollections", "markdown", "notion", "cloudbase", "dataIndex"), path, sourceCode);
                RequireMatchingProviderSection(sourceMap, sourceType, path, sourceCode);
                if (Map(sourceMap, "markdown") is { } markdown) RequireOnly(markdown, Set("dir", "defaultType", "maxItems", "includePaths", "includeGlobs"), $"{path}.markdown");
                if (Map(sourceMap, "notion") is { } notion) ValidateNotion(notion, $"{path}.notion");
                if (Map(sourceMap, "cloudbase") is { } cloudbase) ValidateCloudBase(cloudbase, $"{path}.cloudbase");
                if (Map(sourceMap, "dataIndex") is { } dataIndex)
                {
                    RequireOnly(dataIndex, Set("scopeField", "keyField", "valueField", "valueTypeField", "requiredKeys"), $"{path}.dataIndex");
                }
                index++;
            }
        }

        if (Map(content, "media") is { } media)
        {
            RequireOnly(media, Set(
                "downloadToLocal", "downloadDir", "urlBase", "defaultImageUrl", "fieldKeys", "maxConcurrency",
                "maxRetries", "timeoutMs", "maxFileSizeBytes", "blockPrivateNetworks", "retryBaseDelayMs",
                "onFailure", "downloadHosts", "skipHosts"), "content.media");
        }

        if (Map(content, "modelSchema") is { } modelSchema) ValidateModelSchema(modelSchema);
        if (Map(content, "ordering") is { } ordering)
        {
            RequireOnly(ordering, Set("tieBreakField", "tieBreakOrder"), "content.ordering");
        }

        if (Map(content, "routeMetadata") is { } routeMetadata)
        {
            RequireOnly(routeMetadata, Set(
                "source", "routeField", "titleField", "summaryField", "seoTitleField",
                "seoDescriptionField", "requiredRoutes"), "content.routeMetadata");
        }

        if (Seq(content, "links", "content.links") is { } links)
        {
            ValidateSequenceMappings(links, ContentLinkKeys, "content.links", ValidateContentLink);
        }

        if (Map(content, "derivedFields", "content.derivedFields") is { } derivedFields)
        {
            foreach (var (collection, fields) in MappingChildren(derivedFields, "content.derivedFields"))
            {
                foreach (var (field, rule) in MappingChildren(fields, $"content.derivedFields.{collection}"))
                {
                    RequireOnly(rule, Set("value", "mode"), $"content.derivedFields.{collection}.{field}");
                }
            }
        }
    }

    private static void ValidateContentLink(YamlMappingNode link, string path)
    {
        if (Map(link, "target", $"{path}.target") is { } target)
        {
            RequireOnly(target, ContentLinkTargetKeys, $"{path}.target");
        }

        if (Map(link, "backref", $"{path}.backref") is { } backref)
        {
            RequireOnly(backref, ContentLinkBackrefKeys, $"{path}.backref");
        }
    }

    private static readonly string[] ProviderSections = ["markdown", "notion", "cloudbase"];

    /// <summary>
    /// A provider section that does not match the source type would be silently ignored, so it is
    /// rejected (for example a leftover <c>cloudbase:</c> block under <c>type: notion</c>).
    /// </summary>
    private static void RequireMatchingProviderSection(YamlMappingNode sourceMap, string? sourceType, string path, DiagnosticCode code)
    {
        if (sourceType is null || !ProviderSections.Contains(sourceType, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var section in ProviderSections)
        {
            if (!section.Equals(sourceType, StringComparison.OrdinalIgnoreCase) &&
                sourceMap.Children.ContainsKey(new YamlScalarNode(section)))
            {
                throw new ConfigException(
                    $"{path}.{section} is not used by a '{sourceType}' source; remove it or set type: {section}.",
                    code);
            }
        }
    }

    private static void ValidateCloudBase(YamlMappingNode cloudBase, string path)
    {
        RequireOnly(cloudBase, Set(
            "envId", "region", "table", "idField", "pageSize", "maxItems", "filter", "sort",
            "titleField", "slugField", "publishAtField", "updatedAtField", "bodyField", "bodyFormat",
            "fieldPolicy", "fileFields", "storageBucket", "signExpiresSeconds", "cacheMode",
            "maxRps", "maxRetries"), path, DiagnosticCode.CloudBaseConfigInvalid);
        if (Map(cloudBase, "filter") is { } filter)
        {
            RequireOnly(filter, Set("field", "value"), $"{path}.filter", DiagnosticCode.CloudBaseConfigInvalid);
        }

        if (Map(cloudBase, "sort") is { } sort)
        {
            RequireOnly(sort, Set("field", "direction"), $"{path}.sort", DiagnosticCode.CloudBaseConfigInvalid);
        }

        if (Map(cloudBase, "fieldPolicy") is { } fieldPolicy)
        {
            RequireOnly(fieldPolicy, Set("mode", "allowed"), $"{path}.fieldPolicy", DiagnosticCode.CloudBaseConfigInvalid);
        }

        foreach (var name in new[] { "pageSize", "maxItems", "signExpiresSeconds", "maxRps", "maxRetries" })
        {
            RequireIntegerIfPresent(cloudBase, name, $"{path}.{name}", DiagnosticCode.CloudBaseConfigInvalid);
        }
    }

    private static void ValidateNotion(YamlMappingNode notion, string path)
    {
        RequireOnly(notion, Set(
            "databaseId", "pageSize", "maxItems", "renderContent", "renderConcurrency", "maxRps", "maxRetries",
            "fieldPolicy", "filterProperty", "filterType", "filterValue", "sortProperty", "sortDirection",
            "includeSlugs", "includeSlugProperty", "cacheMode", "cacheDir", "propertyMap"), path);
        if (Map(notion, "fieldPolicy") is { } fieldPolicy)
        {
            RequireOnly(fieldPolicy, Set("mode", "allowed"), $"{path}.fieldPolicy");
        }

        if (Map(notion, "propertyMap") is { } propertyMap)
        {
            RequireOnly(propertyMap, Set(
                "Title", "Slug", "Type", "PublishAt", "Language", "I18nKey", "Summary", "Collection",
                "SeoTitle", "SeoDescription", "SeoImage", "Canonical", "OriginalUrl", "References",
                "EntitiesJson", "Cover", "CoverAlt", "CoverCaption"), $"{path}.propertyMap");
        }
    }

    private static void ValidateModelSchema(YamlMappingNode modelSchema)
    {
        RequireOnly(modelSchema, Set(
            "contentTypes", "statuses", "reviewStatuses", "syncStatuses", "canonicalMappings", "customFields",
            "fieldScopes", "entityMappings", "relationMappings", "media", "rejectUnknownRawKeys", "requireSummary",
            "requireAuthor", "requireOrganization", "requireUpdatedAt", "requireProvenance", "requireReviewedAt",
            "requireMediaAlt", "requireMediaDescription", "requireMediaLicense", "requireEntityIds", "requireRelationTargets"),
            "content.modelSchema");

        if (Seq(modelSchema, "canonicalMappings") is { } canonicalMappings) ValidateSequenceMappings(canonicalMappings, Set("canonicalField", "rawKey", "semanticType", "required"), "content.modelSchema.canonicalMappings");
        if (Seq(modelSchema, "customFields") is { } customFields) ValidateFieldDefinitions(customFields, "content.modelSchema.customFields");
        if (Map(modelSchema, "fieldScopes") is { } fieldScopes)
        {
            foreach (var (scope, fields) in SequenceChildren(fieldScopes, "content.modelSchema.fieldScopes"))
            {
                ValidateFieldDefinitions(fields, $"content.modelSchema.fieldScopes.{scope}");
            }
        }

        if (Seq(modelSchema, "entityMappings") is { } entityMappings)
        {
            ValidateSequenceMappings(entityMappings, Set("rawKey", "entityType", "idField", "nameField", "descriptionField", "urlField", "sameAsField", "required", "reference"), "content.modelSchema.entityMappings", ValidateReference);
        }

        if (Seq(modelSchema, "relationMappings") is { } relationMappings)
        {
            ValidateSequenceMappings(relationMappings, Set("rawKey", "relationType", "targetType", "targetField", "targetIdField", "required", "reference"), "content.modelSchema.relationMappings", ValidateReference);
        }

        if (Map(modelSchema, "media") is { } media) RequireOnly(media, Set("requireAlt", "requireDescription", "requireLicense", "allowedKinds"), "content.modelSchema.media");
    }

    private static void ValidateFieldDefinitions(YamlSequenceNode fields, string path)
        => ValidateSequenceMappings(fields, Set("name", "fieldType", "required", "semanticType", "label", "format", "enum", "min", "max", "default", "sourcePolicy", "reference"), path, ValidateReference);

    private static void ValidateReference(YamlMappingNode node, string path)
    {
        if (Map(node, "reference") is { } reference)
        {
            RequireOnly(reference, Set("targetType", "idField", "labelField", "urlField", "required"), $"{path}.reference");
        }
    }

    private static void ValidateBuild(YamlMappingNode build)
    {
        RequireOnly(build, BuildKeys, "build");
        if (Map(build, "report") is { } report) RequireOnly(report, BuildReportKeys, "build.report");
    }

    private static void ValidateTheme(YamlMappingNode theme)
    {
        RequireOnly(theme, ThemeKeys, "theme");
        _ = Seq(theme, "rootOnlyStatic", "theme.rootOnlyStatic");
        if (Map(theme, "params") is { } parameters) ValidateObjectMap(parameters, "theme.params");
        if (Map(theme, "components") is { } components) ValidateComponents(components);
        if (Map(theme, "scss") is { } scss) RequireOnly(scss, Set("enabled", "entryPoint", "outputDir"), "theme.scss");
        if (Map(theme, "images") is { } images)
        {
            RequireOnly(images, Set("enabled", "formats", "sizes", "quality", "sizesAttribute", "fallbackVariants"), "theme.images");
            if (Seq(images, "sizes", "theme.images.sizes") is { } sizes)
            {
                for (var index = 0; index < sizes.Children.Count; index++)
                {
                    var child = sizes.Children[index];
                    var path = $"theme.images.sizes[{index}]";
                    if (child is not YamlScalarNode scalar)
                    {
                        throw KindMismatch(path, "scalar", child);
                    }

                    if (!int.TryParse(scalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        throw new ConfigException(
                            $"Invalid config value: {path} expected integer, got '{scalar.Value}'.",
                            DiagnosticCode.ConfigInvalidValue);
                    }
                }
            }
        }
    }

    private static void ValidateTaxonomy(YamlMappingNode taxonomy)
    {
        RequireOnly(taxonomy, TaxonomyKeys, "taxonomy");
        if (Seq(taxonomy, "kinds") is { } kinds)
        {
            ValidateSequenceMappings(kinds, Set("key", "kind", "title", "description", "singularTitlePrefix", "template", "indexTemplate", "termTemplate", "indexEnabled", "hierarchical", "routePrefix", "i18n"), "taxonomy.kinds", ValidateTaxonomyKind);
        }
    }

    private static void ValidateTaxonomyKind(YamlMappingNode kind, string path)
    {
        if (Map(kind, "i18n", $"{path}.i18n") is { } i18n)
        {
            foreach (var (name, labels) in MappingChildren(i18n, $"{path}.i18n"))
            {
                RequireOnly(labels, Set("title", "description", "singularTitlePrefix"), $"{path}.i18n.{name}");
            }
        }
    }

    private static void ValidateSiteQueries(YamlMappingNode queries)
    {
        foreach (var (name, query) in MappingChildren(queries, "site.queries"))
        {
            RequireOnly(query, Set("from", "where", "sort", "select", "distinct", "group", "limit"), $"site.queries.{name}");
            if (Seq(query, "where", $"site.queries.{name}.where") is { } where)
            {
                ValidateSequenceMappings(where, Set("field", "eq", "in", "hasBackref"), $"site.queries.{name}.where");
            }

            if (Seq(query, "sort", $"site.queries.{name}.sort") is { } sort)
            {
                ValidateSequenceMappings(sort, Set("field", "direction", "values"), $"site.queries.{name}.sort");
            }

            if (Map(query, "group", $"site.queries.{name}.group") is { } group)
            {
                RequireOnly(group, Set("field", "values"), $"site.queries.{name}.group");
            }
        }
    }

    private static void ValidateCollections(YamlMappingNode collections)
    {
        foreach (var (name, collection) in MappingChildren(collections, "site.collections"))
        {
            RequireOnly(collection, Set("permalink", "template", "listRoute", "listTitle", "listDescription", "listTemplate", "schemaFailMode", "noindexWhenEmpty", "indexPolicy", "pagination", "output", "filteredLists", "seo", "routeWhen"), $"site.collections.{name}");
            if (Map(collection, "routeWhen") is { } routeWhen)
            {
                RequireOnly(routeWhen, Set("field", "eq"), $"site.collections.{name}.routeWhen");
            }

            if (Map(collection, "seo") is { } collectionSeo)
            {
                RequireOnly(collectionSeo, Set("articleType"), $"site.collections.{name}.seo");
            }

            if (Map(collection, "indexPolicy") is { } indexPolicy)
            {
                RequireOnly(indexPolicy, Set("minimumItems", "belowMinimum"), $"site.collections.{name}.indexPolicy");
            }

            if (Map(collection, "pagination") is { } collectionPagination)
            {
                RequireOnly(collectionPagination, Set("enabled", "pageSize", "urlPattern", "firstPageUsesListRoute"), $"site.collections.{name}.pagination");
            }

            if (Map(collection, "output") is { } output)
            {
                RequireOnly(output, Set("rss", "feed", "sitemap", "archive", "feedPath", "feedTitle", "feedDescription", "archiveDetail"), $"site.collections.{name}.output");
                if (Map(output, "archiveDetail") is { } archiveDetail)
                {
                    RequireOnly(archiveDetail, Set("depth", "template", "routePrefix"), $"site.collections.{name}.output.archiveDetail");
                }
            }

            if (Seq(collection, "filteredLists") is { } filteredLists)
            {
                ValidateSequenceMappings(filteredLists, Set("field", "operator", "value", "values", "listRoute", "title", "description", "listTemplate", "pageSize", "urlPattern", "emptyBehavior"), $"site.collections.{name}.filteredLists");
            }
        }
    }

    private static void ValidateSiteI18n(YamlMappingNode i18n)
    {
        foreach (var (name, identity) in MappingChildren(i18n, "site.i18n"))
        {
            RequireOnly(identity, Set("title", "description", "titleSeparator", "organization"), $"site.i18n.{name}");
            if (Map(identity, "organization", $"site.i18n.{name}.organization") is { } organization)
            {
                RequireOnly(organization, Set("name", "url", "logo", "sameAs"), $"site.i18n.{name}.organization");
            }
        }
    }

    private static void ValidateMenus(YamlMappingNode menus)
    {
        foreach (var (name, menuItems) in SequenceChildren(menus, "site.menus"))
        {
            ValidateMenuItems(menuItems, $"site.menus.{name}");
        }
    }

    private static void ValidateComponents(YamlMappingNode components)
    {
        foreach (var (name, component) in MappingChildren(components, "theme.components"))
        {
            RequireOnly(component, Set("template", "props"), $"theme.components.{name}");
            if (Map(component, "props") is { } props)
            {
                foreach (var child in props.Children)
                {
                    var property = KeyName(child.Key, $"theme.components.{name}.props");
                    if (child.Value is not YamlScalarNode)
                    {
                        throw KindMismatch(
                            $"theme.components.{name}.props.{property}",
                            "scalar",
                            child.Value);
                    }
                }
            }
        }
    }

    private static void ValidateObjectMap(YamlMappingNode map, string path)
    {
        foreach (var child in map.Children)
        {
            var key = KeyName(child.Key, path);
            ValidateObjectNode(child.Value, $"{path}.{key}");
        }
    }

    private static void ValidateObjectNode(YamlNode node, string path)
    {
        switch (node)
        {
            case YamlScalarNode:
                return;
            case YamlMappingNode map:
                ValidateObjectMap(map, path);
                return;
            case YamlSequenceNode sequence:
                for (var index = 0; index < sequence.Children.Count; index++)
                {
                    ValidateObjectNode(sequence.Children[index], $"{path}[{index}]");
                }

                return;
            default:
                throw new ConfigException(
                    $"Invalid config value: {path} has unsupported YAML node kind '{node.NodeType}'.",
                    DiagnosticCode.ConfigInvalidValue);
        }
    }

    private static void ValidateMenuItems(YamlSequenceNode items, string path)
    {
        var index = 0;
        foreach (var child in items.Children)
        {
            var itemPath = $"{path}[{index}]";
            if (child is not YamlMappingNode item)
            {
                throw KindMismatch(itemPath, "mapping", child);
            }

            RequireOnly(item, Set("identifier", "name", "url", "weight", "children"), itemPath);
            if (Seq(item, "children") is { } children)
            {
                ValidateMenuItems(children, $"{itemPath}.children");
            }

            index++;
        }
    }

    private static void ValidateSequenceMappings(YamlSequenceNode sequence, HashSet<string> allowedKeys, string path, Action<YamlMappingNode, string>? after = null)
    {
        var index = 0;
        foreach (var child in sequence.Children)
        {
            var itemPath = $"{path}[{index}]";
            if (child is not YamlMappingNode map)
            {
                throw KindMismatch(itemPath, "mapping", child);
            }

            RequireOnly(map, allowedKeys, itemPath);
            after?.Invoke(map, itemPath);

            index++;
        }
    }

    private static IEnumerable<(string Name, YamlMappingNode Node)> MappingChildren(YamlMappingNode node, string path)
    {
        foreach (var child in node.Children)
        {
            var name = KeyName(child.Key, path);
            if (child.Value is YamlMappingNode map)
            {
                yield return (name, map);
                continue;
            }

            throw KindMismatch($"{path}.{name}", "mapping", child.Value);
        }
    }

    private static IEnumerable<(string Name, YamlSequenceNode Node)> SequenceChildren(YamlMappingNode node, string path)
    {
        foreach (var child in node.Children)
        {
            var name = KeyName(child.Key, path);
            if (child.Value is YamlSequenceNode sequence)
            {
                yield return (name, sequence);
                continue;
            }

            throw KindMismatch($"{path}.{name}", "sequence", child.Value);
        }
    }

    private static void RequireOnly(
        YamlMappingNode node,
        HashSet<string> allowedKeys,
        string path,
        DiagnosticCode code = DiagnosticCode.ConfigInvalidValue)
    {
        foreach (var child in node.Children)
        {
            var key = KeyName(child.Key, path);
            if (!allowedKeys.Contains(key))
            {
                throw new ConfigException($"Unknown config field '{path}.{key}'.", code);
            }
        }
    }

    private static YamlMappingNode? Map(YamlMappingNode node, string key, string? path = null)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var child))
        {
            return null;
        }

        if (child is YamlMappingNode mapping)
        {
            return mapping;
        }

        throw KindMismatch(path ?? key, "mapping", child);
    }

    private static YamlSequenceNode? Seq(YamlMappingNode node, string key, string? path = null)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var child))
        {
            return null;
        }

        if (child is YamlSequenceNode sequence)
        {
            return sequence;
        }

        throw KindMismatch(path ?? key, "sequence", child);
    }

    private static ConfigException KindMismatch(string path, string expectedKind, YamlNode actual)
    {
        var actualKind = actual switch
        {
            YamlMappingNode => "mapping",
            YamlSequenceNode => "sequence",
            YamlScalarNode => "scalar",
            _ => actual.NodeType.ToString()
        };
        return new ConfigException(
            $"Invalid config value: {path} expected {expectedKind} node kind, got {actualKind} node kind.",
            DiagnosticCode.ConfigInvalidValue);
    }

    private static string KeyName(YamlNode key, string path)
        => key is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value)
            ? scalar.Value.Trim()
            : throw new ConfigException($"Config key under {path} must be a non-empty scalar.", DiagnosticCode.ConfigInvalidValue);

    private static HashSet<string> Set(params string[] values)
        => new(values, StringComparer.Ordinal);
}
