// Closes an announcement without leaving the page: sends the banner's own form (antiforgery token included) in the
// background and removes the banner once the server has noted it. Without this script the form posts and comes back.
(function () {
  'use strict';

  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-hp-dismiss')) {
      return;
    }

    event.preventDefault();
    var banner = form.closest('[data-hp-announcement]');
    var button = form.querySelector('button');
    // Read before disabling the button, which takes focus away from it.
    var hadFocus = !!banner && banner.contains(document.activeElement);
    if (button) {
      button.disabled = true;
    }

    fetch(form.action, {
      method: 'POST',
      body: new FormData(form),
      credentials: 'same-origin',
      // A redirect (to sign-in, say) isn't a closed announcement; don't follow it.
      redirect: 'manual',
      headers: { 'X-HomePort-Fetch': '1' }
    }).then(function (response) {
      // Only the endpoint's own answer for a stored dismissal counts.
      if (response.status === 204) {
        remove(banner, hadFocus);
      } else {
        restore(button, hadFocus);
      }
    }).catch(function () {
      restore(button, hadFocus);
    });
  });

  function restore(button, hadFocus) {
    if (button) {
      button.disabled = false;
      if (hadFocus) {
        button.focus();
      }
    }
  }

  // Focus moves to the next banner's close button, else the page content, so the keyboard never ends up nowhere.
  function remove(banner, hadFocus) {
    if (!banner) {
      return;
    }

    var section = banner.parentElement;
    var next = banner.nextElementSibling || banner.previousElementSibling;
    banner.remove();
    if (section && !section.querySelector('[data-hp-announcement]')) {
      section.remove();
    }

    if (hadFocus) {
      var target = (next && next.querySelector('button:not([disabled])')) || document.getElementById('hp-main');
      if (target) {
        target.focus();
      }
    }
  }
})();
