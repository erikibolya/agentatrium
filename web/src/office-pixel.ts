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

const DESIGN_WIDTH = 1280;
const DESIGN_HEIGHT = 720;
const PIXEL = 4;
const DESK_COUNT = 8;
const DESK_WIDTH = 196;
const DESK_HEIGHT = 80;
const DESK_POSITIONS = [
  { x: 72, y: 376 },
  { x: 320, y: 376 },
  { x: 72, y: 504 },
  { x: 320, y: 504 },
  { x: 704, y: 376 },
  { x: 952, y: 376 },
  { x: 704, y: 504 },
  { x: 952, y: 504 }
];

const PALETTE = {
  ink: "#2b2622",
  inkSoft: "#574b40",
  wall: "#f6eddc",
  wallShade: "#ead9be",
  wallDark: "#d8c3a0",
  trim: "#bda987",
  floorA: "#e9dcc2",
  floorB: "#e1d0b2",
  floorLine: "#d2bf9d",
  floorAccent: "#d8c7a7",
  window: "#86cdf2",
  windowDeep: "#5fb4e0",
  windowLight: "#d9f1ff",
  frame: "#fdfaf1",
  wood: "#b57946",
  woodLight: "#d49c66",
  woodDark: "#7c4f2c",
  deskEdge: "#8b5a33",
  screen: "#23303a",
  screenOff: "#3b4850",
  screenGlow: "#7cd9c0",
  metal: "#8d9aa4",
  metalDark: "#5b6871",
  white: "#fdf9ee",
  cream: "#f6edd9",
  paper: "#fffdf4",
  rugRed: "#c9735f",
  rugRedDark: "#a75a4b",
  rugCream: "#e8c9a6",
  rugTeal: "#5f8c8c",
  rugTealDark: "#487171",
  sofa: "#6f8fa3",
  sofaLight: "#9db9ca",
  sofaDark: "#4f6d80",
  leaf: "#5c9c5c",
  leafDark: "#3f7a48",
  leafLight: "#83b96c",
  pot: "#b46c4c",
  amber: "#fbbf24",
  lime: "#b8f36b",
  red: "#f87171",
  violet: "#a78bfa",
  done: "#34d399",
  slate: "#94a3b8",
  offline: "#64748b",
  skinA: "#f2c49b",
  skinB: "#d99f74",
  skinC: "#b97a52",
  hairA: "#3b2d29",
  hairB: "#6b4a34",
  hairC: "#a87435"
} as const;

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
  const padding = 24;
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
  drawEmptyRow(scene);
  drawAgentBubbles(scene, current);
  drawWallSign(scene, current.state);
  drawClockHands(scene, current.state);

  if (current.state.selectedAgentId) {
    current.animations.push((seconds) => {
      const selected = current.state.selectedAgentId;
      const ring = scene.getChildByName(`selection-${selected}`);
      if (ring) {
        ring.alpha = 0.7 + Math.sin(seconds * 5) * 0.25;
      }
    });
  }
}

function drawFloor(scene: Container): void {
  rect(scene, 0, 0, DESIGN_WIDTH, DESIGN_HEIGHT, PALETTE.floorA);

  const tile = 40;
  const wallHeight = 128;
  for (let row = 0; row < Math.ceil((DESIGN_HEIGHT - wallHeight) / tile); row += 1) {
    for (let column = 0; column < Math.ceil(DESIGN_WIDTH / tile); column += 1) {
      const x = column * tile;
      const y = wallHeight + row * tile;
      const tone = (row + column) % 2 === 0 ? PALETTE.floorA : PALETTE.floorB;
      rect(scene, x, y, tile, tile, tone);
      line(scene, x, y + tile, x + tile, y + tile, PALETTE.floorLine, 1, 0.45);
      line(scene, x + tile, y, x + tile, y + tile, PALETTE.floorLine, 1, 0.35);
    }
  }

  // A slightly darker walkway in front of the desks.
  rect(scene, 0, 604, DESIGN_WIDTH, 12, PALETTE.floorLine, 0.4);
  rect(scene, 0, 616, DESIGN_WIDTH, 104, PALETTE.floorAccent, 0.35);

  // Top wall.
  rect(scene, 0, 0, DESIGN_WIDTH, 128, PALETTE.wall);
  rect(scene, 0, 0, DESIGN_WIDTH, 8, PALETTE.wallShade);
  rect(scene, 0, 120, DESIGN_WIDTH, 8, PALETTE.wallDark);
  rect(scene, 0, 112, DESIGN_WIDTH, 8, PALETTE.trim);
  for (let x = 0; x < DESIGN_WIDTH; x += 64) {
    rect(scene, x + 28, 12, 8, 4, PALETTE.wallShade);
  }

  drawWindow(scene, 64, 28, 248, 64);
  drawWindow(scene, 464, 28, 248, 64);
  drawWindow(scene, 920, 28, 248, 64);

  // Wall clock, hands are set by the scene after the state is known.
  drawClockBase(scene, 884, 60);
}

