// Waits while HomePort restarts (Components/Admin/RestartHomePort.razor). It runs in the page that asked, so it needs
// nothing from HomePort until HomePort is back. Every answer names the process it came from (AppRestart.InstanceHeader):
// only another process than the one that was asked to stop counts as back.
export const patience = 120_000;

// Pure, so its test can run it without a browser. `ask` gives the name of the process that's ready, or null.
export async function watch({ ask, instance, show, sleep, now }) {
  const started = now();
  let late = false;
  for (;;) {
    await sleep(late ? 10_000 : 2_000);
    const answer = await ask();
    if (answer && answer !== instance) {
      show('back');
      return;
    }

    const stillThere = answer === instance;
    late = now() - started >= patience;
    show(late ? (stillThere ? 'held' : 'late') : (stillThere ? 'stopping' : 'starting'));
  }
}

export function wait(dialog, instance, header) {
  if (dialog.dataset.state) {
    return;
  }

  const show = state => {
    if (dialog.dataset.state !== state) {
      dialog.dataset.state = state;
      for (const part of dialog.querySelectorAll('[data-hp-when]')) {
        part.hidden = !part.dataset.hpWhen.split(' ').includes(state);
      }
    }
  };
  const ask = async () => {
    try {
      const response = await fetch(new URL('/healthz/ready', location.href), { cache: 'no-store', signal: AbortSignal.timeout(8_000) });
      return response.ok ? response.headers.get(header) : null;
    } catch {
      return null;
    }
  };

  show('stopping');
  // Nothing on the page works now, so it stays: a browser lets a second Escape close it whatever the page says.
  dialog.addEventListener('cancel', event => event.preventDefault());
  dialog.addEventListener('close', () => dialog.showModal());
  dialog.showModal();
  watch({ ask, instance, show, sleep: time => new Promise(done => setTimeout(done, time)), now: () => Date.now() }).then(() => {
    // They were told that unsaved changes are lost; the page's own question would only be in the way.
    window.addEventListener('beforeunload', event => event.stopImmediatePropagation(), { capture: true });
    location.reload();
  });
}
