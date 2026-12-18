// Sign-in page: an address ending in #local shows the password form straight away (SSO-first and SSO-only layouts).
(function () {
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
})();
