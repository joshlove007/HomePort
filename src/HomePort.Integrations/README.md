# HomePort.Integrations

Clients for the third-party apps HomePort talks to: Plex, Speedtest, UniFi, qBittorrent, Jellyfin, Seerr and so on.

- **One folder per app** (`Plex/`, `UniFi/`, ...). Each holds a small typed `HttpClient` and the widget's settings
  class. Nothing else in the solution should know an app's wire format. Jellyfin and Emby speak one API, so their
  homepage client is shared, in `MediaServer/`.
- Write each client **only from that app's public API documentation** and from `docs/spec/`. The clean-room rule from
  [CONTRIBUTING.md](../../CONTRIBUTING.md) applies here too: never read Organizr's source to see how it calls an app.
- API keys and tokens come from `SecretStore` (in HomePort.Data) at call time. Never log them, never put them in
  exceptions, and never send them to the browser.
- Register a client from its feature's `<Feature>Setup` class in HomePort.Web (a homepage widget's `AddServices`
  hook), not from `Program.cs` directly.
- **Use the shared plumbing in `Shared/`** for every call: `services.AddIntegrationClient("<app>")` once, then
  `IntegrationClients.Create<TClient>("<app>", IntegrationServer.Create(url, disableCertCheck, useCustomCertificate, timeout))`
  per call. It sets the base address, timeouts, User-Agent and the app's TLS choices (skip verification, or trust the
  uploaded CA). Details in [docs/development.md](../../docs/development.md#integrations).
