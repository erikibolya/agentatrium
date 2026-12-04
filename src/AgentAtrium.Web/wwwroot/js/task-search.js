// Keyboard and focus bridge for the board task search.
//
// The global shortcut must work even when focus is outside the search button, so it is registered
// on window and calls back into .NET. Selection scrolls the row after Blazor has rendered it.

let dotNetRef = null;

function onKeyDown(event) {
  if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === "k") {
    event.preventDefault();
    if (dotNetRef) {
      void dotNetRef.invokeMethodAsync("OpenSearchFromShortcutAsync").catch(() => {
        // The circuit may have closed between the key press and the interop call.
      });
    }
  }
}

/** Register Ctrl/Cmd+K for the board search dialog. */
export function registerShortcut(ref) {
  destroyShortcut();
  dotNetRef = ref;
  window.addEventListener("keydown", onKeyDown);
}

/** Remove the global shortcut listener and release the component reference. */
export function destroyShortcut() {
  window.removeEventListener("keydown", onKeyDown);
  dotNetRef = null;
}

/** Focus an element by id, for returning focus to the trigger after the dialog closes. */
export function focus(elementId) {
  document.getElementById(elementId)?.focus();
}

/**
 * Bring a board row into view after the next paint. The dialog closes in the same render batch as
 * the selection, so the row exists by the time the callback runs.
 */
export function scrollToTask(taskId) {
  const scroll = () => {
    const row = document.querySelector(`[data-task-id="${CSS.escape(taskId)}"]`);
    row?.scrollIntoView({ block: "center", behavior: "smooth" });
  };

  requestAnimationFrame(() => requestAnimationFrame(scroll));
}
