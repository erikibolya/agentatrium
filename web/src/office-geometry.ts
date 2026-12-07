/**
 * Pure office-canvas geometry for the shipped 1440 x 810 scene.
 *
 * `web/src/office-pixel.ts` imports these constants and functions directly, so the Node test in
 * `web/test/office-geometry.test.mjs` exercises the layout that is actually drawn. Keep this file
 * free of PixiJS and DOM access.
 */

export type Rect = {
  x: number;
  y: number;
  width: number;
  height: number;
};

export type HitKind = "desk" | "plaque" | "chip" | "character" | "bubble" | "approval";

export type HitArea = Rect & {
  id: string;
  kind: HitKind;
};

/** The design canvas that `fitCamera` fits into the host element. */
export const DESIGN_WIDTH = 1440;
export const DESIGN_HEIGHT = 810;

/** Graphics positions snap to this grid; the scene renders with `antialias: false`. */
export const PIXEL = 2;

/** A desk pod: the desk sprite, chair, character, plaque and state chip. */
export const DESK_WIDTH = 300;
export const DESK_HEIGHT = 108;
export const DESK_GAP = 45;
export const DESK_TOP = 430;
export const MAX_COLUMNS = 4;

/**
 * One row is 200 px tall so the next row's character, marker and hit box stay clear of the row
 * above. The old 110 px step put a second-row head inside the first-row plaque and selection ring.
 */
export const DESK_ROW_STEP = 200;

/** Character sheet cell (32 x 48) drawn at 2x, anchored bottom-centre at (x + 150, y + 42). */
export const CHARACTER_CELL_WIDTH = 32;
export const CHARACTER_CELL_HEIGHT = 48;
export const CHARACTER_SCALE = 2;
export const CHARACTER_CENTER_X = 150;
export const CHARACTER_BASE_Y = 42;
export const CHARACTER_WIDTH = CHARACTER_CELL_WIDTH * CHARACTER_SCALE;
export const CHARACTER_HEIGHT = CHARACTER_CELL_HEIGHT * CHARACTER_SCALE;

/** Plaque and selection chrome offsets, relative to the pod origin. */
export const PLAQUE_LEFT_OFFSET = 8;
export const PLAQUE_TOP_OFFSET = 64;
export const PLAQUE_WIDTH = 188;
export const PLAQUE_HEIGHT = 36;
export const SELECTION_TOP_OFFSET = 64;
export const SELECTION_HEIGHT = DESK_HEIGHT + 70;
export const SELECTION_SIDE_INSET = 8;

/**
 * The hit box reaches 80 px above the pod origin (marker and ring) and ends on the pod shadow,
 * exactly one row tall. Two rows can therefore never share a click.
 */
export const DESK_HIT_TOP_OFFSET = 80;
export const DESK_HIT_HEIGHT = DESK_ROW_STEP;
export const DESK_HIT_SIDE_INSET = 8;

export type DeskLayout = {
  columns: number;
  rows: number;
  count: number;
  top: number;
};

export function clamp(value: number, minimum: number, maximum: number): number {
  return Math.max(minimum, Math.min(maximum, value));
}

export function deskLayout(count: number): DeskLayout {
  if (count <= 0) {
    return { columns: 0, rows: 0, count: 0, top: DESK_TOP };
  }

  const columns = Math.min(MAX_COLUMNS, count);
  return {
    columns,
    rows: Math.ceil(count / columns),
    count,
    top: DESK_TOP
  };
}

/** Desks in a row. The last row is short at the end of the roster, so it is centred, not padded. */
export function desksInRow(layout: DeskLayout, row: number): number {
  return clamp(layout.count - row * layout.columns, 0, layout.columns);
}

export function deskPosition(layout: DeskLayout, seat: number): { x: number; y: number } {
  if (layout.columns <= 0 || seat < 0 || seat >= layout.count) {
    return { x: 0, y: layout.top };
  }

  const row = Math.floor(seat / layout.columns);
  const column = seat % layout.columns;
  const inRow = desksInRow(layout, row);
  const rowWidth = inRow * DESK_WIDTH + Math.max(0, inRow - 1) * DESK_GAP;
  const rowLeft = (DESIGN_WIDTH - rowWidth) / 2;

  return {
    x: Math.round(rowLeft + column * (DESK_WIDTH + DESK_GAP)),
    y: layout.top + row * DESK_ROW_STEP
  };
}

export function deskRectAt(x: number, y: number): Rect {
  return { x, y, width: DESK_WIDTH, height: DESK_HEIGHT };
}

export function plaqueRectAt(x: number, y: number): Rect {
  return {
    x: x + PLAQUE_LEFT_OFFSET,
    y: y + PLAQUE_TOP_OFFSET,
    width: PLAQUE_WIDTH,
    height: PLAQUE_HEIGHT
  };
}

