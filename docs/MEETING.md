# Meeting room contract

The meeting room in the office is **decoration**. AgentAtrium has no persisted meeting entity,
meeting schedule, attendee list or meeting feed, and no meeting is inferred from agents being
idle, paired, talking or sitting near a table.

Rules:

- The canvas labels the room `MEETING · DECORATION` and the view chrome carries the
  `Meeting room · decoration` legend.
- The accessible note (`data-testid="office-meeting-decoration"`, `data-decoration="true"`) says
  the room is decoration and that no meeting data is read or shown.
- The office sidebar must not render a meetings feed, standup, attendee list or meeting status.
  The existing no-invented-sections test asserts this.
- Table tennis pairing for idle agents is a presentation-only activity, not a meeting. It never
  creates a task, run, booking or calendar row.
- The payload exposes `meeting = { id: "meeting", label: "MEETING", decoration: true, note }` so a
  test or future UI can prove the decoration contract without parsing canvas pixels.

If a real meeting model is added later, it needs a persisted domain entity and a read projection
before the office may show it. Until then, no code may turn the room into work state.
