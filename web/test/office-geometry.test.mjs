import test from "node:test";
import assert from "node:assert/strict";
import {
  DESIGN_HEIGHT,
  DESIGN_WIDTH,
  DESK_HIT_HEIGHT,
  DESK_ROW_STEP,
  blendOver,
  characterRectAt,
  deskHitAreaAt,
  deskLayout,
  deskPosition,
  effectiveFontSize,
  fillStyle,
  fitScale,
  hitTest,
  plaqueRectAt,
  selectionRectAt
} from "../test-dist/office-geometry.mjs";
import { idleSpot } from "../test-dist/office-idle.mjs";

// The eight desks the verification scene draws: the six seeded agents plus Theo and Vera, the
// two extra desks used for the Done/Offline/Idle verification states. These are the constants and
// functions that web/src/office-pixel.ts imports, not a parallel copy.
const ROSTER = ["aria", "milo", "nova", "iris", "sol", "lina", "theo", "vera"];

function deskAt(count, seat) {
  return deskPosition(deskLayout(count), seat);
}

function hitsFor(count = ROSTER.length) {
  return ROSTER.slice(0, count).map((id, seat) => {
    const position = deskAt(count, seat);
    return deskHitAreaAt(id, position.x, position.y);
  });
}

function hitAt(hits, x, y) {
  return hitTest(hits, x, y)?.id ?? null;
}

function overlaps(left, right) {
  return (
    left.x < right.x + right.width &&
    right.x < left.x + left.width &&
    left.y < right.y + right.height &&
    right.y < left.y + left.height
  );
}

test("the shipped canvas and desk grid are the 1440x810 scene the app draws", () => {
  assert.equal(DESIGN_WIDTH, 1440);
  assert.equal(DESIGN_HEIGHT, 810);

  const layout = deskLayout(ROSTER.length);
  assert.equal(layout.columns, 4);
  assert.equal(layout.rows, 2);
  assert.deepEqual(deskAt(ROSTER.length, 0), { x: 53, y: 430 });
  assert.deepEqual(deskAt(ROSTER.length, 3), { x: 1088, y: 430 });
  assert.deepEqual(deskAt(ROSTER.length, 4), { x: 53, y: 630 });
  assert.deepEqual(deskAt(ROSTER.length, 7), { x: 1088, y: 630 });

  // A 200 px row step keeps the second row below the first row's shadow at y + 120.
  assert.equal(DESK_ROW_STEP, 200);
  assert.equal(DESK_HIT_HEIGHT, DESK_ROW_STEP);
});

test("desk hit regions never overlap for any roster the floor fits", () => {
  for (let count = 1; count <= 8; count += 1) {
    const hits = hitsFor(count);
    for (let left = 0; left < hits.length; left += 1) {
      for (let right = left + 1; right < hits.length; right += 1) {
        assert.equal(
          overlaps(hits[left], hits[right]),
          false,
          `roster ${count}: ${hits[left].id} ${JSON.stringify(hits[left])} overlaps ${
            hits[right].id
          } ${JSON.stringify(hits[right])}`
        );
      }
    }
  }
});

test("a plaque, character, desk or chip click resolves to its own agent", () => {
  const hits = hitsFor();

  for (let seat = 0; seat < ROSTER.length; seat += 1) {
    const position = deskAt(ROSTER.length, seat);
    const id = ROSTER[seat];
    const plaque = plaqueRectAt(position.x, position.y);
    const character = characterRectAt(position.x, position.y);

    assert.equal(
      hitAt(hits, plaque.x + plaque.width / 2, plaque.y + plaque.height / 2),
      id,
      `${id}'s plaque`
    );
    assert.equal(
      hitAt(hits, character.x + character.width / 2, character.y + character.height / 2),
      id,
      `${id}'s character`
    );
    assert.equal(hitAt(hits, position.x + 150, position.y + 32), id, `${id}'s desk top`);
    assert.equal(hitAt(hits, position.x + 248, position.y + 82), id, `${id}'s state chip`);
  }
});

