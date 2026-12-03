/**
 * Deterministic, presentation-only idle life for the office canvas.
 *
 * The server derives the plan from the stable agent id, the persisted AgentState and the
 * persisted StateChangedAt epoch. This module only picks the slot for the current moment and
 * maps it to a sprite and a floor position. It never invents a task, a run or a meeting.
 */

export type IdleActivityId =
  | "coffee"
  | "lounge"
  | "fridge"
  | "tableTennis"
  | "waterCooler"
  | "windowGaze";

export type IdleSlot = {
  id: IdleActivityId;
  label: string;
};

export type IdlePlan = {
  seed: string;
  epochMilliseconds: number;
  slotSeconds: number;
  partnerAgentId?: string | null;
  slots: IdleSlot[];
};

export type IdleSpot = {
  x: number;
  y: number;
  frame: number;
  flip: boolean;
  label: string;
};

/** Character-sheet columns. Keep in sync with web/tools/generate-office-assets.py. */
export const CHARACTER_POSES = {
  idle: 0,
  workingA: 1,
  workingB: 2,
  thinking: 3,
  waiting: 4,
  done: 5,
  coffee: 6,
  newspaperA: 7,
  newspaperB: 8,
  tableTennis: 9,
  fridge: 10,
  waterCooler: 11,
  windowGaze: 12,
  walkA: 13,
  walkB: 14
} as const;

const ACTIVITY_FRAMES: Record<IdleActivityId, number> = {
  coffee: CHARACTER_POSES.coffee,
  lounge: CHARACTER_POSES.newspaperA,
  fridge: CHARACTER_POSES.fridge,
  tableTennis: CHARACTER_POSES.tableTennis,
  waterCooler: CHARACTER_POSES.waterCooler,
  windowGaze: CHARACTER_POSES.windowGaze
};

const ACTIVITY_SPOTS: Record<Exclude<IdleActivityId, "tableTennis">, { x: number; y: number; label: string }> = {
  coffee: { x: 620, y: 372, label: "COFFEE" },
  lounge: { x: 250, y: 388, label: "LOUNGE" },
  fridge: { x: 800, y: 372, label: "FRIDGE" },
  waterCooler: { x: 470, y: 372, label: "WATER COOLER" },
  windowGaze: { x: 150, y: 300, label: "WINDOW" }
};

const TABLE_TENNIS_LEFT = { x: 900, y: 420 };
const TABLE_TENNIS_RIGHT = { x: 1048, y: 420 };

export function currentIdleSlot(
  plan: IdlePlan,
  nowMilliseconds: number
): { slot: IdleSlot; index: number; progress: number } | null {
  if (!plan.slots || plan.slots.length === 0) {
    return null;
  }

  const slotSeconds = Math.max(1, plan.slotSeconds || 12);
  const elapsedSeconds = Math.max(0, (nowMilliseconds - plan.epochMilliseconds) / 1000);
  const raw = Math.floor(elapsedSeconds / slotSeconds);
  const index = ((raw % plan.slots.length) + plan.slots.length) % plan.slots.length;
  const progress = (elapsedSeconds % slotSeconds) / slotSeconds;

  return { slot: plan.slots[index], index, progress };
}

export function idleSpot(
  plan: IdlePlan,
  agentId: string,
  nowMilliseconds: number
): IdleSpot | null {
  const current = currentIdleSlot(plan, nowMilliseconds);
  if (!current) {
    return null;
  }

  const activity = current.slot.id;

  if (activity === "tableTennis") {
    // The partner id is stable per pair, so both players always take opposite ends.
    const partner = plan.partnerAgentId ?? "";
    const left = agentId.localeCompare(partner) <= 0;
    const seat = left ? TABLE_TENNIS_LEFT : TABLE_TENNIS_RIGHT;
    return {
      x: seat.x,
      y: seat.y,
      frame: CHARACTER_POSES.tableTennis,
      flip: !left,
      label: "TABLE TENNIS"
    };
  }

  const base = ACTIVITY_SPOTS[activity];
  const jitterX = stableOffset(`${plan.seed}|${agentId}|${activity}|x`, 97) - 16;
  const jitterY = stableOffset(`${plan.seed}|${agentId}|${activity}|y`, 25) - 12;
  const walking = current.progress < 0.12;
  const frame = walking
    ? current.index % 2 === 0
      ? CHARACTER_POSES.walkA
      : CHARACTER_POSES.walkB
    : activity === "lounge" && current.progress > 0.5
      ? CHARACTER_POSES.newspaperB
      : ACTIVITY_FRAMES[activity];

  return {
    x: base.x + jitterX,
    y: base.y + jitterY,
    frame,
    flip: stableOffset(`${plan.seed}|${agentId}|face`, 2) === 0,
    label: base.label
  };
}

function stableOffset(value: string, modulo: number): number {
  let hash = 0;
  for (let index = 0; index < value.length; index += 1) {
    hash = (hash * 31 + value.charCodeAt(index)) >>> 0;
  }

  return hash % modulo;
}