function drawWindow(scene: Container, x: number, y: number, width: number, height: number): void {
  rect(scene, x - 8, y - 8, width + 16, height + 16, PALETTE.frame);
  rect(scene, x - 8, y - 8, width + 16, 4, PALETTE.wallShade);
  rect(scene, x, y, width, height, PALETTE.windowDeep);
  rect(scene, x + 4, y + 4, width - 8, height - 20, PALETTE.window);
  rect(scene, x + 12, y + 10, 64, 12, PALETTE.windowLight, 0.9);
  rect(scene, x + 84, y + 26, 28, 8, PALETTE.windowLight, 0.7);
  rect(scene, x + width / 2 - 2, y, 4, height, PALETTE.frame);
  rect(scene, x, y + height / 2 - 2, width, 4, PALETTE.frame);
  line(scene, x - 8, y + height + 8, x + width + 8, y + height + 8, PALETTE.wallDark, 2, 0.55);
}

function drawClockBase(scene: Container, x: number, y: number): void {
  rect(scene, x - 24, y - 24, 52, 56, PALETTE.woodDark);
  rect(scene, x - 22, y - 22, 44, 44, PALETTE.cream);
  rect(scene, x - 22, y - 22, 44, 44, PALETTE.white, 0.35);
  rect(scene, x - 4, y - 2, 8, 8, PALETTE.ink);
}

function drawWallSign(scene: Container, state: OfficeState): void {
  const x = 720;
  const y = 30;
  const width = 124;
  const height = 48;

  rect(scene, x + 4, y + 6, width, height, PALETTE.ink, 0.18);
  rect(scene, x, y, width, height, PALETTE.woodDark);
  rect(scene, x + 4, y + 4, width - 8, height - 8, PALETTE.wallShade);
  rect(scene, x + 8, y + 8, width - 16, height - 16, "#4c5a4b");
  rect(scene, x + 8, y + 8, width - 16, 4, PALETTE.lime, 0.85);

  const name = truncate((state.projectName || "AgentAtrium").toUpperCase(), 18);
  label(scene, name, x + width / 2, y + height / 2 + 2, 9, PALETTE.cream, "700", 0.5);

  const stamp = snapshotClock(state.snapshotAt);
  const readState = state.liveState === "paused"
    ? "PAUSED"
    : state.liveState === "live"
      ? "LIVE"
      : state.liveState === "offline"
        ? "OFFLINE"
        : "NO READ";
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
    y + height + 12,
    7,
    readColor,
    "700",
    0.5
  );
}

function drawRoomRugs(scene: Container): void {
  drawRug(scene, 40, 240, 328, 120, PALETTE.rugRed, PALETTE.rugCream, true);
  drawRug(scene, 912, 248, 328, 76, PALETTE.rugTeal, PALETTE.rugCream, false);
  drawRug(scene, 40, 368, 544, 244, PALETTE.rugTeal, PALETTE.rugCream, false);
  drawRug(scene, 696, 368, 544, 244, PALETTE.rugRed, PALETTE.rugCream, true);
}

function drawRug(
  scene: Container,
  x: number,
  y: number,
  width: number,
  height: number,
  base: string,
  accent: string,
  warm: boolean
): void {
  rect(scene, x, y, width, height, base);
  rect(scene, x + 8, y + 8, width - 16, height - 16, base, 0.85);
  line(scene, x + 8, y + 8, x + width - 8, y + 8, accent, 4, 0.9);
  line(scene, x + 8, y + height - 8, x + width - 8, y + height - 8, accent, 4, 0.9);
  line(scene, x + 8, y + 8, x + 8, y + height - 8, accent, 4, 0.65);
  line(scene, x + width - 8, y + 8, x + width - 8, y + height - 8, accent, 4, 0.65);

  const step = warm ? 32 : 48;
  for (let offset = x + 24; offset < x + width - 24; offset += step) {
    rect(scene, offset, y + 20, 8, 8, accent, 0.5);
    if (height > 200) {
      rect(scene, offset, y + height - 28, 8, 8, accent, 0.5);
    }
  }
}

