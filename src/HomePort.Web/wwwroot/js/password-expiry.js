// The password expiry reminder (Components/Layout/PasswordExpiryBanner.razor). Closing it sets a cookie for the rest
// of this browser session, tied to this HomePort session, so the server leaves it out of later pages; a new sign-in
// shows it again. Nothing is sent to or stored on the server.
(function () {
  'use strict';

  var section = document.querySelector('[data-hp-password-notice]');
  var button = section ? section.querySelector('[data-hp-password-notice-close]') : null;
  if (!section || !button) {
    return;
  }

  button.hidden = false;
  button.addEventListener('click', function () {
    var name = section.getAttribute('data-hp-password-notice-cookie');
    var value = section.getAttribute('data-hp-password-notice');
    var secure = location.protocol === 'https:' ? '; Secure' : '';
    document.cookie = name + '=' + encodeURIComponent(value) + '; Path=/; SameSite=Lax' + secure;

    // Focus goes to the page content, so the keyboard never ends up nowhere.
    var hadFocus = section.contains(document.activeElement);
    section.remove();
    document.dispatchEvent(new CustomEvent('hp:passwordnoticeclosed'));
    var main = document.getElementById('hp-main');
    if (hadFocus && main) {
      main.focus();
    }
  });
})();
