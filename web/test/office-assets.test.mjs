import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import {
  ANIMATION_SHEETS,
  SPRITE_FILES
} from "../test-dist/office-assets.mjs";

const OFFICE_DIR = new URL("../../src/AgentAtrium.Web/wwwroot/office/", import.meta.url);
const manifest = JSON.parse(
  readFileSync(new URL("office-assets.json", OFFICE_DIR), "utf8")
);
const pixelSource = readFileSync(
  fileURLToPath(new URL("../src/office-pixel.ts", import.meta.url)),
  "utf8"
);

const files = new Map(manifest.files.map((file) => [file.file, file]));
const animations = new Map(manifest.animations.map((animation) => [animation.id, animation]));

test("the manifest and the runtime sprite list agree", () => {
  assert.equal(manifest.version, "2.1.0");
  assert.equal(manifest.characterSource, "web/tools/generate-office-assets.py --characters-only");

  for (const name of SPRITE_FILES) {
    assert.ok(files.has(`${name}.png`), `manifest is missing ${name}.png`);
  }

  for (const sheet of ANIMATION_SHEETS) {
    const recorded = animations.get(sheet.id);
    assert.ok(recorded, `manifest is missing animation ${sheet.id}`);
    assert.equal(recorded.file, sheet.file);
    assert.equal(recorded.frameWidth, sheet.frameWidth);
    assert.equal(recorded.frameHeight, sheet.frameHeight);
    assert.equal(recorded.frameCount, sheet.frameCount);
    assert.equal(recorded.fps, sheet.fps);
    assert.ok(files.has(sheet.file), `manifest is missing ${sheet.file}`);
    assert.equal(
      sheet.frameWidth * sheet.frameCount,
      files.get(sheet.file).width,
      `${sheet.id} sheet width is the frame grid`
    );
    assert.equal(
      sheet.frameHeight,
      files.get(sheet.file).height,
      `${sheet.id} sheet height is the frame height`
    );
    assert.ok(
      sheet.fps >= 4 && sheet.fps <= 8,
      `${sheet.id} must step at 4-8 fps`
    );
  }
});

test("every committed office PNG is in the manifest and no raw pack files are present", () => {
  const committed = readdirSync(OFFICE_DIR)
    .filter((name) => name.endsWith(".png"))
    .sort();
  const recorded = [...files.keys()].sort();

  assert.deepEqual(committed, recorded);
  assert.ok(
    !committed.some((name) => /coppercrumb|atlas|by_theme|animations\//i.test(name)),
    "only composed scene assets are committed"
  );
});

test("every sprite and animation referenced by office-pixel.ts exists in the manifest", () => {
  const referenced = new Set();

  for (const match of pixelSource.matchAll(/addSprite\(\s*scene,\s*current,\s*"([^"]+)"/g)) {
    referenced.add(match[1]);
  }
  for (const match of pixelSource.matchAll(/\{\s*name:\s*"([^"]+)"/g)) {
    referenced.add(match[1]);
  }
  for (const match of pixelSource.matchAll(/textures\.get\("([^"]+)"\)/g)) {
    referenced.add(match[1]);
  }

  assert.ok(referenced.size > 0, "the scene source names its sprites");
  for (const name of referenced) {
    assert.ok(
      SPRITE_FILES.includes(name) || animations.has(name),
      `office-pixel.ts references ${name}, but the manifest cannot resolve it`
    );
  }

  // The loader must take both lists, otherwise a referenced sheet could be skipped.
  assert.match(pixelSource, /SPRITE_FILES/);
  assert.match(pixelSource, /ANIMATION_SHEETS\.map/);
  for (const sheet of ANIMATION_SHEETS) {
    assert.ok(animations.has(sheet.id), `${sheet.id} is loaded but not recorded`);
  }
});

test("the character sheet keeps all six idle frames plus Offline and Error", () => {
  const poses = manifest.characterCell.poses;
  assert.equal(manifest.characterCell.width, 32);
  assert.equal(manifest.characterCell.height, 48);
  assert.equal(poses.length, 17);

  for (const pose of [
    "idle",
    "working-a",
    "working-b",
    "thinking",
    "waiting",
    "done",
    "coffee",
    "newspaper-a",
    "newspaper-b",
    "table-tennis",
    "fridge",
    "water-cooler",
    "window-gaze",
    "walk-a",
    "walk-b",
    "offline",
    "error"
  ]) {
    assert.ok(poses.includes(pose), `character sheet has ${pose}`);
  }

  const characters = files.get("characters.png");
  assert.equal(characters.width, 32 * poses.length);
  assert.equal(characters.height, 48 * 3);
});
