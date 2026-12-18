// Sign-in page: an address ending in #local shows the password form (SSO-first and SSO-only layouts), whether the
// page was opened that way or #local was added afterwards. With auto-redirect on, the page goes straight on to the
// single sign-on provider unless the address has #local or #noredirect (docs/spec/auth-and-sso.md §6.3).
(function () {
  function showLocal() {
    if (window.location.hash !== '#local') {
      return;
    }

    var local = document.getElementById('local');
    if (!local) {
      return;
    }

    local.hidden = false;
    if (local.tagName === 'DETAILS') {
      local.open = true;
    }
  }

  function autoRedirect() {
    var page = document.querySelector('[data-auto-redirect]');
    var target = page && page.getAttribute('data-auto-redirect');
    var hash = window.location.hash.toLowerCase();
    // Only a path on this site: the server builds it, this just refuses to follow anything else.
    if (!target || target.charAt(0) !== '/' || target.charAt(1) === '/' || target.charAt(1) === '\\' ||
        hash.indexOf('noredirect') !== -1 || hash.indexOf('local') !== -1) {
      return;
    }

    window.location.replace(target);
  }

  showLocal();
  autoRedirect();
  window.addEventListener('hashchange', showLocal);
})();