/** The drawn character box: 64 x 96 with its feet at (x + 150, y + 42). */
export function characterRectAt(x: number, y: number): Rect {
  return {
    x: x + CHARACTER_CENTER_X - CHARACTER_WIDTH / 2,
    y: y + CHARACTER_BASE_Y - CHARACTER_HEIGHT,
    width: CHARACTER_WIDTH,
    height: CHARACTER_HEIGHT
  };
}

/** The selection ring around one pod, including its marker. */
export function selectionRectAt(x: number, y: number): Rect {
  return {
    x: x - SELECTION_SIDE_INSET,
    y: y - SELECTION_TOP_OFFSET,
    width: DESK_WIDTH + SELECTION_SIDE_INSET * 2,
    height: SELECTION_HEIGHT
  };
}

/** Row-clamped desk hit box: one row tall, from the ring to the pod shadow. */
export function deskHitRectAt(x: number, y: number): Rect {
  return {
    x: x - DESK_HIT_SIDE_INSET,
    y: y - DESK_HIT_TOP_OFFSET,
    width: DESK_WIDTH + DESK_HIT_SIDE_INSET * 2,
    height: DESK_HIT_HEIGHT
  };
}

export function deskHitAreaAt(id: string, x: number, y: number): HitArea {
  return { id, kind: "desk", ...deskHitRectAt(x, y) };
}

export function plaqueHitAreaAt(id: string, x: number, y: number): HitArea {
  return { id, kind: "plaque", ...plaqueRectAt(x, y) };
}

export function chipHitAreaAt(id: string, x: number, y: number): HitArea {
  return { id, kind: "chip", ...chipRectAt(x, y) };
}

export function characterHitAreaAt(id: string, x: number, y: number): HitArea {
  return { id, kind: "character", ...characterRectAt(x, y) };
}

export function hitTest(hits: ReadonlyArray<HitArea>, x: number, y: number): HitArea | null {
  for (let index = hits.length - 1; index >= 0; index -= 1) {
    if (pointInRect(hits[index], x, y)) {
      return hits[index];
    }
  }

  return null;
}

/** Camera fit used by `fitCamera`; the padding must match the canvas. */
export function fitScale(width: number, height: number, padding = 24): number {
  return Math.max(
    0.12,
    Math.min((width - padding * 2) / DESIGN_WIDTH, (height - padding * 2) / contentHeight)
  );
}

export function centeredCamera(
  width: number,
  height: number,
  padding = 24,
  contentHeight = DESIGN_HEIGHT
): Camera {
  const scale = fitScale(width, height, padding, contentHeight);
  return {
    x: (width - DESIGN_WIDTH * scale) / 2,
    y: (height - contentHeight * scale) / 2,
    scale
  };
}

export function screenToWorld(camera: Camera, x: number, y: number): { x: number; y: number } {
  return { x: (x - camera.x) / camera.scale, y: (y - camera.y) / camera.scale };
}

export function worldToScreen(camera: Camera, x: number, y: number): { x: number; y: number } {
  return { x: x * camera.scale + camera.x, y: y * camera.scale + camera.y };
}

export function effectiveFontSize(designSize: number, scale: number): number {
  return Math.round(designSize * scale * 10) / 10;
}

export type RingShape = "dashed" | "solid" | "double";
export type RingPulse = "none" | "waiting" | "error" | "done";

export type StateRing = {
  state: AgentStateName;
  color: string;
  /** Resting outer alpha; kept as the short name used by the chip documentation. */
  alpha: number;
  /** Outer stroke width; kept as the short name used by the chip documentation. */
  width: number;
  shape: RingShape;
  pulse: RingPulse;
  label: string;
  glyph: string;
  outerWidth: number;
  outerAlpha: number;
  innerWidth: number;
  innerAlpha: number;
  /** Staggered dots above the head (Thinking); 0 when the ring has none. */
  dots: number;
  /** Pulse period in seconds for WaitingForApproval; 0 when steady. */
  pulseSeconds: number;
  /** One entry flash in milliseconds (Error); 0 when there is none. */
  flashMs: number;
  /** One check-draw in milliseconds (Done); 0 when there is none. */
  checkMs: number;
};

