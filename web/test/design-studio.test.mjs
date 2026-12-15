import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

// Load the exact shipped module as an ES module from a data URL (the deployed JS lives outside
// `web/`, where the repository's package type would otherwise make Node treat it as CommonJS).
const source = await readFile(
  new URL('../../src/AgentAtrium.Web/wwwroot/js/design-studio.js', import.meta.url),
  'utf8');
const studio = await import(
  `data:text/javascript;base64,${Buffer.from(source, 'utf8').toString('base64')}`);

class FakeClassList {
  constructor() {
    this.values = new Set();
  }

  add(value) {
    this.values.add(value);
  }

  remove(value) {
    this.values.delete(value);
  }

  contains(value) {
    return this.values.has(value);
  }
}

class FakeElement {
  constructor(name) {
    this.name = name;
    this.attributes = new Map();
    this.style = {};
    this.classList = new FakeClassList();
    this.textContent = '';
    this.listeners = new Map();
    this.captured = [];
    this.released = [];
    this.focused = false;
    this.hidden = false;
    this.offsetParent = {};
    this.parentElement = null;
    this.id = '';
  }

  closest(selector) {
    let node = this;
    while (node) {
      if (selector.startsWith('#')) {
        if (node.id === selector.slice(1)) {
          return node;
        }
      } else {
        const testIdMatch = selector.match(/^\[data-testid="([^"]+)"\]$/);
        if (testIdMatch && node.getAttribute?.('data-testid') === testIdMatch[1]) {
          return node;
        }
      }

      node = node.parentElement ?? null;
    }

    return null;
  }

  addEventListener(type, listener) {
    if (!this.listeners.has(type)) {
      this.listeners.set(type, new Set());
    }

    this.listeners.get(type).add(listener);
  }

  removeEventListener(type, listener) {
    this.listeners.get(type)?.delete(listener);
  }

  dispatch(type, event = {}) {
    const payload = {
      type,
      defaultPrevented: false,
      preventDefault() {
        this.defaultPrevented = true;
      },
      ...event
    };

    for (const listener of [...(this.listeners.get(type) ?? [])]) {
      listener(payload);
    }

    return payload;
  }

  setAttribute(name, value) {
    this.attributes.set(name, String(value));
  }

  getAttribute(name) {
    return this.attributes.has(name) ? this.attributes.get(name) : null;
  }

  setPointerCapture(pointerId) {
    this.captured.push(pointerId);
  }

  releasePointerCapture(pointerId) {
    this.released.push(pointerId);
  }

  focus() {
    this.focused = true;
    if (globalThis.document) {
      globalThis.document.activeElement = this;
    }
  }

  querySelector() {
    return null;
  }

  querySelectorAll() {
    return [];
  }

  getClientRects() {
    return [{}];
  }
}

function installDocument(elements = {}) {
  const documentListeners = new Map();
  const doc = {
    elements,
    activeElement: null,
    fullscreenEnabled: false,
    fullscreenElement: null,
    getElementById: (id) => elements[id] ?? null,
    querySelector: () => null,
    addEventListener: (type, listener) => {
      if (!documentListeners.has(type)) {
        documentListeners.set(type, new Set());
      }

      documentListeners.get(type).add(listener);
    },
    removeEventListener: (type, listener) => {
      documentListeners.get(type)?.delete(listener);
    },
    contains: () => true,
    exitFullscreen: async () => {
      doc.fullscreenElement = null;
    }
  };

  const dispatchDocument = (type, event = {}) => {
    const payload = {
      type,
      defaultPrevented: false,
      preventDefault() {
        this.defaultPrevented = true;
      },
      ...event
    };

    for (const listener of [...(documentListeners.get(type) ?? [])]) {
      listener(payload);
    }

    return payload;
  };

  globalThis.document = doc;
  globalThis.window = {
    matchMedia: () => ({ matches: false })
  };
  globalThis.HTMLElement = FakeElement;
  return { doc, dispatchDocument };
}

