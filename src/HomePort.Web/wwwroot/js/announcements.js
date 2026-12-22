// The portal's announcement bar (Components/Layout/AnnouncementBanner.razor, css/announcements.css).
// 1. One line until opened: the first (most severe, then newest) announcement, and a chip, "2 more", that opens the
//    whole stack in place. On a phone the line is the title only; tapping it opens the stack too.
// 2. Closing one without leaving the page: sends the banner's own form (antiforgery token included) in the background
//    and removes the banner once the server has noted it. Without this script the form posts and comes back, and every
//    announcement shows in full.
(function () {
  'use strict';

  var section = document.querySelector('[data-hp-announcements="bar"]');
  var phone = window.matchMedia('(max-width: 600px)');

  function banners() {
    return section ? section.querySelectorAll('[data-hp-announcement]') : [];
  }

  function toggle() {
    return section ? section.querySelector('[data-hp-announcements-toggle]') : null;
  }

  function expanded() {
    return !!section && section.hasAttribute('data-expanded');
  }

  function cut(element) {
    return !!element && (element.scrollWidth > element.clientWidth + 1 || element.scrollHeight > element.clientHeight + 1);
  }

  // The open stack scrolls once it's taller than its cap: only then is the bar a stop for the keyboard, to scroll it.
  function reachable() {
    if (section.scrollHeight > section.clientHeight + 1) {
      section.tabIndex = 0;
    } else {
      section.removeAttribute('tabindex');
    }
  }

  // Whether the one-line view hides anything: other announcements, or part of this one.
  function hidesSomething(list) {
    if (list.length > 1) {
      return true;
    }

    var first = list[0];
    var snippet = first.querySelector('.hp-announcement-snippet');
    if (!snippet) {
      return cut(first.querySelector('.hp-announcement-title'));
    }

    // On a phone the line is the title alone, so any text is hidden; elsewhere only text with formatting or cut short.
    return phone.matches || !snippet.hasAttribute('data-plain') ||
      cut(first.querySelector('.hp-announcement-title')) || cut(snippet);
  }

  // The chip's words follow how many are left and whether the stack is open (as AnnouncementBanner first renders them).
  function refresh() {
    reachable();
    var button = toggle();
    var list = banners();
    if (!button || list.length === 0) {
      return;
    }

    var open = expanded();
    var more = list.length - 1;
    var text = button.querySelector('[data-hp-announcements-toggle-text]');
    if (text) {
      text.textContent = open ? 'Show less' : more > 0 ? more + ' more' : 'More';
    }

    button.setAttribute('aria-label', open ? 'Show less' : more > 0
      ? more + ' more announcement' + (more === 1 ? '' : 's')
      : 'More: show the whole announcement');
    button.setAttribute('aria-expanded', open ? 'true' : 'false');
    // Measured on the one-line view; once open, the chip stays to close it again.
    button.hidden = !open && !hidesSomething(list);
    section.toggleAttribute('data-can-expand', !button.hidden && !open);
  }

  function setOpen(open) {
    section.toggleAttribute('data-expanded', open);
    refresh();
  }

  if (section) {
    refresh();
    window.addEventListener('resize', refresh);
    // The column also narrows without the window changing (the sidebar opening or closing), so watch the bar itself.
    if ('ResizeObserver' in window) {
      new ResizeObserver(refresh).observe(section);
    }
    if (phone.addEventListener) {
      phone.addEventListener('change', refresh);
    }

    section.addEventListener('click', function (event) {
      var button = toggle();
      if (!button) {
        return;
      }

      if (button.contains(event.target)) {
        setOpen(!expanded());
        return;
      }

      // Tapping the one-line announcement itself opens it (the chip is the keyboard's way).
      if (!expanded() && !button.hidden && event.target.closest('.hp-announcement-body')) {
        setOpen(true);
      }
    });
  }

  // The password reminder, one of the bar's banners: closing it sets a cookie for the rest of this browser session, tied
  // to this HomePort session, so the server leaves it out of later pages; a new sign-in shows it again. Nothing is sent
  // to or stored on the server.
  var reminder = document.querySelector('[data-hp-password-notice]');
  var reminderClose = reminder ? reminder.querySelector('[data-hp-password-notice-close]') : null;
  if (reminderClose) {
    reminderClose.hidden = false;
    reminderClose.addEventListener('click', function () {
      var name = reminder.getAttribute('data-hp-password-notice-cookie');
      var value = reminder.getAttribute('data-hp-password-notice');
      var secure = location.protocol === 'https:' ? '; Secure' : '';
      document.cookie = name + '=' + encodeURIComponent(value) + '; Path=/; SameSite=Lax' + secure;
      remove(reminder, reminder.contains(document.activeElement));
      document.dispatchEvent(new CustomEvent('hp:passwordnoticeclosed'));
    });
  }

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

    var parent = banner.parentElement;
    var next = banner.nextElementSibling || banner.previousElementSibling;
    // The chip lives in the first banner; it moves on to the one that comes first next.
    var chip = banner.querySelector('[data-hp-announcements-toggle]');
    if (chip && next) {
      var nextClose = next.querySelector('.hp-announcement-dismiss, .hp-announcement-close');
      next.insertBefore(chip, nextClose);
    }

    banner.remove();
    if (parent && !parent.querySelector('[data-hp-announcement]')) {
      parent.remove();
    } else if (parent === section) {
      refresh();
    }

    if (hadFocus) {
      var target = (next && next.querySelector('.hp-announcement-close:not([disabled])')) || document.getElementById('hp-main');
      if (target) {
        target.focus();
      }
    }
  }
})();