// docs/OFFICE_LAYOUT.md section 4.2. Thinking is violet on the floor; the chip label and glyph
// always carry the state so a greyscale or colour-blind view stays unambiguous.
export const STATE_RINGS: Record<AgentStateName, StateRing> = {
  Offline: { state: "Offline", color: "#64748b", alpha: 0.55, width: 2, shape: "dashed", pulse: "none", label: "OFFLINE", glyph: "-", outerWidth: 2, outerAlpha: 0.55, innerWidth: 0, innerAlpha: 0, dots: 0, pulseSeconds: 0, flashMs: 0, checkMs: 0 },
  Idle: { state: "Idle", color: "#94a3b8", alpha: 0.4, width: 2, shape: "solid", pulse: "none", label: "IDLE", glyph: "z", outerWidth: 2, outerAlpha: 0.4, innerWidth: 0, innerAlpha: 0, dots: 0, pulseSeconds: 0, flashMs: 0, checkMs: 0 },
  Thinking: { state: "Thinking", color: "#a78bfa", alpha: 0.85, width: 2, shape: "solid", pulse: "none", label: "THINKING", glyph: "?", outerWidth: 2, outerAlpha: 0.85, innerWidth: 0, innerAlpha: 0, dots: 3, pulseSeconds: 0, flashMs: 0, checkMs: 0 },
  Working: { state: "Working", color: "#b8f36b", alpha: 0.9, width: 2, shape: "solid", pulse: "none", label: "WORKING", glyph: ">", outerWidth: 2, outerAlpha: 0.9, innerWidth: 0, innerAlpha: 0, dots: 0, pulseSeconds: 0, flashMs: 0, checkMs: 0 },
  WaitingForApproval: { state: "WaitingForApproval", color: "#fbbf24", alpha: 0.75, width: 2, shape: "double", pulse: "waiting", label: "NEEDS YOU", glyph: "!", outerWidth: 2, outerAlpha: 0.75, innerWidth: 1, innerAlpha: 0.75, dots: 0, pulseSeconds: 2, flashMs: 0, checkMs: 0 },
  Error: { state: "Error", color: "#f87171", alpha: 0.5, width: 1, shape: "double", pulse: "error", label: "ERROR", glyph: "x", outerWidth: 1, outerAlpha: 0.5, innerWidth: 2, innerAlpha: 0.9, dots: 0, pulseSeconds: 0, flashMs: 300, checkMs: 0 },
  Done: { state: "Done", color: "#34d399", alpha: 0.9, width: 2, shape: "solid", pulse: "done", label: "DONE", glyph: "+", outerWidth: 2, outerAlpha: 0.9, innerWidth: 0, innerAlpha: 0, dots: 0, pulseSeconds: 0, flashMs: 0, checkMs: 400 }
};

export const RING_ORDER: AgentStateName[] = [
  "Offline",
  "Idle",
  "Thinking",
  "Working",
  "WaitingForApproval",
  "Error",
  "Done"
];

/** Unknown or unparseable states fall back to Offline, never Working. */
export function ringFor(state: string): StateRing {
  return STATE_RINGS[state as AgentStateName] ?? STATE_RINGS.Offline;
}

export type SelectionRing = {
  color: string;
  deskWidth: number;
  characterWidth: number;
  pulseSeconds: number;
  alphaLow: number;
  alphaHigh: number;
  reducedAlpha: number;
  marker: Rect;
};

export const SELECTION_RING: SelectionRing = {
  color: "#b8f36b",
  deskWidth: 3,
  characterWidth: 2,
  pulseSeconds: 1.257,
  alphaLow: 0.45,
  alphaHigh: 0.95,
  reducedAlpha: 0.9,
  marker: { x: 140, y: -76, width: 20, height: 4 }
};

/**
 * One-shot entry progress for the Error flash and the Done check. 0 at entry, 1 when the motion
 * has finished (and immediately 1 for "no duration"/reduced motion). The renderer uses this so the
 * documented 300 ms flash and 400 ms check are the same contract the tests pin.
 */
export function oneShotProgress(durationMs: number, elapsedMs: number): number {
  if (durationMs <= 0) {
    return 1;
  }

  return Math.max(0, Math.min(1, elapsedMs / durationMs));
}

/** The WaitingForApproval ring's breathing alpha: 0.55 at rest, 0.95 at the peak. */
export function waitingPulseAlpha(seconds: number, periodSeconds: number): number {
  const period = periodSeconds > 0 ? periodSeconds : 2;
  return 0.55 + (Math.sin((seconds / period) * Math.PI * 2 - Math.PI / 2) + 1) * 0.2;
}

/** PixiJS 8 fill style. fill(color, alpha) silently ignores the alpha argument. */
export function fillStyle(color: string, alpha = 1): { color: string; alpha: number } {
  return { color, alpha };
}

/** Pixel-level blend check for translucent pod rugs, walkways and bubble shadows. */
export function blendOver(foreground: string, alpha: number, background: string): string {
  const foregroundRgb = parseHex(foreground);
  const backgroundRgb = parseHex(background);
  const channel = (index: number): string =>
    Math.round(foregroundRgb[index] * alpha + backgroundRgb[index] * (1 - alpha))
      .toString(16)
      .padStart(2, "0");
  return `#${channel(0)}${channel(1)}${channel(2)}`;
}

function parseHex(value: string): [number, number, number] {
  const normalized = value.replace("#", "");
  if (normalized.length !== 6) {
    throw new Error(`Expected a 6-digit hex color, got ${value}`);
  }

  return [
    Number.parseInt(normalized.slice(0, 2), 16),
    Number.parseInt(normalized.slice(2, 4), 16),
    Number.parseInt(normalized.slice(4, 6), 16)
  ];
}
