// The settings Ctrl K finds: reads the admin pages' .razor files and the components they use, and writes each page's card
// headings and field labels to src/HomePort.Web/Components/Admin/admin-settings.txt.
//
//   node tests/HomePort.Tests/Settings/admin-settings.mjs           writes the list again
//   node tests/HomePort.Tests/Settings/admin-settings.mjs --check   says what differs, and fails (AdminSettingsListTests)
//
// One line each, sorted: page, card, label, "admins" when only Admins are offered it, how to get to it (`ways`) and through
// what, and other words for it (`alsoCalled`). Only for Admins is anything behind a condition this can't read: just "still
// loading" checks (x is null, x is not null) are known to hold for everybody, and a Co-Admin opens every other line in a test.
// What isn't on the page when it opens (an editor that's closed) gets the button or setting that brings it up, worked out from
// the page's own code. When that can't be told it's left out, as are words put together in code (--left lists those settings).
import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const web = join(root, 'src', 'HomePort.Web');
const listFile = join(web, 'Components', 'Admin', 'admin-settings.txt');
export const command = 'node tests/HomePort.Tests/Settings/admin-settings.mjs';

// --- Other words ------------------------------------------------------------------------------------------------------
// What people type for it, next to what it's called on the page: a page (or null for any), its name or a pattern, the words.
export const alsoCalled = [
  ['/admin/address', 'Public address', 'URL domain host name'],
  ['/admin/address', 'Sites that may show HomePort', 'iframe frame embed'],
  ['/admin/address', 'Trusted proxies', 'reverse proxy X-Forwarded-For'],
  ['/admin/backups', 'Encrypted export', 'download backup'],
  ['/admin/backups', 'Restart', 'reboot'],
  ['/admin/backups', 'Schedule and keep', 'automatic backup nightly retention'],
  ['/admin/email', 'Mail server (SMTP)', 'relay'],
  ['/admin/homepage', 'Custom certificate authority', 'root CA TLS'],
  ['/admin/oidc', 'Providers', 'SSO OIDC OpenID Connect Keycloak Entra Google Authentik Authelia'],
  ['/admin/portal', 'Icon backgrounds', 'logo'],
  ['/admin/portal', 'Installable app', 'PWA phone home screen'],
  ['/admin/portal', 'Showing apps inside HomePort', 'iframe frame embed'],
  ['/admin/profiles', 'Profile pictures', 'avatar photo'],
  ['/admin/security-alerts', 'Publish to ntfy', 'push notification'],
  ['/admin/signin', 'Background', 'picture wallpaper image'],
  ['/admin/signin', 'Lockout', 'brute force blocked'],
  ['/admin/signin', 'Remember me for', 'session timeout sign out cookie'],
  ['/admin/signin', "Confirm it's you", 'brute passkey step-up'],
  ['/admin/signin', 'LDAP / Active Directory', 'AD domain controller LDAP'],
  ['/admin/gate/https', "HomePort's own HTTPS", 'SSL TLS certificate'],
  [null, /two-factor|second step|authenticator|recovery codes|^Confirm it's you$/i, '2FA MFA two-factor authenticator TOTP'],
  [null, /\bcertificates?\b/i, 'SSL TLS'],
  [null, /single sign-on/i, 'SSO'],
  [null, /^Mail server/, 'SMTP'],
];

// Found too, though it's no admin page: the card with this id.
const elsewhere = [['Components/Portal/AccountPreferences.razor', 'prefs-theme', 'dark mode light mode appearance night']];

// --- Reading a .razor file ------------------------------------------------------------------------------------------
// Only as much of Razor as the admin pages use: tags with their attributes, @if/@foreach blocks and what's inside them,
// expressions, and markup inside @code. Anything it can't follow stops it with the file and line.
const blocks = new Set(['if', 'else', 'foreach', 'for', 'while', 'do', 'switch', 'using', 'lock', 'try', 'catch', 'finally']);
const empties = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'source', 'track', 'wbr']);

