// Plex single sign-on (docs/sso.md). Plex Web reads its token from localStorage on its own origin, so when Plex is
// served under HomePort's address this copies the mpt cookie there while someone is signed in with Plex SSO on, and
// removes the copy otherwise. The layout loads it as a blocking script before any tab iframe, so a Plex tab that
// starts loading already finds the token.
(() => {
    'use strict';

    const marker = 'homeport_plex_sso';
    // The layout sets data-plex-sso="1" on this script tag only for a signed-in person while Plex SSO is on.
    const script = document.currentScript;
    const active = script !== null && script.dataset.plexSso === '1';
    const cookie = active ? document.cookie.split('; ').find((c) => c.startsWith('mpt=')) : undefined;
    try {
        const written = localStorage.getItem(marker);
        if (cookie) {
            const token = decodeURIComponent(cookie.slice(4));
            localStorage.setItem('myPlexAccessToken', token);
            localStorage.setItem(marker, token);
        } else if (written !== null) {
            // Only the token HomePort wrote: one Plex Web stored after its own sign-in since then stays.
            if (localStorage.getItem('myPlexAccessToken') === written) {
                localStorage.removeItem('myPlexAccessToken');
            }

            localStorage.removeItem(marker);
        }
    } catch {
        // Storage is blocked (private mode, a policy): Plex Web just asks for its own sign-in.
    }

    // Right after "Link Plex account" on the account page, go on to Plex's approval page.
    const openApproval = () => {
        const approve = document.querySelector('a[data-hp-plex-auth="open"]');
        if (approve) {
            // So the back button from Plex lands on the account page without opening Plex again.
            history.replaceState(null, '', window.location.pathname + '#plex');
            window.location.assign(approve.href);
        }
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', openApproval);
    } else {
        openApproval();
    }
})();
