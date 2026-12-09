import { Application, Assets, Container, Graphics, Rectangle, Sprite, Text, TextStyle, Texture } from "pixi.js";
import {
  DESIGN_HEIGHT,
  DESIGN_WIDTH,
  DESK_COLUMNS,
  DESK_GAP,
  DESK_HEIGHT,
  DESK_ROW_STEP,
  DESK_TOP,
  DESK_WIDTH,
  SELECTION_RING,
  approvalCounterText,
  approvalHitRect,
  approvalRect,
  bubbleRectAt,
  characterRectAt,
  chipRectAt,
  deskSeatAt,
  fitScale,
  hitTest as geometryHitTest,
  intersects,
  officeHitAreas,
  oneShotProgress,
  plaqueRectAt,
  ringFor,
  waitingPulseAlpha,
  worldHeight as worldHeightFor,
  type HitArea
} from "./office-geometry";
import {
  CHARACTER_POSES,
  currentIdleSlot,
  idleSpot,
  stateFrames,
  type IdleActivityId,
  type IdlePlan,
  type OfficeAgentState
} from "./office-idle";
import {
  ANIMATION_BY_ID,
  ANIMATION_SHEETS,
  SPRITE_FILES,
  type AnimationId
} from "./office-assets";
import { animationFrame, prefersReducedMotion } from "./office-animation";

type OfficeAgent = {
  id: string;
  name: string;
  role: string;
  state: OfficeAgentState;
  task?: string | null;
  deskIndex: number;
  color: string;
  avatar: string;
  characterRow?: number;
  initials: string;
  temporary?: boolean;
  stateChangedAt?: string | null;
};

type OfficeDesk = {
  seat: number;
  row: number;
  column: number;
  deskIndex: number;
  agentId: string;
  name: string;
  role: string;
  avatar: string;
  characterRow?: number;
  state: OfficeAgentState;
  atDesk: boolean;
  pose: string;
  task?: string | null;
  temporary?: boolean;
  idle?: IdlePlan | null;
};

type OfficeApprovalDesk = {
  id: string;
  kind: string;
  label: string;
  subtitle: string;
  count: number;
  copy: string;
  liveState: string;
  hasRead: boolean;
  paused: boolean;
};

type OfficeState = {
  projectName: string;
  selectedAgentId?: string | null;
  approvalSelected?: boolean;
  agents: OfficeAgent[];
  desks?: OfficeDesk[];
  approval?: OfficeApprovalDesk | null;
  meeting?: { id: string; label: string; decoration: boolean; note: string } | null;
  snapshotAt?: string | null;
  liveState?: string | null;
  labels?: Record<string, string> | null;
};

type DotNetLike = {
  invokeMethodAsync(method: string, ...args: unknown[]): Promise<unknown>;
};

type Camera = {
  x: number;
  y: number;
  scale: number;
};

type Session = {
  app: Application;
  host: HTMLElement;
  world: Container;
  state: OfficeState;
  dotNet: DotNetLike | null;
  camera: Camera;
  fitScale: number;
  worldHeight: number;
  hits: HitArea[];
  animations: Array<(seconds: number) => void>;
  elapsed: number;
  dragging: boolean;
  moved: boolean;
  pointerStartX: number;
  pointerStartY: number;
  cameraStartX: number;
  cameraStartY: number;
  cleanup: Array<() => void>;
  textures: Map<string, Texture>;
  frameTextures: Map<string, Texture[]>;
  characters: Texture[][] | null;
  reduceMotion: boolean;
};

const PIXEL = 2;
const CHARACTER_CELL = { width: 32, height: 48 };
const CHARACTER_SCALE = 2;
const FONT = "Courier New, ui-monospace, monospace";

type Furniture = {
  name: string;
  x: number;
  y: number;
};

const FURNITURE: Furniture[] = [
  { name: "bookshelf", x: 40, y: 140 },
  { name: "sofa", x: 180, y: 280 },
  { name: "coffee-table", x: 235, y: 356 },
  { name: "plant", x: 350, y: 250 },
  { name: "vending-machine", x: 416, y: 150 },
  { name: "counter", x: 492, y: 268 },
  { name: "fridge", x: 720, y: 152 },
  { name: "table-tennis", x: 880, y: 250 },
  { name: "whiteboard", x: 1140, y: 150 },
  { name: "meeting-table", x: 1160, y: 290 },
  { name: "plant", x: 1080, y: 290 },
  { name: "plant", x: 1370, y: 240 }
];

/** Doors sit at the room thresholds and at the corridor entrance in the top wall. */
const DOORS: Furniture[] = [
  { name: "door", x: 1176, y: 16 },
  { name: "door", x: 358, y: 140 },
  { name: "door", x: 800, y: 140 },
  { name: "door", x: 1060, y: 140 }
];

/** Continuous low-rate ambience. */
const AMBIENT_MACHINES: Array<{ name: string; animation: AnimationId; x: number; y: number }> = [
  { name: "copier", animation: "copier-print", x: 690, y: 300 },
  { name: "server-rack", animation: "server-blink", x: 1010, y: 300 }
];

/** Machines whose strip runs only while a visible idle activity uses them. */
const TRIGGERED_MACHINES: Array<{
  name: string;
  animation: AnimationId;
  activity: IdleActivityId;
  x: number;
  y: number;
}> = [
  { name: "coffee-machine", animation: "coffee-brew", activity: "coffee", x: 680, y: 216 },
  { name: "water-cooler", animation: "water-bubbles", activity: "waterCooler", x: 456, y: 258 }
];

const PALETTE = {
  ink: "#2b2622",
  inkSoft: "#574b40",
  cream: "#f6edd9",
  paper: "#fffdf4",
  white: "#fdf9ee",
  trim: "#bda987",
  lime: "#b8f36b",
  amber: "#fbbf24",
  red: "#f87171",
  violet: "#a78bfa",
  done: "#34d399",
  slate: "#94a3b8",
  offline: "#64748b",
  screen: "#23303a",
  screenOff: "#3b4850",
  floorA: "#e9dcc2",
  wall: "#f6eddc"
} as const;

let session: Session | null = null;

