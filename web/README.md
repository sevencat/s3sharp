# S3Sharp console (Vue 3 + Quasar)

The console is a single-page app rendered from one self-contained HTML file.
`npm run build` produces `dist/index.html` with every script and stylesheet
inlined, then gzips it to `../src/S3Sharp.Hosting/Admin/admin.html.gz`, where
`S3Sharp.Hosting` embeds it as `S3Sharp.Hosting.Admin.admin.html.gz` and serves
it under `S3SharpOptions.AdminUiPath` (default `/s3/admin`).

The .NET build does not require Node: the embedded resource is included only
when `Admin/admin.html.gz` exists.

## Commands

```bash
npm install
npm run dev        # Vite dev server on :5174, proxies /api and /s3 to :5000
npm run build      # typecheck, single-file build, gzip with the 250 KiB gate
npm run typecheck
```

Point the dev proxy at a different host with `S3SHARP_DEV_PROXY`:

```bash
S3SHARP_DEV_PROXY=http://localhost:5178 npm run dev
```

## Verification

`npm run build` is the size gate: `scripts/gzip.mjs` fails the build when
`admin.html.gz` reaches 250 KiB. The current bundle is about 177 KiB gzipped
from a 665 KiB single-file document.

The bundle is a build artifact under `src/S3Sharp.Hosting/Admin/` and is
git-ignored. A fresh checkout therefore has no console until `web/` is built;
`dotnet build` and `dotnet test` stay green without Node, and `/s3/admin`
answers 404 until the bundle is produced. CI runs both shapes: a .NET job with
no Node and a web job that enforces the size budget.

`M6AcceptanceTests` covers the hosting contract over a real Kestrel port:

```bash
dotnet test tests/S3Sharp.Tests --filter FullyQualifiedName~M6AcceptanceTests
```

It asserts the gzip response with a stable ETag, a bodyless 304 on
`If-None-Match`, the identity fallback for clients without gzip, the 308 from
the bare mount point, the SPA fallback for client routes such as
`/s3/admin/buckets/demo/objects?prefix=docs%2F`, the 405 on writes, and that
`/s3/foo` still reaches the S3 data plane. With no bundle embedded it asserts
the mount point answers 404 instead.

## API base

Requests go to `/api/console` by default. To embed the console somewhere else,
serve the document with a `<meta name="s3sharp-api-base" content="/custom/console">`
tag; the client reads it at startup.

## Layout

| Path | Purpose |
| --- | --- |
| `src/router.ts` | History routing under the admin mount point (no vue-router) |
| `src/lib/api.ts` | Typed console API client, CSRF mirroring, error normalisation |
| `src/stores/session.ts` | Session bootstrap, sign-in/out, role helpers |
| `src/stores/ui.ts` | Theme, locale and sidebar preferences |
| `src/components/AppShell.vue` | Sidebar, top bar, role-gated navigation |
| `src/views/` | One view per console route |
