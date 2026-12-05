# 11 I18n And SEO

Bukit handles language variants and SEO metadata inside the build pipeline.

## i18n Config

```yaml
site:
  languages: [en, zh-CN, ms]
  defaultLanguage: en
  defaultLanguageInSubdir: false  # true puts every language, including the default, under /<language>/
  defaultLanguageRedirect: true   # noindex home redirect page
  defaultLanguageLegacyRedirects: false  # true: redirect every old /<default>/... page
  sitemapMode: index
  feed:
    mode: split
  search:
    mode: index
    route: /search/
build:
  languageJobs: 2
```

Content without a language value belongs to `defaultLanguage`.

`site.languages` is the only language setting. One entry (or none, which means
`[zh-CN]`) is a single-language site built at the output root; two or more entries
build one variant per language.

With `defaultLanguageInSubdir: false` (the default), the default language builds into
`dist/` with the site root base URL, while other languages keep `dist/<language>/`, so
adding a second language does not change the default-language URLs. With `true`, every
language builds into `dist/<language>/`. The default
`defaultLanguageRedirect: true` writes a noindex redirect page so the home URL works
on static hosting: `dist/index.html` → `/<defaultLanguage>/` in the prefixed layout,
or `dist/<defaultLanguage>/index.html` → `/` in the root layout. Set
`defaultLanguageRedirect: false` when the host or CDN already redirects the home
URL and would otherwise be overridden. With the root layout and `search.mode: merged`,
the merged index stays at `/search.json` and the default language's own index moves
to `/<defaultLanguage>/search.json`. A theme search page that fetches
`{{ site.base_url }}/search.json` therefore receives the merged index on
default-language pages; filter its records by `language`. The starter theme
search page keeps records whose `language` matches `{{ site.language }}` (or is
`und`), so it searches only the current language. Default-language
reports move to `.bukit/variants/<language>/`.

### Upgrading a site that relied on the old prefixed default

Before this change `defaultLanguageInSubdir` defaulted to `true`. A multilingual site
that never set it now builds its default language at the root. To keep the existing
`/<defaultLanguage>/...` URLs, add `defaultLanguageInSubdir: true`; otherwise follow the
migration steps below. The first build after the layout changes runs the protected
clean of the output directory, which needs `dist/.bukit-output-marker`.

### Migrating an existing site to the root layout

Switching a live site to `defaultLanguageInSubdir: false` moves every default-language
page from `/<defaultLanguage>/<path>/` to `/<path>/`. Only the old home page gets a
redirect by default. If your host can issue 301s (Netlify, Cloudflare Pages, S3/CDN
rules), add a `/<defaultLanguage>/*` → `/*` rule there: a 301 is a stronger migration
signal than a page redirect. Do not enable the option below in that case, because the
generated files can shadow host rules that are not forced. With `search.mode: merged`,
exclude `/<defaultLanguage>/search.json` from a forced rule, or the default-language
search fragment loads the merged index instead of its own.

On static hosts that cannot redirect, such as GitHub Pages, set
`defaultLanguageLegacyRedirects: true`. Bukit then writes a noindex meta-refresh page at
the old prefixed path of every default-language HTML page: content pages, collection
lists and pagination, taxonomy pages, static HTML routes, and aliases (an alias
`/old/` also gets `/<defaultLanguage>/old/`, pointing straight at the page). The home
page stays controlled by `defaultLanguageRedirect`. A redirect is skipped when your
own content, alias, list, or static file already uses that path, and the build logs
one summary line, `i18n.legacy_redirects.derived count=… skipped=… bytes=…`.

Keep in mind:

- Non-HTML files are not redirected: subscribers of `/<defaultLanguage>/rss.xml` need the
  new feed URL, and a moved sitemap must be resubmitted to search engines.
- Taxonomy alias redirects are not migrated.
- Plugin outputs should not use the old `/<defaultLanguage>/` prefix: a plugin file written
  at a redirect's path fails the build.