export async function init(
  elementId: string,
  state: OfficeState,
  dotNetRef?: DotNetLike | null
): Promise<void> {
  await destroy();

  const element = document.getElementById(elementId);
  if (!element) {
    return;
  }

  const textures = await loadTextures();
  const frameTextures = buildAnimationFrames(textures);
  const app = new Application();
  await app.init({
    background: "#0b1a26",
    resizeTo: element,
    antialias: false,
    resolution: Math.min(window.devicePixelRatio || 1, 2),
    autoDensity: true
  });

  element.replaceChildren(app.canvas);
  app.canvas.style.display = "block";
  app.canvas.style.width = "100%";
  app.canvas.style.height = "100%";
  app.canvas.style.cursor = "grab";

  const world = new Container();
  app.stage.addChild(world);

  session = {
    app,
    host: element,
    world,
    state,
    dotNet: dotNetRef ?? null,
    camera: { x: 0, y: 0, scale: 1 },
    fitScale: 1,
    worldHeight: DESIGN_HEIGHT,
    hits: [],
    animations: [],
    elapsed: 0,
    dragging: false,
    moved: false,
    pointerStartX: 0,
    pointerStartY: 0,
    cameraStartX: 0,
    cameraStartY: 0,
    cleanup: [],
    textures,
    frameTextures,
    characters: buildCharacterFrames(textures.get("characters")),
    reduceMotion: prefersReducedMotion()
  };

  installInput(session);
  watchReducedMotion(session);

  if (typeof ResizeObserver !== "undefined") {
    const observer = new ResizeObserver(() => {
      if (!session) {
        return;
      }
      fitCamera(session);
      applyCamera(session);
    });
    observer.observe(element);
    session.cleanup.push(() => observer.disconnect());
  }

  app.ticker.add((ticker) => {
    if (!session) {
      return;
    }
    session.elapsed += ticker.deltaMS;
    const seconds = session.elapsed / 1000;
    for (const animate of session.animations) {
      animate(seconds);
    }
  });

  buildScene(session);
  fitCamera(session);
  applyCamera(session);
}

export function update(state: OfficeState): void {
  if (!session) {
    return;
  }

  session.state = state;
  const nextHeight = worldHeightFor(desksOf(state).length);
  const grew = nextHeight !== session.worldHeight;
  if (grew) {
    session.worldHeight = nextHeight;
  }
  buildScene(session);
  if (grew) {
    fitCamera(session);
  }
  applyCamera(session);
}

export function setSelection(target: string | null): void {
  if (!session) {
    return;
  }

  if (target === "approval") {
    session.state.approvalSelected = true;
    session.state.selectedAgentId = null;
  } else {
    session.state.approvalSelected = false;
    session.state.selectedAgentId = target || null;
  }

  buildScene(session);
  applyCamera(session);
}

export function zoomIn(): void {
  if (!session) {
    return;
  }

  zoomAt(session, session.app.screen.width / 2, session.app.screen.height / 2, 1.22);
  applyCamera(session);
}

export function zoomOut(): void {
  if (!session) {
    return;
  }

  zoomAt(session, session.app.screen.width / 2, session.app.screen.height / 2, 1 / 1.22);
  applyCamera(session);
}

export function fit(): void {
  if (!session) {
    return;
  }

  fitCamera(session);
  applyCamera(session);
}

export async function destroy(): Promise<void> {
  const current = session;
  if (!current) {
    return;
  }

  session = null;

  for (const cleanup of current.cleanup) {
    try {
      cleanup();
    } catch {
      // A listener may already be detached by the browser.
    }
  }

  try {
    current.app.destroy(true, { children: true });
  } catch {
    // The renderer may already be gone.
  }

  current.characters?.flat().forEach((texture) => texture.destroy(false));
  current.frameTextures.forEach((frames) =>
    frames.forEach((texture) => texture.destroy(false))
  );
  current.host.replaceChildren();
}

async function loadTextures(): Promise<Map<string, Texture>> {
  const textures = new Map<string, Texture>();
  const base = new URL("../office/", import.meta.url).href;

  await Promise.all(
    [...SPRITE_FILES, ...ANIMATION_SHEETS.map((sheet) => sheet.id)].map(async (name) => {
      try {
        const texture = await Assets.load<Texture>(`${base}${name}.png`);
        texture.source.scaleMode = "nearest";
        textures.set(name, texture);
      } catch {
        // The fallback scene still renders if a single sprite is unavailable.
      }
    })
  );

  return textures;
}

function buildAnimationFrames(textures: Map<string, Texture>): Map<string, Texture[]> {
  const frames = new Map<string, Texture[]>();

  for (const sheet of ANIMATION_SHEETS) {
    const source = textures.get(sheet.id);
    if (!source) {
      continue;
    }

    const strip: Texture[] = [];
    for (let index = 0; index < sheet.frameCount; index += 1) {
      strip.push(
        new Texture({
          source: source.source,
          frame: new Rectangle(
            index * sheet.frameWidth,
            0,
            sheet.frameWidth,
            sheet.frameHeight
          )
        })
      );
    }
    frames.set(sheet.id, strip);
  }

  return frames;
}

function watchReducedMotion(current: Session): void {
  if (typeof window === "undefined" || typeof window.matchMedia !== "function") {
    return;
  }

  const media = window.matchMedia("(prefers-reduced-motion: reduce)");
  const onChange = (): void => {
    current.reduceMotion = media.matches;
  };

  current.reduceMotion = media.matches;
  if (typeof media.addEventListener === "function") {
    media.addEventListener("change", onChange);
    current.cleanup.push(() => media.removeEventListener("change", onChange));
  }
}

function buildCharacterFrames(sheet: Texture | undefined): Texture[][] | null {
  if (!sheet) {
    return null;
  }

  const columns = Object.keys(CHARACTER_POSES).length;
  const rows = 3;
  const frames: Texture[][] = [];

  for (let row = 0; row < rows; row += 1) {
    const rowFrames: Texture[] = [];
    for (let column = 0; column < columns; column += 1) {
      rowFrames.push(
        new Texture({
          source: sheet.source,
          frame: new Rectangle(
            column * CHARACTER_CELL.width,
            row * CHARACTER_CELL.height,
            CHARACTER_CELL.width,
            CHARACTER_CELL.height
          )
        })
      );
    }
    frames.push(rowFrames);
  }

  return frames;
}

