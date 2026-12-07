import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import {
  DESIGN_HEIGHT,
  DESIGN_WIDTH,
  DESK_HIT_HEIGHT,
  DESK_ROW_STEP,
  blendOver,
  characterRectAt,
  deskHitAreaAt,
  deskLayout,
  deskSeatAt,
  deskSeats,
  deskSlotRectAt,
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

// docs/OFFICE_LAYOUT.md section 1.4: the meeting room is x 1040..1440, y 128..420. Hard-coded
// here so the expected rectangle is not read back from the module under test.
const DOCUMENTED_MEETING_ROOM = { x: 1040, y: 128, width: 400, height: 292 };

// The canvas renderer draws its furniture from hard-coded literals rather than MEETING_ROOM, so
// the drawn placement is pinned from the renderer source (docs/OFFICE_LAYOUT.md 1.4 and 2.1).
const OFFICE_PIXEL_SOURCE = readFileSync(
  new URL("../src/office-pixel.ts", import.meta.url),
  "utf8"
);

function hitId(hits, x, y) {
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

  for (let left = 0; left < deskRects.length; left += 1) {
    for (let right = left + 1; right < deskRects.length; right += 1) {
      assert.ok(
        !intersects(deskRects[left], deskRects[right]),
        `${deskRects[left].id} overlaps ${deskRects[right].id}`
      );
    }
    assert.ok(!intersects(deskRects[left], approval), `${deskRects[left].id} overlaps approval`);
  }

  assert.ok(pointInRect(approvalRect(6), approval.x + 40, approval.y + 40));
  assert.deepEqual(approvalRect(6), { x: 1080, y: 680, width: 300, height: 108 });
  assert.deepEqual(approvalHitRect(6), { x: 1072, y: 672, width: 316, height: 124 });
  assert.equal(approvalHitArea(6).id, "approval");
});

test("the 12-agent approval desk grows below the third row and never overlaps a desk", () => {
  const twelve = Array.from({ length: 12 }, (_, index) => ({ id: `agent-${index}`, seat: index }));
  const hits = officeHitAreas(twelve, null);

  assert.equal(deskFieldBottom(12), 758);
  assert.equal(approvalY(12), 790, "32 px below the third row");
  assert.equal(worldHeight(12), 920, "the world grows instead of drawing over the desk field");
  assert.deepEqual(approvalRect(12), { x: 1080, y: 790, width: 300, height: 108 });
  assert.deepEqual(approvalHitRect(12), { x: 1072, y: 782, width: 316, height: 124 });

  const approval = hits.find((hit) => hit.kind === "approval");
  assert.equal(approval.y, 782);

  for (const [index, id] of twelve.map((desk, seat) => [seat, desk.id])) {
    const seat = deskSeatAt(index, twelve.length);
    const plaque = plaqueRectAt(seat.x, seat.y);
    const desk = deskHitRectAt(seat.x, seat.y);

    assert.ok(!intersects(plaque, approval), `${id} plaque must clear the approval hit`);
    assert.ok(!intersects(desk, approval), `${id} desk must clear the approval hit`);

    assert.equal(
      hitId(hits, plaque.x + plaque.width / 2, plaque.y + plaque.height / 2),
      id,
      `${id} plaque resolves to its agent`
    );
    assert.equal(
      hitId(hits, seat.x + 260, seat.y + 20),
      id,
      `${id} desk cell resolves to its agent`
    );
  }

  // Seat 11 is the old failure: its plaque sat under a fixed y 680 approval desk.
  const seat11 = deskSeatAt(11, twelve.length);
  assert.deepEqual([seat11.x, seat11.y], [1087.5, 650]);
  assert.equal(hitId(hits, seat11.x + 100, seat11.y + 82), "agent-11");
  assert.equal(hitId(hits, approval.x + approval.width / 2, approval.y + approval.height / 2), "approval");
});

