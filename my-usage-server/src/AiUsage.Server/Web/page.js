'use strict';

// What both pages need before anything is drawn, so this one is in the head.

// ---- Light or dark -------------------------------------------------------------
// The style sheet knows two looks. "auto" follows the system, also while the page is open.

const pageTheme = (() => {
  const KEY = 'aiusage-theme';
  const system = matchMedia('(prefers-color-scheme: dark)');
  let picked = 'auto';

  const read = () => {
    let kept = null;
    try { kept = localStorage.getItem(KEY); } catch { /* A private window: "auto" then. */ }
    picked = kept === 'light' || kept === 'dark' ? kept : 'auto';
  };
  const apply = () => {
    document.documentElement.dataset.theme = picked === 'auto' ? (system.matches ? 'dark' : 'light') : picked;
  };

  read();
  apply();
  system.addEventListener('change', apply);
  // Picked in another tab.
  addEventListener('storage', event => { if (event.key === KEY || event.key === null) { read(); apply(); } });

  return {
    get: () => picked,
    set(theme) {
      picked = theme;
      try {
        if (theme === 'auto') localStorage.removeItem(KEY); else localStorage.setItem(KEY, theme);
      } catch { /* Then it lasts as long as the page. */ }
      apply();
    },
  };
})();

// ---- The focus ring --------------------------------------------------------------
// For the keyboard. A button drawn anew after a click gets its focus back by script,
// which some browsers take for a reason to ring it.

addEventListener('pointerdown', () => document.documentElement.classList.add('pointed'), true);
addEventListener('keydown', () => document.documentElement.classList.remove('pointed'), true);