function installInput(current: Session): void {
  const canvas = current.app.canvas;

  const pointerDown = (event: PointerEvent): void => {
    if (event.button !== 0) {
      return;
    }

    current.dragging = true;
    current.moved = false;
    current.pointerStartX = event.clientX;
    current.pointerStartY = event.clientY;
    current.cameraStartX = current.camera.x;
    current.cameraStartY = current.camera.y;
    canvas.style.cursor = "grabbing";

    try {
      canvas.setPointerCapture(event.pointerId);
    } catch {
      // Pointer capture is best effort.
    }
  };

  const pointerMove = (event: PointerEvent): void => {
    if (current.dragging) {
      const deltaX = event.clientX - current.pointerStartX;
      const deltaY = event.clientY - current.pointerStartY;

      if (Math.abs(deltaX) > 4 || Math.abs(deltaY) > 4) {
        current.moved = true;
      }

      current.camera.x = current.cameraStartX + deltaX;
      current.camera.y = current.cameraStartY + deltaY;
      applyCamera(current);
      return;
    }

    const point = canvasPoint(canvas, event);
    canvas.style.cursor = hitTest(current, point.x, point.y) ? "pointer" : "grab";
  };

  const pointerUp = (event: PointerEvent): void => {
    if (!current.dragging) {
      return;
    }

    current.dragging = false;
    canvas.style.cursor = "grab";

    try {
      canvas.releasePointerCapture(event.pointerId);
    } catch {
      // Pointer capture is best effort.
    }

    if (current.moved) {
      return;
    }

    const point = canvasPoint(canvas, event);
    const hit = hitTest(current, point.x, point.y);
    if (!hit || !current.dotNet) {
      return;
    }

    const method = hit.kind === "approval" ? "SelectApprovalDeskAsync" : "SelectAgentAsync";
    const args = hit.kind === "approval" ? [] : [hit.id];
    void current.dotNet.invokeMethodAsync(method, ...args).catch(() => {
      // The circuit may be gone before the click arrives.
    });
  };

  const pointerLeave = (): void => {
    current.dragging = false;
    canvas.style.cursor = "grab";
  };

  const wheel = (event: WheelEvent): void => {
    event.preventDefault();
    const point = canvasPoint(canvas, event);
    const factor = Math.exp(-event.deltaY * 0.0015);
    zoomAt(current, point.x, point.y, factor);
    applyCamera(current);
  };

  canvas.addEventListener("pointerdown", pointerDown);
  canvas.addEventListener("pointermove", pointerMove);
  canvas.addEventListener("pointerup", pointerUp);
  canvas.addEventListener("pointerleave", pointerLeave);
  canvas.addEventListener("wheel", wheel, { passive: false });

  current.cleanup.push(() => {
    canvas.removeEventListener("pointerdown", pointerDown);
    canvas.removeEventListener("pointermove", pointerMove);
    canvas.removeEventListener("pointerup", pointerUp);
    canvas.removeEventListener("pointerleave", pointerLeave);
    canvas.removeEventListener("wheel", wheel);
  });
}

function canvasPoint(canvas: HTMLCanvasElement, event: MouseEvent): { x: number; y: number } {
  const rect = canvas.getBoundingClientRect();
  return {
    x: event.clientX - rect.left,
    y: event.clientY - rect.top
  };
}

function fitCamera(current: Session): void {
  const width = current.app.screen.width;
  const height = current.app.screen.height;
  const contentHeight = worldHeightFor(desksOf(current.state).length);
  const scale = fitScale(width, height, 24, contentHeight);

  current.fitScale = scale;
  current.worldHeight = contentHeight;
  current.camera.scale = scale;
  current.camera.x = (width - DESIGN_WIDTH * scale) / 2;
  current.camera.y = (height - contentHeight * scale) / 2;
}

function zoomAt(current: Session, screenX: number, screenY: number, factor: number): void {
  const camera = current.camera;
  const worldX = (screenX - camera.x) / camera.scale;
  const worldY = (screenY - camera.y) / camera.scale;
  const minimum = Math.max(0.08, current.fitScale * 0.7);
  const maximum = Math.max(0.8, current.fitScale * 4);
  const next = clamp(camera.scale * factor, minimum, maximum);

  camera.scale = next;
  camera.x = screenX - worldX * next;
  camera.y = screenY - worldY * next;
}

function applyCamera(current: Session): void {
  current.world.scale.set(current.camera.scale);
  current.world.position.set(Math.round(current.camera.x), Math.round(current.camera.y));
}

function hitTest(current: Session, screenX: number, screenY: number): HitArea | null {
  const worldX = (screenX - current.camera.x) / current.camera.scale;
  const worldY = (screenY - current.camera.y) / current.camera.scale;
  const height = worldHeightFor(desksOf(current.state).length);

  if (worldX < 0 || worldX >= DESIGN_WIDTH || worldY < 0 || worldY >= height) {
    return null;
  }

  return geometryHitTest(current.hits, worldX, worldY);
}

function buildScene(current: Session): void {
  for (const child of current.world.removeChildren()) {
    child.destroy({ children: true });
  }

  current.hits = [];
  current.animations = [];

  const scene = new Container();
  current.world.addChild(scene);

  drawShell(scene, current);
  drawWallDressing(scene, current);
  drawDoors(scene, current);
  drawFurniture(scene, current);
  drawRoomLabels(scene, current.state);
  drawIdleAgents(scene, current);
  drawDesks(scene, current);
  drawWallSign(scene, current.state);
  drawClockHands(scene, current.state);

  if (current.state.selectedAgentId) {
    current.animations.push((seconds) => {
      const selected = current.state.selectedAgentId;
      const ring = scene.getChildByName(`selection-${selected}`);
      if (ring) {
        ring.alpha = current.reduceMotion ? 0.9 : 0.7 + Math.sin(seconds * 5) * 0.25;
      }
    });
  }
}

function drawShell(scene: Container, current: Session): void {
  const height = worldHeightFor(desksOf(current.state).length);

  // The base floor fills the whole grown world, so a taller roster never exposes the page
  // background below the 1440 x 810 pack shell.
  rect(scene, 0, 0, DESIGN_WIDTH, height, PALETTE.floorA);

  const shell = current.textures.get("room-shell");
  if (shell) {
    const sprite = new Sprite(shell);
    sprite.position.set(0, 0);
    scene.addChild(sprite);
    return;
  }

  rect(scene, 0, 0, DESIGN_WIDTH, 128, PALETTE.wall);
}

function drawWallDressing(scene: Container, current: Session): void {
  for (const x of [80, 520, 960]) {
    addSprite(scene, current, "window", x, 20);
  }
  addSprite(scene, current, "clock", 1300, 36);
}

function drawDoors(scene: Container, current: Session): void {
  for (const door of DOORS) {
    addSprite(scene, current, door.name, door.x, door.y);
  }
}

function drawFurniture(scene: Container, current: Session): void {
  for (const item of FURNITURE) {
    addSprite(scene, current, item.name, item.x, item.y);
  }

  for (const machine of AMBIENT_MACHINES) {
    addAmbientMachine(scene, current, machine.name, machine.animation, machine.x, machine.y);
  }

  for (const machine of TRIGGERED_MACHINES) {
    addTriggeredMachine(
      scene,
      current,
      machine.name,
      machine.animation,
      machine.activity,
      machine.x,
      machine.y
    );
  }
}

function addAmbientMachine(
  scene: Container,
  current: Session,
  name: string,
  animation: AnimationId,
  x: number,
  y: number
): void {
  const sprite = addSprite(scene, current, name, x, y);
  const frames = current.frameTextures.get(animation);
  const sheet = ANIMATION_BY_ID.get(animation);
  if (!sprite || !frames || !sheet) {
    return;
  }

  current.animations.push((seconds) => {
    sprite.texture = frames[animationFrame(sheet, seconds, current.reduceMotion)];
  });
}

