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
  agents: OfficeAgent[];
};

const DESIGN_WIDTH = 1120;
const DESIGN_HEIGHT = 640;
const DESK_COUNT = 6;

let app: Application | null = null;
let root: Container | null = null;
let scene: Container | null = null;
let host: HTMLElement | null = null;
let resizeHandler: (() => void) | null = null;

export async function init(elementId: string, state: OfficeState): Promise<void> {
  await destroy();

  const element = document.getElementById(elementId);
  if (!element) {
    return;
  }

  host = element;
  app = new Application();
  await app.init({
    background: "#080b11",
    resizeTo: element,
    antialias: true,
    resolution: Math.min(window.devicePixelRatio || 1, 2),
    autoDensity: true
  });

  element.appendChild(app.canvas);

  root = new Container();
  app.stage.addChild(root);

  resizeHandler = () => layout();
  window.addEventListener("resize", resizeHandler);

  draw(state);
  layout();
}

export function update(state: OfficeState): void {
  draw(state);
}

export async function destroy(): Promise<void> {
  if (resizeHandler) {
    window.removeEventListener("resize", resizeHandler);
    resizeHandler = null;
  }

  if (app) {
    try {
      app.destroy(true, { children: true });
    } catch {
      // The renderer may already be gone.
    }
    app = null;
  }

  if (host) {
    host.innerHTML = "";
    host = null;
  }

  root = null;
  scene = null;
}

function layout(): void {
  if (!app || !root) {
    return;
  }

  const scale = Math.min(app.screen.width / DESIGN_WIDTH, app.screen.height / DESIGN_HEIGHT);
  root.scale.set(scale);
  root.x = (app.screen.width - DESIGN_WIDTH * scale) / 2;
  root.y = (app.screen.height - DESIGN_HEIGHT * scale) / 2;
}

function draw(state: OfficeState): void {
  if (!root) {
    return;
  }

  if (scene) {
    root.removeChild(scene);
    scene.destroy({ children: true });
  }

  scene = new Container();
  root.addChild(scene);

  drawShell(scene, state);
  drawFloor(scene);
  drawRooms(scene, state);
  drawDesks(scene, state);
}

function drawShell(target: Container, state: OfficeState): void {
  const shell = new Graphics();
  shell.roundRect(0, 0, DESIGN_WIDTH, DESIGN_HEIGHT, 24).fill("#0b0f17");
  shell
    .roundRect(24, 24, DESIGN_WIDTH - 48, DESIGN_HEIGHT - 48, 18)
    .fill("#0c111a")
    .stroke({ width: 1, color: "#1b2433" });
  target.addChild(shell);

  text(target, "AGENT ATRIUM", 48, 34, 13, "#e2e8f0", "700", 0);
  text(target, "FLOOR 01 / OPERATIONS", 48, 54, 9, "#64748b", "500", 0);
  text(target, state.projectName.toUpperCase(), 1072, 34, 10, "#b8f36b", "600", 1);
}

function drawFloor(target: Container): void {
  const tile = 64;
  const columns = 12;
  const rows = 8;
  const startX = 176;
  const startY = 72;

  const floor = new Graphics();
  floor.roundRect(startX, startY, columns * tile, rows * tile, 14).fill("#0d131e");
  for (let row = 0; row < rows; row += 1) {
    for (let column = 0; column < columns; column += 1) {
      floor
        .rect(startX + column * tile, startY + row * tile, tile, tile)
        .fill((row + column) % 2 === 0 ? "#0e1521" : "#0f1724");
    }
  }
  floor
    .roundRect(startX, startY, columns * tile, rows * tile, 14)
    .stroke({ width: 1, color: "#1a2433" });
  target.addChild(floor);
}

