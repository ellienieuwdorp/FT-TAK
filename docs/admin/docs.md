# Docs

> Admin console → **Docs** — `/admin/docs`

The Docs page is a built-in reader for the project's own Markdown documentation —
the guides from this repository (README, DESIGN, PLUGINS, deployment notes, …)
ship inside the server image and are served back by the API, so an admin can
read the docs that match the exact build they are running without leaving the
console or hunting for the right GitHub tag.

![Docs](../screenshots/admin/docs.png)

## What you can do

- **Browse the shipped documents** in a left-hand nav, grouped by category
  (Developer, Operations, Integration, Architecture, Reference). The first
  document in the list opens automatically.
- **Read any document rendered as styled Markdown** — headings, tables, code
  blocks, blockquotes and links are rendered client-side with styling scoped to
  the viewer so it cannot leak into the rest of the console.
- **Trust that the list matches the build**: the server keeps a fixed catalogue
  of document ids mapped to filenames and only lists entries whose file is
  actually present. If a build ships no docs, the page says so ("No docs
  shipped in this build.") instead of showing dead links.

The page is read-only — there is no editing or uploading here. Content comes
from the repo's `docs/` folder plus the root guides (README, DESIGN, FEATURES),
which `docker/api.Dockerfile` copies into `/app/docs` in the API image; when
running from source, the server walks up from the binary to find the repo's
`docs/` folder instead.

## How documents are resolved

The catalogue is hard-coded in `DocsEndpoints.cs`: each stable id (for example
`plugins`, `deployment-nginx`, `readme`) maps to a specific filename, title and
category. The id from the URL is looked up in that table and is never turned
into a filesystem path, so there is no path-traversal surface. An unknown id
returns 404 (`unknown doc`); a known id whose file is missing from the build
returns 404 (`doc not shipped in this build`).

Note: this page is for project documentation. The interactive **API** reference
(Swagger UI) is a separate thing, served at `/api/docs`.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| GET | `/api/manual` | List the docs present in this build: `{ docs: [{ id, title, category }] }`. |
| GET | `/api/manual/content?doc=<id>` | Raw Markdown for one doc: `{ id, title, markdown }`. 404 for an unknown id or a doc not shipped in this build. |

Both endpoints require the `administrator` role — a session bearer token or an
admin API key. An unauthenticated request is turned away by the auth gate with
401; an authenticated non-admin gets 403.

## Related

- [Development](./development.md) — build/runtime info for the running server.
- [Plugins](./plugins.md) — manage the plugin lifecycle described in the shipped plugin guides.
- [Dashboard](./dashboard.md) — the console landing page.
- [PLUGINS.md](../PLUGINS.md) — one of the documents served by this page.
