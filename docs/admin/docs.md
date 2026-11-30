# Docs

> Admin console → **Docs** — `/admin/docs`

The Docs page is a built-in reader for the project's own Markdown documentation.
Every guide that ships in this build — the per-page admin-console guides, the
top-level feature/architecture guides (README, DESIGN, FEATURES, deployment
notes, …) and the bundled plugin guides — is auto-discovered and served back by
the API, so an admin can read the docs that match the exact build they are
running, screenshots and all, without leaving the console or hunting for the
right GitHub tag.

![Docs](../screenshots/admin/docs.png)

## What you can do

- **Browse every shipped document** in a left-hand nav, grouped by category.
  **Admin Console** comes first (the per-page guides are the main reason to open
  this page), then Overview, Operations, Integration, Architecture, Developer,
  Plugins and Reference. The first document in the list opens automatically.
- **Read any document rendered as styled Markdown** — headings, tables, code
  blocks, blockquotes and links are rendered client-side with styling scoped to
  the viewer so it cannot leak into the rest of the console.
- **See embedded screenshots inline** — image references in the docs are served
  by the public `/api/manual/asset` route and rendered in place.
- **Follow doc-to-doc links without leaving the page** — a relative `.md` link
  (for example the "Related" lists in these admin guides) becomes in-portal
  navigation that switches the active document instead of a dead browser link.
- **Trust that the list matches the build**: the catalogue is discovered from
  the files actually present, so adding a doc to git makes it appear here with no
  code change. If a build ships no docs, the page says so ("No docs shipped in
  this build.") instead of showing dead links.

The page is read-only — there is no editing or uploading here. Content comes
from the repo's `docs/` folder (including `docs/admin/` and `docs/plugins/`)
plus the root guides (README, DESIGN, FEATURES), which `docker/api.Dockerfile`
copies into `/app/docs` in the API image; when running from source, the server
walks up from the binary to find the repo's `docs/` folder instead.

## How documents are resolved

At request time the server discovers the catalogue from the files on disk: the
curated root guides get a fixed title and category; every other `docs/*.md`
falls under **Reference**; each `docs/admin/*.md` becomes an **Admin Console**
entry and each `docs/plugins/*.md` a **Plugins** entry, with the title taken
from the file's first `#` heading. Each document gets a stable id (for example
`admin-network`, `plugin-doc-ais`, `readme`).

The id from the URL is looked up in that built catalogue and is never turned
into a filesystem path, so there is no path-traversal surface. An unknown id
returns 404 (`unknown doc`); a known id whose file is missing from the build
returns 404 (`doc not shipped in this build`).

Embedded images and doc-to-doc links are rewritten server-side before the
Markdown is returned: a local image reference becomes an `/api/manual/asset`
URL (resolved strictly within the docs root — anything that escapes the root, is
remote, or is not an image is left untouched), and a relative `.md` link becomes
a `doc:<id>` reference the reader turns into in-portal navigation.

Note: this page is for project documentation. The interactive **API** reference
(Swagger UI) is a separate thing, served at `/api/docs`.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| GET | `/api/manual` | List the docs present in this build: `{ docs: [{ id, title, category }] }`. Admin-only. |
| GET | `/api/manual/content?doc=<id>` | Rendered-ready Markdown for one doc: `{ id, title, markdown }`, with image and doc-to-doc links rewritten. 404 for an unknown id or a doc not shipped in this build. Admin-only. |
| GET | `/api/manual/asset?path=<rel>` | An image file embedded in a doc, resolved strictly within the docs root. Public — the browser loads it as a plain `<img>` with no bearer token (like the map tile proxy); returns 404 for anything outside the root or any non-image path. |

The list and content endpoints require the `administrator` role — a session
bearer token or an admin API key. An unauthenticated request is turned away by
the auth gate with 401; an authenticated non-admin gets 403. The asset route is
public by design, which is safe because it only ever returns an image file
resolving within the docs root.

## Related

- [Development](./development.md) — build/runtime info for the running server.
- [Plugins](./plugins.md) — manage the plugin lifecycle described in the shipped plugin guides.
- [Dashboard](./dashboard.md) — the console landing page.
- [PLUGINS.md](../PLUGINS.md) — one of the documents served by this page.
