// The last page of "Confirm with <provider>" in a new tab (OidcConfirm.DonePage): tells the form that opened it how it
// went. Only a hint: that form asks the server what counts now.
(() => {
  const { result, page } = document.currentScript.dataset;
  try {
    const channel = new BroadcastChannel('homeport-confirm');
    channel.postMessage({ result, page });
    channel.close();
  } catch {
    // Without it, the page looks again when it's next shown.
  }
})();
