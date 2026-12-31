// Copy buttons on every page, live or not: <button data-hp-copy="id"> copies the text of the element (or the value of the
// field) with that id. What's copied is always on the page, so it can be selected by hand if all else fails. The button's
// [data-hp-copy-label] says "Copied" for a moment, a button with only an icon gets a tick (data-hp-copied, css), and
// screen readers hear it. A static page renders its buttons hidden, as they do nothing without this script.
(() => {
  // Over plain http, as a fresh install on a home network is, browsers don't offer the clipboard API, so the older copy
  // command stands in. It's also the way when the browser refuses.
  const copyBySelection = source => {
    const before = document.activeElement;
    const field = typeof source.select === 'function';
    const selection = window.getSelection();
    if (field) {
      source.focus({ preventScroll: true });
      source.select();
    } else {
      const range = document.createRange();
      range.selectNodeContents(source);
      selection.removeAllRanges();
      selection.addRange(range);
    }

    let copied = false;
    try {
      copied = document.execCommand('copy');
    } catch {
      copied = false;
    }

    if (copied) {
      selection.removeAllRanges();
      if (field && before && before.focus) before.focus({ preventScroll: true });
    }

    return copied;
  };

  const copy = async source => {
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText('value' in source ? source.value : source.textContent.trim());
        return true;
      } catch {
        // A permission said no: the older way, below.
      }
    }

    return copyBySelection(source);
  };

  const announce = text => {
    let status = document.getElementById('hp-copy-status');
    if (!status) {
      status = document.createElement('div');
      status.id = 'hp-copy-status';
      status.className = 'hp-visually-hidden';
      status.setAttribute('role', 'status');
      document.body.appendChild(status);
    }

    status.textContent = '';
    window.setTimeout(() => { status.textContent = text; }, 50);
  };

  // Changes the text in place: on a live page the text node belongs to Blazor.
  const flash = (button, done) => {
    const label = button.querySelector('[data-hp-copy-label]');
    const text = label && label.firstChild;
    if (text) {
      if (button.hpCopyLabel === undefined) button.hpCopyLabel = text.data;
      text.data = done ? 'Copied' : 'Press Ctrl+C';
    }

    button.toggleAttribute('data-hp-copied', done);
    window.clearTimeout(button.hpCopyTimer);
    button.hpCopyTimer = window.setTimeout(() => {
      if (text) text.data = button.hpCopyLabel;
      button.removeAttribute('data-hp-copied');
    }, 2000);
  };

  document.addEventListener('click', async event => {
    const button = event.target instanceof Element ? event.target.closest('[data-hp-copy]') : null;
    const source = button && document.getElementById(button.getAttribute('data-hp-copy'));
    if (!source) return;

    const done = await copy(source);
    flash(button, done);
    announce(done ? 'Copied.' : "It couldn't be copied, but it's selected now: press Ctrl+C.");
  });

  const show = () => document.querySelectorAll('button[data-hp-copy][hidden]').forEach(button => { button.hidden = false; });
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', show);
  else show();
})();
