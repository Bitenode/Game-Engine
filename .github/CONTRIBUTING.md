# Contributing to Game Engine (Engine 1.0.2 Orrery)

Thank you for your interest in contributing. This project is **MIT-licensed**; see [LICENSE](../LICENSE).

## Ways to contribute

* **Bug reports** — reproducible steps, logs, and version info ([issue template](https://github.com/Bitenode/Game-Engine/issues/new/choose))
* **Feature ideas** — describe the problem and proposed workflow
* **Documentation** — fixes and clarifications in `Game-Engine/Docs/`
* **Code** — bug fixes, tests, and focused features via pull request
* **Community** — help others on [Discord](https://discord.gg/KTVjHfFfP2)

Please read the [community guidelines](CODE_OF_CONDUCT.md) and [SECURITY.md](SECURITY.md) before participating.

## Development setup

### Prerequisites

* **.NET 9 SDK**
* **Windows** (primary editor target), **macOS**, or **Linux** for desktop editor/player
* **IDE**: Visual Studio 2022 17.8+ or JetBrains Rider (recommended)
* Optional: **.NET workloads** for Android / Xbox hosts (see [Build Settings](../Game-Engine/Docs/12_Build_Settings.md))

### Build and run the editor

From the repository root:

```bash
dotnet build Game-Engine/Game_Engine.csproj -c Debug
dotnet run --project Game-Engine/Game_Engine.csproj -c Debug
```

Or open `Game-Engine/Game_Engine.sln` and set **Game_Engine** as the startup project.

### Run tests

```bash
dotnet test Engine.Tests/Engine.Tests.csproj -c Debug
```

Add tests in `Engine.Tests/` for deterministic core logic (serialization, networking helpers, asset formats) when your change touches those areas.

### Player

```bash
dotnet build Engine.Player/Engine.Player.csproj -c Debug
```

## Project layout (short)

| Path | Purpose |
|------|---------|
| `Game-Engine/` | Editor app (`Game_Engine`), `Core/` runtime, `Views/` UI |
| `Game-Engine/Docs/` | Engine and editor guides (start with [01 — Overview](../Game-Engine/Docs/01_Engine_Overview.md)) |
| `Engine.Player/` | Desktop player |
| `Engine.Player.Android/`, `Engine.Player.XboxUwp/`, `Engine.Player.Gdk/` | Platform hosts |
| `Engine.Tests/` | xUnit tests |

## Pull request guidelines

1. **Discuss large changes** — open an issue or ask on Discord before multi-week refactors.
2. **Keep PRs focused** — one logical change per PR when possible.
3. **Describe behavior** — what changed, why, and how you tested (editor, play mode, player, tests).
4. **Match existing style** — nullable enabled, minimal scope, follow patterns in surrounding files.
5. **Update docs** — user-visible editor or API changes should update `Game-Engine/Docs/` in the same PR when practical.
6. **No secrets** — do not commit `.env`, keys, tokens, or personal paths.
7. **License** — by contributing, you agree your contributions are licensed under the project MIT license.

### Code conventions (summary)

* Prefer **small, correct diffs** over drive-by refactors.
* **Comments** only for non-obvious behavior.
* **Inspector / editor UX** — follow patterns in `Game-Engine/Views/Inspector/` when touching the Inspector.
* **Unsafe code** — required for OpenGL interop; keep it localized.
* **Standard Assets** — avoid breaking shipped sample paths under `Game-Engine/Standard Assets/` without migration notes.

## Issues

Use the GitHub issue templates when possible:

* **Bug report** — reproduction, expected vs actual, environment
* **Feature request** — problem statement and use case
* **Documentation** — what is unclear or wrong

Search existing issues before filing duplicates.

## Community

* **Discord**: https://discord.gg/KTVjHfFfP2  
* **Community guidelines**: [.github/CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)

Maintainers may close issues or PRs that are out of scope, duplicate, or do not meet these guidelines. That is not personal — it keeps the project tractable.