# Design Studio layout — preview-first interaction spec

Status: **design contract for implementation**. Date: 2026-12-14. This document changes no code;
the implementation task edits `src/AgentAtrium.Web/Components/Pages/DesignStudioPage.razor` (plus a
small JS module, CSS and tests) against this contract.

Cross-references: [`DESIGN_PREVIEW.md`](DESIGN_PREVIEW.md) (D5 live preview, static preview
endpoint and security), `docs/DESIGN_STUDIO.md` on `docs/design-studio` (product contract),
[`UI_POLISH.md`](UI_POLISH.md) (palette and card language), [`LOCALIZATION.md`](LOCALIZATION.md)
(EN/CS catalog), [`TESTING.md`](TESTING.md) (test inventory), and the design recovery task that
owns the manager-only preview rebuild backend.

## 0. Decisions at a glance

| Question | Decision |
| --- | --- |
| Variants | A horizontal tab strip (`role="tablist"`), one variant panel in the DOM at a time. Each tab shows 1-based ordinal, variant name and status chip. |
| Brief, Comments, Decision, Live preview | Secondary panels inside a **collapsible inspector drawer** opened from the studio header. The drawer overlays the preview (right side ≥1024 px, bottom sheet below 1024 px); it never changes the preview's layout width. Inside it they are `role="tab"` panels. |
| Preview sizing | The preview stage takes the full width and all remaining viewport height below a compact studio header and a 44 px toolbar. No page max-width container. |
| Preview width | Concrete integer CSS pixels in `320–1920`. Presets: **Phone 390**, **Tablet 820**, **Desktop 1280**. There is no hidden "fit" width: the iframe width always equals the readout. |
| Resizer | Vertical drag handle on the right edge of the preview frame; pointer capture in JS, live DOM update during drag, clamped commit to Blazor; keyboard handled in Blazor. `role="slider"`. |
| Fullscreen | A toggle button; tries the browser Fullscreen API on the preview stage, falls back to a fixed in-page dialog when unsupported or rejected. Keeps the selected preview width. |
| Open in new window | An `<a target="_blank" rel="noopener noreferrer">` to the **same** static preview endpoint `/api/designs/{studyId}/variants/{variantId}/preview`. |
| Missing preview | Server-reported availability: `NotRendered` or `Missing` (artifact gone). Shows a fallback panel; the static iframe/fullscreen/open-window controls are not rendered. Manager-only **Rebuild preview** action for `Missing`; members see a notice. |
| Tab/viewport state | Transient Blazor component memory only (no DB, URL, cookie or browser storage). Persisted study data (comments, decisions, brief, preview sessions) is server state. |
| Narrow screens | Below 768 px the page scrolls vertically, the stage has a fixed `clamp(420px, 68dvh, 640px)` viewport, the toolbar wraps, the inspector is a bottom sheet, and the initial width switches to Phone 390 px after JS mount. |
| Localization | New copy keys are added to `DesignText` (`AtriumText.cs`) and overridden in `CzechDesignText` (`CzechText.cs`). See §11. |
| Schema/auth | No schema change. No new auth model: rebuild requires `ManageProject`, matching existing decision actions. No change to preview CSP or sandbox. |

## 1. Layout and visual direction

### 1.1 Regions

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│ AppHeader (64 px, existing)                                                  │
├──────────────────────────────────────────────────────────────────────────────┤
│ Studio header (compact card, wraps on narrow)                                │
│  ← All designs · Back to board        [Studio panels]                        │
│  DESIGN REVIEW  Study title                                                  │
│  [status] Round 1 of 3 · 3/3 variants · Updated …      (member notice)       │
│  (message / error / knowledge notice / round-limit only when present)        │
├──────────────────────────────────────────────────────────────────────────────┤
│ Variant tab strip [ 1 Compact rail · Rendered ] [ 2 Editorial grid … ] …     │
├──────────────────────────────────────────────────────────────────────────────┤
│ Toolbar: [Preview width] (Phone)(Tablet)(Desktop)  1280 px │ [Select] │ [⛶] [↗]│
├──────────────────────────────────────────────────────────────────────────────┤
│ Preview stage (flex-1, overflow-auto, centred frame when narrower than stage)│
│   ┌──────────────────────────────────────────────┐                           │
│   │ design-preview-frame-shell (width: N px)     │▮ resizer                   │
│   │  sandboxed preview iframe, height: 100%      │                           │
│   └──────────────────────────────────────────────┘                           │
└──────────────────────────────────────────────────────────────────────────────┘
```

The inspector drawer overlays the right side of the preview stage from below the studio header to
the bottom of the workspace. It is not a grid column; opening or closing it never changes the
stage or frame width.

If the study has zero current-round variants, the tab strip, toolbar and stage are replaced by the
existing empty state `design-variants-empty`; the header and inspector drawer stay available.

### 1.2 Maximal preview sizing rules

1. The page root replaces `min-h-screen` with a viewport-height flex column at `lg` and up:
   `h-dvh overflow-hidden` on the root (inside the existing `design-studio-page`), with
   `min-h-dvh` below `lg`. The workspace (`design-studio-workspace`) is `flex min-h-0 flex-1
   flex-col`; no `max-w-[1650px]` container wraps the workspace.
2. The studio header is a single compact card (`px-3 py-2.5 lg:px-4 lg:py-3`). Title is
   `text-[20px] lg:text-[24px]`; it must not repeat the old large hero padding. It stays visible at
   all widths and may wrap; it is never sticky over the stage.
3. The variant tab strip and toolbar are `shrink-0` rows of 44–48 px each. All other study panels
   move into the inspector drawer and occupy no layout space in the main column.
4. `design-preview-stage` is `relative min-h-0 flex-1 overflow-auto` with 8 px horizontal padding
   on narrow and 12 px (`lg:px-3`) on wide screens, and `scrollbar-thin`.
5. The frame shell (`design-variant-preview`) always has `height: 100%`, `min-height: 100%` and
   inline `width: {N}px`; the iframe is `h-full w-full border-0 bg-white`. The iframe is never CSS
   scaled/zoomed. When `N` is larger than the stage inner width the stage scrolls horizontally;
   when `N` is smaller the frame is horizontally centred with auto margins (auto margins collapse to
   zero in an overflow container, so the left edge stays reachable).
6. The iframe loads eagerly for the active variant (`loading` is omitted). Inactive variants have
   no iframe in the DOM.
7. At `lg+` the stage bottom meets the bottom of the viewport: no page scroll, only the frame's
   vertical scroll (inside the preview document) and the stage's horizontal scroll.
8. In fullscreen the frame area is `100dvh` minus the 44 px fullscreen bar; the width rule still
   applies (`N` px, centered or horizontally scrollable).

### 1.3 Visual direction

- Keep the existing Design Studio deep-navy chrome: page `#0b1120`, header/panel/drawer `#111827`,
  border `#334155`, body text `#cbd5e1`, muted `#94a3b8`, preview paper `#ffffff`.
- Stage is a canvas, not a card: only the frame shell has `rounded-xl border border-[#334155]
  shadow-[0_18px_60px_rgba(0,0,0,0.35)]`; no extra padding around it.
- Tabs use the existing violet review accent: rail `bg-[#0f172a] border border-[#334155] rounded-xl
  p-1`; a tab is `rounded-lg px-3 py-1.5`; active tab `border-[#c084fc]/60 bg-[#c084fc]/15
  text-white`; inactive `border-transparent text-[#94a3b8] hover:text-white`. The existing
  `VariantTone` chip colours are reused for the status chip inside the tab.
- Selected-for-approval marker: a small emerald `#34d399` dot/border on the tab (plus visually
  hidden text `SelectedForApproval`); approved variant keeps the emerald `design-approved-variant-badge`
  and emerald tab border.
- Toolbar buttons are 32 px high (`rounded-lg border border-[#334155] px-2.5 py-1.5 font-mono
  text-[10px] uppercase tracking-[0.08em]`); active preset uses the existing `ViewportButtonClass`
  active treatment. Width readout is `font-mono text-[11px] text-[#e2e8f0] tabular-nums`.
- Resizer handle: 12 px wide hit area (`touch-action: none; user-select: none; cursor: col-resize`)
  on the right edge of the frame shell, with a 2 px visible line `#475569` that becomes `#c084fc`
  on hover/focus/drag. Focus ring `outline outline-2 outline-offset-2 outline-[#c084fc]`.
- Inspector drawer: `rgba(17,24,39,0.98)` surface, `border-l border-[#334155]`, shadow 2xl, width
  380 px on `lg+`; scrim `bg-black/50` only when it is a bottom sheet or fullscreen overlay is
  active. Bottom sheet has `rounded-t-2xl`.
- Statuses remain colour + text, never colour alone. All existing status copy keys are reused.
- No new external font, icon library or dependency; use inline SVG or text glyphs already allowed
  by the CSP (the page itself is normal Blazor UI, not the sandboxed preview).

## 2. Variant tab model

### 2.1 Structure

- Container: `<div data-testid="design-variant-tabs" role="tablist" aria-label="@UiText.Design.VariantTabsAria">`.
- One tab per variant in `studio.CurrentRoundVariants` in `Index` ascending order:
  - `role="tab"`, `id="design-variant-tab-{variant.Index}"`,
    `aria-controls="design-variant-panel-{variant.Index}"`,
    `aria-selected="true|false"`, `tabindex="0"` when active, `tabindex="-1"` otherwise.
  - Data attributes: `data-testid="design-variant-tab-{variant.Index}"`, `data-variant-id="{variant.Id}"`,
    `data-variant-index="{variant.Index}"` (persisted 0-based), `data-variant-round="{variant.Round}"`,
    `data-variant-status="{variant.Status}"`,
    `data-selected-for-approval="{variant.Id == _selectedVariantId}"`,
    `data-approved="{studio.SelectedVariant?.Id == variant.Id}"`.
  - Content, in this order:
    1. `data-testid="design-variant-tab-index-{index}"`: visible ordinal
       `VariantIndexLabel(variant.Index + 1)` (1-based, never the raw 0-based value);
    2. `data-testid="design-variant-tab-name-{index}"`: `variant.Name`, truncated with `title`;
    3. `data-testid="design-variant-tab-status-{index}"`: status chip with
       `data-variant-status="@variant.Status"` and `VariantStatusLabel(variant.Status)`;
    4. when `variant.Id == _selectedVariantId`, a `<span class="sr-only">@UiText.Design.SelectedForApproval</span>`
       and an `aria-hidden="true"` emerald dot (no visible extra label).
  - Accessible name is the concatenated visible text (index, name, status) plus the hidden
    selected text when applicable. No `aria-label` overrides it.
