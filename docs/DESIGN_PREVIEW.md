# Design Studio D5 — hybrid live preview and design knowledge

Status: implemented 2026-12-10. This is the D5 delivery note for
[`DESIGN_STUDIO.md`](DESIGN_STUDIO.md) (the approved Design Studio contract lives on the
`docs/design-studio` branch until it is merged).

D5 adds two things to the static design review:

1. an **on-demand live preview** of the final variant in an isolated instance, and
2. a **durable design-preference signal** written as a project knowledge proposal after approval.

The static HTML snapshot stays the default and the fallback. A live preview is optional: without
a fully configured host, the studio behaves exactly as it did after D4.

## Live preview lifecycle

| Step | Behaviour |
|---|---|
| Start | `POST /api/designs/{studyId}/live-preview` with `{ "variantId": "…" }`. Requires `ManageProject`; a member gets `403`, a non-member `404`. |
| Row | One `DesignPreviewSessions` row per start: `Starting`, then `Ready` or `Failed`. Only one active (`Starting`/`Ready`/`StopFailed`) session per study, enforced by a filtered unique index. |
| URL | `<base>/api/designs/{studyId}/live-preview/{sessionId}?token=…`, HMAC-SHA256 signed over the session id and expiry. The database stores only the SHA-256 hash of the token; the signed URL is rebuilt from the session id, expiry and signing key when the studio renders it, so a database copy cannot replay a preview. |
| Open | The signed URL requires project `Read` membership **and** a valid, unexpired token. The platform proxies to a loopback-only instance; the container address never reaches the browser. |
| Expiry | The TTL is `DesignStudio:PreviewRetentionHours`, clamped to 1–24 hours. An expired session returns `410 preview_expired`; the studio falls back to the static snapshot. |
| Stop | `DELETE /api/designs/{studyId}/live-preview` stops the instance and keeps the row as audit history. It is idempotent. A stop the host does not confirm returns `409 preview_stop_failed` and leaves a `StopFailed` row. |
| Cleanup | `DesignPreviewReaper` runs `ExpireAsync` every minute and stops every session past its TTL. It also retries `StopFailed` rows and reaps a `Starting` row that never reached `Ready` within ten minutes. A start also stops a stale active row before creating a new one. The deterministic container name is recorded before the launch, so a crashed or cancelled start can still be stopped by the reaper. The launch uses a server-owned timeout (`PreviewLaunchTimeoutSeconds`), never the HTTP request token, so a browser abort cannot cancel the start after the container exists. |

The proxy accepts the token on the root document only. The root response sets an HttpOnly,
`SameSite=Strict` cookie scoped to that session path so relative assets load; every asset call
still re-checks project membership, `Ready` state and the TTL.

## Preview origin security

The live preview is agent-authored code, so it must not run with the platform session:

- every proxied response carries `Content-Security-Policy: … sandbox allow-scripts` **without**
  `allow-same-origin`, so the preview document has an opaque origin and cannot read platform
  cookies, `localStorage` or a session;
- `connect-src 'none'` blocks fetch/XHR/WebSocket calls and `form-action 'none'` blocks form posts,
  so the document cannot call production APIs even if a script runs;
- `default-src 'none'` with explicit `script-src`/`style-src`/`img-src`/`font-src` origins keeps the
  surface to the preview assets; `base-uri 'none'` and `frame-ancestors 'self'` close the rest;
- `Cache-Control: private, no-store`, `X-Content-Type-Options: nosniff`, `X-Frame-Options:
  SAMEORIGIN` and `Referrer-Policy: no-referrer` are always set.

The proxy only accepts a loopback `http` instance address; a stored foreign URL is refused with
`502`.

## Static preview availability and recovery

The static preview is a filesystem fact, not just row state. `DesignService.GetStudioAsync`
checks `index.html` through `IDesignArtifactStore` for every rendered/selected variant; the read
model exposes `DesignVariantView.PreviewAvailable` and `IsPreviewable` is true only when the file
actually exists. A study whose artifact folder was lost therefore renders the "preview missing"
card instead of an iframe that would answer with `variant_not_rendered` JSON.

`POST /api/designs/{studyId}/variants/{variantId}/rebuild` requires `ManageProject` (a member gets
`403`, a non-member `404`). It re-renders the retained design worktree, or checks out the retained
design branch/commit into a temporary detached worktree when the original worktree was pruned,
through the existing `DesignRenderEngine`, writes `index.html`, `app.css`, `component/` and
`manifest.json` through `IDesignArtifactStore`, and persists the new `RenderPath`, `CssPath` and
`ContentHash`. The studio read model then probes the new file again, and any active live preview
session for the study is stopped because its bind mount points at the replaced variant folder.
A variant whose source is genuinely gone returns a typed error (`design_branch_missing` or
`variant_rebuild_failed`, `409`) instead of a fake preview. The static preview response keeps the
strict CSP and headers documented above.

