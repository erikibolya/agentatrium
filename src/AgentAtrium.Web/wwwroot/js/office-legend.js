// Focus bridge for the office status-ring legend.
//
// The dialog closes in the same render batch as the trigger's aria-expanded change, so focus is
// returned by id once the trigger is still/again part of the document. The legend itself carries
// no canvas state: opening or closing it never redraws or resizes the office.

/** Focus an element by id, for returning focus to the info button after the legend closes. */
export function focus(elementId) {
  document.getElementById(elementId)?.focus();
}
