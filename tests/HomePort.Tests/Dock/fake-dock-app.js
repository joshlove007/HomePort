// The fake Dock app's side of the protocol (tests/HomePort.Tests/Dock/FakeDockApp.cs), for trying HomePort's host in a
// browser: it says hello to the hosts it's paired with (data-hosts), follows the theme and navigation, sends its page,
// sections and a badge, answers searches from a fixed list and forwards Ctrl+K. Deliberately small, not dock.js.
(() => {
  'use strict';

  const script = document.currentScript;
  const hosts = (script?.dataset.hosts || '').split(' ').filter(Boolean);
  if (window.top === window.self || hosts.length === 0) {
    return;
  }

  const pages = { '/': 'Home', '/me': 'My profile', '/people': 'People', '/admin': 'Admin' };
  // Under /dock/surface/ the page is a surface (protocol §8.3): a small card that sizes itself and links to the tab.
  const surface = window.location.pathname.startsWith('/dock/surface/');
  const people = ['Ann Lee', 'Bob Stone', 'Carla Diaz', 'Dan Wu'];
  let host = null;
  let granted = [];

  const send = message => window.parent.postMessage({ dock: 1, ...message }, host);
  const location = () => send({ type: 'dock:location', path: window.location.pathname + window.location.search, title: pages[window.location.pathname] || 'Page' });
  const sections = () => send({
    type: 'dock:sections',
    items: Object.entries(pages).map(([path, label]) => ({ id: label.toLowerCase().replace(/\s+/g, '-'), label, path })),
    current: (pages[window.location.pathname] || '').toLowerCase().replace(/\s+/g, '-') || null,
  });

  const hello = () => hosts.forEach(origin => window.parent.postMessage({
    dock: 1,
    type: 'dock:hello',
    supportedVersions: [1],
    app: { id: 'test.fake.ship', name: 'Fake SHIP', version: '1.0.0' },
    capabilities: surface ? ['theme', 'surfaces'] : ['theme', 'navigate', 'sections', 'badge', 'search', 'shortcuts'],
  }, origin));

  // A surface's card, drawn with textContent only: what it would show for the context it was given.
  const drawSurface = context => {
    const card = document.createElement('div');
    const line = (text, tag = 'p') => {
      const element = document.createElement(tag);
      element.textContent = text;
      card.append(element);
    };
    if (context.surface === 'account.security') {
      line('Your password expires in 12 days. Recovery email: set. Authenticator: on.');
    } else if (context.surface === 'account.profile') {
      line('Office: Building 2. Phone: 555 0100. Manager: Ann Lee.');
    } else {
      line(context.subject ? `Account ${context.subject.id}: active, not locked, password expires in 40 days.` : 'Not available here.');
    }
    const open = document.createElement('a');
    open.href = '/me';
    open.textContent = 'All settings in Fake SHIP';
    open.addEventListener('click', event => {
      event.preventDefault();
      send({ type: 'dock:open', path: '/me' });
    });
    card.append(open);
    document.body.replaceChildren(card);
    send({ type: 'dock:resize', height: Math.ceil(document.documentElement.scrollHeight) });
  };
  [0, 500, 1000].forEach(delay => setTimeout(() => {
    if (!host) {
      hello();
    }
  }, delay));

  const go = path => {
    if (path !== window.location.pathname + window.location.search) {
      window.location.assign(path);
    }
  };

  window.addEventListener('message', event => {
    const data = event.data;
    if (event.source !== window.parent || !hosts.includes(event.origin) || !data || data.dock !== 1) {
      return;
    }
    if (data.type === 'dock:welcome') {
      host = event.origin;
      granted = data.granted || [];
      if (data.theme) {
        document.documentElement.dataset.theme = data.theme.mode;
      }
      if (surface) {
        return;
      }
      if (granted.includes('navigate')) {
        location();
      }
      if (granted.includes('sections')) {
        sections();
      }
      if (granted.includes('badge')) {
        send({ type: 'dock:badge', badge: { count: 2, tone: 'warning', label: 'Recovery not set up', reason: 'recovery-missing' } });
      }
      return;
    }
    if (event.origin !== host) {
      return;
    }
    if (data.type === 'dock:theme') {
      document.documentElement.dataset.theme = data.mode;
    } else if (data.type === 'dock:context' && surface) {
      drawSurface(data);
    } else if (data.type === 'dock:navigate' && typeof data.path === 'string') {
      go(data.path);
    } else if (data.type === 'dock:search') {
      const query = String(data.query).toLowerCase();
      send({
        type: 'dock:results',
        requestId: data.requestId,
        items: [
          ...Object.entries(pages).filter(([, label]) => label.toLowerCase().includes(query)).map(([path, label]) => ({ kind: 'page', label, path })),
          ...people.filter(name => name.toLowerCase().includes(query)).map(name => ({ kind: 'person', label: name, detail: 'Staff', path: '/people?q=' + encodeURIComponent(name) })),
        ],
      });
    }
  });

  document.addEventListener('keydown', event => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k' && host && granted.includes('shortcuts')) {
      event.preventDefault();
      send({ type: 'dock:shortcut', name: 'search' });
    }
  });
})();
