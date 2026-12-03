window.atriumToggleTheme = function () {
  const root = document.documentElement;
  root.classList.toggle('light');
  try {
    localStorage.setItem('atrium-theme', root.classList.contains('light') ? 'light' : 'dark');
  } catch (e) {
    // A blocked storage must not break the toggle.
  }
};
