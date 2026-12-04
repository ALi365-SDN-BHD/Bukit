using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bukit.Config;

public static class ConfigJsonSchemaGenerator
{
    private const string AiBotNamePattern = "^\\s*[A-Za-z0-9._-]+\\s*$";
    private const string AnalyticsScriptUrlPattern = "^https://(?![^/?#]*@)(?:\\[[0-9A-Fa-f:.]+\\]|[^/?#:@]+)(?::443)?/[^?#]*\\.js(?:\\?[^#]*)?$";
    private const string PlausibleCloudScriptUrlPrefixPattern = "^https://[Pp][Ll][Aa][Uu][Ss][Ii][Bb][Ll][Ee]\\.[Ii][Oo](?::443)?/";
    private const string PlausibleCloudSiteSpecificScriptUrlPattern = "^https://[Pp][Ll][Aa][Uu][Ss][Ii][Bb][Ll][Ee]\\.[Ii][Oo](?::443)?/js/pa-[A-Za-z0-9_-]+\\.js(?:\\?[^#]*)?$";

    public static string Generate()
    {
        var root = Obj(
            ("$schema", "https://json-schema.org/draft/2020-12/schema"),
            ("$id", "https://bukit.dev/schemas/site.schema.json"),
            ("title", "Bukit site.yaml"),
            ("type", "object"));

        root["required"] = Arr("site", "content");
        root["additionalProperties"] = false;
        root["properties"] = Obj(
            ("site", SiteSchema()),
            ("content", ContentSchema()),
            ("build", BuildSchema()),
            ("theme", ThemeSchema()),
            ("taxonomy", TaxonomySchema()),
            ("logging", Obj(("type", "object"), ("properties", Obj(("level", EnumSchema("debug", "info", "warn", "error")))))),
            ("deploy", DeploySchema()),
            ("miniprogram", MiniProgramSchema()));
        root["$defs"] = Obj(("miniProgramFieldType", MiniProgramFieldTypeSchema()));

        var analyticsCspConfigured = Obj(
            ("properties", Obj(
                ("site", Obj(
                    ("properties", Obj(
                        ("analytics", Obj(("required", Arr("csp")))))),
                    ("required", Arr("analytics")))))),
            ("required", Arr("site")));
        var buildReportEnabled = Obj(("properties", Obj(
            ("build", Obj(("properties", Obj(
                ("report", Obj(("properties", Obj(
                    ("enabled", Obj(("const", true))))))))))))));
        root["allOf"] = new JsonArray(Obj(("if", analyticsCspConfigured), ("then", buildReportEnabled)));

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject SiteSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("name", "title");
        schema["properties"] = Obj(
            ("name", StringSchema()),
            ("title", StringSchema()),
            ("url", Obj(("type", "string"), ("format", "uri"))),
            ("description", StringSchema()),
            ("seo", SeoSchema()),
            ("analytics", AnalyticsSchema()),
            ("autoSummary", BoolSchema()),
            ("autoSummaryMaxLength", IntSchema(1)),
            ("baseUrl", StringSchema()),
            ("outputPathEncoding", EnumSchema("none", "slug", "urlencode", "sanitize")),
            ("languages", Obj(("type", "array"), ("items", StringSchema()), ("default", new JsonArray("zh-CN")))),
            ("defaultLanguage", StringSchema()),
            ("defaultLanguageInSubdir", BoolSchema(false)),
            ("defaultLanguageRedirect", BoolSchema(true)),
            ("defaultLanguageLegacyRedirects", BoolSchema(false)),
            ("sitemapMode", EnumSchema("split", "merged", "index")),
            ("searchIncludeDerived", BoolSchema()),
            ("pluginFailMode", EnumSchema("strict", "warn")),
            ("deriveConflictPolicy", EnumSchema("fail", "warn", "last-wins")),
            ("timezone", StringSchema()),
            ("collections", CollectionSchema()),
            ("permalinks", StringMapSchema()),
            ("plugins", Obj(("type", "object"), ("additionalProperties", PluginToggleSchema()))),
            ("feed", FeedSchema()),
            ("sitemapDetail", SitemapDetailSchema()),
            ("pagination", PaginationGlobalSchema()),
            ("search", SearchDetailSchema()),
            ("related", RelatedSchema()),
            ("queries", SiteQueriesSchema()),
            ("menus", MenusSchema()),
            ("sharedAssets", SharedAssetsSchema()),
            ("i18n", Obj(("type", "object"), ("additionalProperties", SiteLanguageIdentitySchema()))));
        return schema;
    }