function drawLounge(scene: Container): void {
  // Bookshelf against the wall.
  rect(scene, 48, 136, 104, 104, PALETTE.woodDark);
  rect(scene, 52, 140, 96, 96, PALETTE.wood);
  for (let shelf = 0; shelf < 3; shelf += 1) {
    const shelfY = 144 + shelf * 30;
    rect(scene, 56, shelfY + 24, 88, 4, PALETTE.woodDark);
    for (let book = 0; book < 7; book += 1) {
      const colors = [PALETTE.rugRed, PALETTE.windowDeep, PALETTE.violet, PALETTE.amber, PALETTE.leafLight];
      const bookHeight = 12 + ((book + shelf) % 3) * 4;
      rect(scene, 60 + book * 12, shelfY + 24 - bookHeight, 8, bookHeight, colors[(book + shelf) % colors.length]);
    }
  }

  // Floor lamp.
  rect(scene, 160, 172, 4, 68, PALETTE.metalDark);
  rect(scene, 148, 236, 28, 4, PALETTE.metalDark);
  rect(scene, 144, 148, 36, 24, PALETTE.cream);
  rect(scene, 148, 152, 28, 16, "#ffe9a8");

  // Sofa.
  rect(scene, 180, 260, 168, 24, PALETTE.sofaDark);
  rect(scene, 172, 276, 184, 40, PALETTE.sofa);
  rect(scene, 172, 276, 16, 44, PALETTE.sofaDark);
  rect(scene, 340, 276, 16, 44, PALETTE.sofaDark);
  rect(scene, 188, 284, 72, 24, PALETTE.sofaLight);
  rect(scene, 264, 284, 72, 24, PALETTE.sofaLight);
  rect(scene, 188, 312, 148, 12, PALETTE.sofaDark);
  rect(scene, 188, 328, 8, 8, PALETTE.woodDark);
  rect(scene, 328, 328, 8, 8, PALETTE.woodDark);

  // Coffee table and mug.
  rect(scene, 216, 348, 96, 12, PALETTE.woodLight);
  rect(scene, 216, 360, 96, 4, PALETTE.woodDark);
  rect(scene, 224, 364, 6, 12, PALETTE.woodDark);
  rect(scene, 298, 364, 6, 12, PALETTE.woodDark);
  rect(scene, 244, 338, 12, 10, PALETTE.white);
  rect(scene, 256, 340, 4, 6, PALETTE.white);

  drawPottedPlant(scene, 368, 284, 1);
  label(scene, "LOUNGE", 204, 232, 7, PALETTE.inkSoft, "700", 0.5);
}

