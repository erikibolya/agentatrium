/**
 * The runtime view of the committed office asset pack.
 *
 * The file names and animation frame metadata here mirror
 * `wwwroot/office/office-assets.json`, which is written by
 * `web/tools/import-coppercrumb-assets.py`. The Node asset test reads the manifest and
 * checks that every name and frame record below exists with the documented hash and
 * dimensions.
 */

export type AnimationId =
  | "monitor-typing"
  | "monitor-dual-work"
  | "coffee-brew"
  | "water-bubbles"
  | "copier-print"
  | "server-blink";

export type AnimationSheet = {
  id: AnimationId;
  file: string;
  frameWidth: number;
  frameHeight: number;
  frameCount: number;
  fps: number;
};

/** Static sprites the scene loads. Each entry is `<name>.png` in `wwwroot/office`. */
export const SPRITE_FILES = [
  "room-shell",
  "characters",
  "door",
  "desk",
  "chair",
  "sofa",
  "bookshelf",
  "plant",
  "coffee-table",
  "coffee-machine",
  "counter",
  "fridge",
  "vending-machine",
  "water-cooler",
  "whiteboard",
  "meeting-table",
  "table-tennis",
  "window",
  "clock",
  "copier",
  "server-rack",
  "monitor",
  "monitor-dual",
  "keyboard",
  "mouse-pad",
  "mug",
  "pen-cup",
  "phone",
  "papers"
] as const;

/** Animated strips, stepped at 4-8 fps. The frame grid is horizontal. */
export const ANIMATION_SHEETS: readonly AnimationSheet[] = [
  {
    id: "monitor-typing",
    file: "monitor-typing.png",
    frameWidth: 32,
    frameHeight: 16,
    frameCount: 4,
    fps: 6
  },
  {
    id: "monitor-dual-work",
    file: "monitor-dual-work.png",
    frameWidth: 48,
    frameHeight: 16,
    frameCount: 4,
    fps: 6
  },
  {
    id: "coffee-brew",
    file: "coffee-brew.png",
    frameWidth: 16,
    frameHeight: 32,
    frameCount: 4,
    fps: 5
  },
  {
    id: "water-bubbles",
    file: "water-bubbles.png",
    frameWidth: 16,
    frameHeight: 48,
    frameCount: 4,
    fps: 4
  },
  {
    id: "copier-print",
    file: "copier-print.png",
    frameWidth: 32,
    frameHeight: 48,
    frameCount: 4,
    fps: 4
  },
  {
    id: "server-blink",
    file: "server-blink.png",
    frameWidth: 32,
    frameHeight: 48,
    frameCount: 4,
    fps: 4
  }
];

export const ANIMATION_BY_ID: ReadonlyMap<AnimationId, AnimationSheet> = new Map(
  ANIMATION_SHEETS.map((sheet) => [sheet.id, sheet])
);
