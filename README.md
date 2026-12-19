<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/branding/homeport-logo-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/branding/homeport-logo-light.svg">
    <img alt="HomePort: Homepage Portal" src="docs/branding/homeport-logo-light.svg" width="420">
  </picture>
</h1>

<p align="center"><em>Every SHIP has a HomePort.</em></p>

HomePort is a modern homepage portal: one place for all your web apps as tabs, a homepage with live widgets
(Plex, Speedtest, UniFi, qBittorrent and more), users and groups, and single sign-on with Active Directory, Microsoft
Entra ID or any OpenID Connect provider. Use it for a home server, a family, a small business or a team. It can also act
as the forward-auth gate for your reverse proxy, so apps that have no login of their own are only reachable by people
you allow ([proxy setup](docs/forward-auth.md)), or proxy those apps itself ([built-in gate](docs/gate.md)).

HomePort is **Organizr-compatible**: it can import an existing Organizr install (tabs, users, groups, categories and
homepage settings) and answers the Organizr endpoints that reverse proxies and plugins rely on, so you can switch
without reconfiguring everything else ([how the import works](docs/import.md)). It's written from scratch in C# with a new UI, and it's a sibling of
[SHIP](https://github.com/joshlove007/SHIP) (Self-Hosted Identity Portal), which it can use as its identity provider.

> **Status:** pre-release. The portal, admin, Organizr import, sign-in (local, AD/LDAP, OIDC including Entra and
> Synology), forward auth, the built-in gate, homepage widgets, plugins and the Organizr-compatible API work and are
> tested, but nothing has been released yet. Try it next to Organizr first; [moving from Organizr](docs/cutover.md)
> walks through a careful switch with a rollback.

## Building

Requires the .NET 11 SDK.

```bash
dotnet build HomePort.slnx
dotnet test --solution HomePort.slnx
dotnet run --project src/HomePort.Web
```

See [docs/development.md](docs/development.md) for settings, project layout and the conventions features follow.

To try the image, keep its data in a volume and, if it sits behind a reverse proxy, name the proxy's network so its
`X-Forwarded-*` headers are trusted (only loopback is trusted by default):

```bash
docker run -d -p 8080:8080 -v homeport-config:/config \
  -e HomePort__TrustedProxyNetworks__0=172.16.0.0/12 \
  joshlove007/homeport
```

The Docker image is built from `docker/Dockerfile` and published to Docker Hub as
[`joshlove007/homeport`](https://hub.docker.com/r/joshlove007/homeport) from the `main` branch.

To run it on a Synology NAS behind DSM's reverse proxy, see [docs/deploy.md](docs/deploy.md). To switch over from a
running Organizr, follow the step-by-step runbook in [docs/cutover.md](docs/cutover.md).
Scripts that call the API should use a scoped [API token](docs/api-tokens.md) rather than the install-wide API key.
Admins back up, export (encrypted) and restore on *Admin › System › Backup & restore*, see [docs/backup.md](docs/backup.md).

## Not affiliated with Organizr

HomePort is an independent project. It is not affiliated with, endorsed by or derived from the source code of
[Organizr](https://github.com/causefx/Organizr). It is a separate implementation written from a behavior
specification (see [docs/spec](docs/spec) and [CONTRIBUTING.md](CONTRIBUTING.md)). "Organizr" is used only to describe
compatibility. No Organizr code, artwork or logos are used.

## License

[Apache-2.0](LICENSE). Copyright (c) Josh Lovelace.
