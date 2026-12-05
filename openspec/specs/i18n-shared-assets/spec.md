# i18n-shared-assets Specification

## Purpose
Define how root-layout multilingual sites share theme assets and optionally reuse localized content media from the output root.

## Requirements

### Requirement: Shared assets are opt-in for multilingual root-layout sites
Bukit SHALL read an optional `site.sharedAssets` object with a boolean
`enabled`, a boolean `includeMedia`, and an optional list `paths`. Both booleans SHALL default to `false`.
When the site has fewer than two languages, the setting SHALL have no effect,
and Bukit SHALL log the warning `i18n.config.shared_assets_ignored` when
`enabled` is `true`. When `enabled` is `true` and
`site.defaultLanguageInSubdir` is `true`, configuration validation SHALL fail
naming both settings. When sharing is not enabled, every language SHALL keep
its own copy of every asset, exactly as before this change.

#### Scenario: Sharing not enabled
- **WHEN** `languages` is `[en, zh-CN]`, the default language `en` is at the root, and `sharedAssets` is not set
- **THEN** both `dist/assets/style.css` and `dist/zh-CN/assets/style.css` exist

#### Scenario: Sharing enabled
- **WHEN** `languages` is `[en, zh-CN]`, the default language `en` is at the root, and `sharedAssets.enabled` is `true`
- **THEN** `dist/assets/style.css` exists and `dist/zh-CN/assets/style.css` does not

#### Scenario: Prefixed layout rejected
- **WHEN** `sharedAssets.enabled` is `true` and `defaultLanguageInSubdir` is `true`
- **THEN** configuration validation fails naming `sharedAssets.enabled` and `defaultLanguageInSubdir`

#### Scenario: Single-language site
- **WHEN** `languages` is `[en]` and `sharedAssets.enabled` is `true`
- **THEN** the output is identical to a build without `sharedAssets` and the warning `i18n.config.shared_assets_ignored` is logged