- Exactly one active variant per study (`_activeVariantId`). Only the active variant's panel is
  rendered in the DOM:
  - `<section data-testid="design-variant-panel" role="tabpanel"
    id="design-variant-panel-{index}" aria-labelledby="design-variant-tab-{index}"
    data-variant-id data-variant-index data-variant-round data-variant-status
    data-viewport="{phone|tablet|desktop|custom}" data-preview-width="{N}"
    class="flex min-h-0 flex-1 flex-col">`. The panel wraps the rationale, the toolbar and the
    preview stage below the tab strip.
  - Inside, above the toolbar, show the active rationale:
    `<p data-testid="design-variant-rationale" class="... line-clamp-2" title="@variant.Rationale">@variant.Rationale</p>`
    (max two lines, full text in `title` and accessible text).
  - Comments are not inside the panel; they are in the Comments secondary panel (§5.2).

### 2.2 Switching behavior

- Clicking a tab sets `_activeVariantId` to that variant. It does **not** change
  `_selectedVariantId` (selection for approval), does **not** call the server, and does **not**
  reset preview width, inspector panel, comment drafts or fullscreen state.
- Keyboard (WAI-ARIA tabs pattern, automatic activation):
  - `ArrowRight` / `ArrowLeft` move focus to the next/previous tab with wrap-around and activate it.
  - `Home` / `End` focus and activate the first/last tab.
  - `Enter` / `Space` activate the focused tab (no-op when already active).
  - Keys handled on the tablist; handled keys call `preventDefault`. Focus follows the newly
    active tab (`focus()` via element reference after render).
- The active tab is scrolled into view horizontally in the narrow tab strip when activated by
  keyboard (Blazor may call `focus({ preventScroll: false })` or let the browser scroll the focused
  tab; no JS scroll animation required).
- Active variant resolution:
  1. If `_activeVariantId` is still one of `CurrentRoundVariants`, keep it (this covers tab
     switches and `LoadAsync` reloads after comments/decisions).
  2. Otherwise, if the study is `Approved` and `SelectedVariantId` is in the current round, use it.
  3. Otherwise use the first variant in `CurrentRoundVariants` ordered by `Index`.
  4. If the list is empty, `_activeVariantId = null`.
- Selecting a variant for approval is a separate control in the toolbar (§6.1). Changing tabs never
  selects the newly viewed variant for approval.

## 3. Preview width, presets and resizer

### 3.1 Width model

| Constant | Value |
| --- | --- |
| Minimum (`MinPreviewWidth`) | `320` px |
| Maximum (`MaxPreviewWidth`) | `1920` px |
| Phone preset | `390` px |
| Tablet preset | `820` px |
| Desktop preset | `1280` px |
| Default before JS mount | `1280` px (`desktop`) |
| Narrow-viewport initial width | `390` px (`phone`) after mount when viewport `< 768` px and the user has not changed width yet |

- `_previewWidthPx` is an `int`, always clamped with `Math.Clamp(value, 320, 1920)` in both JS and
  C#.
- Preset classification `ViewportForWidth(width)` returns `phone` for 390, `tablet` for 820,
  `desktop` for 1280, otherwise `custom`. `data-viewport` on the panel/stage/frame shell and
  `data-preset` on the resizer use this value. Preset buttons set `aria-pressed="true"` only when
  the width equals their exact value; a custom width has no pressed preset.
- Visible readout `design-preview-width` is always rendered when a variant panel exists:
  `@string.Format(CultureInfo.InvariantCulture, UiText.Design.PreviewWidthValue, _previewWidthPx)`
  → e.g. `1280 px` (no thousands separator). `data-width={_previewWidthPx}` mirrors the number.
- `data-preview-width={_previewWidthPx}` is also on `design-studio-page`, `design-variant-panel`,
  `design-variant-preview` and `design-preview-resizer`.
- Frame shell inline style is exactly `width:{_previewWidthPx}px;height:100%`. Never
  `max-width:100%` on the frame shell (that would make the readout lie).

### 3.2 Preset buttons

- Group: `<div data-testid="design-viewport-controls" role="group"
  aria-label="@UiText.Design.ViewportLabel">` containing a visible label
  (`ViewportLabel`), then three `<button type="button">`:
  - `data-testid="design-viewport-phone"` / `data-preset="phone"` / `ViewportPhone` / 390 px
  - `data-testid="design-viewport-tablet"` / `data-preset="tablet"` / `ViewportTablet` / 820 px
  - `data-testid="design-viewport-desktop"` / `data-preset="desktop"` / `ViewportDesktop` / 1280 px
- Each has `aria-pressed` reflecting exact width match and `title="390 px"` (formatted
  `PreviewWidthValue`). Clicking sets `_previewWidthPx` to the preset value, sets
  `_widthTouched = true`, and re-renders. Presets are not clipped or hidden on narrow screens; the
  group scrolls horizontally if needed.
- A drag or keyboard resize that lands exactly on 390/820/1280 marks that preset pressed.

### 3.3 Resizer element and pointer behavior

- Element: `<div data-testid="design-preview-resizer" role="slider" tabindex="0"
  id="design-preview-resizer" aria-orientation="horizontal"
  aria-label="@UiText.Design.ResizerAria"
  aria-valuemin="320" aria-valuemax="1920" aria-valuenow="{N}"
  aria-valuetext="@string.Format(CultureInfo.InvariantCulture, UiText.Design.PreviewWidthValue, N)"
  aria-controls="design-preview-frame" aria-describedby="design-resizer-hint"
  data-width="{N}" data-preset="{phone|tablet|desktop|custom}">`.
- A visually hidden `<span id="design-resizer-hint" data-testid="design-resizer-hint"
  class="sr-only">@UiText.Design.ResizerHint</span>` sits next to the stage.
- The handle is absolutely positioned at the right edge of `design-variant-preview`, 12 px wide
  (24 px hit width below `md` via pseudo-element is optional but the visible line stays 2 px),
  centred vertically handle is full frame height, `touch-action: none`.
- Pointer interaction is implemented in `wwwroot/js/design-studio.js` (see §13):
  1. On `pointerdown` with primary button (or touch/pen), if fullscreen/normal, capture pointer
     on the handle (`setPointerCapture`), record `startX = event.clientX` and
     `startWidth = current width`, call `preventDefault`, add `.is-dragging`.
  2. On `pointermove`, `candidate = Math.round(startWidth + (event.clientX - startX))`, clamp
     320–1920. Update DOM immediately without a Blazor round-trip: frame shell
     `style.width = candidate + 'px'`, readout text `candidate + ' px'`, handle/panel/stage
     `data-width`/`data-preview-width`, `data-preset`/`data-viewport` = classification, handle
     `aria-valuenow` and `aria-valuetext`, preset `aria-pressed` values.
  3. On `Escape` keydown during a drag, cancel: restore `startWidth` in the DOM and stop listening
     without calling .NET.
  4. On `pointerup` or `pointercancel` (and `lostpointercapture` while dragging), release capture,
     remove `.is-dragging`, and call
     `dotNetRef.invokeMethodAsync('OnPreviewResizerCommittedAsync', finalWidth)` once. If
     `lostpointercapture` fires after `pointerup`, do not call twice.
  5. If the handle is removed or the circuit is gone, ignore rejections from `invokeMethodAsync`.
- `[JSInvokable] public Task OnPreviewResizerCommittedAsync(int width)` sets
  `_previewWidthPx = Math.Clamp(width, 320, 1920)` and `_widthTouched = true`. Blazor re-renders the
  same DOM values (no visual jump). Server clamps again as defence.

### 3.4 Keyboard resizing

Handled in Blazor on the resizer with `@onkeydown="OnResizerKeyDown"` (not in JS; no duplicate
handling):

| Key | Result |
| --- | --- |
| `ArrowRight` | `+10` px |
| `ArrowLeft` | `-10` px |
| `Shift+ArrowRight` | `+1` px |
| `Shift+ArrowLeft` | `-1` px |
| `PageUp` | `+100` px |
| `PageDown` | `-100` px |
| `Home` | `320` px |
| `End` | `1920` px |
| anything else | no change, no `preventDefault` |

- Clamp after every step; no wrap-around. At a bound the value stays at the bound and the handler
  still calls `preventDefault` for handled keys (except when already at the bound? call
  `preventDefault` for all handled keys so PageUp/Home do not scroll the page).
- `Shift+Arrow` must match before plain `Arrow` and works for both directions.
- `_widthTouched = true`. Focus stays on `#design-preview-resizer`; `aria-valuenow`,
  `aria-valuetext`, readout, data attributes, preset pressed states and frame width update in the
  same render.

### 3.5 Open in a new window/tab

- Rendered in the toolbar only when the active variant has an available static preview:
  ```html
  <a data-testid="design-preview-open-window"
     href="/api/designs/{studyId}/variants/{variantId}/preview"
     target="_blank" rel="noopener noreferrer"
     aria-label="@string.Format(CultureInfo.CurrentCulture, UiText.Design.OpenInNewWindowAria, active.Name)"
     title="@UiText.Design.OpenInNewWindow">… @UiText.Design.OpenInNewWindow</a>
  ```
- The href is exactly the existing static preview route used by the iframe (no new endpoint, no
  query, no live-preview token). The preview endpoint's CSP (`default-src 'none'` etc.) remains the
  security boundary in the new tab; the iframe additionally carries `sandbox=""`. Never add
  `allow-scripts` or `allow-same-origin`.
- It does not change page/tab state. On missing preview it is not rendered (not merely disabled).

## 4. Fullscreen

### 4.1 Toggle and states