    private static JsonObject ContentSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("sources");
        schema["properties"] = Obj(
            ("media", MediaSchema()),
            ("links", Obj(("type", "array"), ("items", ContentLinkSchema()))),
            ("derivedFields", DerivedFieldsSchema()),
            ("modelSchema", ContentModelSchemaSchema()),
            ("ordering", Obj(("type", "object"), ("properties", Obj(
                ("tieBreakField", StringSchema()),
                ("tieBreakOrder", EnumSchema("asc", "desc")))))),
            ("routeMetadata", RouteMetadataSchema()),
            ("sources", Obj(("type", "array"), ("items", ContentSourceItemSchema())))
            );
        return schema;
    }

    private static JsonObject DerivedFieldsSchema()
    {
        var rule = Obj(("type", "object"));
        rule["required"] = Arr("value");
        rule["properties"] = Obj(
            ("value", StringSchema()),
            ("mode", EnumSchema("default", "override")));
        return Obj(
            ("type", "object"),
            ("additionalProperties", Obj(("type", "object"), ("additionalProperties", rule))));
    }

    private static JsonObject ContentLinkSchema()
    {
        var target = Obj(("type", "object"));
        target["required"] = Arr("collection");
        target["properties"] = Obj(
            ("collection", StringSchema()),
            ("key", StringSchema()));
        var backref = Obj(("type", "object"));
        backref["required"] = Arr("name");
        backref["properties"] = Obj(
            ("name", StringSchema()),
            ("limit", Obj(("type", "integer"), ("minimum", 0))),
            ("select", StringArraySchema()));
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("collection", "field", "target");
        schema["properties"] = Obj(
            ("collection", StringSchema()),
            ("field", StringSchema()),
            ("target", target),
            ("select", StringArraySchema()),
            ("backref", backref));
        return schema;
    }

    private static JsonObject RouteMetadataSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("source");
        schema["properties"] = Obj(
            ("source", StringSchema()),
            ("routeField", StringSchema()),
            ("titleField", StringSchema()),
            ("summaryField", StringSchema()),
            ("seoTitleField", StringSchema()),
            ("seoDescriptionField", StringSchema()),
            ("requiredRoutes", StringArraySchema()));
        return schema;
    }

    private static JsonObject BuildSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("output", StringSchema()),
            ("clean", BoolSchema()),
            ("draft", BoolSchema()),
            ("listPageContentMode", EnumSchema("auto", "always", "never")),
            ("schemaFailMode", EnumSchema("off", "warn", "strict")),
            ("report", BuildReportSchema()),
            ("fingerprintMode", EnumSchema("size-time", "sha256")),
            ("publishDotFiles", BoolSchema()),
            ("followSymlinks", BoolSchema()),
            ("languageJobs", IntSchema(1)),
            ("templateLoopLimit", IntSchema(1)))));

    private static JsonObject ThemeSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("name", StringSchema()),
            ("layouts", StringSchema()),
            ("assets", StringSchema()),
            ("static", StringSchema()),
            ("staticTemplate", StringSchema()),
            ("rootOnlyStatic", StringArraySchema()),
            ("params", Obj(("type", "object"), ("additionalProperties", true))),
            ("shortcodes", StringMapSchema()),
            ("components", Obj(("type", "object"), ("additionalProperties", ComponentDefinitionSchema()))),
            ("scss", ScssSchema()),
            ("images", ImageOptimizationSchema()),
            ("componentValidation", EnumSchema("off", "warn", "strict")))));

    private static JsonObject TaxonomySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("outputMode", EnumSchema("both", "pages", "data", "fields_only")),
            ("itemFields", StringArraySchema()),
            ("pageSize", IntSchema(1)),
            ("indexEnabled", BoolSchema()),
            ("pinField", StringSchema()),
            ("pinOrderField", StringSchema()),
            ("pinFieldBySource", StringMapSchema()),
            ("pinOrderFieldBySource", StringMapSchema()),
            ("emptyTerms", EnumSchema("render", "noindex", "skip")),
            ("tieBreakField", StringSchema()),
            ("tieBreakOrder", EnumSchema("asc", "desc")),
            ("kinds", Obj(("type", "array"), ("items", Obj(("type", "object"), ("properties", Obj(
                ("key", StringSchema()),
                ("kind", StringSchema()),
                ("title", StringSchema()),
                ("description", StringSchema()),
                ("singularTitlePrefix", StringSchema()),
                ("template", StringSchema()),
                ("indexTemplate", StringSchema()),
                ("termTemplate", StringSchema()),
                ("indexEnabled", BoolSchema()),
                ("hierarchical", BoolSchema()),
                ("routePrefix", StringSchema()),
                ("i18n", Obj(("type", "object"), ("additionalProperties", Obj(("type", "object"), ("properties", Obj(
                    ("title", StringSchema()),
                    ("description", StringSchema()),
                    ("singularTitlePrefix", StringSchema()))))))))))))))));

    private static JsonObject DeploySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("provider", EnumSchema("github-pages")),
            ("branch", StringSchema()),
            ("message", StringSchema()),
            ("repo", Obj(("type", "string"), ("pattern", GitHubRepoSlug.Pattern))),
            ("cname", StringSchema()),
            ("keepHistory", BoolSchema()))));

    private static JsonObject SeoSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("renderMode", EnumSchema("theme", "inject", "off")),
            ("diagnostics", EnumSchema("off", "warn", "strict")),
            ("homeTitleTemplate", StringSchema()),
            ("pageTitleTemplate", StringSchema()),
            ("titleSeparator", StringSchema()),
            ("defaultImage", StringSchema()),
            ("twitterSite", StringSchema()),
            ("defaultAuthor", Obj(("type", "string"), ("minLength", 1))),
            ("defaultAuthorType", CaseInsensitiveEnumSchema("Person", "Organization")),
            ("organization", SeoOrganizationSchema()),
            ("robotsTxt", SeoRobotsTxtSchema()),
            ("schema", SeoSchemaDetailSchema()),
            ("geo", SeoGeoSchema()),
            ("authors", Obj(("type", "object"), ("additionalProperties", Obj(("type", "object"), ("properties", Obj(
                ("name", Obj(("type", "string"), ("minLength", 1))),
                ("type", CaseInsensitiveEnumSchema("Person", "Organization")),
                ("url", Obj(("type", "string"), ("minLength", 1))),
                ("image", StringSchema()),
                ("sameAs", StringArraySchema()))))))))));

    private static JsonObject SeoRobotsTxtSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("contentSignal", Obj(("type", "object"), ("properties", Obj(
                ("search", BoolSchema()),
                ("aiInput", BoolSchema()),
                ("aiTrain", BoolSchema()))))))));

    private static JsonObject SeoSchemaDetailSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("webPage", BoolSchema()),
            ("collectionPage", BoolSchema()),
            ("searchAction", BoolSchema()),
            ("breadcrumbHome", BoolSchema()),
            ("breadcrumbParent", Obj(("type", "string"), ("minLength", 1))),
            ("articleType", ArticleTypeSchema()))));

    private static JsonObject ArticleTypeSchema()
        => Obj(("type", "string"), ("pattern", "^(BlogPosting|[A-Za-z]*Article)$"));

    private static JsonObject SeoOrganizationSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("type", EnumSchema("Organization", "NewsMediaOrganization")),
            ("name", StringSchema()),
            ("url", StringSchema()),
            ("logo", StringSchema()),
            ("sameAs", StringArraySchema()))));

    private static JsonObject SeoGeoSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("llmsTxt", BoolSchema()),
            ("llmsFullTxt", BoolSchema()),
            ("llmsTxtMaxArticles", IntSchema(0)),
            ("aiBotMode", EnumSchema("allow", "block-training", "block", "selective")),
            ("aiBotAllowList", AiBotNameArraySchema()),
            ("aiBotBlockList", AiBotNameArraySchema()),
            ("llmsTxtOptionalLinks", Obj(("type", "array"), ("items", LlmsTxtOptionalLinkSchema()))))));

    private static JsonObject LlmsTxtOptionalLinkSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("title", "url");
        schema["properties"] = Obj(
            ("title", StringSchema()),
            ("url", StringSchema()),
            ("description", StringSchema()));
        return schema;
    }

    private static JsonObject AnalyticsSchema()
    {
        var schema = Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("productionOnly", BoolSchema()),
            ("consent", AnalyticsConsentSchema()),
            ("csp", AnalyticsCspSchema()),
            ("providers", Obj(("type", "array"), ("items", AnalyticsProviderSchema()))))));

        var googleProviderConfigured = Obj(
            ("properties", Obj(
                ("providers", Obj(("contains", Obj(
                    ("properties", Obj(
                        ("type", EnumSchema("google-analytics", "google-tag-manager")))),
                    ("required", Arr("type")))))))),
            ("required", Arr("providers")));
        var consentConfigured = Obj(("required", Arr("consent")));
        // Consent is optional for Google providers; configured consent still needs one.
        schema["allOf"] = new JsonArray(
            Obj(("if", consentConfigured), ("then", googleProviderConfigured)));
        return schema;
    }

    private static JsonObject AnalyticsConsentSchema()
    {
        var defaultProperties = Obj(
            ("adStorage", EnumSchema("granted", "denied")),
            ("analyticsStorage", EnumSchema("granted", "denied")),
            ("adUserData", EnumSchema("granted", "denied")),
            ("adPersonalization", EnumSchema("granted", "denied")));
        var defaults = Obj(("type", "object"), ("properties", defaultProperties));
        defaults["required"] = Arr("adStorage", "analyticsStorage", "adUserData", "adPersonalization");

        var google = Obj(("type", "object"), ("properties", Obj(
            ("mode", EnumSchema("advanced")),
            ("defaults", defaults),
            ("waitForUpdateMs", IntSchema(0, 5000)))));
        google["required"] = Arr("mode", "defaults");

        var consent = Obj(("type", "object"), ("properties", Obj(("google", google))));
        consent["required"] = Arr("google");
        return consent;
    }

    private static JsonObject AnalyticsCspSchema()
    {
        var csp = Obj(("type", "object"), ("properties", Obj(
            ("mode", EnumSchema("requirements-report")))));
        csp["required"] = Arr("mode");
        return csp;
    }

    private static JsonObject AnalyticsProviderSchema()
    {
        var schema = new JsonObject
        {
            ["oneOf"] = new JsonArray(
        [
            AnalyticsProviderVariant(
                "google-analytics",
                ["type", "measurementId"],
                ("measurementId", Obj(("type", "string"), ("pattern", "^G-[A-Z0-9]+$")))),
            AnalyticsProviderVariant(
                "google-tag-manager",
                ["type", "containerId"],
                ("containerId", Obj(("type", "string"), ("pattern", "^GTM-[A-Z0-9]+$")))),
            PlausibleAnalyticsProviderVariant(),
            AnalyticsProviderVariant(
                "umami",
                ["type", "websiteId", "scriptUrl"],
                ("websiteId", Obj(("type", "string"), ("format", "uuid"))),
                ("scriptUrl", Obj(
                    ("type", "string"),
                    ("format", "uri"),
                    ("pattern", AnalyticsScriptUrlPattern))))
        ])
        };
        return schema;
    }

    private static JsonObject PlausibleAnalyticsProviderVariant()
    {
        var schema = AnalyticsProviderVariant(
            "plausible",
            ["type", "domain", "snippetMode", "scriptUrl"],
            ("domain", Obj(("type", "string"), ("format", "idn-hostname"))),
            ("snippetMode", EnumSchema("site-specific", "legacy")),
            ("scriptUrl", Obj(
                ("type", "string"),
                ("format", "uri"),
                ("pattern", AnalyticsScriptUrlPattern))));

        var siteSpecificCloudCondition = Obj(("properties", Obj(
            ("snippetMode", Obj(("const", "site-specific"))),
            ("scriptUrl", Obj(("pattern", PlausibleCloudScriptUrlPrefixPattern))))));
        siteSpecificCloudCondition["required"] = Arr("snippetMode", "scriptUrl");

        var legacyCondition = Obj(("properties", Obj(
            ("snippetMode", Obj(("const", "legacy"))))));
        legacyCondition["required"] = Arr("snippetMode", "scriptUrl");

        schema["allOf"] = new JsonArray(
        [
            Obj(
                ("if", siteSpecificCloudCondition),
                ("then", Obj(("properties", Obj(
                    ("scriptUrl", Obj(("pattern", PlausibleCloudSiteSpecificScriptUrlPattern)))))))),
            Obj(
                ("if", legacyCondition),
                ("then", Obj(("properties", Obj(
                    ("scriptUrl", Obj(("not", Obj(("pattern", PlausibleCloudSiteSpecificScriptUrlPattern))))))))))
        ]);
        return schema;
    }

    private static JsonObject AnalyticsProviderVariant(
        string type,
        string[] required,
        params (string Key, JsonObject Schema)[] fields)
    {
        var properties = Obj(("type", Obj(("type", "string"), ("const", type))));
        foreach (var (key, fieldSchema) in fields)
        {
            properties[key] = fieldSchema;
        }

        var schema = Obj(("type", "object"));
        schema["required"] = Arr(required);
        schema["properties"] = properties;
        return schema;
    }

    private static JsonObject FeedSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("mode", EnumSchema("split", "merged")),
            ("formats", StringArraySchema()),
            ("limit", IntSchema(1)),
            ("path", StringSchema()))));

    private static JsonObject SitemapDetailSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("defaultPriority", Obj(("type", "number"), ("minimum", 0.0), ("maximum", 1.0))),
            ("defaultChangefreq", StringSchema()),
            ("imageEnabled", BoolSchema()),
            ("videoEnabled", BoolSchema()))));

    private static JsonObject PaginationGlobalSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("pageSize", IntSchema(1)))));

    private static JsonObject SearchDetailSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("mode", EnumSchema("split", "merged", "index")),
            ("route", StringSchema()),
            ("ui", StringSchema()),
            ("uiTheme", EnumSchema("light", "dark", "auto")),
            ("placeholderText", StringSchema()),
            ("maxContentLength", IntSchema(1)))));

    private static JsonObject RelatedSchema()
    {
        var indexSchema = Obj(("type", "object"));
        indexSchema["properties"] = Obj(
            ("name", StringSchema()),
            ("field", StringSchema()),
            ("weight", IntSchema(0)));
        var collectionSchema = Obj(("type", "object"));
        collectionSchema["required"] = Arr("indices");
        collectionSchema["properties"] = Obj(
            ("threshold", IntSchema(0)),
            ("limit", IntSchema(1)),
            ("indices", Obj(("type", "array"), ("items", indexSchema.DeepClone()))));

        return Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("threshold", IntSchema(0)),
            ("limit", IntSchema(1)),
            ("indices", Obj(("type", "array"), ("items", indexSchema))),
            ("collections", Obj(("type", "object"), ("additionalProperties", collectionSchema))))));
    }

    private static JsonObject SiteQueriesSchema()
    {
        var scalar = Obj(("type", Arr("string", "boolean", "number")));
        var scalars = Obj(("type", "array"), ("items", Obj(("type", Arr("string", "boolean", "number")))));
        var filter = Obj(("type", "object"));
        filter["properties"] = Obj(
            ("field", StringSchema()),
            ("eq", scalar),
            ("in", scalars),
            ("hasBackref", StringSchema()));
        var sort = Obj(("type", "object"));
        sort["required"] = Arr("field");
        sort["properties"] = Obj(
            ("field", StringSchema()),
            ("direction", EnumSchema("asc", "desc")),
            ("values", scalars.DeepClone()));
        var group = Obj(("type", "object"));
        group["required"] = Arr("field", "values");
        group["properties"] = Obj(
            ("field", StringSchema()),
            ("values", scalars.DeepClone()));
        var query = Obj(("type", "object"));
        query["required"] = Arr("from");
        query["properties"] = Obj(
            ("from", StringSchema()),
            ("where", Obj(("type", "array"), ("items", filter))),
            ("sort", Obj(("type", "array"), ("items", sort))),
            ("select", StringArraySchema()),
            ("distinct", StringSchema()),
            ("group", group),
            ("limit", IntSchema(1)));
        return Obj(("type", "object"), ("additionalProperties", query));
    }

    private static JsonObject SharedAssetsSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema(false)),
            ("paths", StringArraySchema()),
            ("includeMedia", BoolSchema(false)))));

    private static JsonObject SiteLanguageIdentitySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("title", Obj(("type", "string"), ("minLength", 1))),
            ("description", StringSchema()),
            ("titleSeparator", StringSchema()),
            ("organization", Obj(("type", "object"), ("properties", Obj(
                ("name", StringSchema()),
                ("url", StringSchema()),
                ("logo", StringSchema()),
                ("sameAs", StringArraySchema()))))))));

    private static JsonObject MenusSchema()
        => Obj(
            ("type", "object"),
            ("additionalProperties", Obj(("type", "array"), ("items", MenuConfigItemSchema()))));

    private static JsonObject MenuConfigItemSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("identifier", StringSchema()),
            ("name", StringSchema()),
            ("url", StringSchema()),
            ("weight", IntSchema(0)),
            ("children", Obj(("type", "array"), ("items", Obj(("type", "object"), ("properties", Obj(
                ("identifier", StringSchema()),
                ("name", StringSchema()),
                ("url", StringSchema()),
                ("weight", IntSchema(0)))))))))));

    private static JsonObject BuildReportSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("securityFailMode", EnumSchema("auto", "off", "warn", "strict")))));

    private static JsonObject ComponentDefinitionSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("template", StringSchema()),
            ("props", StringMapSchema()))));

    private static JsonObject ScssSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("entryPoint", StringSchema()),
            ("outputDir", StringSchema()))));

    private static JsonObject ImageOptimizationSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("formats", StringArraySchema()),
            ("sizes", Obj(("type", "array"), ("items", IntSchema(1)))),
            ("quality", IntSchema(0)),
            ("sizesAttribute", Obj(("type", "string"), ("minLength", 1), ("pattern", "^\\s*(?![Aa][Uu][Tt][Oo])\\S"))),
            ("fallbackVariants", EnumSchema("all", "none")))));

    private static JsonObject MediaSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("downloadToLocal", BoolSchema()),
            ("downloadDir", StringSchema()),
            ("urlBase", StringSchema()),
            ("defaultImageUrl", StringSchema()),
            ("fieldKeys", StringArraySchema()),
            ("maxConcurrency", IntSchema(1)),
            ("maxRetries", IntSchema(0)),
            ("timeoutMs", IntSchema(1)),
            ("maxFileSizeBytes", IntSchema(1)),
            ("blockPrivateNetworks", BoolSchema()),
            ("retryBaseDelayMs", IntSchema(0)),
            ("onFailure", CaseInsensitiveEnumSchema("placeholder", "keep")),
            ("downloadHosts", StringArraySchema()),
            ("skipHosts", StringArraySchema()))));

    private static JsonObject ContentSourceItemSchema()
        => Obj(("type", "object"), ("required", Arr("type")), ("properties", Obj(
            ("type", EnumSchema("markdown", "notion", "cloudbase")),
            ("name", StringSchema()),
            ("mode", EnumSchema("content", "data")),
            ("collection", StringSchema()),
            ("addToCollections", StringArraySchema()),
            ("markdown", Obj(("type", "object"), ("properties", Obj(
                ("dir", StringSchema()),
                ("defaultType", StringSchema()),
                ("maxItems", IntSchema(1)),
                ("includePaths", StringArraySchema()),
                ("includeGlobs", StringArraySchema()))))),
            ("notion", NotionSchema()),
            ("cloudbase", CloudBaseSchema()),
            ("dataIndex", DataIndexSchema()))));

    private static JsonObject DataIndexSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("scopeField", StringSchema()),
            ("keyField", StringSchema()),
            ("valueField", StringSchema()),
            ("valueTypeField", StringSchema()),
            ("requiredKeys", StringArraySchema()))));

    private static JsonObject NotionSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("databaseId", StringSchema()),
            ("pageSize", IntSchema(1, 100)),
            ("maxItems", IntSchema(1)),
            ("renderContent", BoolSchema()),
            ("renderConcurrency", IntSchema(1)),
            ("maxRps", IntSchema(1)),
            ("maxRetries", IntSchema(0)),
            ("fieldPolicy", NotionFieldPolicySchema()),
            ("filterProperty", StringSchema()),
            ("filterType", StringSchema()),
            ("filterValue", StringSchema()),
            ("sortProperty", StringSchema()),
            ("sortDirection", EnumSchema("ascending", "descending")),
            ("includeSlugs", StringArraySchema()),
            ("includeSlugProperty", StringSchema()),
            ("cacheMode", EnumSchema("off", "readwrite", "readonly")),
            ("cacheDir", StringSchema()),
            ("propertyMap", NotionPropertyMapSchema()))));

    private static JsonObject CloudBaseSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("envId", StringSchema()),
            ("region", EnumSchema("cn", "intl")),
            ("table", StringSchema()),
            ("idField", StringSchema()),
            ("pageSize", IntSchema(1, 1000)),
            ("maxItems", IntSchema(1)),
            ("filter", Obj(("type", "object"), ("properties", Obj(
                ("field", StringSchema()),
                ("value", StringSchema()))))),
            ("sort", Obj(("type", "object"), ("properties", Obj(
                ("field", StringSchema()),
                ("direction", EnumSchema("asc", "desc")))))),
            ("titleField", StringSchema()),
            ("slugField", StringSchema()),
            ("publishAtField", StringSchema()),
            ("updatedAtField", StringSchema()),
            ("bodyField", StringSchema()),
            ("bodyFormat", EnumSchema("markdown")),
            ("fieldPolicy", NotionFieldPolicySchema()),
            ("fileFields", StringArraySchema()),
            ("storageBucket", StringSchema()),
            ("signExpiresSeconds", IntSchema(60, 3600)),
            ("cacheMode", EnumSchema("off")),
            ("maxRps", IntSchema(1)),
            ("maxRetries", IntSchema(0)))));

    private static JsonObject NotionPropertyMapSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("Title", StringSchema()),
            ("Slug", StringSchema()),
            ("Type", StringSchema()),
            ("PublishAt", StringSchema()),
            ("Language", StringSchema()),
            ("I18nKey", StringSchema()),
            ("Summary", StringSchema()),
            ("Collection", StringSchema()),
            ("SeoTitle", StringSchema()),
            ("SeoDescription", StringSchema()),
            ("SeoImage", StringSchema()),
            ("Canonical", StringSchema()),
            ("OriginalUrl", StringSchema()),
            ("References", StringSchema()),
            ("EntitiesJson", StringSchema()),
            ("Cover", StringSchema()),
            ("CoverAlt", StringSchema()),
            ("CoverCaption", StringSchema()))));

    private static JsonObject NotionFieldPolicySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("mode", EnumSchema("whitelist", "all")),
            ("allowed", StringArraySchema()))));

    private static JsonObject CollectionSchema()
        => Obj(
            ("type", "object"),
            ("additionalProperties", CollectionItemSchema()));

    private static JsonObject CollectionItemSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("permalink");
        schema["properties"] = Obj(
            ("permalink", StringSchema()),
            ("template", StringSchema()),
            ("listRoute", StringSchema()),
            ("listTitle", StringSchema()),
            ("listDescription", StringSchema()),
            ("listTemplate", StringSchema()),
            ("schemaFailMode", EnumSchema("off", "warn", "strict")),
            ("noindexWhenEmpty", BoolSchema()),
            ("indexPolicy", CollectionIndexPolicySchema()),
            ("pagination", CollectionPaginationSchema()),
            ("output", CollectionOutputSchema()),
            ("filteredLists", Obj(("type", "array"), ("items", CollectionFilteredListItemSchema()))),
            ("seo", Obj(("type", "object"), ("properties", Obj(("articleType", ArticleTypeSchema()))))),
            ("routeWhen", RouteWhenSchema()));
        return schema;
    }

    private static JsonObject RouteWhenSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("field", "eq");
        schema["properties"] = Obj(
            ("field", StringSchema()),
            ("eq", Obj(("type", Arr("string", "boolean", "integer")))));
        return schema;
    }

    private static JsonObject CollectionIndexPolicySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("minimumItems", IntSchema(0)),
            ("belowMinimum", EnumSchema("index", "noindex-follow")))));

    private static JsonObject CollectionPaginationSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema()),
            ("pageSize", IntSchema(1)),
            ("urlPattern", StringSchema()),
            ("firstPageUsesListRoute", BoolSchema()))));

    private static JsonObject CollectionOutputSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("rss", BoolSchema()),
            ("feed", BoolSchema()),
            ("sitemap", BoolSchema()),
            ("archive", BoolSchema()),
            ("feedPath", StringSchema()),
            ("feedTitle", StringSchema()),
            ("feedDescription", StringSchema()),
            ("archiveDetail", CollectionArchiveDetailSchema()))));

    private static JsonObject CollectionArchiveDetailSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("depth", StringSchema()),
            ("template", StringSchema()),
            ("routePrefix", StringSchema()))));

    private static JsonObject CollectionFilteredListItemSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("field", "listRoute");
        schema["properties"] = Obj(
            ("field", StringSchema()),
            ("operator", EnumSchema("equals", "contains", "in")),
            ("value", StringSchema()),
            ("values", StringArraySchema()),
            ("listRoute", StringSchema()),
            ("title", StringSchema()),
            ("description", StringSchema()),
            ("listTemplate", StringSchema()),
            ("pageSize", IntSchema(1)),
            ("urlPattern", StringSchema()),
            ("emptyBehavior", EnumSchema("render", "skip")));
        return schema;
    }

    private static JsonObject ContentModelSchemaSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("contentTypes", StringArraySchema()),
            ("statuses", StringArraySchema()),
            ("reviewStatuses", StringArraySchema()),
            ("syncStatuses", StringArraySchema()),
            ("canonicalMappings", Obj(("type", "array"), ("items", CanonicalFieldMappingSchema()))),
            ("customFields", Obj(("type", "array"), ("items", ContentModelFieldSchema()))),
            ("fieldScopes", Obj(("type", "object"), ("additionalProperties", Obj(("type", "array"), ("items", ContentModelFieldSchema()))))),
            ("entityMappings", Obj(("type", "array"), ("items", EntityMappingSchema()))),
            ("relationMappings", Obj(("type", "array"), ("items", RelationMappingSchema()))),
            ("media", ContentModelMediaPolicySchema()),
            ("rejectUnknownRawKeys", BoolSchema()),
            ("requireSummary", BoolSchema()),
            ("requireAuthor", BoolSchema()),
            ("requireOrganization", BoolSchema()),
            ("requireUpdatedAt", BoolSchema()),
            ("requireProvenance", BoolSchema()),
            ("requireReviewedAt", BoolSchema()),
            ("requireMediaAlt", BoolSchema()),
            ("requireMediaDescription", BoolSchema()),
            ("requireMediaLicense", BoolSchema()),
            ("requireEntityIds", BoolSchema()),
            ("requireRelationTargets", BoolSchema()))));

    private static JsonObject CanonicalFieldMappingSchema()
        => Obj(("type", "object"), ("required", Arr("canonicalField")), ("properties", Obj(
            ("canonicalField", StringSchema()),
            ("rawKey", StringSchema()),
            ("semanticType", StringSchema()),
            ("required", BoolSchema()))));

    /// <summary>An enum item: a value, or <c>{ value, label }</c>.</summary>
    private static JsonObject EnumOptionsSchema()
    {
        var option = Obj(("type", "object"));
        option["required"] = Arr("value");
        option["properties"] = Obj(
            ("value", Obj(("type", Arr("string", "number", "boolean")))),
            ("label", StringSchema()));
        var item = Obj();
        item["oneOf"] = new JsonArray(Obj(("type", Arr("string", "number", "boolean"))), option);
        return Obj(("type", "array"), ("items", item));
    }

    private static JsonObject ContentModelFieldSchema()
    {
        var schema = Obj(("type", "object"));
        schema["required"] = Arr("name");
        schema["properties"] = Obj(
            ("name", StringSchema()),
            ("fieldType", StringSchema()),
            ("label", StringSchema()),
            ("semanticType", StringSchema()),
            ("format", StringSchema()),
            ("enum", EnumOptionsSchema()),
            ("min", Obj(("type", "number"))),
            ("max", Obj(("type", "number"))),
            ("required", BoolSchema()),
            ("default", Obj()),
            ("sourcePolicy", StringSchema()),
            ("reference", ContentReferenceRuleSchema()));
        return schema;
    }

    private static JsonObject EntityMappingSchema()
        => Obj(("type", "object"), ("required", Arr("rawKey", "entityType")), ("properties", Obj(
            ("rawKey", StringSchema()),
            ("entityType", StringSchema()),
            ("idField", StringSchema()),
            ("nameField", StringSchema()),
            ("descriptionField", StringSchema()),
            ("urlField", StringSchema()),
            ("sameAsField", StringSchema()),
            ("required", BoolSchema()),
            ("reference", ContentReferenceRuleSchema()))));

    private static JsonObject RelationMappingSchema()
        => Obj(("type", "object"), ("required", Arr("rawKey", "relationType")), ("properties", Obj(
            ("rawKey", StringSchema()),
            ("relationType", StringSchema()),
            ("targetType", StringSchema()),
            ("targetField", StringSchema()),
            ("targetIdField", StringSchema()),
            ("required", BoolSchema()),
            ("reference", ContentReferenceRuleSchema()))));

    private static JsonObject ContentReferenceRuleSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("targetType", StringSchema()),
            ("idField", StringSchema()),
            ("labelField", StringSchema()),
            ("urlField", StringSchema()),
            ("required", BoolSchema()))));

    private static JsonObject ContentModelMediaPolicySchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("requireAlt", BoolSchema()),
            ("requireDescription", BoolSchema()),
            ("requireLicense", BoolSchema()),
            ("allowedKinds", StringArraySchema()))));

    private static JsonObject MiniProgramSchema()
        => Obj(("type", "object"), ("properties", Obj(
            ("enabled", BoolSchema(false)),
            ("outputDir", Obj(("type", "string"), ("pattern", "^[A-Za-z0-9_-]+$"), ("default", MiniProgramConfig.DefaultOutputDir))),
            ("maxListItems", IntSchema(1)),
            ("datasets", Obj(("type", "array"), ("items", MiniProgramDatasetSchema()))))));

    private static JsonObject MiniProgramDatasetSchema()
        => Obj(("type", "object"), ("required", Arr("name", "kind")), ("properties", Obj(
            ("name", Obj(("type", "string"), ("pattern", "^[a-z0-9][a-z0-9-]*$"))),
            ("kind", EnumSchema(MiniProgramKinds.All)),
            ("source", StringSchema()),
            ("module", StringSchema()),
            ("scope", StringSchema()),
            ("menu", StringSchema()),
            ("taxonomy", StringSchema()),
            ("fields", StringArraySchema()),
            ("listFields", StringArraySchema()),
            ("detailFields", StringArraySchema()),
            ("sort", Obj(("type", "object"), ("required", Arr("field")), ("properties", Obj(
                ("field", StringSchema()),
                ("order", EnumSchema("asc", "desc")))))),
            ("required", StringArraySchema()),
            ("types", MiniProgramFieldTypesSchema()))));

    private static JsonObject MiniProgramFieldTypesSchema()
        => Obj(("type", "object"), ("additionalProperties", Obj(("$ref", "#/$defs/miniProgramFieldType"))));

    // A type name, or { type, fields } where fields nests the same shape for object and object[].
    private static JsonObject MiniProgramFieldTypeSchema()
        => Obj(("oneOf", new JsonArray(
            EnumSchema(MiniProgramKinds.FieldTypes),
            Obj(("type", "object"), ("required", Arr("type")), ("additionalProperties", false), ("properties", Obj(
                ("type", EnumSchema(MiniProgramKinds.FieldTypes)),
                ("fields", MiniProgramFieldTypesSchema())))))));

    private static JsonObject StringSchema() => Obj(("type", "string"));

    private static JsonObject BoolSchema(bool? defaultValue = null)
    {
        var schema = Obj(("type", "boolean"));
        if (defaultValue is not null)
        {
            schema["default"] = defaultValue.Value;
        }

        return schema;
    }

    private static JsonObject IntSchema(int? min = null, int? max = null)
    {
        var schema = Obj(("type", "integer"));
        if (min is not null)
        {
            schema["minimum"] = min.Value;
        }

        if (max is not null)
        {
            schema["maximum"] = max.Value;
        }

        return schema;
    }

    private static JsonObject StringArraySchema() => Obj(("type", "array"), ("items", StringSchema()));

    // Matches the loader check: each name becomes a robots.txt "User-agent:" line (surrounding spaces are trimmed).
    private static JsonObject AiBotNameArraySchema()
        => Obj(("type", "array"), ("items", Obj(("type", "string"), ("pattern", AiBotNamePattern))));

    private static JsonObject StringMapSchema()
        => Obj(("type", "object"), ("additionalProperties", StringSchema()));

    private static JsonObject PluginToggleSchema()
    {
        var mapping = Obj(
            ("type", "object"),
            ("properties", Obj(
                ("enabled", BoolSchema()),
                ("options", Obj(("type", "object"), ("additionalProperties", true))))));

        return Obj(("oneOf", new JsonArray(BoolSchema(), mapping)));
    }

    private static JsonObject EnumSchema(params string[] values)
    {
        var schema = StringSchema();
        schema["enum"] = new JsonArray([.. values.Select(v => JsonValue.Create(v))]);
        return schema;
    }

    // For values the loader accepts in any case: the enum keeps editor completion,
    // the pattern accepts other casings and surrounding whitespace.
    // Values are limited to ASCII letters, digits and '-', which need no regex escaping.
    private static JsonObject CaseInsensitiveEnumSchema(params string[] values)
    {
        var alternatives = values.Select(v => string.Concat(v.Select(c => c switch
        {
            >= 'a' and <= 'z' or >= 'A' and <= 'Z' => $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]",
            >= '0' and <= '9' or '-' => c.ToString(),
            _ => throw new ArgumentException($"Unsupported character '{c}' in enum value '{v}'.", nameof(values))
        })));
        var schema = StringSchema();
        schema["anyOf"] = new JsonArray(
            Obj(("enum", Arr(values))),
            Obj(("pattern", $"^\\s*(?:{string.Join('|', alternatives)})\\s*$")));
        return schema;
    }

    private static JsonArray Arr(params string[] values)
        => new([.. values.Select(v => JsonValue.Create(v))]);

    private static JsonObject Obj(params (string Key, object? Value)[] values)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in values)
        {
            obj[key] = value switch
            {
                null => null,
                JsonNode node => node,
                string s => s,
                bool b => b,
                int i => i,
                double d => d,
                _ => value.ToString()
            };
        }

        if (
            obj.TryGetPropertyValue("type", out var type)
            && type is JsonValue typeValue
            && typeValue.GetValue<string>() == "object"
            && !obj.ContainsKey("additionalProperties"))
        {
            obj["additionalProperties"] = false;
        }

        return obj;
    }
}
