// Exposes the browser's IANA timezone to the metrics page. The server cannot know the user's zone,
// so the page asks once after the first render and re-reads the range if it differs.
window.atriumTimeZone = function () {
    try {
        return Intl.DateTimeFormat().resolvedOptions().timeZone || null;
    } catch (e) {
        return null;
    }
};