- Each redirect is a small file (about 0.5 KB), so the default-language file count roughly
  doubles. Route counts in `routes.json` and the build report, and the default language's
  `derived` count in `--metrics`, grow by the same number, and the redirects appear in
  `publish-audit-report.json` as non-indexable.
- The option has no effect with the prefixed layout and logs
  `i18n.config.legacy_redirects_ignored`. Turning it off later removes the redirects.

The root layout reserves other language codes as first path segments. A default
language page, list, taxonomy, alias, derived document, static file, or plugin
output whose first segment equals another language code fails with
`i18n-route-reserved-language-prefix` (case-insensitive). The default language's own
code remains available for legacy aliases such as `/en/about/`. A default-language
`static/robots.txt` becomes the site robots file. The name must be exactly
`robots.txt`: any other casing, such as `Robots.txt`, and any static file that collides
with another root-owned output fail with `i18n-root-output-conflict` before copying.
Crawlers read `robots.txt` only at the host root, so Bukit writes one there for a
multilingual site and none under a language directory.

Each language keeps its own `404.html` when its static directory has one. Hosts that
serve the nearest `404.html` up the path, such as Cloudflare Pages, then show the
error page in the visitor's language; hosts that use only the root file, such as
GitHub Pages, show the default language's page.

## Language Diagnostics

The build reports these warnings:

| Event | Meaning |
|---|---|
| `i18n.document.language_unknown` | A page `language` is not in `site.languages`, so the page is dropped. |
| `i18n.document.i18n_key_duplicate` | Two pages in the same language use the same `i18nKey`; hreflang and merged sitemap alternates can point to only one of them. |
| `taxonomy.term.i18n_key_duplicate` | Two terms of one kind in the language being built use the same `i18nKey`; neither pairs by key, and both fall back to pairing by URL. A term of another language sharing the key is not a duplicate (see Pairing term pages across languages). |
| `i18n.config.default_language_layout_ignored` | `site.defaultLanguageInSubdir` is `true`, `site.defaultLanguageRedirect` is `false`, or `site.defaultLanguageLegacyRedirects` is `true`, but `site.languages` has fewer than two languages, so the single-language output is unchanged. |
| `i18n.config.legacy_redirects_ignored` | `site.defaultLanguageLegacyRedirects` is `true` but the default language is still prefixed (`defaultLanguageInSubdir: true`), so there are no old URLs to redirect. |
| `i18n.config.shared_assets_ignored` | `site.sharedAssets.enabled` is `true` on a single-language root-layout site, so sharing is ignored. |
| `i18n.config.shared_assets_path_ignored` | The enabled SCSS output directory normalizes to the output root, so it is not added to the shared set. |

Warnings are capped at five per kind, followed by one summary line. A single-language
site that intentionally selects one language from a mixed-language source will warn
about the other languages on every build; this is expected unless those sources are
split or filtered.

An explicit `bukit build` with two or more configured languages automatically
isolates each language in a detached Git Worktree and a separate Bukit process.
A single configured language stays in the normal in-process build and does not
require Git. Every Worktree Worker uses the same committed `HEAD` and the same
parent-produced content snapshot; root sitemap, feed, search, agent-manifest,
llms, reports, and manifests are still produced by the existing aggregate
pipeline after every language succeeds.

Worktree mode fails closed. The site must be inside a Git repository, and the
configuration, Markdown content, theme/layout/static inputs, and local plugins
used by the build must be tracked and clean. The site directory must also have
no staged, unstaged, or untracked changes, including files outside the configured
inputs. Required input symlinks must be relative and resolve within the repository;
absolute input symlinks are rejected because they bypass the snapshot. Passing this
check does not override a source reader's own no-follow rules: for example, a
Markdown source directory symlink is not supported. A custom
`content.media.downloadDir` must be a relative path without `..`.
Its resolved path must be inside the repository, and tracked changes there block the
build. Git-ignored files in a custom media directory are included in one staged
snapshot shared by all workers. Downloads are committed with the output only after
every language succeeds. Changes to the original media directory are detected by relative
path, file size, and modification time and abort the commit; do not edit it during the build.
A same-size change that preserves the modification time may not be detected. Symbolic links
inside the media directory are rejected, so a media directory containing any symbolic link
now fails a multilingual build. The default
media cache is passed separately. Unrelated changes elsewhere in the repository do not block the
build. Other ignored or external required inputs are rejected. `bukit dev`, the build
performed by `bukit deploy`, and direct `SiteEngine` callers retain the
in-process behavior and do not impose these Git requirements.

