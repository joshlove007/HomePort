// Admin light/dark: the same homeport_theme cookie, with the same attributes, as portal.js, so one choice holds for
// the portal and the admin pages and is remembered between visits. AdminLayout reads it on the server.
const themeCookie = 'homeport_theme';

// 'light' or 'dark' saves the choice; anything else removes it, so the system setting decides again.
export function saveTheme(theme) {
  const secure = location.protocol === 'https:' ? '; secure' : '';
  const value = theme === 'light' || theme === 'dark' ? `${theme}; max-age=31536000` : '; max-age=0';
  document.cookie = `${themeCookie}=${value}; path=/; samesite=lax${secure}`;
}

// Only needed when the page wasn't prerendered: 'light', 'dark' or '' (follow the system).
export function readTheme() {
  const match = document.cookie.match(/(?:^|;\s*)homeport_theme=(light|dark)(?:;|$)/);
  return match ? match[1] : '';
}
