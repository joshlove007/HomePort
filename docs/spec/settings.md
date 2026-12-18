# Configuration keys (`config.php`)

Every key Organizr understands: the defaults file plus bundled-plugin defaults, plus keys that only
exist in a user's config (written by the wizard/migrations) or that the code reads without a default.
Total keys listed: **970**, of which **214** are tagged **MVP**.

How values are resolved: user file values override defaults key by key (nested arrays merged); a key
missing from the user file takes the default. File format and safe parsing: see
[data-model.md](data-model.md#2-configphp-format-and-safe-parsing).

Column meanings:

* **Type** – type of the default value. Many numeric settings are stored as *strings* (`'7'`,
  `'60000'`); booleans may be stored as `true`/`false` or as strings – normalise on import.
* **Default** – shipped default. Prose/marketing text and upstream assets are not reproduced.
  Refresh intervals are milliseconds unless stated.
* **Tier** – MVP if HomePort's first release needs the key (import + behaviour); Later otherwise.
  Later keys must still be *preserved* by the importer (keep them in an "unmapped" bag) so nothing is
  lost.
* **Secret** – `enc`: stored encrypted (key name contains "password"; see
  [data-model.md §3](data-model.md#3-secret-value-encryption-password-type-config-keys)); `clear`: sensitive
  but stored in clear text; `clear (!)`: the install secret itself. HomePort must store all of these
  encrypted at rest and never echo them in API responses.
* **Auth-level keys** (`...Auth`, `...Auth-include`, `ssoTautulliAuth`, `pingAuth`, ...) hold a
  **group id threshold** as a string: callers with group id <= value pass.

Patterns that repeat for most integrations (`<app>` = service prefix):

| Pattern | Meaning |
|---|---|
| `homepage<App>Enabled` | Show the item (gate "enabled"). |
| `homepage<App>Auth` | Group-id threshold to see it (gate "auth"). |
| `homepage<App>Refresh` / `<app>Refresh` | Client polling interval (ms). |
| `<app>URL`, `<app>Token` / `<app>Apikey` | Connection (comma-separated lists allowed for Sonarr, Radarr, Lidarr, SickRage, CouchPotato, SABnzbd, Pi-hole, Tautulli, Healthchecks – one token per URL, same order). |
| `<app>DisableCertCheck`, `<app>UseCustomCertificate` | TLS handling (see api/homepage.md). |
| `<app>SocksEnabled`, `<app>SocksAuth` | Allow `/api/v2/socks/<app>/...` pass-through and its threshold. |
| `<app>Combine` | Show in the combined downloader widget. |
| `homepageOrder<Item>` | Integer position on the homepage (string), lower first; ties keep config order. |

## Install & core

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `driver` | string | `sqlite3` | DB driver: `sqlite3` (default), `mysqli`, `postgre`. | MVP |  |
| `dbHost` | string | '' | MySQL/Postgres host[:port]. | MVP |  |
| `dbUsername` | string | '' | MySQL/Postgres user. | MVP |  |
| `dbPassword` | string | '' | MySQL/Postgres password. | MVP | enc |
| `branch` | string | `v2-master` | Update branch (`v2-master`/`v2-develop`); forced by Docker image. | Later |  |
| `githubRepo` | string | `joshlove007/Organizr` | Fork: GitHub `owner/name` used as update source. | Later |  |
| `themeInstalled` | string | '' | Legacy theme marker. | Later |  |
| `themeVersion` | string | '' | Legacy theme version. | Later |  |
| `installedPlugins` | array | `[]` | Marketplace plugins installed (name -> version). | Later |  |
| `installedThemes` | string | '' | Marketplace themes installed. | Later |  |
| `commit` | string | `n/a` | Unused placeholder. | Later |  |
| `ignoredNewsIds` | array | `[]` | News items dismissed by the admin. | Later |  |
| `externalPluginMarketplaceRepos` | string | '' | Extra plugin marketplace repo URLs. | Later |  |
| `externalThemeMarketplaceRepos` | string | '' | Extra theme marketplace repo URLs. | Later |  |
| `githubAccessToken` | string | '' | GitHub token for marketplace API rate limits. | Later | clear |
| `checkForPluginUpdate` | bool | `true` | Check plugin updates. | Later |  |
| `checkForThemeUpdate` | bool | `true` | Check theme updates. | Later |  |
| `checkForUpdate` | bool | `true` | Check for updates on load. | Later |  |
| `configVersion` | string | (set on write) | Version that last wrote the file; drives upgrade migrations. | MVP |  |
| `dbLocation` | string | (wizard) | Directory of the database (ends with `/`). | MVP |  |
| `dbName` | string | (wizard) | Database file name (`.db` appended) or DB name for MySQL/Postgres. | MVP |  |
| `license` | string | (wizard) | `personal` or `business`; filters which plugins/homepage items are offered. | MVP |  |
| `organizrHash` | string | (wizard) | Install secret (3-30 chars): JWT HMAC key, AES key/IV source for secret values, form-key source, avatar file names. Never changes after install. | MVP | clear (!) |
| `organizrAPI` | string | (wizard) | Global 20-char API key (level 0) accepted in `Token` header or `apikey` query. | MVP | clear |
| `uuid` | string | (wizard) | Install UUID; session cookie is `organizr_token_<uuid>`; Plex client identifier. | MVP |  |
| `deletedConfigItems` | array | (none) | Archive of keys removed by migrations. | Later |  |

## Authentication, login & security

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `authType` | string | `internal` | `internal` \| `both` \| `external` (see auth-and-sso.md §2.1). | MVP |  |
| `authBackend` | string | '' | Backend for `both`/`external`: `ldap`, `plex`, `jellyfin`, `emby_local`, `emby_connect`, `emby_all`, `ftp`. | MVP |  |
| `authBackendHost` | string | '' | LDAP (or FTP) server list, comma separated `ldap(s)://host:port`. | MVP |  |
| `authBackendHostPrefix` | string | '' | Prepended to the login name for the user bind (e.g. `DOMAIN\`, `uid=`). | MVP |  |
| `authBackendHostSuffix` | string | '' | Appended to the login name for the user bind (e.g. `@domain.tld`, `,ou=people,dc=..`). | MVP |  |
| `ldapBindUsername` | string | '' | Service account for directory searches (DN or UPN). | MVP |  |
| `ldapBindPassword` | string | '' | Service account password. | MVP | enc |
| `ldapSSL` | bool | `false` | Use LDAPS. | MVP |  |
| `ldapTLS` | bool | `false` | Use StartTLS. | MVP |  |
| `authBaseDN` | string | '' | LDAP search base DN. | MVP |  |
| `authBackendDomain` | string | '' | Unused. | Later |  |
| `ldapType` | string | `1` | `1` Active Directory, `2` OpenLDAP, `3` FreeIPA. | MVP |  |
| `loginLogo` | string | (upstream asset path – not to be reused) | Login logo path/URL. | Later |  |
| `loginWallpaper` | string | '' | Login background image URL. | Later |  |
| `plexAdmin` | string | '' | Plex owner username/email (always allowed to sign in via Plex). | MVP |  |
| `registrationPassword` | string | '' | Shared secret for self-registration. | Later | enc |
| `hideRegistration` | bool | `false` | Hide the registration form link. | Later |  |
| `lockoutSystem` | bool | `false` | Inactivity lock screen. | Later |  |
| `lockoutTimeout` | string | `60` | Idle minutes before lock. | Later |  |
| `lockoutMaxAuth` | string | `0` | ...to this group id. | Later |  |
| `lockoutMinAuth` | string | `1` | Lock applies from this group id... | Later |  |
| `authDebug` | bool | `false` | Verbose auth logging in UI. | Later |  |
| `minimalLoginScreen` | bool | `false` | Minimal login layout. | Later |  |
| `plexoAuth` | bool | `false` | Allow "Sign in with Plex" (needs `authBackend=plex`). | Later |  |
| `rememberMeDays` | string | `7` | Session length in days when remembered, for OIDC and SSO cookies. | MVP |  |
| `rememberMe` | bool | `true` | Pre-tick "remember me" on the login form. | MVP |  |
| `plexStrictFriends` | bool | `true` | Plex friends must share the server `plexID`. | MVP |  |
| `ignoreTFAIfPlexOAuth` | bool | `false` | Skip 2FA for Plex OAuth sign-ins. | Later |  |
| `localIPFrom` | string | '' | Legacy, unused. | Later |  |
| `localIPTo` | string | '' | Legacy, unused. | Later |  |
| `localIPList` | string | '' | Extra IPv4/CIDR ranges treated as local (comma list). | MVP |  |
| `loginAttempts` | string | `5` | Failed attempts before lockout. | MVP |  |
| `loginLockout` | string | `60000` | Lockout length in ms. | MVP |  |
| `authProxyEnabled` | bool | `false` | Enable header (auth proxy) login. | Later |  |
| `authProxyHeaderName` | string | '' | Header carrying the username. | Later |  |
| `authProxyHeaderNameEmail` | string | '' | Header carrying the email. | Later |  |
| `authProxyWhitelist` | string | '' | IPv4/CIDR of the trusted proxy (peer address). | Later |  |
| `authProxyOverrideLogout` | bool | `false` | Send users to `authProxyLogoutURL` on logout. | Later |  |
| `authProxyLogoutURL` | string | '' | Logout URL for auth-proxy setups. | Later |  |
| `ignoreTFALocal` | bool | `false` | Skip 2FA for local-network clients. | Later |  |
| `wanDomain` | string | '' | Domain that triggers redirect to `localAddress` for local clients. | Later |  |
| `localAddress` | string | '' | Local URL of the portal. | Later |  |
| `enableLocalAddressForward` | bool | `false` | Enable that redirect. | Later |  |
| `traefikAuthEnable` | bool | `false` | Forward-auth denials answer with a redirect to the portal. | MVP |  |
| `traefikDomainOverride` | string | '' | Portal URL used in that redirect. | MVP |  |
| `customForgotPassText` | string | '' | Custom text for the recovery panel. | Later |  |
| `disableRecoverPass` | bool | `false` | Hide password recovery. | Later |  |
| `loginResetUrl` | string | '' | Fork: external password-reset link on the login page (http/https only). | MVP |  |
| `loginResetText` | string | '' | Fork: its label. | MVP |  |
| `loginRegisterUrl` | string | '' | Fork: external registration link (replaces built-in sign-up link). | MVP |  |
| `loginRegisterText` | string | '' | Fork: its label. | MVP |  |
| `loginLinksNewTab` | bool | `true` | Fork: open those links in a new tab. | MVP |  |
| `blacklisted` | string | '' | Comma list of IPs/hostnames blocked from everything. | MVP |  |
| `blacklistedMessage` | string | (text) | HTML shown to blocked IPs. | MVP |  |
| `avatarSyncCronEnabled` | bool | `false` | Fork: scheduled directory photo refresh. | MVP |  |
| `avatarSyncCronSchedule` | string | `30 3 * * *` | Fork: cron expression for it. | MVP |  |
| `syncUserAvatarsFromDirectory` | bool | `true` | Fork: use directory photo when the IdP has none. | MVP |  |
| `matchUserAgents` | bool | `false` | Bind sessions to the User-Agent. | MVP |  |
| `matchUserIP` | bool | `false` | Bind sessions to the client IP (local clients exempt). | MVP |  |
| `bypassLoginForLocal` | bool | `false` | Sign local clients in automatically as `localLoginUserId`. | Later |  |
| `localLoginUserId` | string | `1` | User id used by the local bypass. | Later |  |
| `syncUserAvatars` | bool | `true` | Fork: sync profile pictures from IdP/directory. | MVP |  |
| `syncUserAvatarsOverwrite` | bool | `false` | Fork: synced pictures replace hand-picked ones. | MVP |  |

## OIDC (fork-extended)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `oidcEnabled` | bool | `false` | Master switch for OIDC. | MVP |  |
| `oidcAutoRedirect` | bool | `false` | Login page auto-redirects to the provider. | MVP |  |
| `oidcAutoRedirectProvider` | string | '' | Provider id for auto-redirect. | MVP |  |
| `oidcAutoRedirectLogoutUrl` | string | '' | Custom post-logout URL (present in settings, not used by code). | MVP |  |
| `oidcLoginLayout` | string | `classic` | Fork: `classic` \| `sso_first` \| `sso_only`. | MVP |  |
| `oidcAutoCreateUsers` | bool | `true` | Create unknown users on first OIDC login. | MVP |  |
| `oidcLinkExistingUsers` | bool | `true` | Link to an existing user by email. | MVP |  |
| `oidcDefaultGroupId` | string | `4` | Group id when no mapping matches (string). | MVP |  |
| `oidcGroupClaimName` | string | `groups` | Global group claim name (fallback). | MVP |  |
| `oidcGroupMappings` | string | `{}` | Global JSON map: IdP group (name/id) -> Organizr group id. | MVP |  |
| `oidcGroupMappingMode` | string | `first` | `first` \| `highest_privilege` \| `lowest_privilege`. | MVP |  |
| `oidcUpdateGroupsOnLogin` | bool | `false` | Re-apply mapped group on every login. | MVP |  |
| `oidcEntraEnabled` | bool | `false` | OIDC Entra: Enabled (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraName` | string | `Microsoft` | OIDC Entra: Name (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraTenantId` | string | '' | OIDC Entra: TenantId (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraClientId` | string | '' | OIDC Entra: ClientId (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraClientSecret` | string | '' | OIDC Entra: ClientSecret (see auth-and-sso.md §6.1). | MVP | clear |
| `oidcEntraClientSecretExpires` | string | '' | OIDC Entra: ClientSecretExpires (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraDiscoveryUrl` | string | '' | OIDC Entra: DiscoveryUrl (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraScopes` | string | `openid,profile,email,User.Read` | OIDC Entra: Scopes (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraGroupClaim` | string | '' | OIDC Entra: GroupClaim (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraGroupMappings` | string | '' | OIDC Entra: GroupMappings (see auth-and-sso.md §6.1). | MVP |  |
| `oidcEntraUpdateGroupsOnLogin` | string | `global` | OIDC Entra: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | MVP |  |
| `oidcAuthentikEnabled` | bool | `false` | OIDC Authentik: Enabled (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikName` | string | `Authentik` | OIDC Authentik: Name (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikClientId` | string | '' | OIDC Authentik: ClientId (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikClientSecret` | string | '' | OIDC Authentik: ClientSecret (see auth-and-sso.md §6.1). | Later | clear |
| `oidcAuthentikDiscoveryUrl` | string | '' | OIDC Authentik: DiscoveryUrl (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikScopes` | string | `openid,profile,email,groups` | OIDC Authentik: Scopes (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikGroupClaim` | string | '' | OIDC Authentik: GroupClaim (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikGroupMappings` | string | '' | OIDC Authentik: GroupMappings (see auth-and-sso.md §6.1). | Later |  |
| `oidcAuthentikUpdateGroupsOnLogin` | string | `global` | OIDC Authentik: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakEnabled` | bool | `false` | OIDC Keycloak: Enabled (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakName` | string | `Keycloak` | OIDC Keycloak: Name (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakClientId` | string | '' | OIDC Keycloak: ClientId (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakClientSecret` | string | '' | OIDC Keycloak: ClientSecret (see auth-and-sso.md §6.1). | Later | clear |
| `oidcKeycloakDiscoveryUrl` | string | '' | OIDC Keycloak: DiscoveryUrl (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakScopes` | string | `openid,profile,email` | OIDC Keycloak: Scopes (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakGroupClaim` | string | '' | OIDC Keycloak: GroupClaim (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakGroupMappings` | string | '' | OIDC Keycloak: GroupMappings (see auth-and-sso.md §6.1). | Later |  |
| `oidcKeycloakUpdateGroupsOnLogin` | string | `global` | OIDC Keycloak: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidEnabled` | bool | `false` | OIDC Pocketid: Enabled (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidName` | string | `PocketID` | OIDC Pocketid: Name (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidClientId` | string | '' | OIDC Pocketid: ClientId (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidClientSecret` | string | '' | OIDC Pocketid: ClientSecret (see auth-and-sso.md §6.1). | Later | clear |
| `oidcPocketidDiscoveryUrl` | string | '' | OIDC Pocketid: DiscoveryUrl (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidScopes` | string | `openid,profile,email` | OIDC Pocketid: Scopes (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidGroupClaim` | string | '' | OIDC Pocketid: GroupClaim (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidGroupMappings` | string | '' | OIDC Pocketid: GroupMappings (see auth-and-sso.md §6.1). | Later |  |
| `oidcPocketidUpdateGroupsOnLogin` | string | `global` | OIDC Pocketid: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelEnabled` | bool | `false` | OIDC Zitadel: Enabled (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelName` | string | `Zitadel` | OIDC Zitadel: Name (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelClientId` | string | '' | OIDC Zitadel: ClientId (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelClientSecret` | string | '' | OIDC Zitadel: ClientSecret (see auth-and-sso.md §6.1). | Later | clear |
| `oidcZitadelDiscoveryUrl` | string | '' | OIDC Zitadel: DiscoveryUrl (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelScopes` | string | `openid,profile,email,urn:zitadel:iam:org:project:roles` | OIDC Zitadel: Scopes (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelGroupClaim` | string | `urn:zitadel:iam:org:project:roles` | OIDC Zitadel: GroupClaim (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelGroupMappings` | string | '' | OIDC Zitadel: GroupMappings (see auth-and-sso.md §6.1). | Later |  |
| `oidcZitadelUpdateGroupsOnLogin` | string | `global` | OIDC Zitadel: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyEnabled` | bool | `false` | OIDC Synology: Enabled (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyName` | string | `Synology` | OIDC Synology: Name (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyClientId` | string | '' | OIDC Synology: ClientId (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyClientSecret` | string | '' | OIDC Synology: ClientSecret (see auth-and-sso.md §6.1). | Later | clear |
| `oidcSynologyDiscoveryUrl` | string | '' | OIDC Synology: DiscoveryUrl (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyScopes` | string | `openid,email,groups` | OIDC Synology: Scopes (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyGroupClaim` | string | '' | OIDC Synology: GroupClaim (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyGroupMappings` | string | '' | OIDC Synology: GroupMappings (see auth-and-sso.md §6.1). | Later |  |
| `oidcSynologyUpdateGroupsOnLogin` | string | `global` | OIDC Synology: UpdateGroupsOnLogin (see auth-and-sso.md §6.1). | Later |  |

## SSO to downstream apps

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `jellyfinSSOURL` | string | '' | Public Jellyfin URL written into `jellyfin_credentials`. | MVP |  |
| `ombiFallbackUser` | string | '' | ombi fallback account (used when the user's own SSO fails). | Later |  |
| `ombiFallbackPassword` | string | '' | ombi fallback password. | Later | enc |
| `overseerrFallbackUser` | string | '' | overseerr fallback account (used when the user's own SSO fails). | MVP |  |
| `overseerrFallbackPassword` | string | '' | overseerr fallback password. | MVP | enc |
| `petioURL` | string | '' | petio base URL. | Later |  |
| `petioToken` | string | '' | petio API key/token. | Later | clear |
| `petioFallbackUser` | string | '' | petio fallback account (used when the user's own SSO fails). | Later |  |
| `petioFallbackPassword` | string | '' | petio fallback password. | Later | enc |
| `ssoPlex` | bool | `false` | Set `mpt` cookie with the Plex token at sign-in. | MVP |  |
| `ssoOmbi` | bool | `false` | Ombi SSO (`Auth`). | Later |  |
| `ssoTautulli` | bool | `false` | Tautulli SSO. | Later |  |
| `ssoTautulliAuth` | string | `4` | Max group id for Tautulli SSO. | Later |  |
| `ssoJellyfin` | bool | `false` | Jellyfin SSO (cookies `jellyfin_credentials`, `user-*`). | MVP |  |
| `jellyfinOIDCQuickConnect` | bool | `true` | Fork: sign OIDC users into Jellyfin/Seerr via Quick Connect. | MVP |  |
| `overseerrAuthType` | string | `auto` | Fork: `auto` \| `local` \| `jellyfin` (how SSO signs into Seerr). | MVP |  |
| `ssoOverseerr` | bool | `false` | Overseerr/Seerr SSO (`connect.sid`). | MVP |  |
| `ssoPetio` | bool | `false` | Petio SSO. | Later |  |
| `ssoKomga` | bool | `false` | Komga SSO. | Later |  |
| `ssoKomgaAuth` | string | `4` | Max group id for Komga SSO. | Later |  |
| `komgaURL` | string | '' | komga base URL. | Later |  |
| `komgaFallbackUser` | string | '' | komga fallback account (used when the user's own SSO fails). | Later |  |
| `komgaFallbackPassword` | string | '' | komga fallback password. | Later | enc |
| `komgaSSOMasterPassword` | string | '' | Password used for token-only (OAuth) logins into Komga. | Later | enc |
| `jellyfinPluginRepository` | string | `joshlove007 manifest URL` | Fork: Jellyfin plugin repository manifest used by the one-click install. | MVP |  |

## Appearance & navigation

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `logo` | string | (upstream asset path – not to be reused) | Header logo path/URL. | Later |  |
| `title` | string | (product name) | Portal name (browser title, header). | MVP |  |
| `useLogo` | bool | `false` | Show logo instead of title in header. | Later |  |
| `useLogoLogin` | bool | `false` | Show logo on login page. | Later |  |
| `headerColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `headerTextColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `sidebarColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `sidebarTextColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `accentColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `accentTextColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `buttonColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `buttonTextColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `buttonHoverColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `buttonTextHoverColor` | string | '' | UI colour override (CSS colour, empty = theme default). | Later |  |
| `alternateHomepageHeaders` | bool | `false` | Alternative header style for homepage items. | Later |  |
| `lockScreen` | bool | `false` | Legacy lock-screen flag. | Later |  |
| `theme` | string | `Organizr` | Theme name. | Later |  |
| `style` | string | `dark` | `dark` \| `light` \| ... base style. | Later |  |
| `customCss` | string | '' | Extra CSS. | Later |  |
| `customThemeCss` | string | '' | Theme CSS override. | Later |  |
| `favIcon` | string | '' | Custom favicon HTML. | Later |  |
| `notificationBackbone` | string | `izi` | Toast library. | Later |  |
| `notificationPosition` | string | `br` | Toast position code. | Later |  |
| `customJava` | string | '' | Extra JavaScript. | Later |  |
| `customThemeJava` | string | '' | Theme JS. | Later |  |
| `unsortedTabs` | string | `top` | Where uncategorised tabs go: `top` \| `bottom`. | MVP |  |
| `debugAreaAuth` | string | `1` | Max group id for the debug area. | Later |  |
| `sandbox` | string | `allow-presentation,allow-forms,allow-same-origin,allow-pointer-lock,allow-scripts,allow-popups,allow-modals,allow-top-navigation,allow-downloads,allow-orientation-lock,allow-popups-to-escape-sandbox,allow-top-navigation-by-user-activation` | iframe `sandbox` tokens for iframe tabs. | MVP |  |
| `iframeAllow` | string | `fullscreen,autoplay,clipboard-read,clipboard-write,camera,microphone,speaker-selection,display-capture,web-share,encrypted-media,picture-in-picture` | iframe `allow` permissions for iframe tabs. | MVP |  |
| `description` | string | (text) | HTML meta description. | Later |  |
| `debugErrors` | bool | `false` | Show PHP errors in UI. | Later |  |
| `gaTrackingID` | string | '' | Google Analytics id. | Later |  |
| `performanceDisableIconDropdown` | bool | `false` | Disable icon picker (performance). | Later |  |
| `performanceDisableImageDropdown` | bool | `false` | Disable image picker (performance). | Later |  |
| `githubMenuLink` | bool | `true` | Show this user-menu link. | Later |  |
| `organizrSupportMenuLink` | bool | `true` | Show this user-menu link. | Later |  |
| `organizrDocsMenuLink` | bool | `true` | Show this user-menu link. | Later |  |
| `organizrSignoutMenuLink` | bool | `true` | Show this user-menu link. | Later |  |
| `organizrFeatureRequestLink` | bool | `true` | Show this user-menu link. | Later |  |
| `expandCategoriesByDefault` | bool | `false` | Expand menu categories on load. | MVP |  |
| `autoCollapseCategories` | bool | `false` | Collapse other categories when one opens. | MVP |  |
| `autoExpandNavBar` | bool | `true` | Expand nav bar on hover. | MVP |  |
| `defaultSettingsTab` | string | `5` | Settings tab opened first. | Later |  |
| `easterEggs` | bool | `true` | Easter eggs. | Later |  |
| `allowCollapsableSideMenu` | bool | `false` | Allow collapsing the side menu. | Later |  |
| `sideMenuCollapsed` | bool | `false` | Start collapsed. | Later |  |
| `collapseSideMenuOnClick` | bool | `false` | Collapse after choosing a tab. | Later |  |
| `useRandomMediaImage` | bool | `false` | Use random media art as login wallpaper. | Later |  |
| `disableHomepageModals` | bool | `false` | Do not open detail pop-ups on homepage items. | Later |  |
| `customErrorMessage` | string | '' | Extra text on the error page. | Later |  |

## Logging, cron, backup

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `logLevel` | string | `INFO` | Minimum log level. | Later |  |
| `maxLogFiles` | string | `7` | Rotated log files kept. | Later |  |
| `logLiveUpdateRefresh` | string | `5000` | Log viewer refresh (ms). | Later |  |
| `logPageSize` | string | `50` | Log viewer page size. | Later |  |
| `includeDatabaseQueriesInDebug` | bool | `false` | Log SQL at debug level. | Later |  |
| `autoUpdateCronEnabled` | bool | `false` | Scheduled self-update. | Later |  |
| `autoUpdateCronSchedule` | string | `@weekly` | Cron for it. | Later |  |
| `autoBackupCronEnabled` | bool | `false` | Scheduled backup. | Later |  |
| `autoBackupCronSchedule` | string | `@weekly` | Cron for it. | Later |  |
| `keepBackupsCountCron` | string | `20` | Backups kept. | Later |  |
| `backupLocation` | string | '' | Backup directory (default `<dbLocation>backups/`). | Later |  |
| `sendLogsToSlack` | bool | `false` | Also send logs to Slack/Discord webhook. | Later |  |
| `slackLogLevel` | string | `WARNING` | Minimum level for Slack. | Later |  |
| `slackLogWebhook` | string | '' | Slack/Discord webhook URL. | Later | clear |
| `slackLogWebHookChannel` | string | '' | Slack channel. | Later |  |
| `socksDebug` | bool | `false` | Log socks proxy traffic. | Later |  |
| `maxSocksDebugSize` | int | `100` | Max rows in socks debug log. | Later |  |
| `logLocation` | string | '' (-> <dbLocation>logs/) | Log directory. | Later |  |

## Tab status ping

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `pingAuth` | string | `1` | Max group id that sees tab up/down status. | Later |  |
| `pingAuthMessage` | string | `1` | Max group id that gets status messages/sounds. | Later |  |
| `adminPingRefresh` | string | `60000` | Ping interval for admins (ms). | Later |  |
| `otherPingRefresh` | string | `600000` | Ping interval for others (ms). | Later |  |
| `pingOfflineSound` | string | (upstream asset path – not to be reused) | Sound for down. | Later |  |
| `pingOnlineSound` | string | (upstream asset path – not to be reused) | Sound for up. | Later |  |
| `pingMs` | bool | `false` | Show latency. | Later |  |
| `pingAuthMs` | string | `1` | Max group id that sees latency. | Later |  |
| `statusSounds` | bool | `false` | Play sounds on status change. | Later |  |

## Homepage: layout & shared

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageCustomHTML01Enabled` | bool | `false` | Show custom HTML block 01. | Later |  |
| `homepageCustomHTML01Auth` | string | `1` | Max group id for custom HTML block 01. | Later |  |
| `customHTML01` | string | '' | HTML of custom block 01. | Later |  |
| `homepageCustomHTML02Enabled` | bool | `false` | Show custom HTML block 02. | Later |  |
| `homepageCustomHTML02Auth` | string | `1` | Max group id for custom HTML block 02. | Later |  |
| `customHTML02` | string | '' | HTML of custom block 02. | Later |  |
| `homepageCustomHTML03Enabled` | bool | `false` | Show custom HTML block 03. | Later |  |
| `homepageCustomHTML03Auth` | string | `1` | Max group id for custom HTML block 03. | Later |  |
| `customHTML03` | string | '' | HTML of custom block 03. | Later |  |
| `homepageCustomHTML04Enabled` | bool | `false` | Show custom HTML block 04. | Later |  |
| `homepageCustomHTML04Auth` | string | `1` | Max group id for custom HTML block 04. | Later |  |
| `customHTML04` | string | '' | HTML of custom block 04. | Later |  |
| `homepageCustomHTML05Enabled` | bool | `false` | Show custom HTML block 05. | Later |  |
| `homepageCustomHTML05Auth` | string | `1` | Max group id for custom HTML block 05. | Later |  |
| `customHTML05` | string | '' | HTML of custom block 05. | Later |  |
| `homepageCustomHTML06Enabled` | bool | `false` | Show custom HTML block 06. | Later |  |
| `homepageCustomHTML06Auth` | string | `1` | Max group id for custom HTML block 06. | Later |  |
| `customHTML06` | string | '' | HTML of custom block 06. | Later |  |
| `homepageCustomHTML07Enabled` | bool | `false` | Show custom HTML block 07. | Later |  |
| `homepageCustomHTML07Auth` | string | `1` | Max group id for custom HTML block 07. | Later |  |
| `customHTML07` | string | '' | HTML of custom block 07. | Later |  |
| `homepageCustomHTML08Enabled` | bool | `false` | Show custom HTML block 08. | Later |  |
| `homepageCustomHTML08Auth` | string | `1` | Max group id for custom HTML block 08. | Later |  |
| `customHTML08` | string | '' | HTML of custom block 08. | Later |  |
| `homepageOrdercustomhtml01` | string | `1` | Homepage position of `customhtml01` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml02` | string | `2` | Homepage position of `customhtml02` (lower = higher). | MVP |  |
| `homepageOrdertransmission` | string | `3` | Homepage position of `transmission` (lower = higher). | MVP |  |
| `homepageOrderqBittorrent` | string | `4` | Homepage position of `qBittorrent` (lower = higher). | MVP |  |
| `homepageOrderdeluge` | string | `5` | Homepage position of `deluge` (lower = higher). | MVP |  |
| `homepageOrdernzbget` | string | `6` | Homepage position of `nzbget` (lower = higher). | MVP |  |
| `homepageOrdersabnzbd` | string | `7` | Homepage position of `sabnzbd` (lower = higher). | MVP |  |
| `homepageOrderplexnowplaying` | string | `8` | Homepage position of `plexnowplaying` (lower = higher). | MVP |  |
| `homepageOrderplexrecent` | string | `9` | Homepage position of `plexrecent` (lower = higher). | MVP |  |
| `homepageOrderplexplaylist` | string | `10` | Homepage position of `plexplaylist` (lower = higher). | MVP |  |
| `homepageOrderembynowplaying` | string | `11` | Homepage position of `embynowplaying` (lower = higher). | MVP |  |
| `homepageOrderembyrecent` | string | `12` | Homepage position of `embyrecent` (lower = higher). | MVP |  |
| `homepageOrderombi` | string | `13` | Homepage position of `ombi` (lower = higher). | MVP |  |
| `homepageOrdercalendar` | string | `14` | Homepage position of `calendar` (lower = higher). | MVP |  |
| `homepageOrderrTorrent` | string | `15` | Homepage position of `rTorrent` (lower = higher). | MVP |  |
| `homepageOrderdownloader` | string | `16` | Homepage position of `downloader` (lower = higher). | MVP |  |
| `homepageOrderhealthchecks` | string | `17` | Homepage position of `healthchecks` (lower = higher). | MVP |  |
| `homepageOrderjdownloader` | string | `18` | Homepage position of `jdownloader` (lower = higher). | MVP |  |
| `homepageOrderunifi` | string | `19` | Homepage position of `unifi` (lower = higher). | MVP |  |
| `homepageOrderPihole` | string | `20` | Homepage position of `Pihole` (lower = higher). | MVP |  |
| `homepageOrdertautulli` | string | `21` | Homepage position of `tautulli` (lower = higher). | MVP |  |
| `homepageOrderMonitorr` | string | `22` | Homepage position of `Monitorr` (lower = higher). | MVP |  |
| `homepageOrderWeatherAndAir` | string | `23` | Homepage position of `WeatherAndAir` (lower = higher). | MVP |  |
| `homepageOrderSpeedtest` | string | `24` | Homepage position of `Speedtest` (lower = higher). | MVP |  |
| `homepageOrderNetdata` | string | `25` | Homepage position of `Netdata` (lower = higher). | MVP |  |
| `homepageOrderSonarrQueue` | string | `26` | Homepage position of `SonarrQueue` (lower = higher). | MVP |  |
| `homepageOrderRadarrQueue` | string | `27` | Homepage position of `RadarrQueue` (lower = higher). | MVP |  |
| `homepageOrderOctoprint` | string | `28` | Homepage position of `Octoprint` (lower = higher). | MVP |  |
| `homepageOrderjellyfinnowplaying` | string | `29` | Homepage position of `jellyfinnowplaying` (lower = higher). | MVP |  |
| `homepageOrderjellyfinrecent` | string | `30` | Homepage position of `jellyfinrecent` (lower = higher). | MVP |  |
| `homepageOrderJackett` | string | `31` | Homepage position of `Jackett` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml03` | string | `32` | Homepage position of `customhtml03` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml04` | string | `33` | Homepage position of `customhtml04` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml05` | string | `34` | Homepage position of `customhtml05` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml06` | string | `35` | Homepage position of `customhtml06` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml07` | string | `36` | Homepage position of `customhtml07` (lower = higher). | MVP |  |
| `homepageOrdercustomhtml08` | string | `37` | Homepage position of `customhtml08` (lower = higher). | MVP |  |
| `homepageOrderuTorrent` | string | `38` | Homepage position of `uTorrent` (lower = higher). | MVP |  |
| `homepageOrderoverseerr` | string | `39` | Homepage position of `overseerr` (lower = higher). | MVP |  |
| `homepageOrderBookmarks` | string | `40` | Homepage position of `Bookmarks` (lower = higher). | MVP |  |
| `homepageOrderDonate` | string | `41` | Homepage position of `Donate` (lower = higher). | MVP |  |
| `homepageOrderAdguard` | string | `42` | Homepage position of `Adguard` (lower = higher). | MVP |  |
| `homepageOrderProwlarr` | string | `43` | Homepage position of `Prowlarr` (lower = higher). | MVP |  |
| `homepageOrderUptimeKuma` | string | `44` | Homepage position of `UptimeKuma` (lower = higher). | MVP |  |
| `homepageOrderPromPage` | string | `45` | Homepage position of `PromPage` (lower = higher). | MVP |  |
| `homepageOrderEmbyLiveTVTracker` | string | `46` | Homepage position of `EmbyLiveTVTracker` (lower = higher). | MVP |  |
| `homepageOrderUserWatchStats` | string | `47` | Homepage position of `UserWatchStats` (lower = higher). | MVP |  |
| `homepageOrderJellyStat` | string | `48` | Homepage position of `JellyStat` (lower = higher). | MVP |  |
| `homepageShowStreamNames` | bool | `false` | Show stream user names and IPs. | MVP |  |
| `homepageShowStreamNamesAuth` | string | `1` | Max group id for names+IPs. | MVP |  |
| `homepageShowStreamNamesWithoutIp` | bool | `false` | Show stream user names without IPs. | MVP |  |
| `homepageShowStreamNamesWithoutIpAuth` | string | `1` | Max group id for names only. | MVP |  |
| `homepageUseCustomStreamNames` | bool | `false` | Use Tautulli friendly names for stream users. | MVP |  |
| `homepageCustomStreamNames` | string | '' | JSON map Plex username -> Tautulli friendly name (auto-maintained). | MVP |  |
| `homepageStreamRefresh` | string | `60000` | Now-playing refresh (ms). | MVP |  |
| `homepageRecentRefresh` | string | `60000` | Recently-added refresh (ms). | MVP |  |
| `homepageDownloadRefresh` | string | `60000` | Default downloader refresh (ms). | Later |  |
| `homepageRecentLimit` | string | `50` | Max recently-added items per media type. | MVP |  |
| `mediaSearch` | bool | `false` | Enable media search box. | Later |  |
| `mediaSearchType` | string | '' | Server used for search (`plex`...). | Later |  |
| `mediaSearchAuth` | string | `1` | Max group id for media search. | Later |  |
| `cacheImageSize` | string | `2` | Multiplier for cached artwork size. | MVP |  |
| `selfSignedCert` | string | '' | Legacy. | Later |  |
| `youtubeAPI` | string | '' | YouTube Data API key (trailers). | Later | clear |
| `defaultRequestService` | string | `ombi` | `ombi` or `overseerr` for request buttons. | Later |  |

## Homepage: Plex

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `plexURL` | string | '' | Plex Media Server URL. | MVP |  |
| `plexTabURL` | string | '' | Public Plex Web URL for deep links. | MVP |  |
| `plexToken` | string | '' | Plex token of the server owner (homepage, friends checks). | MVP | clear |
| `plexTabName` | string | '' | Name of the portal tab that shows Plex (deep links open in it). | MVP |  |
| `plexDisableCertCheck` | bool | `false` | Skip TLS verification for plex. | MVP |  |
| `plexUseCustomCertificate` | bool | `false` | Verify plex TLS with the uploaded CA. | MVP |  |
| `plexID` | string | '' | Plex server machine identifier (40 hex). | MVP | clear |
| `homepagePlexEnabled` | bool | `false` | Enable homepage item/sub-feature `Plex`. | MVP |  |
| `homepagePlexAuth` | string | `1` | Max group id allowed to see `Plex`. | MVP |  |
| `homepagePlexStreams` | bool | `false` | `PlexStreams` display option. | MVP |  |
| `homepagePlexStreamsAuth` | string | `1` | Max group id allowed to see `PlexStreams`. | MVP |  |
| `homepagePlexStreamsExclude` | string | '' | `PlexStreamsExclude` display option. | MVP |  |
| `homepagePlexRecent` | bool | `false` | `PlexRecent` display option. | MVP |  |
| `homepagePlexRecentExclude` | string | '' | `PlexRecentExclude` display option. | MVP |  |
| `homepagePlexRecentAuth` | string | `1` | Max group id allowed to see `PlexRecent`. | MVP |  |
| `homepagePlexPlaylist` | bool | `false` | `PlexPlaylist` display option. | MVP |  |
| `homepagePlexPlaylistAuth` | string | `1` | Max group id allowed to see `PlexPlaylist`. | MVP |  |
| `homepagePlexSearchExclude` | string | '' | `PlexSearchExclude` display option. | MVP |  |
| `homepagePlexRecentlyAddedMethod` | string | `legacy` | Legacy switch for recently-added query method. | MVP |  |

## Homepage: Bookmarks

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageBookmarksAuth` | string | `1` | Max group id allowed to see `Bookmarks`. | MVP |  |
| `homepageBookmarksEnabled` | bool | `false` | Enable homepage item/sub-feature `Bookmarks`. | MVP |  |
| `homepageBookmarksRefresh` | string | `3600000` | `Bookmarks` refresh interval (ms; some items use seconds/minutes – see homepage.md). | MVP |  |
| `BOOKMARK-enabled` | bool | `false` | Enable the Bookmarks plugin (tables + routes). | MVP |  |
| `homepageBookmarksHeader` | string | (not in defaults) | Widget title (not in defaults). | MVP |  |
| `homepageBookmarksHeaderToggle` | bool | (not in defaults) | Show title (not in defaults). | MVP |  |

## Homepage: Speedtest

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageSpeedtestEnabled` | bool | `false` | Enable homepage item/sub-feature `Speedtest`. | MVP |  |
| `homepageSpeedtestAuth` | string | `1` | Max group id allowed to see `Speedtest`. | MVP |  |
| `homepageSpeedtestRefresh` | string | `1800000` | `Speedtest` refresh interval (ms; some items use seconds/minutes – see homepage.md). | MVP |  |
| `speedtestURL` | string | '' | Speedtest-Tracker base URL. | MVP |  |
| `speedtestHeaderToggle` | bool | `true` | Show the title. | MVP |  |
| `speedtestHeader` | string | `Speedtest` | Widget title. | MVP |  |
| `speedtestDisableCertCheck` | bool | `false` | Skip TLS verification for speedtest. | MVP |  |
| `speedtestUseCustomCertificate` | bool | `false` | Verify speedtest TLS with the uploaded CA. | MVP |  |
| `SPEEDTEST-enabled` | bool | `false` | Enable the SpeedTest plugin. | MVP |  |
| `SPEEDTEST-Auth-include` | string | `1` | Max group id that sees the speed test menu entry. | MVP |  |
| `SPEEDTEST-option2-include` | string | '' | Unused. | MVP |  |

## Homepage: UniFi

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `unifiURL` | string | '' | UniFi controller / UniFi OS URL. | MVP |  |
| `unifiUsername` | string | '' | UniFi local account (case-sensitive). | MVP |  |
| `unifiPassword` | string | '' | UniFi password. | MVP | enc |
| `unifiSiteName` | string | '' | Site *name* (classic controller only; UniFi OS uses `default`). | MVP |  |
| `unifiCookie` | string | '' | Legacy, unused. | MVP | clear |
| `unifiUseCustomCertificate` | bool | `false` | Verify unifi TLS with the uploaded CA. | MVP |  |
| `unifiDisableCertCheck` | bool | `true` | Skip TLS verification for unifi. | MVP |  |
| `homepageUnifiEnabled` | bool | `false` | Enable homepage item/sub-feature `Unifi`. | MVP |  |
| `homepageUnifiAuth` | string | `1` | Max group id allowed to see `Unifi`. | MVP |  |
| `homepageUnifiRefresh` | string | `600000` | `Unifi` refresh interval (ms; some items use seconds/minutes – see homepage.md). | MVP |  |

## Homepage: qBittorrent

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `qBittorrentURL` | string | '' | qBittorrent Web UI URL. | MVP |  |
| `qBittorrentUsername` | string | '' | Web UI user. | MVP |  |
| `qBittorrentPassword` | string | '' | Web UI password. | MVP | enc |
| `qBittorrentHideSeeding` | bool | `false` | Hide seeding torrents (qBittorrent). | MVP |  |
| `qBittorrentHideCompleted` | bool | `false` | Hide completed items (qBittorrent). | MVP |  |
| `qBittorrentSortOrder` | string | `eta` | Sort field passed to qBittorrent (`eta`, `name`, `progress`, ...). | MVP |  |
| `qBittorrentReverseSorting` | bool | `false` | Reverse sort. | MVP |  |
| `qBittorrentCombine` | bool | `false` | Merge qBittorrent into the combined downloader widget. | MVP |  |
| `qBittorrentApiVersion` | string | `1` | `1` (legacy endpoints) or `2` (`/api/v2/...`). | MVP |  |
| `qBittorrentDisableCertCheck` | bool | `false` | Skip TLS verification for qBittorrent. | MVP |  |
| `qBittorrentUseCustomCertificate` | bool | `false` | Verify qBittorrent TLS with the uploaded CA. | MVP |  |
| `qBittorrentRefresh` | string | `60000` | qBittorrent refresh interval (ms). | MVP |  |
| `qBittorrentSocksEnabled` | bool | `false` | Expose qBittorrent API via `/api/v2/socks/...`. | MVP |  |
| `qBittorrentSocksAuth` | string | `999` | Max group id for the qBittorrent socks proxy. | MVP |  |
| `homepageqBittorrentEnabled` | bool | `false` | Enable homepage item/sub-feature `qBittorrent`. | MVP |  |
| `homepageqBittorrentAuth` | string | `1` | Max group id allowed to see `qBittorrent`. | MVP |  |

## Homepage: Jellyfin / Emby / JellyStat / user stats

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `embyTabURL` | string | '' | embyTab base URL. | Later |  |
| `embyTabName` | string | '' | Portal tab name for emby. | Later |  |
| `embyURL` | string | '' | Emby URL. | Later |  |
| `embyToken` | string | '' | Emby API key. | Later | clear |
| `embyDisableCertCheck` | bool | `false` | Skip TLS verification for emby. | Later |  |
| `embyUseCustomCertificate` | bool | `false` | Verify emby TLS with the uploaded CA. | Later |  |
| `jellyfinTabName` | string | '' | Portal tab name for jellyfin. | Later |  |
| `jellyfinURL` | string | '' | Jellyfin API base URL (server-reachable). Shared with Jellyfin homepage and backend. | MVP |  |
| `jellyfinToken` | string | '' | Jellyfin API key (Quick Connect approval, plugin install, homepage). | MVP | clear |
| `jellyfinUseCustomCertificate` | bool | `false` | Verify jellyfin TLS with the uploaded CA. | MVP |  |
| `jellyfinDisableCertCheck` | bool | `false` | Skip TLS verification for jellyfin. | MVP |  |
| `homepageEmbyEnabled` | bool | `false` | Enable homepage item/sub-feature `Emby`. | Later |  |
| `homepageEmbyAuth` | string | `1` | Max group id allowed to see `Emby`. | Later |  |
| `homepageJellyfinEnabled` | bool | `false` | Enable homepage item/sub-feature `Jellyfin`. | Later |  |
| `homepageJellyfinAuth` | string | `1` | Max group id allowed to see `Jellyfin`. | Later |  |
| `homepageJellyfinInstead` | bool | `false` | Use Jellyfin instead of Emby for shared media widgets. | Later |  |
| `homepageEmbyLiveTVTrackerEnabled` | bool | `false` | Enable homepage item/sub-feature `EmbyLiveTVTracker`. | Later |  |
| `homepageEmbyLiveTVTrackerAuth` | string | `1` | Max group id allowed to see `EmbyLiveTVTracker`. | Later |  |
| `homepageEmbyLiveTVTrackerRefresh` | string | `5` | `EmbyLiveTVTracker` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageEmbyLiveTVTrackerDaysShown` | string | `7` | `EmbyLiveTVTrackerDaysShown` display option. | Later |  |
| `homepageEmbyLiveTVTrackerCompactView` | bool | `false` | `EmbyLiveTVTrackerCompactView` display option. | Later |  |
| `homepageEmbyLiveTVTrackerShowDuration` | bool | `true` | `EmbyLiveTVTrackerShowDuration` display option. | Later |  |
| `homepageEmbyLiveTVTrackerShowSeriesInfo` | bool | `true` | `EmbyLiveTVTrackerShowSeriesInfo` display option. | Later |  |
| `homepageEmbyLiveTVTrackerShowUserInfo` | bool | `false` | `EmbyLiveTVTrackerShowUserInfo` display option. | Later |  |
| `homepageEmbyLiveTVTrackerMaxItems` | string | `10` | `EmbyLiveTVTrackerMaxItems` display option. | Later |  |
| `homepageEmbyLiveTVTrackerShowCompleted` | bool | `true` | `EmbyLiveTVTrackerShowCompleted` display option. | Later |  |
| `homepageEmbyLiveTVTrackerMaxCompletedItems` | string | `5` | `EmbyLiveTVTrackerMaxCompletedItems` display option. | Later |  |
| `homepageUserWatchStatsEnabled` | bool | `false` | Enable homepage item/sub-feature `UserWatchStats`. | Later |  |
| `homepageUserWatchStatsAuth` | string | `1` | Max group id allowed to see `UserWatchStats`. | Later |  |
| `homepageUserWatchStatsRefresh` | string | `30` | `UserWatchStats` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageUserWatchStatsService` | string | `plex` | `UserWatchStatsService` display option. | Later |  |
| `homepageUserWatchStatsURL` | string | '' | `UserWatchStatsURL` display option. | Later |  |
| `homepageUserWatchStatsToken` | string | '' | `UserWatchStatsToken` display option. | Later | clear |
| `homepageUserWatchStatsDisableCertCheck` | bool | `false` | `UserWatchStatsDisableCertCheck` display option. | Later |  |
| `homepageUserWatchStatsUseCustomCertificate` | bool | `false` | `UserWatchStatsUseCustomCertificate` display option. | Later |  |
| `homepageUserWatchStatsDays` | string | `30` | `UserWatchStatsDays` display option. | Later |  |
| `homepageUserWatchStatsCompactView` | bool | `false` | `UserWatchStatsCompactView` display option. | Later |  |
| `homepageUserWatchStatsShowTopUsers` | bool | `true` | `UserWatchStatsShowTopUsers` display option. | Later |  |
| `homepageUserWatchStatsShowMostWatched` | bool | `true` | `UserWatchStatsShowMostWatched` display option. | Later |  |
| `homepageUserWatchStatsShowRecentActivity` | bool | `true` | `UserWatchStatsShowRecentActivity` display option. | Later |  |
| `homepageUserWatchStatsMaxItems` | string | `10` | `UserWatchStatsMaxItems` display option. | Later |  |
| `homepageUserWatchStatsHeader` | string | `User Watch Statistics` | `UserWatchStatsHeader` display option. | Later |  |
| `homepageUserWatchStatsHeaderToggle` | bool | `true` | `UserWatchStatsHeaderToggle` display option. | Later |  |
| `homepageJellyStatEnabled` | bool | `false` | Enable homepage item/sub-feature `JellyStat`. | Later |  |
| `homepageJellyStatAuth` | string | `1` | Max group id allowed to see `JellyStat`. | Later |  |
| `homepageJellyStatDisplayMode` | string | `native` | `JellyStatDisplayMode` display option. | Later |  |
| `jellyStatURL` | string | '' | jellyStat base URL. | Later |  |
| `jellyStatInternalURL` | string | '' | jellyStatInternal base URL. | Later |  |
| `jellyStatApikey` | string | '' | jellyStat API key/token. | Later | clear |
| `jellyStatDisableCertCheck` | bool | `false` | Skip TLS verification for jellyStat. | Later |  |
| `jellyStatUseCustomCertificate` | bool | `false` | Verify jellyStat TLS with the uploaded CA. | Later |  |
| `homepageJellyStatRefresh` | string | `5` | `JellyStat` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageJellyStatDays` | string | `30` | `JellyStatDays` display option. | Later |  |
| `homepageJellyStatShowLibraries` | bool | `true` | `JellyStatShowLibraries` display option. | Later |  |
| `homepageJellyStatShowUsers` | bool | `true` | `JellyStatShowUsers` display option. | Later |  |
| `homepageJellyStatShowMostWatched` | bool | `true` | `JellyStatShowMostWatched` display option. | Later |  |
| `homepageJellyStatShowRecentActivity` | bool | `true` | `JellyStatShowRecentActivity` display option. | Later |  |
| `homepageJellyStatMaxItems` | string | `10` | `JellyStatMaxItems` display option. | Later |  |
| `homepageJellyStatShowMostWatchedMovies` | bool | `true` | `JellyStatShowMostWatchedMovies` display option. | Later |  |
| `homepageJellyStatShowMostWatchedShows` | bool | `true` | `JellyStatShowMostWatchedShows` display option. | Later |  |
| `homepageJellyStatShowMostListenedMusic` | bool | `true` | `JellyStatShowMostListenedMusic` display option. | Later |  |
| `homepageJellyStatMostWatchedCount` | string | `10` | `JellyStatMostWatchedCount` display option. | Later |  |
| `homepageJellyStatIframeHeight` | string | `800` | `JellyStatIframeHeight` display option. | Later |  |
| `homepageJellyStatIframeScrolling` | bool | `true` | `JellyStatIframeScrolling` display option. | Later |  |
| `homepageEmbyStreams` | bool | `false` | `EmbyStreams` display option. | Later |  |
| `homepageEmbyStreamsAuth` | string | `1` | Max group id allowed to see `EmbyStreams`. | Later |  |
| `homepageEmbyRecent` | bool | `false` | `EmbyRecent` display option. | Later |  |
| `homepageEmbyRecentAuth` | string | `1` | Max group id allowed to see `EmbyRecent`. | Later |  |
| `homepageEmbyLink` | string | ` http://app.emby.media/#!/item/item.html?id={id}&serverId...` | Deep-link template for Emby items (`{id}`, `{serverId}`). | Later |  |
| `homepageJellyfinStreams` | bool | `false` | `JellyfinStreams` display option. | Later |  |
| `homepageJellyStreamsAuth` | string | `1` | Max group id allowed to see `JellyStreams`. | Later |  |
| `homepageJellyfinRecent` | bool | `false` | `JellyfinRecent` display option. | Later |  |
| `homepageJellyfinRecentAuth` | string | `1` | Max group id allowed to see `JellyfinRecent`. | Later |  |
| `homepageJellyfinLink` | string | `http://hostname:port/jellyfin/web/index.html#!/details?id...` | Deep-link template for Jellyfin items. | Later |  |
| `homepageEmbyLiveTVTrackerDebug` | bool | `false` | Verbose logging for the Emby Live TV item. | Later |  |
| `jellyfinTabURL` | string | '' | Public Jellyfin URL used by JellyStat links (not in defaults). | Later |  |

## Homepage: requests (Ombi / Overseerr)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `ombiURL` | string | '' | ombi base URL. | Later |  |
| `ombiToken` | string | '' | ombi API key/token. | Later | clear |
| `ombiAlias` | bool | `false` | Show Ombi user alias instead of username. | Later |  |
| `ombiDisableCertCheck` | bool | `false` | Skip TLS verification for ombi. | Later |  |
| `ombiUseCustomCertificate` | bool | `false` | Verify ombi TLS with the uploaded CA. | Later |  |
| `overseerrURL` | string | '' | overseerr base URL. | MVP |  |
| `overseerrToken` | string | '' | overseerr API key/token. | MVP | clear |
| `overseerrDisableCertCheck` | bool | `false` | Skip TLS verification for overseerr. | MVP |  |
| `overseerrUseCustomCertificate` | bool | `false` | Verify overseerr TLS with the uploaded CA. | MVP |  |
| `homepageOmbiEnabled` | bool | `false` | Enable homepage item/sub-feature `Ombi`. | Later |  |
| `homepageOmbiAuth` | string | `1` | Max group id allowed to see `Ombi`. | Later |  |
| `homepageOmbiRequestAuth` | string | `1` | Max group id allowed to see `OmbiRequest`. | Later |  |
| `homepageOverseerrEnabled` | bool | `false` | Enable homepage item/sub-feature `Overseerr`. | Later |  |
| `homepageOverseerrAuth` | string | `1` | Max group id allowed to see `Overseerr`. | Later |  |
| `homepageOverseerrRequestAuth` | string | `1` | Max group id allowed to see `OverseerrRequest`. | Later |  |
| `ombiLimitUser` | bool | `false` | Non-admins only see their own Ombi requests. | Later |  |
| `ombiRefresh` | string | `600000` | ombi refresh interval (ms). | Later |  |
| `ombiTvDefault` | string | `all` | Default TV request scope (`all`, `first`, `last`...). | Later |  |
| `overseerrLimitUser` | bool | `false` | Non-admins only see their own Overseerr requests. | Later |  |
| `overseerrRefresh` | string | `600000` | overseerr refresh interval (ms). | Later |  |
| `overseerrTvDefault` | string | `all` | Default TV request scope. | Later |  |
| `overseerrPrefer4K` | bool | `false` | Request 4K by default. | Later |  |
| `ombiLimit` | string | `50` | Max Ombi requests shown. | Later |  |
| `overseerrLimit` | string | `50` | Max Overseerr requests shown. | Later |  |
| `ombiDefaultFilterAvailable` | bool | `true` | ombi: show `Available` requests by default. | Later |  |
| `ombiDefaultFilterUnavailable` | bool | `true` | ombi: show `Unavailable` requests by default. | Later |  |
| `ombiDefaultFilterApproved` | bool | `true` | ombi: show `Approved` requests by default. | Later |  |
| `ombiDefaultFilterUnapproved` | bool | `true` | ombi: show `Unapproved` requests by default. | Later |  |
| `ombiDefaultFilterDenied` | bool | `true` | ombi: show `Denied` requests by default. | Later |  |
| `overseerrDefaultFilterAvailable` | bool | `true` | overseerr: show `Available` requests by default. | Later |  |
| `overseerrDefaultFilterUnavailable` | bool | `true` | overseerr: show `Unavailable` requests by default. | Later |  |
| `overseerrDefaultFilterApproved` | bool | `true` | overseerr: show `Approved` requests by default. | Later |  |
| `overseerrDefaultFilterUnapproved` | bool | `true` | overseerr: show `Unapproved` requests by default. | Later |  |
| `overseerrDefaultFilterDenied` | bool | `true` | overseerr: show `Denied` requests by default. | Later |  |

## Homepage: Tautulli

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `tautulliURL` | string | '' | Tautulli URL(s), comma separated. | MVP |  |
| `homepageTautulliEnabled` | bool | `false` | Enable homepage item/sub-feature `Tautulli`. | Later |  |
| `homepageTautulliAuth` | string | `1` | Max group id allowed to see `Tautulli`. | Later |  |
| `homepageTautulliLibraryAuth` | string | `1` | Max group id allowed to see `TautulliLibrary`. | Later |  |
| `homepageTautulliLibraryStatsExclude` | string | '' | `TautulliLibraryStatsExclude` display option. | Later |  |
| `homepageTautulliViewsAuth` | string | `1` | Max group id allowed to see `TautulliViews`. | Later |  |
| `homepageTautulliMiscAuth` | string | `1` | Max group id allowed to see `TautulliMisc`. | Later |  |
| `homepageTautulliViewingStatsExclude` | string | '' | `TautulliViewingStatsExclude` display option. | Later |  |
| `homepageTautulliRefresh` | string | `60000` | `Tautulli` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `tautulliApikey` | string | '' | Tautulli API key. | MVP | clear |
| `tautulliLibraries` | bool | `true` | Tautulli widget: show library stats. | Later |  |
| `tautulliTopMovies` | bool | `true` | Tautulli widget: show top movies. | Later |  |
| `tautulliTopTV` | bool | `true` | Tautulli widget: show top TV. | Later |  |
| `tautulliTopUsers` | bool | `true` | Tautulli widget: show top users. | Later |  |
| `tautulliTopPlatforms` | bool | `true` | Tautulli widget: show top platforms. | Later |  |
| `tautulliPopularMovies` | bool | `true` | Tautulli widget: show popular movies. | Later |  |
| `tautulliPopularTV` | bool | `true` | Tautulli widget: show popular TV. | Later |  |
| `tautulliHeader` | string | `Tautulli` | tautulli widget title text. | Later |  |
| `tautulliHeaderToggle` | bool | `true` | Show tautulli widget title. | Later |  |
| `tautulliFriendlyName` | bool | `true` | Show Tautulli friendly names. | Later |  |
| `tautulliSocksEnabled` | bool | `false` | Expose tautulli API via `/api/v2/socks/...`. | Later |  |
| `tautulliSocksAuth` | string | `999` | Max group id for the tautulli socks proxy. | Later |  |
| `tautulliUseCustomCertificate` | bool | `false` | Verify tautulli TLS with the uploaded CA. | Later |  |
| `tautulliDisableCertCheck` | bool | `false` | Skip TLS verification for tautulli. | Later |  |

## Homepage: PVR & calendar (Sonarr, Radarr, Lidarr, CouchPotato, SickRage, iCal, Trakt)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `sonarrURL` | string | '' | sonarr base URL. | Later |  |
| `sonarrUnmonitored` | bool | `false` | Include unmonitored items (sonarr). | Later |  |
| `sonarrIcon` | bool | `true` | Show sonarr icon on calendar items. | Later |  |
| `sonarrCalendarLink` | string | '' | sonarr link target for calendar items. | Later |  |
| `sonarrFrameTarget` | string | '' | Portal tab to open sonarr links in. | Later |  |
| `sonarrToken` | string | '' | sonarr API key/token. | Later | clear |
| `sonarrSocksEnabled` | bool | `false` | Expose sonarr API via `/api/v2/socks/...`. | Later |  |
| `sonarrSocksAuth` | string | `999` | Max group id for the sonarr socks proxy. | Later |  |
| `sonarrDisableCertCheck` | bool | `false` | Skip TLS verification for sonarr. | Later |  |
| `sonarrUseCustomCertificate` | bool | `false` | Verify sonarr TLS with the uploaded CA. | Later |  |
| `lidarrURL` | string | '' | lidarr base URL. | Later |  |
| `lidarrToken` | string | '' | lidarr API key/token. | Later | clear |
| `lidarrSocksEnabled` | bool | `false` | Expose lidarr API via `/api/v2/socks/...`. | Later |  |
| `lidarrSocksAuth` | string | `999` | Max group id for the lidarr socks proxy. | Later |  |
| `lidarrDisableCertCheck` | bool | `false` | Skip TLS verification for lidarr. | Later |  |
| `lidarrUseCustomCertificate` | bool | `false` | Verify lidarr TLS with the uploaded CA. | Later |  |
| `lidarrIcon` | bool | `true` | Show lidarr icon on calendar items. | Later |  |
| `lidarrCalendarLink` | string | '' | lidarr link target for calendar items. | Later |  |
| `lidarrFrameTarget` | string | '' | Portal tab to open lidarr links in. | Later |  |
| `radarrURL` | string | '' | radarr base URL. | Later |  |
| `radarrUnmonitored` | bool | `false` | Include unmonitored items (radarr). | Later |  |
| `radarrIcon` | bool | `true` | Show radarr icon on calendar items. | Later |  |
| `radarrCalendarLink` | string | '' | radarr link target for calendar items. | Later |  |
| `radarrFrameTarget` | string | '' | Portal tab to open radarr links in. | Later |  |
| `radarrPhysicalRelease` | bool | `true` | Calendar shows physical release dates. | Later |  |
| `radarrDigitalRelease` | bool | `false` | Calendar shows digital release dates. | Later |  |
| `radarrCinemaRelease` | bool | `false` | Calendar shows cinema release dates. | Later |  |
| `radarrToken` | string | '' | radarr API key/token. | Later | clear |
| `radarrSocksEnabled` | bool | `false` | Expose radarr API via `/api/v2/socks/...`. | Later |  |
| `radarrSocksAuth` | string | `999` | Max group id for the radarr socks proxy. | Later |  |
| `radarrDisableCertCheck` | bool | `false` | Skip TLS verification for radarr. | Later |  |
| `radarrUseCustomCertificate` | bool | `false` | Verify radarr TLS with the uploaded CA. | Later |  |
| `couchpotatoURL` | string | '' | couchpotato base URL. | Later |  |
| `couchpotatoToken` | string | '' | couchpotato API key/token. | Later | clear |
| `couchpotatoDisableCertCheck` | bool | `false` | Skip TLS verification for couchpotato. | Later |  |
| `couchpotatoUseCustomCertificate` | bool | `false` | Verify couchpotato TLS with the uploaded CA. | Later |  |
| `sickrageURL` | string | '' | sickrage base URL. | Later |  |
| `sickrageToken` | string | '' | sickrage API key/token. | Later | clear |
| `sickrageDisableCertCheck` | bool | `false` | Skip TLS verification for sickrage. | Later |  |
| `sickrageUseCustomCertificate` | bool | `false` | Verify sickrage TLS with the uploaded CA. | Later |  |
| `homepageCalendarEnabled` | bool | `false` | Enable homepage item/sub-feature `Calendar`. | Later |  |
| `homepageCalendarAuth` | string | `4` | Max group id allowed to see `Calendar`. | Later |  |
| `calendariCal` | string | '' | iCal feed URLs (comma). | Later |  |
| `homepageSonarrEnabled` | bool | `false` | Enable homepage item/sub-feature `Sonarr`. | Later |  |
| `homepageSonarrAuth` | string | `1` | Max group id allowed to see `Sonarr`. | Later |  |
| `homepageSonarrQueueEnabled` | bool | `false` | Enable homepage item/sub-feature `SonarrQueue`. | Later |  |
| `homepageSonarrQueueAuth` | string | `1` | Max group id allowed to see `SonarrQueue`. | Later |  |
| `homepageSonarrQueueCombine` | bool | `false` | `SonarrQueueCombine` display option. | Later |  |
| `homepageSonarrQueueRefresh` | string | `60000` | `SonarrQueue` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageLidarrEnabled` | bool | `false` | Enable homepage item/sub-feature `Lidarr`. | Later |  |
| `homepageLidarrAuth` | string | `1` | Max group id allowed to see `Lidarr`. | Later |  |
| `homepageCouchpotatoEnabled` | bool | `false` | Enable homepage item/sub-feature `Couchpotato`. | Later |  |
| `homepageCouchpotatoAuth` | string | `1` | Max group id allowed to see `Couchpotato`. | Later |  |
| `homepageSickrageEnabled` | bool | `false` | Enable homepage item/sub-feature `Sickrage`. | Later |  |
| `homepageSickrageAuth` | string | `1` | Max group id allowed to see `Sickrage`. | Later |  |
| `homepageRadarrEnabled` | bool | `false` | Enable homepage item/sub-feature `Radarr`. | Later |  |
| `homepageRadarrAuth` | string | `1` | Max group id allowed to see `Radarr`. | Later |  |
| `homepageRadarrQueueEnabled` | bool | `false` | Enable homepage item/sub-feature `RadarrQueue`. | Later |  |
| `homepageRadarrQueueAuth` | string | `1` | Max group id allowed to see `RadarrQueue`. | Later |  |
| `homepageRadarrQueueCombine` | bool | `false` | `RadarrQueueCombine` display option. | Later |  |
| `homepageRadarrQueueRefresh` | string | `60000` | `RadarrQueue` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `calendarDefault` | string | `month` | Default calendar view. | Later |  |
| `calendarFirstDay` | string | `1` | First weekday (0=Sun). | Later |  |
| `calendarStart` | string | `14` | Days back to load. | Later |  |
| `calendarEnd` | string | `14` | Days ahead to load. | Later |  |
| `calendarRefresh` | string | `60000` | Calendar refresh (ms). | Later |  |
| `calendarTimeFormat` | string | `h(:mm)t` | Time format string. | Later |  |
| `calendarLimit` | string | `1000` | Max events. | Later |  |
| `calendarLocale` | string | `en` | Calendar locale. | Later |  |
| `homepageTraktEnabled` | bool | `false` | Enable homepage item/sub-feature `Trakt`. | Later |  |
| `homepageTraktAuth` | string | `1` | Max group id allowed to see `Trakt`. | Later |  |
| `calendarStartTrakt` | string | `14` | Trakt: days back. | Later |  |
| `calendarEndTrakt` | string | `14` | Trakt: days ahead. | Later |  |
| `traktClientId` | string | '' | Trakt OAuth client id. | Later |  |
| `traktClientSecret` | string | '' | Trakt OAuth client secret. | Later | clear |
| `traktAccessToken` | string | '' | Trakt OAuth access token (set by /oauth/trakt). | Later | clear |
| `traktAccessTokenExpires` | string | '' | Its expiry. | Later |  |
| `traktRefreshToken` | string | '' | Trakt refresh token. | Later | clear |

## Homepage: downloaders (SABnzbd, NZBGet, Transmission, Deluge, rTorrent, uTorrent, JDownloader)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `jdownloaderURL` | string | '' | jdownloader base URL. | Later |  |
| `jdownloaderUsername` | string | '' | jdownloader username. | Later |  |
| `jdownloaderPassword` | string | '' | jdownloader password. | Later | enc |
| `jdownloaderCombine` | bool | `false` | Merge jdownloader into the combined downloader widget. | Later |  |
| `jdownloaderRefresh` | string | `60000` | jdownloader refresh interval (ms). | Later |  |
| `jdownloaderUseCustomCertificate` | bool | `false` | Verify jdownloader TLS with the uploaded CA. | Later |  |
| `jdownloaderDisableCertCheck` | bool | `false` | Skip TLS verification for jdownloader. | Later |  |
| `sabnzbdURL` | string | '' | sabnzbd base URL. | Later |  |
| `sabnzbdToken` | string | '' | sabnzbd API key/token. | Later | clear |
| `sabnzbdSocksEnabled` | bool | `false` | Expose sabnzbd API via `/api/v2/socks/...`. | Later |  |
| `sabnzbdSocksAuth` | string | `999` | Max group id for the sabnzbd socks proxy. | Later |  |
| `sabnzbdCombine` | bool | `false` | Merge sabnzbd into the combined downloader widget. | Later |  |
| `sabnzbdRefresh` | string | `60000` | sabnzbd refresh interval (ms). | Later |  |
| `sabnzbdDisableCertCheck` | bool | `false` | Skip TLS verification for sabnzbd. | Later |  |
| `sabnzbdUseCustomCertificate` | bool | `false` | Verify sabnzbd TLS with the uploaded CA. | Later |  |
| `nzbgetURL` | string | '' | nzbget base URL. | Later |  |
| `nzbgetUsername` | string | '' | nzbget username. | Later |  |
| `nzbgetPassword` | string | '' | nzbget password. | Later | enc |
| `nzbgetSocksEnabled` | bool | `false` | Expose nzbget API via `/api/v2/socks/...`. | Later |  |
| `nzbgetSocksAuth` | string | `999` | Max group id for the nzbget socks proxy. | Later |  |
| `nzbgetCombine` | bool | `false` | Merge nzbget into the combined downloader widget. | Later |  |
| `nzbgetRefresh` | string | `60000` | nzbget refresh interval (ms). | Later |  |
| `nzbgetDisableCertCheck` | bool | `false` | Skip TLS verification for nzbget. | Later |  |
| `nzbgetUseCustomCertificate` | bool | `true` | Verify nzbget TLS with the uploaded CA. | Later |  |
| `transmissionURL` | string | '' | transmission base URL. | Later |  |
| `transmissionUsername` | string | '' | transmission username. | Later |  |
| `transmissionPassword` | string | '' | transmission password. | Later | enc |
| `transmissionHideSeeding` | bool | `false` | Hide seeding torrents (transmission). | Later |  |
| `transmissionHideCompleted` | bool | `false` | Hide completed items (transmission). | Later |  |
| `transmissionCombine` | bool | `false` | Merge transmission into the combined downloader widget. | Later |  |
| `transmissionRefresh` | string | `60000` | transmission refresh interval (ms). | Later |  |
| `transmissionUseCustomCertificate` | bool | `false` | Verify transmission TLS with the uploaded CA. | Later |  |
| `transmissionDisableCertCheck` | bool | `true` | Skip TLS verification for transmission. | Later |  |
| `delugeURL` | string | '' | deluge base URL. | Later |  |
| `delugePassword` | string | '' | deluge password. | Later | enc |
| `delugeHideSeeding` | bool | `false` | Hide seeding torrents (deluge). | Later |  |
| `delugeHideCompleted` | bool | `false` | Hide completed items (deluge). | Later |  |
| `delugeHideStatus` | bool | `true` | Hide status column (deluge). | Later |  |
| `delugeCombine` | bool | `false` | Merge deluge into the combined downloader widget. | Later |  |
| `delugeRefresh` | string | `60000` | deluge refresh interval (ms). | Later |  |
| `delugeDisableCertCheck` | bool | `false` | Skip TLS verification for deluge. | Later |  |
| `delugeUseCustomCertificate` | bool | `false` | Verify deluge TLS with the uploaded CA. | Later |  |
| `rTorrentURL` | string | '' | rTorrent base URL. | Later |  |
| `uTorrentCombine` | bool | `false` | Merge uTorrent into the combined downloader widget. | Later |  |
| `uTorrentCookie` | string | '' | Cached uTorrent session cookie (runtime). | Later | clear |
| `uTorrentDisableCertCheck` | bool | `false` | Skip TLS verification for uTorrent. | Later |  |
| `uTorrentHideCompleted` | bool | `false` | Hide completed items (uTorrent). | Later |  |
| `uTorrentHideSeeding` | bool | `false` | Hide seeding torrents (uTorrent). | Later |  |
| `uTorrentPassword` | string | '' | uTorrent password. | Later | enc |
| `uTorrentRefresh` | string | `60000` | uTorrent refresh interval (ms). | Later |  |
| `uTorrentToken` | string | '' | uTorrent API key/token. | Later | clear |
| `uTorrentURL` | string | '' | uTorrent base URL. | Later |  |
| `uTorrentUseCustomCertificate` | bool | `false` | Verify uTorrent TLS with the uploaded CA. | Later |  |
| `uTorrentUsername` | string | '' | uTorrent username. | Later |  |
| `rTorrentURLOverride` | string | '' | rTorrent base URL override. | Later |  |
| `rTorrentUsername` | string | '' | rTorrent username. | Later |  |
| `rTorrentPassword` | string | '' | rTorrent password. | Later | enc |
| `rTorrentHideSeeding` | bool | `false` | Hide seeding torrents (rTorrent). | Later |  |
| `rTorrentHideCompleted` | bool | `false` | Hide completed items (rTorrent). | Later |  |
| `rTorrentSortOrder` | string | `datea` | rTorrent sort field. | Later |  |
| `rTorrentReverseSorting` | bool | `false` | rTorrent reverse sort. | Later |  |
| `rTorrentCombine` | bool | `false` | Merge rTorrent into the combined downloader widget. | Later |  |
| `rTorrentIgnoreLabel` | string | '' | rTorrent label to hide. | Later |  |
| `rTorrentDisableCertCheck` | bool | `false` | Skip TLS verification for rTorrent. | Later |  |
| `rTorrentUseCustomCertificate` | bool | `false` | Verify rTorrent TLS with the uploaded CA. | Later |  |
| `rTorrentLimit` | string | `200` | rTorrent max items. | Later |  |
| `rTorrentRefresh` | string | `60000` | rTorrent refresh interval (ms). | Later |  |
| `homepageDelugeEnabled` | bool | `false` | Enable homepage item/sub-feature `Deluge`. | Later |  |
| `homepageDelugeAuth` | string | `1` | Max group id allowed to see `Deluge`. | Later |  |
| `homepageJdownloaderEnabled` | bool | `false` | Enable homepage item/sub-feature `Jdownloader`. | Later |  |
| `homepageJdownloaderAuth` | string | `1` | Max group id allowed to see `Jdownloader`. | Later |  |
| `homepageSabnzbdEnabled` | bool | `false` | Enable homepage item/sub-feature `Sabnzbd`. | Later |  |
| `homepageSabnzbdAuth` | string | `1` | Max group id allowed to see `Sabnzbd`. | Later |  |
| `homepageTransmissionEnabled` | bool | `false` | Enable homepage item/sub-feature `Transmission`. | Later |  |
| `homepageTransmissionAuth` | string | `1` | Max group id allowed to see `Transmission`. | Later |  |
| `homepagerTorrentEnabled` | bool | `false` | Enable homepage item/sub-feature `rTorrent`. | Later |  |
| `homepagerTorrentAuth` | string | `1` | Max group id allowed to see `rTorrent`. | Later |  |
| `homepageuTorrentAuth` | string | `1` | Max group id allowed to see `uTorrent`. | Later |  |
| `homepageuTorrentEnabled` | bool | `false` | Enable homepage item/sub-feature `uTorrent`. | Later |  |
| `homepageNzbgetEnabled` | bool | `false` | Enable homepage item/sub-feature `Nzbget`. | Later |  |
| `homepageNzbgetAuth` | string | `1` | Max group id allowed to see `Nzbget`. | Later |  |

## Homepage: indexers (Jackett, Prowlarr)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageJackettEnabled` | bool | `false` | Enable homepage item/sub-feature `Jackett`. | Later |  |
| `homepageJackettAuth` | string | `1` | Max group id allowed to see `Jackett`. | Later |  |
| `jackettURL` | string | '' | jackett base URL. | Later |  |
| `jackettToken` | string | '' | jackett API key/token. | Later | clear |
| `jackettUseCustomCertificate` | bool | `false` | Verify jackett TLS with the uploaded CA. | Later |  |
| `jackettDisableCertCheck` | bool | `false` | Skip TLS verification for jackett. | Later |  |
| `homepageJackettBackholeDownload` | bool | `false` | `JackettBackholeDownload` display option. | Later |  |
| `homepageProwlarrBackholeDownload` | bool | `false` | `ProwlarrBackholeDownload` display option. | Later |  |
| `homepageProwlarrEnabled` | bool | `false` | Enable homepage item/sub-feature `Prowlarr`. | Later |  |
| `homepageProwlarrAuth` | string | `1` | Max group id allowed to see `Prowlarr`. | Later |  |
| `ProwlarrURL` | string | '' | Prowlarr base URL. | Later |  |
| `ProwlarrToken` | string | '' | Prowlarr API key/token. | Later | clear |
| `ProwlarrUseCustomCertificate` | bool | `false` | Verify Prowlarr TLS with the uploaded CA. | Later |  |
| `ProwlarrDisableCertCheck` | bool | `false` | Skip TLS verification for Prowlarr. | Later |  |
| `prowlarrURL` | string | '' | Prowlarr URL actually read by the code (defaults file uses `ProwlarrURL` – casing bug). | Later |  |
| `prowlarrToken` | string | '' | Prowlarr API key actually read by the code. | Later | clear |
| `prowlarrDisableCertCheck` | bool | `false` | See `ProwlarrDisableCertCheck`. | Later |  |
| `prowlarrUseCustomCertificate` | bool | `false` | See `ProwlarrUseCustomCertificate`. | Later |  |

## Homepage: monitoring (Pi-hole, AdGuard, Netdata, Monitorr, Uptime Kuma, PromPage, Octoprint, HealthChecks, Weather)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageWeatherAndAirEnabled` | bool | `false` | Enable homepage item/sub-feature `WeatherAndAir`. | Later |  |
| `homepageWeatherAndAirAuth` | string | `1` | Max group id allowed to see `WeatherAndAir`. | Later |  |
| `homepageWeatherAndAirRefresh` | string | `3600000` | `WeatherAndAir` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageWeatherAndAirLatitude` | string | '' | `WeatherAndAirLatitude` display option. | Later |  |
| `homepageWeatherAndAirLongitude` | string | '' | `WeatherAndAirLongitude` display option. | Later |  |
| `homepageWeatherAndAirUnits` | string | `imperial` | `WeatherAndAirUnits` display option. | Later |  |
| `homepageWeatherAndAirPollenEnabled` | bool | `false` | Enable homepage item/sub-feature `WeatherAndAirPollen`. | Later |  |
| `homepageWeatherAndAirAirQualityEnabled` | bool | `false` | Enable homepage item/sub-feature `WeatherAndAirAirQuality`. | Later |  |
| `homepageWeatherAndAirWeatherEnabled` | bool | `false` | Enable homepage item/sub-feature `WeatherAndAirWeather`. | Later |  |
| `homepageWeatherAndAirWeatherHeader` | string | '' | `WeatherAndAirWeatherHeader` display option. | Later |  |
| `homepageWeatherAndAirWeatherHeaderToggle` | bool | `false` | `WeatherAndAirWeatherHeaderToggle` display option. | Later |  |
| `homepageHealthChecksEnabled` | bool | `false` | Enable homepage item/sub-feature `HealthChecks`. | Later |  |
| `healthChecksToken` | string | '' | Healthchecks API key(s). | Later | clear |
| `healthChecksTags` | string | '' | Tag filter. | Later |  |
| `homepageHealthChecksAuth` | string | `1` | Max group id allowed to see `HealthChecks`. | Later |  |
| `homepageHealthChecksShowDesc` | bool | `false` | `HealthChecksShowDesc` display option. | Later |  |
| `homepageHealthChecksShowTags` | bool | `false` | `HealthChecksShowTags` display option. | Later |  |
| `healthChecksDisableCertCheck` | bool | `false` | Skip TLS verification for healthChecks. | Later |  |
| `healthChecksUseCustomCertificate` | bool | `false` | Verify healthChecks TLS with the uploaded CA. | Later |  |
| `homepageHealthChecksRefresh` | string | `60000` | `HealthChecks` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `healthChecksURL` | string | `https://healthchecks.io/api/v1/checks/` | Healthchecks API base URL. | Later |  |
| `homepagePiholeEnabled` | bool | `false` | Enable homepage item/sub-feature `Pihole`. | Later |  |
| `homepagePiholeAuth` | string | `1` | Max group id allowed to see `Pihole`. | Later |  |
| `homepagePiholeRefresh` | string | `10000` | `Pihole` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepagePiholeCombine` | bool | `false` | `PiholeCombine` display option. | Later |  |
| `piholeHeaderToggle` | bool | `true` | Show pihole widget title. | Later |  |
| `piholeURL` | string | '' | pihole base URL. | Later |  |
| `piholeToken` | string | '' | pihole API key/token. | Later | clear |
| `homepageAdGuardEnabled` | bool | `false` | Enable homepage item/sub-feature `AdGuard`. | Later |  |
| `homepageAdGuardAuth` | string | `1` | Max group id allowed to see `AdGuard`. | Later |  |
| `homepageAdGuardRefresh` | string | `10000` | `AdGuard` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageAdGuardCombine` | bool | `false` | `AdGuardCombine` display option. | Later |  |
| `adguardQueriesToggle` | bool | `true` | AdGuard widget: show total queries. | Later |  |
| `adguardQueriesBlockedToggle` | bool | `true` | AdGuard widget: show blocked queries. | Later |  |
| `adguardPercentToggle` | bool | `true` | AdGuard widget: show blocked percent. | Later |  |
| `adguardProcessingToggle` | bool | `true` | AdGuard widget: show processing time. | Later |  |
| `adguardDomainListToggle` | bool | `false` | AdGuard widget: show top domains. | Later |  |
| `adguardHeaderToggle` | bool | `true` | Show adguard widget title. | Later |  |
| `adguardURL` | string | '' | adguard base URL. | Later |  |
| `homepageMonitorrEnabled` | bool | `false` | Enable homepage item/sub-feature `Monitorr`. | Later |  |
| `homepageMonitorrAuth` | string | `1` | Max group id allowed to see `Monitorr`. | Later |  |
| `homepageMonitorrRefresh` | string | `60000` | `Monitorr` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `monitorrURL` | string | '' | monitorr base URL. | Later |  |
| `monitorrHeaderToggle` | bool | `true` | Show monitorr widget title. | Later |  |
| `monitorrHeader` | string | `Monitorr` | monitorr widget title text. | Later |  |
| `monitorrCompact` | bool | `false` | Compact Monitorr layout. | Later |  |
| `monitorrDisableCertCheck` | bool | `false` | Skip TLS verification for monitorr. | Later |  |
| `monitorrUseCustomCertificate` | bool | `false` | Verify monitorr TLS with the uploaded CA. | Later |  |
| `homepageNetdataEnabled` | bool | `false` | Enable homepage item/sub-feature `Netdata`. | Later |  |
| `homepageNetdataRefresh` | string | `10000` | `Netdata` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageNetdataAuth` | string | `1` | Max group id allowed to see `Netdata`. | Later |  |
| `netdataDisableCertCheck` | bool | `false` | Skip TLS verification for netdata. | Later |  |
| `netdataUseCustomCertificate` | bool | `false` | Verify netdata TLS with the uploaded CA. | Later |  |
| `netdataURL` | string | '' | netdata base URL. | Later |  |
| `netdata1Title` | string | '' | Netdata chart slot 1: Title. | Later |  |
| `netdata1Chart` | string | '' | Netdata chart slot 1: Chart. | Later |  |
| `netdata1Data` | string | '' | Netdata chart slot 1: Data. | Later |  |
| `netdata1Colour` | string | '' | Netdata chart slot 1: Colour. | Later |  |
| `netdata1Size` | string | '' | Netdata chart slot 1: Size. | Later |  |
| `netdata1sm` | bool | `true` | Netdata chart slot 1: sm. | Later |  |
| `netdata1md` | bool | `true` | Netdata chart slot 1: md. | Later |  |
| `netdata1lg` | bool | `true` | Netdata chart slot 1: lg. | Later |  |
| `netdata2Title` | string | '' | Netdata chart slot 2: Title. | Later |  |
| `netdata2Chart` | string | '' | Netdata chart slot 2: Chart. | Later |  |
| `netdata2Data` | string | '' | Netdata chart slot 2: Data. | Later |  |
| `netdata2Colour` | string | '' | Netdata chart slot 2: Colour. | Later |  |
| `netdata2Size` | string | '' | Netdata chart slot 2: Size. | Later |  |
| `netdata2sm` | bool | `true` | Netdata chart slot 2: sm. | Later |  |
| `netdata2md` | bool | `true` | Netdata chart slot 2: md. | Later |  |
| `netdata2lg` | bool | `true` | Netdata chart slot 2: lg. | Later |  |
| `netdata3Title` | string | '' | Netdata chart slot 3: Title. | Later |  |
| `netdata3Chart` | string | '' | Netdata chart slot 3: Chart. | Later |  |
| `netdata3Data` | string | '' | Netdata chart slot 3: Data. | Later |  |
| `netdata3Colour` | string | '' | Netdata chart slot 3: Colour. | Later |  |
| `netdata3Size` | string | '' | Netdata chart slot 3: Size. | Later |  |
| `netdata3sm` | bool | `true` | Netdata chart slot 3: sm. | Later |  |
| `netdata3md` | bool | `true` | Netdata chart slot 3: md. | Later |  |
| `netdata3lg` | bool | `true` | Netdata chart slot 3: lg. | Later |  |
| `netdata4Title` | string | '' | Netdata chart slot 4: Title. | Later |  |
| `netdata4Chart` | string | '' | Netdata chart slot 4: Chart. | Later |  |
| `netdata4Data` | string | '' | Netdata chart slot 4: Data. | Later |  |
| `netdata4Colour` | string | '' | Netdata chart slot 4: Colour. | Later |  |
| `netdata4Size` | string | '' | Netdata chart slot 4: Size. | Later |  |
| `netdata4sm` | bool | `true` | Netdata chart slot 4: sm. | Later |  |
| `netdata4md` | bool | `true` | Netdata chart slot 4: md. | Later |  |
| `netdata4lg` | bool | `true` | Netdata chart slot 4: lg. | Later |  |
| `netdata5Title` | string | '' | Netdata chart slot 5: Title. | Later |  |
| `netdata5Chart` | string | '' | Netdata chart slot 5: Chart. | Later |  |
| `netdata5Data` | string | '' | Netdata chart slot 5: Data. | Later |  |
| `netdata5Colour` | string | '' | Netdata chart slot 5: Colour. | Later |  |
| `netdata5Size` | string | '' | Netdata chart slot 5: Size. | Later |  |
| `netdata5sm` | bool | `true` | Netdata chart slot 5: sm. | Later |  |
| `netdata5md` | bool | `true` | Netdata chart slot 5: md. | Later |  |
| `netdata5lg` | bool | `true` | Netdata chart slot 5: lg. | Later |  |
| `netdata6Title` | string | '' | Netdata chart slot 6: Title. | Later |  |
| `netdata6Chart` | string | '' | Netdata chart slot 6: Chart. | Later |  |
| `netdata6Data` | string | '' | Netdata chart slot 6: Data. | Later |  |
| `netdata6Colour` | string | '' | Netdata chart slot 6: Colour. | Later |  |
| `netdata6Size` | string | '' | Netdata chart slot 6: Size. | Later |  |
| `netdata6sm` | bool | `true` | Netdata chart slot 6: sm. | Later |  |
| `netdata6md` | bool | `true` | Netdata chart slot 6: md. | Later |  |
| `netdata6lg` | bool | `true` | Netdata chart slot 6: lg. | Later |  |
| `netdata7Title` | string | '' | Netdata chart slot 7: Title. | Later |  |
| `netdata7Chart` | string | '' | Netdata chart slot 7: Chart. | Later |  |
| `netdata7Data` | string | '' | Netdata chart slot 7: Data. | Later |  |
| `netdata7Colour` | string | '' | Netdata chart slot 7: Colour. | Later |  |
| `netdata7Size` | string | '' | Netdata chart slot 7: Size. | Later |  |
| `netdata7sm` | bool | `true` | Netdata chart slot 7: sm. | Later |  |
| `netdata7md` | bool | `true` | Netdata chart slot 7: md. | Later |  |
| `netdata7lg` | bool | `true` | Netdata chart slot 7: lg. | Later |  |
| `netdata1Enabled` | bool | `false` | Netdata chart slot 1: Enabled. | Later |  |
| `netdata2Enabled` | bool | `false` | Netdata chart slot 2: Enabled. | Later |  |
| `netdata3Enabled` | bool | `false` | Netdata chart slot 3: Enabled. | Later |  |
| `netdata4Enabled` | bool | `false` | Netdata chart slot 4: Enabled. | Later |  |
| `netdata5Enabled` | bool | `false` | Netdata chart slot 5: Enabled. | Later |  |
| `netdata6Enabled` | bool | `false` | Netdata chart slot 6: Enabled. | Later |  |
| `netdata7Enabled` | bool | `false` | Netdata chart slot 7: Enabled. | Later |  |
| `netdataCustom` | string | `{}` | JSON of custom Netdata chart definitions. | Later |  |
| `homepageOctoprintEnabled` | bool | `false` | Enable homepage item/sub-feature `Octoprint`. | Later |  |
| `homepageOctoprintAuth` | string | `1` | Max group id allowed to see `Octoprint`. | Later |  |
| `homepageOctoprintRefresh` | string | `10000` | `Octoprint` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `octoprintURL` | string | '' | octoprint base URL. | Later |  |
| `octoprintToken` | string | '' | octoprint API key/token. | Later | clear |
| `octoprintHeaderToggle` | bool | `true` | Show octoprint widget title. | Later |  |
| `octoprintHeader` | string | `Octoprint` | octoprint widget title text. | Later |  |
| `octoprintDisableCertCheck` | bool | `false` | Skip TLS verification for octoprint. | Later |  |
| `octoprintUseCustomCertificate` | bool | `false` | Verify octoprint TLS with the uploaded CA. | Later |  |
| `breezometerToken` | string | (vendor key – not reproduced) | BreezoMeter API key used by the weather item. | Later | clear |
| `homepageUptimeKumaEnabled` | bool | `false` | Enable homepage item/sub-feature `UptimeKuma`. | Later |  |
| `homepageUptimeKumaAuth` | string | `1` | Max group id allowed to see `UptimeKuma`. | Later |  |
| `uptimeKumaURL` | string | '' | uptimeKuma base URL. | Later |  |
| `uptimeKumaToken` | string | '' | uptimeKuma API key/token. | Later | clear |
| `homepageUptimeKumaRefresh` | string | `60000` | `UptimeKuma` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepageUptimeKumaHeader` | string | `Uptime Kuma` | `UptimeKumaHeader` display option. | Later |  |
| `homepageUptimeKumaHeaderToggle` | bool | `true` | `UptimeKumaHeaderToggle` display option. | Later |  |
| `homepageUptimeKumaCompact` | bool | `true` | `UptimeKumaCompact` display option. | Later |  |
| `homepageUptimeKumaShowLatency` | bool | `true` | `UptimeKumaShowLatency` display option. | Later |  |
| `homepagePromPageEnabled` | bool | `false` | Enable homepage item/sub-feature `PromPage`. | Later |  |
| `promPageURL` | string | '' | promPage base URL. | Later |  |
| `homepagePromPageRefresh` | string | `60000` | `PromPage` refresh interval (ms; some items use seconds/minutes – see homepage.md). | Later |  |
| `homepagePromPageHeader` | string | `Status Page` | `PromPageHeader` display option. | Later |  |
| `homepagePromPageHeaderToggle` | bool | `true` | `PromPageHeaderToggle` display option. | Later |  |
| `homepagePromPageCompact` | bool | `true` | `PromPageCompact` display option. | Later |  |
| `homepagePromPageShowUptime` | bool | `true` | `PromPageShowUptime` display option. | Later |  |
| `adGuardUsername` | string | '' | AdGuard Home username. | Later |  |
| `adGuardPassword` | string | '' | AdGuard Home password. | Later | enc |
| `promPageToken` | string | '' | PromPage bearer token. | Later | clear |

## Homepage: Donate (Stripe)

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `homepageDonateEnabled` | bool | `false` | Enable homepage item/sub-feature `Donate`. | Later |  |
| `homepageDonateAuth` | string | `999` | Max group id allowed to see `Donate`. | Later |  |
| `homepageDonatePublicToken` | string | '' | Stripe publishable key. | Later | clear |
| `homepageDonateSecretToken` | string | '' | Stripe secret key. | Later | clear |
| `homepageDonateProductID` | string | '' | Stripe product id. | Later |  |
| `homepageDonateCustomizeHeading` | string | (text) | `DonateCustomizeHeading` display option. | Later |  |
| `homepageDonateCustomizeDescription` | string | (text) | `DonateCustomizeDescription` display option. | Later |  |
| `homepageDonateMinimum` | string | `100` | Minimum amount in cents. | Later |  |
| `homepageDonateShowUserHistory` | bool | `false` | Show donation history. | Later |  |

## Plugins: Chat, HealthChecks, Invites, PHP Mailer, ShuckStop

| Key | Type | Default | Meaning | Tier | Secret |
|---|---|---|---|---|---|
| `CHAT-enabled` | bool | `false` | Enable the CHAT plugin. | Later |  |
| `CHAT-Auth-include` | string | `1` | CHAT plugin: `Auth-include`. | Later |  |
| `CHAT-authKey-include` | string | '' | CHAT plugin: `authKey-include`. | Later |  |
| `CHAT-appID-include` | string | '' | CHAT plugin: `appID-include`. | Later |  |
| `CHAT-cluster-include` | string | '' | CHAT plugin: `cluster-include`. | Later |  |
| `CHAT-secret` | string | '' | CHAT plugin: `secret`. | Later | clear |
| `CHAT-messageLoadLimit` | string | `200` | CHAT plugin: `messageLoadLimit`. | Later |  |
| `CHAT-userRefreshTimeout` | string | `60000` | CHAT plugin: `userRefreshTimeout`. | Later |  |
| `CHAT-newMessageSound-include` | string | (upstream asset path – not to be reused) | CHAT plugin: `newMessageSound-include`. | Later |  |
| `CHAT-newMessageSoundz-include` | string | (upstream asset path – not to be reused) | CHAT plugin: `newMessageSoundz-include`. | Later |  |
| `CHAT-useSSL` | bool | `false` | CHAT plugin: `useSSL`. | Later |  |
| `HEALTHCHECKS-enabled` | bool | `false` | Enable the HEALTHCHECKS plugin. | Later |  |
| `HEALTHCHECKS-401-enabled` | bool | `false` | HEALTHCHECKS plugin: `401-enabled`. | Later |  |
| `HEALTHCHECKS-403-enabled` | bool | `false` | HEALTHCHECKS plugin: `403-enabled`. | Later |  |
| `HEALTHCHECKS-cron-run-enabled` | bool | `false` | HEALTHCHECKS plugin: `cron-run-enabled`. | Later |  |
| `HEALTHCHECKS-cron-run-schedule` | string | `*/5 * * * *` | HEALTHCHECKS plugin: `cron-run-schedule`. | Later |  |
| `HEALTHCHECKS-Auth-include` | string | `1` | HEALTHCHECKS plugin: `Auth-include`. | Later |  |
| `HEALTHCHECKS-option2-include` | string | '' | HEALTHCHECKS plugin: `option2-include`. | Later |  |
| `HEALTHCHECKS-all-items` | string | '' | HEALTHCHECKS plugin: `all-items`. | Later |  |
| `HEALTHCHECKS-PingURL` | string | `https://hc-ping.com/` | HEALTHCHECKS plugin: `PingURL`. | Later |  |
| `INVITES-enabled` | bool | `false` | Enable the INVITES plugin. | Later |  |
| `INVITES-Auth-include` | string | `1` | INVITES plugin: `Auth-include`. | Later |  |
| `INVITES-dbVersion` | string | `1.0.0` | INVITES plugin: `dbVersion`. | Later |  |
| `INVITES-type-include` | string | `plex` | INVITES plugin: `type-include`. | Later |  |
| `INVITES-plexLibraries` | string | '' | INVITES plugin: `plexLibraries`. | Later |  |
| `INVITES-add-plex-home` | bool | `false` | INVITES plugin: `add-plex-home`. | Later |  |
| `INVITES-EmbyTemplate` | string | '' | INVITES plugin: `EmbyTemplate`. | Later |  |
| `INVITES-plex-tv-labels` | string | '' | INVITES plugin: `plex-tv-labels`. | Later |  |
| `INVITES-plex-music-labels` | string | '' | INVITES plugin: `plex-music-labels`. | Later |  |
| `INVITES-plex-movies-labels` | string | '' | INVITES plugin: `plex-movies-labels`. | Later |  |
| `INVITES-allow-delete-include` | bool | `false` | INVITES plugin: `allow-delete-include`. | Later |  |
| `INVITES-maximum-invites` | string | `0` | INVITES plugin: `maximum-invites`. | Later |  |
| `INVITES-komga-enabled` | bool | `false` | INVITES plugin: `komga-enabled`. | Later |  |
| `INVITES-komga-uri` | string | '' | INVITES plugin: `komga-uri`. | Later |  |
| `INVITES-komga-api-key` | string | '' | INVITES plugin: `komga-api-key`. | Later | clear |
| `INVITES-komga-default-user-password` | string | '' | INVITES plugin: `komga-default-user-password`. | Later | enc |
| `INVITES-komga-roles` | string | '' | INVITES plugin: `komga-roles`. | Later |  |
| `INVITES-komga-libraryIds` | string | '' | INVITES plugin: `komga-libraryIds`. | Later |  |
| `INVITES-nextcloud-enabled` | bool | `false` | INVITES plugin: `nextcloud-enabled`. | Later |  |
| `INVITES-nextcloud-plex-sso` | bool | `false` | INVITES plugin: `nextcloud-plex-sso`. | Later |  |
| `INVITES-nextcloud-url` | string | '' | INVITES plugin: `nextcloud-url`. | Later |  |
| `INVITES-nextcloud-admin-user` | string | '' | INVITES plugin: `nextcloud-admin-user`. | Later |  |
| `INVITES-nextcloud-admin-password` | string | '' | INVITES plugin: `nextcloud-admin-password`. | Later | enc |
| `INVITES-nextcloud-groups-member` | string | '' | INVITES plugin: `nextcloud-groups-member`. | Later |  |
| `INVITES-nextcloud-quota` | string | '' | INVITES plugin: `nextcloud-quota`. | Later |  |
| `PHPMAILER-enabled` | bool | `false` | Enable the PHPMAILER plugin. | Later |  |
| `PHPMAILER-debugTesting` | bool | `false` | PHPMAILER plugin: `debugTesting`. | Later |  |
| `PHPMAILER-smtpHost` | string | '' | PHPMAILER plugin: `smtpHost`. | Later |  |
| `PHPMAILER-smtpHostPort` | string | '' | PHPMAILER plugin: `smtpHostPort`. | Later |  |
| `PHPMAILER-smtpHostAuth` | bool | `true` | PHPMAILER plugin: `smtpHostAuth`. | Later |  |
| `PHPMAILER-smtpHostUsername` | string | '' | PHPMAILER plugin: `smtpHostUsername`. | Later |  |
| `PHPMAILER-smtpHostPassword` | string | '' | PHPMAILER plugin: `smtpHostPassword`. | Later | enc |
| `PHPMAILER-smtpHostSenderName` | string | `Organizr` | PHPMAILER plugin: `smtpHostSenderName`. | Later |  |
| `PHPMAILER-smtpHostSenderEmail` | string | `no-reply@Organizr.tld` | PHPMAILER plugin: `smtpHostSenderEmail`. | Later |  |
| `PHPMAILER-smtpHostType` | string | `tls` | PHPMAILER plugin: `smtpHostType`. | Later |  |
| `PHPMAILER-domain` | string | '' | PHPMAILER plugin: `domain`. | Later |  |
| `PHPMAILER-template` | string | `default` | PHPMAILER plugin: `template`. | Later |  |
| `PHPMAILER-logo` | string | (upstream asset path – not to be reused) | PHPMAILER plugin: `logo`. | Later |  |
| `PHPMAILER-emailTemplateReset` | string | (HTML email template text – not reproduced) | PHPMAILER plugin: `emailTemplateReset`. | Later |  |
| `PHPMAILER-emailTemplateResetSubject` | string | `Password Reset` | PHPMAILER plugin: `emailTemplateResetSubject`. | Later |  |
| `PHPMAILER-emailTemplateInviteUser` | string | (HTML email template text – not reproduced) | PHPMAILER plugin: `emailTemplateInviteUser`. | Later |  |
| `PHPMAILER-emailTemplateInviteUserSubject` | string | `You have been invited to join my server` | PHPMAILER plugin: `emailTemplateInviteUserSubject`. | Later |  |
| `PHPMAILER-emailTemplateRegisterUser` | string | (HTML email template text – not reproduced) | PHPMAILER plugin: `emailTemplateRegisterUser`. | Later |  |
| `PHPMAILER-emailTemplateRegisterUserSubject` | string | `Thank you For Registering` | PHPMAILER plugin: `emailTemplateRegisterUserSubject`. | Later |  |
| `PHPMAILER-emailTemplateRegisterUserEnabled` | bool | `true` | PHPMAILER plugin: `emailTemplateRegisterUserEnabled`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-One` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-One`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-OneName` | string | `Template #1` | PHPMAILER plugin: `emailTemplateCustom-include-OneName`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-OneSubject` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-OneSubject`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-Two` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-Two`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-TwoName` | string | `Template #2` | PHPMAILER plugin: `emailTemplateCustom-include-TwoName`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-TwoSubject` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-TwoSubject`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-Three` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-Three`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-ThreeName` | string | `Template #3` | PHPMAILER plugin: `emailTemplateCustom-include-ThreeName`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-ThreeSubject` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-ThreeSubject`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-Four` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-Four`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-FourName` | string | `Template #4` | PHPMAILER plugin: `emailTemplateCustom-include-FourName`. | Later |  |
| `PHPMAILER-emailTemplateCustom-include-FourSubject` | string | '' | PHPMAILER plugin: `emailTemplateCustom-include-FourSubject`. | Later |  |
| `PHPMAILER-verifyCert` | bool | `true` | PHPMAILER plugin: `verifyCert`. | Later |  |
| `SHUCKSTOP-enabled` | bool | `false` | Enable the SHUCKSTOP plugin. | Later |  |
| `SHUCKSTOP-cron-run-enabled` | bool | `false` | SHUCKSTOP plugin: `cron-run-enabled`. | Later |  |
| `SHUCKSTOP-cron-run-schedule` | string | `*/5 * * * *` | SHUCKSTOP plugin: `cron-run-schedule`. | Later |  |
| `SHUCKSTOP-emails` | string | '' | SHUCKSTOP plugin: `emails`. | Later |  |
| `SHUCKSTOP-easystore` | bool | `false` | SHUCKSTOP plugin: `easystore`. | Later |  |
| `SHUCKSTOP-my-book` | bool | `false` | SHUCKSTOP plugin: `my-book`. | Later |  |
| `SHUCKSTOP-elements` | bool | `false` | SHUCKSTOP plugin: `elements`. | Later |  |
| `SHUCKSTOP-8` | bool | `false` | SHUCKSTOP plugin: `8`. | Later |  |
| `SHUCKSTOP-10` | bool | `false` | SHUCKSTOP plugin: `10`. | Later |  |
| `SHUCKSTOP-12` | bool | `false` | SHUCKSTOP plugin: `12`. | Later |  |
| `SHUCKSTOP-14` | bool | `false` | SHUCKSTOP plugin: `14`. | Later |  |
| `SHUCKSTOP-16` | bool | `false` | SHUCKSTOP plugin: `16`. | Later |  |
| `SHUCKSTOP-18` | bool | `false` | SHUCKSTOP plugin: `18`. | Later |  |
| `SHUCKSTOP-20` | bool | `false` | SHUCKSTOP plugin: `20`. | Later |  |
| `INVITES-allow-delete` | bool | `false` | Read by code; defaults file names it `INVITES-allow-delete-include` (bug). | Later |  |
