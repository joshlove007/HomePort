# Docking an app

Some apps can **dock** into HomePort: they open in a tab like any other app, but feel like part of HomePort. SHIP is the
first. The app's pages show up in HomePort's top bar, HomePort's light or dark mode applies inside it, the address bar
follows the page you're on, the app can flag its tab ("Recovery not set up"), and Ctrl+K searches the app too.

Docking uses the open [Dock protocol](dock/protocol.md). HomePort speaks wire version 1, document revision 1.1.0.

## Before you start

- **The app needs its own address**, such as `https://ship.example.com`. An app on a path of HomePort's own address, or
  one HomePort's built-in gate serves, can't be docked: HomePort would sit in its traffic.
- **Use https.** HomePort on https only docks apps on https. (On a plain-http test install, an http app on a private
  network address works too.)
- **Open HomePort at its public address** (`HomePort__PublicUrl`) when you dock: the app sends you back there.
- **Same site helps.** Apps like SHIP sign people in with a popup, and that only works inside HomePort when HomePort
  and the app share a site, such as `homepage.example.com` and `ship.example.com`. Otherwise people sign in with
  "Open in a new window".
- **Check `HomePort__CookieDomain`.** If it covers the app's address (for example `.example.com` while the app is
  `ship.example.com`), browsers would also send the app HomePort's sign-in cookies. HomePort lists them when you dock,
  and you either narrow the cookie domain or accept "weaker isolation" for that app. The tab then shows
  "Weaker isolation" in its editor until the cookie domain no longer covers the app.

## Dock SHIP (or any Dock app)

You need to be an Admin in HomePort, and an admin in the app.

1. Go to **Admin > Tabs** and press **Add tab** (or open the tab you already have for the app).
2. Paste the app's address into **Address**, for example `https://ship.example.com`. HomePort looks for the app's Dock
   manifest (`/.well-known/dock-app.json`), and when it finds one, **How should people open it?** gets another answer,
   **Docked**. Pick it. Under the answers, HomePort shows:
   - the app's name and, in large type, its **address**: check it's the app you mean;
   - its sections, and what it asks for, each in a sentence with a box: light and dark mode, address and history,
     sections in the menu, a tab badge, search, Ctrl+K, and browser features such as the clipboard.
     Search starts unticked, because it sends what people type in HomePort's search to the app;
   - whether it needs to share a site with HomePort, and any cookie warning.

   The tab's name and icon are filled in from the app if you left them empty.
3. Tick what you want to grant, then press **Pair with SHIP**. This window goes to SHIP's own pairing page (never a
   frame or a popup inside HomePort). SHIP's admin signs in there if needed, checks HomePort's address, and approves.
   What you entered in the tab editor is kept for when you come back.
4. SHIP sends you back to HomePort's **Docking an app** page. Press **Finish**. HomePort checks that SHIP now allows
   HomePort to show it, saves the tab, and says what SHIP may do and what its admin said no to.

HomePort grants only what you ticked **and** SHIP's admin approved. Nothing is saved until the final check passes, and
opening the page SHIP sends you back to changes nothing by itself.

**An app without a pairing page:** ask its admin to add HomePort's address (for example `https://homepage.example.com`)
to the hosts it may be shown in. Then press **<App> already allows HomePort** instead of Pair: HomePort runs the same
final check.

## Later

Open the tab in **Admin > Tabs** (docked tabs say **Docked** in the list):

- **Check again** checks that the app still allows HomePort. If it doesn't, the tab shows "didn't load here" with
  **Open in a new window** until it does.
- **Check for updates** reads the app's manifest again and lists what changed. HomePort only ever uses the copy it took
  when you docked the app. When the app asks for more (a new capability, browser feature or sandbox permission),
  **Approve again** opens the pairing screen; otherwise **Use the new manifest** takes the update. If the address now
  serves a different app (its id changed), undock the tab first.
- **Change what it may do** opens the pairing screen again, ticked as the tab is now, to grant more or less. Pairing
  goes to the app's own page as the first time, and the tab keeps what it has until both admins have approved.