`build.languageJobs` limits simultaneously running language Worker processes.
`bukit build --jobs N` continues to limit page rendering inside each Worker.
For memory-constrained builders, start with `languageJobs: 1` and `--jobs 1`, then
measure before increasing concurrency.
Worktree isolation fixes the Git snapshot, process failure boundary, and output
commit boundary; it is not a plugin security sandbox and does not guarantee a
faster build.

If a process stops during a build, the next build attempts to recover its recorded
transaction. Interrupted record updates leave uniquely named pending files; Git
builds store them in Git's administrative directory, and Bukit does not delete
files whose ownership is unknown. If a backup is missing or output changed, Bukit
stops rather than deleting files. Preserve reported files and inspect them before
retrying. This is not a power-loss guarantee.

## Per-language site identity

`site.title`, `site.description`, `site.seo.titleSeparator` and `site.seo.organization`
describe the site in every language unless `site.i18n.<lang>` replaces them in that language's build:

```yaml
site:
  title: Silk Road Notes
  description: Notes on trade and travel
  languages: [en, ms]
  seo:
    organization:
      name: Silk Road Media
      url: https://example.com
  i18n:
    ms:
      title: Nota Jalan Sutera
      titleSeparator: " – "
      description: Nota tentang perdagangan dan pengembaraan
      organization:
        name: Media Jalan Sutera
```

The `ms` build then uses the Malay values everywhere it reads the site identity: the
page `<title>` suffix, `og:site_name`, the default description, JSON-LD `WebSite` and
`Organization`, its own feeds and `llms.txt`, and `site.title` in templates. Organization
fields merge one by one, so `url`, `logo`, `sameAs` and `type` above stay the top-level
values. `titleSeparator` replaces `site.seo.titleSeparator` for `{separator}` in that
language's title templates (it may be explicitly empty); a language without one keeps the
top-level separator. Outputs merged across languages at the output root (`site.feed.mode: merged`,
the root `llms.txt`) keep the top-level identity.

Only `title`, `description`, `titleSeparator` and `organization` (`name`, `url`, `logo`,
`sameAs`) are accepted. The language key must be a `site.languages` entry written the same way, and a
single-language site sets its identity with the top-level keys instead.

## Shared assets

A root-layout multilingual site can keep one copy of theme assets instead of one per
language:

```yaml
site:
  languages: [en, zh-CN]
  defaultLanguage: en
  defaultLanguageInSubdir: false
  sharedAssets:
    enabled: true
    includeMedia: true          # optional; defaults to false
    # paths: [assets/, fonts/]   # optional; replaces the default
```

- The default language owns the shared files. It writes the copied/generated theme
  assets, SCSS output, tokens, and static outputs inside the shared prefixes once
  and records them in its own
  manifest. Other languages omit those copied/generated
  entries; pages, templated static files, and plugin outputs are still written
  per language.
- `paths` is a list of output prefixes. When omitted it is `assets/` plus the enabled
  SCSS output directory. With the default `includeMedia: false`, the media prefix
  (`content.media.urlBase`, normally `/assets/uploads`) is excluded. In that mode,
  an explicit prefix at or below the media prefix fails validation, as does
  omitting `paths` when the media prefix covers all default prefixes.
- Templates must reference shared theme assets through `site.asset_base_url`, not
  `site.base_url`. It is the root base URL (`/repo` stays `/repo`, or `/` at the site
  root) while the current language is still available as `site.base_url`. Map a `/`
  value to an empty string before joining paths, exactly as the Starter theme does.