function addTriggeredMachine(
  scene: Container,
  current: Session,
  name: string,
  animation: AnimationId,
  activity: IdleActivityId,
  x: number,
  y: number
): void {
  const sprite = addSprite(scene, current, name, x, y);
  const still = current.textures.get(name);
  const frames = current.frameTextures.get(animation);
  const sheet = ANIMATION_BY_ID.get(animation);
  if (!sprite || !still || !frames || !sheet) {
    return;
  }

  current.animations.push((seconds) => {
    const running = activeIdleActivities(current).has(activity);
    sprite.texture = running
      ? frames[animationFrame(sheet, seconds, current.reduceMotion)]
      : still;
  });
}

function activeIdleActivities(current: Session): Set<IdleActivityId> {
  const activities = new Set<IdleActivityId>();
  for (const desk of desksOf(current.state)) {
    if (!desk.idle) {
      continue;
    }

    const slot = currentIdleSlot(desk.idle, idleClock(current, desk.idle));
    if (slot) {
      activities.add(slot.slot.id);
    }
  }

  return activities;
}

function canvasLabel(state: OfficeState, key: string, fallback: string): string {
  return state.labels?.[key] ?? fallback;
}

function idleLabel(state: OfficeState, fallback: string): string {
  const key = `idle_${fallback.toLowerCase().replace(/ /g, "_")}`;
  return canvasLabel(state, key, fallback);
}

function drawRoomLabels(scene: Container, state: OfficeState): void {
  label(scene, canvasLabel(state, "room_lounge", "LOUNGE"), 208, 140, 10, PALETTE.inkSoft, "700", 0.5);
  label(scene, canvasLabel(state, "room_kitchen", "KITCHEN"), 614, 140, 10, PALETTE.inkSoft, "700", 0.5);
  label(scene, canvasLabel(state, "room_rec", "REC"), 968, 140, 10, PALETTE.inkSoft, "700", 0.5);
  label(scene, canvasLabel(state, "room_meeting", "MEETING · DECORATION"), 1262, 140, 9, PALETTE.inkSoft, "700", 0.5);
}

function drawIdleAgents(scene: Container, current: Session): void {
  for (const desk of desksOf(current.state)) {
    if (desk.atDesk || !desk.idle) {
      continue;
    }

    const now = idleClock(current, desk.idle);
    const spot = idleSpot(desk.idle, desk.agentId, now);
    if (!spot) {
      continue;
    }

    const agent = current.state.agents.find((candidate) => candidate.id === desk.agentId);
    const variant = agent ? variantFor(agent) : 0;
    const sprite = addCharacter(scene, current, variant, spot.frame, spot.x, spot.y, spot.flip);
    const tag = new Graphics();
    tag.rect(-46, -118, 92, 14).fill(PALETTE.paper, 0.9);
    tag.rect(-46, -118, 92, 2).fill(PALETTE.trim, 0.8);
    tag.position.set(spot.x, spot.y);
    scene.addChild(tag);
    const actionLabel = label(scene, idleLabel(current.state, spot.label), spot.x, spot.y - 111, 7, PALETTE.ink, "700", 0.5);
    const badge = new Graphics();
    badge.rect(-3, -2, 7, 5).fill(agent?.color ?? PALETTE.lime, 0.95);
    badge.position.set(spot.x, spot.y - 56);
    scene.addChild(badge);

    if (!sprite) {
      continue;
    }

    current.animations.push(() => {
      const next = idleSpot(desk.idle as IdlePlan, desk.agentId, idleClock(current, desk.idle as IdlePlan));
      if (!next) {
        return;
      }

      const texture = characterFrame(current, variant, next.frame);
      if (texture) {
        sprite.texture = texture;
      }
      sprite.position.set(next.x, next.y);
      sprite.scale.x = next.flip ? -CHARACTER_SCALE : CHARACTER_SCALE;
      tag.position.set(next.x, next.y);
      actionLabel.text = idleLabel(current.state, next.label);
      actionLabel.x = next.x;
      actionLabel.y = next.y - 111;
      badge.position.set(next.x, next.y - 56);
    });
  }
}

function idleClock(current: Session, plan: IdlePlan): number {
  // Reduced motion freezes the seeded idle slot mid-pose instead of walking.
  return current.reduceMotion
    ? plan.epochMilliseconds + plan.slotSeconds * 500
    : Date.now();
}

function deskLayout(count: number): DeskLayout {
  if (count <= 0) {
    return { x: 0, y: 0, columns: 0, rows: 0 };
  }

  const columns = Math.min(DESK_COLUMNS, count);
  const rows = Math.ceil(count / columns);
  const totalWidth = columns * DESK_WIDTH + (columns - 1) * DESK_GAP;
  return {
    x: (DESIGN_WIDTH - totalWidth) / 2,
    y: DESK_TOP,
    columns,
    rows
  };
}

function deskPosition(layout: DeskLayout, seat: number): { x: number; y: number } {
  const row = Math.floor(seat / layout.columns);
  const column = seat % layout.columns;
  return {
    x: layout.x + column * (DESK_WIDTH + DESK_GAP),
    y: layout.y + row * DESK_ROW_STEP
  };
}

function desksOf(state: OfficeState): OfficeDesk[] {
  if (state.desks) {
    return state.desks;
  }

  // Defensive fallback for an old payload; the server always sends desks.
  return state.agents
    .slice()
    .sort((left, right) => left.deskIndex - right.deskIndex)
    .map((agent, seat) => ({
      seat,
      row: 0,
      column: seat,
      deskIndex: agent.deskIndex,
      agentId: agent.id,
      name: agent.name,
      role: agent.role,
      state: agent.state,
      atDesk: agent.state !== "Idle",
      pose: "idle",
      task: agent.task,
      temporary: agent.temporary,
      idle: null
    }));
}

function drawDesks(scene: Container, current: Session): void {
  const desks = desksOf(current.state);
  const layout = deskLayout(desks.length);
  const selectedTarget = current.state.approvalSelected
    ? "approval"
    : current.state.selectedAgentId ?? null;
  const selectedDesk = desks.find((desk) => desk.agentId === selectedTarget) ?? null;
  const selectedSeat = selectedDesk
    ? deskSeatAt(selectedDesk.seat, desks.length)
    : null;
  const approvalHit = approvalHitRect(desks.length);
  const bubbleFits =
    selectedDesk !== null &&
    selectedSeat !== null &&
    bubbleTextFor(selectedDesk) !== null &&
    !intersects(bubbleRectAt(selectedSeat.x, selectedSeat.y, true), approvalHit);
  const bubbleDesk = bubbleFits ? selectedDesk : null;

  // Body pass first: every character, chair and desk. Plaques are a separate top layer so a
  // lower-row character can never hide an upper-row name, role or chip.
  for (const desk of desks) {
    const position = deskSeatAt(desk.seat, desks.length);
    drawDeskBody(scene, current, desk, position.x, position.y);
  }

  for (const desk of desks) {
    const position = deskSeatAt(desk.seat, desks.length);
    const selected = desk.agentId === selectedTarget;
    drawDeskPlaque(scene, desk, position.x, position.y, selected, current.state);
  }

  if (selectedDesk) {
    const position = deskSeatAt(selectedDesk.seat, desks.length);
    drawSelection(scene, current, selectedDesk, position.x, position.y);
    if (bubbleDesk) {
      drawBubble(scene, bubbleDesk, position.x, position.y, current.state);
    }
  }

  const approvalSelected = selectedTarget === "approval";
  if (current.state.approval) {
    drawApprovalDesk(scene, current, current.state.approval, approvalSelected, desks.length);
  }

  const hits = officeHitAreas(
    desks.map((desk) => ({ id: desk.agentId, seat: desk.seat })),
    bubbleDesk?.agentId ?? null
  );
  current.hits = current.state.approval
    ? hits
    : hits.filter((hit) => hit.kind !== "approval");
}

