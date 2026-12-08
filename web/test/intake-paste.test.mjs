// Regression fence for the "Talk to Aria" clipboard bridge.
//
// The modal promises "Paste images or files with Ctrl+V", so a file paste must attach even when
// focus is still outside the composer but inside the open dialog. The bridge is a plain browser
// module, so this test loads its real source, stubs document/FileReader and drives the same
// document-level paste event the browser dispatches.

import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";

const sourcePath = fileURLToPath(
  new URL("../../src/AgentAtrium.Web/wwwroot/js/intake-paste.js", import.meta.url)
);
const source = await readFile(sourcePath, "utf8");
const bridge = await import(
  `data:text/javascript;charset=utf-8,${encodeURIComponent(source)}`
);

class StubNode {
  constructor({ id = null, role = null } = {}) {
    this.id = id;
    this.role = role;
    this.parent = null;
    this.children = [];
    this.listeners = [];
    this.isConnected = true;
  }

  append(child) {
    child.parent = this;
    this.children.push(child);
    return child;
  }

  addEventListener(type, handler, options) {
    this.listeners.push({ type, handler, capture: isCapture(options) });
  }

  removeEventListener(type, handler, options) {
    const capture = isCapture(options);
    const index = this.listeners.findIndex(
      (listener) =>
        listener.type === type && listener.handler === handler && listener.capture === capture
    );
    if (index >= 0) {
      this.listeners.splice(index, 1);
    }
  }

  contains(node) {
    for (let current = node; current; current = current.parent) {
      if (current === this) {
        return true;
      }
    }

    return false;
  }
}

class StubDocument extends StubNode {
  constructor() {
    super();
    this.elements = new Map();
  }

  register(element) {
    this.elements.set(element.id, element);
    return element;
  }

  getElementById(id) {
    return this.elements.get(id) ?? null;
  }
}

function isCapture(options) {
  if (options === true) {
    return true;
  }

  return Boolean(options && typeof options === "object" && options.capture);
}

/** Mount the same shape as the modal: document → role=dialog → composer + other dialog content. */
function mountDialog() {
  const document = new StubDocument();
  const dialog = document.append(new StubNode({ role: "dialog" }));
  const composer = dialog.append(new StubNode({ id: "intake-composer" }));
  const hint = dialog.append(new StubNode());
  document.register(composer);

  globalThis.document = document;
  return { document, dialog, composer, hint };
}

class StubFileReader {
  readAsDataURL(file) {
    queueMicrotask(() => {
      this.result = `data:${file.type};base64,${file.base64}`;
      this.onload?.();
    });
  }
}

/** Dispatch a real bubbling paste event and let the bridge's async FileReader settle. */
function dispatchPaste(document, target, clipboard) {
  const event = {
    type: "paste",
    target,
    clipboardData: clipboard,
    defaultPrevented: false,
    preventDefault() {
      this.defaultPrevented = true;
    }
  };

  const path = [];
  for (let node = target; node; node = node.parent) {
    path.push(node);
  }

  if (!path.includes(document)) {
    path.push(document);
  }

  for (const node of [...path].reverse()) {
    for (const listener of [...node.listeners]) {
      if (listener.type === "paste" && listener.capture) {
        listener.handler(event);
      }
    }
  }

  for (const node of path) {
    for (const listener of [...node.listeners]) {
      if (listener.type === "paste" && !listener.capture) {
        listener.handler(event);
      }
    }
  }

  return event;
}

function createDotNetRef() {
  const calls = [];
  return {
    calls,
    invokeMethodAsync(name, payload) {
      calls.push({ name, payload });
      return Promise.resolve();
    }
  };
}

function flushAsync() {
  return new Promise((resolve) => setImmediate(resolve));
}

function fileClipboard() {
  return {
    files: [{ name: "pasted-shot.png", type: "image/png", base64: "cGFzdGU=" }],
    items: []
  };
}

test("a file paste in the open dialog attaches with name, content type and base64", async (t) => {
  globalThis.FileReader = StubFileReader;
  const { document, dialog } = mountDialog();
  const dotNetRef = createDotNetRef();
  bridge.destroy();
  t.after(() => bridge.destroy());

  bridge.init("intake-composer", dotNetRef);

  // Focus is still outside the composer, in the dialog body — exactly the bug report.
  const event = dispatchPaste(document, dialog, fileClipboard());
  await flushAsync();

  assert.equal(event.defaultPrevented, true, "a file paste is intercepted");
  assert.equal(dotNetRef.calls.length, 1);
  assert.equal(dotNetRef.calls[0].name, "OnPasteAttachmentsAsync");
  assert.deepEqual(dotNetRef.calls[0].payload, [
    {
      fileName: "pasted-shot.png",
      contentType: "image/png",
      base64: "cGFzdGU="
    }
  ]);
});

test("a text-only paste fires no callback and keeps the browser default", async (t) => {
  globalThis.FileReader = StubFileReader;
  const { document, composer } = mountDialog();
  const dotNetRef = createDotNetRef();
  bridge.destroy();
  t.after(() => bridge.destroy());

  bridge.init("intake-composer", dotNetRef);

  const event = dispatchPaste(document, composer, {
    files: [],
    items: [{ kind: "string", getAsFile: () => null }]
  });
  await flushAsync();

  assert.equal(event.defaultPrevented, false, "text paste is not prevented");
  assert.equal(dotNetRef.calls.length, 0);
});

test("a paste outside the composer but inside the open modal still attaches", async (t) => {
  globalThis.FileReader = StubFileReader;
  const { document, hint } = mountDialog();
  const dotNetRef = createDotNetRef();
  bridge.destroy();
  t.after(() => bridge.destroy());

  bridge.init("intake-composer", dotNetRef);

  const event = dispatchPaste(document, hint, fileClipboard());
  await flushAsync();

  assert.equal(event.defaultPrevented, true, "a file paste is intercepted");
  assert.equal(dotNetRef.calls.length, 1);
  assert.equal(dotNetRef.calls[0].name, "OnPasteAttachmentsAsync");
});

test("destroy removes the document listener", async (t) => {
  globalThis.FileReader = StubFileReader;
  const { document, dialog } = mountDialog();
  const dotNetRef = createDotNetRef();
  bridge.destroy();
  t.after(() => bridge.destroy());

  bridge.init("intake-composer", dotNetRef);
  dispatchPaste(document, dialog, fileClipboard());
  await flushAsync();
  assert.equal(dotNetRef.calls.length, 1);

  bridge.destroy();

  const afterDestroy = dispatchPaste(document, dialog, fileClipboard());
  await flushAsync();

  assert.equal(afterDestroy.defaultPrevented, false, "the destroyed bridge no longer intercepts");
  assert.equal(dotNetRef.calls.length, 1, "destroy leaves no listener behind");
});