function drawKitchen(scene: Container): void {
  // Backsplash.
  rect(scene, 448, 136, 320, 44, PALETTE.cream);
  for (let x = 448; x < 768; x += 20) {
    for (let y = 136; y < 180; y += 16) {
      rect(scene, x + 4, y + 4, 12, 8, PALETTE.wallShade);
    }
  }

  // Vending machine.
  rect(scene, 400, 168, 52, 120, "#c45c4e");
  rect(scene, 404, 172, 44, 84, "#2f3c44");
  rect(scene, 408, 176, 36, 68, "#8fd7e8");
  for (let row = 0; row < 3; row += 1) {
    for (let column = 0; column < 4; column += 1) {
      const colors = [PALETTE.amber, PALETTE.rugRed, PALETTE.lime, PALETTE.white];
      rect(scene, 412 + column * 8, 182 + row * 20, 4, 8, colors[(row + column) % colors.length]);
    }
    rect(scene, 406, 196 + row * 20, 40, 2, PALETTE.ink, 0.5);
  }
  rect(scene, 416, 268, 20, 8, PALETTE.ink);
  rect(scene, 410, 280, 32, 4, PALETTE.wallDark);

  // Counter and cabinets.
  rect(scene, 464, 184, 304, 72, PALETTE.wood);
  rect(scene, 464, 184, 304, 8, PALETTE.woodLight);
  rect(scene, 456, 176, 320, 12, PALETTE.white);
  rect(scene, 456, 188, 320, 4, PALETTE.metal);
  for (let x = 472; x < 752; x += 48) {
    rect(scene, x, 200, 40, 44, PALETTE.woodLight, 0.65);
    rect(scene, x + 32, 214, 4, 8, PALETTE.metalDark);
  }

  // Sink.
  rect(scene, 568, 174, 72, 16, PALETTE.metal);
  rect(scene, 576, 178, 56, 8, PALETTE.metalDark);
  rect(scene, 600, 158, 4, 16, PALETTE.metal);
  rect(scene, 596, 154, 12, 4, PALETTE.metal);

  // Coffee machine.
  rect(scene, 680, 140, 40, 40, PALETTE.ink);
  rect(scene, 684, 144, 32, 16, PALETTE.metalDark);
  rect(scene, 688, 148, 24, 8, PALETTE.screenGlow, 0.8);
  rect(scene, 692, 166, 16, 10, PALETTE.cream);

  // Mugs.
  rect(scene, 524, 160, 12, 12, PALETTE.rugRed);
  rect(scene, 536, 164, 4, 4, PALETTE.rugRed);
  rect(scene, 760, 164, 12, 12, PALETTE.windowDeep);

  // Fridge.
  rect(scene, 780, 144, 64, 116, PALETTE.metal);
  rect(scene, 784, 148, 56, 44, PALETTE.white, 0.5);
  rect(scene, 784, 196, 56, 60, PALETTE.white, 0.35);
  rect(scene, 820, 156, 4, 24, PALETTE.metalDark);
  rect(scene, 820, 204, 4, 24, PALETTE.metalDark);
  rect(scene, 788, 252, 48, 4, PALETTE.metalDark);

  drawPottedPlant(scene, 828, 170, 1);
  label(scene, "KITCHEN", 604, 226, 7, PALETTE.inkSoft, "700", 0.5);
}

function drawMeetingRoom(scene: Container): void {
  // Glass partition hint.
  rect(scene, 904, 136, 360, 4, PALETTE.windowLight, 0.8);
  rect(scene, 904, 136, 4, 164, PALETTE.windowLight, 0.45);
  rect(scene, 1260, 136, 4, 164, PALETTE.windowLight, 0.45);

  // Whiteboard on a stand.
  rect(scene, 944, 152, 184, 68, PALETTE.woodDark);
  rect(scene, 948, 156, 176, 60, PALETTE.white);
  rect(scene, 956, 164, 76, 4, PALETTE.inkSoft);
  rect(scene, 956, 174, 112, 4, PALETTE.inkSoft);
  rect(scene, 956, 184, 64, 4, PALETTE.inkSoft);
  rect(scene, 1048, 164, 40, 24, PALETTE.window, 0.5);
  rect(scene, 1060, 174, 16, 4, PALETTE.ink, 0.5);
  rect(scene, 956, 220, 4, 28, PALETTE.metalDark);
  rect(scene, 1112, 220, 4, 28, PALETTE.metalDark);

  // Chairs around the table.
  const chair = (x: number, y: number): void => {
    rect(scene, x, y, 28, 12, PALETTE.ink);
    rect(scene, x + 4, y + 12, 20, 8, PALETTE.metalDark);
    rect(scene, x + 6, y + 20, 4, 8, PALETTE.ink);
    rect(scene, x + 18, y + 20, 4, 8, PALETTE.ink);
  };
  chair(1008, 236);
  chair(1064, 232);
  chair(1120, 236);
  chair(1008, 292);
  chair(1064, 296);
  chair(1120, 292);

  // Long table.
  rect(scene, 968, 256, 216, 36, PALETTE.woodDark);
  rect(scene, 964, 252, 224, 12, PALETTE.woodLight);
  rect(scene, 964, 264, 224, 24, PALETTE.wood);
  rect(scene, 984, 288, 8, 16, PALETTE.woodDark);
  rect(scene, 1160, 288, 8, 16, PALETTE.woodDark);
  rect(scene, 1040, 270, 24, 8, PALETTE.paper);
  rect(scene, 1096, 268, 16, 12, PALETTE.rugRed);

  drawPottedPlant(scene, 1204, 258, 1);
  label(scene, "MEETING", 1092, 232, 7, PALETTE.inkSoft, "700", 0.5);
}