- Toolbar toggle: `<button type="button" data-testid="design-preview-fullscreen"
  aria-pressed="{_fullscreenMode != None}" data-fullscreen-mode="{none|native|overlay}"
  aria-label="@string.Format(CultureInfo.CurrentCulture, UiText.Design.EnterFullScreenAria, active.Name)">`
  with visible `FullScreen` when not fullscreen. Hidden (not rendered) when the active preview is
  missing/unrendered.
- Fullscreen modes: `None`, `Native` (browser Fullscreen API succeeded), `Overlay` (in-page
  fallback). Page root carries `data-fullscreen="none|native|overlay"`.
- In fullscreen (both modes), variant tabs, inspector toggle, inspector drawer, and the normal
  toolbar are not rendered. A 44 px `design-fullscreen-bar` is rendered at the top:
  - `data-testid="design-fullscreen-title"` (`id="design-fullscreen-title"`):
    `string.Format(CultureInfo.CurrentCulture, UiText.Design.FullScreenTitle, active.Name)`;
  - `data-testid="design-fullscreen-width"` showing the same `PreviewWidthValue(N)` readout;
  - `<button data-testid="design-fullscreen-close" autofocus>` labelled `ExitFullScreen`.
- The fullscreen surface is `role="dialog" aria-modal="true"
  aria-labelledby="design-fullscreen-title"`. It contains the same frame shell and sandboxed iframe
  for the active variant (`design-variant-preview` / `design-preview-frame`); hide the resizer
  handle in fullscreen (width cannot be dragged there), keep the iframe `sandbox=""` and same src.
- The selected preview width is preserved on entering and leaving fullscreen. In fullscreen the
  frame shell has `height: 100%` and width `N` px; narrow widths are centred on a black (`#000`)
  background, widths wider than the viewport scroll horizontally. No scaling.
- Focus moves to `design-fullscreen-close` on entry. Tab/Shift+Tab are trapped inside the dialog.
  On exit, focus returns to the element that opened fullscreen (`design-preview-fullscreen`, or
  `design-fullscreen-close` disappears). Escape exits.

### 4.2 Native path (Fullscreen API)

- JS module function `async enterFullscreen(stageElementId, dotNetRef)`:
  1. Look up the stage element (`#design-preview-stage`). If
     `document.fullscreenEnabled === true` and `typeof element.requestFullscreen === 'function'`,
     call `await element.requestFullscreen({ navigationUI: 'hide' })` (omit options if unsupported
     by swallowing a TypeError retry with no arguments).
  2. On success, register a single `fullscreenchange` listener (if not already registered) and
     resolve with `'native'`.
  3. If the API is missing, `fullscreenEnabled` is false, or the promise rejects, resolve with
     `'overlay'` (do not throw to Blazor).
- Blazor awaits the JS call in the fullscreen click handler:
  - result `'native'` → `_fullscreenMode = Native`; the stage itself (`design-preview-stage`) is the
    element made fullscreen. Add CSS in `web/src/app.css` (or component-scoped style via
    `::deep`): `.design-preview-stage:fullscreen { display:flex; flex-direction:column;
    width:100vw; height:100dvh; background:#000; padding:0 12px 12px; }` and keep the fullscreen
    bar `shrink-0`. The stage element carries `role="dialog"`, `aria-modal="true"`,
    `aria-labelledby="design-fullscreen-title"` while in native fullscreen.
  - result `'overlay'` → `_fullscreenMode = Overlay`; render `design-preview-stage` inside a fixed
    wrapper `<div data-testid="design-fullscreen-preview" role="dialog" aria-modal="true"
    aria-labelledby="design-fullscreen-title" class="fixed inset-0 z-50 flex flex-col bg-black/90
    p-3 backdrop-blur-sm">` containing the same fullscreen bar and frame shell (the iframe may
    reload once when the wrapper mounts; acceptable for a static preview).
  - JS interop unavailable/throws (for example prerender/test renderer without `IJSRuntime`):
    catch and use `Overlay` directly.
- Native exit:
  - Browser Escape / OS exit fires `fullscreenchange`. JS checks
    `document.fullscreenElement === stage`; when it becomes `false`, calls
    `dotNetRef.invokeMethodAsync('OnNativeFullscreenChangedAsync', false)` once.
  - The close button in native mode calls JS `exitFullscreen()` (`document.exitFullscreen()` when
    `document.fullscreenElement` exists) and Blazor sets `_fullscreenMode = None` when the promise
    completes (also guarded if the `fullscreenchange` callback already set it).
- `[JSInvokable] public Task OnNativeFullscreenChangedAsync(bool active)` sets
  `_fullscreenMode = active ? Native : None` when current mode is `Native` (ignore stale calls in
  Overlay/None). If the preview becomes unavailable on `LoadAsync`, force `_fullscreenMode = None`
  and call JS `exitFullscreen()` if native.
- Overlay exit: `design-fullscreen-close` click sets `_fullscreenMode = None`; Escape on the overlay
  root sets `_fullscreenMode = None`; scrim click does not exit (fullscreen has no scrim click
  contract); focus returns to `design-preview-fullscreen`.
- On component dispose: remove `fullscreenchange`/pointer listeners, `exitFullscreen()` if native
  element belongs to this page, and dispose the module and `DotNetObjectReference`.

## 5. Secondary panels — collapsible inspector

### 5.1 Drawer behavior

- Default state: closed (`_inspectorOpen = false`, `_activePanel = "brief"`). Maximises the preview
  on load. No secondary content is in the main column.
- Toggle button in the studio header:
  `<button type="button" data-testid="design-inspector-toggle" aria-expanded="{_inspectorOpen}"
  aria-controls="design-inspector" data-open="{true|false}">@UiText.Design.StudioPanels</button>`.
  Clicking toggles open/closed; when opening it shows the last active panel (default Brief).
- When open, render one dialog:
  ```html
  <div data-testid="design-inspector-scrim" class="fixed inset-0 z-30 bg-black/50 lg:bg-transparent"
       @onclick="CloseInspector"></div>  <!-- scrim only where it visually dims: below lg; at lg+
       the element may still exist with pointer-events-none or be omitted -->
  <aside data-testid="design-inspector" id="design-inspector" role="dialog" aria-modal="true"
         aria-labelledby="design-inspector-title"
         class="fixed z-40 flex flex-col overflow-hidden border border-[#334155] bg-[#111827]
                inset-x-0 bottom-0 max-h-[85dvh] rounded-t-2xl
                lg:inset-x-auto lg:top-16 lg:right-0 lg:bottom-0 lg:w-[380px]
                lg:max-h-none lg:rounded-none lg:border-l lg:border-t-0">
  ```
  `design-inspector-title` (`id="design-inspector-title"`) shows `StudioPanels`; close button
  `data-testid="design-inspector-close"` with `ClosePanels`. The exact positioning classes may use
  any `top` offset equal to the 64 px AppHeader; the requirement is: overlapping overlay, right
  side 380 px at `lg+`, bottom sheet below `lg`, never a layout column that narrows the preview.
- While open: focus moves to the active panel tab (`[data-testid="design-panel-tab-{slug}"]`);
  Tab/Shift+Tab are trapped inside the inspector; Escape closes it; clicking the scrim closes it
  below `lg` (at `lg+` clicking outside the drawer may close it too — keep consistent: clicking
  anywhere in the scrim/outside closes). Closing returns focus to `design-inspector-toggle`.
  Opening does not change `_activeVariantId`, `_previewWidthPx` or fullscreen state.
- Below `lg` the scrim covers the page and `aria-modal="true"` is accurate. At `lg+` the drawer is
  still a non-destructive overlay dialog; the preview remains visible to the left but is behind
  the modal scrim for keyboard/pointer purposes while the drawer is open.
- The scrim/overlay requires the focus trap helper in `design-studio.js` (open/close methods
  modelled on `wwwroot/js/boost-dialog.js`, or reuse that helper directly).

### 5.2 Panel tabs and visibility

Inside the drawer, below the title/close header:

- `data-testid="design-panel-tabs" role="tablist" aria-label="@UiText.Design.StudioPanels"`.
- Tabs in fixed order, visible set:
  1. `brief` — always — label `BriefSection` ("Brief" / "Brief"):
     `data-testid="design-panel-tab-brief"`, `id="design-panel-tab-brief"`,
     `aria-controls="design-panel-brief"`.
  2. `comments` — always — label `CommentsSection` ("Comments" / "Komentáře"):
     `design-panel-tab-comments`.
  3. `decision` — only when `_canManage` — label `DecisionSection` ("Decision" / "Rozhodnutí"):
     `design-panel-tab-decision`. Members have no Decision tab and no decision panel in the DOM.
  4. `live-preview` — only when `_previewEnabled` — label `LivePreviewSection` ("Live preview" /
     "Živý náhled"): `design-panel-tab-live-preview`.
- Each tab is `role="tab"`, `aria-selected`, `tabindex` roving, `aria-controls="design-panel-{slug}"`,
  `id="design-panel-tab-{slug}"`. Arrow keys/Home/End move between the **currently permitted**
  tabs (skip hidden Decision/Live preview); Enter/Space activates. Switching panel is transient and
  preserves drafts.
- Panels are `role="tabpanel"`, `id="design-panel-{slug}"`,
  `aria-labelledby="design-panel-tab-{slug}"`, `data-testid="design-panel-{slug}"`. Render all
  permitted panels in the DOM with the `hidden` attribute on inactive ones, so switching does not
  lose component state (comment drafts, BriefPanel state). If a panel becomes hidden on reload
  (manager loss or live preview disabled), `_activePanel` falls back to `brief`.
- Panel body scrolls independently (`overflow-y-auto min-h-0 flex-1 p-3 lg:p-4 scrollbar-thin`).

### 5.3 Brief panel

- `design-panel-brief` embeds the existing `<DesignBriefPanel ProjectId TaskId CanManage
  OnChanged="ReloadAsync" />` unchanged. All existing brief testids (`design-brief-panel`,
  `design-brief-input`, `design-brief-save`, `design-brief-approve`, `design-brief-readonly`,
  `design-brief-readonly-notice`, `design-brief-message`, etc.) remain. Remove the old standalone
  `design-brief-section` from the main flow; do not duplicate the component.

### 5.4 Comments panel

