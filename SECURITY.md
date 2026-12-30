# Security Policy

## Supported Versions

Security fixes are shipped as new point releases on the latest `1.x` line:

| Version | Supported |
|---|---|
| `1.0.x` | Yes |
| `< 1.0` | No |

## Reporting a Vulnerability

Please **do not** report security vulnerabilities through public GitHub issues.

Instead, report them privately using GitHub's [**Report a vulnerability**](https://github.com/winomaupdate/winoma-update/security/advisories/new) form under this repository's **Security** tab. Include steps to reproduce, the affected version (`winoma-update --version`), and any relevant log lines (with personal paths or machine names redacted).

## Security Model & Scope

- **Official native updaters only:** Winoma Update hosts no package feeds or third-party mirrors. It drives the built-in Windows Update Agent API, Windows' official `winget` client (with SHA-256 verification), Microsoft Office's native Click-to-Run client (`OfficeC2RClient.exe`), and each configured CLI tool's own updater.
- **Least-privilege split architecture:** The TUI and all per-user package updates run under the signed-in user's standard token. Elevation is confined to a single worker process communicating over an ACL-restricted named pipe with mutual PID verification and a fixed operation set.
- **Build provenance:** Release installers are built on GitHub-hosted runners with `SHA256SUMS.txt` and cryptographic GitHub Sigstore build provenance attestations (`gh attestation verify`).
