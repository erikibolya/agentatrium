// Design Studio preview surface: pointer drag resizing, Fullscreen API bridge and the
// focus-trap dialog helper for the inspector drawer / in-page fullscreen fallback.
//
// The module is imported on demand by DesignStudioPage.razor. Pure width helpers are exported so
// web/test/design-studio.test.mjs can exercise the shipped file without a browser.

export const MIN_PREVIEW_WIDTH = 320;
export const MAX_PREVIEW_WIDTH = 1920;
export const PHONE_WIDTH = 390;
export const TABLET_WIDTH = 820;
export const DESKTOP_WIDTH = 1280;

export function clampWidth(width, min = MIN_PREVIEW_WIDTH, max = MAX_PREVIEW_WIDTH) {
  const numeric = Number(width);
  const value = Number.isFinite(numeric) ? Math.round(numeric) : min;
  const low = Math.min(min, max);
  const high = Math.max(min, max);
  return Math.min(high, Math.max(low, value));
}

export function presetForWidth(width) {
  const value = Number(width);
  if (value === PHONE_WIDTH) {
    return 'phone';
  }

  if (value === TABLET_WIDTH) {
    return 'tablet';
  }

  if (value === DESKTOP_WIDTH) {
    return 'desktop';
  }

  return 'custom';
}

export function widthForPreset(preset) {
  switch (preset) {
    case 'phone':
      return PHONE_WIDTH;
    case 'tablet':
      return TABLET_WIDTH;
    case 'desktop':
      return DESKTOP_WIDTH;
    default:
      return null;
  }
}

let attachment = null;
let activeDialog = null;
let fullscreenState = null;
let fullscreenListenerRegistered = false;
let keyPreventionTarget = null;

const RESIZER_KEYS = new Set([
  'ArrowRight',
  'ArrowLeft',
  'PageUp',
  'PageDown',
  'Home',
  'End'
]);

const TABLIST_KEYS = new Set([
  'ArrowRight',
  'ArrowLeft',
  'Home',
  'End',
  'Enter',
  ' ',
  'Space',
  'Spacebar'
]);

function matchesSelector(node, selector) {
  if (!node) {
    return false;
  }

  if (typeof node.matches === 'function') {
    return node.matches(selector);
  }

  if (selector === '#design-preview-resizer') {
    return node.id === 'design-preview-resizer';
  }

  const testIdSelector = selector.match(/^\[data-testid="([^"]+)"\]$/);
  if (testIdSelector) {
    return node.getAttribute?.('data-testid') === testIdSelector[1];
  }

  return false;
}

function targetMatches(target, selector) {
  if (!target || typeof target !== 'object') {
    return false;
  }

  if (typeof target.closest === 'function') {
    try {
      return Boolean(target.closest(selector));
    } catch {
      // Fall back to walking the parent chain below.
    }
  }

  let node = target;
  while (node) {
    if (matchesSelector(node, selector)) {
      return true;
    }

    node = node.parentElement ?? null;
  }

  return false;
}

function onKeyPrevention(event) {
  const key = event?.key;
  if (typeof key !== 'string' || !event.target) {
    return;
  }

  const target = event.target;
  if (targetMatches(target, '#design-preview-resizer') && RESIZER_KEYS.has(key)) {
    event.preventDefault?.();
    return;
  }

  if (TABLIST_KEYS.has(key)
    && (targetMatches(target, '[data-testid="design-variant-tabs"]')
      || targetMatches(target, '[data-testid="design-panel-tabs"]'))) {
    event.preventDefault?.();
  }
}

function attachKeyPrevention() {
  const doc = globalThis.document;
  if (!doc || typeof doc.addEventListener !== 'function' || keyPreventionTarget === doc) {
    return;
  }

  keyPreventionTarget = doc;
  doc.addEventListener('keydown', onKeyPrevention, true);
}

function detachKeyPrevention() {
  const doc = keyPreventionTarget;
  if (!doc) {
    return;
  }

  keyPreventionTarget = null;
  doc.removeEventListener?.('keydown', onKeyPrevention, true);
}

function presetElement(doc, presetIds, preset) {
  if (!doc || !presetIds) {
    return null;
  }

  let id = null;
  if (Array.isArray(presetIds)) {
    id = presetIds[preset] ?? null;
  } else if (typeof presetIds === 'object') {
    id = presetIds[preset] ?? null;
  }

  return id && typeof doc.getElementById === 'function' ? doc.getElementById(id) : null;
}

function setLiveText(element, text) {
  if (!element) {
    return;
  }

  // Blazor keeps a reference to the rendered text node. Assigning textContent replaces that
  // node, so a later Blazor render updates a detached node and leaves stale text visible.
  const child = element.firstChild;
  if (child && child.nodeType === 3 && element.childNodes?.length === 1) {
    child.nodeValue = text;
  } else {
    element.textContent = text;
  }
}

