# Security Policy

## Supported versions

Security fixes are intended for the **active development branch** and the latest tagged release when applicable. Older branches may not receive patches.

| Version / branch        | Supported |
|-------------------------|-----------|
| `main` (or default)     | Yes       |
| `CPU-To-GPU-Rendering-Staging` and other feature branches | Best-effort only |
| Released **Engine 1.0 Orrery** builds | Yes, when tied to a release tag |

If you are on a fork or an old snapshot, please reproduce issues on the latest `main` before reporting.

## Reporting a vulnerability

**Please do not open a public GitHub issue** for security vulnerabilities (editor, player, networking, script compilation, asset loading, etc.).

### Preferred: GitHub private reporting

If this repository has [private vulnerability reporting](https://docs.github.com/en/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/privately-reporting-a-security-vulnerability) enabled:

1. Open the repository on GitHub.
2. Go to **Security** → **Report a vulnerability**.
3. Describe the issue, impact, and steps to reproduce.

### Alternative

If private reporting is not available, contact maintainers through **[Discord](https://discord.gg/KTVjHfFfP2)** via a moderator (ask for a private channel). Include:

* Component (editor, `Engine.Player`, Android/Xbox host, networking, etc.)
* Affected version or commit hash
* Steps to reproduce and proof-of-concept if possible
* Impact assessment (data loss, RCE, crash-only, etc.)

## What to expect

* Acknowledgement within a reasonable time (goal: **7 days**; may vary for volunteer-maintained projects).
* We may ask for clarification or a minimal repro project.
* We aim to coordinate disclosure after a fix is available or a mitigation is documented.

## Scope

**In scope** (examples):

* Remote code execution or arbitrary file access via project assets, scripts, or network packets
* Editor or player crashes that indicate memory corruption exploitable beyond denial of service
* Authentication or transport flaws in built-in networking when used as documented
* Unsafe deserialization or path traversal when loading project/scene assets

**Generally out of scope**:

* Crashes that require a malicious project the user explicitly opened (treat as untrusted content unless the engine should sandbox it)
* Denial of service from extremely large assets without a reasonable size guard (still welcome as a **bug report**)
* Vulnerabilities in third-party dependencies — please report upstream; tell us so we can bump versions
* Social engineering, physical access, or issues in your game’s own scripts under `Assets/`

## Safe harbor

We appreciate responsible disclosure. We will not pursue legal action against researchers who report issues in good faith and avoid privacy violations, destruction of data, or disruption of services beyond what is needed to demonstrate the problem.

## Security-related code of conduct

Do not post working exploits, stolen tokens, or user data in public issues, Discord, or pull requests. See [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).