## Renderer output integrity and diagnostics

Every rendered variant passes `DesignRenderOutputGuard` before it can be stored or shown. The
artifact store and recovery rebuild both reject empty HTML/CSS and reconstructed/placeholder notes
(such as “renderer unavailable” or “placeholder preview”); the Blazor adapter and recovery also
require the built-in `data-design-variant` marker. A rejected output fails the design run or
rebuild with an actionable error and never appears as a valid studio preview. A legacy placeholder
already stored on disk is hidden by the studio read model and refused by the preview endpoint with
`404 preview_placeholder`, so the manager sees the missing/rebuild state instead of the fake
preview.

Renderer configuration failures fail closed with the exact settings in the message
(`DesignStudio:RendererDllPath`, `RendererProjectPath`, `TailwindRoot`, `TailwindCliPath`,
`Isolation`, `AllowUnsandboxedRenderer`). Sandboxed renders need a pre-built renderer DLL and a
mounted Tailwind CLI; a local development/Windows host can opt into process isolation
(`DesignStudio:Isolation=process`, `AllowUnsandboxedRenderer=true` in the Development settings),
which runs with an isolated temp/home/profile directory while preserving the host NuGet package
cache (`DesignStudio:NuGetCachePath` or the profile `.nuget/packages` cache via `NUGET_PACKAGES`).
Process isolation resolves Tailwind from `TailwindCliPath`, `TailwindRoot`, the worktree's
`web/node_modules`, or an auto-detected host/ancestor AgentAtrium checkout, so a fresh design
worktree with tracked `web/src/app.css` and no `web/node_modules` still rebuilds the stylesheet
instead of failing or copying the stale committed CSS. The startup log records the resolved
artifact root and renderer configuration so a missing deployment setting is visible without
guessing. The worker picks process isolation automatically when no sandbox renderer DLL is
available (including every Windows worker), but every process-isolation path still requires the
explicit `AllowUnsandboxedRenderer`/`DesignAllowUnsandboxedRenderer` opt-in; a false opt-in fails
with an actionable configuration error and never silently runs unsandboxed. An explicitly pinned
sandbox configuration is still honored.

## Isolation

`DockerDesignPreviewHost` starts a preview-only container. Its plan is deliberately inspectable
(`DockerDesignPreviewHost.BuildPlan`) and asserts:

- `--network <DesignStudio:PreviewNetwork>` created with `--internal` (no outbound/egress traffic);
- `--publish 127.0.0.1:<random>:8080` (loopback ingress only);
- `--read-only` root, a bounded `/tmp` tmpfs, `--cap-drop ALL`,
  `--security-opt no-new-privileges`, non-root `--user 65534:65534`;
- bounded memory, CPU and pid limits;
- a **preview-only** database name (`atrium_dp_<sessionId>`) and connection template;
- a read-only bind mount of that variant's artifact folder at `/preview`
  (`ATRIUM_PREVIEW_ARTIFACT`) so the instance serves the frozen static output;
- no production connection string, API key, token or workspace mount.

`DesignStudio:PreviewDatabaseConnection` must contain a `{database}` placeholder. The host refuses
to start when that template is empty or exactly the application connection string
(`ConnectionStrings:Atrium`); the deployment then keeps the static snapshot.

The preview image (`DesignStudio:PreviewImage`) is built from the design branch and must serve the
variant with the preview database. The repository ships no production preview image; an operator
builds and pins it.

## Configuration

```jsonc
{
  "DesignStudio": {
    "LivePreviewEnabled": true,
    "PreviewRetentionHours": 4,
    "PreviewImage": "agentatrium-design-preview:dev",
    "PreviewNetwork": "atrium-design-preview",
    "PreviewBindAddress": "127.0.0.1",
    "PreviewDatabaseConnection": "Host=preview-db;Database={database};Username=preview;Password=…",
    "PreviewSigningKey": "at-least-32-random-characters",
    "PreviewPublicBaseUrl": "https://atrium.example",
    "PreviewLaunchTimeoutSeconds": 120
  }
}
```

`PreviewSigningKey` and the preview database password are secrets: set them through the deployment
secret store, never in the repository or an `.env` file that is committed. `PreviewPublicBaseUrl` is
optional; without it the signed URL is relative to the current origin.

## Studio UI

The preview-first studio layout contract — variant tabs, maximal preview stage, viewport presets,
free-range resizer, fullscreen, open-in-new-window, the collapsible inspector for Brief / Comments /
Decision / Live preview, and missing-preview/rebuild states — is specified in
[`DESIGN_STUDIO_LAYOUT.md`](DESIGN_STUDIO_LAYOUT.md). The live preview below is one panel in that
inspector.

The `Live preview` section is rendered **only when the feature and host are configured**. A project
administrator sees:

- the start action on the selected/final variant (disabled until a variant is selected),
- the current status (`Starting`, `Ready`, `Failed`, `StopFailed`, `Stopped`), the signed expiry time,
- an `Open live preview` link and a `Stop live preview` action.

A project member sees the section and the member notice but no start/stop controls. When the
session is expired, failed or stopped, the section says so and keeps the static snapshot as the
fallback.

## Knowledge proposal after approval

The approval transaction (`DesignDecisionService`) still writes the decision, moves the design task
to `Done` and creates exactly one implementation task. After the commit it proposes one project
knowledge document:

- key `design-direction-<studyId>`, title `Design direction: <study title>`;
- the approved variant name, rationale and content hash;
- the brief;
- every rejected variant with its rationale;
- revision notes and comments that shaped the decision.

It is created with `ProposeAsync`, so its status is `Proposed`. It is never injected into a prompt
until a human activates it through the existing knowledge policy; an agent cannot activate it. A
duplicate approval writes no second document. A capture failure is logged and never rolls back the
approval.

## Metrics and events

`DesignMetricsService` derives, per project, from persisted rows only:

- studies and approved studies;
- average cycle time (`ApprovedAt − CreatedAt` for approved studies);
- average rounds for approved studies;
- design cost (`Run.CostUsd + Run.ReviewCostUsd` for `TaskKind.DesignStudy` runs);
- active live previews.

The Design list shows them in a `design-metrics` strip. Events:

- `design.preview_started` and `design.preview_stopped` (with a `reason`, for example
  `preview_expired`);
- `design.knowledge_proposed` with the proposed document id and status.

## Thumbnails

Thumbnails/screenshots for variant cards remain optional and are not part of D5. Static HTML is the
source of truth and the existing iframe preview is the card. A live container is too slow to turn
into a thumbnail on every render; a future capture step can store screenshots in the artifact
store without changing the approval contract.

## Tests

| ID | Coverage |
|---|---|
| `DS-18` | `DesignLivePreviewTests.DS18_LivePreviewRequiresManagerIsIsolatedExpiresAndStopsCleanly` (valid URL, only the hash is stored, no `Url` column) |
| `DS-18` | `DesignLivePreviewTests.DS18_AStopFailureKeepsTheRowActiveUntilTheReaperConfirmsTheInstanceIsGone` |
| `DS-18` | `DesignLivePreviewTests.DS18_ACancelledStartIsReapedByTheContainerIdRecordedBeforeTheLaunch` |
| `DS-18` | `DesignLivePreviewTests.DS18_AnUnconfiguredHostKeepsTheStaticSnapshotAndRefusesToStart` |
| `DS-18` | `DesignLivePreviewTests.DS18_ApprovalProposesKnowledgeThatOnlyAHumanCanActivate` |
| `DS-18` | `DesignLivePreviewTests.DS18_DesignMetricsReportCycleTimeRoundsAndCost` |
| `DS-18` | `DesignLivePreviewApiTests.DS18_LivePreviewApiRequiresMembershipAndEnforcesTokenExpiryAndStop` (valid open, scoped asset cookie, opaque-origin CSP, 410 after expiry, stop) |
| `DS-18` | `DesignLivePreviewApiTests.DS18_StartIsRefusedWhenTheHostIsNotConfigured` |
| `DS-18` | `DesignPreviewHostTests.DS18_PlanHasNoProductionSecretsNoOutboundNetworkAndALoopbackPort` |
| `DS-18` | `DesignPreviewHostTests.DS18_PreviewDatabaseMustBeSeparateFromProduction` |
| `DS-18` | `DesignPreviewHostTests.DS18_HostCreatesTheInternalNetworkStartsAndStopsTheInstance` |
| `DS-18` | `DesignPreviewHostTests.DS18_AStopFailureIsReportedSoTheReaperCanRetry` |
| `DS-18` | `DesignPreviewSchemaTests.FreshDatabase_AppliesPreviewMigrationWithoutPendingMigrations` (no `Url` column, `StopFailed` fence) |
| `DS-18` | `DesignPreviewSchemaTests.PreviewMigration_RollsBackToTheD4SchemaAndReapplies` |
| `DS-18` | `DesignStudioUiTests.DS18_LivePreviewIsHiddenWhenDisabledAndShownOnlyInItsInspectorPanel` |
| `DS-18` | `DesignStudioUiTests.DS18_MemberSeesTheLivePreviewButCannotStartOrStopIt` |
| `DS-18` | `DesignStudioUiTests.DS18_KnowledgeNoticeIsShownOnlyWhenTheProposalExistsAndReflectsItsStatus` |
| `DS-22` | `DesignPreviewRecoveryTests.DS22_DeletedIndexHtmlIsHiddenFromStudioAndManagerRebuildRestoresPreview` (deleted index.html is non-previewable, manager rebuild restores HTML with strict CSP, member gets 403) |
| `DS-22` | `DesignPreviewRecoveryTests.DS22_RebuildChecksOutTheRetainedDesignCommitWhenTheWorktreeWasPruned` |
| `DS-22` | `DesignPreviewRecoveryTests.DS22_RebuildReturnsATypedErrorWhenTheRetainedSourceIsGone` |
| `DS-22` | `DesignStudioUiTests.DS22_MissingPreviewArtifactShowsFallbackBusyRebuildAndMemberNotice` / `DS22_NotRenderedVariantShowsUnavailableFallbackWithoutIframeOrRebuild` (fallback frame shell clamps to `max-width:100%` of the stage content box) |
| `DS-23` | `DesignStudioUiTests.DS23_TabletAndPhoneLayoutKeepDefiniteStageAndFrameHeight` (md+ fixed viewport root, phone `flex-none` clamp stage, frame shell `height:100%;min-height:100%`, available previews keep their exact preset width without the fallback clamp, and the ids the JS resizer/focus use) |
| `DS-23` | `web/test/design-studio.test.mjs` (live drag readout text-node preservation and iframe pointer-events isolation) |