- When sharing is enabled, the whole default-language build runs before any other
  language starts. With parallel languages (`languageJobs > 1`) this adds roughly
  one default-language build to wall time; it is not just an asset-copy delay. The
  benefit is that shared files and image variants exist before the others run.
- With `includeMedia: true`, a language can reuse a localized image already in the
  root output at the same path with identical bytes. The path must match a shared
  prefix. For example, with the configuration above and a site hosted at `/`,
  a Chinese page can use `/assets/uploads/hero.jpg` and its available root
  `srcset` and WebP variants. A Chinese-only image or a different version of
  the same image uses `/zh-CN/assets/uploads/…`. If media lives under `/uploads`,
  add `uploads/` to `paths` along with the other prefixes you want to share.
- A fallback image in the shared set, such as `/assets/images/noneimg-news.jpg`
  under the default prefixes, uses the root URL in either mode.
- On a single-language site with the root layout, sharing is ignored with
  `i18n.config.shared_assets_ignored`. The `enabled: true` with
  `defaultLanguageInSubdir: true` validation error applies regardless of language
  count, including a single-language site, because the prefixed layout has no root
  copy owner.

## SEO Config

```yaml
site:
  url: https://example.com
  seo:
    enabled: true
    renderMode: inject
    diagnostics: warn
    homeTitleTemplate: "{siteTitle}"
    pageTitleTemplate: "{pageTitle}{separator}{siteTitle}"
    titleSeparator: " | "
    defaultImage: /assets/og.png
    twitterSite: "@example"
    defaultAuthor: Example News Desk
    defaultAuthorType: Organization
    organization:
      type: NewsMediaOrganization
      name: Example News
      url: https://example.com/
      logo: https://example.com/assets/logo.png
      sameAs:
        - https://www.linkedin.com/company/example/
    schema:
      webPage: true
      collectionPage: true
      searchAction: true
      breadcrumbHome: true
      breadcrumbParent: categories
      articleType: NewsArticle
    authors:
      Aisha:
        type: Person
        url: /about/aisha/
        image: /images/aisha.jpg
        sameAs:
          - https://www.linkedin.com/in/aisha/
```

BreadcrumbList JSON-LD lists real parent routes by URL path, then the current
page. `site.seo.schema.breadcrumbHome: true` starts every list with the home page
(its title, or `site.title` when there is no home route). `breadcrumbParent` names
a taxonomy kind: content listed on one of its term pages gets that term's first
page as parent, so `/2596/` in category "news" becomes Home › news › post. The
term page follows the URL ancestors, so `/business/2596/` becomes Home ›
business › news › post; a term page that is itself a URL ancestor appears once,
in URL order. The document's own term order wins; otherwise the first term page
listing it. Term
names follow `content.routeMetadata` titles. Both are off by default. A
`breadcrumbParent` that is not a configured taxonomy kind (or `tags`/`categories`
without `taxonomy.kinds`) fails validation. With either option on, incremental
builds re-render a page when any of its breadcrumb names or targets change.

A page can name its breadcrumb parent in front matter (or a Notion property)
with `parent_url`, the site path of a generated page, without `site.baseUrl`
or language prefix. Its trail is then the parent's trail followed by the page,
instead of the URL-inferred one, and parents are followed recursively:

```yaml
---
title: 巴生谷三日游
parent_url: /malaysia/routes/
---
```

With `breadcrumbHome: true`, `/routes/klang/` becomes Home › 马来西亚 › 路线 ›
巴生谷三日游 when `/malaysia/routes/` itself infers 马来西亚 from its URL (or
names it with its own `parent_url`). `parent_url: /` makes the home page the
parent.

Pages below a rewritten page in the URL follow it. A page without
`parent_url` whose nearest generated URL ancestor has a rewritten trail gets
that trail followed by the page; levels without a page are still skipped, and
this repeats down the URL. If `/malaysia/routes/` sets `parent_url: /`, its
trail is Home › 路线 and `/malaysia/routes/klang/` becomes Home › 路线 › 巴生谷
rather than Home › 马来西亚 › 路线 › 巴生谷; `/malaysia/kl/` keeps Home ›
马来西亚 › 吉隆坡. Such a page takes its ancestor's trail in place of a
`breadcrumbParent` taxonomy parent.