test("the ring and plaque stay inside the desk hit region", () => {
  for (let seat = 0; seat < ROSTER.length; seat += 1) {
    const position = deskAt(ROSTER.length, seat);
    const hit = hitsFor()[seat];
    const plaque = plaqueRectAt(position.x, position.y);
    const selection = selectionRectAt(position.x, position.y);

    assert.ok(plaque.x >= hit.x && plaque.y >= hit.y, "plaque starts inside the hit");
    assert.ok(
      plaque.x + plaque.width <= hit.x + hit.width &&
        plaque.y + plaque.height <= hit.y + hit.height,
      "plaque ends inside the hit"
    );
    assert.ok(selection.x >= hit.x && selection.y >= hit.y, "ring starts inside the hit");
    assert.ok(
      selection.x + selection.width <= hit.x + hit.width &&
        selection.y + selection.height <= hit.y + hit.height,
      "ring ends inside the hit"
    );
  }
});

test("second-row characters and rings clear the first-row plaques", () => {
  // Eight desks fill columns 0-3 in both rows.
  for (let column = 0; column < 4; column += 1) {
    const top = deskAt(ROSTER.length, column);
    const bottom = deskAt(ROSTER.length, 4 + column);
    const plaque = plaqueRectAt(top.x, top.y);
    const character = characterRectAt(bottom.x, bottom.y);
    const selection = selectionRectAt(bottom.x, bottom.y);

    assert.ok(
      character.y >= plaque.y + plaque.height,
      `row-2 character ${character.y} must start below plaque bottom ${plaque.y + plaque.height}`
    );
    assert.ok(
      selection.y >= plaque.y + plaque.height,
      `row-2 ring ${selection.y} must start below plaque bottom ${plaque.y + plaque.height}`
    );
    assert.ok(
      character.y >= top.y + 120,
      "row-2 character must start below the first row's pod shadow"
    );
  }
});

test("a first-row plaque click can never resolve to the second row", () => {
  const hits = hitsFor();
  const aria = deskAt(ROSTER.length, 0);
  const plaque = plaqueRectAt(aria.x, aria.y);

  assert.equal(hitAt(hits, plaque.x + 20, plaque.y + 6), "aria");
  assert.equal(hitAt(hits, plaque.x + plaque.width - 4, plaque.y + plaque.height - 2), "aria");
});

test("every desk fits inside the 1440x810 canvas", () => {
  const hits = hitsFor();

  for (const hit of hits) {
    assert.ok(hit.x >= 0 && hit.x + hit.width <= DESIGN_WIDTH, `${hit.id} x bounds`);
    assert.ok(hit.y >= 0 && hit.y + hit.height <= DESIGN_HEIGHT, `${hit.id} y bounds`);
  }
});

test("a table-tennis player never stands on a seated row-0 character", () => {
  const plan = {
    seed: "table-tennis-fixture",
    epochMilliseconds: 0,
    slotSeconds: 12,
    partnerAgentId: "partner",
    slots: [{ id: "tableTennis", label: "Table tennis" }]
  };
  // "left" sorts before the partner and takes the left end; "right" sorts after it.
  const left = idleSpot(plan, "left", 0);
  const right = idleSpot(plan, "right", 0);

  assert.ok(left && right, "both players have a spot");
  assert.notDeepEqual([left.x, left.y], [right.x, right.y], "players take opposite ends");

  for (let seat = 0; seat < 4; seat += 1) {
    const position = deskAt(8, seat);
    const character = characterRectAt(position.x, position.y);
    for (const player of [left, right]) {
      const playerRect = {
        x: player.x - 32,
        y: player.y - 96,
        width: 64,
        height: 96
      };
      assert.equal(
        overlaps(playerRect, character),
        false,
        `player at ${player.x},${player.y} covers desk ${seat}'s character`
      );
    }
  }
});

test("the 1024, 1200, 1280 and 1440 layouts keep canvas type at 12 px or more", () => {
  const layouts = [
    [1024, 480],
    [1200, 502],
    [1280, 720],
    [1440, 810]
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
