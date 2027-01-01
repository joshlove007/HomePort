// The last page of "Confirm with <provider>" in a small window (OidcConfirm.DonePage): tells the box that opened it how it
// went, and closes once it worked. Only a hint: that box asks the server what counts now.
(() => {
  const { result, page } = document.currentScript.dataset;
  try {
    const channel = new BroadcastChannel('homeport-confirm');
    channel.postMessage({ result, page });
    channel.close();
  } catch {
    // Without it, the box finds out by itself.
  }
  // Nothing happens where the browser doesn't let a page close itself: it says to close it.
  if (result === 'ok') {
    setTimeout(() => window.close(), 300);
  }
})();
