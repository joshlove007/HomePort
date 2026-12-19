// HomePort Donate card: sends the amount to HomePort, which asks Stripe for a hosted checkout page, then opens that page.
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
    const decimals = Number(form.dataset.decimals) === 0 ? 0 : 2;
    const value = Number(String(input?.value || '').replace(',', '.'));
    const minimum = Number(input?.min || 0);
    if (!Number.isFinite(value) || value <= 0 || value < minimum) {
      showError(form, `Enter an amount of at least ${input?.min || 'the minimum'}.`);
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
        body: JSON.stringify({ amount: Math.round(value * 10 ** decimals) }),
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
