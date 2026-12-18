// Loaded before the portal markup (PortalLayout): marks each tab iframe whose page finishes loading, so portal.js,
// which runs at the end of the page, also knows about an app that was quicker than it. Load events don't bubble, but
// they can be caught on the way down.
document.addEventListener('load', event => {
  const frame = event.target;
  if (frame instanceof HTMLIFrameElement && frame.classList.contains('hp-frame') && frame.getAttribute('src')) {
    frame.dataset.hpLoadSeen = 'true';
  }
}, true);
