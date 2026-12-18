// Bookmarks homepage widget: homepage.js never sets style attributes, so each bookmark's colours arrive as data-bm-*
// attributes and are copied here into the CSS variables css/bookmarks.css uses. Only #rrggbb values are taken.
(() => {
  'use strict';

  const colour = /^#[0-9a-f]{6}$/i;
  const names = ['text', 'left', 'base', 'right', 'border'];

  document.addEventListener('hp:data', event => {
    const card = event.target;
    if (!(card instanceof Element) || !card.matches('[data-hp-widget="bookmarks"]')) {
      return;
    }

    card.querySelectorAll('.hp-bookmark').forEach(link => {
      for (const name of names) {
        const value = link.getAttribute(`data-bm-${name}`);
        if (value && colour.test(value)) {
          link.style.setProperty(`--bm-${name}`, value);
        } else {
          link.style.removeProperty(`--bm-${name}`);
        }
      }
    });
  });
})();