### Focused run evidence

Command (worktree root):

```bash
dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj \
  --filter "FullyQualifiedName~DesignLivePreviewTests|FullyQualifiedName~DesignLivePreviewApiTests|FullyQualifiedName~DesignPreviewHostTests|FullyQualifiedName~DesignPreviewSchemaTests|FullyQualifiedName~DesignStudioUiTests"
```

Result: **25 tests passed, 0 failed** across the five affected classes (the same evidence is
recorded in `docs/TESTING.md`). `dotnet build AgentAtrium.slnx` also exits 0.

### Preview-first layout and recovery browser verification (2026-12-15)

Independent browser verification of the preview-recovery path and the tabbed preview-first Design
Studio was run against the local ASP.NET Core host, PostgreSQL 17 (`atrium_browser_verify`) and
headless Chromium via `playwright-core` 1.56.1. Each viewport had its own seeded `Review` study
with three variants (`Compact rail`, `Editorial grid`, `Soft cards`) and a retained git source
commit:

- desktop `55555551-5555-4555-8555-555555555551` at 1440×900;
- tablet `55555552-5555-4555-8555-555555555552` at 900×1000;
- phone `55555553-5555-4555-8555-555555555553` at 390×844.

Browser result: **1101 checks passed, 0 failed**, no console or page errors, split desktop 376 /
tablet 376 / phone 349. Exact commands, test ids and the full check matrix are in
[`TESTING.md`](TESTING.md) §13. The browser assertions compare `design-variant-preview` shell and
`design-preview-frame` iframe geometry with the `design-preview-stage` content box at every width,
preset, custom drag and missing-artifact fallback; for the fallback they also assert that the shell,
title, body and Rebuild button stay horizontally and vertically contained and horizontally centered
inside the stage content box with no horizontal stage overflow at the Phone 390, Tablet 820 and
Desktop 1280 presets on desktop, tablet and phone viewports.

| Viewport | Stage | Stage content | Frame shell | Preview iframe |
|---|---|---|---|---|
| Desktop 1440×900 | 570.5 high | 554.5 high | 1280×554.5 | 1278×552.5 |
| Tablet 900×1000 | 684.5 high | 668.5 high | 1280×668.5 | 1278×666.5 |
| Phone 390×844 | 573.9 high | 557.9 high | 390×557.9 | 388×555.9 |

The pass fixed five issues with regression coverage: the tablet/phone height chain (phone stage
was `flex-1` without `flex-none` and collapsed the iframe to 150 px; frame shell now carries
`height:100%;min-height:100%` and `StageClass` has `flex-none` below `md` plus
`md:h-auto md:min-h-[320px] md:flex-1 lg:min-h-0`), missing ids for the JS readout/preset/focus
targets, live drag text-node replacement and iframe hit-testing, browser assertions that
previously measured only the stage container, and the missing-artifact/not-rendered fallback shell
staying at the selected preset width on a narrower phone stage (fix: inline `max-width:100%` only
when the active variant is unavailable; available previews keep their requested width and
horizontal stage scrolling). Evidence screenshots (19 images) are committed under
`docs/evidence/design-studio-*.png` and `docs/evidence/design-studio-verification.json`; the ignored
review copy with captions is `.agentatrium/evidence/manifest.json`. Targeted tests:
`DesignStudioUiTests` + design preview/recovery/localization suites **84 passed, 0 failed**;
`web/test/design-studio.test.mjs` **6 passed, 0 failed**. Full suite on the merged head:
`dotnet build AgentAtrium.slnx` exit 0, `dotnet test AgentAtrium.slnx --no-build` **3336 passed, 0
failed, 0 skipped**.