- `design-panel-comments` contains a scope switcher and one visible scope body at a time.
- Scope switcher: `<div data-testid="design-comment-scope" role="group"
  aria-label="@UiText.Design.CommentScopeAria">` with two buttons:
  - `data-testid="design-comments-scope-variant"` (`aria-pressed`) — `CommentScopeVariant`
  - `data-testid="design-comments-scope-study"` (`aria-pressed`) — `CommentScopeStudy`
  - Default scope: `variant`. Switching scope is transient; variant and study drafts are kept
    separately.
- Variant scope (`_commentScope == variant`), rendered only when an active variant exists:
  - container `design-variant-comments` with `data-variant-id="@active.Id"`; heading
    `CommentsForVariant`; hint `CommentsHint`;
  - empty state `design-variant-comments-empty` with `NoComments`;
  - list `<ul data-testid="design-variant-comments-list">` of `<li data-testid="design-comment"
    data-variant-id="@active.Id" data-comment-round="@comment.Round"
    data-author-kind="@comment.AuthorKind">` showing `AuthorLine(CommentAuthor(comment), comment.Round)`
    and body (same markup/classes as today);
  - textarea `data-testid="design-variant-comment-input" data-variant-id="@active.Id"`
    (`rows="2" maxlength="4000" placeholder=CommentPlaceholder`, `aria-label=CommentPlaceholder`),
    value from `_variantDrafts[active.Id]`; `onchange` stores the draft keyed by variant id;
  - button `data-testid="design-variant-comment-submit"` disabled when `_busy`, label
    `AddComment` or `AddingComment`. Click calls `AddVariantCommentAsync(active.Id)`: blank input
    shows `_error = CommentRequired` without calling the service; success clears only that
    variant's draft, sets `_message = CommentAdded`, calls `LoadAsync()`; failure shows
    `result.Message ?? CommentFailed` in `design-studio-error` and keeps the draft.
  - Switching active variant while the Comments panel is open updates this scope to the new active
    variant and shows that variant's saved comments and draft. The draft dictionary is keyed by
    variant id, so returning to a variant restores its unsaved draft.
- Study scope (`_commentScope == study`):
  - container `data-testid="design-comments-section"`; heading `CommentsForStudy`; hint
    `CommentsHint`; empty `design-comments-empty` with `NoComments`;
  - list `data-testid="design-comments-list"` of `<li data-testid="design-comment"
    data-comment-round="@comment.Round" data-author-kind="@comment.AuthorKind">` (no
    `data-variant-id`);
  - textarea `data-testid="design-comment-input"` bound to `_commentBody` with
    `aria-label=CommentPlaceholder`; button `data-testid="design-comment-submit"` disabled when
    `_busy`. Click calls `AddStudyCommentAsync()`: target `variantId = null`; blank →
    `CommentRequired`; success clears `_commentBody`, sets `CommentAdded`, calls `LoadAsync()`;
    failure shows error and keeps the draft.
- Both lists order by `CreatedAt` then `Id` (existing `CommentsFor`). Comments are persisted rows
  and survive reload; drafts do not.

### 5.5 Decision panel

- `design-panel-decision` is rendered only for managers (`_canManage`) and wraps the existing
  `design-decision-section` markup and behavior with these additions:
  - A persistent summary line `data-testid="design-selected-variant-summary"` above the actions:
    - when `_selectedVariantId` matches a variant:
      `string.Format(CultureInfo.CurrentCulture, UiText.Design.SelectedVariantLabel, selected.Name)`;
    - when `_selectedVariantId` is null: `UiText.Design.NoVariantSelected`.
  - In `Review`, show the existing controls and testids: `design-revision-note`,
    `design-revision-submit`, `design-approve`, `design-reject`, `design-reject-panel`,
    `design-reject-note`, `design-reject-confirm`, `design-reject-cancel`; keep existing
    `design-round-limit` explanation inside the panel as well as in the header alert.
  - Controls act on `_selectedVariantId` (selection for approval), never on the merely viewed
    active variant. `design-approve` is disabled while `_busy || _selectedVariantId is null` and
    has `title=ApproveHint`.
  - `design-revision-submit` is disabled while `_busy || studio.RoundLimitReached`. A blank
    revision note sets `_error = RevisionNoteRequired` and makes no service call. Success clears
    the revision note, clears `_selectedVariantId`, sets `_message = RevisionRequested`, reloads
    the studio, and resets the active variant via §2.2 (new round has no prior active id).
  - Approve success sets `_message = ApproveSucceeded` and reloads; the persisted
    `SelectedVariantId` becomes the approved variant and `_selectedVariantId` remains that id.
  - Reject opens the confirm panel; confirm success sets `RejectSucceeded`, closes the panel,
    clears the reject note and reloads; cancel closes the panel without a service call.
  - In non-Review statuses show `design-decision-notice` with existing `DecisionNotice(status)`;
    no decision controls.
- Members never see the Decision tab/panel, select button, approve/reject/revision controls, or
  `design-select` (current DS-15 rule). They keep `design-member-notice`.

### 5.6 Live preview panel

- `design-panel-live-preview` exists only when `Previews.Enabled` and host is configured (existing
  `_previewEnabled`), and contains the current `design-live-preview` section unchanged in behavior
  and testids: status chip `design-live-preview-status` (`data-preview-status`), ready text,
  `design-live-preview-open` signed link (`target="_blank" rel="noopener noreferrer"`), stop button
  (manager), expiry, fallback text, start button (manager, disabled until a variant is selected for
  approval), select-first hint, member notice.
- Starting/stopping uses existing methods and tests. If starting/stopping fails, the section keeps
  the persisted status from `GetLatestAsync` as today. The drawer remains open and the preview
  stage is not affected.

## 6. Behaviour across the preview stage

### 6.1 Selection for approval

- `_selectedVariantId` is distinct from `_activeVariantId`. On load:
  - if the study is `Approved` and `SelectedVariantId` is in the current round,
    `_selectedVariantId = study.SelectedVariantId`;
  - otherwise `_selectedVariantId = null`.
- During `Review`, a manager sees one `data-testid="design-select"` button in the toolbar, acting
  on the active variant:
  - `aria-pressed="@(_selectedVariantId == activeVariant.Id)"`,
    `data-variant-id="@activeVariant.Id"`;
  - label `SelectedForApproval` when pressed, else `SelectForApproval`;
  - click sets `_selectedVariantId = activeVariant.Id` (no server call until approve). Clicking
    another variant's tab and then `design-select` moves the selection to that variant. Switching
    tabs without clicking `design-select` leaves `_selectedVariantId` unchanged; its tab keeps
    `data-selected-for-approval="true"` and the Decision summary names it.
- Outside `Review` (or for members) `design-select` is not rendered. If the active variant equals
  `studio.SelectedVariant?.Id` (approved study), render `design-approved-variant-badge` (existing
  copy `ApprovedVariant`) in the toolbar; other tabs can still be viewed without changing the
  approved badge.
- If `LoadAsync` finds `_selectedVariantId` no longer in the current round, set it to null; if the
  study is approved, set it to `SelectedVariantId`. Reload of a Review study resets
  `_selectedVariantId` to null (transient).

### 6.2 Approval, rejection, revision, round limit

- Same service calls and persistence as today (`ApproveVariantAsync`, `RejectAsync`,
  `RequestRevisionAsync`). Messages/errors render in `design-studio-message`
  (`role="status" aria-live="polite"`) and `design-studio-error` (`role="alert"`) inside the studio
  header, visible regardless of which tab/drawer state is active.
- Round limit alert `design-round-limit` is rendered in the header whenever
  `studio.RoundLimitReached` (and in the Decision panel), with copy `RoundLimitReached`.
- After approval, `studio.Study.Status == Approved`, the selected persisted variant is the active
  variant if it is still in the current round, the knowledge notice
  `design-knowledge-proposal` renders in the header as today, and the select button disappears.
- After revision, the new round reloads. If `CurrentRoundVariants` is empty, the stage shows
  `design-variants-empty` and no variant toolbar/tabs.

### 6.3 Missing preview and manager-only rebuild (recovery contract)

The recovery task owns the server-side probe and rebuild. This spec fixes the page-facing
contract (rename at the DI boundary only if the recovery task chose a different service name; the
testids, copy and behaviour here are normative):

```csharp
public enum DesignPreviewAvailability { Available, NotRendered, Missing }

// Read model: DesignVariantView gains PreviewAvailability. Default when not supplied:
// IsPreviewable ? Available : NotRendered.
public DesignPreviewAvailability PreviewAvailability { get; }

public sealed record DesignPreviewRebuildResult(
    bool Succeeded,
    DesignPreviewAvailability Availability,
    bool Forbidden = false,
    string? Message = null);

public interface IDesignPreviewRecoveryService
{
    Task<DesignPreviewRebuildResult> RebuildAsync(
        Guid projectId, Guid studyId, Guid variantId, CancellationToken cancellationToken = default);
}
```

- HTTP twin of the action: `POST /api/designs/{studyId}/variants/{variantId}/preview/rebuild`,
  requiring project `ManageProject` (403 typed error for a member), 404 for missing study/variant,
  `503 preview_rebuild_unavailable` when the renderer cannot rebuild, 200 with the resulting
  availability on success. No database schema change: availability is derived from the existing
  variant row/artifact store. The Blazor page calls `IDesignPreviewRecoveryService` directly from
  its event handler (no JS `fetch`).
- Availability rules for the active variant:
  - `Available`: `variant.IsPreviewable && PreviewAvailability == Available` → render tab strip,
    toolbar controls, frame shell and sandboxed iframe as specified. Fullscreen and open-window are
    available.
  - `NotRendered`: variant is not previewable (`!IsPreviewable`, or `PreviewAvailability ==
    NotRendered`: pending/invalid/rejected/empty render path) → render the frame shell
    `design-variant-preview` at the current `N` px width as a placeholder containing the fallback
    panel `design-variant-preview-missing` with `data-missing-reason="not_rendered"`, title
    `design-preview-missing-title` = `PreviewUnavailable` (existing copy), no body message, no
    rebuild button. The shell keeps the resizer handle on its right edge; presets/readout/resizer
    stay visible so width can be adjusted for the eventual preview. Fullscreen, open-window and
    select-for-approval are not rendered (the variant cannot be approved when not rendered).
  - `Missing`: `IsPreviewable` is true but `PreviewAvailability == Missing` (the rendered artifact
    is absent from the store) → render the same frame shell placeholder at `N` px with
    `design-variant-preview-missing` having `data-missing-reason="missing_artifact"`, title
    `design-preview-missing-title` = `PreviewMissingTitle`, body
    `design-preview-missing-message` = `PreviewMissingBody`. No iframe, no fullscreen button, no
    open-window link, no `design-select` for this variant. Presets/readout/resizer remain rendered
    on the placeholder shell (width state preserved).