function restoreIframePointerEvents(state) {
  if (state?.iframe?.style) {
    state.iframe.style.pointerEvents = state.previousIframePointerEvents ?? '';
    state.iframe = null;
  }
}

function applyResizerWidth(state, width) {
  const doc = globalThis.document;
  const viewport = presetForWidth(width);
  if (state.frame) {
    if (state.frame.style) {
      state.frame.style.width = `${width}px`;
    }

    state.frame.setAttribute?.('data-preview-width', String(width));
    state.frame.setAttribute?.('data-viewport', viewport);
  }

  if (state.readout) {
    setLiveText(state.readout, `${width} px`);
    state.readout.setAttribute?.('data-width', String(width));
  }

  if (state.handle) {
    state.handle.setAttribute?.('data-width', String(width));
    state.handle.setAttribute?.('data-preview-width', String(width));
    state.handle.setAttribute?.('data-preset', viewport);
    state.handle.setAttribute?.('aria-valuenow', String(width));
    state.handle.setAttribute?.('aria-valuetext', `${width} px`);
  }

  if (state.stage) {
    state.stage.setAttribute?.('data-preview-width', String(width));
    state.stage.setAttribute?.('data-viewport', viewport);
  }

  const panel = doc?.querySelector?.('[data-testid="design-variant-panel"]');
  if (panel) {
    panel.setAttribute?.('data-preview-width', String(width));
    panel.setAttribute?.('data-viewport', viewport);
  }

  const page = doc?.querySelector?.('[data-testid="design-studio-page"]');
  if (page) {
    page.setAttribute?.('data-preview-width', String(width));
    page.setAttribute?.('data-viewport', viewport);
  }

  for (const preset of ['phone', 'tablet', 'desktop']) {
    const button = presetElement(doc, state.presetIds, preset);
    if (button) {
      button.setAttribute?.('aria-pressed', preset === viewport ? 'true' : 'false');
    }
  }
}

function releaseCapture(state) {
  if (!state || state.pointerId === undefined) {
    return;
  }

  try {
    state.handle?.releasePointerCapture?.(state.pointerId);
  } catch {
    // The pointer may already have been released by the browser.
  }
}

function stopListening(state) {
  if (!state) {
    return;
  }

  const handle = state.handle;
  handle?.removeEventListener?.('pointerdown', state.onPointerDown);
  handle?.removeEventListener?.('pointermove', state.onPointerMove);
  handle?.removeEventListener?.('pointerup', state.onPointerUp);
  handle?.removeEventListener?.('pointercancel', state.onPointerCancel);
  handle?.removeEventListener?.('lostpointercapture', state.onLostCapture);

  const doc = globalThis.document;
  doc?.removeEventListener?.('keydown', state.onKeyDown, true);
}

function cancelDrag(state) {
  if (!state) {
    return;
  }

  state.dragging = false;
  state.handle?.classList?.remove?.('is-dragging');
  restoreIframePointerEvents(state);
  releaseCapture(state);
}

function commitOnce(state, finalWidth) {
  if (!state || state.committed) {
    return;
  }

  state.committed = true;
  const dotNetRef = state.dotNetRef;
  if (!dotNetRef || typeof dotNetRef.invokeMethodAsync !== 'function') {
    return;
  }

  try {
    const result = dotNetRef.invokeMethodAsync('OnPreviewResizerCommittedAsync', finalWidth);
    if (result && typeof result.catch === 'function') {
      result.catch(() => {});
    }
  } catch {
    // The circuit or the handle is gone; the live DOM state stays until the next render.
  }
}

function finishDrag(state, commit) {
  if (!state || !state.dragging) {
    return;
  }

  const finalWidth = state.width;
  state.dragging = false;
  state.handle?.classList?.remove?.('is-dragging');
  restoreIframePointerEvents(state);
  releaseCapture(state);

  if (commit) {
    commitOnce(state, finalWidth);
  }
}