- **Undock** keeps the tab as an ordinary tab showing the same address.

HomePort docks each app once: a second tab for an app that's already docked isn't offered **Docked**, and says which
tab has it.

Removing HomePort on the app's side (in SHIP: its list of paired hosts) undocks it there; do the same on HomePort's
side.

## What people see

- **Its sections after its name** in HomePort's top bar (on phones, under "Sections"), with the current one
  highlighted. Until the app says which sections someone may see, only the ones it lists for everyone show.
- **Its page's title** after its name in the top bar ("SHIP › Ann Lee") and in the window title, unless it's just the
  highlighted section.
- **Its page in the address bar**: `/#SHIP/people`. Refresh, Back, Forward and bookmarks keep it, and
  `/tab/SHIP?at=/people` works too (it survives signing in first). Open in a new window opens that same page.
- **HomePort's light or dark mode, and its accent colour**, inside it, changing when HomePort's does. HomePort keeps
  the tab covered for a moment while it opens, so the wrong colours never flash, and once the app has connected the
  "Not loading?" bar never shows for it.
- **Its badge** on its tab in the menu, the app launcher and Ctrl+K, with the reason as the tooltip. HomePort's own
  password reminder wins: while it shows, the app's "password expires" badge waits. A tab that isn't open yet shows
  its badge only if it loads in the background (the "Load it in the background" box when you dock it).
- **One Ctrl+K**: pressed inside the app, it opens HomePort's search. Search lists the app's matching sections and,
  when you granted Search, what the app finds, under "SHIP · People" and so on. Each person can turn searching
  inside apps off for themselves on **Account › Preferences**.
- If the app doesn't connect within a few seconds (it no longer allows HomePort, or was undocked on its side), a bar
  offers **Open in a new window** and **Try again**.

## Cards in HomePort's pages

An app can offer **cards** (Dock calls them surfaces) for HomePort's own pages. When you dock it, each card HomePort
has a place for gets its own box; tick the ones you want:

- **Profile card** on **Account › Profile**, for people whose account comes from the directory. When none of their
  details is HomePort's to edit, it takes the place of "Your details".
- **Password card** on **Account › Security**, for people whose password is the directory's. It takes the place of
  "Managed by your directory", so they change their password right there, in the app's own page.
- **User editor card** in **Admin › Users**, when you edit someone with an Active Directory account. HomePort tells the
  app which person that is (their directory object ID), and the app decides what you may do there.

A card shows only to people who can open the app's tab, inside a HomePort card with HomePort's heading and "From SHIP".
It's the app's own page in a frame, sized to fit, with HomePort's theme. If the app doesn't connect, the card gives way
to a link to its tab. The app's admin approves each card too, and a card whose page doesn't allow HomePort is left out.

## Account status

With **Account status** granted (it needs https for both HomePort and the app, and the app's admin approves it too),
HomePort shows what the app knows about directory accounts, read-only:

- **Admin › Users** gets a column named after the tab, with what needs a look (locked, disabled, password expired or
  expiring within two weeks, must change password, recovery not set, no second factor, protected), and filters for
  Locked, Password expiring, Recovery not set and No MFA. It covers Active Directory accounts HomePort knows the object
  ID of, and the app answers only for the accounts you manage there.
- **Account › Security** shows each person their own status, when the app's password card isn't there to show it.

Your browser reads it from the app with your own sign-in there; HomePort's server never sees it, and the page may
connect only to that one app. If you're not signed in to the app, it says **Sign in to SHIP to see status**, and the
page reads again when you come back to it.

## What it can and can't do

A docked app is still a separate site in a frame, with HomePort's strictest frame settings: it can't replace the
HomePort page, read HomePort's pages, or see your HomePort sign-in (unless you accepted weaker isolation above). It can
only write text into its own tab: its sections, title, badge and search results. HomePort never sends it your name,
your other tabs, or anything you type, except search text when you granted **Search**.

The app never asks for a password inside HomePort: its sign-in and password pages open in their own window, at the
app's own address. A password box inside a HomePort tab is a warning sign.
