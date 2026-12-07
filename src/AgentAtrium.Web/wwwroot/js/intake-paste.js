// Clipboard bridge for the "Talk to Aria" composer.
//
// Only a paste that actually carries files is intercepted. A text-only paste returns without
// calling preventDefault, so the textarea keeps the browser's normal text paste.

const listeners = new Map();

/**
 * Listen for paste events while the intake dialog is open and forward clipboard files to .NET as
 * base64. The listener lives on the document, not on the composer, because a paste only reaches
 * the composer when focus is already inside it; opening the modal leaves focus on the button.
 * @param {string} elementId the composer element id, used as the dialog anchor
 * @param {DotNetObjectReference} dotNetRef the component reference
 */
export function init(elementId, dotNetRef) {
  destroy();

  const composer = document.getElementById(elementId);
  if (!composer) {
    return;
  }

  const handler = (event) => {
    // The listener is registered only while the dialog is open. If the composer was detached
    // without a destroy() (for example the circuit re-rendered the page), do not take over a
    // paste that no longer belongs to the intake.
    if (composer.isConnected === false) {
      return;
    }

    const clipboard = event.clipboardData;
    if (!clipboard) {
      return;
    }

    const files = collectFiles(clipboard);
    if (files.length === 0) {
      // Text-only paste: leave the default action alone.
      return;
    }

    // A file paste anywhere in the open dialog belongs to the composer, even when focus is still
    // on the control that opened the modal or the dialog body.
    event.preventDefault();
    void sendFiles(files, dotNetRef).catch(() => {
      // The circuit may have closed between the paste and the interop call.
    });
  };

  // Capture phase: the dialog sees the paste before the focused control can stop it, and the
  // listener is removed again on destroy (modal close / component dispose).
  document.addEventListener('paste', handler, true);
  listeners.set(elementId, { target: document, handler, capture: true });
}

/** Remove every paste listener registered by this module. */
export function destroy() {
  for (const { target, handler, capture } of listeners.values()) {
    target.removeEventListener('paste', handler, capture);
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