function createResizerDom() {
  const handle = new FakeElement('resizer');
  handle.id = 'design-preview-resizer';
  handle.setAttribute('data-width', '1280');
  handle.setAttribute('data-preview-width', '1280');
  handle.setAttribute('data-preset', 'desktop');
  handle.setAttribute('aria-valuenow', '1280');
  handle.setAttribute('aria-valuetext', '1280 px');
  const frame = new FakeElement('frame');
  frame.setAttribute('data-preview-width', '1280');
  frame.setAttribute('data-viewport', 'desktop');
  const stage = new FakeElement('stage');
  stage.setAttribute('data-preview-width', '1280');
  stage.setAttribute('data-viewport', 'desktop');
  const readout = new FakeElement('readout');
  readout.setAttribute('data-width', '1280');
  readout.textContent = '1280 px';
  const phone = new FakeElement('phone');
  const tablet = new FakeElement('tablet');
  const desktop = new FakeElement('desktop');
  const elements = {
    handle,
    frame,
    stage,
    readout,
    phone,
    tablet,
    desktop
  };
  const installed = installDocument(elements);
  return { handle, frame, stage, readout, phone, tablet, desktop, ...installed };
}

test('clampWidth clamps to bounds and presetForWidth/widthForPreset map exact presets', () => {
  assert.equal(studio.clampWidth(100, 320, 1920), 320);
  assert.equal(studio.clampWidth(5000, 320, 1920), 1920);
  assert.equal(studio.clampWidth(820, 320, 1920), 820);
  assert.equal(studio.clampWidth(390.4, 320, 1920), 390);
  assert.equal(studio.presetForWidth(390), 'phone');
  assert.equal(studio.presetForWidth(820), 'tablet');
  assert.equal(studio.presetForWidth(1280), 'desktop');
  assert.equal(studio.presetForWidth(321), 'custom');
  assert.equal(studio.presetForWidth(1919), 'custom');
  assert.equal(studio.widthForPreset('phone'), 390);
  assert.equal(studio.widthForPreset('tablet'), 820);
  assert.equal(studio.widthForPreset('desktop'), 1280);
  assert.equal(studio.widthForPreset('custom'), null);
});

test('resizer drag updates width/readout live, clamps and commits once on pointerup', () => {
  const dom = createResizerDom();
  const commits = [];
  const dotNetRef = {
    invokeMethodAsync: (method, value) => {
      commits.push([method, value]);
      return Promise.resolve();
    }
  };

  const init = studio.attachResizer({
    handleId: 'handle',
    frameId: 'frame',
    stageId: 'stage',
    readoutId: 'readout',
    presetIds: { phone: 'phone', tablet: 'tablet', desktop: 'desktop' },
    dotNetRef,
    min: 320,
    max: 1920,
    initialWidth: 1280
  });
  assert.deepEqual(init, { narrow: false });

  const down = dom.handle.dispatch('pointerdown', { button: 0, pointerId: 7, clientX: 100 });
  assert.equal(down.defaultPrevented, true);
  assert.equal(dom.handle.classList.contains('is-dragging'), true);
  assert.deepEqual(dom.handle.captured, [7]);

  dom.handle.dispatch('pointermove', { pointerId: 7, clientX: 60 });
  assert.equal(dom.frame.style.width, '1240px');
  assert.equal(dom.readout.textContent, '1240 px');
  assert.equal(dom.handle.getAttribute('aria-valuenow'), '1240');
  assert.equal(dom.handle.getAttribute('aria-valuetext'), '1240 px');
  assert.equal(dom.frame.getAttribute('data-preview-width'), '1240');
  assert.equal(dom.frame.getAttribute('data-viewport'), 'custom');
  assert.equal(dom.handle.getAttribute('data-preview-width'), '1240');
  assert.equal(dom.handle.getAttribute('data-preset'), 'custom');
  assert.equal(dom.desktop.getAttribute('aria-pressed'), 'false');

  dom.handle.dispatch('pointermove', { pointerId: 7, clientX: -5000 });
  assert.equal(dom.frame.style.width, '320px');
  assert.equal(dom.readout.textContent, '320 px');
  assert.equal(dom.handle.getAttribute('aria-valuenow'), '320');

  dom.handle.dispatch('pointermove', { pointerId: 7, clientX: 5000 });
  assert.equal(dom.frame.style.width, '1920px');
  assert.equal(dom.readout.textContent, '1920 px');
  assert.equal(dom.handle.getAttribute('aria-valuenow'), '1920');

  dom.handle.dispatch('pointermove', { pointerId: 7, clientX: -360 });
  assert.equal(dom.frame.style.width, '820px');
  assert.equal(dom.tablet.getAttribute('aria-pressed'), 'true');
  assert.equal(dom.desktop.getAttribute('aria-pressed'), 'false');

  dom.handle.dispatch('pointerup', { pointerId: 7 });
  // A lostpointercapture fired after pointerup must not commit twice.
  dom.handle.dispatch('lostpointercapture', { pointerId: 7 });
  assert.equal(dom.handle.classList.contains('is-dragging'), false);
  assert.deepEqual(commits, [['OnPreviewResizerCommittedAsync', 820]]);

  studio.detachResizer();
});

