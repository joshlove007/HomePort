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
            try {
                localStorage.setItem('myPlexAccessToken', token);
                localStorage.setItem(marker, token);
            } catch (error) {
                // A failed replacement (storage full) leaves neither the new token nor one HomePort wrote earlier,
                // which may be another person's.
                const current = localStorage.getItem('myPlexAccessToken');
                if (current === token || (written !== null && current === written)) {
                    localStorage.removeItem('myPlexAccessToken');
                }

                localStorage.removeItem(marker);
                throw error;
            }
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

    // Right after "Link Plex account" on the account page, go on to Plex's approval page; after a sign-in that passed
    // through /sso/plex/continue, go on to where it was headed (the token is in place by now).
    const goOn = () => {
        const onward = document.querySelector('a[data-hp-plex-continue]');
        if (onward) {
            window.location.replace(onward.href);
            return;
        }

        const approve = document.querySelector('a[data-hp-plex-auth="open"]');
        if (approve) {
            // So the back button from Plex lands on the account page without opening Plex again.
            history.replaceState(null, '', window.location.pathname + '#plex');
            window.location.assign(approve.href);
        }
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', goOn);
    } else {
        goOn();
    }
})();
