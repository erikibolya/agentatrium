// Focus management for the project lifecycle dialog and the project card menu.
// The server-rendered markup carries the copy, attributes and ids; this module only moves focus
// so the modal traps Tab and returns focus to the control that opened it.

const FOCUSABLE = [
    'button:not([disabled])',
    'input:not([disabled])',
    'select:not([disabled])',
    'textarea:not([disabled])',
    'a[href]',
    '[tabindex]:not([tabindex="-1"])'
].join(',');

let cleanup = null;

function focusableItems(root) {
    return Array.from(root.querySelectorAll(FOCUSABLE))
        .filter((element) => element.offsetParent !== null || element === document.activeElement);
}

export function activateDialog(dialog, returnFocusId, initialFocusSelector) {
    deactivateDialog();
    if (!dialog) {
        return;
    }

    const returnFocus = returnFocusId ? document.getElementById(returnFocusId) : document.activeElement;

    const onKeyDown = (event) => {
        if (event.key !== 'Tab') {
            return;
        }

        const items = focusableItems(dialog);
        if (items.length === 0) {
            event.preventDefault();
            return;
        }

        const first = items[0];
        const last = items[items.length - 1];
        const active = document.activeElement;

        if (event.shiftKey) {
            if (active === first || !dialog.contains(active)) {
                event.preventDefault();
                last.focus();
            }
        } else if (active === last || !dialog.contains(active)) {
            event.preventDefault();
            first.focus();
        }
    };

    dialog.addEventListener('keydown', onKeyDown, true);
    cleanup = () => {
        dialog.removeEventListener('keydown', onKeyDown, true);
        if (returnFocus && typeof returnFocus.focus === 'function') {
            try {
                returnFocus.focus();
            } catch {
                // The invoking control may have been replaced; nothing else to restore.
            }
        }
    };

    const initial = initialFocusSelector ? dialog.querySelector(initialFocusSelector) : null;
    const target = initial || focusableItems(dialog)[0];
    if (target) {
        target.focus();
    }
}

export function deactivateDialog() {
    if (cleanup) {
        const run = cleanup;
        cleanup = null;
        run();
    }
}

export function focusById(id) {
    if (!id) {
        return;
    }

    const element = document.getElementById(id);
    if (element) {
        element.focus();
    }
}