function attachHandle(state) {
  const handle = state.handle;
  if (!handle || typeof handle.addEventListener !== 'function') {
    return;
  }

  state.onPointerDown = (event) => {
    if (!attachment || attachment !== state) {
      return;
    }

    if (state.dragging) {
      return;
    }

    if (event.isPrimary === false || (event.button !== undefined && event.button !== 0)) {
      return;
    }

    const doc = globalThis.document;
    if (state.frame && doc?.getElementById && doc.getElementById(state.frameId) !== state.frame) {
      return;
    }

    state.dragging = true;
    state.committed = false;
    state.pointerId = event.pointerId;
    state.startX = Number(event.clientX) || 0;
    state.startWidth = state.width;
    state.lastWidth = state.width;

    // The pointer can cross the sandboxed preview iframe while dragging; keep move events flowing
    // to the handle by disabling hit-testing on the iframe until the drag ends.
    const iframe = state.frame?.querySelector?.('iframe') ?? null;
    state.iframe = iframe;
    state.previousIframePointerEvents = iframe?.style?.pointerEvents ?? '';
    if (iframe?.style) {
      iframe.style.pointerEvents = 'none';
    }

    try {
      handle.setPointerCapture?.(event.pointerId);
    } catch {
      // setPointerCapture can fail when the pointer was already released; pointerup still commits.
    }

    event.preventDefault?.();
    handle.classList?.add?.('is-dragging');
  };

  state.onPointerMove = (event) => {
    if (!state.dragging || (attachment && attachment !== state)) {
      return;
    }

    if (state.pointerId !== undefined
      && event.pointerId !== undefined
      && event.pointerId !== state.pointerId) {
      return;
    }

    const doc = globalThis.document;
    if (state.frame && doc?.getElementById && doc.getElementById(state.frameId) !== state.frame) {
      cancelDrag(state);
      return;
    }

    const delta = (Number(event.clientX) || 0) - state.startX;
    const candidate = clampWidth(Math.round(state.startWidth + delta), state.min, state.max);
    state.width = candidate;
    state.lastWidth = candidate;
    applyResizerWidth(state, candidate);
  };

  state.onPointerUp = () => finishDrag(state, true);
  state.onPointerCancel = () => finishDrag(state, true);
  state.onLostCapture = () => finishDrag(state, true);

  state.onKeyDown = (event) => {
    if (!state.dragging || event.key !== 'Escape') {
      return;
    }

    event.preventDefault?.();
    const restored = state.startWidth;
    state.width = restored;
    applyResizerWidth(state, restored);
    cancelDrag(state);
  };

  handle.addEventListener('pointerdown', state.onPointerDown);
  handle.addEventListener('pointermove', state.onPointerMove);
  handle.addEventListener('pointerup', state.onPointerUp);
  handle.addEventListener('pointercancel', state.onPointerCancel);
  handle.addEventListener('lostpointercapture', state.onLostCapture);
  globalThis.document?.addEventListener?.('keydown', state.onKeyDown, true);
}

/** Attach the pointer resizer to the active frame and return the narrow-viewport hint. */
export function attachResizer(options = {}) {
  detachResizer();
  const doc = globalThis.document;
  const narrow = typeof globalThis.window?.matchMedia === 'function'
    ? Boolean(globalThis.window.matchMedia('(max-width: 767px)').matches)
    : false;

  const handle = options.handleId && doc?.getElementById
    ? doc.getElementById(options.handleId)
    : null;
  if (!handle) {
    return { narrow };
  }

  const min = Number.isFinite(Number(options.min)) ? Number(options.min) : MIN_PREVIEW_WIDTH;
  const max = Number.isFinite(Number(options.max)) ? Number(options.max) : MAX_PREVIEW_WIDTH;
  const initialWidth = clampWidth(options.initialWidth ?? DESKTOP_WIDTH, min, max);
  const state = {
    min,
    max,
    width: initialWidth,
    lastWidth: initialWidth,
    frameId: options.frameId,
    handle,
    frame: options.frameId ? doc.getElementById(options.frameId) : null,
    stage: options.stageId ? doc.getElementById(options.stageId) : null,
    readout: options.readoutId ? doc.getElementById(options.readoutId) : null,
    presetIds: options.presetIds,
    dotNetRef: options.dotNetRef,
    dragging: false,
    committed: false,
    pointerId: undefined,
    startX: 0,
    startWidth: initialWidth
  };
  attachment = state;
  attachHandle(state);
  attachKeyPrevention();
  return { narrow };
}

/** Alias matching the page's init naming. */
export function init(options = {}) {
  return attachResizer(options);
}

export function detachResizer() {
  detachKeyPrevention();
  if (!attachment) {
    return;
  }

  const state = attachment;
  cancelDrag(state);
  stopListening(state);
  attachment = null;
}

function handleFullscreenChange() {
  if (!fullscreenState) {
    return;
  }

  const doc = globalThis.document;
  if (doc && doc.fullscreenElement === fullscreenState.stage) {
    return;
  }

  const dotNetRef = fullscreenState.dotNetRef;
  fullscreenState = null;
  try {
    const result = dotNetRef?.invokeMethodAsync?.('OnNativeFullscreenChangedAsync', false);
    if (result && typeof result.catch === 'function') {
      result.catch(() => {});
    }
  } catch {
    // The circuit is gone; the browser already left fullscreen.
  }
}

