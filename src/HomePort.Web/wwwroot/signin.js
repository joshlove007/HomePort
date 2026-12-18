// Sign-in page: an address ending in #local shows the password form (SSO-first and SSO-only layouts), whether the
// page was opened that way or #local was added afterwards.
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

  showLocal();
  window.addEventListener('hashchange', showLocal);
})();