function drawPlants(scene: Container): void {
  drawPottedPlant(scene, 116, 648, 1);
  drawPottedPlant(scene, 460, 648, 1);
  drawPottedPlant(scene, 756, 648, 1);
  drawPottedPlant(scene, 1188, 640, 1);
  drawPottedPlant(scene, 628, 328, 1);
  drawPottedPlant(scene, 16, 328, 1);
  drawPottedPlant(scene, 1224, 328, 1);
}

function drawPottedPlant(scene: Container, x: number, y: number, scale: number): void {
  const width = 40 * scale;
  const height = 72 * scale;

  rect(scene, x + 8 * scale, y + height - 20 * scale, width - 16 * scale, 20 * scale, PALETTE.pot);
  rect(scene, x + 4 * scale, y + height - 24 * scale, width - 8 * scale, 8 * scale, PALETTE.woodDark);
  rect(scene, x + width / 2 - 2, y + 16 * scale, 4, height - 36 * scale, PALETTE.leafDark);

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
      rect(scene, x + width / 2 + (offsetX + 4) * scale, y + (offsetY + 4) * scale, 4 * scale, 8 * scale, PALETTE.leafLight);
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

  // Rug shadow under the work cell.
  rect(scene, x + 4, y + height + 28, width - 8, 10, PALETTE.ink, 0.08);

  if (agent) {
    drawCharacter(scene, current, x, y, agent);
  }

  // Desk shadow and surface.
  rect(scene, x + 4, y + 6, width, height, PALETTE.ink, 0.13);
  rect(scene, x, y, width, height, PALETTE.wood);
  rect(scene, x, y, width, 8, PALETTE.woodLight);
  rect(scene, x, y + height - 8, width, 8, PALETTE.deskEdge);
  rect(scene, x, y, 8, height, PALETTE.woodLight, 0.7);
  rect(scene, x + width - 8, y, 8, height, PALETTE.woodDark, 0.8);

  // Monitor.
  const monitorX = x + width - 78;
  const monitorY = y + 8;
  rect(scene, monitorX + 4, monitorY + 4, 60, 40, PALETTE.ink, 0.18);
  rect(scene, monitorX, monitorY, 60, 38, PALETTE.ink);
  rect(scene, monitorX + 4, monitorY + 4, 52, 28, agent ? PALETTE.screen : PALETTE.screenOff);
  if (agent) {
    const screenTone = agent.state === "Idle" || agent.state === "Offline" ? PALETTE.screenOff : stateColor;
    rect(scene, monitorX + 8, monitorY + 8, 44, 4, screenTone, 0.8);
    rect(scene, monitorX + 8, monitorY + 16, 28, 3, screenTone, 0.55);
    rect(scene, monitorX + 8, monitorY + 22, 36, 3, screenTone, 0.4);
    if (agent.state === "Working") {
      const blink = new Graphics();
      blink.rect(monitorX + 42, monitorY + 25, 8, 3).fill(PALETTE.screenGlow);
      scene.addChild(blink);
      current.animations.push((seconds) => {
        blink.alpha = Math.floor(seconds * 6) % 2 === 0 ? 1 : 0.25;
      });
    }
  }
  rect(scene, monitorX + 24, monitorY + 38, 12, 6, PALETTE.metalDark);
  rect(scene, monitorX + 16, monitorY + 44, 28, 4, PALETTE.ink);

  // Keyboard and desk clutter.
  rect(scene, x + width - 66, y + height - 28, 58, 6, PALETTE.ink);
  for (let key = 0; key < 6; key += 1) {
    rect(scene, x + width - 62 + key * 9, y + height - 26, 6, 3, PALETTE.metal);
  }
  if (agent?.state === "Working") {
    const skin = skinFor(agent.id);
    const leftHand = new Graphics();
    leftHand.rect(x + width - 60, y + height - 32, 8, 6).fill(skin);
    const rightHand = new Graphics();
    rightHand.rect(x + width - 46, y + height - 32, 8, 6).fill(skin);
    scene.addChild(leftHand);
    scene.addChild(rightHand);
    current.animations.push((seconds) => {
      const phase = Math.floor(seconds * 5) % 2;
      leftHand.y = phase === 0 ? 0 : -4;
      rightHand.y = phase === 0 ? -4 : 0;
    });
  }
  rect(scene, x + 18, y + 12, 14, 12, agent ? PALETTE.cream : PALETTE.wallShade);
  rect(scene, x + 32, y + 14, 4, 6, agent ? PALETTE.cream : PALETTE.wallShade);
  rect(scene, x + 48, y + 16, 24, 4, PALETTE.paper);
  rect(scene, x + 48, y + 22, 16, 3, PALETTE.ink, 0.25);

  // Coffee cup and its steam.
  if (agent && (agent.state === "Idle" || agent.state === "Working")) {
    rect(scene, x + 82, y + 14, 12, 10, PALETTE.white);
    rect(scene, x + 94, y + 16, 4, 6, PALETTE.white);
    rect(scene, x + 84, y + 16, 8, 4, PALETTE.woodDark);
    const steam = new Graphics();
    steam.rect(x + 86, y + 6, 4, 4).fill(PALETTE.white, 0.7);
    steam.rect(x + 90, y - 2, 4, 4).fill(PALETTE.white, 0.45);
    scene.addChild(steam);
    current.animations.push((seconds) => {
      const bob = Math.floor(seconds * 2) % 2;
      steam.y = bob === 0 ? 0 : -4;
      steam.alpha = 0.5 + bob * 0.35;
    });
  }

  // Selection ring and marker.
  if (selected) {
    const ring = new Graphics();
    ring.name = `selection-${agent?.id ?? ""}`;
    ring
      .rect(x - 8, y - 52, width + 16, height + 72)
      .stroke({ width: 3, color: PALETTE.lime, alpha: 0.9 });
    ring
      .rect(x - 14, y - 58, 18, 3)
      .fill(PALETTE.lime);
    ring
      .rect(x + width - 4, y - 58, 18, 3)
      .fill(PALETTE.lime);
    scene.addChild(ring);

    const marker = new Graphics();
    marker.rect(x + width / 2 - 10, y - 66, 20, 4).fill(PALETTE.lime);
    marker.rect(x + width / 2 - 6, y - 62, 12, 4).fill(PALETTE.lime);
    marker.rect(x + width / 2 - 2, y - 58, 4, 4).fill(PALETTE.lime);
    scene.addChild(marker);
  }

  // Name plaque on the desk apron. Keeping it inside the desk keeps the first row legible
  // behind the second row in the two-row pods.
  const tagX = x + 8;
  const tagY = y + height - 28;
  const tagWidth = 118;
  const tagHeight = 20;
  rect(scene, tagX, tagY, tagWidth, tagHeight, selected ? PALETTE.lime : PALETTE.cream);
  rect(scene, tagX, tagY, tagWidth, 3, selected ? "#e6ffbe" : PALETTE.white, 0.8);
  rect(scene, tagX, tagY + tagHeight - 3, tagWidth, 3, selected ? "#8fbf4e" : PALETTE.trim);
  rect(scene, tagX, tagY, 2, tagHeight, PALETTE.ink, 0.18);
  rect(scene, tagX + tagWidth - 2, tagY, 2, tagHeight, PALETTE.ink, 0.18);

  if (agent) {
    const chipWidth = stateLabel(agent.state).length * 4 + 12;
    const chipX = tagX + tagWidth - chipWidth - 4;
    rect(scene, chipX, tagY + 4, chipWidth, 12, stateColor, agent.state === "Idle" ? 0.22 : 0.9);
    rect(scene, chipX + 2, tagY + 8, 4, 4, stateColor);
    label(
      scene,
      stateLabel(agent.state).toUpperCase(),
      chipX + 8,
      tagY + 10,
      6,
      agent.state === "Idle" || agent.state === "Offline" ? PALETTE.inkSoft : PALETTE.ink,
      "700",
      0
    );
    label(
      scene,
      truncate(agent.name, 11),
      tagX + 6,
      tagY + 10,
      8,
      PALETTE.ink,
      "700",
      0
    );

    current.hits.push({
      id: agent.id,
      x: x - 10,
      y: y - 56,
      width: width + 20,
      height: height + 100
    });
  } else {
    label(scene, "OPEN DESK", tagX + tagWidth / 2, tagY + 10, 7, PALETTE.inkSoft, "700", 0.5);
  }
}

