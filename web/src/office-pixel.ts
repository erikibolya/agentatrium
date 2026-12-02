import { Application, Container, Graphics, Text, TextStyle } from "pixi.js";

type OfficeAgentState =
  | "Offline"
  | "Idle"
  | "Thinking"
  | "Working"
  | "WaitingForApproval"
  | "Error"
  | "Done";

type OfficeAgent = {
  id: string;
  name: string;
  role: string;
  state: OfficeAgentState;
  task?: string | null;
  deskIndex: number;
  color: string;
  initials: string;
};

type OfficeState = {
  projectName: string;
  selectedAgentId?: string | null;
  agents: OfficeAgent[];
  snapshotAt?: string | null;
  liveState?: string | null;
};

type DotNetLike = {
  invokeMethodAsync(method: string, ...args: unknown[]): Promise<unknown>;
};

type Camera = {
  x: number;
  y: number;
  scale: number;
};

type HitArea = {
  id: string;
  x: number;
  y: number;
  width: number;
  height: number;
};

type Session = {
  app: Application;
  host: HTMLElement;
  world: Container;
  state: OfficeState;
  dotNet: DotNetLike | null;
  camera: Camera;
  fitScale: number;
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
};

// 1600x900 on a 4 px grid. Everything is drawn at this scale and the camera fits it to the
// viewport; the larger design keeps plaques and task bubbles readable at a normal zoom.
const DESIGN_WIDTH = 1600;
const DESIGN_HEIGHT = 900;
const PIXEL = 4;
const DESK_COUNT = 8;
const DESK_WIDTH = 268;
const DESK_HEIGHT = 112;
const DESK_POSITIONS = [
  { x: 72, y: 520 },
  { x: 392, y: 520 },
  { x: 72, y: 664 },
  { x: 392, y: 664 },
  { x: 1008, y: 520 },
  { x: 1328, y: 520 },
  { x: 1008, y: 664 },
  { x: 1328, y: 664 }
];

// The canvas owns its own pixel palette; the HTML chrome uses the slate/cyan tokens from
// web/src/app.css. Light floor, dark navy wall and bright state accents.
const PALETTE = {
  ink: "#1e293b",
  inkSoft: "#475569",
  outline: "#0f172a",
  wall: "#334155",
  wallTop: "#1e293b",
  wallTrim: "#475569",
  wallLight: "#3f4c63",
  floorA: "#d9dde3",
  floorB: "#cfd4dc",
  floorLine: "#c2c9d3",
  floorAccent: "#bcc4cf",
  window: "#38bdf8",
  windowDeep: "#0ea5e9",
  windowLight: "#bae6fd",
  frame: "#e2e8f0",
  wood: "#b07a4a",
  woodLight: "#d29a63",
  woodDark: "#7c4f2c",
  deskEdge: "#8b5a33",
  screen: "#0f172a",
  screenOff: "#334155",
  screenGlow: "#38bdf8",
  metal: "#94a3b8",
  metalDark: "#64748b",
  white: "#f8fafc",
  cream: "#f1f5f9",
  paper: "#ffffff",
  rugBlue: "#3b82f6",
  rugBlueDark: "#1d4ed8",
  rugOrange: "#f59e0b",
  rugOrangeDark: "#b45309",
  rugLight: "#fde68a",
  sofa: "#475569",
  sofaLight: "#64748b",
  sofaDark: "#334155",
  leaf: "#22c55e",
  leafDark: "#15803d",
  leafLight: "#86efac",
  pot: "#c2703f",
  amber: "#fbbf24",
  cyan: "#38bdf8",
  lime: "#a3e635",
  pink: "#f472b6",
  red: "#f87171",
  done: "#34d399",
  slate: "#94a3b8",
  offline: "#64748b",
  skinA: "#f2c49b",
  skinB: "#d99f74",
  skinC: "#b97a52",
  hairA: "#1f2937",
  hairB: "#5b3a29",
  hairC: "#a16207"
} as const;

const SHIRT_COLORS = ["#38bdf8", "#f472b6", "#fbbf24", "#a3e635", "#34d399", "#fb923c"];

const FONT = "Courier New, ui-monospace, monospace";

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

  const app = new Application();
  await app.init({
    background: "#0f172a",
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
    hits: [],
    animations: [],
    elapsed: 0,
    dragging: false,
    moved: false,
    pointerStartX: 0,
    pointerStartY: 0,
    cameraStartX: 0,
    cameraStartY: 0,
    cleanup: []
  };

  installInput(session);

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
  buildScene(session);
  applyCamera(session);
}

