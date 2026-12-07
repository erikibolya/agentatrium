import test from "node:test";
import assert from "node:assert/strict";
import {
  animationFrame,
  clampedFps,
  MAX_FPS,
  MIN_FPS
} from "../test-dist/office-animation.mjs";
import { ANIMATION_SHEETS } from "../test-dist/office-assets.mjs";

test("stepped frames advance at the sheet fps and wrap", () => {
  const typing = { frameCount: 4, fps: 4 };

  assert.equal(animationFrame(typing, 0, false), 0);
  assert.equal(animationFrame(typing, 0.249, false), 0);
  assert.equal(animationFrame(typing, 0.25, false), 1);
  assert.equal(animationFrame(typing, 0.5, false), 2);
  assert.equal(animationFrame(typing, 0.75, false), 3);
  assert.equal(animationFrame(typing, 1, false), 0, "the strip loops");
  assert.equal(animationFrame(typing, 1.25, false), 1);

  assert.equal(animationFrame({ frameCount: 4, fps: 6 }, 1 / 6, false), 1);
  assert.equal(animationFrame({ frameCount: 4, fps: 5 }, 0.2, false), 1);
});

test("reduced motion freezes every strip on its first frame", () => {
  for (const sheet of ANIMATION_SHEETS) {
    for (const seconds of [0, 0.01, 0.5, 5, 3600]) {
      assert.equal(
        animationFrame(sheet, seconds, true),
        0,
        `${sheet.id} stays on frame 0 at ${seconds}s`
      );
    }
  }
});

test("the frame rate is clamped to the 4-8 fps pixel range", () => {
  assert.equal(clampedFps(1), MIN_FPS);
  assert.equal(clampedFps(60), MAX_FPS);
  assert.equal(clampedFps(5), 5);

  for (const sheet of ANIMATION_SHEETS) {
    assert.ok(sheet.fps >= MIN_FPS && sheet.fps <= MAX_FPS, `${sheet.id} fps`);
  }
});

test("frame stepping stays deterministic across repeated evaluations", () => {
  const sheet = { frameCount: 4, fps: 6 };
  for (let index = 0; index < 100; index += 1) {
    assert.equal(animationFrame(sheet, 0.7, false), 0);
  }
});
