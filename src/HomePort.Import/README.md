# HomePort.Import

The Organizr importer: reads a copy of `organizr.db` and `config.php` and turns them into HomePort entities, with a
dry-run report first. This is the only code that knows Organizr's storage format. What it maps where, and how to run
it, is in [docs/import.md](../../docs/import.md); keep that in step with `SettingsMap.cs`. `SettingsMap` is also what
the web app's `/api/v2/config` routes translate through (both ways), so it stays the single place that says which
config key lives in which settings section, secret or homepage widget.

- Work **only from `docs/spec/data-model.md`** and the rest of `docs/spec/`. The clean-room rule from
  [CONTRIBUTING.md](../../CONTRIBUTING.md) applies: never read Organizr's source code.
- `config.php` is parsed with a small tokenizer for the array literal it contains (`PhpConfigParser`). It is never executed.
- The database is copied with SQLite's online backup API (`OrganizrSnapshot`) and only the copy is read.
- Imported secrets are re-protected with `SecretStore` straight away; nothing is kept in Organizr's encryption (`OrganizrCrypto` only decrypts).
- `OrganizrImport` runs the whole import in one transaction; a dry run rolls it back and returns the same `ImportReport`.
- `SecretsInUse` is the one list of imported secrets HomePort reads; anything else the import keeps is "kept but
  unused". `SettingsMap.Ignored` lists the Organizr settings HomePort doesn't act on, for the report.
- Tests use a synthetic fixture database built from the spec. Never commit a real Organizr database, config or export.