export function setSelection(agentId: string | null): void {
  if (!session) {
    return;
  }

  session.state.selectedAgentId = agentId;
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

  current.host.replaceChildren();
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

    void current.dotNet.invokeMethodAsync("SelectAgentAsync", hit.id).catch(() => {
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
  const padding = 20;
  const scale = Math.max(
    0.12,
    Math.min((width - padding * 2) / DESIGN_WIDTH, (height - padding * 2) / DESIGN_HEIGHT)
  );

  current.fitScale = scale;
  current.camera.scale = scale;
  current.camera.x = (width - DESIGN_WIDTH * scale) / 2;
  current.camera.y = (height - DESIGN_HEIGHT * scale) / 2;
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

  for (let index = current.hits.length - 1; index >= 0; index -= 1) {
    const hit = current.hits[index];
    if (
      worldX >= hit.x &&
      worldX <= hit.x + hit.width &&
      worldY >= hit.y &&
      worldY <= hit.y + hit.height
    ) {
      return hit;
    }
  }

  return null;
}

function buildScene(current: Session): void {
  for (const child of current.world.removeChildren()) {
    child.destroy({ children: true });
  }

  current.hits = [];
  current.animations = [];

  const scene = new Container();
  current.world.addChild(scene);

  drawFloor(scene);
  drawRoomRugs(scene);
  drawLounge(scene);
  drawKitchen(scene);
  drawMeetingRoom(scene);
  drawPlants(scene);
  drawDesks(scene, current);
  drawAgentBubbles(scene, current);
  drawWallSign(scene, current.state);
  drawClockHands(scene, current.state);

  if (current.state.selectedAgentId) {
    current.animations.push((seconds) => {
      const selected = current.state.selectedAgentId;
      const ring = scene.getChildByName(`selection-${selected}`);
      if (ring) {
        ring.alpha = 0.72 + Math.sin(seconds * 5) * 0.22;
      }
    });
  }
}

function drawFloor(scene: Container): void {
  rect(scene, 0, 0, DESIGN_WIDTH, DESIGN_HEIGHT, PALETTE.floorA);

  const tile = 80;
  const wallHeight = 140;
  for (let row = 0; row < Math.ceil((DESIGN_HEIGHT - wallHeight) / tile); row += 1) {
    for (let column = 0; column < Math.ceil(DESIGN_WIDTH / tile); column += 1) {
      const x = column * tile;
      const y = wallHeight + row * tile;
      const tone = (row + column) % 2 === 0 ? PALETTE.floorA : PALETTE.floorB;
      rect(scene, x, y, tile, tile, tone);
      line(scene, x, y + tile, x + tile, y + tile, PALETTE.floorLine, 2, 0.5);
      line(scene, x + tile, y, x + tile, y + tile, PALETTE.floorLine, 2, 0.4);
    }
  }

  // A walkway marks the central aisle between the two desk pods.
  rect(scene, 690, wallHeight, 220, DESIGN_HEIGHT - wallHeight, PALETTE.floorAccent, 0.22);
  line(scene, 690, wallHeight, 690, DESIGN_HEIGHT, PALETTE.floorLine, 3, 0.5);
  line(scene, 910, wallHeight, 910, DESIGN_HEIGHT, PALETTE.floorLine, 3, 0.5);

  // Top wall: dark slate with a lighter trim, cyan windows and the real project sign.
  rect(scene, 0, 0, DESIGN_WIDTH, wallHeight, PALETTE.wall);
  rect(scene, 0, 0, DESIGN_WIDTH, 20, PALETTE.wallTop);
  rect(scene, 0, 116, DESIGN_WIDTH, 24, PALETTE.wallTop);
  rect(scene, 0, 112, DESIGN_WIDTH, 6, PALETTE.wallTrim);
  for (let x = 0; x < DESIGN_WIDTH; x += 128) {
    rect(scene, x + 56, 8, 16, 6, PALETTE.wallLight);
  }

  drawWindow(scene, 72, 36, 300, 64);
  drawWindow(scene, 1128, 36, 300, 64);
  drawClockBase(scene, 1520, 68);
}

function drawWindow(scene: Container, x: number, y: number, width: number, height: number): void {
  rect(scene, x - 10, y - 10, width + 20, height + 20, PALETTE.frame);
  rect(scene, x - 10, y - 10, width + 20, 6, PALETTE.wallLight);
  rect(scene, x, y, width, height, PALETTE.windowDeep);
  rect(scene, x + 6, y + 6, width - 12, height - 24, PALETTE.window);
  rect(scene, x + 18, y + 14, 84, 14, PALETTE.windowLight, 0.9);
  rect(scene, x + 112, y + 32, 36, 10, PALETTE.windowLight, 0.7);
  rect(scene, x + width / 2 - 3, y, 6, height, PALETTE.frame);
  rect(scene, x, y + height / 2 - 3, width, 6, PALETTE.frame);
}

function drawClockBase(scene: Container, x: number, y: number): void {
  rect(scene, x - 34, y - 34, 72, 76, PALETTE.wallTop);
  rect(scene, x - 30, y - 30, 64, 64, PALETTE.cream);
  rect(scene, x - 30, y - 30, 64, 64, PALETTE.white, 0.4);
  for (let index = 0; index < 12; index += 1) {
    const angle = (index / 12) * Math.PI * 2;
    rect(
      scene,
      x + Math.cos(angle) * 24 - 2,
      y + Math.sin(angle) * 24 - 2,
      4,
      4,
      index % 3 === 0 ? PALETTE.ink : PALETTE.inkSoft
    );
  }
  rect(scene, x - 4, y - 4, 8, 8, PALETTE.ink);
}

function drawWallSign(scene: Container, state: OfficeState): void {
  const x = 688;
  const y = 24;
  const width = 224;
  const height = 88;

  rect(scene, x + 6, y + 8, width, height, PALETTE.outline, 0.35);
  rect(scene, x, y, width, height, PALETTE.woodDark);
  rect(scene, x + 6, y + 6, width - 12, height - 12, PALETTE.cream);
  rect(scene, x + 10, y + 10, width - 20, 6, PALETTE.cyan);

  const name = truncate((state.projectName || "AgentAtrium").toUpperCase(), 16);
  label(scene, name, x + width / 2, y + 34, 24, PALETTE.ink, "700", 0.5, width - 28);

  const stamp = snapshotClock(state.snapshotAt);
  const readState =
    state.liveState === "paused"
      ? "PAUSED"
      : state.liveState === "live"
        ? "LIVE"
        : state.liveState === "offline"
          ? "OFFLINE"
          : "NO READ";
  const readColor =
    state.liveState === "paused"
      ? PALETTE.amber
      : state.liveState === "live"
        ? PALETTE.lime
        : state.liveState === "offline"
          ? PALETTE.red
          : PALETTE.slate;
  rect(scene, x + 24, y + 52, width - 48, 24, PALETTE.ink, 0.08);
  label(
    scene,
    stamp ? `${readState} · ${stamp}` : readState,
    x + width / 2,
    y + 64,
    15,
    readColor,
    "700",
    0.5
  );
}

function drawRoomRugs(scene: Container): void {
  // Only two rugs: one blue pod and one orange pod. They separate the desks from the floor
  // without adding props.
  drawRug(scene, 40, 492, 640, 320, PALETTE.rugBlue, PALETTE.rugBlueDark, 0.18);
  drawRug(scene, 976, 492, 620, 320, PALETTE.rugOrange, PALETTE.rugOrangeDark, 0.18);
}

function drawRug(
  scene: Container,
  x: number,
  y: number,
  width: number,
  height: number,
  base: string,
  accent: string,
  alpha: number
): void {
  rect(scene, x, y, width, height, base, alpha);
  rect(scene, x + 10, y + 10, width - 20, height - 20, base, alpha * 0.6);
  line(scene, x + 10, y + 10, x + width - 10, y + 10, accent, 4, alpha + 0.2);
  line(scene, x + 10, y + height - 10, x + width - 10, y + height - 10, accent, 4, alpha + 0.2);
}

function drawLounge(scene: Container): void {
  rect(scene, 56, 196, 440, 152, PALETTE.rugOrange, 0.22);
  rect(scene, 56, 196, 440, 8, PALETTE.rugOrangeDark, 0.5);
  rect(scene, 56, 340, 440, 8, PALETTE.rugOrangeDark, 0.5);

  // Sofa against the left wall.
  rect(scene, 96, 212, 272, 28, PALETTE.sofaDark);
  rect(scene, 84, 238, 296, 60, PALETTE.sofa);
  rect(scene, 84, 238, 24, 68, PALETTE.sofaDark);
  rect(scene, 356, 238, 24, 68, PALETTE.sofaDark);
  rect(scene, 108, 250, 120, 36, PALETTE.sofaLight);
  rect(scene, 236, 250, 120, 36, PALETTE.sofaLight);
  rect(scene, 108, 300, 248, 14, PALETTE.sofaDark);
  rect(scene, 120, 314, 16, 12, PALETTE.woodDark);
  rect(scene, 328, 314, 16, 12, PALETTE.woodDark);

  // Side table with a lamp.
  rect(scene, 398, 258, 58, 12, PALETTE.woodLight);
  rect(scene, 402, 270, 6, 48, PALETTE.woodDark);
  rect(scene, 446, 270, 6, 48, PALETTE.woodDark);
  rect(scene, 420, 214, 4, 44, PALETTE.metalDark);
  rect(scene, 402, 198, 40, 22, PALETTE.cream);
  rect(scene, 408, 203, 28, 12, PALETTE.amber, 0.8);
  rect(scene, 404, 262, 46, 4, PALETTE.metalDark);

  roomLabel(scene, "LOUNGE", 276, 158, 196);
}

function drawKitchen(scene: Container): void {
  // Counter and cabinets against the wall. No vending machine or loose mugs.
  rect(scene, 584, 206, 388, 86, PALETTE.woodDark);
  rect(scene, 584, 206, 388, 8, PALETTE.woodLight);
  rect(scene, 584, 288, 388, 12, PALETTE.wood);
  rect(scene, 592, 220, 80, 58, PALETTE.woodLight, 0.5);
  rect(scene, 680, 220, 80, 58, PALETTE.woodLight, 0.5);
  rect(scene, 768, 220, 80, 58, PALETTE.woodLight, 0.5);

  rect(scene, 600, 190, 220, 16, PALETTE.metal);
  rect(scene, 610, 194, 92, 8, PALETTE.metalDark);
  rect(scene, 648, 172, 6, 20, PALETTE.metal);
  rect(scene, 642, 166, 18, 6, PALETTE.metal);

  // Fridge.
  rect(scene, 1000, 190, 76, 138, PALETTE.metal);
  rect(scene, 1006, 196, 64, 56, PALETTE.white, 0.6);
  rect(scene, 1006, 258, 64, 62, PALETTE.white, 0.4);
  rect(scene, 1058, 206, 5, 24, PALETTE.metalDark);
  rect(scene, 1058, 268, 5, 24, PALETTE.metalDark);
  rect(scene, 1012, 330, 52, 5, PALETTE.metalDark);

  // Coffee machine on the counter.
  rect(scene, 856, 218, 56, 58, PALETTE.outline);
  rect(scene, 864, 226, 40, 20, PALETTE.metalDark);
  rect(scene, 870, 230, 28, 10, PALETTE.window, 0.8);
  rect(scene, 872, 254, 20, 14, PALETTE.cream);

  roomLabel(scene, "KITCHEN", 820, 158, 208);
}

function drawMeetingRoom(scene: Container): void {
  // Whiteboard on the wall.
  rect(scene, 1160, 196, 252, 78, PALETTE.woodDark);
  rect(scene, 1166, 202, 240, 66, PALETTE.paper);
  rect(scene, 1178, 214, 108, 5, PALETTE.inkSoft);
  rect(scene, 1178, 226, 154, 5, PALETTE.inkSoft);
  rect(scene, 1178, 238, 84, 5, PALETTE.inkSoft);
  rect(scene, 1316, 214, 46, 28, PALETTE.window, 0.5);
  rect(scene, 1326, 228, 18, 5, PALETTE.ink, 0.5);

  // Table and chairs.
  const chair = (x: number, y: number): void => {
    rect(scene, x, y, 34, 14, PALETTE.outline);
    rect(scene, x + 5, y + 14, 24, 10, PALETTE.metalDark);
    rect(scene, x + 7, y + 24, 5, 8, PALETTE.outline);
    rect(scene, x + 22, y + 24, 5, 8, PALETTE.outline);
  };
  chair(1204, 292);
  chair(1302, 292);
  chair(1400, 292);
  chair(1204, 348);
  chair(1302, 348);
  chair(1400, 348);

  rect(scene, 1180, 314, 300, 32, PALETTE.woodDark);
  rect(scene, 1176, 306, 308, 14, PALETTE.woodLight);
  rect(scene, 1176, 320, 308, 24, PALETTE.wood);
  rect(scene, 1200, 344, 10, 18, PALETTE.woodDark);
  rect(scene, 1450, 344, 10, 18, PALETTE.woodDark);
  rect(scene, 1248, 312, 32, 8, PALETTE.paper);
  rect(scene, 1340, 310, 20, 12, PALETTE.pink);

  roomLabel(scene, "MEETING", 1320, 158, 216);
}

function roomLabel(
  scene: Container,
  text: string,
  centerX: number,
  y: number,
  width: number
): void {
  rect(scene, centerX - width / 2 + 4, y + 4, width, 40, PALETTE.outline, 0.18);
  rect(scene, centerX - width / 2, y, width, 40, PALETTE.cream);
  rect(scene, centerX - width / 2, y, width, 5, PALETTE.cyan);
  rect(scene, centerX - width / 2, y, 4, 40, PALETTE.ink, 0.25);
  rect(scene, centerX + width / 2 - 4, y, 4, 40, PALETTE.ink, 0.25);
  label(scene, text, centerX, y + 22, 30, PALETTE.ink, "700", 0.5);
}

function drawPlants(scene: Container): void {
  drawPottedPlant(scene, 456, 240, 1);
  drawPottedPlant(scene, 1512, 236, 1);
}

function drawPottedPlant(scene: Container, x: number, y: number, scale: number): void {
  const width = 44 * scale;
  const height = 78 * scale;

  rect(scene, x + 8 * scale, y + height - 22 * scale, width - 16 * scale, 22 * scale, PALETTE.pot);
  rect(scene, x + 4 * scale, y + height - 26 * scale, width - 8 * scale, 8 * scale, PALETTE.woodDark);
  rect(scene, x + width / 2 - 2, y + 18 * scale, 4, height - 40 * scale, PALETTE.leafDark);

  const leaves = [
    [-18, 4, 16, 20],
    [2, 0, 16, 24],
    [-24, 20, 18, 18],
    [8, 22, 18, 20],
    [-10, 32, 20, 18],
    [0, 40, 20, 16]
  ];

  for (let index = 0; index < leaves.length; index += 1) {
    const [offsetX, offsetY, leafWidth, leafHeight] = leaves[index];
    const color = index % 2 === 0 ? PALETTE.leaf : PALETTE.leafDark;
    rect(
      scene,
      x + width / 2 + offsetX * scale,
      y + offsetY * scale,
      leafWidth * scale,
      leafHeight * scale,
      color
    );
    if (index % 3 === 0) {
      rect(
        scene,
        x + width / 2 + (offsetX + 4) * scale,
        y + (offsetY + 4) * scale,
        4 * scale,
        8 * scale,
        PALETTE.leafLight
      );
    }
  }
}

function drawDesks(scene: Container, current: Session): void {
  for (let index = 0; index < DESK_COUNT; index += 1) {
    const position = DESK_POSITIONS[index];
    const agent = current.state.agents.find((candidate) => candidate.deskIndex === index);
    const selected = agent !== undefined && agent.id === current.state.selectedAgentId;
    drawDesk(scene, current, position.x, position.y, agent, selected);
  }
}

function drawDesk(
  scene: Container,
  current: Session,
  x: number,
  y: number,
  agent: OfficeAgent | undefined,
  selected: boolean
): void {
  const width = DESK_WIDTH;
  const height = DESK_HEIGHT;
  const stateColor = agent ? stateColorFor(agent.state) : PALETTE.offline;

  // Deep shadow keeps the wood desk separate from the light floor.
  rect(scene, x + 8, y + 10, width, height, PALETTE.outline, 0.22);

  if (agent) {
    drawCharacter(scene, current, x, y, agent);
  }

  // Desk surface.
  rect(scene, x, y, width, height, PALETTE.wood);
  rect(scene, x, y, width, 10, PALETTE.woodLight);
  rect(scene, x, y + height - 10, width, 10, PALETTE.deskEdge);
  rect(scene, x, y, 10, height, PALETTE.woodLight, 0.65);
  rect(scene, x + width - 10, y, 10, height, PALETTE.woodDark, 0.8);

  // Monitor.
  const monitorX = x + width - 104;
  const monitorY = y + 10;
  rect(scene, monitorX + 6, monitorY + 6, 78, 50, PALETTE.outline, 0.25);
  rect(scene, monitorX, monitorY, 78, 50, PALETTE.outline);
  rect(scene, monitorX + 5, monitorY + 5, 68, 38, agent ? PALETTE.screen : PALETTE.screenOff);
  if (agent) {
    const screenTone =
      agent.state === "Idle" || agent.state === "Offline" ? PALETTE.screenOff : stateColor;
    rect(scene, monitorX + 10, monitorY + 10, 56, 6, screenTone, 0.85);
    rect(scene, monitorX + 10, monitorY + 21, 38, 4, screenTone, 0.6);
    rect(scene, monitorX + 10, monitorY + 29, 46, 4, screenTone, 0.45);
    if (agent.state === "Working") {
      const blink = new Graphics();
      blink.rect(monitorX + 54, monitorY + 31, 10, 4).fill(PALETTE.screenGlow);
      scene.addChild(blink);
      current.animations.push((seconds) => {
        blink.alpha = Math.floor(seconds * 6) % 2 === 0 ? 1 : 0.25;
      });
    }
  }
  rect(scene, monitorX + 30, monitorY + 50, 18, 8, PALETTE.metalDark);
  rect(scene, monitorX + 20, monitorY + 58, 38, 5, PALETTE.outline);

  // Keyboard.
  rect(scene, x + width - 94, y + height - 46, 76, 8, PALETTE.outline);
  for (let key = 0; key < 6; key += 1) {
    rect(scene, x + width - 88 + key * 12, y + height - 43, 8, 4, PALETTE.metal);
  }

  if (agent?.state === "Working") {
    const skin = skinFor(agent.id);
    const leftHand = new Graphics();
    leftHand.rect(x + width - 86, y + height - 56, 10, 8).fill(skin);
    const rightHand = new Graphics();
    rightHand.rect(x + width - 68, y + height - 56, 10, 8).fill(skin);
    scene.addChild(leftHand);
    scene.addChild(rightHand);
    current.animations.push((seconds) => {
      const phase = Math.floor(seconds * 5) % 2;
      leftHand.y = phase === 0 ? 0 : -5;
      rightHand.y = phase === 0 ? -5 : 0;
    });
  }

  // Papers on the left of the desk.
  rect(scene, x + 16, y + 14, 30, 22, agent ? PALETTE.cream : PALETTE.wallTrim);
  rect(scene, x + 50, y + 18, 42, 6, PALETTE.paper);
  rect(scene, x + 50, y + 28, 30, 5, PALETTE.outline, 0.25);
  if (agent) {
    rect(scene, x + 16, y + 14, 30, 4, stateColor, 0.8);
  }

  // Selection ring and marker use the cyan accent, matching the HTML chrome.
  if (selected) {
    const ring = new Graphics();
    ring.name = `selection-${agent?.id ?? ""}`;
    ring
      .rect(x - 12, y - 86, width + 24, height + 112)
      .stroke({ width: 5, color: PALETTE.cyan, alpha: 0.95 });
    ring.rect(x - 20, y - 94, 28, 5).fill(PALETTE.cyan);
    ring.rect(x + width - 8, y - 94, 28, 5).fill(PALETTE.cyan);
    scene.addChild(ring);

    const marker = new Graphics();
    marker.rect(x + width / 2 - 16, y - 108, 32, 6).fill(PALETTE.cyan);
    marker.rect(x + width / 2 - 10, y - 102, 20, 6).fill(PALETTE.cyan);
    marker.rect(x + width / 2 - 4, y - 96, 8, 6).fill(PALETTE.cyan);
    scene.addChild(marker);
  }

  // Large name plaque on the desk apron. Both rows keep the same readable size.
  const tagX = x + 10;
  const tagY = y + height - 38;
  const tagWidth = width - 20;
  const tagHeight = 30;
  rect(scene, tagX + 4, tagY + 4, tagWidth, tagHeight, PALETTE.outline, 0.22);
  rect(scene, tagX, tagY, tagWidth, tagHeight, selected ? PALETTE.cyan : PALETTE.cream);
  rect(scene, tagX, tagY, tagWidth, 4, selected ? PALETTE.windowLight : PALETTE.paper, 0.9);
  rect(scene, tagX, tagY + tagHeight - 4, tagWidth, 4, selected ? PALETTE.windowDeep : PALETTE.ink, 0.25);
  rect(scene, tagX, tagY, 3, tagHeight, PALETTE.outline, 0.35);
  rect(scene, tagX + tagWidth - 3, tagY, 3, tagHeight, PALETTE.outline, 0.35);

  if (agent) {
    const chipWidth = stateLabel(agent.state).length * 8 + 16;
    const chipX = tagX + tagWidth - chipWidth - 6;
    rect(scene, chipX, tagY + 6, chipWidth, 18, stateColor, agent.state === "Idle" ? 0.35 : 1);
    label(
      scene,
      stateLabel(agent.state).toUpperCase(),
      chipX + chipWidth / 2,
      tagY + 15,
      15,
      PALETTE.outline,
      "700",
      0.5
    );
    label(
      scene,
      truncate(agent.name, 10),
      tagX + 10,
      tagY + 15,
      22,
      selected ? PALETTE.outline : PALETTE.ink,
      "700",
      0
    );

    current.hits.push({
      id: agent.id,
      x: x - 16,
      y: y - 188,
      width: width + 32,
      height: height + 270
    });
  } else {
    label(scene, "OPEN DESK", tagX + tagWidth / 2, tagY + 15, 18, PALETTE.inkSoft, "700", 0.5);
  }
}

function drawCharacter(
  scene: Container,
  current: Session,
  x: number,
  y: number,
  agent: OfficeAgent
): void {
  const centerX = x + 92;
  const skin = skinFor(agent.id);
  const hair = hairFor(agent.name);
  const shirt = shirtFor(agent);
  const offline = agent.state === "Offline";

  // Chair back behind the character.
  rect(scene, centerX - 34, y - 76, 68, 46, PALETTE.outline, 0.22);
  rect(scene, centerX - 30, y - 72, 60, 42, offline ? PALETTE.offline : PALETTE.sofaDark);

  // Dark silhouette/outline so the character never blends into the desk.
  rect(scene, centerX - 22, y - 38, 44, 34, PALETTE.outline);
  rect(scene, centerX - 18, y - 34, 36, 28, offline ? PALETTE.offline : shirt);
  rect(scene, centerX - 18, y - 34, 36, 6, PALETTE.white, 0.22);
  rect(scene, centerX - 4, y - 26, 8, 20, PALETTE.outline, 0.32);

  // Head and hair with a 2-3 px dark outline.
  rect(scene, centerX - 16, y - 66, 32, 30, PALETTE.outline);
  rect(scene, centerX - 13, y - 63, 26, 24, skin);
  rect(scene, centerX - 16, y - 68, 32, 9, hair);
  rect(scene, centerX - 16, y - 63, 7, 12, hair);
  rect(scene, centerX + 9, y - 63, 7, 12, hair);
  rect(scene, centerX - 8, y - 54, 5, 5, PALETTE.outline);
  rect(scene, centerX + 4, y - 54, 5, 5, PALETTE.outline);
  rect(scene, centerX - 3, y - 46, 10, 4, PALETTE.inkSoft, 0.7);

  // Arms rest on the desk.
  rect(scene, centerX - 28, y - 28, 10, 22, PALETTE.outline);
  rect(scene, centerX - 26, y - 26, 6, 18, skin);
  rect(scene, centerX + 18, y - 28, 10, 22, PALETTE.outline);
  rect(scene, centerX + 20, y - 26, 6, 18, skin);

  if (offline) {
    return;
  }

  if (agent.state === "Thinking") {
    const dots: Graphics[] = [];
    for (let index = 0; index < 3; index += 1) {
      const dot = new Graphics();
      dot.rect(centerX - 22 + index * 14, y - 88, 8, 8).fill(PALETTE.pink);
      scene.addChild(dot);
      dots.push(dot);
    }

    current.animations.push((seconds) => {
      dots.forEach((dot, index) => {
        dot.y = -Math.abs(Math.sin(seconds * 2 + index * 0.6)) * 10;
        dot.alpha = 0.55 + Math.abs(Math.cos(seconds * 2 + index * 0.6)) * 0.45;
      });
    });
  }

  if (agent.state === "WaitingForApproval" || agent.state === "Error") {
    const hand = new Graphics();
    hand.rect(centerX + 30, y - 30, 10, 28).fill(skin);
    hand.rect(centerX + 30, y - 38, 10, 10).fill(skin);
    scene.addChild(hand);
    current.animations.push((seconds) => {
      hand.y = Math.floor(seconds * 3) % 2 === 0 ? 0 : -5;
    });
  }
}

function drawAgentBubbles(scene: Container, current: Session): void {
  for (let index = 0; index < DESK_COUNT; index += 1) {
    const agent = current.state.agents.find((candidate) => candidate.deskIndex === index);
    if (!agent) {
      continue;
    }

    const position = DESK_POSITIONS[index];
    const selected = agent.id === current.state.selectedAgentId;
    drawAgentBubble(
      scene,
      current,
      position.x,
      position.y,
      DESK_WIDTH,
      DESK_HEIGHT,
      agent,
      stateColorFor(agent.state),
      selected
    );
  }
}

function drawAgentBubble(
  scene: Container,
  current: Session,
  x: number,
  y: number,
  width: number,
  deskHeight: number,
  agent: OfficeAgent,
  accent: string,
  selected: boolean
): void {
  const task = agent.task?.trim() ?? "";
  const bubbleWidth = selected ? 340 : 270;
  const bubbleHeight = selected ? 96 : 60;
  const secondRow = y >= 600;
  const bubbleX = clamp(x + width / 2 - bubbleWidth / 2, 16, DESIGN_WIDTH - bubbleWidth - 16);
  const bubbleY = secondRow
    ? y + deskHeight + 16
    : selected
      ? y - 168
      : y - 120;

  const tone =
    agent.state === "WaitingForApproval"
      ? PALETTE.amber
      : agent.state === "Error"
        ? PALETTE.red
        : agent.state === "Done"
          ? PALETTE.done
          : selected
            ? PALETTE.cyan
            : accent;

  const showBubble =
    selected ||
    agent.state === "WaitingForApproval" ||
    agent.state === "Error" ||
    agent.state === "Done" ||
    task.length > 0;

  if (!showBubble) {
    return;
  }

  // Dark shadow and a 4 px outline keep bubbles readable over the light floor.
  rect(scene, bubbleX + 6, bubbleY + 8, bubbleWidth, bubbleHeight, PALETTE.outline, 0.28);
  rect(scene, bubbleX, bubbleY, bubbleWidth, bubbleHeight, PALETTE.paper);
  const outline = new Graphics();
  outline
    .rect(bubbleX, bubbleY, bubbleWidth, bubbleHeight)
    .stroke({ width: 4, color: PALETTE.outline, alpha: 1 });
  scene.addChild(outline);
  rect(scene, bubbleX, bubbleY, 10, bubbleHeight, tone);

  if (secondRow) {
    rect(scene, bubbleX + bubbleWidth / 2 - 12, bubbleY - 6, 24, 6, PALETTE.outline);
    rect(scene, bubbleX + bubbleWidth / 2 - 6, bubbleY - 12, 12, 6, PALETTE.outline);
  } else {
    rect(scene, bubbleX + bubbleWidth / 2 - 12, bubbleY + bubbleHeight, 24, 6, PALETTE.outline);
    rect(scene, bubbleX + bubbleWidth / 2 - 6, bubbleY + bubbleHeight + 6, 12, 6, PALETTE.outline);
  }

  if (selected) {
    label(
      scene,
      truncate(task || "No current task", 48),
      bubbleX + bubbleWidth / 2 + 4,
      bubbleY + 36,
      22,
      PALETTE.ink,
      "700",
      0.5,
      bubbleWidth - 40
    );
    label(
      scene,
      `${agent.name.toUpperCase()} · ${stateLabel(agent.state).toUpperCase()}`,
      bubbleX + bubbleWidth / 2 + 4,
      bubbleY + 70,
      16,
      PALETTE.inkSoft,
      "700",
      0.5,
      bubbleWidth - 32
    );
    if (agent.state === "Done") {
      drawCheck(scene, bubbleX + bubbleWidth - 34, bubbleY + 14, PALETTE.done);
    }
    current.animations.push((seconds) => {
      outline.alpha = 0.86 + Math.sin(seconds * 4) * 0.14;
    });
    return;
  }

  const text =
    agent.state === "WaitingForApproval"
      ? truncate(task || "Needs your approval", 30)
      : agent.state === "Error"
        ? truncate(task || "Run failed", 30)
        : agent.state === "Done"
          ? truncate(task || "Task done", 30)
          : truncate(task, 30);

  label(scene, text, bubbleX + bubbleWidth / 2 + 4, bubbleY + 30, 20, PALETTE.ink, "700", 0.5, bubbleWidth - 30);

  if (agent.state === "Done") {
    drawCheck(scene, bubbleX + bubbleWidth - 28, bubbleY + 12, PALETTE.done);
  }

  if (agent.state === "WaitingForApproval" || agent.state === "Error") {
    rect(scene, bubbleX + bubbleWidth - 28, bubbleY + 12, 16, 16, accent);
    label(scene, "!", bubbleX + bubbleWidth - 20, bubbleY + 20, 16, PALETTE.outline, "700", 0.5);
  }
}

function drawCheck(scene: Container, x: number, y: number, color: string): void {
  rect(scene, x, y + 6, 6, 6, color);
  rect(scene, x + 6, y + 12, 6, 6, color);
  rect(scene, x + 12, y + 6, 6, 6, color);
  rect(scene, x + 18, y, 6, 6, color);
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
  const centerX = 1520;
  const centerY = 68;

  line(scene, centerX, centerY, centerX + Math.cos(hourAngle) * 16, centerY + Math.sin(hourAngle) * 16, PALETTE.ink, 5, 1);
  line(scene, centerX, centerY, centerX + Math.cos(minuteAngle) * 24, centerY + Math.sin(minuteAngle) * 24, PALETTE.inkSoft, 3, 1);
  rect(scene, centerX - 3, centerY - 3, 6, 6, PALETTE.ink);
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

function skinFor(id: string): string {
  return [PALETTE.skinA, PALETTE.skinB, PALETTE.skinC][hash(id) % 3];
}

function hairFor(name: string): string {
  return [PALETTE.hairA, PALETTE.hairB, PALETTE.hairC][hash(name) % 3];
}

function shirtFor(agent: OfficeAgent): string {
  const color = agent.color?.trim() ?? "";
  if (/^#[0-9a-f]{6}$/i.test(color) && luminance(color) >= 0.38) {
    return color;
  }

  return SHIRT_COLORS[hash(agent.id) % SHIRT_COLORS.length];
}

function luminance(hex: string): number {
  const value = Number.parseInt(hex.slice(1), 16);
  const red = (value >> 16) & 0xff;
  const green = (value >> 8) & 0xff;
  const blue = value & 0xff;
  return (0.2126 * red + 0.7152 * green + 0.0722 * blue) / 255;
}

function stateColorFor(state: OfficeAgentState): string {
  switch (state) {
    case "Working":
      return PALETTE.lime;
    case "Thinking":
      return PALETTE.pink;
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

function stateLabel(state: OfficeAgentState): string {
  switch (state) {
    case "Working":
      return "Working";
    case "Thinking":
      return "Thinking";
    case "WaitingForApproval":
      return "Needs you";
    case "Error":
      return "Error";
    case "Done":
      return "Done";
    case "Idle":
      return "Idle";
    default:
      return "Offline";
  }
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
  graphics
    .rect(Math.round(x / PIXEL) * PIXEL, Math.round(y / PIXEL) * PIXEL, width, height)
    .fill(color, alpha);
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
      lineHeight: size + 6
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