function drawDeskBody(
  scene: Container,
  current: Session,
  desk: OfficeDesk,
  x: number,
  y: number
): void {
  const agent = current.state.agents.find((candidate) => candidate.id === desk.agentId);

  rect(scene, x + 8, y + DESK_HEIGHT + 4, DESK_WIDTH - 16, 8, PALETTE.ink, 0.12);

  // Chair behind the agent. The pack desk is 96 px wide at 2x and is centred in the
  // 300 px pod; the character sits on the desk centre line.
  addSprite(scene, current, "chair", x + 134, y - 22);

  if (desk.atDesk && agent) {
    const variant = variantFor(agent);
    const frames = stateFrames(desk.state);
    const sprite = addCharacter(scene, current, variant, frames.frames[0], x + 150, y + 42, false);
    if (sprite) {
      badge(scene, agent, x + 150, y + 42);
      current.animations.push((seconds) => {
        const nextFrame = frames[Math.floor(seconds * frames.rate) % frames.frames.length];
        const texture = characterFrame(current, variant, nextFrame);
        if (texture) {
          sprite.texture = texture;
        }
        sprite.y = y + 42 + (desk.state === "Working" ? 0 : Math.sin(seconds * 1.6) * 1.5);
      });
    }
  }

  addSprite(scene, current, "desk", x + 102, y);
  drawDeskProps(scene, current, desk, x, y);

  // The state ring stays on the desk slot even while an Idle agent is away on a seeded action.
  drawStateRing(scene, current, desk.state, x, y);
}

function drawDeskPlaque(
  scene: Container,
  desk: OfficeDesk,
  x: number,
  y: number,
  selected: boolean,
  office: OfficeState
): void {
  const plaque = plaqueRectAt(x, y);
  const chip = chipRectAt(x, y);
  const ring = ringFor(desk.state);
  const accent = stateColorFor(desk.state);

  rect(scene, plaque.x, plaque.y, plaque.width, plaque.height, selected ? PALETTE.lime : PALETTE.cream);
  rect(scene, plaque.x, plaque.y, plaque.width, 3, selected ? "#e6ffbe" : PALETTE.white, 0.85);
  rect(scene, plaque.x, plaque.y + plaque.height - 3, plaque.width, 3, selected ? "#8fbf4e" : PALETTE.trim);
  label(scene, truncate(desk.name, 18), plaque.x + 6, plaque.y + 12, 10, PALETTE.ink, "700", 0);
  label(scene, truncate(desk.role, 18).toUpperCase(), plaque.x + 6, plaque.y + 26, 7, PALETTE.inkSoft, "700", 0);
  label(scene, `D${desk.deskIndex + 1}`, plaque.x + plaque.width - 8, plaque.y + 26, 7, PALETTE.inkSoft, "700", 1);
  if (desk.temporary) {
    // The temporary marker is part of the desk plaque, so an auto-boost externalist is visibly
    // different from the permanent roster on the canvas and in a screenshot.
    rect(scene, plaque.x + plaque.width - 34, plaque.y + 4, 30, 10, PALETTE.amber, 0.92);
    label(scene, "TEMP", plaque.x + plaque.width - 19, plaque.y + 11, 6, PALETTE.ink, "700", 0.5);
  }

  rect(
    scene,
    chip.x,
    chip.y,
    chip.width,
    chip.height,
    accent,
    desk.state === "Idle" || desk.state === "Offline" ? 0.22 : 0.92
  );
  label(scene, ring.glyph.toUpperCase(), chip.x + 13, chip.y + 14, 9, PALETTE.ink, "700", 0.5);
  label(scene, stateLabel(desk.state, office).toUpperCase(), chip.x + 50, chip.y + 14, 7, PALETTE.ink, "700", 0.5);
}

function drawStateRing(
  scene: Container,
  current: Session,
  state: OfficeDesk["state"],
  x: number,
  y: number
): void {
  const ring = ringFor(state);
  const rect = characterRectAt(x, y);
  const startedAt = current.elapsed / 1000;

  if (ring.shape === "dashed") {
    dashedRoundedRect(scene, rect, ring.color, ring.outerWidth, ring.outerAlpha);
    return;
  }

  const outline = new Graphics();
  outline
    .roundRect(rect.x, rect.y, rect.width, rect.height, 6)
    .stroke({ width: ring.outerWidth, color: ring.color, alpha: ring.outerAlpha });
  scene.addChild(outline);

  if (ring.shape === "double" && ring.innerWidth > 0) {
    const inset = ring.outerWidth + 1;
    const inner = new Graphics();
    inner
      .roundRect(rect.x + inset, rect.y + inset, rect.width - inset * 2, rect.height - inset * 2, 4)
      .stroke({ width: ring.innerWidth, color: ring.color, alpha: ring.innerAlpha });
    scene.addChild(inner);
  }

  // WaitingForApproval breathes between 0.55 and 0.95 over two seconds; reduced motion keeps the
  // resting alpha and never walks.
  if (ring.pulse === "waiting" && !current.reducedMotion) {
    current.animations.push((seconds) => {
      outline.alpha = waitingPulseAlpha(seconds, ring.pulseSeconds);
    });
  }

  // Error: one 300 ms entry flash, then the steady 1 px outer / 2 px inner double line.
  if (ring.pulse === "error" && ring.flashMs > 0) {
    if (current.reducedMotion) {
      outline.alpha = ring.outerAlpha;
    } else {
      current.animations.push((seconds) => {
        const progress = oneShotProgress(ring.flashMs, (seconds - startedAt) * 1000);
        outline.alpha = 1 - (1 - ring.outerAlpha) * progress;
      });
    }
  }

  // Done: one 400 ms check draw on entry, then steady. Reduced motion draws it immediately.
  if (ring.pulse === "done" && ring.checkMs > 0) {
    const check = new Graphics();
    const checkX = rect.x + rect.width - 18;
    const checkY = rect.y + rect.height - 16;
    check
      .moveTo(checkX, checkY)
      .lineTo(checkX + 4, checkY + 5)
      .moveTo(checkX + 4, checkY + 5)
      .lineTo(checkX + 12, checkY - 6)
      .stroke({ width: 2, color: ring.color, alpha: 1 });
    check.alpha = current.reducedMotion ? 1 : 0;
    scene.addChild(check);

    if (!current.reducedMotion) {
      current.animations.push((seconds) => {
        check.alpha = oneShotProgress(ring.checkMs, (seconds - startedAt) * 1000);
      });
    }
  }

  // Thinking: three staggered dots above the head; the ring itself stays solid.
  if (ring.dots > 0) {
    for (let index = 0; index < ring.dots; index += 1) {
      const dot = new Graphics();
      dot.circle(rect.x + rect.width / 2 - 9 + index * 9, rect.y - 8, 2).fill(ring.color, 0.9);
      dot.alpha = current.reducedMotion ? 0.8 : 1;
      scene.addChild(dot);
      if (!current.reducedMotion) {
        current.animations.push((seconds) => {
          dot.alpha = 0.45 + (Math.sin(seconds * 4 - index * 0.7) + 1) * 0.27;
        });
      }
    }
  }
}

