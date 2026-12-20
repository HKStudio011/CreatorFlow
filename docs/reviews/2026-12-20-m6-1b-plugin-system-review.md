# M6.1B Local Full-Trust Plugin System — final review draft

- Updated: 2026-12-21
- Branch: `014-m6-1b-plugin-system`
- Verification HEAD: `60f960173d4deb103fe483013e5ebbaff29c7805`
- Original review base: `64c8c2c577a3fab0188cdafeb9c9a9b1c0a2ab4d`
- Status: **Acceptance and required test/build verification PASS; independent reviews still PENDING; not convergence-approved.**
- Independent Spec review: **PENDING**.
- Independent Security review: **PENDING**.

## Scope and sources

Review against `specs/014-m6-1b-plugin-system/spec.md` and `plan.md`. Verification preserved the untracked acceptance-test work and the controller's unstaged task edits. No worktree, subagent, production edit, spec/plan/tasks/checklist edit, merge or push was used to obtain these results.

Evidence: `specs/014-m6-1b-plugin-system/evidence/sample-plugin-results.json`; exact commands, failures and cleanup are appended to `task-9-verification-report.md` in the SDD plan directory.

## Verified results on 60f9601

- Full real lifecycle passed: install/load, `.cfnote` preview, real agent `AIFunction` invocation, authenticated loopback MCP list/call, live 1.0.0 → 1.0.1 update, confirmed unload/reload and held-lease `UnloadPending` followed by confirmed `Unloaded`.
- Same MCP client/listener remained listening without rebind: the live updated descriptor appeared, list omitted both plugin tools after unload, stale invocation returned `plugin_unavailable` and created no asset.
- Built-in node controls rendered both real sample nodes; edits persisted through the real Canvas save path. Unavailable fallback showed the plugin type, removed editing controls and preserved positions, unknown properties, raw node data and edges on save/reload. Reload restored the built-in renderer.
- Plugin + FileHandler focused run: **186/186 passed, 0 failed, 0 skipped, exit 0**.
- Full DEFAULT, no thread-limit flags: first **1058/1059** (known executable lock); after its isolated pass **1058/1059** (known bUnit wait flake); after that isolated pass **1059/1059 passed, 0 failed, 0 skipped, exit 0**. No assertions or timeouts were weakened.
- npm succeeded. Windows and Linux app builds then ran sequentially after npm, each **0 warnings, 0 errors**.
- Production ten-second unload observation timeout was unchanged. No diagnostic probes or phase-skipping switches remain in the completed acceptance test.

## Resolved blocker — STJ rooting the collectible ALC

The 2026-12-20 verification repeatedly observed a collectible ALC still alive after a real tool invocation and lease release. Direct gateway, AIFunction and separate console probes reproduced this without MCP. Parameterless STJ serialization of plugin anonymous types rooted those types and their collectible context; this was not a known flake or an acceptable non-cooperative pending case.

The scoped fix in `60f960173d4deb103fe483013e5ebbaff29c7805` changes sample tools to return `JsonObject` and adds a real gateway invoke → `Unloaded` → update regression. The scoped reviewer verdict was **CONFIRMED / ADDRESSED / ready to rerun T009**. This verification did not modify production or redo that investigation. The completed acceptance and fresh suites confirm the integration behavior on the fixed HEAD.

## Third-party guidance — convergence documentation only

Avoid parameterless `JsonSerializer` serialization of anonymous types that can capture plugin-owned references at a plugin result boundary. Prefer SDK `JsonObject` or explicitly host-owned data. Verify actual collectible ALC unload with the production observation timeout, rather than adding host GC workarounds or extending timeouts to conceal captured references.

This is guidance for future plugin authors and convergence documentation, not a new host restriction or production change.

## Remaining before approval

1. Complete independent Spec and Security reviews covering pre-consent execution, ALC/SDK identity, path/reparse guards, stale leases, MCP authorization/redaction and unload honesty. Any Critical/Important finding requires a regression and scoped re-review.
2. Controller convergence after those reviews. T009 task/checklist status and the final documentation commit remain with the controller.

## Limitations

No desktop/WSLg visual acceptance or production process-exit E2E was performed. The head builds verify compilation, not runtime behavior. The held-lease pending scenario uses the cooperative sample tool's lease; that is distinct from the now-resolved STJ rooting failure. Full-trust plugins still execute with application permissions and are not sandboxed.
