// Admin light/dark: js/header.js (the shared header) owns the homeport_theme cookie; this tells AdminLayout when the
// choice changes so MudBlazor's colors follow.
import './header.js';

let handler = null;

// Returns the current choice: 'system', 'light' or 'dark'.
export function listen(dotnet) {
  stop();
  handler = event => dotnet.invokeMethodAsync('OnThemeChange', event.detail.choice, event.detail.dark);
  document.addEventListener('hp:themechange', handler);
  return window.HomePortHeader?.currentChoice() ?? 'system';
}

export function stop() {
  if (handler) {
    document.removeEventListener('hp:themechange', handler);
    handler = null;
  }
}