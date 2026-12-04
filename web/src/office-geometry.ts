// Pure office-canvas geometry. Kept free of PixiJS so the same hit regions, bubble rects and
// effective type scale can be tested with Node and used by web/src/office-pixel.ts.

export type Rect = {
  x: number;
  y: number;
  width: number;
  height: number;
};

export type HitArea = Rect & {
  id: string;
};

export const DESIGN_WIDTH = 1600;
export const DESIGN_HEIGHT = 900;
export const PIXEL = 4;
export const DESK_COUNT = 8;
export const DESK_WIDTH = 268;
export const DESK_HEIGHT = 112;
export const DESK_POSITIONS: ReadonlyArray<{ x: number; y: number }> = [
  { x: 72, y: 500 },
  { x: 392, y: 500 },
  { x: 72, y: 680 },
  { x: 392, y: 680 },
  { x: 984, y: 500 },
  { x: 1304, y: 500 },
  { x: 984, y: 680 },
  { x: 1304, y: 680 }
];

// The row gap is 68 px: the second-row character starts at y - 54 = 626, while the first-row
// plaque ends at y + DESK_HEIGHT - 8 = 604. Names stay uncovered.
export const ROW_MIDPOINT = 646;
export const PLAQUE_HEIGHT = 30;
export const PLAQUE_BOTTOM_OFFSET = 38;
export const CHARACTER_TOP_OFFSET = 54;
export const CHARACTER_HEIGHT = 52;

export const SELECTED_BUBBLE_WIDTH = 330;
export const NORMAL_BUBBLE_WIDTH = 270;
export const SELECTED_BUBBLE_HEIGHT = 96;
export const NORMAL_BUBBLE_HEIGHT = 68;
export const BUBBLE_TOP_OFFSET_SELECTED = 156;
export const BUBBLE_TOP_OFFSET_NORMAL = 128;
export const BUBBLE_TAIL = 12;
export const BUBBLE_ROW_GAP = 8;

export function clamp(value: number, minimum: number, maximum: number): number {
  return Math.max(minimum, Math.min(maximum, value));
}

export function deskRectAt(x: number, y: number): Rect {
  return { x, y, width: DESK_WIDTH, height: DESK_HEIGHT };
}

/** Desk hit region, clamped to its row so a top-row click can never fall into the row below. */
export function deskHitRectAt(x: number, y: number): Rect {
  const topRow = y < 600;
  const top = topRow ? y - CHARACTER_TOP_OFFSET : ROW_MIDPOINT;
  const bottom = topRow ? ROW_MIDPOINT : y + DESK_HEIGHT + BUBBLE_ROW_GAP;
  return { x: x - 16, y: top, width: DESK_WIDTH + 32, height: bottom - top };
}

/** Bubble body rect. The tail is included in the hit rect, not in the drawn body. */
export function bubbleRectAt(x: number, y: number, selected: boolean): Rect {
  const secondRow = y >= 600;
  const width = selected ? SELECTED_BUBBLE_WIDTH : NORMAL_BUBBLE_WIDTH;
  const height = selected ? SELECTED_BUBBLE_HEIGHT : NORMAL_BUBBLE_HEIGHT;
  const bubbleX = clamp(x + DESK_WIDTH / 2 - width / 2, 16, DESIGN_WIDTH - width - 16);
  const bubbleY = secondRow
    ? y + DESK_HEIGHT + BUBBLE_ROW_GAP
    : selected
      ? y - BUBBLE_TOP_OFFSET_SELECTED
      : y - BUBBLE_TOP_OFFSET_NORMAL;
  return { x: bubbleX, y: bubbleY, width, height };
}

export function bubbleHitRectAt(x: number, y: number, selected: boolean): Rect {
  const body = bubbleRectAt(x, y, selected);
  const secondRow = y >= 600;
  return secondRow
    ? { ...body, y: body.y - BUBBLE_TAIL, height: body.height + BUBBLE_TAIL }
    : { ...body, height: body.height + BUBBLE_TAIL };
}

export function plaqueRectAt(x: number, y: number): Rect {
  return {
    x: x + 6,
    y: y + DESK_HEIGHT - PLAQUE_BOTTOM_OFFSET,
    width: DESK_WIDTH - 12,
    height: PLAQUE_HEIGHT
  };
}

/** Head and upper body above the desk surface. Tests use it to prove rows do not overlap names. */
export function characterRectAt(x: number, y: number): Rect {
  return {
    x: x + 92 - 22,
    y: y - CHARACTER_TOP_OFFSET,
    width: 44,
    height: CHARACTER_HEIGHT
  };
}

export function deskHitAreaAt(id: string, x: number, y: number): HitArea {
  return { id, ...deskHitRectAt(x, y) };
}

export function bubbleHitAreaAt(id: string, x: number, y: number, selected: boolean): HitArea {
  return { id, ...bubbleHitRectAt(x, y, selected) };
}

export function hitTest(hits: ReadonlyArray<HitArea>, x: number, y: number): HitArea | null {
  for (let index = hits.length - 1; index >= 0; index -= 1) {
    const hit = hits[index];
    if (
      x >= hit.x &&
      x <= hit.x + hit.width &&
      y >= hit.y &&
      y <= hit.y + hit.height
    ) {
      return hit;
    }
  }

  return null;
}

/** Camera fit used by the canvas. Matches the 20 px padding in fitCamera. */
export function fitScale(width: number, height: number, padding = 20): number {
  return Math.max(
    0.12,
    Math.min((width - padding * 2) / DESIGN_WIDTH, (height - padding * 2) / DESIGN_HEIGHT)
  );
}

export function effectiveFontSize(designSize: number, scale: number): number {
  return Math.round(designSize * scale * 10) / 10;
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
