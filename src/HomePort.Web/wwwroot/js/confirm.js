// StepUpField.razor waits here while "Confirm with <provider>" runs in another tab. The word from confirm-done.js only
// says how it went; the server decides what counts. Looking again whenever the page is shown covers a missed message.
export function listen(field) {
  const tell = result => field.invokeMethodAsync('ConfirmedElsewhereAsync', result).catch(() => {});
  let channel = null;
  try {
    channel = new BroadcastChannel('homeport-confirm');
    channel.onmessage = event => tell(typeof event.data === 'string' ? event.data.slice(0, 20) : null);
  } catch {
    // Looking again below still works.
  }
  const shown = () => {
    if (document.visibilityState === 'visible') {
      tell(null);
    }
  };
  document.addEventListener('visibilitychange', shown);
  return {
    stop() {
      channel?.close();
      document.removeEventListener('visibilitychange', shown);
    },
  };
}
