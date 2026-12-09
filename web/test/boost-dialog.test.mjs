import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

// The deployed module lives outside `web/`, so Node would treat the repository root's default
// CommonJS context as authoritative. Load the exact shipped source as an ES module from a data URL
// instead of duplicating it in the test.
const source = await readFile(
  new URL('../../src/AgentAtrium.Web/wwwroot/js/boost-dialog.js', import.meta.url),
  'utf8');
const { open, close } = await import(
  `data:text/javascript;base64,${Buffer.from(source, 'utf8').toString('base64')}`);

// A tiny DOM stub: enough for the dialog's focus bridge to remember the opener, wrap Tab at the
// ends of the dialog and restore the opener on close. No browser or jsdom dependency.
class FakeElement {
  constructor(name, items = []) {
    this.name = name;
    this.items = items;
    this.hidden = false;
    this.offsetParent = {};
  }

  focus() {
    globalThis.document.activeElement = this;
  }

  getAttribute() {
    return null;
  }

  getClientRects() {
    return [{}];
  }

  querySelectorAll() {
    return this.items;
  }
}

const listeners = new Set();
globalThis.HTMLElement = FakeElement;
globalThis.document = {
  activeElement: null,
  contains: () => true,
  addEventListener: (type, listener) => {
    if (type === 'keydown') {
      listeners.add(listener);
    }
  },
  removeEventListener: (type, listener) => {
    if (type === 'keydown') {
      listeners.delete(listener);
    }
  }
};

function press(key, shiftKey = false) {
  let prevented = false;
  const event = {
    key,
    shiftKey,
    preventDefault() {
      prevented = true;
    }
  };

  for (const listener of listeners) {
    listener(event);
  }

  return prevented;
}

test('open traps Tab inside the dialog and close restores the opening control', () => {
  const trigger = new FakeElement('boost-button');
  const first = new FakeElement('close');
  const last = new FakeElement('start');
  const dialog = new FakeElement('dialog', [first, last]);
  document.activeElement = trigger;

  open(dialog);
  assert.equal(document.activeElement, dialog);
  assert.equal(listeners.size, 1);

  // Tab from the last control wraps to the first and never leaves the dialog.
  document.activeElement = last;
  assert.equal(press('Tab'), true);
  assert.equal(document.activeElement, first);

  // Shift+Tab from the first control wraps back to the last.
  assert.equal(press('Tab', true), true);
  assert.equal(document.activeElement, last);

  // A Tab away from the last control is left to the browser; the bridge only intercepts the edges.
  document.activeElement = first;
  assert.equal(press('Tab'), false);

  close();
  assert.equal(listeners.size, 0);
  assert.equal(document.activeElement, trigger);
});

test('close without an open trap is a harmless no-op', () => {
  close();
  close(false);
  assert.equal(listeners.size, 0);
});
