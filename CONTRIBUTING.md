# Contributing to HomePort

Thanks for helping. HomePort is licensed under Apache-2.0, and it's compatible with Organizr, which is GPL-3.0. To keep
HomePort an original work, we follow a simple clean-room process. **Please read this before you write any code.**

## The clean-room rules

1. **Spec writers** may study Organizr (its source, docs and a running instance) and write down what it does in their
   own words under [`docs/spec/`](docs/spec). The spec describes behavior and interfaces only: routes, inputs, outputs,
   status codes, cookies, settings and the database layout. It never contains Organizr code, pseudo-code that mirrors
   it, copied comments or copied documentation text.
2. **Implementers** work only from `docs/spec/`, the public API documentation of the apps HomePort integrates with
   (Plex, Sonarr, UniFi and so on) and black-box testing. If you write HomePort code, **don't read Organizr's source code**.
   If you need to know something the spec doesn't say, ask for the spec to be extended instead of looking.
3. **Parity is proven with black-box tests:** the same HTTP requests are sent to a real Organizr container and to
   HomePort, and the observable behavior is compared.
4. **No Organizr assets.** Icons and images come from our own work or from permissively licensed sets (with their
   license recorded). Organizr's logo, images, CSS, JavaScript and UI text are never copied.
5. A person can only be in one role for a given area. If you've read Organizr's source for a feature, write or review
   the spec for it, not the code.

## Code style

- Plain ASP.NET Core and Blazor. Straightforward endpoints, clearly named projects, short files.
- No mediator/CQRS/repository layers and no interfaces or generics without a real second implementation.
- Comments only where something isn't obvious.
- Tests use xunit. Add tests for behavior you introduce or fix.

## Getting the code

Clone with `git clone --recurse-submodules`, or run `git submodule update --init` in a clone you already have: the look
HomePort shares with its sibling apps is a git submodule (`external/OwnWaters`). Change it in the
[OwnWaters](https://github.com/joshlove007/OwnWaters) repository, never in HomePort's copy; see
[Shared library](docs/development.md#shared-library).

## Pull requests

All changes go through pull requests to `main`. CI must pass and the PR needs an approving review. Pull requests that
only change documentation (`*.md`, `docs/`, `LICENSE`, `NOTICE`) skip compiling, the tests and the image job. The
`Build` check still runs for them and needs the private names check to pass; the skipped image check counts as passed. Never commit secrets, tokens or real user data (including from an Organizr database).