function drawCharacter(
  scene: Container,
  current: Session,
  x: number,
  y: number,
  agent: OfficeAgent
): void {
  const centerX = x + 62;
  const skin = skinFor(agent.id);
  const hair = hairFor(agent.name);
  const offline = agent.state === "Offline";

  // Chair back.
  rect(scene, centerX - 26, y - 50, 52, 36, PALETTE.ink, 0.22);
  rect(scene, centerX - 22, y - 46, 44, 32, offline ? PALETTE.offline : PALETTE.sofaDark);

  // Body.
  rect(scene, centerX - 18, y - 18, 36, 26, offline ? PALETTE.offline : agent.color);
  rect(scene, centerX - 18, y - 18, 36, 5, PALETTE.white, 0.18);
  rect(scene, centerX - 4, y - 12, 8, 20, PALETTE.ink, 0.12);

  // Head and hair.
  rect(scene, centerX - 12, y - 40, 24, 22, skin);
  rect(scene, centerX - 14, y - 44, 28, 8, hair);
  rect(scene, centerX - 14, y - 40, 6, 10, hair);
  rect(scene, centerX + 8, y - 40, 6, 10, hair);
  rect(scene, centerX - 8, y - 32, 4, 4, PALETTE.ink);
  rect(scene, centerX + 4, y - 32, 4, 4, PALETTE.ink);
  rect(scene, centerX - 2, y - 24, 8, 3, PALETTE.inkSoft, 0.65);

  if (offline) {
    return;
  }

  // Floating dots while thinking.
  if (agent.state === "Thinking") {
    const dots: Graphics[] = [];
    for (let index = 0; index < 3; index += 1) {
      const dot = new Graphics();
      dot.rect(centerX - 18 + index * 10, y - 58, 6, 6).fill(PALETTE.violet);
      scene.addChild(dot);
      dots.push(dot);
    }

    current.animations.push((seconds) => {
      dots.forEach((dot, index) => {
        dot.y = -Math.abs(Math.sin(seconds * 2 + index * 0.6)) * 8;
        dot.alpha = 0.55 + Math.abs(Math.cos(seconds * 2 + index * 0.6)) * 0.45;
      });
    });
  }

  // A waiting agent raises one hand.
  if (agent.state === "WaitingForApproval" || agent.state === "Error") {
    const hand = new Graphics();
    hand.rect(centerX + 20, y - 22, 8, 20).fill(skin);
    hand.rect(centerX + 20, y - 28, 8, 8).fill(skin);
    scene.addChild(hand);
    current.animations.push((seconds) => {
      hand.y = Math.floor(seconds * 3) % 2 === 0 ? 0 : -4;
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
  const bubbleWidth = selected ? 280 : 156;
  const bubbleHeight = selected ? 64 : 30;
  const secondRow = y >= 500;
  const bubbleBelowDesk = secondRow;
  const bubbleX = clamp(
    x + width / 2 - bubbleWidth / 2,
    12,
    DESIGN_WIDTH - bubbleWidth - 12
  );
  const bubbleY = bubbleBelowDesk
    ? y + deskHeight + 16
    : selected
      ? y - 140
      : y - 104;
  const tone =
    agent.state === "WaitingForApproval"
      ? PALETTE.amber
      : agent.state === "Error"
        ? PALETTE.red
        : agent.state === "Done"
          ? PALETTE.done
          : selected
            ? PALETTE.lime
            : PALETTE.cream;

  const showBubble =
    selected ||
    agent.state === "WaitingForApproval" ||
    agent.state === "Error" ||
    agent.state === "Done" ||
    task.length > 0;

  if (!showBubble) {
    return;
  }

  if (!selected && task.length === 0 && agent.state === "Working") {
    return;
  }

  rect(scene, bubbleX + 4, bubbleY + 4, bubbleWidth, bubbleHeight, PALETTE.ink, 0.16);
  rect(scene, bubbleX, bubbleY, bubbleWidth, bubbleHeight, PALETTE.white);
  rect(scene, bubbleX, bubbleY, bubbleWidth, 4, tone, 0.9);
  rect(scene, bubbleX, bubbleY, 4, bubbleHeight, tone, 0.9);
  rect(scene, bubbleX + bubbleWidth - 4, bubbleY, 4, bubbleHeight, tone, 0.9);
  rect(scene, bubbleX, bubbleY + bubbleHeight - 4, bubbleWidth, 4, tone, 0.9);

  if (bubbleBelowDesk) {
    // The tail points up to the second-row desk; the bubble sits under the desk apron and
    // visually belongs to that row instead of covering the first-row plaques.
    rect(scene, bubbleX + bubbleWidth / 2 - 8, bubbleY - 4, 16, 4, PALETTE.white);
    rect(scene, bubbleX + bubbleWidth / 2 - 4, bubbleY - 8, 8, 4, PALETTE.white);
    rect(scene, bubbleX + bubbleWidth / 2 - 4, bubbleY - 12, 4, 4, PALETTE.white);
  } else {
    rect(scene, bubbleX + bubbleWidth / 2 - 8, bubbleY + bubbleHeight, 16, 4, PALETTE.white);
    rect(scene, bubbleX + bubbleWidth / 2 - 4, bubbleY + bubbleHeight + 4, 8, 4, PALETTE.white);
    rect(scene, bubbleX + bubbleWidth / 2 - 4, bubbleY + bubbleHeight + 8, 4, 4, PALETTE.white);
  }

  if (selected) {
    label(
      scene,
      truncate(task || "No current task", 68),
      bubbleX + bubbleWidth / 2,
      bubbleY + 24,
      9,
      PALETTE.ink,
      "700",
      0.5,
      bubbleWidth - 20
    );
    label(
      scene,
      `${agent.name.toUpperCase()} · ${stateLabel(agent.state).toUpperCase()}`,
      bubbleX + bubbleWidth / 2,
      bubbleY + 50,
      7,
      PALETTE.inkSoft,
      "700",
      0.5
    );
    if (agent.state === "Done") {
      drawCheck(scene, bubbleX + bubbleWidth - 24, bubbleY + 8, PALETTE.done);
    }
    return;
  }

  const text =
    agent.state === "WaitingForApproval"
      ? truncate(task || "Needs your approval", 28)
      : agent.state === "Error"
        ? truncate(task || "Run failed", 28)
        : agent.state === "Done"
          ? truncate(task || "Task done", 28)
          : truncate(task, 28);

  const textColor = agent.state === "WaitingForApproval" || agent.state === "Error" ? PALETTE.ink : PALETTE.inkSoft;
  label(scene, text, bubbleX + bubbleWidth / 2, bubbleY + 17, 7, textColor, "700", 0.5, bubbleWidth - 16);

  if (agent.state === "Done") {
    drawCheck(scene, bubbleX + bubbleWidth - 22, bubbleY + 7, PALETTE.done);
  }

  if (agent.state === "WaitingForApproval" || agent.state === "Error") {
    rect(scene, bubbleX + bubbleWidth - 18, bubbleY + 8, 10, 10, accent);
    label(scene, "!", bubbleX + bubbleWidth - 13, bubbleY + 13, 8, PALETTE.ink, "700", 0.5);
  }
}

function drawCheck(scene: Container, x: number, y: number, color: string): void {
  rect(scene, x, y + 4, 4, 4, color);
  rect(scene, x + 4, y + 8, 4, 4, color);
  rect(scene, x + 8, y + 4, 4, 4, color);
  rect(scene, x + 12, y, 4, 4, color);
}

function drawEmptyRow(scene: Container): void {
  const positions = [236, 532, 828];

  for (const x of positions) {
    const y = 632;
    const width = 196;
    const height = 52;

    rect(scene, x + 4, y + 6, width, height, PALETTE.ink, 0.1);
    rect(scene, x, y, width, height, PALETTE.wood);
    rect(scene, x, y, width, 6, PALETTE.woodLight);
    rect(scene, x, y + height - 8, width, 8, PALETTE.deskEdge);
    rect(scene, x + 16, y + 12, 36, 22, PALETTE.screenOff);
    rect(scene, x + 62, y + 16, 24, 4, PALETTE.ink, 0.25);
    rect(scene, x + 16, y + 40, 164, 6, PALETTE.ink, 0.18);
    rect(scene, x + 8, y + height + 8, width - 16, 18, PALETTE.cream);
    rect(scene, x + 8, y + height + 22, width - 16, 4, PALETTE.trim);
    label(scene, "OPEN DESK", x + width / 2, y + height + 16, 7, PALETTE.inkSoft, "700", 0.5);
  }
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
  const centerX = 884;
  const centerY = 62;

  line(scene, centerX, centerY, centerX + Math.cos(hourAngle) * 10, centerY + Math.sin(hourAngle) * 10, PALETTE.ink, 3, 1);
  line(scene, centerX, centerY, centerX + Math.cos(minuteAngle) * 16, centerY + Math.sin(minuteAngle) * 16, PALETTE.inkSoft, 2, 1);
  rect(scene, centerX - 2, centerY - 2, 4, 4, PALETTE.ink);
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
