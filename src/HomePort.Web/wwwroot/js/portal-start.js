// Loaded before the portal markup (PortalLayout), so it runs before anything is drawn.
// 1. A sidebar someone hid on a wide screen stays hidden without first flashing in: the choice is in local storage
//    under the hash of their user id that PortalLayout puts on this script (data-hp-store), like the categories
//    portal.js remembers.
// 2. Marks each tab iframe whose page finishes loading, so portal.js, which runs at the end of the page, also knows
//    about an app that was quicker than it. Load events don't bubble, but they can be caught on the way down.
(() => {
  // Scripts run here, so app.css may cover a loading app (portal.js uncovers it).
  document.documentElement.classList.add('hp-scripted');
  const store = document.currentScript?.dataset.hpStore;
  try {
    if (store && localStorage.getItem(`homeport.sidebar.${store}`) === 'hidden') {
      document.documentElement.classList.add('hp-sidebar-hidden');
    }
  } catch {
    // Storage off: the sidebar just starts shown.
  }

  document.addEventListener('load', event => {
    const frame = event.target;
    if (frame instanceof HTMLIFrameElement && frame.classList.contains('hp-frame') && frame.getAttribute('src')) {
      frame.dataset.hpLoadSeen = 'true';
    }
  }, true);
})();
