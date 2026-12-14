// Browser-local collapse state for the board and office team groups. The key is shared so both
// surfaces remember the same teams; nothing here is persisted to the server.
const storageKey = 'atrium.board.collapsedTeams';

export function getCollapsed() {
    try {
        const parsed = JSON.parse(localStorage.getItem(storageKey) || '[]');
        return Array.isArray(parsed) ? parsed.filter(value => typeof value === 'string') : [];
    } catch (e) {
        return [];
    }
}

export function setCollapsed(ids) {
    try {
        localStorage.setItem(storageKey, JSON.stringify(Array.isArray(ids) ? ids : []));
    } catch (e) {
        // Storage may be unavailable (private mode or a blocked origin); the panel stays usable.
    }
}
