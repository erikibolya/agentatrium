import test from "node:test";
import assert from "node:assert/strict";
import {
  blendOver,
  bubbleHitAreaAt,
  bubbleRectAt,
  characterRectAt,
  DESK_POSITIONS,
  deskHitAreaAt,
  effectiveFontSize,
  fillStyle,
  fitScale,
  hitTest,
  plaqueRectAt
} from "../test-dist/office-geometry.mjs";

function areasFor(id, index, selected = false) {
  const position = DESK_POSITIONS[index];
  return [
    deskHitAreaAt(id, position.x, position.y),
    bubbleHitAreaAt(id, position.x, position.y, selected)
  ];
}

function hitAt(hits, x, y) {
  return hitTest(hits, x, y)?.id ?? null;
}

test("a top-row desk click cannot select the second row", () => {
  const hits = [...areasFor("aria", 0), ...areasFor("nova", 2)];

  assert.equal(hitAt(hits, 150, 510), "aria", "Aria's desk click");
  assert.equal(hitAt(hits, 150, 700), "nova", "Nova's desk click");
});

test("top-row name plaques and bubbles resolve to the top row", () => {
  const hits = [...areasFor("aria", 0), ...areasFor("nova", 2)];
  const ariaPlaque = plaqueRectAt(DESK_POSITIONS[0].x, DESK_POSITIONS[0].y);
  const novaPlaque = plaqueRectAt(DESK_POSITIONS[2].x, DESK_POSITIONS[2].y);
  const ariaBubble = bubbleRectAt(DESK_POSITIONS[0].x, DESK_POSITIONS[0].y, false);
  const novaBubble = bubbleRectAt(DESK_POSITIONS[2].x, DESK_POSITIONS[2].y, false);

  assert.equal(
    hitAt(hits, ariaPlaque.x + ariaPlaque.width / 2, ariaPlaque.y + ariaPlaque.height / 2),
    "aria"
  );
  assert.equal(
    hitAt(hits, novaPlaque.x + novaPlaque.width / 2, novaPlaque.y + novaPlaque.height / 2),
    "nova"
  );
  assert.equal(
    hitAt(hits, ariaBubble.x + ariaBubble.width / 2, ariaBubble.y + ariaBubble.height / 2),
    "aria"
  );
  assert.equal(
    hitAt(hits, novaBubble.x + novaBubble.width / 2, novaBubble.y + novaBubble.height / 2),
    "nova"
  );
});

test("adjacent pod bubbles do not overlap, including the right-edge clamp", () => {
  const leftSelected = bubbleRectAt(DESK_POSITIONS[0].x, DESK_POSITIONS[0].y, true);
  const leftNeighbour = bubbleRectAt(DESK_POSITIONS[1].x, DESK_POSITIONS[1].y, false);
  assert.ok(leftSelected.x + leftSelected.width <= leftNeighbour.x);

  const rightNeighbour = bubbleRectAt(DESK_POSITIONS[4].x, DESK_POSITIONS[4].y, false);
  const rightSelected = bubbleRectAt(DESK_POSITIONS[5].x, DESK_POSITIONS[5].y, true);
  assert.ok(rightNeighbour.x + rightNeighbour.width <= rightSelected.x);
});

test("the right pod uses the same row-clamped hit regions", () => {
  const hits = [...areasFor("sol", 4), ...areasFor("open", 6)];
  const sol = DESK_POSITIONS[4];
  const open = DESK_POSITIONS[6];

  assert.equal(hitAt(hits, sol.x + 80, sol.y - 10), "sol");
  assert.equal(hitAt(hits, open.x + 80, open.y - 10), "open");
  assert.equal(
    hitAt(hits, sol.x + 80, plaqueRectAt(sol.x, sol.y).y + 10),
    "sol"
  );
});

test("desk hit regions never overlap across the row gap", () => {
  const top = deskHitAreaAt("top", DESK_POSITIONS[0].x, DESK_POSITIONS[0].y);
  const bottom = deskHitAreaAt("bottom", DESK_POSITIONS[2].x, DESK_POSITIONS[2].y);

  assert.ok(top.y + top.height <= bottom.y, "top hit box must end at the row midpoint");
  assert.ok(bottom.y + bottom.height <= DESK_POSITIONS[2].y + 112 + 8);
});

test("second-row characters start below the first-row plaque", () => {
  const plaque = plaqueRectAt(DESK_POSITIONS[0].x, DESK_POSITIONS[0].y);
  const character = characterRectAt(DESK_POSITIONS[2].x, DESK_POSITIONS[2].y);

  assert.ok(
    plaque.y + plaque.height <= character.y,
    `plaque ${JSON.stringify(plaque)} must clear character ${JSON.stringify(character)}`
  );
  assert.ok(character.y < DESK_POSITIONS[2].y, "the character must sit above its desk");
});

test("the 1024, 1200, 1280 and 1440 layouts keep canvas type at 12 px or more", () => {
  const layouts = [
    [1024, 480],
    [1200, 502],
    [920, 680],
    [1080, 780]
  ];

  for (const [width, height] of layouts) {
    const scale = fitScale(width, height);
    const effective = effectiveFontSize(26, scale);
    assert.ok(
      effective >= 12,
      `${width}x${height} gives ${effective}px from a 26px design font at ${scale.toFixed(3)}`
    );
  }
});

test("translucent fills are Pixi style objects and blend as pixels", () => {
  assert.deepEqual(fillStyle("#3b82f6", 0.18), { color: "#3b82f6", alpha: 0.18 });

  const blendedRug = blendOver("#3b82f6", 0.18, "#d9dde3");
  const opaqueRug = blendOver("#3b82f6", 1, "#d9dde3");
  assert.equal(blendedRug, "#bdcde6");
  assert.notEqual(blendedRug, opaqueRug);

  const shadow = blendOver("#0f172a", 0.28, "#d9dde3");
  assert.notEqual(shadow, "#0f172a");
});