- The page must not probe the iframe from JS or infer availability from a sandboxed iframe load
  event; availability comes from the server read model. On `LoadAsync`, if the active variant is no
  longer `Available` and `_fullscreenMode != None`, exit fullscreen first.
- Rebuild action:
  - Shown only when `_canManage && activeVariant.PreviewAvailability == Missing` and the study is
    in `Review` or `Approved` (otherwise `NotRendered`/decided states hide it).
    `<button type="button" data-testid="design-variant-rebuild"
    data-rebuild-state="{idle|busy}" aria-label="@string.Format(CultureInfo.CurrentCulture,
    UiText.Design.RebuildPreviewAria, active.Name)" aria-busy="{_rebuildBusy}">`; label
    `RebuildPreview` when idle, `RebuildingPreview` when busy; disabled while `_rebuildBusy`.
  - Members/non-managers see instead `<p data-testid="design-variant-rebuild-member-notice">`
    with `RebuildMemberNotice`, and no rebuild button.
  - Click handler: ignore while `_rebuildBusy`; set `_rebuildBusy = true`, clear message/error and
    re-render (button disabled, `data-rebuild-state="busy"`, label `RebuildingPreview`); await
    `RebuildAsync(projectId, studyId, active.Id)`.
    - On `Succeeded` and `Availability == Available`: set `_rebuildBusy = false`, set
      `_message = RebuildPreviewSucceeded`, call `LoadAsync()`. The reloaded variant now renders
      the iframe; the message appears in `design-studio-message`. If `LoadAsync` still reports
      `Missing`/`NotRendered`, set `_error = RebuildPreviewFailed` instead of the success message.
    - On `Succeeded` with another availability: set `_rebuildBusy = false`, set `_error =
      RebuildPreviewFailed`, reload to show the persisted state.
    - On failure (including `Forbidden`): set `_rebuildBusy = false`, set `_error = result.Message
      ?? RebuildPreviewFailed` (for `Forbidden` use `RebuildPreviewFailed` or the localized
      `RebuildMemberNotice`; never show raw server codes), keep the fallback panel and allow retry
      (`data-rebuild-state="idle"`).
    - Catch exceptions from the service the same way as failure with `RebuildPreviewFailed`.
  - The rebuild action never changes study status, round, selection or comments; it only restores
    the preview artifact and reports the message.

## 7. Persisted vs transient state

| State | Owner | Survives full browser reload? | Notes |
| --- | --- | --- | --- |
| Study, variants, status, round, selected/approved variant, knowledge proposal status | PostgreSQL via `IDesignService` | Yes | Read on `LoadAsync`; active variant defaults from persisted selected variant (§2.2). |
| Brief text and brief status | PostgreSQL via `DesignBriefPanel` / `IDesignService` | Yes | Same component and behavior. |
| Variant and study comments | PostgreSQL via `IDesignService.AddCommentAsync` | Yes | Persisted with round/author/variant id. |
| Approval/rejection/revision decision | PostgreSQL via decision services | Yes | Reloaded after action. |
| Live preview session/status/expiry | PostgreSQL via `IDesignPreviewService` | Yes | Same as D5. |
| Preview artifact availability | Recovery read model + artifact store | Yes | Server-reported; rebuilt by manager. |
| Active variant tab (`_activeVariantId`) | Blazor component field | No | Defaults: persisted selected variant if approved else first current-round variant. |
| Selection for approval (`_selectedVariantId`) during Review | Blazor component field | No | Resets to null on reload during Review; approved study preselects persisted `SelectedVariantId`. |
| Preview width (`_previewWidthPx`) and `_widthTouched` | Blazor component field (+ JS live DOM during drag) | No | Default 1280 px; after JS mount becomes 390 px below 768 px if untouched. Never persisted to storage/URL. |
| Active variant tab / panel choice | Blazor component field | No | Active variant preserved across `LoadAsync` if still in current round. |
| Inspector open state and `_activePanel` | Blazor component field | No | Default closed / `brief`; panel falls back to `brief` if its tab becomes unavailable. |
| Fullscreen mode (`_fullscreenMode`) | Blazor + JS fullscreen element | No | Default `None`; forced to `None` if preview becomes unavailable or routed away. |
| Fullscreen width | Same `_previewWidthPx` | n/a | Preserved across enter/exit. |
| Comment drafts (`_variantDrafts[variantId]`, `_commentBody`) | Blazor component fields | No | Survive tab/panel switches; cleared on successful submit; stale variant drafts pruned when variant leaves current round. |
| Revision note, reject note, `_rejecting` | Blazor component fields | No | Cleared on success/cancel as today. |
| `_busy`, `_previewBusy`, `_rebuildBusy`, `_message`, `_error` | Blazor component fields | No | Messages are not persisted. |

Rules:

- No `localStorage`, `sessionStorage`, cookie, query parameter or database column stores tabs,
  panel choice, viewport width or fullscreen. The URL remains `/designs/{StudyId}` (existing
  route). The board/design list links are unchanged.
- `LoadAsync` never overwrites width, inspector state, fullscreen mode (except forcing None for
  missing preview), or drafts; it only resolves the active variant per §2.2 and validates selection.
- Navigating away and back constructs fresh state with the defaults above.

## 8. Responsive breakpoints and narrow-screen behaviour

Use Tailwind default breakpoints: `md = 768px`, `lg = 1024px` (also `sm = 640px` for header
wrapping only). No custom breakpoints.

| Viewport | Shell and header | Tabs and toolbar | Preview stage | Inspector | Initial width |
| --- | --- | --- | --- | --- | --- |
| `< 768px` (`<md`) | Normal document scroll (`min-h-dvh`), root not `overflow-hidden`; header stacks vertically, full-width; main padding `px-2 py-2` | Tab strip horizontally scrollable (`overflow-x-auto`, no wrap, tabs `min-w-[180px]`); toolbar wraps to two rows: presets group in a horizontally scrollable row, second row readout + fullscreen + open-window + select | Fixed height `clamp(420px, 68dvh, 640px)`; horizontal scroll when frame wider; resizer 24 px touch target (or 12 px visual + larger hit area); no page horizontal overflow | Bottom sheet full width, `max-h-[85dvh]`, rounded top, scrim | Server initial 1280 px; after JS mount, if viewport `< 768` and `_widthTouched == false`, set Phone 390 px |
| `768–1023px` (`md`–`<lg`) | Full-height workspace (`h-dvh overflow-hidden`), header compact, may wrap title/meta | Single toolbar row that wraps only if needed; tabs fit or scroll horizontally | Fills remaining height, `min-height: 320px`; horizontal scroll when frame wider | Bottom sheet anchored bottom, centred, width `min(640px, 100%)`, `max-h-[80dvh]`, rounded top, scrim; overlay only, never resizes the stage | Default 1280 px (JS narrow rule is only `<768`) |
| `≥ 1024px` (`lg+`) | Full-height workspace, compact single header card | Single-line tab strip; single-line toolbar | Fills all remaining viewport height and full width with 12 px gutters; no max-width cap | Right overlay drawer 380 px, anchored below AppHeader, `border-l`, full workspace height; preview width unchanged | Default 1280 px |

Additional narrow rules:

- At `<md` the AppHeader stays as-is; the studio header stays compact and the variant tabs/toolbar
  remain fully reachable. Do not hide the presets or resizer on narrow screens.
- Horizontal overflow is allowed only inside `design-preview-stage` (frame wider than stage) and
  inside the tab strip/preset group; the document itself must not scroll horizontally
  (`overflow-x-hidden` on the page root below `lg`).
- The inspector bottom sheet scrolls internally; opening it does not alter the stage height or
  width. Closing returns focus to `design-inspector-toggle`.
- Fullscreen uses the same layout on all widths: 100dvh with the 44 px bar, frame at the selected
  px width, horizontal scroll when wider than the screen.
- `prefers-reduced-motion: reduce` disables any drawer/fullscreen transitions; controls remain
  functional without animation.

## 9. Accessibility contract

