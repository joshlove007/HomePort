# HomePort.Import

The Organizr importer: reads a copy of `organizr.db` and `config.php` and turns them into HomePort entities, with a
dry-run report first. This is the only code that knows Organizr's storage format.

- Work **only from `docs/spec/data-model.md`** and the rest of `docs/spec/`. The clean-room rule from
  [CONTRIBUTING.md](../../CONTRIBUTING.md) applies: never read Organizr's source code.
- `config.php` is parsed with a small tokenizer for the array literal it contains. It is never executed.
- Imported secrets are re-protected with `SecretStore` straight away; nothing is kept in Organizr's encryption.
- Tests use a synthetic fixture database built from the spec. Never commit a real Organizr database, config or export.
