# API tokens

Scoped tokens for scripts that call HomePort's Organizr-compatible API (`/api/v2/...`). They're a HomePort extra:
Organizr only has one install-wide API key, which can do everything an admin can. That key still works exactly as
before (Admin > Sign-in & SSO > Sign-in, "Organizr compatibility"), but **for scripts, use a token**: each one does only
what its scopes allow, ends on a date you choose, names itself in the audit log and can be revoked on its own.

## Making a token

Admin > Sign-in & SSO > **API tokens** (Admins only), **New token**:

- **Name**: what uses it ("NAS secret rotation"). The audit log names the caller `API token: <name>`.
- **Works for**: 1 to 365 days, 90 by default. Every token ends; make a new one before it does.
- **Scopes**: one or more of the table below.

HomePort shows the token **once**, right after it's made (`hp_` and 43 more characters). Copy it then: HomePort keeps
only a SHA-256 fingerprint of it and can't show it again. The list shows each token's name, scopes, who made it, when it
was made and last used, and when it ends; **Revoke** stops it at once. Making and revoking are in the audit log
(`apitoken.create`, `apitoken.revoke`), without the token.

## Scopes

| Scope | What it allows |
| --- | --- |
| `config:read` | `GET /api/v2/config`, `/api/v2/config/{key}` and `/api/v2/config/search/{term}`. Secrets read `***Secure***`, as for everyone. |
| `config:write` | `PUT /api/v2/config`. Doesn't include reading; add `config:read` when the script reads too. |
| `homepage:read` | `GET` on the homepage widget routes, `/api/v2/homepage/...`, except the donation routes (they start a payment). |
| `forward-auth` | The Organizr-compatible forward-auth check, `/api/v2/auth/{group}` and its aliases, passes as an admin. |
| `admin` | Everything the Organizr API key can do, on every `/api/v2` route. |

Where a scope applies, the token is an admin (level 0) with no account of its own, like the API key without a session.
On any other route it counts for nothing: the answer is the one a caller without a token gets (Organizr's 401
"Not Authorized" envelope on routes that need a level).

## Using a token

Send it in the `Authorization` header (or in Organizr's `Token` header):

```bash
curl -H "Authorization: Bearer $HOMEPORT_TOKEN" https://homepage.example.com/api/v2/config/title
```

Never put it in the URL: unlike the API key, a token isn't read from `?apikey=`, since addresses end up in proxy logs.

### Example: rotating the Entra client secret

A token with only `config:write`, for the NAS script that renews the Entra app's client secret and tells HomePort:

```bash
#!/bin/sh
# HOMEPORT_TOKEN comes from a file only the script's user can read, never from the command line.
HOMEPORT_TOKEN="$(cat /volume1/secrets/homeport-rotation-token)"
NEW_SECRET="$1"          # the new client secret from Entra
EXPIRES="$2"             # its end date, YYYY-MM-DD

curl --fail --silent --show-error -X PUT \
  -H "Authorization: Bearer $HOMEPORT_TOKEN" \
  -H "Content-Type: application/json" \
  --data "{\"oidcEntraClientSecret\": \"$NEW_SECRET\", \"oidcEntraClientSecretExpires\": \"$EXPIRES\"}" \
  https://homepage.example.com/api/v2/config
```

HomePort answers `{"response":{"result":"success","message":"Config items updated",...}}` and the audit log has a
`config.update` entry by `API token: NAS secret rotation` naming the two keys (never their values). A `401` means the
token ended, was revoked, or lacks `config:write`. The same script works with the API key in a `Token` header, as it
did with Organizr.

## When a token stops working

- It ended (**Works for** ran out) or was revoked.
- The admin who made it is no longer an Admin, or their account was disabled. Deleting the account deletes its tokens.
- The address it comes from sent 10 tokens HomePort didn't accept in 15 minutes; tokens from that address are then
  refused until the window has passed. Behind a reverse proxy, set `HomePort__TrustedProxyNetworks__0` so HomePort sees
  the real client address ([development.md](development.md#bootstrap-settings)).

A known token that's refused (ended, revoked, owner no longer an admin) leaves an `apitoken.refused` entry in the audit
log: a script to update, or a token someone else has. Unknown tokens are only logged, with the client address.

## What a token never does

- Sign anyone in. It sets no cookie, starts no session and grants nothing on HomePort's own pages or the native
  forward-auth check (`/auth/check`), nor on the built-in gate.
- Get stored, logged or audited. Only its fingerprint is in the database.
