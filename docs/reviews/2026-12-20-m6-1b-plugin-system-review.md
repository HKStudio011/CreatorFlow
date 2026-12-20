# M6.1B Local Full-Trust Plugin System — final review draft

- Date: 2026-12-20
- Branch: `014-m6-1b-plugin-system`
- Base: `64c8c2c577a3fab0188cdafeb9c9a9b1c0a2ab4d`
- Status: **BLOCKED — not approved for convergence**.
- Independent Spec review: **PENDING**.
- Independent Security review: **PENDING**.

## Scope and sources

Review the plugin-system changes against `specs/014-m6-1b-plugin-system/spec.md` and `plan.md`. Task 9 verification started from the committed base above. The verification agent inspected the existing tree before continuing and preserved the untracked acceptance-test work and the controller's unstaged task edits. No worktree or subagent was used.

Evidence: `specs/014-m6-1b-plugin-system/evidence/sample-plugin-results.json` and `task-9-verification-report.md` in the SDD plan directory. These are a draft/failure record, not a completed convergence decision.

## Verified results

- Real sample install/load, `.cfnote` preview, real `AIFunction` invocation and authenticated loopback MCP list/call were observed before the lifecycle failure.
- Live update from 1.0.0 to 1.0.1 reproducibly returned `plugin_unavailable`; the old runtime remained `UnloadPending` after more than its ten-second observation window.
- Plugin + FileHandler focused run: 185 total, 184 passed, 1 failed, 0 skipped.
- Full DEFAULT first run: 1058 total (including three temporary diagnostic probes), 1056 passed, 2 failed, 0 skipped. Failures were the real acceptance blocker and a known test-host executable lock. The executable-lock test passed isolated.
- A later full run also hit the known bUnit render-wait flake; that test passed isolated and a further full rerun is recorded in the verification report.
- npm build succeeded. Windows and Linux app builds ran sequentially after npm, each with 0 warnings and 0 errors.
- The temporary production-observation timeout and test assertions were not changed to obtain a pass. No production files were modified.

## Blocking finding

**Acceptance / unload honesty — unresolved.** A real sample tool invocation leaves the collectible ALC alive after the operation lease is released. A direct gateway probe, an AIFunction probe and a separate console probe using real SDK/tool/workspace/canvas implementations reproduced the failure without MCP. The root cause has not been established; do not classify this as a known flake or extend timeouts to conceal it.

The acceptance entry point stops at update, so its later assertions have not run. The inherited test also still needs explicit coverage for node save/reload and renderer fallback while unavailable, and live MCP list/stale-call after unload without listener rebind. These gaps must not be represented as verified by the current test's hardcoded final JSON.

## Required before approval

1. Diagnose and resolve the real post-invocation unload blocker in a separately scoped production change, with focused regression evidence. Do not edit production merely to force this task green.
2. Complete and rerun the acceptance flow, including honest pending behavior and sanitized node/MCP evidence.
3. Complete independent Spec and Security reviews, covering pre-consent execution, ALC/SDK identity, path/reparse handling, stale leases, MCP authorization/redaction and unload honesty. Any Critical/Important finding needs a regression and scoped re-review.
4. Reconcile final suite counts after removing temporary diagnostics, rerun DEFAULT if production or acceptance code changes, and update this draft only after the actual reviews.

## Limitations

No desktop/WSLg visual E2E or process-exit E2E was performed. The head builds verify compilation, not runtime behavior. Full-trust remains an explicit user-trust decision, not sandbox isolation.

No merge/push or task/checklist convergence was performed.
