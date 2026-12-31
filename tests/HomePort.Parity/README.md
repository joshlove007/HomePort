# HomePort.Parity

Black-box parity tests: the same HTTP request goes to a real Organizr container and to HomePort, and the observable
result (status code, headers, cookies, JSON shape) is compared. The test list is in
[docs/spec/compatibility.md](../../docs/spec/compatibility.md).

## Rules

- **Opt-in.** Tests use `[ParityFact]`, which skips unless `HOMEPORT_PARITY=1` is set. CI's default `dotnet test` run
  therefore skips them; they need Docker.
- **Throwaway containers only.** The harness starts its own Organizr containers on free ports, seeds them with fake
  users and removes them afterwards. Never point a test at the owner's dev container on port **8091** or at the NAS.
- **Two baselines:**
  1. The owner's fork built from the commit the spec pins, `2853c13`, straight from its Git URL (reference for MVP
     behavior, including the fork-only Entra and Seerr/Jellyfin SSO).
  2. The official upstream `organizr/organizr` image, for upstream-only behavior.
- **Clean room.** The harness builds the fork image from the Git URL without anyone reading its source. Write tests
  from `docs/spec/` and what the running containers answer, never from Organizr's code.
- Where HomePort deliberately differs (docs/spec/auth-and-sso.md §9), the test asserts the *documented* difference.

## Running

```bash
HOMEPORT_PARITY=1 dotnet test --project tests/HomePort.Parity -c Release
```

Everything else (requirements, what a run does, how answers are compared, the divergence allow-list, case status and
the upstream self-check) is in [docs/parity.md](../../docs/parity.md).

## Layout

| Folder | Holds |
| --- | --- |
| `Harness/` | Docker CLI wrapper, the Organizr containers and their install, HomePort in memory, the shared fixture. |
| `Comparison/` | Response snapshots, `Set-Cookie` parsing, the comparer, rules and `KnownDivergences`. |
| `Cases/` | The compatibility.md §E cases, `CaseNN_...` by area. |
| `HarnessTests/` | Unit tests of the comparison logic; these run in every `dotnet test`. |
