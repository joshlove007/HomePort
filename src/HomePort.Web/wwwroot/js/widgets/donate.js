// HomePort Donate card: sends the amount as typed to HomePort, which asks Stripe for a hosted checkout page, then opens that page.
// Stripe's keys stay on the server; the only thing that comes back is the page's https address.
(() => {
  'use strict';

  if (window.hpDonateReady) {
    return;
  }

  window.hpDonateReady = true;

  const showError = (form, text) => {
    const target = form.closest('.hp-widget')?.querySelector('[data-hp-donate-error]');
    if (target) {
      target.textContent = text || '';
      target.hidden = !text;
    }
  };

  document.addEventListener('submit', async event => {
    const form = event.target instanceof HTMLFormElement && event.target.matches('form[data-hp-donate]') ? event.target : null;
    if (!form) {
      return;
    }

    event.preventDefault();
    const input = form.querySelector('input[name="amount"]');
    const button = form.querySelector('button[type="submit"]');
    // The amount goes to HomePort as typed and is never rounded: one the input's step doesn't allow (300.5 yen, 5.5
    // shillings, 7.505 dollars) is refused here, and again on the server.
    const text = String(input?.value || '').trim().replace(',', '.');
    const step = String(input?.step || '0.01');
    const allowed = step.includes('.') ? step.split('.')[1].length : 0;
    const match = /^(\d+)(?:\.(\d+))?$/.exec(text);
    const minimum = Number(input?.min || 0);
    const problem = !match || Number(text) <= 0 || Number(text) < minimum ? `Enter an amount of at least ${input?.min || 'the minimum'}.`
      : (match[2] || '').replace(/0+$/, '').length > allowed
        ? (allowed === 0 ? 'Donate a whole amount: this currency has no fractions.' : `Use at most ${allowed} decimal places.`)
        : null;
    if (problem) {
      showError(form, problem);
      input?.focus();
      return;
    }

    showError(form, null);
    if (button) {
      button.disabled = true;
    }

    try {
      const response = await fetch('homepage/donate/checkout', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { Accept: 'application/json', 'Content-Type': 'application/json', 'X-HomePort-Homepage': '1' },
        body: JSON.stringify({ amount: text }),
      });
      const data = await response.json().catch(() => null);
      const url = data && typeof data.url === 'string' ? new URL(data.url) : null;
      if (response.ok && url && url.protocol === 'https:') {
        window.location.assign(url.href);
        return;
      }

      showError(form, data && typeof data.error === 'string' ? data.error : "The donation couldn't start. Try again later.");
    } catch {
      showError(form, "Can't reach HomePort right now. Check your connection, then try again.");
    }

    if (button) {
      button.disabled = false;
    }
  });
})();