| Element | Role / ARIA | Keyboard |
| --- | --- | --- |
| Variant tabs | `design-variant-tabs`: `role="tablist"`, `aria-label=VariantTabsAria`; tabs `role="tab"`, `aria-selected`, `aria-controls`, roving `tabindex`; panel `role="tabpanel"`, `aria-labelledby` | ArrowLeft/Right wrap and activate; Home/End; Enter/Space; focus moves with activation |
| Inspector toggle | Native button with `aria-expanded`, `aria-controls="design-inspector"` | Enter/Space toggles; focus returns here on close |
| Inspector dialog | `role="dialog"`, `aria-modal="true"`, `aria-labelledby="design-inspector-title"`; scrim click closes; focus trapped while open | Escape closes; Tab/Shift+Tab trapped; close button is reachable first or via focus on active tab (focus starts on active panel tab) |
| Panel tabs | `role="tablist"` with `StudioPanels`; tabs `role="tab"`, `aria-selected`, roving tabindex; panels `role="tabpanel"` `hidden` when inactive | ArrowLeft/Right across permitted tabs; Home/End; Enter/Space; hidden panels excluded from tab order |
| Preset buttons | Native buttons inside `role="group" aria-label=ViewportLabel`, `aria-pressed` | Tab to group; Enter/Space activates; `title` gives exact px |
| Resizer | `role="slider"`, `tabindex="0"`, `aria-orientation="horizontal"`, `aria-valuemin=320`, `aria-valuemax=1920`, `aria-valuenow`, `aria-valuetext="{N} px"`, `aria-label=ResizerAria`, `aria-controls="design-preview-frame"`, `aria-describedby="design-resizer-hint"`; visible focus ring | Arrow/Shift+Arrow/PageUp/PageDown/Home/End per §3.4; Escape cancels an in-progress pointer drag |
| Width readout | Visible text `{N} px` with `data-testid="design-preview-width"`; not `aria-live` during drag (slider value announcement is enough); `aria-live="off"` | Updates on every change |
| Fullscreen toggle | Native button with `aria-pressed`, `aria-label=EnterFullScreenAria(name)`; visible `FullScreen` | Enter/Space enters; focus moves to `design-fullscreen-close` |
| Fullscreen container | `role="dialog"`, `aria-modal="true"`, `aria-labelledby="design-fullscreen-title"`; overlay root `design-fullscreen-preview`; native fullscreen stage carries the same role | Escape exits; Tab trapped inside; close button autofocus/restore focus |
| Open in new window | Native link with descriptive `aria-label=OpenInNewWindowAria(name)`, `rel="noopener noreferrer"`, `target="_blank"` | Enter opens; announces new window via `target`/`title` |
| Rebuild | Native button, `aria-label=RebuildPreviewAria(name)`, `aria-busy` while busy, disabled while busy; fallback panel is `role="status"` with `aria-live="polite"` text | Enter/Space invokes; status/message announced in `design-studio-message`/`design-studio-error` |
| Messages | `design-studio-message` `role="status" aria-live="polite"`; `design-studio-error` `role="alert"`; `design-studio-message`/errors persist in the header across tabs | Screen-reader announcement on change |
| Iframe | `title=PreviewFrameTitle(name, round)`, `sandbox=""` (no tokens), no `allow-same-origin`; never focus-trapped inside the page controls | Iframe content remains keyboard accessible; focus follows browser behavior |
| Focus visible | Every interactive control has a visible focus ring (`outline` 2 px `#c084fc`, offset 2 px); focus is never lost when a panel/tab is removed (fall back to toggle/tablist) | — |

Colour is never the only signal: status chips include text, selected/approved states include
visible text or an accessible hidden label, and missing preview includes explanatory copy.

## 10. Copy keys (EN and CS)

Add the **new** keys below to `DesignText` in `src/AgentAtrium.Web/Localization/AtriumText.cs`
(English default) and override every one in `CzechDesignText` in
`src/AgentAtrium.Web/Localization/CzechText.cs`. Keep the exact property names; add a
`LocalizationCatalogTests` assertion that Czech overrides every new key.

### 10.1 New keys

| Key | English (default) | Czech (override) |
| --- | --- | --- |
| `VariantTabsAria` | `Design variants` | `Varianty designu` |
| `VariantIndexLabel` | `Variant {0}` | `Varianta {0}` |
| `ViewportPhone` | `Phone` | `Telefon` |
| `ResizerAria` | `Preview width in pixels` | `Šířka náhledu v pixelech` |
| `ResizerHint` | `Drag the handle or use the arrow keys. Arrow keys change width by 10 px; Shift+Arrow by 1 px; Home and End jump to the limits.` | `Tažením za úchyt nebo šipkami změníte šířku. Šipky mění šířku o 10 px; Shift+šipka o 1 px; Home a End skočí na limity.` |
| `PreviewWidthValue` | `{0} px` | `{0} px` |
| `OpenInNewWindow` | `Open in new window` | `Otevřít v novém okně` |
| `OpenInNewWindowAria` | `Open {0} in a new window` | `Otevřít {0} v novém okně` |
| `EnterFullScreenAria` | `Enter full screen for {0}` | `Zobrazit {0} na celou obrazovku` |
| `ExitFullScreen` | `Exit full screen` | `Ukončit celou obrazovku` |
| `StudioPanels` | `Studio panels` | `Panely studia` |
| `ClosePanels` | `Close panels` | `Zavřít panely` |
| `CommentScopeAria` | `Comment scope` | `Rozsah komentářů` |
| `CommentScopeVariant` | `This variant` | `Tato varianta` |
| `CommentScopeStudy` | `Study` | `Studie` |
| `SelectedVariantLabel` | `Selected for approval: {0}` | `Vybráno ke schválení: {0}` |
| `NoVariantSelected` | `No variant is selected for approval.` | `Žádná varianta není vybrána ke schválení.` |
| `PreviewMissingTitle` | `Preview file is missing` | `Soubor náhledu chybí` |
| `PreviewMissingBody` | `The rendered preview is not in the artifact store. The variant data is still available.` | `Vykreslený náhled není v úložišti artefaktů. Data varianty zůstávají dostupná.` |
| `RebuildPreview` | `Rebuild preview` | `Znovu vykreslit náhled` |
| `RebuildingPreview` | `Rebuilding preview…` | `Vykresluji náhled…` |
| `RebuildPreviewAria` | `Rebuild preview for {0}` | `Znovu vykreslit náhled varianty {0}` |
| `RebuildPreviewSucceeded` | `Preview rebuilt.` | `Náhled byl znovu vykreslen.` |
| `RebuildPreviewFailed` | `The preview could not be rebuilt. Try again.` | `Náhled se nepodařilo znovu vykreslit. Zkuste to znovu.` |
| `RebuildMemberNotice` | `Only a project administrator can rebuild a missing preview.` | `Chybějící náhled může znovu vykreslit jen správce projektu.` |

Formatting: formatted keys use `string.Format(CultureInfo.CurrentCulture, ...)` except
`PreviewWidthValue` and the `title` px values, which use `CultureInfo.InvariantCulture` so the
readout is `1280 px` in both languages. `VariantIndexLabel` receives `variant.Index + 1`.

### 10.2 Reused existing keys (values unchanged)

From the existing `DesignText` / `CzechDesignText` catalog:
`StudioKicker`, `StudioPageTitle`, `AllDesigns`, `BackToBoard`,
`StudioLoading`, `StudioNotFound`, `StudioLoadFailed`, `StatusLabel`, `RoundOf`,
`VariantCountLabel`, `UpdatedLabel`, `DecisionAdminOnly`, `BriefSection`, `VariantsSection`,
`VariantsHint`, `NoVariants`, `VariantRound`, `ViewportLabel`, `ViewportDesktop`, `ViewportTablet`,
`FullScreen`, `FullScreenTitle`, `ClosePreview`, `PreviewUnavailable`, `PreviewFrameTitle`,
`SelectForApproval`, `SelectedForApproval`, `ApprovedVariant`, `CommentsSection`, `CommentsHint`,
`CommentsForVariant`, `CommentsForStudy`, `NoComments`, `CommentPlaceholder`, `AddComment`,
`AddingComment`, `CommentAdded`, `CommentFailed`, `AgentAuthor`, `UnknownAuthor`, `AuthorLine`,
`DecisionSection`, `DecisionNotInReview`, `RevisionNoteLabel`, `RevisionNotePlaceholder`,
`RequestRevision`, `RequestingRevision`, `RevisionRequested`, `RevisionHint`, `RoundLimitReached`,
`ApproveSelected`, `Approving`, `ApproveHint`, `ApproveSucceeded`, `ApproveVariantFailed`,
`RejectStudy`, `RejectNoteLabel`, `RejectNotePlaceholder`, `ConfirmReject`, `Rejecting`,
`RejectSucceeded`, `RejectFailed`, `CancelReject`, `ApprovedNotice`, `RejectedNotice`,
`CancelledNotice`, `DraftNotice`, `GeneratingNotice`, `RevisionRequestedNotice`, and all
`LivePreview*` keys, plus the `DesignBriefPanel` keys it already uses. The existing
`DecisionNotice(status)` helper in the page keeps mapping study statuses to those notice keys.

The old key `ViewportMobile` is no longer rendered by the studio (the preset is `ViewportPhone`);
keep it in the catalog unless another caller uses it, or remove it only with a catalog test update.
No existing English copy is reworded.

## 11. `data-testid`, data attributes and DOM contract

Every selector below is normative. Only the active variant panel and the visible comment scope are
rendered; hidden inspector panels keep `hidden`. `{index}` is the persisted 0-based
`variant.Index`. `{slug}` is `brief|comments|decision|live-preview`.

### 11.1 Page, header, workspace

| testid | Element / notes |
| --- | --- |
| `design-studio-page` | Root; `data-fullscreen="none|native|overlay"`, `data-inspector-open`, `data-preview-width`, `data-viewport`, `data-active-variant-id` |
| `design-studio-loading` | Loading state |
| `design-studio-missing` | Missing study state |
| `design-studio-header` | Compact header card |
| `design-studio-back` | Link to `/designs?project=...` |
| `design-studio-status` | `data-design-status` |
| `design-studio-round` | `data-round`, `data-max-rounds` |
| `design-studio-variant-count` | Existing copy `VariantCountLabel` |
| `design-member-notice` | Non-manager notice |
| `design-studio-message` | `role="status" aria-live="polite"` |
| `design-studio-error` | `role="alert"` |
| `design-knowledge-proposal` | `data-knowledge-status` |
| `design-round-limit` | Shown in header when `RoundLimitReached` |
| `design-inspector-toggle` | Button; `aria-expanded`, `aria-controls="design-inspector"`, `data-open` |
| `design-studio-workspace` | Flex column holding tabs/toolbar/stage |
| `design-variants-empty` | Zero variants empty state |

### 11.2 Variant tabs and preview panel

| testid | Element / notes |
| --- | --- |
| `design-variant-tabs` | `role="tablist"`, `aria-label=VariantTabsAria` |
| `design-variant-tab-{index}` | `role="tab"`, id `design-variant-tab-{index}`, `aria-selected`, `aria-controls="design-variant-panel-{index}"`, roving tabindex, data attrs in §2.1 |
| `design-variant-tab-index-{index}` | 1-based ordinal text |
| `design-variant-tab-name-{index}` | Variant name |
| `design-variant-tab-status-{index}` | Status chip, `data-variant-status` |
| `design-variant-panel` | Active only; `role="tabpanel"`, id `design-variant-panel-{index}`, `aria-labelledby`, data-variant-id/index/round/status, `data-viewport`, `data-preview-width` |
| `design-variant-rationale` | Active variant rationale (2-line clamp, title full) |