export const parse = (source, file = 'test.razor') => {
  const text = source.replace(/\r/g, '').replace(/@\*[\s\S]*?\*@/g, found => found.replace(/[^\n]/g, ' '));
  let at = 0;
  const fail = (what, where = at) => {
    throw new Error(`${file}:${text.slice(0, where).split('\n').length}: ${what}`);
  };
  const space = () => {
    while (/\s/.test(text[at] ?? '')) {
      at++;
    }
  };

  // A C# string, with the strings inside an interpolated one's braces.
  const skipString = () => {
    const start = at;
    const before = text.slice(Math.max(0, at - 2), at);
    const quotes = /^"{3,}/.exec(text.slice(at, at + 12))?.[0];
    if (quotes) {
      at = text.indexOf(quotes, at + quotes.length) + quotes.length;
      if (at < quotes.length) {
        fail('a string that never ends', start);
      }
      return;
    }
    const interpolated = before.includes('$');
    const verbatim = before.includes('@');
    at++;
    while (at < text.length) {
      const char = text[at];
      if (char === '\\' && !verbatim) {
        at += 2;
      } else if (char === '"') {
        at++;
        if (verbatim && text[at] === '"') {
          at++;
          continue;
        }
        return;
      } else if (char === '{' && interpolated) {
        if (text[at + 1] === '{') {
          at += 2;
        } else {
          skipBalanced();
        }
      } else {
        at++;
      }
    }
    fail('a string that never ends', start);
  };

  // One character, string or comment of C#.
  const skipCode = () => {
    const char = text[at];
    if (char === '"') {
      skipString();
    } else if (char === "'") {
      const literal = /^'(?:\\.[^']*|[^'\\])'/.exec(text.slice(at, at + 12));
      at += literal ? literal[0].length : 1;
    } else if (text.startsWith('//', at)) {
      const end = text.indexOf('\n', at);
      at = end < 0 ? text.length : end;
    } else if (text.startsWith('/*', at)) {
      at = text.indexOf('*/', at) + 2;
    } else {
      at++;
    }
  };

  // From an opening bracket to just after the one that closes it.
  const skipBalanced = () => {
    const start = at;
    let depth = 0;
    while (at < text.length) {
      if ('([{'.includes(text[at])) {
        depth++;
        at++;
      } else if (')]}'.includes(text[at])) {
        depth--;
        at++;
        if (depth === 0) {
          return text.slice(start, at);
        }
      } else {
        skipCode();
      }
    }
    return fail('a bracket that never closes', start);
  };

  // @name.More(arguments)[0], or @(anything).
  const expression = () => {
    const start = at;
    if (text[at] === '(') {
      return skipBalanced().slice(1, -1).trim();
    }
    at += /^(?:await\s+)?[A-Za-z_]\w*/.exec(text.slice(at))?.[0].length ?? 0;
    for (;;) {
      const more = /^(?:\?|!)?\.[A-Za-z_]\w*/.exec(text.slice(at, at + 120));
      if (more) {
        at += more[0].length;
      } else if (text[at] === '(' || text[at] === '[') {
        skipBalanced();
      } else {
        return text.slice(start, at);
      }
    }
  };

  // if (...) { ... } else if (...) { ... } else { ... }, and the other blocks the same way.
  const block = () => {
    const word = /^[a-z]+/.exec(text.slice(at))[0];
    at += word.length;
    space();
    let condition = word;
    if (word === 'else' && /^if\b/.test(text.slice(at))) {
      at += 2;
      space();
      condition = 'else if';
    }
    let test = '';
    if (text[at] === '(') {
      test = skipBalanced().slice(1, -1).trim();
      space();
    }
    if (text[at] !== '{') {
      return null;
    }
    at++;
    return { kind: 'block', word: condition, test, children: code() };
  };

  // C# with markup in it, up to the brace that closes it (or the end of @code).
  const code = () => {
    const children = [];
    let fresh = true;
    while (at < text.length) {
      const char = text[at];
      if (/\s/.test(char)) {
        at++;
      } else if (char === '}') {
        at++;
        return children;
      } else if (char === '{') {
        at++;
        children.push({ kind: 'block', word: 'code', test: '', children: code() });
        fresh = true;
      } else if (char === '<' && /^<[A-Za-z]/.test(text.slice(at, at + 2)) && (fresh || /(?:=>|=|\(|,|@|return)\s*$/.test(text.slice(Math.max(0, at - 12), at)))) {
        children.push(element());
        fresh = true;
      } else if (fresh && /^@?[a-z]+/.test(text.slice(at, at + 12)) && blocks.has(/^@?([a-z]+)\b/.exec(text.slice(at, at + 12))?.[1])) {
        at += char === '@' ? 1 : 0;
        const found = block();
        if (found) {
          children.push(found);
        }
        fresh = true;
      } else if (fresh && /^@[A-Za-z(]/.test(text.slice(at, at + 2))) {
        at++;
        children.push({ kind: 'expression', text: expression() });
      } else if (fresh && text.startsWith('@:', at)) {
        const end = text.indexOf('\n', at);
        children.push({ kind: 'text', text: text.slice(at + 2, end) });
        at = end;
      } else {
        fresh = char === ';' || char === ':';
        skipCode();
      }
    }
    return children;
  };

  const attribute = () => {
    const name = /^[^\s=/>]+/.exec(text.slice(at))?.[0] ?? fail('an attribute expected');
    at += name.length;
    space();
    if (text[at] !== '=') {
      return [name, ''];
    }
    at++;
    space();
    const quote = text[at];
    if (quote !== '"' && quote !== "'") {
      const bare = /^[^\s>]+/.exec(text.slice(at))[0];
      at += bare.length;
      return [name, bare];
    }
    at++;
    const start = at;
    while (text[at] !== quote) {
      if (at >= text.length) {
        fail('an attribute that never ends', start);
      }
      if (text[at] === '@' && /[\w(]/.test(text[at + 1]) && !/\w/.test(text[at - 1])) {
        at++;
        expression();
      } else if ((text[at] === '(' || text[at] === '{') && /^[A-Z]/.test(name) && !/^(?:Label|Title|Text|HelperText|Placeholder)$/.test(name)) {
        skipBalanced();
      } else {
        at++;
      }
    }
    return [name, text.slice(start, at++)];
  };

  const element = () => {
    const start = at;
    const name = /^<([A-Za-z][\w.-]*)/.exec(text.slice(at))[1];
    at += name.length + 1;
    const attributes = {};
    for (;;) {
      space();
      if (text.startsWith('/>', at)) {
        at += 2;
        return { kind: 'element', name, attributes, children: [] };
      }
      if (text[at] === '>') {
        at++;
        break;
      }
      const [key, value] = attribute();
      attributes[key] = value;
    }
    if (empties.has(name)) {
      return { kind: 'element', name, attributes, children: [] };
    }
    if (name === 'script' || name === 'style') {
      at = text.indexOf(`</${name}>`, at) + name.length + 3;
      return { kind: 'element', name, attributes, children: [] };
    }
    const children = markup(name, start);
    return { kind: 'element', name, attributes, children };
  };

  const markup = (closing, start) => {
    const children = [];
    let words = '';
    const flush = () => {
      if (words) {
        children.push({ kind: 'text', text: words });
        words = '';
      }
    };
    while (at < text.length) {
      const rest = text.slice(at, at + 80);
      if (rest.startsWith('</')) {
        flush();
        const name = /^<\/([\w.-]+)\s*>/.exec(rest);
        if (name?.[1] !== closing) {
          fail(`</${name?.[1]}> where </${closing}> belongs`);
        }
        at += name[0].length;
        return children;
      }
      if (rest.startsWith('<!--')) {
        at = text.indexOf('-->', at) + 3;
      } else if (/^<[A-Za-z]/.test(rest)) {
        flush();
        children.push(element());
      } else if (rest.startsWith('@@')) {
        words += '@';
        at += 2;
      } else if (rest[0] === '@' && !/\w/.test(text[at - 1] ?? ' ')) {
        flush();
        at++;
        const word = /^[a-z]+\b/.exec(rest.slice(1))?.[0];
        if (rest[1] === '{') {
          at++;
          children.push({ kind: 'block', word: 'code', test: '', children: code() });
        } else if ((word === 'code' || word === 'functions') && !closing) {
          at = text.indexOf('{', at) + 1;
          children.push({ kind: 'block', word: 'code', test: '', children: code() });
        } else if (blocks.has(word) && (word !== 'using' || /^using\s*\(/.test(rest.slice(1)))) {
          children.push(block() ?? fail('a block expected'));
          for (;;) {
            const more = /^\s*(?=(?:else|catch|finally|while)\b)/.exec(text.slice(at, at + 400));
            if (!more) {
              break;
            }
            at += more[0].length;
            const found = block();
            if (!found) {
              break;
            }
            children.push(found);
          }
        } else if (!closing && /^(?:page|using|inject|inherits|implements|attribute|layout|rendermode|namespace|typeparam|preservewhitespace)\b/.test(rest.slice(1))) {
          const end = text.indexOf('\n', at);
          children.push({ kind: 'directive', text: text.slice(at, end < 0 ? text.length : end) });
          at = end < 0 ? text.length : end;
        } else {
          children.push({ kind: 'expression', text: expression() });
        }
      } else {
        words += text[at++];
      }
    }
    flush();
    if (closing) {
      fail(`<${closing}> never closes`, start);
    }
    return children;
  };

  return markup(null, 0);
};

// --- What a page shows ----------------------------------------------------------------------------------------------
const entities = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: ' ', hellip: '\u2026', rsquo: '\u2019' };
const plain = words => words.replace(/&#(x?)([0-9a-f]+);/gi, (_, hex, number) => String.fromCodePoint(parseInt(number, hex ? 16 : 10)))
  .replace(/&(\w+);/g, (whole, name) => entities[name] ?? whole).replace(/\s+/g, ' ').trim();

// A literal attribute or text, or one that is only the component's own parameter; null when it's put together in code.
const literal = (value, given) => {
  if (value === undefined || value === null) {
    return null;
  }
  const name = /^@\(?([A-Za-z_]\w*)\)?$/.exec(value.trim())?.[1];
  if (name) {
    return given[name] ?? null;
  }
  return /(^|[^\w@])@[\w(]/.test(value) ? null : plain(value.replaceAll('@@', '@')) || null;
};

const words = (nodes, given) => {
  // A choice with an explanation under it goes by its name.
  const name = nodes.find(node => node.kind === 'element' && node.attributes.class === 'hp-choice-name');
  if (name) {
    return words(name.children, given);
  }
  let all = '';
  for (const node of nodes) {
    if (node.kind === 'text') {
      all += node.text;
    } else if (node.kind === 'element' && node.children.length > 0) {
      const inner = words(node.children, given);
      if (inner === null) {
        return null;
      }
      all += inner;
    } else if (node.kind === 'expression') {
      const value = literal(`@${node.text}`, given);
      if (value === null) {
        return null;
      }
      all += value;
    } else if (node.kind === 'block') {
      return null;
    }
  }
  return all;
};

// Still loading, or loaded: the same for everybody who may open the page.
const loading = /^_?[A-Za-z]\w*\s+is\s+(?:not\s+)?null$/;
// These look the same but are about an editor somebody opens, an app somebody chooses, or what only Admins get.
const notLoading = new Set(['_form is not null', 'App is null', '_pwa is not null', '_recoveryCodes is not null']);
// Parts of a form that several apps' pages share, and the pages that have them.
const widgets = (...names) => names.map(name => `/admin/homepage/${name}`);
export const onlyOn = new Map([
  ['_emby is not null', widgets('emby')],
  ['_form is RTorrentSettings endpoint', widgets('rtorrent')],
  ['_form is RTorrentSettings rtorrent', widgets('rtorrent')],
  ['_form is DelugeSettings deluge', widgets('deluge')],
  ['_form is TorrentClientSettings torrent', widgets('deluge', 'rtorrent', 'transmission', 'utorrent')],
  ['DownloaderAdmin.Username(_form) is not null', widgets('jdownloader', 'nzbget', 'rtorrent', 'transmission', 'utorrent')],
  ['App.EntitiesHelp is { } entitiesHelp', widgets('homeassistant')],
  ['App.HasLimit', widgets('rss')],
  ['App.HasReleaseTypes', widgets('radarr')],
]);
// What an Admin sees of these when a page opens. Anything behind a condition that's neither here nor above is found by what
// opens it, and left out when this can't tell what does (AdminSettingsTests checks it against the pages).
export const atFirst = new Map([
  ['_isAdmin', true],
  ['!ReadOnly', true],
  ['Caller.GroupId == GroupLevels.Admin', true],
  ['App is null', true],
  ['_proxy != ForwardAuthProxy.NginxProxyManager', true],
  ['_address.Length == 0', true],
  ['_savedMode != PortalMode.FrontDoor', true],
  ['_pwa is not null', true],
  ['_mailReady', true],
  ['var i = 0; i < _charts.Count; i++', true],
  ['_sites.Count > 0', true],
  ['/admin/signin _form is { } form', true],
  ['form.Ask', true],
  ['var group in ConfirmedChanges.Groups', true],
  ['_ended', false],
  ['_loading', false],
  ['!_loaded', false],
  ['Id is not null', false],
  ['_settings.Damaged', false],
  ['_form is null || _charts is null', false],
  ['s.IsIframe', false],
]);
const isLoading = test => loading.test(test) && !notLoading.has(test);
// Whether it holds for an Admin when the page opens; null when that isn't known.
const holds = (test, route) => atFirst.get(`${route} ${test}`) ?? atFirst.get(test) ?? (test.includes(' && ') && test.split(' && ').every(part => isLoading(part) || atFirst.get(part) === true) ? true : null);
// Parts that aren't a setting, though they have a label.
const notFields = new Set(['MudTd', 'MudMenu', 'MudMenuItem', 'MudIconButton', 'MudStep', 'MudChip', 'MudProgressLinear', 'MudProgressCircular']);
const boxes = new Set(['MudCard', 'MudPaper', 'MudExpansionPanel', 'section']);

/**
 * @param nodes a parsed page
 * @param component finds another component's parsed file by its name, or null
 * @param route the page's address
 * @param source the page's text, and that of its other C#: properties([name]) is what a property is worked out from
 * @returns [{ card, label, admins, tests, opener }], with what opens it when it isn't there at first
 */
export const settingsOn = (nodes, component, route = '', source = '', properties = () => []) => {
  const found = [];
  const headingOf = scope => {
    for (let place = scope; place; place = place.outer) {
      if (place.heading !== undefined) {
        return place.heading ?? '';
      }
    }
    return '';
  };

  // A switch the page sets on a component: ShowTry="false".
  const given = (test, state) => ({ true: true, false: false })[state.given[test]];

  const walk = (list, scope, state) => {
    let readable = true;
    // The else of something that's there at first isn't.
    let open = true;
    let before = [];
    for (const node of list) {
      if (node.kind === 'block') {
        const known = isLoading(node.test) || onlyOn.has(node.test);
        before = node.word === 'if' ? [node.test] : [...before, node.test];
        const there = (node.word === 'if' || (open && node.word.startsWith('else')) || !/^(?:if|else)/.test(node.word)) &&
          (node.word === 'else' || known || given(node.test, state) === true || holds(node.test, route) === true);
        open = (node.word === 'if' || open) && (known || given(node.test, state) === false || holds(node.test, route) === false);
        // An else belongs to every condition before it.
        readable = (node.word === 'if' || (readable && node.word.startsWith('else'))) &&
          (node.word === 'else' || isLoading(node.test) || onlyOn.has(node.test));
        if (onlyOn.get(node.test)?.includes(route) === false) {
          continue;
        }
        walk(node.children, { outer: scope }, {
          ...state, admins: state.admins || !readable, tests: there ? state.tests : [...state.tests, { test: node.test, word: node.word, unit: state.unit, before }],
        });
      } else if (node.kind === 'expression') {
        const content = state.content[node.text];
        if (content) {
          content.used = true;
          walk(content.nodes, scope, { ...content.state, admins: state.admins || content.state.admins, tests: [...state.tests, ...content.state.tests.filter(one => !state.tests.includes(one))] });
        }
      } else if (node.kind === 'element') {
        visit(node, scope, state);
      }
    }
  };

  const add = (scope, label, state) => found.push({ card: headingOf(scope), label, admins: state.admins, tests: state.tests });

  // What folds away until a switch is on, or until somebody unfolds it: a panel, by its name or how that starts ("Chart 1: ...").
  const foldedIn = (name, { Expanded: test = '', Text: text = '' }, state) => {
    if (name === 'MudCollapse') {
      return { test, word: 'unfolds with', unit: state.unit, before: [] };
    }
    const panel = literal(text, state.given) ?? /^@\(\$"([^"{]*\w)/.exec(text)?.[1];
    return name === 'MudExpansionPanel' && test !== 'true' ? { test: '', word: 'panel', panel, unit: state.unit, before: [] } : null;
  };

  const visit = (node, scope, state) => {
    const { name, attributes, children } = node;
    if (name === 'dialog') {
      return;
    }
    const action = attributes.OnClick ?? attributes['@onclick'];
    const bound = /^@?\(?(_?[\w.]+)\)?$/.exec(attributes['@bind-Value'] ?? attributes['@bind'] ?? attributes.Value ?? '')?.[1];
    if (action || bound) {
      const own = attributes['aria-label'] === undefined ? null : literal(attributes['aria-label'], state.given);
      state.unit.openers.push({
        action, bound, tests: state.tests, main: attributes.Variant === 'Variant.Filled',
        edits: /^@\(\$"Edit /.test(attributes['aria-label'] ?? ''),
        label: action ? (/^(?:MudButton|button)$/.test(name) ? plain(words(children, state.given) ?? '') : own)
          : literal(attributes.Label, state.given) ?? own ?? (/^Mud(?:Switch|CheckBox)$/.test(name) ? plain(words(children, state.given) ?? '') : null),
        how: action ? 'press' : /^Mud(?:Switch|CheckBox)$/.test(name) ? 'turn on' : 'choose',
      });
    }
    if (name === 'h2' || attributes.HtmlTag === 'h2') {
      const heading = words(children, state.given);
      scope.heading = heading === null ? null : plain(heading);
      if (scope.heading) {
        add(scope, '', state);
      }
      return;
    }
    if (name === 'label' || name === 'legend') {
      const text = /hp-visually-hidden/.test(attributes.class ?? '') ? null : words(children, state.given);
      if (text && plain(text)) {
        add(scope, plain(text), state);
      } else {
        walk(children, scope, state);
      }
      return;
    }
    if (/^Mud/.test(name)) {
      // The second half of a duration goes by its first half's name.
      const label = notFields.has(name) || /: unit"\)$/.test(attributes['aria-label'] ?? '') ? null
        : literal(attributes.Label, state.given) ?? (/^Mud(?:Switch|CheckBox)$/.test(name) && attributes.Label === undefined ? plain(words(children, state.given) ?? '') : null);
      if (label) {
        add(scope, label, state);
      }
    }
    // The page's shell only puts its parts in place; what it adds itself is the same on every page.
    const template = name === 'AdminPageShell' || state.inside.includes(name) ? null : component(name);
    if (!template) {
      const folded = foldedIn(name, attributes, state);
      if (folded) {
        state = { ...state, tests: [...state.tests, folded] };
      }
      walk(children, boxes.has(name) ? { outer: scope } : scope, state);
      return;
    }
    const given = { ...template.defaults };
    for (const [key, value] of Object.entries(attributes)) {
      given[key] = literal(value, state.given);
    }
    const content = { ChildContent: { nodes: children, state } };
    for (const child of children.filter(part => part.kind === 'element')) {
      content[child.name] = { nodes: child.children, state };
    }
    walk(template.nodes, scope, { given, content, admins: state.admins, tests: state.tests, unit: { source: template.source ?? '', openers: [] }, inside: [...state.inside, name] });
  };

  walk(nodes, {}, { given: {}, content: {}, admins: false, tests: [], unit: { source, openers: [] }, inside: [] });
  return found.map(one => ({ ...one, opener: one.tests.length > 0 ? openerOf(one.tests, properties) : null }));
};

// --- What opens a part that isn't there at first ------------------------------------------------------------------------
// From `{` or `(` to the one that closes it; near enough for a method.
const balanced = (text, from) => {
  let depth = 0;
  for (let at = from; at < text.length; at++) {
    depth += '({['.includes(text[at]) ? 1 : ')}]'.includes(text[at]) ? -1 : 0;
    if (depth === 0) {
      return at + 1;
    }
  }
  return text.length;
};

// What a click does: its own code, and the page's methods it names.
const does = (action, code, depth = 2) => {
  const source = code.replace(/!(?=\.)/g, '');
  let all = action.replace(/!(?=\.)/g, '');
  for (const name of depth > 0 ? new Set(action.match(/[A-Za-z_]\w*/g)) : []) {
    for (const method of source.matchAll(new RegExp(`\\b(?:void|Task(?:<[^;{]*?>)?)\\s+${name}\\(`, 'g'))) {
      const parameters = balanced(source, method.index + method[0].length - 1);
      const body = /^\s*(=>|\{)/.exec(source.slice(parameters));
      if (body) {
        const start = parameters + body[0].length;
        all += ` ${does(source.slice(start, body[1] === '{' ? balanced(source, start - 1) - 1 : source.indexOf(';', start) + 1), source, depth - 1)}`;
      }
    }
  }
  return all;
};

const escaped = text => text.replaceAll('.', '\\.');
// A list that's only read again gets nothing new, so for one that has to have something in it only adding counts.
const sets = (name, code, filled) => new RegExp(`(?<![\\w.])${escaped(name)}\\.(?:Add|Insert)\\(`).test(code) || !filled && (
  new RegExp(`(?<![\\w.])${escaped(name)}\\s*=(?![=>])\\s*(?!null\\b|false\\b|default\\b)`).test(code) ||
  // (_form, _error) = (new(), null)
  [...code.matchAll(/(?<![\w)])\(([^()]*)\)\s*=(?![=>])/g)].some(([, names]) => names.split(',').some(one => one.trim() === name)));
const namesIn = code => [...new Set(code.replace(/"[^"]*"/g, '').match(/(?<![\w.])[A-Za-z_]\w*(?:\??\.[A-Za-z_]\w*)*/g) ?? [])].map(name => name.replaceAll('?', ''));

// Does something by itself, where others only open a part of the page or add an empty row to it (and say so to the page).
const runs = code => /\bawait\b|Async\(|\bNavigat|\bJS\b/.test(code.replace(/\w+Changed\.InvokeAsync\(/g, ''));

const openerOf = ([first, ...deeper], properties) => {
  const { unit } = first;
  if (first.word === 'panel') {
    return first.panel ? { label: first.panel, how: 'unfold' } : null;
  }
  // What decides whether it's there, also through a property: `Listed => _form.Items.Where(...)`.
  const asked = namesIn(first.test.replace(/^[\s\S]*\bin\b/, '')).flatMap(name => [name, name.replace(/\.Count$/, '')]);
  for (const name of [...asked]) {
    const [owner, last] = [name.slice(0, name.lastIndexOf('.') + 1), name.slice(name.lastIndexOf('.') + 1)];
    const own = owner || !last ? [] : [...unit.source.matchAll(new RegExp(`\\b${last}\\s*=>([^;]*);`, 'g'))].map(([, code]) => code);
    asked.push(...[...own, ...(owner ? properties(last) : [])].flatMap(namesIn).map(one => (owner ? owner + one : one)));
  }

  const filled = /^(?:foreach|for)$/.test(first.word) || /\bCount\b/.test(first.test);
  const same = deeper.filter(one => one.unit === unit && one.test);
  const ways = unit.openers.filter(one => (one.edits ? !one.tests.includes(first) : one.tests.length === 0 && one.label))
    .map(one => ({ ...one, code: one.action ? does(one.action, unit.source) : '' }))
    // All of what it asks for, not one half of it: a filter that's cleared doesn't bring somebody to list.
    .filter(() => first.test.split(' && ').filter(part => atFirst.get(part) !== true && !isLoading(part)).length <= 1)
    .filter(one => (one.action ? asked.some(name => sets(name, one.code, filled)) : asked.includes(one.bound)))
    // One of several editors in the same place: only what opens this one.
    .filter(one => same.every(({ test }) => {
      const kinds = asked.flatMap(name => [...test.matchAll(new RegExp(`(?<![\\w.])${escaped(name)} == (\\w+\\.\\w+)`, 'g'))].map(([, kind]) => kind));
      return kinds.length === 0 || kinds.some(kind => one.code.includes(kind));
    }));
  const fit = one => same.reduce((sum, { test }) => {
    const [, not, name] = /^(!?)(_\w+)$/.exec(test) ?? [];
    return name && new RegExp(`\\b${name}\\s*=\\s*true\\b`).test(one.code) ? sum + (not ? -2 : 2) : sum;
  }, 0) + (one.main ? 1 : 0);
  const best = ways.filter(one => one.label).sort((a, b) => fit(b) - fit(a))[0];
  return best ? { label: best.label, how: best.how !== 'press' ? best.how : runs(best.code) ? 'use' : ways.some(one => one.edits) ? 'press or edit' : 'press' } : null;
};

// --- The list -------------------------------------------------------------------------------------------------------
const razorFiles = folder => readdirSync(folder, { withFileTypes: true }).flatMap(entry => {
  const path = join(folder, entry.name);
  if (entry.isDirectory()) {
    return entry.name === 'obj' || entry.name === 'bin' || entry.name === 'node_modules' ? [] : razorFiles(path);
  }
  return entry.name.endsWith('.razor') ? [path] : [];
});

export const linesOf = (files, properties, left = []) => {
  const components = new Map();
  for (const [path, source] of files) {
    const name = path.split(/[\\/]/).at(-1).slice(0, -'.razor'.length);
    components.set(name, [...(components.get(name) ?? []), { path, source }]);
  }
  const read = new Map();
  const component = name => {
    const sources = components.get(name);
    // Two with one name are pages, which aren't used inside another.
    if (sources?.length !== 1) {
      return null;
    }
    if (!read.has(name)) {
      const [{ path, source }] = sources;
      const defaults = Object.fromEntries([...source.matchAll(/public string\??\s+(\w+)\s*\{\s*get;\s*(?:set|init);\s*\}\s*=\s*"([^"\\]*)";/g)].map(([, key, value]) => [key, value]).concat(
        [...source.matchAll(/public bool\s+(\w+)\s*\{\s*get;\s*(?:set|init);\s*\}(?:\s*=\s*(true|false))?/g)].map(([, key, value]) => [key, value ?? 'false'])));
      read.set(name, { nodes: parse(source, path), defaults, source });
    }
    return read.get(name);
  };

  const lines = new Map();
  for (const [path, source] of files) {
    const route = [...source.matchAll(/^@page "(\/admin[^"{]*)"/gm)][0]?.[1];
    // Without a place in the menu there's no page to open.
    if (!route || !/^@attribute \[AdminNav\(/m.test(source)) {
      continue;
    }
    for (const { card, label, admins, tests, opener } of settingsOn(parse(source, path), component, route, source, properties)) {
      const key = `${route}\t${card}\t${label}`;
      if (tests.length > 0 && !opener) {
        left.push({ key, tests: tests.map(({ word, test, before }) => (word === 'else' ? `else of ${before.filter(Boolean).join(' | ')}` : `${word} ${test}`)) });
        continue;
      }
      const before = lines.get(key);
      lines.set(key, { admins: admins && before?.admins !== false, opener: before && !before.opener ? null : opener });
    }
  }
  const words = key => {
    const [route, card, label] = key.split('\t');
    return alsoCalled.filter(([page, name]) => (!page || page === route) && (name instanceof RegExp ? name.test(label || card) : name === (label || card)))
      .map(([, , also]) => also).join(' ');
  };
  return [...lines].map(([key, { admins, opener }]) => [key, admins ? 'admins' : '', opener?.how ?? '', opener?.label ?? '', words(key)].join('\t').replace(/\t+$/, tabs => (key.endsWith('\t') && !admins && !opener && !words(key) ? '\t' : '')))
    .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
};

const sourceFiles = (folder, ending) => readdirSync(folder, { withFileTypes: true }).flatMap(entry =>
  entry.isDirectory() ? (['obj', 'bin', 'node_modules', 'wwwroot'].includes(entry.name) ? [] : sourceFiles(join(folder, entry.name), ending))
    : entry.name.endsWith(ending) ? [join(folder, entry.name)] : []);

const main = () => {
  const unknown = [...onlyOn.keys(), ...notLoading, ...[...atFirst.keys()].map(test => test.replace(/^\/\S+ /, ''))]
    .filter(test => !razorFiles(web).some(path => new RegExp(`(?:if|for|foreach) \\((?:[^\\n]* && )?${test.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?: && [^\\n]*)?\\)`).test(readFileSync(path, 'utf8'))));
  if (unknown.length > 0) {
    throw new Error(`No page has these conditions any more, so look at them in ${relative(root, fileURLToPath(import.meta.url))}: ${unknown.join(', ')}`);
  }
  const code = sourceFiles(join(root, 'src'), '.cs').map(path => readFileSync(path, 'utf8')).join('\n');
  const properties = name => [...code.matchAll(new RegExp(`public \\w+\\?? ${name} =>([^;]*);`, 'g'))].map(([, body]) => body);
  const left = [];
  const lines = linesOf(razorFiles(web).sort().map(path => [relative(root, path).replaceAll('\\', '/'), readFileSync(path, 'utf8')]), properties, left);
  for (const [page, name] of alsoCalled) {
    if (!lines.some(line => { const [route, card, label] = line.split('\t'); return (!page || page === route) && (name instanceof RegExp ? name.test(label || card) : name === (label || card)); })) {
      throw new Error(`${page ?? 'No page'} has nothing called ${name} any more (alsoCalled).`);
    }
  }
  for (const [file, id, also] of elsewhere) {
    const source = readFileSync(join(web, file), 'utf8');
    const heading = new RegExp(`<h2 id="${id}">([^<@]+)</h2>`).exec(source)?.[1] ?? (() => { throw new Error(`${file} has no card "${id}" any more (elsewhere).`); })();
    lines.unshift([/^@page "([^"]+)"/.exec(source)[1], heading, '', '', 'at', id, also].join('\t'));
  }
  if (process.argv.includes('--left')) {
    const have = new Set(lines.map(line => line.split('\t').slice(0, 3).join('\t')));
    left.filter(({ key }) => !have.has(key)).forEach(({ key, tests }) => console.log(`${key.split('\t').map(part => part || '-').join(' | ')}: ${tests.join(', ').replace(/\s+/g, ' ')}`));
    return;
  }
  if (!process.argv.includes('--check')) {
    writeFileSync(listFile, lines.join('\n') + '\n');
    console.log(`${lines.length} settings in ${relative(root, listFile)}`);
    return;
  }
  let stored = [];
  try {
    stored = readFileSync(listFile, 'utf8').replace(/\r/g, '').split('\n').slice(0, -1);
  } catch {
    // No list yet: everything is new.
  }
  const show = line => line.split('\t').map(part => part || '-').join(' | ');
  const missing = lines.filter(line => !stored.includes(line)).map(line => `  not in the list yet: ${show(line)}`);
  const gone = stored.filter(line => !lines.includes(line)).map(line => `  not on the page any more: ${show(line)}`);
  if (lines.join('\n') !== stored.join('\n')) {
    const changed = [...missing, ...gone];
    console.error(`The settings Ctrl K finds have changed:\n${(changed.length > 0 ? changed : ['  only their order, or a line is there twice']).join('\n')}\nRenew the list with: ${command}`);
    process.exitCode = 1;
  }
};

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  main();
}
