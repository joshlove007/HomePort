// Plex single sign-on (docs/sso.md). Plex Web reads its token from localStorage on its own origin, so when Plex is
// served under HomePort's address this copies the mpt cookie there while someone is signed in with Plex SSO on, and
// removes the copy otherwise.
(() => {
    'use strict';

    const marker = 'homeport_plex_sso';
    // The layout sets data-plex-sso="1" only for a signed-in person while Plex SSO is on.
    const active = document.querySelector('[data-plex-sso="1"]') !== null;
    const cookie = active ? document.cookie.split('; ').find((c) => c.startsWith('mpt=')) : undefined;
    try {
        if (cookie) {
            localStorage.setItem('myPlexAccessToken', decodeURIComponent(cookie.slice(4)));
            localStorage.setItem(marker, '1');
        } else if (localStorage.getItem(marker)) {
            // Only a token HomePort put there: one Plex Web stored after its own sign-in stays.
            localStorage.removeItem('myPlexAccessToken');
            localStorage.removeItem(marker);
        }
    } catch {
        // Storage is blocked (private mode, a policy): Plex Web just asks for its own sign-in.
    }

    // Right after "Link Plex account" on the account page, go on to Plex's approval page.
    const approve = document.querySelector('a[data-hp-plex-auth="open"]');
    if (approve) {
        // So the back button from Plex lands on the account page without opening Plex again.
        history.replaceState(null, '', window.location.pathname + '#plex');
        window.location.assign(approve.href);
    }
})();
