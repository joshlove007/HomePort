# Docking an app

Some apps can **dock** into HomePort: they open in a tab like any other app, but feel like part of HomePort. SHIP is the
first. The app's pages show up in HomePort's top bar, HomePort's light or dark mode applies inside it, the address bar
follows the page you're on, the app can flag its tab ("Recovery not set up"), and Ctrl+K searches the app too.

Docking uses the open [Dock protocol](https://github.com/joshlove007/OwnWaters-Dock/blob/main/protocol.md), which lives in [OwnWaters-Dock](https://github.com/joshlove007/OwnWaters-Dock). HomePort speaks wire version 1 and implements document revision 1.2.1. From 1.3.0 it does the required host rules: it tells an app which tab it's in, marks links that open the app outside its tab (`dock_standalone=1`), and keeps the frame clear once the app has connected. It also shows the icons an app gives its sections. From 1.4.0 it shows an app's group card and links to the app's own pages for managing people, groups and connected apps. From 1.8.0 it dims its own buttons under an app's card while the card asks something. It doesn't do two optional parts yet: passkeys inside the frame, and choosing in-tab sign-in from the app's `fullApp` report. See [How far HomePort and the app are kept apart](#how-far-homeport-and-the-app-are-kept-apart).

## Before you start

- **The app needs its own address**, such as `https://ship.example.com`. An app on a path of HomePort's own address
  can't be docked. An app HomePort's built-in gate serves can dock as a *gated* app, if the app allows it
  ([below](#gated-apps-dock-12)).
- **Use https.** HomePort on https only docks apps on https. (On a plain-http test install, an http app on a private
  network address works too.)
- **Open HomePort at its public address** (`HomePort__PublicUrl`) when you dock: the app sends you back there.
- **Same site helps.** Apps like SHIP sign people in with a popup, and that only works inside HomePort when HomePort
  and the app share a site, such as `homepage.example.com` and `ship.example.com`. Otherwise people sign in with
  "Open in a new window". Two names under a dynamic DNS provider's domain, such as `duckdns.org` or `synology.me`, are two
  sites: many people share those. HomePort goes by the same list as browsers
  (the Public Suffix List), so names under a shared parent that isn't on it, such as `cloudapp.azure.com`, count as one site.
  The list comes with HomePort: after 180 days without an update, an Admin reads in the tab's dock settings that
  it's getting old. After a year HomePort asks before docking an app that needs the same site. Docked apps go on working.
- **Check `HomePort__CookieDomain`.** If it covers the app's address (for example `.example.com` while the app is
  `ship.example.com`), browsers would also send the app HomePort's sign-in cookies. HomePort lists them when you dock,
  and you either narrow the cookie domain or accept "weaker isolation" for that app. The tab then shows
  "Weaker isolation" in its editor until the cookie domain no longer covers the app.

## Dock SHIP (or any Dock app)

You need to be an Admin in HomePort, and an admin in the app.

1. Go to **Admin > Tabs** and press **Add tab** (or open the tab you already have for the app).
2. Paste the app's address into **Address**, for example `https://ship.example.com`. HomePort looks for the app's Dock
   manifest (`/.well-known/dock-app.json`). Under **How should people open it?** the answer **Docked** is greyed out until
   it finds one, and says what it's waiting for. When HomePort can't reach the address, it says so under the address,
   with **Try again**. Then pick **Docked**. Under the answers, HomePort shows:
   - the app's name and, in large type, its **address**: check it's the app you mean;
   - its sections, and what it asks for, each in a sentence with a box: light and dark mode, address and history,
     sections in the menu, a tab badge, search, Ctrl+K, and browser features such as the clipboard.
     Search starts unticked, because it sends what people type in HomePort's search to the app;
   - a question if it needs to share a site with HomePort and doesn't, and any cookie warning.

   The tab's name and icon are filled in from the app if you left them empty.
3. Tick what you want to grant, then press **Pair with SHIP**, the main button at the bottom (it takes the place of
   **Add tab**; while something is still missing, the line over it says what). This window goes to SHIP's own pairing page (never a
   frame or a popup inside HomePort). SHIP's admin signs in there if needed, checks HomePort's address, and approves.
   What you entered in the tab editor is kept for an hour: if you cancel in SHIP, **Back to the tab** opens the editor
   as you left it.
4. SHIP sends you back to HomePort's **Docking an app** page. Press **Finish**. HomePort checks that SHIP now allows
   HomePort to show it, saves the tab, and says what SHIP may do and what its admin said no to. If SHIP doesn't answer,
   press **Try again**: the pairing works once, within 10 minutes, and a try that fails doesn't use it up.

HomePort grants only what you ticked **and** SHIP's admin approved. Nothing is saved until the final check passes, and
opening the page SHIP sends you back to changes nothing by itself.

**An app without a pairing page:** ask its admin to add HomePort's address (for example `https://homepage.example.com`)
to the hosts it may be shown in. Then press **Dock <App>**: HomePort runs the same final check. For an app that has a
pairing page but already allows HomePort, **<App> already allows HomePort** does that without pairing.

## When the docked apps can't be read

After an edit of the database by hand, say. HomePort then docks nothing. The tabs stay, and what's stored stays as it is, so you can
still restore a backup from before. Until it's repaired:

- No app can be docked or undocked. A tab that may have been docked opens in a docked tab's frame with nothing allowed.
- A tab's app on the gate stays as it is, whatever is done with the tab. The app HomePort made for the tab only follows who sees
  the tab, and a tab in a frame can't be changed to open another way. Neither the app nor the tab can be deleted. An app added on the
  Gate page counts as the tab's when it's for the host the tab opens, but who may open it directly is still set there. A tab in a frame that may
  have been docked through the gate is paused, with a link to open it in a new window.
- A trusted token needs an approval to delete a tab or change an app on the gate. After the repair that stays so for each tab whose app
  has to pair again.

To repair it, an Admin opens **Admin > Tabs** and chooses **Set it up again**. An app comes back by itself, with what you allowed it,
when its own entry can be read whole, is there only once and is for the address its tab opens. Every other app has to pair again, and
so does each one that was docked through the gate, since HomePort couldn't keep track of the gate meanwhile. The page lists them all,
by the tab's name and address when the app's own name can't be read. Pairing again is the same as the first time: the app's own
approval, then HomePort's check that the app lets it show its pages.

Until then the app is allowed nothing. Its tab keeps its place, on the front door too, and links to a page of the app
(`/tab/SHIP?at=/people`) go on working; search, sections, cards and badges come back with the pairing. **Leave the rest as ordinary
tabs** stops the page from naming those you don't want to dock. It never includes an app that came through the gate: its tab stays
paused and its app stays on the gate until you pair it again, or choose **Undock** next to it. An undocked one is an ordinary tab. The
app HomePort made for it leaves the gate the next time the tab is saved without an address there; one added on the Gate page stays.

When nothing says which tabs were docked, every tab in a frame is named, except those that open HomePort's own pages. An ordinary one
behind the gate is then paused too until you choose **Undock**, since HomePort can't tell it from a docked one.

## Later

Open the tab in **Admin > Tabs** (docked tabs say **Docked** in the list):

- **Check again** checks that the app still allows HomePort. If it doesn't, the tab shows "didn't load here" with
  **Open in a new window** until it does.
- **Check for updates** reads the app's manifest again and lists what changed. HomePort only ever uses the copy it took
  when you docked the app. When the app asks for more (a new capability, browser feature or sandbox permission),
  **Approve again** asks you to [confirm it's you](sso.md#what-else-asks-for-it), then opens the pairing screen; otherwise **Use the new manifest** takes the update. If the address now
  serves a different app (its id changed), undock the tab first.
- **Change what it may do** opens the pairing screen again, ticked as the tab is now, to grant more or less. Pairing
  goes to the app's own page as the first time, and the tab keeps what it has until both admins have approved.
- **Undock** first says what stops working, and then keeps the tab as an ordinary tab showing the same address.
- **Pair again** shows when the app no longer knows HomePort, for example because HomePort was removed there or the app
  was set up again. It opens the pairing screen, ticked as the tab is now; the tab and its settings stay. Admins get the
  same button in the tab itself and on the app's cards. Everybody else reads that an Admin has to connect it again.

HomePort docks each app once: a second tab for an app that's already docked isn't offered **Docked**, and says which
tab has it. The first version with docking allowed two. Both stay docked with what an Admin allowed each of them, and the Tabs page
names them so you can undock one.

Neither app tells the other when it ends the pairing. After **Undock**, remove HomePort in the app too (in SHIP:
**Settings, Docking**, then **Unpair**). When HomePort was removed in the app first, either pair again or undock the tab.

## What people see

- **Its sections after its name** in HomePort's top bar, with the current one highlighted. On a phone there's no room
  for both, so tap the app's name to open its sections. Until the app says which sections someone may see, only the
  ones it lists for everyone show. If the app has icons for its sections, they show beside the names; **Admin > Portal >
  Portal settings** can turn them off.
- **Its page's title** after its name in the top bar ("SHIP › Ann Lee") and in the window title, unless it's just the
  highlighted section. An app that ends its titles with its own name ("Overview · SHIP") doesn't get it shown twice.
- **Its page in the address bar**: `/#SHIP/people`. Refresh, Back, Forward and bookmarks keep it, and
  `/tab/SHIP?at=/people` works too (it survives signing in first). Open in a new window opens that same page,
  and tells the app to stay there (`dock_standalone=1`) even if it normally sends people to its HomePort tab.
- **HomePort's light or dark mode, and its accent colour**, inside it, changing when HomePort's does. HomePort keeps
  the tab covered for a moment while it opens, so the wrong colours never flash, and once the app has connected the
  "Not loading?" bar never shows for it.
- **Its badge** on its tab in the menu, the app launcher and Ctrl+K, with the reason as the tooltip. HomePort's own
  password reminder wins: while it shows, the app's "password expires" badge waits. An app that offers badge reads can
  show its first badge while its tab is closed, once a minute while its menu entry is visible. It needs your app session
  and the same site over https; without a badge read, the tab still needs to load in the background.
- **One Ctrl+K**: pressed inside the app, it opens HomePort's search. Search lists the app's matching sections and,
  when you granted Search, what the app finds, under "SHIP · People" and so on. Each person can turn searching
  inside apps off for themselves on **Account › Preferences**.
- If the app doesn't connect within a few seconds (it no longer allows HomePort, or was undocked on its side), a bar
  under the app offers **Open in a new window** and **Try again**. It never covers the app.

## Cards in HomePort's pages

An app can offer **cards** (Dock calls them surfaces) for HomePort's own pages. When you dock it, each card HomePort
has a place for gets its own box; tick the ones you want:

- **Profile card** on **Account › Profile**, for people whose account comes from the directory. When none of their
  details is HomePort's to edit, it takes the place of "Your details". The app owns the profile picture and name on
  that page; HomePort doesn't show a second copy or a second picture editor.
- **Password card** on **Account › Security**, for people whose password is the directory's. It takes the place of
  "Managed by your directory". When the app's admin allows passwords inside HomePort
  ([below](#docked-with-passwords-inside-homeport)), people change their password right there, in the app's own page;
  otherwise the card shows a button that opens the app's password page in its own window. The app owns the visible
  two-factor controls here. A separate link opens HomePort's own password sign-in factor only when someone wants to
  manage it explicitly; that page doesn't show the app's card at the same time.
- **User editor card** in **Admin › Users**, when you edit someone with an Active Directory account, or press somebody's
  row while HomePort takes its people from SHIP. HomePort tells the
  app which person that is (their directory object ID), and the app decides what you may do there.
- **Group editor card** in **Admin › Groups**, for the groups under "Groups of people" while HomePort takes its people from
  SHIP. Press a group's name to open it. HomePort tells the app which group that is (its directory object ID).
- **Wiring card** (`rigging.wire`, Rigging's) in the **Add tab** dialog of **Admin › Tabs**, for Admins: a **Rig it
  with …** button opens the app's form in place, and HomePort tells it the host name of the address being added.

An app-namespaced card can declare which typed subjects it takes: `container` (Docker name), `project` or `hostname`.
HomePort sends only a complete, valid value the card explicitly accepts, and only from an admin page. HomePort has no
DNS or certificate status UI for Rigging yet.

A card shows only to people who can open the app's tab, inside a HomePort card with HomePort's heading.
It's the app's own page in a frame, sized to fit, with HomePort's theme. If the app doesn't connect, the card gives way
to a link to its tab. The app's admin approves each card too, and a card whose page doesn't allow HomePort is left out.

You don't wait for the app to read what HomePort already knows: a person's or group's window opens at once with their
HomePort details, and your own Profile page with your name, and the card fills in the rest. To be quick, the lists in
**Admin › Users** and **Admin › Groups** load one card in advance, without saying who it will be about, and only while
you're on the page: after five minutes without a sign of life it's let go. Every person or group gets a freshly loaded card.
On Account, your browser remembers how tall the cards were, so the page doesn't jump.

## Links to the app's own pages

An app can say where its pages for managing things are (SHIP does since 1.5.5). HomePort links to them from its admin
pages, for people who can open the app's tab:

- **Manage in SHIP** when you edit someone with an Active Directory account in **Admin › Users**. It opens in a new
  browser tab, so what you've typed stays.
- **Connect an app to SHIP** in **Admin › Tabs**, where SHIP sets up signing in to another app with it.
- While HomePort takes its people from SHIP, the buttons for people and groups in **Admin › Users** and
  **Admin › Groups**. Only people who are admins in SHIP get SHIP's links then.

They're only links, always to the app's own address. The app decides who may do what there, and nothing changes by
opening one. The app can't make anyone an Admin in HomePort.

A tab you docked earlier keeps working as it is. To get what's new, open it in **Admin › Tabs** and press **Check for
updates**. New links alone come with **Use the new manifest**. When the app also asks for more than before, such as the
group editor card, it's **Approve again**, and both admins confirm. If nothing changed in the app but there's something
you haven't allowed, HomePort lists it there; **Change what it may do** lets you allow it.

When an update brings a link to a person's or a group's page together with the user or group editor card it belongs to, and
you don't allow that card, the link stays hidden until you do, or until the app no longer has that card. Any other link shows
right away, and links you already had stay, whatever you allow.

## Account status

With **Account status** granted (it needs https and the same site for both HomePort and the app, and the app's admin approves it too),
HomePort shows what the app knows about directory accounts, read-only:

- **Admin › Users** gets a column named after the tab, with what needs a look (locked, disabled, password expired or
  expiring within two weeks, must change password, recovery not set, no second factor, protected), and filters for
  Locked, Password expiring, Recovery not set and No MFA. It covers Active Directory accounts HomePort knows the object
  ID of, and the app answers only for the accounts you manage there. HomePort fills missing object IDs for linked
  accounts at startup and during the scheduled directory refresh; **Admin › Profiles › Refresh linked accounts now**
  retries it immediately. It never guesses a directory account from an unlinked name.
- **Account › Security** shows each person their own status, when the app's password card isn't there to show it.

Your browser reads it from the app with your own sign-in there; HomePort's server never sees it, and the page may
connect only to that one app. If you're not signed in to the app, it says **Sign in to SHIP to see status**, and the
page reads again when you come back to it.

## How far HomePort and the app are kept apart

There are three levels. The usual one needs nothing extra. Passwords inside HomePort are the app's admin's choice
alone. Gated follows from HomePort's gate serving the app, and both admins acknowledge it when you pair.

### Docked (the usual)

A docked app is still a separate site in a frame, with HomePort's strictest frame settings: it can't replace the
HomePort page, read HomePort's pages, or see your HomePort sign-in (unless you accepted weaker isolation above). It can
only write text into its own tab: its sections, title, badge and search results. HomePort never sends it your other
tabs or anything you type, except search text when you granted **Search** and what you've
typed on an admin page for a card that takes it (a host name, container or project). What it does share, when you
granted it: the directory object ID of the person open in **Admin › Users**, to the user editor card, that of a group you open in **Admin › Groups**, to the group editor card, that of the
person or group whose link to the app you open, and, from your browser, the object IDs on that page for **Account status**. HomePort can't read the app's pages either.

Unless the app's admin allows passwords inside HomePort (next), the app's sign-in and password pages open in their own
window, at the app's own address, and a card shows a button that opens them.

### Docked, with passwords inside HomePort

Since Dock 1.1 an app's own admin may let it take passwords inside HomePort, for this HomePort only. In SHIP that's
the per-host option **Account and password pages** (planned for SHIP 1.2), next to "Also allow the admin console".
It's what lets the **Password card** change a password right there.

- It starts ticked when HomePort is on the same site as SHIP over https, unticked otherwise, and off for pairings made
  before it existed. Only SHIP's admin can turn it on, and pairing again never turns it on by itself.
- With it on, SHIP's password and account pages work inside the HomePort tab, and with the console allowed, admin
  password resets and most settings too.
- To keep that safe, SHIP only accepts a real click on a tab that's been in view for a moment, asks you to confirm
  it's you, and asks for your authenticator code if you have one.
- Some pages always open in their own window: SHIP's pairing page (`/connect/dock`), the settings panels that change
  trust (embedding and Dock, admin access networks, Entra sign-in, hosting and the broker connection), setup,
  `/secure-account`, delegation, bulk import, BitLocker key search, and the Microsoft sign-in.

The trade-off: if HomePort itself were ever broken into, a fake password box in the tab would look normal. Turn it on
only for a HomePort you run yourself, on the same site, over https. Without the option, a password box inside a
HomePort tab is a warning sign.

### Gated apps (Dock 1.2)

Some apps sit behind HomePort's own gate on purpose, such as Rigging, the OwnWaters app that wires the others up, which
only Admins reach. Every page of such an app already passes through HomePort, so **HomePort can see everything it
shows**. Docking it adds no separation, and HomePort says so before you pair: "HomePort serves
Rigging through its own gate, so HomePort can see everything Rigging shows. Docking adds no separation between them."
You tick that you understand.
Rigging then shows "Docked in HomePort (proxied)".

- The app has to allow it. SHIP never does, because it takes passwords and must never pass through HomePort.
- The app and HomePort must share a site, over https.
- The gate still decides who gets in, and leaves the app's pages as the app sent them: no HomePort bar, and none of
  HomePort's framing changes. It only takes HomePort's own cookies out, both ways, and may tell browsers to check
  access again before reusing a page. It tells the app who you are only when the gate app's **Send who's signed in to
  the app** is on.
- HomePort won't pair, and stops docking the app, until these are set:
  - on the app's gate entry: **Send the public host name** and **Host-only cookie** on; the **HomePort bar** off;
    **Showing inside HomePort** on one of the two **Let the app decide** choices; **Fix http:// redirects** and **Pass the Organizr cookie**
    off (picking a framing choice once may have ticked the redirect fix for you);
  - on **Admin > Sign-in**: **Where the Organizr cookie signs people in** on **Only for forward auth** (or
    **Automatic** with a shared cookie domain set), so a sign-in cookie the app's pages plant on the shared domain
    can't sign anyone in to HomePort. For the same reason, HomePort with 1.2 support stops accepting the older
    `homeport_session` sign-in cookie before it pairs a gated app.

  You don't have to find these yourself. When you add an app that can dock this way, the tab editor lists the ones
  still set another way, each with what changes for people, and **Fix it** changes exactly those after you
  [confirm it's you](sso.md#what-else-asks-for-it). A docked app that's paused because one was changed later gets the
  same list when you open its tab in **Admin > Tabs**.

  **Fix it** picks **Let the app decide, or else only HomePort**: until the app is docked, and after you undock it, only
  HomePort can show the pages where the app doesn't say who may. So nothing is left open if you stop halfway. While it's
  docked the gate adds nothing, and the app's own list is the only one that counts.
- The pairing screen also shows which cookies the gate passes the app, and other gate apps that still read the shared
  sign-in cookie. Naming the cookies in **Cookies the app gets** is recommended; if you do, include the app's own
  cookies or it breaks: Rigging needs `__Host-rigging*`, `rigging_theme` and `.AspNetCore.Antiforgery.*`. That keeps the cookies HomePort sets for other
  apps from its server, though its pages can still read the Plex and Jellyfin sign-in cookies HomePort puts on the
  shared domain; only no shared cookie domain keeps those from it entirely.
- When a tab docked through the app HomePort made for it on the gate gets another address, it's paused and that app stays on the gate
  until you choose **Pair again** or **Undock** on the Tabs page. The tab editor says so before you save.
- That app only leaves the gate with its tab when you undock the tab or delete it. So to make the tab open HomePort's own page or the
  app's direct address in a new window, undock it first.
- Turning the gate off, or disabling or removing the app's gate entry, undocks the tab until you pair it again. So
  does HomePort finding that something other than its gate answers the app's address. HomePort proves the gate is in
  the public path at pairing and on **Check again**; a timeout or network failure pauses the tab until a later check
  passes. The manifest, icons and framing checks go straight to the gate's configured backend, not to the public
  sign-in page.
- If your HomePort sign-in has run out, the tab shows **Sign in to HomePort**. It opens HomePort's sign-in in a new
  browser tab and brings you back. The frame listens for that sign-in and reloads the app; if it misses the signal,
  **Finished? Reload** does it by hand. HomePort's own credentials never appear in the frame.
- The gate answers status and badge preflights from the pairing, before access checks. The actual GET still needs the
  gate's access and the app's own session; a gate refusal carries CORS only for the paired host and exact snapshot paths.
- The app's own sign-in, codes and tokens can still open in their own window, and its approvals happen only there
  (Rigging's agent plans are approved on its host's command line). An "approve" button inside the tab is a warning
  sign.
- An admin page may hand the app's small panels what's on screen: Rigging's wiring panel, say, gets the host name
  you're adding on **Admin > Gate** once you've typed it.
- An app can be gated and also take passwords inside HomePort, if its admin allows that. It hides nothing more from
  HomePort, which sees those pages anyway.
