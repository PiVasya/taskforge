# Frontend dependency follow-up

Validated on 2026-12-08 against the committed `apps/web/package-lock.json`.
Install with `npm ci`; the lockfile is part of this change.

## Updated dependencies

- Tiptap packages are aligned at 3.30.5, including the optional menu peers of
  `@tiptap/react`. `@tiptap/core` is now an explicit dependency because application
  code imports it directly. Keeping the editor packages together avoids mixing
  incompatible peer versions.
- React Router is updated from 6.x to 7.x (locked at 7.18.7). The existing browser
  integration is covered by the complete UI suite and production build. Jest 27
  needs an explicit mapping for the public `react-router/dom` export and Node's
  TextEncoder/TextDecoder in its older jsdom environment. These are test-runtime
  compatibility settings; the browser bundle uses the package exports normally.
- KaTeX is locked at 0.18.10 and the top-level PostCSS at 8.5.34. Compatible
  transitive fixes are included in the lockfile.
- The `websocket-driver` override selects the patched 0.8.x implementation. The
  real Faye WebSocket handshake/echo test checks compatibility with its existing
  development-server consumer.

No `npm audit fix --force` or replacement of the CRA build system was used.

## Remaining audit findings

The audit changed from 99 entries (4 critical, 41 high, 47 moderate, 7 low) to
59 (0 critical, 15 high, 40 moderate, 4 low). These counts describe the audit at
the validation date, not a permanent guarantee or a count of unique advisories.

The remaining paths are in the legacy CRA build/development toolchain, including
webpack-dev-server, webpack-dev-middleware, the SVG transform chain, nested
PostCSS, glob/minimatch, serialization and development WebSocket dependencies.
`react-scripts` remains at 5.0.1. The audit is **not clean**. Resolving the rest
requires a separate build-toolchain update with equivalent frontend validation;
forcing incompatible transitive major versions is not a verified fix.

Production serves the compiled static frontend with Caddy, but this does not
remove risks while installing, building or running development tooling. Audit
severity alone is not proof of exploitability in the deployed application.

## Validation

`scripts/tests/frontend.sh` runs dependency installation, behavior checks, the
three dependency tests, the complete UI suite and the production build. The
dependency tests execute the installed Tiptap attribute merger, KaTeX renderer
and WebSocket implementation; they are not source-text checks. The matching CI
job runs these checks as well.

For a fresh dependency review, also run `npm audit --json` from `apps/web` and
record the actual result separately. Do not mark the remaining findings fixed
solely because build and UI tests pass.