### Requirement: The effective shared set is a set of output prefixes
Each entry in `sharedAssets.paths` SHALL be an output path prefix relative to a
language output directory. Entries SHALL be normalized by converting `\` to
`/`, dropping `.` segments and empty segments, and appending a trailing `/` when
missing. A leading `/` or `\` SHALL denote an absolute path and SHALL fail
validation rather than be stripped. Configuration validation SHALL fail for an
empty list, a blank entry, an absolute path (a leading `/` or `\`, a drive
letter, or a UNC prefix), a path containing `..`, or an entry that normalizes to
the output root. Prefix matching and de-duplication SHALL use the same case
rules as output destination identity. When `paths` is not set, it SHALL default
to `assets/`, plus the SCSS output directory when `theme.scss.enabled` is
`true`, de-duplicated, omitting with a warning an SCSS output directory that
normalizes to the output root. A configured list SHALL replace the default. When
sharing is enabled with two or more languages, `paths` is omitted, `includeMedia` is false, and every default prefix is inside
the media prefix, configuration validation SHALL fail because the effective
shared set would be empty. The content media prefix, derived from
`content.media.urlBase`, SHALL be excluded when `includeMedia` is false. In that mode an entry equal to or inside
the media prefix SHALL fail configuration validation, and an entry containing
the media prefix SHALL have it excluded internally. With `includeMedia: true`,
the same configured or default prefixes SHALL apply without the media exclusion.
Enabling the option SHALL NOT add prefixes. Every rule that refers to shared
paths SHALL apply to the effective shared set through a single implementation.

#### Scenario: Root prefix rejected
- **WHEN** `sharedAssets.paths` is `[/]`
- **THEN** configuration validation fails naming the entry

#### Scenario: Leading slash rejected
- **WHEN** `sharedAssets.paths` is `[/assets/]`
- **THEN** configuration validation fails naming the entry as an absolute path

#### Scenario: Windows-style absolute prefix rejected
- **WHEN** `sharedAssets.paths` is `[\assets\]` or `[C:\assets]`
- **THEN** configuration validation fails naming the entry on every platform

#### Scenario: Dot segment normalized
- **WHEN** `sharedAssets.paths` is `[./fonts/]`
- **THEN** the effective shared set contains `fonts/` and `dist/zh-CN/fonts/` is not written

#### Scenario: Blank entry rejected
- **WHEN** `sharedAssets.paths` is `[assets/, ""]`
- **THEN** configuration validation fails naming `site.sharedAssets.paths[1]`

#### Scenario: SCSS output at the root
- **WHEN** `paths` is not set, SCSS is enabled, and the SCSS output directory is the output root
- **THEN** the SCSS output directory is not a default shared prefix and a warning is logged

#### Scenario: SCSS disabled
- **WHEN** `paths` is not set, `theme.scss.enabled` is `false`, and the SCSS output directory is `css/`
- **THEN** the effective shared set contains only `assets/`

#### Scenario: Media path under a shared prefix
- **WHEN** sharing uses the default paths, `includeMedia` is false, and `content.media.urlBase` is `/assets/uploads`
- **THEN** `assets/css/a.css` belongs to the effective shared set and `assets/uploads/x.jpg` does not

#### Scenario: Default prefixes covered by the media prefix
- **WHEN** sharing is enabled with two or more languages, `includeMedia` is false, `sharedAssets.paths` is not set, and `content.media.urlBase` is `/assets` or `/`
- **THEN** configuration validation fails because no default shared prefix remains outside the media prefix

#### Scenario: Explicit media prefix rejected
- **WHEN** `includeMedia` is false, `content.media.urlBase` is `/assets/uploads` and `sharedAssets.paths` is `[assets/uploads/]`
- **THEN** configuration validation fails stating that media sharing is not supported

#### Scenario: Media stays per language
- **WHEN** sharing uses the default paths, `includeMedia` is omitted, and a Chinese post references a media image
- **THEN** the image is written under `dist/zh-CN/assets/uploads/` and its URL keeps the Chinese base URL

### Requirement: The default language owns shared assets
When sharing is enabled, the default language build SHALL plan, write, record,
and clean its assets exactly as without sharing. Every other language SHALL
omit from its asset plan each copied or generated output of the theme asset,
token, or static categories whose destination falls within the effective
shared set. Pages, templated static files, plugin outputs, and projections
SHALL be planned and written per language unchanged, including when they
fall within the effective shared set. The root manifest and language manifest
formats SHALL NOT change.

#### Scenario: Static under assets is shared
- **WHEN** sharing uses the default paths and `static/assets/logo.svg` exists
- **THEN** `dist/assets/logo.svg` exists and `dist/zh-CN/assets/logo.svg` does not

#### Scenario: Other static files are not shared by default
- **WHEN** sharing uses the default paths and `static/fonts/a.woff2` exists
- **THEN** both `dist/fonts/a.woff2` and `dist/zh-CN/fonts/a.woff2` exist

#### Scenario: Configured static prefix
- **WHEN** `sharedAssets.paths` is `[assets/, fonts/]` and `static/fonts/a.woff2` exists
- **THEN** `dist/fonts/a.woff2` exists and `dist/zh-CN/fonts/a.woff2` does not

#### Scenario: Theme tokens shared
- **WHEN** sharing is enabled and the theme defines tokens
- **THEN** `dist/assets/css/theme-tokens.css` exists and `dist/zh-CN/assets/css/theme-tokens.css` does not

#### Scenario: Plugin output within the shared set
- **WHEN** sharing uses the default paths and a plugin writes `assets/plugin-data.json` during the Chinese AfterBuild
- **THEN** the build succeeds and `dist/zh-CN/assets/plugin-data.json` exists

### Requirement: Localized content media reuse is opt-in
With sharing enabled and `includeMedia: true`, a non-default language SHALL reuse
a localized source file when its output path falls inside the effective shared
set and the default language has already written identical bytes at that path.
The language SHALL reference the root base URL, preserve any query string and
fragment, and omit the duplicate from its media copy plan. Files outside the
shared prefixes, files absent at the root, and files with different bytes SHALL
retain their language-local URLs and outputs.

#### Scenario: Same path with identical or different bytes
- **WHEN** `includeMedia` is true, `assets/uploads/` is shared, and the English root and Chinese variant have identical `hero.jpg` files but different `map.jpg` files
- **THEN** the Chinese page references the root hero and its own map, and the Chinese output contains only its version of the map among these two files

#### Scenario: Media prefix selected explicitly
- **WHEN** `includeMedia` is true, `content.media.urlBase` is `/uploads`, and `sharedAssets.paths` contains `uploads/`
- **THEN** configuration validation accepts that prefix and files there qualify for the same byte comparison

### Requirement: The default language builds first when sharing is enabled
When sharing is enabled, the default language build SHALL complete before any
other language build starts, in both in-process and worktree builds. The other
languages SHALL then run concurrently up to `build.languageJobs`. When the
default language build fails, no other language build SHALL start and the
published output SHALL remain unchanged. When sharing is not enabled, language
scheduling SHALL be unchanged.

#### Scenario: Default language listed last
- **WHEN** sharing is enabled, `languages` is `[zh-CN, en]`, the default language is `en`, and `languageJobs` is `2`
- **THEN** the `en` build completes before the `zh-CN` build starts

#### Scenario: Default language failure
- **WHEN** sharing is enabled and the default language build fails
- **THEN** no other language build starts and the published output is unchanged

### Requirement: Templates reference shared assets through asset_base_url
Templates SHALL receive `site.asset_base_url`. When sharing is enabled it SHALL
equal the site root base URL without a language segment, preserving a non-root
base URL such as `/repo`. Otherwise it SHALL equal the current language
`base_url`. It SHALL use the same normalization as `base_url`. Bukit SHALL NOT
rewrite asset URLs written by templates. The Starter theme SHALL reference its
assets through `site.asset_base_url`, mapping a value of `/` to an empty string
before joining paths, as it already does for `base_url`.

#### Scenario: Asset URL on a non-default language page
- **WHEN** sharing is enabled, `site.baseUrl` is `/repo`, and a `zh-CN` page renders `{{ site.asset_base_url }}/assets/style.css`
- **THEN** the rendered URL is `/repo/assets/style.css`

#### Scenario: Asset URL with sharing disabled
- **WHEN** sharing is not enabled, `site.baseUrl` is `/repo`, and a `zh-CN` page renders `{{ site.asset_base_url }}/assets/style.css`
- **THEN** the rendered URL is `/repo/zh-CN/assets/style.css`

#### Scenario: Starter theme at the site root
- **WHEN** sharing is enabled, `site.baseUrl` is `/`, and a `zh-CN` page is rendered with the Starter theme
- **THEN** its stylesheet URL is `/assets/style.css`

#### Scenario: Starter theme at the site root with sharing disabled
- **WHEN** sharing is not enabled, `site.baseUrl` is `/`, and the `en` default language page is rendered with the Starter theme
- **THEN** its stylesheet URL is `/assets/style.css`

### Requirement: Core-generated site URLs follow the shared set
When sharing is enabled, every site-relative URL that Bukit itself resolves to
an absolute or base-prefixed URL, including SEO images, author images, and
structured data URLs, SHALL use the site root base URL when its path, without
query string or fragment, falls within the effective shared set, and the current language base URL otherwise.
Localized content media URLs SHALL follow the media reuse requirement above.
In a non-default language, when the content media fallback image path falls
within the effective shared set, its rewritten URL SHALL use the site root base
URL and media validation SHALL require the file to exist under the shared asset
root instead of in that language's planned outputs.

#### Scenario: Default SEO image on a non-default language page
- **WHEN** sharing is enabled, `site.url` is `https://example.com`, `site.baseUrl` is `/repo`, `seo.defaultImage` is `/assets/og.png`, and a `zh-CN` page has no own image
- **THEN** its `og:image` is `https://example.com/repo/assets/og.png`

