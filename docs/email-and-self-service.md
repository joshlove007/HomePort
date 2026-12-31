# Email, password reset and self-registration

HomePort can send email through your mail server (SMTP) so people can reset a forgotten password themselves, and,
if you want, create their own accounts. All of it is set up by an **Admin** (Co-Admins don't see these pages).

| Page | What it holds |
| --- | --- |
| *Admin > System > Email* (`/admin/email`) | The mail server, the sender, the address links point at, and a test email. |
| *Admin > Sign-in > Recovery & sign-up* (`/admin/recovery`) | Password reset by email, self-registration, and an optional password portal. |

## Set up email

1. Open *Admin > System > Email*.
   **Email provider** fills in the server, port and security for Gmail, Microsoft 365, Fastmail or iCloud Mail and says what
   that provider wants you to sign in with. It saves nothing by itself, and leaves the account and the sender to you.
2. **Server** and **Security**:
   - *STARTTLS* on port 587 (most providers: Microsoft 365, Gmail, Fastmail, your ISP),
   - *TLS* on port 465 (the connection is encrypted from the start),
   - *None* on port 25, only for a relay on your own network that doesn't ask for a password.

   HomePort always checks the server's certificate and that it is valid for the host name you typed, like a browser
   does. A server whose certificate comes from your own certificate authority: upload that CA on *Admin > Portal >
   Homepage* (custom certificate) and switch on *Check the server's certificate against the CA uploaded…*. There is
   no way to switch the check off.
3. **User name and password**, if the server asks for them. Gmail, Fastmail and iCloud Mail need an *app
   password*, not your normal one. Microsoft 365 takes a password only while *Authenticated SMTP* is on for the mailbox and
   security defaults are off, and Microsoft switches that off for existing organizations at the end of January 2027, unless
   an admin allows it again. The
   password is write-only: the page shows `***Secure***` when one is stored; leave it as it is to keep it, clear it
   to remove it. With Docker secrets, put `file:/run/secrets/<name>` in *Or read the password from a file* instead
   (the file is read each time and nothing is stored; only files in `/run/secrets` count, see
   [deploy.md](deploy.md#6-secrets)). HomePort never sends a password over an unencrypted
   connection, so *None* only works without one. Like every stored credential, the password only goes to the server
   it was saved for: changing the server, port or security, or trusting the uploaded CA, needs it typed again (or
   cleared). A password file has to be cleared and saved, then set again.
4. **From address** (many servers only accept the address you sign in with, or one of its aliases) and **From name**.
5. **Address for links in emails**: the address people use to reach HomePort, for example
   `https://homepage.example.com`. Empty uses the `HomePort__PublicUrl` setting. It is never taken from the request,
   so a forged `Host` header can't make a reset link point somewhere else. Without either, reset and confirmation
   emails can't be sent.
6. **Save**, then **Send test email** (it uses the saved settings; five tests every ten minutes). If it fails, the page
   says why in plain words (couldn't connect, certificate not accepted, user name or password refused with the
   server's reply code, …). Each test is in the audit log as `mail.test` or `mail.test.failed`.

## Password reset by email

On by default once email is set up (switch it off on *Recovery & sign-up*). The sign-in page's **Forgot password?**
then opens HomePort's reset page (`/signin/recover`).

- People type their user name, principal name (UPN) or any of their email addresses. The email goes to the account's
  primary address **and every other address** on it, as separate messages, so no address sees the others. An account
  with no usable primary address can still reset through one of its other addresses. The page **always answers the same
  way**, whether or not an account matches, and the work (the lookup included) happens in the background, so neither
  the answer nor how long it takes tells anyone which accounts exist.
- Several accounts may list the same other address (a family mailbox, say). Each is handled on its own, and each email
  names its account. One request handles at most 5 accounts, those the typed text names (user name, principal name or
  primary address) first.
- **Accounts with a HomePort password** get a link that works **once**, for **30 minutes**. Only the newest link
  works, and a link stops working when the account's email or password changes. Opening it changes nothing (mail
  scanners open links too); the person then chooses a new password under the usual rules (at least 8 characters).
  That signs the account out on every device and emails a "your password was changed" notice. **Two-factor sign-in
  stays on**: the next sign-in still asks for the code. Changing the account's primary or other addresses ends a link
  already sent.
- **Directory (LDAP / Active Directory) and single sign-on accounts** can't be reset by HomePort. They get an email
  saying so, with the sign-in page's external reset link (*Admin > Sign-in*, "Forgot password link") when one is set.
  That link is also shown on the reset page for directory accounts. While email reset is off, the sign-in page links
  straight to the external link, as before.
- **Admins and Co-Admins** are told by email to ask another admin (or run `admin set-password` on the server), unless
  you switch on *Admins and Co-Admins too*. Off by default: whoever can read an admin's mailbox (any of their
  addresses) would otherwise own HomePort.
- Disabled and locked accounts, and accounts without any usable address (imported `@placeholder.eml` ones), get
  nothing.
- **Limits**: 5 requests per 15 minutes from one address, 3 reset emails per hour per account (each sent to all its
  addresses), 10 bad or used links per 15 minutes from one address (reset and confirmation links together, whether
  opened or submitted; opening a link that works counts nothing). A reset also clears the account's sign-in lockout.
- **Audit log**: `user.recovery_request` (a link was emailed), `user.recovery_request.refused` (nothing sent, or
  only a notice, and why; a request that matched no account is recorded without what was typed),
  `user.recovery_request.error` (some or all of the emails couldn't be sent; an address that fails doesn't stop the
  others), `user.password_reset`, `user.password_reset.rejected`.
- Organizr's `POST /api/v2/users/recover` (body `email`) does the same and answers 200 with one message for every
  address. Unlike Organizr, it never replaces the password itself.

The optional *Text on the reset page* replaces the page's short explanation.

HomePort has no username reminder of its own. If another site offers one (SHIP's `/forgot-username`, for example), set
*Forgot username link* on *Admin > Sign-in* and the sign-in page shows **Forgot username?** (or *Its text*) next to the
other links. It's hidden while the link is empty, and only `http(s)://` addresses are shown.

## Other email addresses

An account's *Other email addresses* are delivery addresses. Password reset emails, "your password was changed"
notices and (for admins) [security alerts](development.md#security-alerts) go to them as well as to the primary
address, one message per address. They are **not** sign-in names and don't identify the account: any number of accounts
may list the same one, including another account's primary address or user name. There's no limit on their number (the
list holds up to 100,000 characters; the admin API takes bodies up to 64,000).

Because reset links go there, changing them is sensitive:

- On their own profile, people give their current password (HomePort's or the directory's) to change them. An account
  with no password (single sign-on only) can't change them itself; an admin can.
- On the Organizr-compatible `PUT /api/v2/users/{id}`, changing your own user name, password or primary email address
  also takes your current password, as `current_password`. Otherwise a stolen session could replace one and get past
  the check above. Accounts with no password ask an admin. For another Admin or Co-Admin, a session
  [confirms it's you](sso.md#what-else-asks-for-it) the same way (`current_password`, or `code`).
- Admins change their own other addresses on their profile too; *Admin > Users* refuses it, since it asks for no password.
- For an API token, changing them is High risk.
- Every change made in HomePort is audited, and the addresses known before it get a notice.
- Addresses a directory or single sign-on provider manages stay read-only and come from there. A provider that doesn't
  vouch for its names doesn't supply them, and its standard `email` claim only counts when the provider vouches for that
  address. Map other-address claims only to ones people can't edit freely.

## Self-registration

**Off by default.** On *Recovery & sign-up*, choose who can create an account:

- **People who know the registration password**: they type it on the form. Share it the way you'd share a Wi-Fi
  password; change it here whenever you like.
- **Anyone who can open the sign-in page**.

New accounts:

- join **the default group** (normally *User*) or the group you choose. Admin, Co-Admin and Guest can't be chosen, and
  if the default group is ever an admin group, registration stays closed until you pick one;
- are ordinary HomePort accounts (shown as `register` under *Sign-in* on the users page) with the password they chose;
- need a user name of 2 to 50 letters, digits, dots, dashes and underscores (no `@`, not `guest`) that isn't anyone's
  user name, email address or linked directory name, and an email address nobody else uses;
- with **Confirm the email address** (on by default, needs email) only exist once their owner opened the link emailed
  to them (valid 24 hours, works once). Until then nobody can hold the name. The form then always says "Check your
  email"; if the address already has an account, its owner gets an email saying so instead of a link.

After creating the account people sign in as usual. The sign-in page shows **Create account** while registration is
open, linking to HomePort's form (`/signin/register`). If the *Create account link* on *Admin > Sign-in* is set, the
sign-in page keeps pointing there instead (clear it to use HomePort's form).

Safety notes:

- Self-registered accounts are never trusted for single sign-on matching: signing in with Microsoft, an OIDC provider
  or Jellyfin's Quick Connect never picks one by its name or email.
- **Directory sign-in.** A directory sign-in never takes over a self-registered account, even with the same name. If
  someone registers a colleague's directory name first, that colleague can't sign in until an admin deletes (or links)
  that account: the audit log shows `signin.directory-refused`. With directory sign-in on, prefer the registration
  password and keep email confirmation on. Registration is closed while sign-in is set to the directory only.
- **Limits**: 10 attempts per hour from one address. CAPTCHA isn't offered.
- **Audit log**: `user.register`, `user.register.pending` (waiting for its email), `user.register.rejected` (wrong
  registration password, bad confirmation link), `user.register.collision`, `user.register.error`.
- Organizr's `POST /api/v2/users/register` (body `email`, `username`, `password`, `registrationPassword`) follows the
  same rules and limits. An account created at once is signed in, as in Organizr; with email confirmation on it only
  answers "Check your email". While registration is closed it answers 422 "Registration is not enabled".

## Password portal

Optional, and off until you give it an address. If your directory accounts change and reset their passwords on a
separate site (for example SHIP, PWM or your own page), tell HomePort where it
is on *Recovery & sign-up* > *Password portal*:

- **Address**: `https://` (plain `http://` only to a LAN address: a private IP, a name without dots, or one under
  `.lan`, `.local`, `.home.arpa` or `.internal`). No user name or password in it.
- **Name**: what pages call it, for example "SHIP". Empty reads "your password portal".
- **Paths**, added to the address: *Forgot password*, *Change password* and *Create account*. **Use SHIP's paths**
  fills in SHIP's `/forgot`, `/password` and `/register`.

What it changes:

- A directory account's *Security* page (`/account/security`) adds **Change it in {name}**, opening the change path
  (or the address itself) in a new tab.
- The sign-in page's **Forgot password?** uses the portal's forgot page when *Admin > Sign-in* has no *Forgot password
  link* and HomePort's own reset page isn't available. **Create account** uses the portal's page when there's no
  *Create account link* and HomePort's registration is closed. The links set on *Admin > Sign-in* always win.
- The "can't reset it here" email to directory accounts, and the reset page's note for them, use the portal's forgot
  page the same way. Single sign-on accounts only ever get the explicit link.
- Empty forgot or create-account paths add no link. Saving is in the audit log as `signin.selfservice.update`.

### Password expiry reminder

When an **Active Directory** account signs in with its password, HomePort also reads
`msDS-UserPasswordExpiryTimeComputed` in the same lookup, as the person (never with the lookup account, and never
again until the next sign-in). If the password expires within *Warn before a directory password expires* days
(default 14, 0 turns it off), the portal shows a banner: "Your password expires in 5 days", with **Change it in
{name}** when a password portal is set, plain text otherwise. Closing it hides it until the browser is closed or the
person signs in again. A single sign-on gets the same banner when its ID token carries `ship_pwd_expires_at` (SHIP's
claim: an ISO 8601 time or seconds since 1970, or `never`), refreshed at each silent re-check. Local, other single sign-on,
OpenLDAP and FreeIPA sign-ins never get it, and a password that never expires, or an attribute the directory doesn't
return, simply shows nothing.