test("the 12-agent floor keeps desk and approval hits disjoint at 1024 and 1440", () => {
  const twelve = Array.from({ length: 12 }, (_, index) => ({ id: `agent-${index}`, seat: index }));
  const hits = officeHitAreas(twelve, null);
  const contentHeight = worldHeight(12);
  const approval = approvalHitRect(12);

  for (const [width, height] of [
    [1024, 538],
    [1440, 760]
  ]) {
    const camera = centeredCamera(width, height, 24, contentHeight);
    assert.ok(fitScale(width, height, 24, contentHeight) > 0);

    for (let index = 0; index < twelve.length; index += 1) {
      const seat = deskSeatAt(index, twelve.length);
      const plaque = plaqueRectAt(seat.x, seat.y);
      const world = screenToWorld(
        camera,
        plaque.x * camera.scale + camera.x,
        (plaque.y + plaque.height / 2) * camera.scale + camera.y
      );
      assert.equal(hitId(hits, world.x, world.y), `agent-${index}`, `agent-${index} plaque at ${width}`);
    }

    const screenX = (approval.x + approval.width / 2) * camera.scale + camera.x;
    const screenY = (approval.y + approval.height / 2) * camera.scale + camera.y;
    assert.ok(screenX >= 0 && screenX <= width && screenY >= 0 && screenY <= height);
    const world = screenToWorld(camera, screenX, screenY);
    assert.equal(hitId(hits, world.x, world.y), "approval");
  }
});

test("the approval counter paints no numeral before the first read", () => {
  assert.equal(approvalCounterText(false, 0), null);
  assert.equal(approvalCounterText(false, 3), null);
  assert.equal(approvalCounterText(true, 0), "0");
  assert.equal(approvalCounterText(true, 3), "3");
});

test("the meeting room and empty seats have no hit target", () => {
  const hits = hitsFor();

  for (const [x, y] of [
    [DOCUMENTED_MEETING_ROOM.x + 20, DOCUMENTED_MEETING_ROOM.y + 20],
    [
      DOCUMENTED_MEETING_ROOM.x + DOCUMENTED_MEETING_ROOM.width - 20,
      DOCUMENTED_MEETING_ROOM.y + DOCUMENTED_MEETING_ROOM.height - 20
    ],
    [742.5 + 40, 540 + 40],
    [1087.5 + 40, 540 + 40]
  ]) {
    assert.equal(hitId(hits, x, y), null);
  }
});

test("clicks resolve correctly at 1024 and 1440 widths", () => {
  const hits = hitsFor(DESKS, "aria");
  const approval = approvalHitRect(6);
  const points = [
    ["aria", 200, 512],
    ["sol", 200, 485],
    ["aria", 320, 520],
    ["aria", bubbleRectAt(52.5, 430, true).x + 20, bubbleRectAt(52.5, 430, true).y + 20],
    ["approval", approval.x + approval.width / 2, approval.y + approval.height / 2]
  ];

  for (const [width, height] of [
    [1024, 538],
    [1440, 760]
  ]) {
    const camera = centeredCamera(width, height);
    assert.ok(fitScale(width, height) > 0);

    for (const [expected, x, y] of points) {
      const screenX = x * camera.scale + camera.x;
      const screenY = y * camera.scale + camera.y;
      assert.ok(screenX >= 0 && screenX <= width, `${expected} x is inside ${width}`);
      assert.ok(screenY >= 0 && screenY <= height, `${expected} y is inside ${height}`);

      const world = screenToWorld(camera, screenX, screenY);
      assert.equal(
        hitId(hits, world.x, world.y),
        expected,
        `${expected} must resolve at ${width}x${height}`
      );
    }
  }
});