test('Escape cancels an active drag, restores the start width and does not commit', () => {
  const dom = createResizerDom();
  const commits = [];
  const dotNetRef = {
    invokeMethodAsync: (method, value) => {
      commits.push([method, value]);
      return Promise.resolve();
    }
  };

  studio.attachResizer({
    handleId: 'handle',
    frameId: 'frame',
    stageId: 'stage',
    readoutId: 'readout',
    presetIds: { phone: 'phone', tablet: 'tablet', desktop: 'desktop' },
    dotNetRef,
    min: 320,
    max: 1920,
    initialWidth: 1280
  });

  dom.handle.dispatch('pointerdown', { button: 0, pointerId: 3, clientX: 50 });
  dom.handle.dispatch('pointermove', { pointerId: 3, clientX: 500 });
  assert.equal(dom.frame.style.width, '1730px');

  const escape = dom.dispatchDocument('keydown', { key: 'Escape' });
  assert.equal(escape.defaultPrevented, true);
  assert.equal(dom.frame.style.width, '1280px');
  assert.equal(dom.readout.textContent, '1280 px');
  assert.equal(dom.handle.classList.contains('is-dragging'), false);

  dom.handle.dispatch('pointerup', { pointerId: 3 });
  assert.deepEqual(commits, []);
  studio.detachResizer();
});

test('live drag preserves the Blazor text node and disables iframe hit-testing until pointerup', () => {
  const dom = createResizerDom();
  const textNode = { nodeType: 3, nodeValue: '1280 px' };
  dom.readout.firstChild = textNode;
  dom.readout.childNodes = [textNode];
  dom.readout.textContent = 'stale detached node';

  const iframe = new FakeElement('iframe');
  dom.frame.querySelector = (selector) => (selector === 'iframe' ? iframe : null);

  studio.attachResizer({
    handleId: 'handle',
    frameId: 'frame',
    stageId: 'stage',
    readoutId: 'readout',
    presetIds: { phone: 'phone', tablet: 'tablet', desktop: 'desktop' },
    min: 320,
    max: 1920,
    initialWidth: 1280
  });

  dom.handle.dispatch('pointerdown', { button: 0, pointerId: 9, clientX: 100 });
  assert.equal(iframe.style.pointerEvents, 'none');
  dom.handle.dispatch('pointermove', { pointerId: 9, clientX: 40 });
  assert.equal(textNode.nodeValue, '1220 px');
  assert.equal(dom.readout.textContent, 'stale detached node');
  assert.equal(dom.readout.firstChild, textNode);

  dom.handle.dispatch('pointerup', { pointerId: 9 });
  assert.equal(iframe.style.pointerEvents, '');

  dom.handle.dispatch('pointerdown', { button: 0, pointerId: 10, clientX: 100 });
  dom.handle.dispatch('pointermove', { pointerId: 10, clientX: 200 });
  assert.equal(iframe.style.pointerEvents, 'none');
  dom.dispatchDocument('keydown', { key: 'Escape' });
  assert.equal(iframe.style.pointerEvents, '');
  assert.equal(textNode.nodeValue, '1220 px');

  studio.detachResizer();
});