#### Scenario: Media fallback on a non-default language page
- **WHEN** sharing uses the default paths, `site.baseUrl` is `/repo`, `defaultImageUrl` is `/assets/images/noneimg-news.jpg`, and a `zh-CN` page falls back to it
- **THEN** the page references `/repo/assets/images/noneimg-news.jpg` and the Chinese media validation passes

#### Scenario: Shared SEO image with a query string
- **WHEN** sharing is enabled, `site.url` is `https://example.com`, `site.baseUrl` is `/repo`, and a `zh-CN` page sets `og_image` to `/assets/og.png?v=2`
- **THEN** its `og:image` is `https://example.com/repo/assets/og.png?v=2`

### Requirement: Non-default languages reuse shared image variants read-only
Variant size planning and file naming SHALL be a single function that
distinguishes generated files from `srcset` and WebP candidates, and that is
used by variant generation, WebP mapping, the `srcset` transform, and the
shared mapping below. When sharing is enabled, a non-default language build
SHALL use the image entries omitted from its own asset plan and the localized
media references that reuse a root file to identify shared source images,
without scanning the shared asset root, and SHALL build a shared
WebP mapping for them by reading the shared asset root, including a candidate
only when its file exists and its freshness record is valid for the current
source. Shared mapping URLs SHALL use the site root base URL. Its WebP picture
rewrite SHALL use its own mapping combined with the shared mapping, SHALL run
when the shared mapping is not empty even if the language has no image of its
own, and SHALL accept image URLs prefixed by its own base URL, or prefixed by
`site.asset_base_url` with a remaining path within the effective shared set. A
non-default language build SHALL NOT create, modify,
or delete any file within the effective shared set at the shared asset root,
and SHALL NOT run orphan or freshness cleanup there. Variant generation for the
default language and its failure policy SHALL be unchanged.