/** Try the native Fullscreen API on the stage; resolve 'native' or 'overlay' and never throw. */
export async function enterFullscreen(stageElementId, dotNetRef) {
  const doc = globalThis.document;
  const stage = doc?.getElementById ? doc.getElementById(stageElementId) : null;
  if (!stage || doc.fullscreenEnabled !== true || typeof stage.requestFullscreen !== 'function') {
    return 'overlay';
  }

  try {
    try {
      await stage.requestFullscreen({ navigationUI: 'hide' });
    } catch (error) {
      if (error instanceof TypeError) {
        await stage.requestFullscreen();
      } else {
        throw error;
      }
    }
  } catch {
    return 'overlay';
  }

  fullscreenState = { stage, dotNetRef };
  if (!fullscreenListenerRegistered && typeof doc.addEventListener === 'function') {
    doc.addEventListener('fullscreenchange', handleFullscreenChange);
    fullscreenListenerRegistered = true;
  }

  return 'native';
}

export async function exitFullscreen() {
  const doc = globalThis.document;
  try {
    if (doc?.fullscreenElement && typeof doc.exitFullscreen === 'function') {
      await doc.exitFullscreen();
    }
  } catch {
    // Exiting fullscreen when the element already left is a no-op.
  }
}

const FOCUSABLE = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])'
].join(',');

function focusableItems(dialog) {
  if (!dialog || typeof dialog.querySelectorAll !== 'function') {
    return [];
  }

  return Array.from(dialog.querySelectorAll(FOCUSABLE)).filter((element) => {
    if (element.hidden || element.getAttribute?.('aria-hidden') === 'true') {
      return false;
    }

    if (element.offsetParent === null && element.getClientRects?.().length === 0) {
      return false;
    }

    return true;
  });
}

function dialogKeyDown(event) {
  if (!activeDialog) {
    return;
  }

  const { dialog, dotNetRef, dialogId } = activeDialog;
  if (event.key === 'Escape') {
    try {
      const result = dotNetRef?.invokeMethodAsync?.('OnDialogEscapeAsync', dialogId);
      if (result && typeof result.catch === 'function') {
        result.catch(() => {});
      }
    } catch {
      // Closing is idempotent; the Blazor key handler is the fallback.
    }

    return;
  }

  if (event.key !== 'Tab') {
    return;
  }

  const items = focusableItems(dialog);
  if (items.length === 0) {
    event.preventDefault?.();
    dialog.focus?.();
    return;
  }

  const first = items[0];
  const last = items[items.length - 1];
  const doc = globalThis.document;
  const current = doc?.activeElement;

  if (event.shiftKey && (current === first || current === dialog)) {
    event.preventDefault?.();
    last.focus?.();
  } else if (!event.shiftKey && current === last) {
    event.preventDefault?.();
    first.focus?.();
  }
}

/** Trap Tab inside `dialogId` and focus its autofocus/active-tab target. */
export function openDialog(dialogId, dotNetRef) {
  const doc = globalThis.document;
  const dialog = dialogId && doc?.getElementById ? doc.getElementById(dialogId) : null;
  if (!dialog) {
    return;
  }

  if (activeDialog) {
    closeDialog(activeDialog.dialogId);
  }

  activeDialog = {
    dialogId,
    dialog,
    dotNetRef,
    previous: doc.activeElement && typeof doc.activeElement.focus === 'function'
      ? doc.activeElement
      : null
  };

  doc.addEventListener?.('keydown', dialogKeyDown, true);
  const target = dialog.querySelector?.('[autofocus]')
    ?? dialog.querySelector?.('[role="tab"][aria-selected="true"]')
    ?? dialog;
  try {
    target?.focus?.();
  } catch {
    // A non-focusable dialog root is harmless; Tab trapping still applies.
  }
}

export function closeDialog(dialogId) {
  if (!activeDialog) {
    return;
  }

  if (dialogId && activeDialog.dialogId !== dialogId) {
    return;
  }

  const { previous } = activeDialog;
  activeDialog = null;
  globalThis.document?.removeEventListener?.('keydown', dialogKeyDown, true);
  try {
    if (previous && typeof previous.focus === 'function'
      && globalThis.document?.contains?.(previous) !== false) {
      previous.focus();
    }
  } catch {
    // The opener was removed with the previous render.
  }
}

/** Focus an element by id; used after keyboard activation of aria tabs. */
export function focusElement(elementId) {
  const doc = globalThis.document;
  const element = elementId && doc?.getElementById ? doc.getElementById(elementId) : null;
  try {
    element?.focus?.();
  } catch {
    // Focus is best effort when the element was removed by a render.
  }
}

export function dispose() {
  detachResizer();
  closeDialog();
  const doc = globalThis.document;
  if (fullscreenListenerRegistered) {
    doc?.removeEventListener?.('fullscreenchange', handleFullscreenChange);
    fullscreenListenerRegistered = false;
  }

  fullscreenState = null;
  try {
    const result = exitFullscreen();
    if (result && typeof result.catch === 'function') {
      result.catch(() => {});
    }
  } catch {
    // Best effort on a closing circuit.
  }
}
