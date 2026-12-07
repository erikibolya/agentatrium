// Pure office-canvas geometry and state-ring contract. Kept free of PixiJS so the same slot
// rectangles, hit targets, ring descriptors and type scale can be tested with Node and used by
// web/src/office-pixel.ts. The contract is docs/OFFICE_LAYOUT.md sections 1, 4 and 5.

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

export type AgentStateName =
  | "Offline"
  | "Idle"
  | "Thinking"
  | "Working"
  | "WaitingForApproval"
  | "Error"
  | "Done";

// The implemented floor canvas. OFFICE_V2_SPEC's 1280x720 and UI_POLISH's 1600x900 are older
// measurements; docs/OFFICE_LAYOUT.md section 0 makes these the binding values for the floor.
export const DESIGN_WIDTH = 1440;
export const DESIGN_HEIGHT = 810;
export const PIXEL = 2;

export const DESK_WIDTH = 300;
export const DESK_HEIGHT = 108;
export const DESK_GAP = 45;
export const DESK_ROW_STEP = 110;
export const DESK_TOP = 430;
export const DESK_COLUMNS = 4;

export const PLAQUE_X = 8;
export const PLAQUE_Y = 64;
export const PLAQUE_WIDTH = 188;
export const PLAQUE_HEIGHT = 36;
export const CHIP_X = 204;
export const CHIP_Y = 68;
export const CHIP_WIDTH = 88;
export const CHIP_HEIGHT = 28;
export const CHARACTER_X = 114;
export const CHARACTER_Y = -58;
export const CHARACTER_WIDTH = 72;
export const CHARACTER_HEIGHT = 104;

export const BUBBLE_SELECTED_WIDTH = 330;
export const BUBBLE_NORMAL_WIDTH = 270;
export const BUBBLE_SELECTED_HEIGHT = 96;
export const BUBBLE_NORMAL_HEIGHT = 68;
export const BUBBLE_TAIL = 12;

// The approval desk is anchored to the bottom-right review nook. Its y is derived from the desk
// field, never hard-coded, so a third or fourth row pushes it down instead of drawing over it
// (docs/OFFICE_LAYOUT.md 3.1 and 7).
export const APPROVAL_X = 1080;
export const APPROVAL_WIDTH = 300;
export const APPROVAL_HEIGHT = 108;
export const APPROVAL_MIN_Y = 680;
export const APPROVAL_GAP = 32;
export const APPROVAL_BOTTOM_MARGIN = 130;

export const MEETING_ROOM: Rect = { x: 1040, y: 128, width: 400, height: 292 };

/** Bottom edge of the last desk row; 0 when the roster is empty. */
export function deskFieldBottom(count: number): number {
  const layout = deskLayout(count);
  if (layout.rows === 0) {
    return 0;
  }

  return layout.y + (layout.rows - 1) * DESK_ROW_STEP + DESK_HEIGHT;
}

/** The approval desk's y: 680 at six agents, then 32 px below the grown desk field. */
export function approvalY(count: number): number {
  return Math.max(APPROVAL_MIN_Y, deskFieldBottom(count) + APPROVAL_GAP);
}

/** The world height the camera must fit; 810 at six agents, taller as the desk field grows. */
export function worldHeight(count: number): number {
  return Math.max(DESIGN_HEIGHT, approvalY(count) + APPROVAL_BOTTOM_MARGIN);
}

export type DeskLayout = {
  x: number;
  y: number;
  columns: number;
  rows: number;
  totalWidth: number;
};

export type DeskSeat = {
  seat: number;
  row: number;
  column: number;
  x: number;
  y: number;
};

export function clamp(value: number, minimum: number, maximum: number): number {
  return Math.max(minimum, Math.min(maximum, value));
}

/** Generated four-column desk field; seats are row-major and only the agents that exist. */
export function deskLayout(count: number): DeskLayout {
  if (count <= 0) {
    return { x: 0, y: DESK_TOP, columns: 0, rows: 0, totalWidth: 0 };
  }

  const columns = Math.min(DESK_COLUMNS, count);
  const rows = Math.ceil(count / columns);
  const totalWidth = columns * DESK_WIDTH + (columns - 1) * DESK_GAP;

  return {
    x: (DESIGN_WIDTH - totalWidth) / 2,
    y: DESK_TOP,
    columns,
    rows,
    totalWidth
  };
}

export function deskSeatAt(seat: number, count: number): DeskSeat {
  const layout = deskLayout(count);
  if (layout.columns === 0 || seat < 0 || seat >= count) {
    return { seat, row: 0, column: 0, x: 0, y: DESK_TOP };
  }

  return {
    seat,
    row: Math.floor(seat / layout.columns),
    column: seat % layout.columns,
    x: layout.x + (seat % layout.columns) * (DESK_WIDTH + DESK_GAP),
    y: layout.y + Math.floor(seat / layout.columns) * DESK_ROW_STEP
  };
}

export function deskSeats(count: number): DeskSeat[] {
  return Array.from({ length: Math.max(0, count) }, (_, seat) => deskSeatAt(seat, count));
}

/** The full cell slot rectangle, before hit padding. */
export function deskSlotRectAt(x: number, y: number): Rect {
  return { x, y, width: DESK_WIDTH, height: DESK_HEIGHT };
}

/** Desk cell hit target. The cell starts at the row top, not above the character. */
export function deskHitRectAt(x: number, y: number): Rect {
  return { x: x - 8, y, width: DESK_WIDTH + 16, height: DESK_HEIGHT + 2 };
}

export function plaqueRectAt(x: number, y: number): Rect {
  return {
    x: x + PLAQUE_X,
    y: y + PLAQUE_Y,
    width: PLAQUE_WIDTH,
    height: PLAQUE_HEIGHT
  };
}