function drawSelection(
  scene: Container,
  current: Session,
  desk: OfficeDesk,
  x: number,
  y: number
): void {
  const ring = new Graphics();
  ring.name = `selection-${desk.agentId}`;
  ring
    .rect(x - 8, y - 64, DESK_WIDTH + 16, DESK_HEIGHT + 70)
    .stroke({
      width: SELECTION_RING.deskWidth,
      color: SELECTION_RING.color,
      alpha: current.reducedMotion ? SELECTION_RING.reducedAlpha : SELECTION_RING.alphaHigh
    });
  scene.addChild(ring);

  const character = characterRectAt(x, y);
  const characterRing = new Graphics();
  characterRing
    .roundRect(character.x, character.y, character.width, character.height, 6)
    .stroke({
      width: SELECTION_RING.characterWidth,
      color: SELECTION_RING.color,
      alpha: current.reducedMotion ? SELECTION_RING.reducedAlpha : SELECTION_RING.alphaHigh
    });
  scene.addChild(characterRing);

  const markerX = x + DESK_WIDTH / 2;
  const marker = new Graphics();
  marker.rect(markerX - 10, y - 76, 20, 4).fill(SELECTION_RING.color);
  marker.rect(markerX - 6, y - 72, 12, 4).fill(SELECTION_RING.color);
  marker.rect(markerX - 2, y - 68, 4, 4).fill(SELECTION_RING.color);
  scene.addChild(marker);

  if (!current.reducedMotion) {
    current.animations.push((seconds) => {
      ring.alpha =
        SELECTION_RING.alphaLow +
        (Math.sin(seconds * 5) + 1) * ((SELECTION_RING.alphaHigh - SELECTION_RING.alphaLow) / 2);
    });
  }
}

function bubbleTextFor(desk: OfficeDesk, state: OfficeState): string | null {
  const task = desk.task ? truncate(desk.task, 70) : null;

  switch (desk.state) {
    case "Working":
      return task;
    case "Thinking":
      return canvasLabel(state, "bubble_thinking", "Thinking");
    case "WaitingForApproval": {
      const waiting = canvasLabel(state, "bubble_waiting", "Waiting for approval");
      return task ? `${waiting} · ${task}` : waiting;
    }
    case "Error": {
      const error = canvasLabel(state, "bubble_error", "Error");
      return task ? `${error} · ${task}` : error;
    }
    case "Done": {
      const done = canvasLabel(state, "bubble_done", "Done");
      return task ? `${done} · ${task}` : done;
    }
    default:
      return null;
  }
}

function drawBubble(scene: Container, desk: OfficeDesk, x: number, y: number, state: OfficeState): void {
  const text = bubbleTextFor(desk, state);
  if (!text) {
    return;
  }

  const body = bubbleRectAt(x, y, true);
  rect(scene, body.x, body.y, body.width, body.height, PALETTE.paper, 0.98);
  const border = new Graphics();
  border
    .roundRect(body.x, body.y, body.width, body.height, 4)
    .stroke({ width: 2, color: PALETTE.ink, alpha: 0.8 });
  scene.addChild(border);

  const tail = new Graphics();
  if (body.y < y) {
    tail.moveTo(x + DESK_WIDTH / 2 - 8, body.y + body.height);
    tail.lineTo(x + DESK_WIDTH / 2, body.y + body.height + 12);
    tail.lineTo(x + DESK_WIDTH / 2 + 8, body.y + body.height);
  } else {
    tail.moveTo(x + DESK_WIDTH / 2 - 8, body.y);
    tail.lineTo(x + DESK_WIDTH / 2, body.y - 12);
    tail.lineTo(x + DESK_WIDTH / 2 + 8, body.y);
  }
  tail.fill(PALETTE.paper, 0.98);
  scene.addChild(tail);

  label(
    scene,
    text,
    body.x + body.width / 2,
    body.y + body.height / 2,
    8,
    PALETTE.ink,
    "700",
    0.5,
    body.width - 16
  );
}

