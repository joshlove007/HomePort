// The account pages (Components/Portal/AccountShell.razor). The server writes times as "2 hours ago" with the UTC
// time in the tooltip; this puts the reader's own local time there instead (and in the text, for data-hp-local="text",
// or only its day, for data-hp-local="day").
// On narrow screens the section menu is a row of tabs that may scroll: the current one is brought into view.
(() => {
  const full = new Intl.DateTimeFormat(undefined, { dateStyle: 'full', timeStyle: 'short' });
  const short = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  const day = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });
  document.querySelectorAll('time[data-hp-local]').forEach(element => {
    const when = new Date(element.dateTime);
    if (Number.isNaN(when.getTime())) return;
    element.title = full.format(when);
    if (element.dataset.hpLocal === 'text') element.textContent = short.format(when);
    if (element.dataset.hpLocal === 'day') element.textContent = day.format(when);
  });

  const nav = document.querySelector('.hp-account-nav');
  const current = nav && nav.querySelector('[aria-current="page"]');
  if (current && nav.scrollWidth > nav.clientWidth) {
    const offset = current.getBoundingClientRect().left - nav.getBoundingClientRect().left;
    nav.scrollLeft += offset - (nav.clientWidth - current.offsetWidth) / 2;
  }
})();