export function chipRectAt(x: number, y: number): Rect {
  return {
    x: x + CHIP_X,
    y: y + CHIP_Y,
    width: CHIP_WIDTH,
    height: CHIP_HEIGHT
  };
}

/** Head and upper body above the desk surface; the state and selection rings use this rect. */
export function characterRectAt(x: number, y: number): Rect {
  return {
    x: x + CHARACTER_X,
    y: y + CHARACTER_Y,
    width: CHARACTER_WIDTH,
    height: CHARACTER_HEIGHT
  };
}

export function isFirstDeskRow(y: number): boolean {
  return y < DESK_TOP + DESK_ROW_STEP;
}

/** Bubble body rect. The selected bubble carries the persisted task title only. */
export function bubbleRectAt(x: number, y: number, selected: boolean): Rect {
  const width = selected ? BUBBLE_SELECTED_WIDTH : BUBBLE_NORMAL_WIDTH;
  const height = selected ? BUBBLE_SELECTED_HEIGHT : BUBBLE_NORMAL_HEIGHT;
  const bubbleX = clamp(x + DESK_WIDTH / 2 - width / 2, 16, DESIGN_WIDTH - width - 16);
  const bubbleY = isFirstDeskRow(y)
    ? y - (selected ? 156 : 128)
    : y + DESK_HEIGHT + 8;

  return { x: bubbleX, y: bubbleY, width, height };
}

export function bubbleHitRectAt(x: number, y: number, selected: boolean): Rect {
  const body = bubbleRectAt(x, y, selected);
  return isFirstDeskRow(y)
    ? { ...body, height: body.height + BUBBLE_TAIL }
    : { ...body, y: body.y - BUBBLE_TAIL, height: body.height + BUBBLE_TAIL };
}

export function approvalRect(count = 0): Rect {
  return { x: APPROVAL_X, y: approvalY(count), width: APPROVAL_WIDTH, height: APPROVAL_HEIGHT };
}

export function approvalHitRect(count = 0): Rect {
  return { x: APPROVAL_X - 8, y: approvalY(count) - 8, width: APPROVAL_WIDTH + 16, height: APPROVAL_HEIGHT + 16 };
}

/**
 * The canvas counter paints a numeral only after a successful read. Before the first read the
 * exact copy is `Review gate — no read yet.`; a literal `0` beside it would invent a count.
 */
export function approvalCounterText(hasRead: boolean, count: number): string | null {
  return hasRead ? `${count}` : null;
}

export function intersects(left: Rect, right: Rect): boolean {
  return (
    left.x < right.x + right.width &&
    right.x < left.x + left.width &&
    left.y < right.y + right.height &&
    right.y < left.y + left.height
  );
}

export function pointInRect(rect: Rect, x: number, y: number): boolean {
  return x >= rect.x && x < rect.x + rect.width && y >= rect.y && y < rect.y + rect.height;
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

export function bubbleHitAreaAt(id: string, x: number, y: number, selected: boolean): HitArea {
  return { id, kind: "bubble", ...bubbleHitRectAt(x, y, selected) };
}

export function approvalHitArea(count = 0): HitArea {
  return { id: "approval", kind: "approval", ...approvalHitRect(count) };
}

export type OfficeDeskTarget = {
  id: string;
  seat: number;
};

/**
 * The layered target list for a roster. Register low-to-high: desk, character, plaque, chip,
 * selected bubble, approval. `hitTest` walks it backwards, so the plaque wins over a lower-row
 * character and the approval counter wins over anything behind it. The selected bubble is
 * suppressed when it would cover the approval desk.
 */
export function officeHitAreas(desks: ReadonlyArray<OfficeDeskTarget>, selectedId?: string | null): HitArea[] {
  const seats = deskSeats(desks.length);
  const hits: HitArea[] = [];
  const approval = approvalHitRect(desks.length);

  // Layer 4 (lowest): all desk cells. A lower-row cell never steals the upper row's plaque.
  desks.forEach((desk, index) => {
    const seat = seats[index];
    hits.push(deskHitAreaAt(desk.id, seat.x, seat.y));
  });

  // Layer 3: all characters. A lower-row character may overlap the upper desk cell.
  desks.forEach((desk, index) => {
    const seat = seats[index];
    hits.push(characterHitAreaAt(desk.id, seat.x, seat.y));
  });

  // Layer 2: plaques and chips across every row, so a name always wins over a character behind it.
  desks.forEach((desk, index) => {
    const seat = seats[index];
    hits.push(plaqueHitAreaAt(desk.id, seat.x, seat.y));
    hits.push(chipHitAreaAt(desk.id, seat.x, seat.y));
  });

  if (selectedId) {
    const index = desks.findIndex((desk) => desk.id === selectedId);
    if (index >= 0) {
      const seat = seats[index];
      const bubble = bubbleHitRectAt(seat.x, seat.y, true);
      if (!intersects(bubble, approval)) {
        hits.push(bubbleHitAreaAt(selectedId, seat.x, seat.y, true));
      }
    }
  }

  hits.push(approvalHitArea(desks.length));
  return hits;
}

/** Backwards scan over a layer-ordered target list. Rectangles are half-open. */
export function hitTest(hits: ReadonlyArray<HitArea>, x: number, y: number): HitArea | null {
  for (let index = hits.length - 1; index >= 0; index -= 1) {
    if (pointInRect(hits[index], x, y)) {
      return hits[index];
    }
  }

  return null;
}

export type Camera = {
  x: number;
  y: number;
  scale: number;
};

/** Camera fit used by the canvas. Matches the 24 px padding in fitCamera. */
export function fitScale(width: number, height: number, padding = 24, contentHeight = DESIGN_HEIGHT): number {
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
