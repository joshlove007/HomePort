(() => {
  'use strict';
  const script = document.currentScript;
  const reload = () => { location.replace(script.dataset.reload); };
  document.querySelector('[data-hp-dock-reload]').addEventListener('click', reload);
  const channel = script.dataset.channel;
  let broadcast;
  try {
    if ('BroadcastChannel' in window) {
      broadcast = new BroadcastChannel(channel);
      broadcast.addEventListener('message', event => {
        if (event.data?.signedIn === true) reload();
      });
    }
  } catch { /* Storage is the fallback. */ }
  window.addEventListener('storage', event => {
    if (event.key === channel && event.newValue) reload();
  });
})();