### 11.3 Toolbar, stage, resizer, fullscreen, missing

| testid | Element / notes |
| --- | --- |
| `design-preview-toolbar` | Toolbar container |
| `design-viewport-controls` | `role="group"`, `aria-label=ViewportLabel` |
| `design-viewport-phone` | `data-preset="phone"`, `aria-pressed` |
| `design-viewport-tablet` | `data-preset="tablet"`, `aria-pressed` |
| `design-viewport-desktop` | `data-preset="desktop"`, `aria-pressed` |
| `design-preview-width` | Readout text `{N} px`, `data-width` |
| `design-resizer-hint` | `sr-only`, id `design-resizer-hint` |
| `design-select` | Manager in Review only; active variant selection button, `aria-pressed`, `data-variant-id` |
| `design-approved-variant-badge` | Active variant equals approved variant |
| `design-preview-fullscreen` | Toggle button, `aria-pressed`, `data-fullscreen-mode`, aria-label `EnterFullScreenAria` |
| `design-preview-open-window` | `<a href=PreviewUrl target="_blank" rel="noopener noreferrer">`, aria-label `OpenInNewWindowAria` |
| `design-preview-stage` | `id="design-preview-stage"`, `class="design-preview-stage ..."`, `data-preview-width`, `data-viewport`, fullscreen target |
| `design-variant-preview` | Frame shell `id="design-preview-frame-shell"`; inline `width:{N}px;height:100%`, `data-preview-width`, `data-viewport`, `data-variant-id`; resizer child; also the placeholder shell around the fallback panel when the preview is missing/unrendered |
| `design-preview-frame` | `<iframe id="design-preview-frame">`; `src` static preview URL, `title=PreviewFrameTitle(name, round)`, `sandbox=""`, `data-variant-id`, `data-viewport`, no `loading="lazy"` |
| `design-preview-resizer` | `role="slider"` with all ARIA in §3.3; `data-width`, `data-preset` |
| `design-variant-preview-missing` | Fallback panel, `role="status"`, `data-missing-reason="not_rendered|missing_artifact"` |
| `design-preview-missing-title` | Title text (`PreviewUnavailable` or `PreviewMissingTitle`) |
| `design-preview-missing-message` | Body text (`PreviewMissingBody` only for `missing_artifact`) |
| `design-variant-rebuild` | Manager-only button for `Missing` in Review/Approved; `data-rebuild-state="idle|busy"`, `aria-busy`, `aria-label=RebuildPreviewAria` |
| `design-variant-rebuild-member-notice` | Non-manager notice when `Missing` |
| `design-fullscreen-bar` | 44 px bar in fullscreen (native/overlay) |
| `design-fullscreen-title` | `id="design-fullscreen-title"`, text `FullScreenTitle(name)` |
| `design-fullscreen-width` | Width readout in fullscreen |
| `design-fullscreen-close` | Exit button, autofocus target, label `ExitFullScreen` |
| `design-fullscreen-preview` | Only the in-page fallback wrapper: `role="dialog"`, `aria-modal="true"`, `aria-labelledby="design-fullscreen-title"` |

### 11.4 Inspector and secondary panels

| testid | Element / notes |
| --- | --- |
| `design-inspector-scrim` | Overlay scrim; click closes below `lg` (and outside click at `lg+`) |
| `design-inspector` | `id="design-inspector"`, `role="dialog"`, `aria-modal="true"`, `aria-labelledby="design-inspector-title"` |
| `design-inspector-title` | `id="design-inspector-title"`, text `StudioPanels` |
| `design-inspector-close` | Close button, label `ClosePanels` |
| `design-panel-tabs` | `role="tablist"`, `aria-label=StudioPanels` |
| `design-panel-tab-brief` / `-comments` / `-decision` / `-live-preview` | `role="tab"`, id `design-panel-tab-{slug}`, `aria-selected`, roving tabindex, `aria-controls="design-panel-{slug}"`; decision/live-preview conditional |
| `design-panel-brief` / `design-panel-comments` / `design-panel-decision` / `design-panel-live-preview` | `role="tabpanel"`, id `design-panel-{slug}`, `aria-labelledby`, `hidden` when inactive |
| `design-comment-scope` | `role="group"`, `aria-label=CommentScopeAria` |
| `design-comments-scope-variant` / `design-comments-scope-study` | Scope buttons, `aria-pressed` |
| `design-variant-comments` | Variant scope container, `data-variant-id` |
| `design-variant-comments-list` / `design-variant-comments-empty` | Variant comment list/empty state |
| `design-variant-comment-input` | `data-variant-id`, textarea maxlength 4000 |
| `design-variant-comment-submit` | Disabled while `_busy` |
| `design-comments-section` | Study scope container |
| `design-comments-list` / `design-comments-empty` | Study comment list/empty state |
| `design-comment-input` / `design-comment-submit` | Study comment composer |
| `design-comment` | Each comment `<li>`; variant scope adds `data-variant-id`; both have `data-comment-round` and `data-author-kind` |
| `design-selected-variant-summary` | Decision panel summary line (`SelectedVariantLabel` or `NoVariantSelected`) |
| `design-decision-section` | Existing decision section inside `design-panel-decision` |
| `design-revision-note`, `design-revision-submit` | Existing revision controls |
| `design-approve`, `design-reject`, `design-reject-panel`, `design-reject-note`, `design-reject-confirm`, `design-reject-cancel` | Existing decision controls |
| `design-decision-notice` | Non-review notice |
| `design-live-preview` | Existing live preview section inside `design-panel-live-preview`; all existing `design-live-preview-*` testids unchanged |
| `design-brief-panel` | Existing brief component inside `design-panel-brief`; all existing `design-brief-*` testids unchanged |

### 11.5 Retired / renamed testids

Update tests and `docs/TESTING.md` in the implementation task; old selectors must not remain in
the page:

| Old | New |
| --- | --- |
| `design-variant` (article card, one per variant) | `design-variant-panel` (single active panel) + `design-variant-tab-{index}` |
| `design-variant-name` | `design-variant-tab-name-{index}` |
| `design-variant-round` (visible) | No visible round per tab; `data-variant-round` remains on tab/panel |
| `design-variant-status` | `design-variant-tab-status-{index}` (chip has `data-variant-status`) |
| `design-viewport-mobile-{index}` | `design-viewport-phone` (width 390; `data-viewport="phone"`) |
| `design-viewport-tablet-{index}` / `design-viewport-desktop-{index}` | `design-viewport-tablet` / `design-viewport-desktop` |
| `design-viewport-*` were per-card; now | Single toolbar group for the active variant |
| `design-fullscreen-{index}` | `design-preview-fullscreen` |
| `design-fullscreen-preview` (old modal) | Retained for the in-page fullscreen **fallback** wrapper; native fullscreen uses `design-preview-stage` with `data-fullscreen="native"` |
| `design-fullscreen-close` | Retained (exit button in both fullscreen modes) |
| `design-select-{index}` | `design-select` (active variant; index not needed) |
| `design-variant-comment-input-{index}` | `design-variant-comment-input` (data-variant-id) |
| `design-variant-comment-submit-{index}` | `design-variant-comment-submit` |
| `design-brief-section` (main flow) | Removed; Brief panel is inside `design-panel-brief` |
| `data-viewport="desktop|tablet|mobile"` | `data-viewport="phone|tablet|desktop|custom"` (desktop now 1280 px, phone 390 px) |

## 12. Blazor / JS interop implementation approach

### 12.1 Files

- `src/AgentAtrium.Web/Components/Pages/DesignStudioPage.razor` — state, handlers, markup. Optionally
  extract the preview stage into a child component `Components/Design/DesignPreviewStage.razor`
  (or keep it in the page); either way, state is owned by `DesignStudioPage` and handlers call the
  page directly. Do not create a second source of truth for width/tab/fullscreen.
- `src/AgentAtrium.Web/wwwroot/js/design-studio.js` — ES module loaded on demand; exports:
  - `init(options)` / `attachResizer({ handleId, frameId, stageId, readoutId, presetIds, dotNetRef, min, max, initialWidth })`
    attaches the pointer listener (idempotent; removes an existing attachment first) and returns
    `{ narrow: window.matchMedia('(max-width: 767px)').matches }`.
  - `enterFullscreen(stageElementId, dotNetRef)` → `Promise<'native'|'overlay'>` per §4.2.
  - `exitFullscreen()` → exits native fullscreen if active, never throws.
  - `openDialog(dialogId, dotNetRef)` / `closeDialog(dialogId)` — focus trap/restore helper for the
    inspector and fallback fullscreen overlay (same semantics as `boost-dialog.js`; may import
    that module or duplicate the small helper).
  - `detachResizer()` / `dispose()` — removes document/window listeners and pointer capture.
  - Pure exported functions `clampWidth(width, min, max)`, `presetForWidth(width)`,
    `widthForPreset(preset)` (or inline equivalents) so `web/test/design-studio.test.mjs` can
    import the shipped file via a data URL like `web/test/boost-dialog.test.mjs` and test clamping,
    preset classification and drag delta without jsdom.
- `web/src/app.css` — add the small `:fullscreen` rules for `.design-preview-stage` and
  `prefers-reduced-motion` guard; rebuild `src/AgentAtrium.Web/wwwroot/app.css` with
  `npm run build:css --prefix web` in the implementation task (no new npm dependency).
- No change to `App.razor` is required; the module is imported with
  `JS.InvokeAsync<IJSObjectReference>("import", "./js/design-studio.js")` from the page, matching
  the existing `board-teams.js` / `intake-paste.js` / `boost-dialog.js` pattern.

### 12.2 Component wiring

