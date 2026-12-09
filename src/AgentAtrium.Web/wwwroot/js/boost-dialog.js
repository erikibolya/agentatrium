// Keyboard/focus bridge for the temporary-boost dialog.
//
// The dialog declares itself as `aria-modal="true"`, so Tab must stay inside it and closing must
// return focus to the control that opened it. The module remembers the active element at open
// time (the Boost button or the badge's Manage button), traps Tab/Shift+Tab inside the dialog and
// restores the trigger on close. Release is best-effort: the dialog still closes when the circuit
// or the document changed underneath it.

const FOCUSABLE = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])'
].join(',');

let active = null;

function focusableItems(root) {
  return Array.from(root.querySelectorAll(FOCUSABLE)).filter((element) => {
    if (element.hidden || element.getAttribute('aria-hidden') === 'true') {
      return false;
    }

    if (element.offsetParent === null && element.getClientRects?.().length === 0) {
      return false;
    }

    return true;
  });
}

function handleKeyDown(event) {
  if (!active || event.key !== 'Tab') {
    return;
  }

  const items = focusableItems(active.dialog);
  if (items.length === 0) {
    event.preventDefault();
    active.dialog.focus();
    return;
  }

  const first = items[0];
  const last = items[items.length - 1];
  const current = document.activeElement;

  if (event.shiftKey && (current === first || current === active.dialog)) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && current === last) {
    event.preventDefault();
    first.focus();
  }
}

/** Trap Tab inside `dialog` and remember the element that opened it. */
export function open(dialog) {
  close(false);

  if (!dialog) {
    return;
  }

  active = {
    dialog,
    previous: document.activeElement instanceof HTMLElement ? document.activeElement : null
  };

  document.addEventListener('keydown', handleKeyDown, true);
  if (typeof dialog.focus === 'function') {
    dialog.focus();
  }
}

/** Release the trap and, unless asked not to, return focus to the opening control. */
export function close(restore = true) {
  if (!active) {
    return;
  }

  const { previous } = active;
  active = null;
  document.removeEventListener('keydown', handleKeyDown, true);

  if (restore && previous && typeof previous.focus === 'function' && document.contains(previous)) {
    previous.focus();
  }
}