function drawApprovalDesk(
  scene: Container,
  current: Session,
  approval: OfficeApprovalDesk,
  selected: boolean,
  deskCount: number
): void {
  const slot = approvalRect(deskCount);
  const hit = approvalHitRect(deskCount);
  const { x, y, width, height } = slot;
  const count = approval.count;
  const accent = approval.paused ? PALETTE.amber : count > 0 ? PALETTE.amber : PALETTE.slate;

  // A review station, not a spare desk: mat, short shadow, teal cabinet, cream counter top.
  rect(scene, x + 16, y + height + 2, width - 32, 8, PALETTE.amber, 0.35);
  rect(scene, x + 8, y + height + 10, width - 16, 8, PALETTE.ink, 0.12);
  rect(scene, x + 24, y + 24, width - 48, height - 24, "#23303a");
  rect(scene, x + 16, y + 8, width - 32, 24, PALETTE.cream);
  const outline = new Graphics();
  outline
    .rect(x + 16, y + 8, width - 32, height - 8)
    .stroke({ width: 2, color: PALETTE.ink, alpha: 0.9 });
  scene.addChild(outline);

  // Brass plate and a shallow paper tray with blank sheets. Sheets are a prop, never a tally.
  rect(scene, x + 28, y + 16, 118, 10, "#b08d57");
  rect(scene, x + width - 104, y + 12, 76, 10, "#c9b48f");
  rect(scene, x + width - 98, y + 8, 58, 4, PALETTE.paper, 0.95);
  rect(scene, x + width - 98, y + 13, 58, 4, PALETTE.paper, 0.85);
  rect(scene, x + width - 98, y + 18, 58, 4, PALETTE.paper, 0.75);

  // Amber lamp: lit above zero, off at zero, steady when paused.
  rect(scene, x + width - 34, y + 16, 3, 16, PALETTE.inkSoft);
  rect(scene, x + width - 42, y + 8, 19, 9, accent, count > 0 ? 0.95 : 0.35);
  rect(scene, x + width - 38, y + 4, 11, 4, accent, count > 0 ? 0.75 : 0.25);

  label(scene, approval.label.toUpperCase(), x + width / 2, y + 50, 10, PALETTE.paper, "700", 0.5);
  label(scene, approval.subtitle.toUpperCase(), x + width / 2, y + 64, 7, "#cbd5e1", "700", 0.5);
  const counter = approvalCounterText(approval.hasRead, count);
  if (counter !== null) {
    label(scene, counter, x + 46, y + 21, 8, "#3b2a16", "700", 0.5);
  }
  label(
    scene,
    truncate(approval.copy, 28),
    x + width / 2,
    y + 88,
    7,
    approval.paused ? "#fde68a" : PALETTE.paper,
    "700",
    0.5
  );

  if (selected) {
    const ring = new Graphics();
    ring.name = "selection-approval";
    ring
      .rect(hit.x, hit.y, hit.width, hit.height)
      .stroke({
        width: SELECTION_RING.deskWidth,
        color: SELECTION_RING.color,
        alpha: current.reducedMotion ? SELECTION_RING.reducedAlpha : SELECTION_RING.alphaHigh
      });
    scene.addChild(ring);

    const markerX = x + width / 2;
    const marker = new Graphics();
    marker.rect(markerX - 10, y - 12, 20, 4).fill(SELECTION_RING.color);
    marker.rect(markerX - 6, y - 8, 12, 4).fill(SELECTION_RING.color);
    marker.rect(markerX - 2, y - 4, 4, 4).fill(SELECTION_RING.color);
    scene.addChild(marker);

    if (!current.reducedMotion) {
      current.animations.push((seconds) => {
        ring.alpha =
          SELECTION_RING.alphaLow +
          (Math.sin(seconds * 5) + 1) * ((SELECTION_RING.alphaHigh - SELECTION_RING.alphaLow) / 2);
      });
    }
  }
}

function drawDeskProps(
  scene: Container,
  current: Session,
  desk: OfficeDesk,
  x: number,
  y: number
): void {
  const dual = hash(desk.agentId) % 2 === 0;
  const monitorName = dual ? "monitor-dual" : "monitor";
  const animation: AnimationId = dual ? "monitor-dual-work" : "monitor-typing";
  const monitorX = dual ? x + 102 : x + 118;
  const monitorY = y + 2;

  // Small props stay at 1x so a 16 px mug reads smaller than the 64 px monitor.
  addSprite(scene, current, "papers", x + 104, y + 34, 1);
  addSprite(scene, current, "pen-cup", x + 104, y + 4, 1);
  addSprite(scene, current, "mug", x + 104, y + 20, 1);
  addSprite(scene, current, "phone", x + 182, y + 6, 1);

  const monitor = addSprite(scene, current, monitorName, monitorX, monitorY);
  if (monitor) {
    if (desk.state === "Working") {
      const frames = current.frameTextures.get(animation);
      const sheet = ANIMATION_BY_ID.get(animation);
      if (frames && sheet) {
        current.animations.push((seconds) => {
          monitor.texture = frames[animationFrame(sheet, seconds, current.reduceMotion)];
        });
      }
    } else {
      const tint = monitorTint(desk.state);
      if (tint) {
        rect(
          scene,
          monitorX + 5,
          monitorY + 3,
          dual ? 86 : 54,
          22,
          tint.color,
          tint.alpha
        );
      }
    }
  }

  addSprite(scene, current, "keyboard", x + 134, y + 38);
  addSprite(scene, current, "mouse-pad", x + 172, y + 44, 1);
}

function monitorTint(state: OfficeAgentState): { color: string; alpha: number } | null {
  switch (state) {
    case "Offline":
      return { color: "#0b1116", alpha: 0.62 };
    case "Idle":
      return { color: PALETTE.slate, alpha: 0.18 };
    case "Thinking":
      return { color: PALETTE.violet, alpha: 0.25 };
    case "WaitingForApproval":
      return { color: PALETTE.amber, alpha: 0.28 };
    case "Error":
      return { color: PALETTE.red, alpha: 0.32 };
    case "Done":
      return { color: PALETTE.done, alpha: 0.25 };
    default:
      return null;
  }
}

function drawWallSign(scene: Container, state: OfficeState): void {
  const x = 744;
  const y = 26;
  const width = 196;
  const height = 54;

  rect(scene, x + 4, y + 6, width, height, PALETTE.ink, 0.18);
  rect(scene, x, y, width, height, "#7c4f2c");
  rect(scene, x + 4, y + 4, width - 8, height - 8, "#ead9be");
  rect(scene, x + 8, y + 8, width - 16, height - 16, "#4c5a4b");
  rect(scene, x + 8, y + 8, width - 16, 4, PALETTE.lime, 0.85);

  label(
    scene,
    truncate((state.projectName || "AgentAtrium").toUpperCase(), 24),
    x + width / 2,
    y + height / 2 + 1,
    9,
    PALETTE.cream,
    "700",
    0.5
  );

  const stamp = snapshotClock(state.snapshotAt);
  const readState = state.liveState === "paused"
    ? canvasLabel(state, "live_paused", "PAUSED")
    : state.liveState === "live"
      ? canvasLabel(state, "live_live", "LIVE")
      : state.liveState === "offline"
        ? canvasLabel(state, "live_offline", "OFFLINE")
        : canvasLabel(state, "live_noread", "NO READ");
  const readColor = state.liveState === "paused"
    ? PALETTE.amber
    : state.liveState === "live"
      ? PALETTE.lime
      : state.liveState === "offline"
        ? PALETTE.red
        : PALETTE.slate;
  label(
    scene,
    stamp ? `${readState} · ${stamp}` : readState,
    x + width / 2,
    y + height + 10,
    7,
    readColor,
    "700",
    0.5
  );
}

function drawClockHands(scene: Container, state: OfficeState): void {
  const clock = snapshotClock(state.snapshotAt);
  if (!clock) {
    return;
  }

  const [hourText, minuteText] = clock.split(":");
  const hour = Number(hourText) % 12;
  const minute = Number(minuteText);
  const hourAngle = ((hour + minute / 60) / 12) * Math.PI * 2 - Math.PI / 2;
  const minuteAngle = (minute / 60) * Math.PI * 2 - Math.PI / 2;
  const centerX = 1328;
  const centerY = 64;

  line(scene, centerX, centerY, centerX + Math.cos(hourAngle) * 10, centerY + Math.sin(hourAngle) * 10, PALETTE.ink, 3, 1);
  line(scene, centerX, centerY, centerX + Math.cos(minuteAngle) * 16, centerY + Math.sin(minuteAngle) * 16, PALETTE.inkSoft, 2, 1);
  rect(scene, centerX - 2, centerY - 2, 4, 4, PALETTE.ink);
}