function drawRooms(target: Container, state: OfficeState): void {
  const meeting = new Graphics();
  meeting
    .roundRect(744, 54, 328, 142, 16)
    .fill("#101a2a")
    .stroke({ width: 1, color: "#223149" });
  target.addChild(meeting);
  text(target, "MEETING ROOM", 908, 116, 10, "#6b7f9c", "600", 0.5);
  text(target, "handoffs + reviews", 908, 134, 9, "#46566d", "400", 0.5);

  const approvals = state.agents.filter((agent) => agent.state === "WaitingForApproval").length;
  const frontDesk = new Graphics();
  frontDesk
    .roundRect(48, 430, 104, 150, 16)
    .fill("#1a140b")
    .stroke({ width: 1, color: "#3a2c16" });
  target.addChild(frontDesk);
  text(target, "FRONT", 100, 466, 9, "#b58a3a", "700", 0.5);
  text(target, "DESK", 100, 480, 9, "#b58a3a", "700", 0.5);
  text(
    target,
    approvals > 0 ? `${approvals} waiting` : "clear",
    100,
    524,
    9,
    approvals > 0 ? "#fbbf24" : "#5b4b2c",
    "500",
    0.5
  );

  const coffee = new Graphics();
  coffee
    .roundRect(48, 72, 104, 150, 16)
    .fill("#101820")
    .stroke({ width: 1, color: "#1e2b3a" });
  target.addChild(coffee);
  text(target, "KITCHEN", 100, 108, 9, "#5b6b82", "700", 0.5);
  text(target, "coffee", 100, 126, 9, "#3f4c60", "400", 0.5);
}

function drawDesks(target: Container, state: OfficeState): void {
  const startX = 220;
  const startY = 236;
  const gapX = 240;
  const gapY = 172;
  const deskWidth = 200;
  const deskHeight = 82;

  for (let index = 0; index < DESK_COUNT; index += 1) {
    const column = index % 3;
    const row = Math.floor(index / 3);
    const x = startX + column * gapX;
    const y = startY + row * gapY;
    const agent = state.agents.find((candidate) => candidate.deskIndex === index);

    drawDesk(target, x, y, deskWidth, deskHeight, agent);
  }
}

function drawDesk(
  target: Container,
  x: number,
  y: number,
  width: number,
  height: number,
  agent: OfficeAgent | undefined
): void {
  const accent = agent ? stateColor(agent.state) : "#263247";

  const desk = new Graphics();
  desk
    .roundRect(x, y, width, height, 14)
    .fill(agent ? "#141b27" : "#101722")
    .stroke({ width: 1, color: agent ? "#2a3850" : "#1b2533" });
  desk.roundRect(x + 132, y + 20, 56, 38, 8).fill("#090d14").stroke({ width: 1, color: "#263247" });
  desk.rect(x + 138, y + 26, 44, 26).fill(accent, agent ? 0.22 : 0.06);
  desk.roundRect(x + 12, y + 58, 104, 7, 3).fill("#1e293b");
  target.addChild(desk);

  if (!agent) {
    text(target, "OPEN DESK", x + width / 2, y + 44, 9, "#334155", "600", 0.5);
    return;
  }

  const centerX = x + 56;
  const centerY = y + 42;

  const ring = new Graphics();
  ring.circle(centerX, centerY, 28).stroke({ width: 2, color: accent, alpha: 0.55 });
  ring.circle(centerX, centerY, 21).fill(agent.color);
  target.addChild(ring);
  text(target, agent.initials, centerX, centerY, 9, "#080b11", "800", 0.5);

  text(target, agent.name, x + width / 2, y + 96, 12, "#e2e8f0", "600", 0.5);
  text(target, agent.role.toUpperCase(), x + width / 2, y + 112, 8, "#64748b", "500", 0.5);
  text(target, truncate(agent.task ?? "waiting for work", 26), x + width / 2, y + 128, 8, "#475569", "400", 0.5);
}

function stateColor(state: OfficeAgentState): string {
  switch (state) {
    case "Working":
      return "#b8f36b";
    case "Thinking":
      return "#a78bfa";
    case "WaitingForApproval":
      return "#fbbf24";
    case "Error":
      return "#f87171";
    case "Done":
      return "#34d399";
    case "Idle":
      return "#64748b";
    default:
      return "#475569";
  }
}

function text(
  target: Container,
  value: string,
  x: number,
  y: number,
  size: number,
  color: string,
  weight = "400",
  anchorX = 0.5
): Text {
  const label = new Text({
    text: value,
    style: new TextStyle({
      fontFamily: "JetBrains Mono, ui-monospace, monospace",
      fontSize: size,
      fill: color,
      fontWeight: weight
    })
  });
  label.anchor.set(anchorX, 0.5);
  label.x = x;
  label.y = y;
  target.addChild(label);
  return label;
}

function truncate(value: string, length: number): string {
  if (value.length <= length) {
    return value;
  }
  return `${value.slice(0, length - 1)}…`;
}
