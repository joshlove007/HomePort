// StepUpField.razor waits here while "Confirm with <provider>" runs in another tab. The word from confirm-done.js only
// says how it went; the server decides what counts. Looking again whenever the page is shown covers a missed message.
export function listen(root, page, field) {
  const tell = result => field.invokeMethodAsync('ConfirmedElsewhereAsync', result).catch(() => {});
  // A double click opens one tab, not two.
  let opened = null;
  const clicked = event => {
    if (!event.target.closest?.('a[target="_blank"][href*="/confirm?"]')) {
      return;
    }
    const now = Date.now();
    if (opened !== null && (event.detail > 1 || now - opened < 1000)) {
      event.preventDefault();
      return;
    }
    opened = now;
  };
  root.addEventListener('click', clicked);
  let channel = null;
  try {
    channel = new BroadcastChannel('homeport-confirm');
    channel.onmessage = ({ data }) => {
      const result = typeof data?.result === 'string' ? data.result.slice(0, 20) : null;
      // It counts for the whole session, so every form looks again. What went wrong is only for the form that asked; an
      // answer that couldn't name it is for any that did.
      const mine = data?.page ? data.page === page : opened !== null;
      tell(result === 'ok' || mine ? result : null);
    };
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
      root.removeEventListener('click', clicked);
      document.removeEventListener('visibilitychange', shown);
    },
  };
}