The field is named apart from `site.seo.schema.breadcrumbParent`,
which takes a taxonomy kind for all pages. A parent that is not a generated
page, is not a site path (a full URL or a path without the leading `/`), or is
the page itself logs `seo.breadcrumb_parent_missing route=<url> parent=<value>`;
pages whose parents form a cycle, or whose parent's trail already contains the
page or leads back to it through URL ancestors (such as `/a/` naming `/a/b/`),
log `seo.breadcrumb_parent_cycle`. Both warnings show `parent=` as written. Those pages
keep their URL-inferred trail, and pages that only lead into a cycle keep their
parent. Both are warnings, also under `site.seo.diagnostics: strict`. When any
page sets `parent_url`, incremental builds re-render a page when any of its
breadcrumb names or targets change.

`site.seo.schema.searchAction` permits output; `site.search.route` explicitly
declares that a complete search page exists. When both switches and SEO are
enabled, the route must be present in each variant's final HTML route inventory
and `site.url` must be set, or the build fails with `ConfigInvalidValue`. The
target is `<site.url><baseUrl><language-prefix><route>?q={search_term_string}`.
When `route` is omitted, Bukit emits no SearchAction. Search index or UI fragment
generation alone does not enable it.

`site.seo.organization.type` accepts only `Organization` and
`NewsMediaOrganization`. Organization `url` and `logo` may be absolute HTTP(S)
URLs or root-relative URLs resolved against `site.url`; only absolute HTTP(S)
results are emitted. `site.seo.organization.sameAs` contains explicit identity URLs,
omits an empty array, and is never guessed. The configured organization becomes
the matching publisher for article JSON-LD.

`site.seo.defaultAuthor` is the last author fallback for article JSON-LD and
`page.seo.article.author`. It is used only when a page has no `authoredBy`
relation, no `author` field, and no GEO author; any of those wins. The type is
`site.seo.defaultAuthorType` (`Person` by default, or `Organization`). Use it
when one person or organization publishes all content without per-page
bylines. It does not change the content model, feeds, or `llms.txt`.

`site.seo.authors` gives authors a structured-data profile without author pages.
Keys match an `author` text byline, a GEO author name, `site.seo.defaultAuthor`,
or an `authoredBy` id, ignoring case. An entry supplies `url`, `image`, `sameAs`
and, when the page declares none, `type`. A page's own GEO author `url` and
`sameAs` win over the entry. A Markdown `authoredBy: <id>` that no relation
resolver expanded takes its whole profile from the matching entry (`name`
defaults to the key); without an entry it still blocks the build. For a resolved
`authoredBy` relation the entry's `url` replaces the generated `/authors/<slug>/`
path, which Bukit does not check exists. Root-relative URLs resolve against the
site URL.

Article pages that set no schema type (front-matter `schema_type`,
`seo_schema_type`, or `schemaType` inside the `geo` map) use `site.collections.<name>.seo.articleType`, then
`site.seo.schema.articleType`, then `BlogPosting`. Both accept `BlogPosting` or a
schema.org type ending in `Article`, spelled in exact case (`TechArticle`, not `techarticle`).

When the social image is a file of this site (content media, theme `assets/`, or
a static file), Bukit reads its size and writes `og:image:width`,
`og:image:height`, and `og:image:type` after `og:image`, so platforms can lay out
the preview before fetching the image. Themes in `theme` render mode read them as
`page.seo.og.image_width`, `page.seo.og.image_height`, and
`page.seo.og.image_type`. External images get none. A WebP share image warns
`seo.og_image_webp` (and `seo.twitter_image_webp`), because some platforms, such
as WhatsApp and WeChat, show no preview for WebP; use JPEG or PNG there.
Incremental builds re-render pages when a share image changes size or type.

For collection list routes, `site.collections.<name>.noindexWhenEmpty: true`
marks an empty result as `noindex,follow`. The same indexability decision
removes that empty route from sitemap, search output, `llms.txt`, and
`llms-full.txt`.

