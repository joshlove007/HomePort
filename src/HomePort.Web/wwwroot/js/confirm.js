// ConfirmBox.razor: sends what's typed, and waits while "Confirm with <provider>" runs in a small window. The word from
// confirm-done.js only says how it went; the server decides what counts, and the box also asks it by itself.
export async function answer(url, body) {
  try {
    const response = await fetch(url, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    });
    return response.ok ? await response.json() : { ok: false, message: null };
  } catch {
    return { ok: false, message: null };
  }
}

export function listen(root, page, box) {
  const tell = (method, value) => box.invokeMethodAsync(method, value).catch(() => {});
  let opened = null;
  const clicked = event => {
    const link = event.target.closest?.('a[target="_blank"][href*="/confirm?"]');
    if (!link) {
      return;
    }
    // A double click opens one window, not two.
    const now = Date.now();
    if (opened !== null && (event.detail > 1 || now - opened < 1000)) {
      event.preventDefault();
      return;
    }
    opened = now;
    tell('Opened', link.dataset.provider ?? '');
    let small = null;
    try {
      small = window.open('', `hp-confirm-${page}`, 'popup,width=520,height=720');
    } catch {
      // The link opens a tab then.
    }
    if (small) {
      event.preventDefault();
      small.opener = null;
      small.location.href = link.href;
      small.focus();
    }
  };
  root.addEventListener('click', clicked);
  let channel = null;
  try {
    channel = new BroadcastChannel('homeport-confirm');
    channel.onmessage = ({ data }) => {
      const result = typeof data?.result === 'string' ? data.result.slice(0, 20) : null;
      // It counts for the whole session, so every box looks again. What went wrong is only for the one that asked; an
      // answer that couldn't name it is for any that did.
      const mine = data?.page ? data.page === page : opened !== null;
      tell('ConfirmedElsewhereAsync', result === 'ok' || mine ? result : null);
    };
  } catch {
    // The box asks the server by itself.
  }
  const shown = () => {
    if (document.visibilityState === 'visible') {
      tell('ConfirmedElsewhereAsync', null);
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
