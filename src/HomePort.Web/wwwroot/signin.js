// Sign-in pages (Components/Layout/SignInLayout.razor): the System / Light / Dark row, a busy state for submitted
// forms, copy buttons, and on the sign-in page itself the password field's helpers, #local and auto-redirect.
// An address ending in #local shows the password form (SSO-first and SSO-only layouts), whether the page was opened
// that way or #local was added afterwards. With auto-redirect on, the page goes straight on to the single sign-on
// provider unless the address has #local or #noredirect (docs/spec/auth-and-sso.md §6.3).
(function () {
  var page = document.querySelector('.hp-signin-page');

  // System / Light / Dark, in the same homeport_theme cookie the portal reads; System deletes it. The browser's
  // <meta name="theme-color"> follows, as js/header.js does it: one tag for a choice, a light and a dark one for System.
  function setThemeColor(choice) {
    var colors = { light: '#ffffff', dark: '#0b1220' };
    document.querySelectorAll('meta[name="theme-color"]').forEach(function (meta) {
      meta.parentNode.removeChild(meta);
    });
    function add(content, media) {
      var meta = document.createElement('meta');
      meta.name = 'theme-color';
      meta.content = content;
      if (media) {
        meta.media = media;
      }
      document.head.appendChild(meta);
    }
    if (choice === 'light' || choice === 'dark') {
      add(colors[choice]);
    } else {
      add(colors.light, '(prefers-color-scheme: light)');
      add(colors.dark, '(prefers-color-scheme: dark)');
    }
  }

  function setUpThemeSwitch() {
    if (!page) {
      return;
    }

    var buttons = document.querySelectorAll('[data-hp-theme]');
    buttons.forEach(function (button) {
      button.addEventListener('click', function () {
        var choice = button.getAttribute('data-hp-theme');
        var secure = window.location.protocol === 'https:' ? '; secure' : '';
        if (choice === 'light' || choice === 'dark') {
          page.setAttribute('data-theme', choice);
          document.cookie = 'homeport_theme=' + choice + '; path=/; max-age=31536000; samesite=lax' + secure;
        } else {
          page.removeAttribute('data-theme');
          document.cookie = 'homeport_theme=; path=/; max-age=0; samesite=lax' + secure;
        }
        setThemeColor(choice);

        buttons.forEach(function (other) {
          other.setAttribute('aria-pressed', other === button ? 'true' : 'false');
        });
      });
    });
  }

  // Show or hide the password, and say when Caps Lock is on while typing it.
  function setUpPasswordField() {
    document.querySelectorAll('[data-hp-reveal]').forEach(function (button) {
      var input = document.getElementById(button.getAttribute('data-hp-reveal'));
      if (!input) {
        return;
      }

      button.hidden = false;
      button.addEventListener('click', function () {
        var show = input.type === 'password';
        input.type = show ? 'text' : 'password';
        button.setAttribute('aria-pressed', show ? 'true' : 'false');
        button.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
        input.focus();
      });
      // A password field again before sending, so the browser doesn't keep it in its form history.
      if (input.form) {
        input.form.addEventListener('submit', function () {
          input.type = 'password';
        });
      }
    });

    var caps = document.getElementById('signin-caps');
    var password = document.getElementById('signin-password');
    if (caps && password) {
      var update = function (event) {
        var on = event.getModifierState && event.getModifierState('CapsLock');
        var text = on ? 'Caps Lock is on.' : '';
        if (caps.textContent !== text) {
          caps.textContent = text;
        }
      };
      password.addEventListener('keydown', update);
      password.addEventListener('keyup', update);
      password.addEventListener('blur', function () {
        caps.textContent = '';
      });
    }
  }

  // Opening the password form (the disclosure or #local) puts the cursor in it.
  function focusUsername() {
    var username = document.getElementById('signin-username');
    // Not when the page already put the cursor in the form (the password, after a failed attempt).
    if (username && !(document.activeElement && document.activeElement.form === username.form)) {
      username.focus();
    }
  }

  // A submitted form's button shows it's working and can't send the form twice.
  function setUpBusyButtons() {
    if (!page) {
      return;
    }

    page.addEventListener('submit', function (event) {
      var button = event.target.querySelector('button[type="submit"]');
      if (button) {
        // After this event, so the submission itself isn't affected.
        window.setTimeout(function () {
          button.disabled = true;
          button.setAttribute('aria-busy', 'true');
        }, 0);
      }
    });

    // Coming back with the back button restores the page as it was left.
    window.addEventListener('pageshow', function (event) {
      if (event.persisted) {
        page.querySelectorAll('button[aria-busy="true"]').forEach(function (button) {
          button.disabled = false;
          button.removeAttribute('aria-busy');
        });
      }
    });
  }

  function showLocal() {
    if (window.location.hash !== '#local') {
      return;
    }

    var local = document.getElementById('local');
    if (!local) {
      return;
    }

    var wasShown = !local.hidden && (local.tagName !== 'DETAILS' || local.open);
    local.hidden = false;
    if (local.tagName === 'DETAILS') {
      local.open = true;
    }

    if (!wasShown) {
      focusUsername();
    }
  }

  function autoRedirect() {
    var signIn = document.querySelector('[data-auto-redirect]');
    var target = signIn && signIn.getAttribute('data-auto-redirect');
    var hash = window.location.hash.toLowerCase();
    // Only a path on this site: the server builds it, this just refuses to follow anything else.
    if (!target || target.charAt(0) !== '/' || target.charAt(1) === '/' || target.charAt(1) === '\\' ||
        hash.indexOf('noredirect') !== -1 || hash.indexOf('local') !== -1) {
      return;
    }

    window.location.replace(target);
  }

  // Copy buttons next to commands (the first-run card). A fresh install is often opened over plain http on a LAN
  // address, where the clipboard API isn't offered, so the older copy command stands in; failing both, the command is
  // left selected for Ctrl+C.
  function copyText(source) {
    if (navigator.clipboard && window.isSecureContext) {
      // The browser may still refuse (a permission prompt said no): then the older way, as over http.
      return navigator.clipboard.writeText(source.textContent).catch(function () {
        return copyBySelection(source);
      });
    }

    return copyBySelection(source);
  }

  function copyBySelection(source) {
    var range = document.createRange();
    range.selectNodeContents(source);
    var selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
    var copied = false;
    try {
      copied = document.execCommand('copy');
    } catch (e) {
      copied = false;
    }

    if (copied) {
      selection.removeAllRanges();
      return Promise.resolve();
    }

    return Promise.reject(new Error('copy'));
  }

  function setUpCopyButtons() {
    document.querySelectorAll('[data-hp-copy]').forEach(function (button) {
      var source = document.getElementById(button.getAttribute('data-hp-copy'));
      if (!source) {
        return;
      }

      button.hidden = false;
      button.addEventListener('click', function () {
        copyText(source).then(function () {
          button.textContent = 'Copied';
        }, function () {
          button.textContent = 'Press Ctrl+C';
        }).then(function () {
          window.setTimeout(function () {
            button.textContent = 'Copy';
          }, 2000);
        });
      });
    });
  }

  setUpThemeSwitch();
  setUpBusyButtons();
  setUpPasswordField();
  setUpCopyButtons();
  // Only when someone opens it: a disclosure the server sent open already has its focus.
  var summary = document.querySelector('details#local > summary');
  if (summary) {
    summary.addEventListener('click', function () {
      if (!summary.parentElement.open) {
        window.setTimeout(focusUsername, 0);
      }
    });
  }
  showLocal();
  autoRedirect();
  window.addEventListener('hashchange', showLocal);
})();
