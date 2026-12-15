window.atriumTheme = function () {
  return document.documentElement.classList.contains('light') ? 'light' : 'dark';
};

window.atriumGetTheme = function () {
  try {
    const stored = localStorage.getItem('atrium-theme');
    if (stored === 'light' || stored === 'dark') {
      return stored;
    }
  } catch (e) {
    // A blocked storage falls back to the document class.
  }
  return window.atriumTheme();
};

window.atriumSetTheme = function (theme) {
  const root = document.documentElement;
  const light = theme === 'light';
  root.classList.toggle('light', light);
  try {
    localStorage.setItem('atrium-theme', light ? 'light' : 'dark');
  } catch (e) {
    // A blocked storage must not break the preference switch.
  }
};

window.atriumToggleTheme = function () {
  window.atriumSetTheme(window.atriumTheme() === 'light' ? 'dark' : 'light');
};