`SeoPipeline` builds page-level metadata, alternate links, Open Graph, Twitter,
article metadata, JSON-LD, and report issues. The `Title` property on `SeoModel`
remains the SEO and social title. Its `DocumentTitle` property, exposed as
`page.seo.document_title`, is resolved independently for the final HTML
`<title>`. Page-level JSON-LD names, headlines, and the final breadcrumb item
instead use the visible route/content title, so an `seo_title` override does
not replace the content heading in structured data.

The `/` route uses `homeTitleTemplate`; content, list, taxonomy, and pagination
routes use `pageTitleTemplate`. `{pageTitle}` is the already resolved semantic
SEO title, so it includes `seo_title` overrides and pagination suffixes. Supported
placeholders are case-insensitive `{pageTitle}`, `{siteTitle}`, and
`{separator}` only. A page template must contain `{pageTitle}`; a home template
must contain `{pageTitle}` or `{siteTitle}`.

## Taxonomy Metadata Language

Derived taxonomy titles and summaries use the language of the current build
variant. Languages beginning with `zh` use Chinese punctuation and pagination
wording; unsupported languages fall back to English. The built-in Chinese kind
names are `标签` and `分类`. Custom kinds keep their key when no title is
configured.

A kind's configured `title`, `description` and `singularTitlePrefix` apply to every
language. Give a language its own labels with `taxonomy.kinds[].i18n.<lang>`; unset
labels keep the kind's values:

```yaml
taxonomy:
  kinds:
    - key: tags
      title: 资讯标签
      description: 按标签浏览商务资讯。
      singularTitlePrefix: 标签
      i18n:
        en:
          title: Insight tags
          description: Browse insights by tag.
          singularTitlePrefix: Tag
```

The `en` build then titles a term page `Tag: Malaysia` in its HTML and in its Markdown
and JSON representations; the Chinese build keeps `标签：Malaysia`. The key must be a
`site.languages` entry written the same way and needs two or more languages; the labels
must not be blank.

Derived pages (taxonomy, pagination and archive pages) carry the language of the build
that derives them, so their JSON and Markdown representations, agent manifest entries and
JSON-LD name that language instead of `und`.

Term descriptions remain unchanged on page 1. On page 2 and later, Bukit adds
the current-language page number and visible item range. The effective metadata
priority is route metadata SEO fields, route metadata visible fields, term
metadata, taxonomy kind config, then Core localized defaults. The same effective
SEO description feeds meta, Open Graph, Twitter, and CollectionPage JSON-LD.
Use an SEO-specific route metadata field only when that value should differ from
the visible summary.

### Pairing term pages across languages

Term pages pair across languages by URL, so `/tags/malaysia/` and `/ms/tags/malaysia/` are
alternates, but localized slugs such as `/tags/马来西亚/` and `/en/tags/malaysia/` are not.
Give each localized term the same `i18nKey` to pair them, either in its metadata file
`content/_taxonomy/<kind>/<slug>/_index.md`:

```markdown
---
i18nKey: malaysia
---
```

or as an `i18nKey` field on a `sourceKey: tags` or `sourceKey: categories` data document.
Term pages with the same kind, key and page number then list each other in hreflang
and sitemap alternates. Taxonomy index pages still pair by URL.

Each language builds its term pages from its own pages, but terms that no page uses,
such as Notion select options, reach every language. A term's language in a build is:

1. the language being built, when one of that language's pages uses the term;
2. otherwise the `language` in its metadata file (`language: zh-CN`), if set;
3. otherwise unknown.

A term of another language never keeps its key in that build. When one term of the
built language and terms of unknown language share a key, the built language's term
keeps it, so a Chinese and an English term may declare the same key. Only two terms of
the built language, or two of unknown language and none of the built language, sharing
a key are duplicates. Set `language` on terms that no page uses yet if you want them to
pair before they have pages.

## Breadcrumb Route Contract

