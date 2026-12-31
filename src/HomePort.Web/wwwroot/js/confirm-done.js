// The last page of "Confirm with <provider>" in a new tab (OidcConfirm.DonePage): tells the admin page that opened it how
// it went. Only a hint: that page asks the server what counts now.
(() => {
  const { result } = document.currentScript.dataset;
  try {
    const channel = new BroadcastChannel('homeport-confirm');
    channel.postMessage(result);
    channel.close();
  } catch {
    // Without it, the page looks again when it's next shown.
  }
})();
