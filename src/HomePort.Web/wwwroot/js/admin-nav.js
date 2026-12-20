// The admin menu's folded groups (AdminLayout): kept per browser in the homeport_admin_nav cookie, which AdminLayout
// reads while prerendering, so the menu's first paint is already the way it was left.
export function remember(folded) {
  const secure = location.protocol === 'https:' ? '; secure' : '';
  document.cookie = folded
    ? `homeport_admin_nav=${encodeURIComponent(folded)}; path=/admin; max-age=31536000; samesite=lax${secure}`
    : `homeport_admin_nav=; path=/admin; max-age=0; samesite=lax${secure}`;
}