function addCharacter(
  scene: Container,
  current: Session,
  variant: number,
  frame: number,
  x: number,
  y: number,
  flip: boolean
): Sprite | null {
  const texture = characterFrame(current, variant, frame);
  if (!texture) {
    rect(scene, x - 14, y - 56, 28, 56, PALETTE.offline);
    return null;
  }

  const sprite = new Sprite(texture);
  sprite.anchor.set(0.5, 1);
  sprite.position.set(x, y);
  sprite.scale.set(flip ? -CHARACTER_SCALE : CHARACTER_SCALE, CHARACTER_SCALE);
  scene.addChild(sprite);
  return sprite;
}

function characterFrame(current: Session, variant: number, frame: number): Texture | null {
  const row = current.characters?.[variant % 3];
  return row?.[frame] ?? null;
}

function badge(scene: Container, agent: OfficeAgent, x: number, y: number): void {
  // A tiny lanyard in the persisted agent colour, so the asset character still reads as this
  // agent without generating a sprite per colour.
  rect(scene, x - 4, y - 40, 8, 4, agent.color, 0.95);
  rect(scene, x - 2, y - 36, 4, 6, agent.color, 0.7);
}

function addSprite(
  parent: Container,
  current: Session,
  name: string,
  x: number,
  y: number,
  scale = 2
): Sprite | null {
  const texture = current.textures.get(name);
  if (!texture) {
    rect(parent, x, y, 32 * scale, 32 * scale, PALETTE.screenOff, 0.5);
    return null;
  }

  const sprite = new Sprite(texture);
  sprite.position.set(x, y);
  sprite.scale.set(scale);
  parent.addChild(sprite);
  return sprite;
}

function stateColorFor(state: OfficeAgentState): string {
  switch (state) {
    case "Working":
      return PALETTE.lime;
    case "Thinking":
      return PALETTE.violet;
    case "WaitingForApproval":
      return PALETTE.amber;
    case "Error":
      return PALETTE.red;
    case "Done":
      return PALETTE.done;
    case "Idle":
      return PALETTE.slate;
    default:
      return PALETTE.offline;
  }
}

function stateLabel(state: OfficeAgentState, office: OfficeState): string {
  switch (state) {
    case "Working":
      return canvasLabel(office, "state_working", "Working");
    case "Thinking":
      return canvasLabel(office, "state_thinking", "Thinking");
    case "WaitingForApproval":
      return canvasLabel(office, "state_waiting", "Needs you");
    case "Error":
      return canvasLabel(office, "state_error", "Error");
    case "Done":
      return canvasLabel(office, "state_done", "Done");
    case "Idle":
      return canvasLabel(office, "state_idle", "Idle");
    default:
      return canvasLabel(office, "state_offline", "Offline");
  }
}

/**
 * Uses the row the server derived from the persisted look, so a new look never needs a matching
 * client-side table. A legacy payload without the row keeps the old id hash, so no agent suddenly
 * changes character after an upgrade.
 */
function variantFor(agent: OfficeAgent): number {
  return agent.characterRow ?? hash(agent.id) % 3;
}

function snapshotClock(value?: string | null): string | null {
  if (!value) {
    return null;
  }

  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return null;
  }

  return `${date.getHours().toString().padStart(2, "0")}:${date.getMinutes().toString().padStart(2, "0")}`;
}

function rect(
  parent: Container,
  x: number,
  y: number,
  width: number,
  height: number,
  color: string,
  alpha = 1
): Graphics {
  const graphics = new Graphics();
  graphics.rect(Math.round(x / PIXEL) * PIXEL, Math.round(y / PIXEL) * PIXEL, width, height).fill(color, alpha);
  parent.addChild(graphics);
  return graphics;
}

function line(
  parent: Container,
  x1: number,
  y1: number,
  x2: number,
  y2: number,
  color: string,
  width: number,
  alpha = 1
): Graphics {
  const graphics = new Graphics();
  graphics.moveTo(x1, y1).lineTo(x2, y2).stroke({ width, color, alpha });
  parent.addChild(graphics);
  return graphics;
}

/** The Offline ring: a 4/4 dashed rounded rectangle drawn as short segments. */
function dashedRoundedRect(
  parent: Container,
  rect: { x: number; y: number; width: number; height: number },
  color: string,
  width: number,
  alpha: number,
  dash = 4,
  gap = 4
): void {
  const graphics = new Graphics();
  const right = rect.x + rect.width;
  const bottom = rect.y + rect.height;

  const dashLine = (x1: number, y1: number, x2: number, y2: number): void => {
    const length = Math.hypot(x2 - x1, y2 - y1);
    const ux = (x2 - x1) / length;
    const uy = (y2 - y1) / length;
    for (let cursor = 0; cursor < length; cursor += dash + gap) {
      const end = Math.min(cursor + dash, length);
      graphics
        .moveTo(x1 + ux * cursor, y1 + uy * cursor)
        .lineTo(x1 + ux * end, y1 + uy * end);
    }
  };

  dashLine(rect.x, rect.y, right, rect.y);
  dashLine(right, rect.y, right, bottom);
  dashLine(right, bottom, rect.x, bottom);
  dashLine(rect.x, bottom, rect.x, rect.y);
  graphics.stroke({ width, color, alpha });
  parent.addChild(graphics);
}

function prefersReducedMotion(): boolean {
  return (
    typeof window !== "undefined" &&
    typeof window.matchMedia === "function" &&
    window.matchMedia("(prefers-reduced-motion: reduce)").matches
  );
}

function label(
  parent: Container,
  value: string,
  x: number,
  y: number,
  size: number,
  color: string,
  weight = "400",
  anchorX = 0.5,
  wrapWidth = 0
): Text {
  const text = new Text({
    text: value,
    style: new TextStyle({
      fontFamily: FONT,
      fontSize: size,
      fontWeight: weight,
      fill: color,
      align: "center",
      wordWrap: wrapWidth > 0,
      wordWrapWidth: wrapWidth,
      lineHeight: size + 4
    }),
    textureStyle: { scaleMode: "nearest" }
  });

  text.anchor.set(anchorX, 0.5);
  text.x = Math.round(x);
  text.y = Math.round(y);
  parent.addChild(text);
  return text;
}

function truncate(value: string, length: number): string {
  const cleaned = value.replace(/\s+/g, " ").trim();
  if (cleaned.length <= length) {
    return cleaned;
  }

  return `${cleaned.slice(0, length - 1)}…`;
}

function clamp(value: number, minimum: number, maximum: number): number {
  return Math.max(minimum, Math.min(maximum, value));
}

function hash(value: string): number {
  let result = 0;
  for (let index = 0; index < value.length; index += 1) {
    result = (result * 31 + value.charCodeAt(index)) >>> 0;
  }

  return result;
}
