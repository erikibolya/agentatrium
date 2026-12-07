import test from "node:test";
import assert from "node:assert/strict";
import {
  CHARACTER_POSES,
  IDLE_ACTIVITY_FRAMES,
  IDLE_ACTIVITY_IDS,
  STATE_FRAME_PLANS,
  poseFrame,
  stateFrames
} from "../test-dist/office-idle.mjs";

const STATES = [
  "Offline",
  "Idle",
  "Thinking",
  "Working",
  "WaitingForApproval",
  "Error",
  "Done"
];

test("all seven persisted states map to a visible character frame", () => {
  assert.equal(Object.keys(STATE_FRAME_PLANS).length, STATES.length);

  for (const state of STATES) {
    const plan = stateFrames(state);
    assert.ok(plan.frames.length >= 1, `${state} has a frame`);
    for (const frame of plan.frames) {
      assert.ok(Number.isInteger(frame), `${state} frame is an index`);
      assert.ok(frame >= 0 && frame < 17, `${state} frame is on the sheet`);
    }
    assert.ok(plan.rate >= 1);
  }
});

test("Offline, Error and WaitingForApproval use visibly different poses", () => {
  const offline = stateFrames("Offline").frames;
  const error = stateFrames("Error").frames;
  const waiting = stateFrames("WaitingForApproval").frames;

  assert.notDeepEqual(offline, error);
  assert.notDeepEqual(offline, waiting);
  assert.notDeepEqual(error, waiting);
  assert.deepEqual(offline, [CHARACTER_POSES.offline]);
  assert.deepEqual(error, [CHARACTER_POSES.error]);
  assert.deepEqual(waiting, [CHARACTER_POSES.waiting]);
});

test("Working keeps the stepped typing pair", () => {
  const working = stateFrames("Working");
  assert.deepEqual(working.frames, [CHARACTER_POSES.workingA, CHARACTER_POSES.workingB]);
  assert.ok(working.rate >= 4 && working.rate <= 8);
});

test("the typing pair advances when live and holds the still pose under reduced motion", () => {
  // The bug this fences: indexing the plan object instead of its frames array left the desk
  // character frozen, and reduced motion never stopped the swap.
  const seen = new Set();
  for (let tick = 0; tick < 8; tick += 1) {
    seen.add(poseFrame("Working", tick / 4, false));
  }
  assert.equal(seen.size, 2, "a live Working character uses both typing poses");

  for (const seconds of [0, 0.25, 0.75, 1.5, 2.9]) {
    assert.equal(
      poseFrame("Working", seconds, true),
      CHARACTER_POSES.workingA,
      `reduced motion holds the still pose at ${seconds}s`
    );
  }

  for (const state of STATES) {
    assert.equal(
      poseFrame(state, 1.5, true),
      stateFrames(state).frames[0],
      `${state} holds its first frame under reduced motion`
    );
  }
});

test("all six idle activities still map to their character frames", () => {
  assert.equal(IDLE_ACTIVITY_IDS.length, 6);
  assert.deepEqual([...IDLE_ACTIVITY_IDS], [
    "coffee",
    "lounge",
    "fridge",
    "tableTennis",
    "waterCooler",
    "windowGaze"
  ]);

  for (const activity of IDLE_ACTIVITY_IDS) {
    const frame = IDLE_ACTIVITY_FRAMES[activity];
    assert.ok(Number.isInteger(frame), `${activity} has a frame`);
    assert.ok(frame >= 0 && frame < 17, `${activity} frame is on the sheet`);
  }

  assert.equal(IDLE_ACTIVITY_FRAMES.coffee, CHARACTER_POSES.coffee);
  assert.equal(IDLE_ACTIVITY_FRAMES.lounge, CHARACTER_POSES.newspaperA);
  assert.equal(IDLE_ACTIVITY_FRAMES.fridge, CHARACTER_POSES.fridge);
  assert.equal(IDLE_ACTIVITY_FRAMES.tableTennis, CHARACTER_POSES.tableTennis);
  assert.equal(IDLE_ACTIVITY_FRAMES.waterCooler, CHARACTER_POSES.waterCooler);
  assert.equal(IDLE_ACTIVITY_FRAMES.windowGaze, CHARACTER_POSES.windowGaze);

  // The catalogue keeps all six idle frames (the lounge also has a page-turn frame).
  for (const pose of [
    "coffee",
    "newspaperA",
    "newspaperB",
    "tableTennis",
    "fridge",
    "waterCooler",
    "windowGaze"
  ]) {
    assert.equal(typeof CHARACTER_POSES[pose], "number");
  }
});