test('keyboard default prevention covers only handled resizer and tablist keys', () => {
  const dom = createResizerDom();
  studio.attachResizer({
    handleId: 'handle',
    frameId: 'frame',
    stageId: 'stage',
    readoutId: 'readout',
    presetIds: { phone: 'phone', tablet: 'tablet', desktop: 'desktop' },
    min: 320,
    max: 1920,
    initialWidth: 1280
  });

  for (const key of ['ArrowRight', 'ArrowLeft', 'PageUp', 'PageDown', 'Home', 'End']) {
    const event = dom.dispatchDocument('keydown', { key, target: dom.handle });
    assert.equal(event.defaultPrevented, true, `resizer ${key} should prevent default`);
  }

  const shiftArrow = dom.dispatchDocument('keydown', {
    key: 'ArrowRight',
    shiftKey: true,
    target: dom.handle
  });
  assert.equal(shiftArrow.defaultPrevented, true);
  assert.equal(dom.dispatchDocument('keydown', { key: 'a', target: dom.handle }).defaultPrevented, false);
  assert.equal(dom.dispatchDocument('keydown', { key: 'Tab', target: dom.handle }).defaultPrevented, false);

  const variantTabs = new FakeElement('variant-tabs');
  variantTabs.setAttribute('data-testid', 'design-variant-tabs');
  const variantTab = new FakeElement('variant-tab');
  variantTab.parentElement = variantTabs;

  const panelTabs = new FakeElement('panel-tabs');
  panelTabs.setAttribute('data-testid', 'design-panel-tabs');
  const panelTab = new FakeElement('panel-tab');
  panelTab.parentElement = panelTabs;

  for (const [target, label] of [[variantTab, 'variant'], [panelTab, 'panel']]) {
    for (const key of ['ArrowRight', 'ArrowLeft', 'Home', 'End', 'Enter', ' ']) {
      const event = dom.dispatchDocument('keydown', { key, target });
      assert.equal(event.defaultPrevented, true, `${label} tablist ${key} should prevent default`);
    }

    assert.equal(dom.dispatchDocument('keydown', { key: 'Tab', target }).defaultPrevented, false);
    assert.equal(dom.dispatchDocument('keydown', { key: 'a', target }).defaultPrevented, false);
    assert.equal(dom.dispatchDocument('keydown', { key: 'Escape', target }).defaultPrevented, false);
  }

  studio.detachResizer();
  assert.equal(dom.dispatchDocument('keydown', { key: 'ArrowRight', target: dom.handle }).defaultPrevented, false);
});

test('enterFullscreen resolves native, listens for fullscreenchange exit once, and falls back to overlay', async () => {
  const stage = new FakeElement('stage');
  const { doc, dispatchDocument } = installDocument({ stage });
  doc.fullscreenEnabled = true;
  let requestedOptions = null;
  stage.requestFullscreen = async (options) => {
    requestedOptions = options;
    doc.fullscreenElement = stage;
  };

  const calls = [];
  const dotNetRef = {
    invokeMethodAsync: (method, value) => {
      calls.push([method, value]);
      return Promise.resolve();
    }
  };

  const mode = await studio.enterFullscreen('stage', dotNetRef);
  assert.equal(mode, 'native');
  assert.deepEqual(requestedOptions, { navigationUI: 'hide' });
  assert.equal(doc.fullscreenElement, stage);

  doc.fullscreenElement = null;
  dispatchDocument('fullscreenchange');
  dispatchDocument('fullscreenchange');
  assert.deepEqual(calls, [['OnNativeFullscreenChangedAsync', false]]);

  let typeErrorRetried = false;
  const retryStage = new FakeElement('retry');
  const second = installDocument({ retry: retryStage });
  second.doc.fullscreenEnabled = true;
  retryStage.requestFullscreen = async (options) => {
    if (options) {
      throw new TypeError('options unsupported');
    }

    typeErrorRetried = true;
    second.doc.fullscreenElement = retryStage;
  };
  assert.equal(await studio.enterFullscreen('retry', dotNetRef), 'native');
  assert.equal(typeErrorRetried, true);

  const overlayStage = new FakeElement('overlay');
  const third = installDocument({ overlay: overlayStage });
  third.doc.fullscreenEnabled = true;
  overlayStage.requestFullscreen = async () => {
    throw new Error('denied');
  };
  assert.equal(await studio.enterFullscreen('overlay', dotNetRef), 'overlay');

  const disabledStage = new FakeElement('disabled');
  const fourth = installDocument({ disabled: disabledStage });
  fourth.doc.fullscreenEnabled = false;
  assert.equal(await studio.enterFullscreen('disabled', dotNetRef), 'overlay');

  studio.dispose();
});
