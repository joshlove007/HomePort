# Security policy

HomePort decides who can reach every app in a homelab, so security reports are very welcome.

## Reporting a vulnerability

Please **don't open a public issue**. Use GitHub's private reporting instead:
[Report a vulnerability](https://github.com/joshlove007/HomePort/security/advisories/new).

Include what you found, how to reproduce it and what an attacker could do with it. You'll get a reply within a few days.

## Supported versions

Only the latest image (`joshlove007/homeport:latest`) gets security fixes.

## Design principles

- No plaintext secrets in configuration files, environment variables, logs or exports. API keys and tokens for
  integrations are encrypted at rest with a key that never leaves the data folder, or read from Docker secrets.
- Deny by default: every page, API route and forward-auth check requires a signed-in user unless it is explicitly public.
- Imports from Organizr never keep weaker settings than HomePort's defaults without telling you.