Breadcrumb JSON-LD uses only strict URL ancestors present in the current
language variant's final HTML route inventory, unless the page or its nearest
generated URL ancestor has a trail rewritten by `parent_url` (see above). Content, taxonomy, list and
pagination, filtered list, and managed static HTML routes participate. Matching
ignores case and trailing slashes, but does not invent a route from a URL
segment. Thus `/companies/page/2/` can include `/companies/` but not
`/companies/page/`, and a disabled taxonomy index is omitted.

The current route is always last. A non-home page with no real parent keeps a
single current-page item; the home route has no BreadcrumbList. `site.url` and
the active base/language prefix are applied to each target. Without `site.url`,
relative targets retain the existing compatibility behavior and the schema
audit reports a warning.

In `inject` mode, Core removes existing head titles and writes exactly one
HTML-encoded document title. `theme` and `off` still expose the SEO model and
run diagnostics, but leave title rendering to the theme. Per-page
`seo_inject: false` also skips mutation. In all cases the final report inspects
the actual HTML output. HTML without a standard complete head is preserved
rather than repaired implicitly.

## Migrating to the root layout

Switching `defaultLanguageInSubdir` from `true` to `false` removes every old
`/<language>/...` default-language URL. The generated `/<language>/index.html`
redirect only covers the old home page. Before deploying:

- For the first root-layout build, confirm `dist/.bukit-output-marker` exists. If
  it does not, move the old output aside or point `build.output` at a dedicated
  empty directory; the protected clean path refuses an unmarked output directory.

- Add host redirects from `/<language>/*` to `/*` (for example a Netlify
  `_redirects` rule or a Cloudflare Pages redirect rule). GitHub Pages cannot issue
  a server 301; keep the redirect page or write aliases for important old URLs.
  With `search.mode: merged`, keep `/<language>/search.json` out of a forced rule.
- Remove any existing `/` → `/<language>/` redirect rule, which would now override
  the new home page, then purge the CDN cache.
- Rebuild the `seo diff` baseline and resubmit sitemaps in Search Console. In
  `split` mode the default language sitemap moves to the root `sitemap.xml`; in
  `index` mode it stays at `/<language>/sitemap.xml`.
- Update Analytics path filters and CI scripts that hard-code `dist/<language>`.
- Read default-language reports from
  `dist/.bukit/variants/<language>/seo-report.json`, for example
  `bukit seo audit --report dist/.bukit/variants/en/seo-report.json`.
- Before adding a language, check existing default-language routes for a first
  segment equal to the new language code; the build fails with
  `i18n-route-reserved-language-prefix`.

## Audits

Run `seo audit` after `build`:

```bash
bukit build --clean
bukit seo audit --dir dist --strict
```

Use `seo diff` to compare reports in CI when you want to limit new warnings or
route removals.

The final report keeps the `seo-report.v1` route schema unchanged and adds title
quality through issue codes:

| Issue | Severity | Meaning |
|---|---|---|
| `seo.document_title_missing` | error | No head document title exists. |
| `seo.document_title_empty` | error | At least one head document title is empty. |
| `seo.document_title_multiple` | error | More than one head document title exists. |
| `seo.document_title_too_long` | warning | The normalized title exceeds 60 characters. |
| `seo.document_title_mismatch` | inject: error; theme/off: warning | Actual HTML differs from the resolved model title. |
| `seo.document_title_duplicate` | warning | Unrelated routes share the same actual HTML title; mutual hreflang alternates are excluded. |
| `seo.html_head_missing` | warning | The output has no standard complete head. |
| `render.output_truncated` | error | The output opens `<html>` but has no `</html>`; rendering was cut short. Title and head checks are skipped for that page. |

BreadcrumbList audit codes use the `seo.schema_breadcrumb_*` prefix and check a
non-empty item array, ListItem type, consecutive positions, non-empty names, and
valid item URLs.

If an HTML output file exists without a head, both
`seo.html_head_missing` and `seo.document_title_missing` are emitted. If the
route output file itself is absent, only `seo.output_file_missing` is emitted to
avoid cascading noise.