- `@inject IJSRuntime JS` and `@implements IAsyncDisposable` on `DesignStudioPage`.
- On `OnAfterRenderAsync(firstRender)`:
  1. import `./js/design-studio.js` into `_jsModule` (catch JS failures: page still works with
     Blazor keyboard resizing, presets, tabs and overlay fallback via no-JS click path: clicking
     fullscreen when module unavailable sets `Overlay` directly; resizer pointer drag simply does
     nothing, keyboard still works).
  2. call `attachResizer`/`init` with `handleId: "design-preview-resizer"`, `frameId:
     "design-preview-frame-shell"`, `stageId: "design-preview-stage"`, `readoutId:
     "design-preview-width"`, `dotNetRef` and constants 320/1920, initial width from component
     state. Pass a `DotNetObjectReference<DesignStudioPage>` created once and disposed with the
     page.
  3. if the returned `narrow` is true and `!_widthTouched`, call `SetPreviewWidth(390)` and mark
     `_widthTouched = false` (do not mark touched just because of auto-init; user resize sets
     touched).
  4. keep `design-variant-preview` and its `design-preview-resizer` child rendered in every
     preview state (available iframe or missing placeholder, per §6.3) and keyed by the active
     variant index so the resizer DOM node is stable across tab switches; attach once on first
     render and re-attach only if the element was recreated (for example after `LoadAsync` swaps
     the active variant), by checking an `_resizerAttached` flag or calling the idempotent
     `attachResizer` again in `OnAfterRenderAsync`.
- `[JSInvokable]` methods (must be public and match exact names):
  - `OnPreviewResizerCommittedAsync(int width)` — clamp, set state, return `Task.CompletedTask`.
  - `OnNativeFullscreenChangedAsync(bool active)` — update `_fullscreenMode` only when mode is
    `Native`.
- Fullscreen click handler `ToggleFullscreenAsync`:
  ```
  if (_fullscreenMode != None) { _fullscreenMode = None; await TryExitNativeAsync(); return; }
  if (_activeVariant is not available) return;
  var result = "overlay";
  try { result = await _jsModule.InvokeAsync<string>("enterFullscreen", "design-preview-stage", _dotNetRef); }
  catch { result = "overlay"; }
  _fullscreenMode = result == "native" ? Native : Overlay;
  ```
  After state change, call JS `openDialog("design-fullscreen-preview")` in overlay mode (or
  `FocusAsync` on close button + trap) to move focus to `design-fullscreen-close` and trap Tab;
  in native mode focus the close button (`ElementReference.FocusAsync`) and JS traps Tab inside
  the fullscreen stage root (or rely on focus handling in the same dialog helper with the stage
  id). On leaving fullscreen, call `closeDialog` to restore focus to the toggle.
- Inspector open/close handler calls `openDialog("design-inspector", ...)` / `closeDialog(...)` in
  `OnAfterRenderAsync` when `_inspectorOpen` changes, or uses Blazor `FocusAsync` on active panel
  tab; focus trap and Escape close are handled in JS calling back
  `[JSInvokable] OnDialogEscapeAsync(string dialogId)` or Blazor `@onkeydown` on the dialog.
  Escape may be handled in Blazor `@onkeydown` on the dialog root (keyboard testable) and focus
  trap/Escape-close both must work when JS is active; ensure only one path closes per keypress
  (idempotent state set is fine).
- Resizer keydown handler `OnResizerKeyDown(KeyboardEventArgs args)` runs entirely in C# and is
  unit-testable with `ComponentTestRenderer.DispatchEventAsync(..., "data-testid",
  "design-preview-resizer", "onkeydown", new KeyboardEventArgs { Key = "ArrowRight", ShiftKey = ... })`.
  It must call `SetPreviewWidth(next)` and mark `_widthTouched = true`.
- All other actions (tab click/keyboard, preset click, inspector toggle/close, panel tabs, scope
  switch, select, comment, revision, approve, reject, rebuild, live preview) are ordinary Blazor
  event handlers; no JS needed. `ComponentTestRenderer` tests can drive them by `data-testid`.
- Dispose: `await _jsModule?.InvokeVoidAsync("dispose")` inside try/catch (`JSDisconnectedException`,
  `TaskCanceledException` ignored), dispose `_jsModule` and `_dotNetRef`. Never let a disposed
  circuit throw from cleanup.

### 12.3 JS drag detail (normative errors/edge cases)

- Only one pointer drag at a time; ignore secondary buttons and additional pointers.
- If the active variant changes or the panel disappears mid-drag, JS cancels without committing.
- `pointermove` uses `requestAnimationFrame` coalescing if convenient; the final committed value
  is always computed from the last `clientX`.
- `preventDefault()` on `pointerdown` and on handled `keydown` only; do not block pinching/zooming
  or normal scrolling outside the handle (`touch-action: none` is only on the handle).
- `setPointerCapture` failures (for example pointer already released) must not throw out of the
  listener; fall back to committing on `pointerup`.
- The DOM updates from JS mirror exactly the Blazor render values (`width px`, readout copy with
  invariant integer, `aria-valuenow`, `aria-valuetext`, data attributes, preset `aria-pressed`) so
  the next render is visually identical.

## 13. Test matrix and acceptance checks

Implementation must update/add tests and `docs/TESTING.md` rows. The verify command from the task
(`dotnet build AgentAtrium.slnx && dotnet test AgentAtrium.slnx --no-build`) plus
`npm test --prefix web` must pass.

| Area | Required test evidence |
| --- | --- |
| Tabs | Component test: 3 current-round variants produce 3 `design-variant-tab-*` tabs with index/name/status; only one `design-variant-panel` and one iframe exist in the DOM; clicking tab 1 changes the panel variant id/src and leaves `_selectedVariantId` unchanged; keyboard Arrow/Home/End wraps, updates `aria-selected`/`tabindex` and focus. |
| Selection | `design-select` absent for members; in Review disabled approve until a variant is selected; selecting on tab 1 then switching to tab 2 keeps selection on variant 1 and the tab 1 `data-selected-for-approval="true"` + Decision summary; approved study shows badge and no select button. |
| Width presets/readout | Initial width 1280 px readout and `data-preset="desktop"`; clicking Phone/Tablet/Desktop sets 390/820/1280, inline frame `width:390px` etc., readout text and `aria-pressed`; custom width has no pressed preset. |
| Resizer keyboard | Dispatch `onkeydown` on `design-preview-resizer`: Arrow ±10, Shift+Arrow ±1, PageUp/Down ±100, Home 320, End 1920; clamping at both bounds; readout and `aria-valuenow`/`aria-valuetext` update; focus stays on handle. |
| Resizer JS | `web/test/design-studio.test.mjs` loads the shipped `design-studio.js` with a DOM stub and drives `pointerdown`/`pointermove`/`pointerup`: delta updates width/readout live, clamps 320/1920, Escape cancels and restores, commits `OnPreviewResizerCommittedAsync` once; `clampWidth`/`presetForWidth` edge cases. |
| Open in new window | Link exists only for available preview, href equals `/api/designs/{studyId}/variants/{variantId}/preview`, `target="_blank"`, `rel` contains `noopener noreferrer`; absent for missing preview. |
| Fullscreen fallback | Component test with a JS stub returning `"overlay"` (or missing JS): clicking `design-preview-fullscreen` renders `design-fullscreen-preview`, `role="dialog"`, `aria-modal="true"`, title `FullScreenTitle(name)`, autofocus close, same sandboxed iframe src, width readout preserved; Escape/close exits and focus returns. |
| Fullscreen native | JS unit test: `enterFullscreen` uses `requestFullscreen`, resolves `'native'`, `fullscreenchange` exit calls `OnNativeFullscreenChangedAsync(false)`; component test calling the JS-invokable updates `data-fullscreen="native"` and removes normal tabs/toolbar. |
| Inspector panels | Closed by default; toggle opens `design-inspector` with tabs Brief/Comments/Decision (`Live preview` only when enabled); member has no Decision tab; panel switches preserve hidden panels/state; close restores focus; Escape closes; hidden `hidden` attributes correct. |
| Comments | Variant scope posts to active variant id and persists; switching tabs shows each variant's comments/draft; study scope posts with null variant id; blank comment shows error and no service call; persisted reload reads rows; hidden scope not in DOM. |
| Decisions | Existing DS-14/DS-15/DS-18 tests updated to the drawer tabs: revision requires note/round limit disables; approve uses selected variant not merely viewed; reject confirm/cancel; member sees neither Decision tab nor select/approve/reject/revision. |
| Missing/rebuild | Not-rendered variant shows `design-variant-preview-missing[data-missing-reason="not_rendered"]` with `PreviewUnavailable`, no iframe/fullscreen/open-window/rebuild; missing artifact shows `missing_artifact` with `PreviewMissingTitle`/`PreviewMissingBody`, manager rebuild button, member notice; clicking rebuild disables/busy label then reload shows iframe + `RebuildPreviewSucceeded`; failure shows `RebuildPreviewFailed` and re-enables; non-manager service call is simulated as forbidden and shows error without leaking codes. |
| State persistence | Same service reload after comment preserves persisted comment and active variant/width/panel; new renderer resets width to 1280 (or 390 narrow after JS), inspector closed, no drafts; approved study defaults active to persisted selected variant. |
| Localization | `LocalizationCatalogTests`/rendering assert every new key exists in `DesignText` and is overridden in `CzechDesignText`; EN/CS copy matches §10.1. |
| Responsive/CSS | Render/contract test asserts `lg:h-dvh`, no `max-w-[1650px]` on workspace, drawer overlay classes (right drawer at lg, bottom sheet default), tab strip `overflow-x-auto`; browser check at 390 px and 1440 px confirms no document horizontal scroll, inspector opens as bottom sheet at 390 px, stage height fills at 1440 px. |
| Accessibility | Assert roles/attributes in rendered HTML: tablist/tab/tabpanel ids and `aria-controls`/`aria-labelledby`, slider `aria-valuemin/max/now/valuetext`, dialog `aria-modal`/`aria-labelledby`, `aria-expanded` toggle, aria-labels on icon/open-window/fullscreen/rebuild controls. |

## 14. Out of scope

- No page implementation in this docs task.
- No changes to the static preview endpoint/security headers, live preview container lifecycle,
  preview database, schema, migrations, auth or roles.
- No server-side persistence of UI tabs/viewport/fullscreen state, no URL query parameters for
  them, and no browser storage.
- No compare/grid side-by-side mode (the preview-first layout intentionally shows one variant at a
  time), no thumbnails, no pixel diff, no screenshots capture.
- No change to approval/revision/rejection business rules or knowledge capture; the recovery task
  owns the rebuild backend and availability probe.
