// Clipboard bridge for the "Talk to Aria" composer.
//
// Only a paste that actually carries files is intercepted. A text-only paste returns without
// calling preventDefault, so the textarea keeps the browser's normal text paste.

const listeners = new Map();

/**
 * Listen for paste events on the composer and forward clipboard files to .NET as base64.
 * @param {string} elementId the composer element id
 * @param {DotNetObjectReference} dotNetRef the component reference
 */
export function init(elementId, dotNetRef) {
  destroy();

  const target = document.getElementById(elementId);
  if (!target) {
    return;
  }

  const handler = (event) => {
    const clipboard = event.clipboardData;
    if (!clipboard) {
      return;
    }

    const files = collectFiles(clipboard);
    if (files.length === 0) {
      // Text-only paste: leave the default action alone.
      return;
    }

    event.preventDefault();
    void sendFiles(files, dotNetRef).catch(() => {
      // The circuit may have closed between the paste and the interop call.
    });
  };

  target.addEventListener('paste', handler);
  listeners.set(elementId, { target, handler });
}

/** Remove every paste listener registered by this module. */
export function destroy() {
  for (const { target, handler } of listeners.values()) {
    target.removeEventListener('paste', handler);
  }

  listeners.clear();
}

function collectFiles(clipboard) {
  const files = Array.from(clipboard.files ?? []);
  if (files.length > 0) {
    return files;
  }

  return Array.from(clipboard.items ?? [])
    .filter((item) => item.kind === 'file')
    .map((item) => item.getAsFile())
    .filter((file) => file !== null);
}

async function sendFiles(files, dotNetRef) {
  const payload = [];

  for (const file of files) {
    try {
      payload.push({
        fileName: file.name || fallbackName(file),
        contentType: file.type || 'application/octet-stream',
        base64: await readBase64(file)
      });
    } catch {
      // Skip a clipboard item the browser cannot read; the other files still go through.
    }
  }

  if (payload.length > 0) {
    await dotNetRef.invokeMethodAsync('OnPasteAttachmentsAsync', payload);
  }
}

function fallbackName(file) {
  if (file.type && file.type.startsWith('image/')) {
    const extension = file.type.split('/')[1] || 'png';
    return `pasted-image.${extension}`;
  }

  return 'pasted-file';
}

function readBase64(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      const result = typeof reader.result === 'string' ? reader.result : '';
      const comma = result.indexOf(',');
      resolve(comma >= 0 ? result.slice(comma + 1) : result);
    };
    reader.onerror = () => reject(reader.error ?? new Error('The pasted file could not be read.'));
    reader.readAsDataURL(file);
  });
}