#### Scenario: Shared theme image on two language pages
- **WHEN** sharing is enabled with WebP output, `site.baseUrl` is `/repo`, and an English page and a Chinese page both use `/repo/assets/hero.jpg`
- **THEN** each variant exists once under `dist/assets/` and both pages contain a WebP `<picture>` source whose URLs start with `/repo/assets/`

#### Scenario: Default language variant failure in warn mode
- **WHEN** sharing is enabled, `site.pluginFailMode` is `warn`, and generating the WebP variant of a shared image fails in the default language
- **THEN** the Chinese page that uses the image keeps its original `<img>` and references no missing variant

#### Scenario: Non-shared image at the site root
- **WHEN** sharing uses the default paths, `site.baseUrl` is `/`, and a Chinese page references `/images/a.jpg`
- **THEN** the image is not treated as shared and the Chinese build reads no file from the shared asset root for it

#### Scenario: Language without its own images
- **WHEN** sharing is enabled with WebP output and the Chinese build has no image of its own but its page uses the shared `/assets/hero.jpg`
- **THEN** the Chinese page contains a WebP `<picture>` source for it

### Requirement: Shared asset settings affect incremental rendering
A change to the effective shared set or to `site.asset_base_url` SHALL change
the render dependency hash. When sharing is not enabled, the hash input SHALL be
unchanged from before this change. After the setting changes between builds, every
page SHALL be re-rendered, and the existing per-language stale output cleanup
SHALL remove or restore non-default language copies without a protected clean.

#### Scenario: Enabling sharing on an incremental build
- **WHEN** a site built with sharing disabled and `build.clean: false` is rebuilt with sharing enabled
- **THEN** `dist/zh-CN/assets/style.css` no longer exists, `dist/assets/style.css` remains, and Chinese pages rendered with the Starter theme reference `/assets/style.css`

#### Scenario: Disabling sharing on an incremental build
- **WHEN** a site built with sharing enabled and `build.clean: false` is rebuilt with sharing disabled
- **THEN** `dist/zh-CN/assets/style.css` exists again and Chinese pages rendered with the Starter theme reference `/zh-CN/assets/style.css`

#### Scenario: Changing shared paths on an incremental build
- **WHEN** a site built with sharing enabled and `build.clean: false` is rebuilt with `sharedAssets.paths` changed from the default to `[assets/, fonts/]`
- **THEN** every page is re-rendered

#### Scenario: Changing the root base URL with sharing enabled
- **WHEN** a site built with sharing enabled and `build.clean: false` is rebuilt with `site.baseUrl` changed from `/` to `/repo`
- **THEN** every Chinese page is re-rendered and references `/repo/assets/style.css`

### Requirement: Worktree builds share assets like in-process builds
In worktree builds with sharing enabled, the parent SHALL run the default
language worker to completion before dispatching other workers, and SHALL pass
every worker the shared asset root, which is the staging output root. Workers
SHALL apply the same asset plan filtering, URL rules, and read-only variant
reuse as in-process language builds. Worktree and in-process builds of the same
input SHALL produce the same relative file paths and contents.

#### Scenario: Worktree and in-process equivalence
- **WHEN** the same clean commit with sharing enabled is built once by a worktree build and once in process
- **THEN** both outputs contain the same relative file paths with the same contents, and neither contains `zh-CN/assets/style.css`