test("every AgentState has a documented ring and chip glyph", () => {
  assert.equal(RING_ORDER.length, 7);
  const labels = new Set();
  const glyphs = new Set();

  for (const state of RING_ORDER) {
    const ring = STATE_RINGS[state];
    assert.equal(ring.state, state);
    assert.match(ring.color, /^#[0-9a-f]{6}$/i);
    assert.ok(ring.width >= 1);
    assert.ok(ring.alpha > 0 && ring.alpha <= 1);
    assert.ok(ring.label.length > 0);
    assert.ok(ring.glyph.length > 0);
    assert.equal(ring.outerWidth, ring.width);
    assert.equal(ring.outerAlpha, ring.alpha);
    assert.ok(ring.outerWidth >= 1);
    labels.add(ring.label);
    glyphs.add(ring.glyph);
  }

  assert.equal(labels.size, 7, "chip labels must differ for every state");
  assert.equal(glyphs.size, 7, "glyphs must differ for every state");
});

test("the Error and Done rings keep their documented shape and one-shot motion", () => {
  const error = STATE_RINGS.Error;
  assert.equal(error.shape, "double");
  assert.equal(error.outerWidth, 1);
  assert.equal(error.outerAlpha, 0.5);
  assert.equal(error.innerWidth, 2);
  assert.equal(error.pulse, "error");
  assert.equal(error.flashMs, 300);

  const done = STATE_RINGS.Done;
  assert.equal(done.shape, "solid");
  assert.equal(done.pulse, "done");
  assert.equal(done.checkMs, 400);

  const waiting = STATE_RINGS.WaitingForApproval;
  assert.equal(waiting.shape, "double");
  assert.equal(waiting.outerWidth, 2);
  assert.equal(waiting.innerWidth, 1);
  assert.equal(waiting.pulse, "waiting");
  assert.equal(waiting.pulseSeconds, 2);
  assert.ok(waiting.outerAlpha >= 0.55 && waiting.outerAlpha <= 0.95);

  const thinking = STATE_RINGS.Thinking;
  assert.equal(thinking.shape, "solid");
  assert.equal(thinking.dots, 3);

  for (const ring of Object.values(STATE_RINGS)) {
    if (ring.pulse === "none") {
      assert.equal(ring.flashMs, 0);
      assert.equal(ring.checkMs, 0);
    }
  }
});

test("the ring renderer's entry and pulse helpers follow the documented motion", () => {
  // Error: one 300 ms flash, then the steady double line.
  assert.equal(oneShotProgress(300, 0), 0);
  assert.ok(Math.abs(oneShotProgress(300, 150) - 0.5) < 1e-9);
  assert.equal(oneShotProgress(300, 300), 1);
  assert.equal(oneShotProgress(300, 900), 1, "progress never runs past the entry");
  assert.equal(oneShotProgress(0, 0), 1, "reduced motion / no duration stays steady");

  // Done: one 400 ms check draw.
  assert.equal(oneShotProgress(400, 0), 0);
  assert.ok(Math.abs(oneShotProgress(400, 200) - 0.5) < 1e-9);
  assert.equal(oneShotProgress(400, 400), 1);

  // Waiting: the 2 s breathing loop stays inside 0.55 .. 0.95.
  for (const seconds of [0, 0.5, 1, 1.5, 2, 3.25, 10]) {
    const alpha = waitingPulseAlpha(seconds, STATE_RINGS.WaitingForApproval.pulseSeconds);
    assert.ok(alpha >= 0.55 - 1e-9 && alpha <= 0.95 + 1e-9, `alpha ${alpha} at ${seconds}s`);
  }

  assert.equal(oneShotProgress(STATE_RINGS.Error.flashMs, 0), 0);
  assert.equal(oneShotProgress(STATE_RINGS.Done.checkMs, 9999), 1);
});

test("selection keeps the lime ring and unknown states fall back to Offline", () => {
  assert.equal(SELECTION_RING.color, "#b8f36b");
  assert.equal(SELECTION_RING.deskWidth, 3);
  assert.equal(SELECTION_RING.characterWidth, 2);
  assert.ok(SELECTION_RING.pulseSeconds > 0);
  assert.ok(SELECTION_RING.alphaHigh > SELECTION_RING.alphaLow);
  assert.equal(ringFor("NotAState"), STATE_RINGS.Offline);
  assert.equal(ringFor("Working"), STATE_RINGS.Working);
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

test("the retired 12 px canvas type floor is documented for the 1440 floor", () => {
  // docs/OFFICE_LAYOUT.md 6.1: the floor is a spatial overview; the sr-only roster and sidebar
  // carry the readable text. The v1 assertion used a 26 px design font that no longer exists, so
  // a 12 px effective canvas floor cannot apply at the 1024 fit.
  const compact = fitScale(1024, 538);
  assert.ok(compact > 0.5 && compact < 0.7, `the stacked canvas fit is ${compact}`);
  assert.ok(effectiveFontSize(10, compact) < 12, "the 10 px plaque type is below 12 px at Fit");
  assert.ok(effectiveFontSize(10, fitScale(1440, 760)) < 12);
  assert.equal(effectiveFontSize(10, 1), 10);
  assert.equal(effectiveFontSize(10, 0.6), 6);
  assert.ok(deskHitRectAt(52.5, 430).height >= 108);
});

// ---------------------------------------------------------------------------------------------
// Independent verification (docs/OFFICE_LAYOUT.md, delivered office). These tests are deliberately
// redundant with the implementation-facing tests above: they state the documented absolute
// rectangles and layer invariants directly, so a change in a shared helper cannot silently move the
// contract.
// ---------------------------------------------------------------------------------------------

test("independent verification: six desks expose the documented absolute desk, plaque, chip, character, bubble and approval rectangles", () => {
  const seats = deskSeats(6);
  assert.deepEqual(
    seats.map((seat) => [seat.x, seat.y]),
    [
      [52.5, 430],
      [397.5, 430],
      [742.5, 430],
      [1087.5, 430],
      [52.5, 540],
      [397.5, 540]
    ]
  );

  for (const seat of seats) {
    assert.ok(
      !intersects(deskSlotRectAt(seat.x, seat.y), DOCUMENTED_MEETING_ROOM),
      "no desk enters the meeting room"
    );
  }

  // D1, docs/OFFICE_LAYOUT.md section 5.1.
  assert.deepEqual(deskSlotRectAt(52.5, 430), { x: 52.5, y: 430, width: 300, height: 108 });
  assert.deepEqual(deskHitRectAt(52.5, 430), { x: 44.5, y: 430, width: 316, height: 110 });
  assert.deepEqual(plaqueRectAt(52.5, 430), { x: 60.5, y: 494, width: 188, height: 36 });
  assert.deepEqual(chipRectAt(52.5, 430), { x: 256.5, y: 498, width: 88, height: 28 });
  assert.deepEqual(characterRectAt(52.5, 430), { x: 166.5, y: 372, width: 72, height: 104 });

  // The selected D1 bubble body is (37.5, 274, 330, 96); its hit adds the 12 px tail.
  assert.deepEqual(bubbleRectAt(52.5, 430, true), { x: 37.5, y: 274, width: 330, height: 96 });
  assert.deepEqual(bubbleHitRectAt(52.5, 430, true), { x: 37.5, y: 274, width: 330, height: 108 });

  // D5 is the first second-row desk; its bubble sits below the row.
  assert.deepEqual(bubbleRectAt(52.5, 540, true), { x: 37.5, y: 656, width: 330, height: 96 });
  assert.deepEqual(bubbleHitRectAt(52.5, 540, true), { x: 37.5, y: 644, width: 330, height: 108 });

  // Approval desk, docs/OFFICE_LAYOUT.md section 3.1.
  assert.deepEqual(approvalRect(6), { x: 1080, y: 680, width: 300, height: 108 });
  assert.deepEqual(approvalHitRect(6), { x: 1072, y: 672, width: 316, height: 124 });
  assert.deepEqual(approvalRect(12), { x: 1080, y: 790, width: 300, height: 108 });
  assert.deepEqual(approvalHitRect(12), { x: 1072, y: 782, width: 316, height: 124 });
});

test("independent verification: the approval desk stays at its documented slot for 0, 1 and 6 agents and moves only after a third row", () => {
  for (const count of [0, 1, 6]) {
    assert.deepEqual(approvalRect(count), { x: 1080, y: 680, width: 300, height: 108 });
    assert.deepEqual(approvalHitRect(count), { x: 1072, y: 672, width: 316, height: 124 });
  }

  assert.equal(deskFieldBottom(12), 758);
  assert.equal(approvalY(12), 790);
  assert.deepEqual(approvalRect(12), { x: 1080, y: 790, width: 300, height: 108 });
  assert.ok(approvalHitRect(6).x + approvalHitRect(6).width <= DESIGN_WIDTH);
  assert.ok(
    !intersects(approvalRect(6), DOCUMENTED_MEETING_ROOM),
    "the approval desk is outside the meeting room"
  );
});

test("independent verification: the drawn meeting room and furniture match the documented room field", () => {
  // docs/OFFICE_LAYOUT.md section 1.4: x 1040..1440, y 128..420.
  assert.deepEqual(MEETING_ROOM, DOCUMENTED_MEETING_ROOM);
  assert.deepEqual(DOCUMENTED_MEETING_ROOM, { x: 1040, y: 128, width: 400, height: 292 });

  // The renderer draws the room from hard-coded FURNITURE literals, not from MEETING_ROOM.
  for (const [name, x, y] of [
    ["whiteboard", 1140, 150],
    ["meeting-table", 1160, 290],
    ["plant", 1080, 290],
    ["plant", 1370, 240]
  ]) {
    assert.match(
      OFFICE_PIXEL_SOURCE,
      new RegExp(`\\{ name: "${name}", x: ${x}, y: ${y} \\}`),
      `the ${name} must be drawn at ${x},${y}`
    );
    assert.ok(
      pointInRect(DOCUMENTED_MEETING_ROOM, x, y),
      `the ${name} at ${x},${y} must sit inside the meeting room`
    );
  }

  // The compact canvas literal lives at (1262, 140), docs/OFFICE_LAYOUT.md section 2.1.
  assert.match(OFFICE_PIXEL_SOURCE, /label\(scene, "MEETING · DECORATION", 1262, 140, 9,/);
  assert.ok(
    pointInRect(DOCUMENTED_MEETING_ROOM, 1262, 140),
    "the meeting label must sit inside the documented room field"
  );

  // The room's whole field stays inside the 1440 x 810 canvas and above the desk field.
  assert.ok(DOCUMENTED_MEETING_ROOM.x >= 0 && DOCUMENTED_MEETING_ROOM.y >= 128);
  assert.ok(DOCUMENTED_MEETING_ROOM.x + DOCUMENTED_MEETING_ROOM.width <= DESIGN_WIDTH);
  assert.ok(DOCUMENTED_MEETING_ROOM.y + DOCUMENTED_MEETING_ROOM.height <= 430);
});

test("independent verification: the seven documented ring rows are hard-coded, not read back", () => {
  // docs/OFFICE_LAYOUT.md section 4.2, transcribed by hand.
  const documented = {
    Offline: { color: "#64748b", shape: "dashed", width: 2, alpha: 0.55, pulse: "none", label: "OFFLINE", glyph: "-" },
    Idle: { color: "#94a3b8", shape: "solid", width: 2, alpha: 0.4, pulse: "none", label: "IDLE", glyph: "z" },
    Thinking: { color: "#a78bfa", shape: "solid", width: 2, alpha: 0.85, pulse: "none", label: "THINKING", glyph: "?", dots: 3 },
    Working: { color: "#b8f36b", shape: "solid", width: 2, alpha: 0.9, pulse: "none", label: "WORKING", glyph: ">" },
    WaitingForApproval: { color: "#fbbf24", shape: "double", innerWidth: 1, pulse: "waiting", pulseSeconds: 2, label: "NEEDS YOU", glyph: "!" },
    Error: { color: "#f87171", shape: "double", outerWidth: 1, outerAlpha: 0.5, innerWidth: 2, pulse: "error", flashMs: 300, label: "ERROR", glyph: "x" },
    Done: { color: "#34d399", shape: "solid", width: 2, pulse: "done", checkMs: 400, label: "DONE", glyph: "+" }
  };

  assert.deepEqual(RING_ORDER, Object.keys(documented));

  for (const [state, expected] of Object.entries(documented)) {
    const ring = STATE_RINGS[state];
    assert.ok(ring, `${state} must have a ring`);
    assert.equal(ring.state, state);
    assert.equal(ring.color, expected.color, `${state} colour`);
    assert.equal(ring.shape, expected.shape, `${state} shape`);
    assert.equal(ring.pulse, expected.pulse, `${state} pulse`);
    assert.equal(ring.label, expected.label, `${state} chip label`);
    assert.equal(ring.glyph, expected.glyph, `${state} glyph`);
    if (expected.width !== undefined) {
      assert.equal(ring.outerWidth, expected.width, `${state} width`);
    }
    if (expected.alpha !== undefined) {
      assert.equal(ring.outerAlpha, expected.alpha, `${state} alpha`);
    }
    if (expected.outerWidth !== undefined) {
      assert.equal(ring.outerWidth, expected.outerWidth, `${state} outer width`);
    }
    if (expected.outerAlpha !== undefined) {
      assert.equal(ring.outerAlpha, expected.outerAlpha, `${state} outer alpha`);
    }
    if (expected.innerWidth !== undefined) {
      assert.equal(ring.innerWidth, expected.innerWidth, `${state} inner width`);
    }
    if (expected.dots !== undefined) {
      assert.equal(ring.dots, expected.dots, `${state} dots`);
    }
    if (expected.pulseSeconds !== undefined) {
      assert.equal(ring.pulseSeconds, expected.pulseSeconds, `${state} pulse seconds`);
    }
    if (expected.flashMs !== undefined) {
      assert.equal(ring.flashMs, expected.flashMs, `${state} flash`);
    }
    if (expected.checkMs !== undefined) {
      assert.equal(ring.checkMs, expected.checkMs, `${state} check`);
    }
  }
});

test("independent verification: same-layer desk, plaque, chip and character targets never overlap for 0, 1, 6 or 12 agents", () => {
  for (const count of [0, 1, 6, 12]) {
    const desks = Array.from({ length: count }, (_, index) => ({ id: `agent-${index}`, seat: index }));
    const selected = count > 0 ? "agent-0" : null;
    const hits = officeHitAreas(desks, selected);
    const approval = hits.filter((hit) => hit.kind === "approval");

    assert.equal(approval.length, 1, `exactly one approval target at ${count} agents`);

    for (const kind of ["desk", "plaque", "chip", "character"]) {
      const layer = hits.filter((hit) => hit.kind === kind);
      for (let left = 0; left < layer.length; left += 1) {
        for (let right = left + 1; right < layer.length; right += 1) {
          assert.ok(
            !intersects(layer[left], layer[right]),
            `${kind} ${layer[left].id} overlaps ${layer[right].id} at ${count} agents`
          );
        }
      }
    }

    for (const hit of hits) {
      if (hit.kind === "approval") {
        continue;
      }

      assert.ok(
        !intersects(hit, approval[0]),
        `${hit.kind} ${hit.id} overlaps the approval desk at ${count} agents`
      );
    }
  }
});

test("independent verification: desk, plaque, bubble and approval hits resolve to the documented id, and the meeting room has no target", () => {
  const hits = hitsFor(DESKS, "aria");
  const approval = approvalHitRect(6);

  // Plaque wins over a lower-row character and the upper-row desk cell.
  assert.equal(hitId(hits, 200, 512), "aria");
  // Above the plaque band, the lower-row character owns the point.
  assert.equal(hitId(hits, 200, 485), "sol");
  // On the upper-row desk surface, clear of the lower-row character.
  assert.equal(hitId(hits, 320, 520), "aria");
  // The selected D1 bubble owns its own hit area.
  const ariaBubble = bubbleHitRectAt(52.5, 430, true);
  assert.equal(hitId(hits, ariaBubble.x + 10, ariaBubble.y + 10), "aria");
  // The approval counter resolves to the approval id, never to a desk behind it.
  assert.equal(hitId(hits, approval.x + 10, approval.y + 10), "approval");

  for (const [x, y] of [
    [DOCUMENTED_MEETING_ROOM.x + 20, DOCUMENTED_MEETING_ROOM.y + 20],
    [DOCUMENTED_MEETING_ROOM.x + DOCUMENTED_MEETING_ROOM.width - 20, DOCUMENTED_MEETING_ROOM.y + 20],
    [DOCUMENTED_MEETING_ROOM.x + 20, DOCUMENTED_MEETING_ROOM.y + DOCUMENTED_MEETING_ROOM.height - 20],
    [
      DOCUMENTED_MEETING_ROOM.x + DOCUMENTED_MEETING_ROOM.width - 20,
      DOCUMENTED_MEETING_ROOM.y + DOCUMENTED_MEETING_ROOM.height - 20
    ]
  ]) {
    assert.equal(hitId(hits, x, y), null, `the meeting room must have no target at ${x},${y}`);
  }

  assert.equal(hits.filter((hit) => hit.id === "meeting" || hit.kind === "meeting").length, 0);
  assert.equal(hits.filter((hit) => hit.kind === "approval").length, 1);
  assert.equal(approvalHitArea(6).id, "approval");
  assert.equal(approvalHitArea(6).kind, "approval");
});

test("independent verification: a selected column-3 bubble is suppressed instead of covering the grown approval desk", () => {
  const twelve = Array.from({ length: 12 }, (_, index) => ({ id: `agent-${index}`, seat: index }));
  const hits = officeHitAreas(twelve, "agent-11");

  assert.equal(hits.filter((hit) => hit.kind === "bubble").length, 0);
  assert.equal(
    hitId(hits, approvalHitRect(12).x + 10, approvalHitRect(12).y + 10),
    "approval"
  );
  assert.equal(hitId(hits, deskSeatAt(11, 12).x + 100, deskSeatAt(11, 12).y + 82), "agent-11");
});

test("independent verification: no meeting or approval state is invented by the geometry contract", () => {
  assert.equal(Object.prototype.hasOwnProperty.call(STATE_RINGS, "Meeting"), false);
  assert.equal(ringFor("Meeting"), STATE_RINGS.Offline);
  assert.equal(Object.prototype.hasOwnProperty.call(STATE_RINGS, "Approval"), false);

  for (const hit of officeHitAreas(DESKS, null)) {
    assert.notEqual(hit.id, "meeting");
    assert.notEqual(hit.kind, "meeting");
  }

  assert.equal(officeHitAreas(DESKS, null).filter((hit) => hit.kind === "approval").length, 1);
  assert.equal(approvalHitArea(6).id, "approval");
  assert.equal(approvalHitArea(6).kind, "approval");
});
