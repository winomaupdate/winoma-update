# <img src="assets/icon.svg" width="32" height="32" align="absmiddle" alt=""> Winoma Update

**Winoma Update** brings Windows Update, `winget` apps, Microsoft 365 (if installed), and AI coding CLI tools (if installed) into one calm, observable screen.

It only updates software already on your PC, and drives each platform's **official native updater** directly — the built-in Windows Update service, `winget`, Office's own Click-to-Run updater (`OfficeC2RClient.exe`), and each CLI tool's built-in self-updater — with no third-party feeds or custom package sources.

### Why this exists

Keeping a Windows PC up to date shouldn't take four separate chores, or leave you staring at `0%`.

* **One window for everything:** Windows Update, apps, Office and AI coding tools on a single page, one line per item.
* **See what's really happening:** Live install stages, logs, CPU and disk activity, plus which program is holding a file open if an install stalls.
* **Office without the ambush:** If Microsoft 365 / Office is installed, checks your configured Microsoft update channel and runs Office's native updater so Word doesn't interrupt you with an update dialog.
* **AI coding tools ready before you start:** Runs the built-in updater for whichever of Claude Code, Codex, OpenCode and Antigravity CLI you have installed, before you're mid-session.
* **Optional background pre-fetch:** Caches Windows Update checks and pre-downloads `winget` app installers in the background so they're ready when you open the window. It never installs anything on its own.

Inspired by [Omarchy](https://omarchy.org/)'s one-command updater. Built with Gemini and Claude. Not affiliated with Omarchy or Microsoft.

### Built for an active desktop

- **Respects your open apps:** Running apps get 10 seconds' notice and are asked politely to close (the same way Windows asks at sign-out — never force-killed). If an app has unsaved work or you're actively working inside a terminal or editor, its update is **scheduled** to run automatically after you close it.
- **Leaves your desktop tidy:** Reopens apps that were open before the update, and closes unwanted "welcome" windows launched by installers that weren't open before.

---

## Requirements

- **Windows 11** (`x64` or `ARM64`)
- **App Installer (`winget`)** — pre-installed on Windows 11 (available from the Microsoft Store if missing)
- **.NET 10 SDK** — *only* needed if you build from source (the release installer is self-contained)

---

## Installation

### Install with `winget` (recommended)

```powershell
winget install WinomaUpdate.WinomaUpdate
```

Installs per-user for `x64` or `ARM64` with all optional features off by default — no admin rights or .NET SDK required. Add `--interactive` to choose optional features in the setup wizard instead:

```powershell
winget install WinomaUpdate.WinomaUpdate --interactive
```

### Download the installer

Alternatively, download `WinomaUpdate-<version>-x64-setup.exe` (or `arm64-setup.exe` for ARM64 PCs) from [Releases](https://github.com/winomaupdate/winoma-update/releases) and run it — no admin rights or .NET SDK required.

> [!NOTE]
> **The installer isn't code-signed yet.** Windows SmartScreen may show an "unknown publisher" warning when you run it. Only download it from this repo's [Releases](https://github.com/winomaupdate/winoma-update/releases) page.
>
> To check your download, compare its hash with `SHA256SUMS.txt` in the release:
>
> ```powershell
> Get-FileHash .\WinomaUpdate-1.0.0-x64-setup.exe
> ```
>
> Or use the [GitHub CLI](https://cli.github.com) to confirm it was built from this repo:
>
> ```powershell
> gh attestation verify .\WinomaUpdate-1.0.0-x64-setup.exe --repo winomaupdate/winoma-update
> ```
>
> If you'd rather not run an unsigned installer, you can build from source below.

During setup you can optionally enable any of three opt-in features (all off by default):
- **Background pre-fetch (`prefetch`):** The background task runs every 4 hours, at sign-in and after sleep at low priority (skipped when Battery Saver is on); app installer downloads only happen on mains power and unmetered networks.
- **Optional Windows preview updates (`optional_wu`):** Install monthly non-security preview updates from Windows Update instead of only listing them.
- **Windows Update drivers & firmware (`drivers`):** Install hardware drivers and firmware offered by Windows Update instead of skipping them.

For unattended / command-line installation:

```powershell
# Default install (all optional features off)
.\WinomaUpdate-<version>-x64-setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART

# Opt in to any combination of optional features via /TASKS (prefetch, optional_wu, drivers)
.\WinomaUpdate-<version>-x64-setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS="prefetch,optional_wu"
```

### Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) (and [Inno Setup 6.3+](https://jrsoftware.org/isinfo.php) if you also want to compile the setup `.exe`):

```powershell
git clone https://github.com/winomaupdate/winoma-update.git
cd winoma-update
dotnet publish src/WinomaUpdate.csproj -c Release -r win-x64 -o publish/win-x64

# Optional: compile the Windows installer (outputs to dist/)
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\winoma-update.iss
```

### First run

- Press the **Windows key**, type **Winoma Update**, and press **Enter** — or run `winoma-update` from any new PowerShell / terminal window.
- Preview what's pending without changing anything or triggering UAC:
  ```powershell
  winoma-update --dry-run
  ```
- Want to test with just a single app first? Run:
  ```powershell
  winoma-update --only <part-of-app-id>
  ```

### Updating or uninstalling

- **Update Winoma Update:** Run `winget upgrade WinomaUpdate.WinomaUpdate`, or run the latest installer from [Releases](https://github.com/winomaupdate/winoma-update/releases). Your own `settings.json` in `%LOCALAPPDATA%\winoma-update` is kept.
- **Uninstall completely:** Run `winget uninstall WinomaUpdate.WinomaUpdate`, uninstall **Winoma Update** from **Windows Settings → Apps → Installed apps**, or run silently from the command line:
  ```powershell
  "%LOCALAPPDATA%\Programs\winoma-update\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
  ```
  This removes the app (`%LOCALAPPDATA%\Programs\winoma-update`), the Start Menu shortcut, the user `PATH` entry, the Installed apps entry, the background scheduled task (if enabled), any pending `RunOnce` entry, its logs and caches in `%LOCALAPPDATA%\winoma-update`, and restores `winget`'s default downloader setting if Winoma Update changed it.

---

## What a run looks like

Colours have one consistent meaning across the whole screen:

| Colour | Meaning |
|---|---|
| **Cyan** | Happening right now (with a live step & disk/CPU status line directly underneath) |
| **Green** | Updated by this run. Nothing green at the end means nothing needed updating |
| **Yellow** | Waiting on you (an app is in use, about to be asked to close, or a restart is needed) |
| **Red** | Failed (with the reason shown directly underneath) |
| **Grey** | Already up to date, queued or skipped |

### Keyboard shortcuts

| Key | Action |
|---|---|
| **`1` – `9`** | **Update an in-use app now:** asks the numbered app politely to close, updates it, and reopens it |
| **`Esc`** | **During a run:** stops starting new installs after the current one finishes. **When done:** closes the window. `Ctrl+C` does the same |
| **Mouse** | **When done:** drag to select text, then right-click or `Ctrl+C` to copy it. Off during a run, because a click would freeze the page |
| **`L`** | Opens the run log in Notepad, or prints it when running inside a terminal |
| **`F`** | Forces a fresh online check with Microsoft if a recent background search was used (when finished) |
| **`Ctrl+X`** | Restarts the apps that were updated while open, so they switch to the new version, then closes the window (when finished; without such apps it only closes). They are asked politely: if one stays open or cannot be opened again, the window stays and says so |
| **`R`** | Restarts Windows immediately (only active when an update requires a restart) |

Inside a terminal, `winoma-update` ends by itself when it is done. It only waits for a key when there is still something to choose: an app in use that you can update now, or a restart.

Closing the window while an administrator install is already underway lets that running install finish cleanly in the background rather than cutting it off mid-install.

---

## How your apps & Windows updates are handled

### Open apps & scheduled updates

- **Polite close first:** Open apps get a 10-second countdown (unless `--yes` is passed) and are asked to close cleanly via the Windows Restart Manager — never force-terminated.
- **If an app refuses to close or you're working in it:** Its update is **scheduled**. A silent, windowless helper waits in the background (without CPU polling) until you close the app, installs the update, and shows a quiet Windows notification.
  - If you sign out or restart first, a `RunOnce` entry resumes waiting at your next sign-in.
  - Apps that require administrator rights are **never** auto-elevated in the background (no surprise UAC prompts out of nowhere); instead, you get a notification when the app closes, and the next Winoma Update run installs it.
- **Browsers & background utilities (`keepOpen`):** Chrome, Firefox, Brave, Vivaldi, Zen Browser, and AutoHotkey update cleanly while open and switch to the new version the next time you restart them. `Ctrl+X` at the end of the run does that for you. AutoHotkey comes back with the same scripts; a browser opens the way it always does, so with your tabs only if it is set to continue where you left off. Programs running as administrator are left for you to restart, and AutoHotkey v1 scripts are left alone when only v2 was updated.
- **Self-updating apps (`selfClosing`):** OneDrive refuses external close requests; its own installer swaps and restarts it automatically.
- **Terminals & editors:** Command-line tools are never closed. Windows Terminal, VS Code and T3 Code wait until you aren't running programs or coding agents inside them (or press their number key to close, update, and reopen them immediately).
- **Pinned apps:** Anything you've pinned with `winget pin add` is automatically respected and skipped.

### Microsoft 365 / Office

- **Only runs when Office is installed:** If Click-to-Run Office (Microsoft 365, Office 2019 and later) is not installed on your PC — or if Office's own updates are switched off — nothing is checked, downloaded, or shown.
- **Native Click-to-Run updater:** Neither Windows Update nor `winget` updates Click-to-Run Office, so Winoma Update checks Microsoft's Office CDN for your configured update channel and runs Office's own built-in `OfficeC2RClient.exe` updater natively.
- **Open documents are safe:** Word, Excel, Outlook and the others are asked to close like any other app, and never forced. If one stays open, the update waits and is offered again.
- To leave an installed copy of Office alone, add `"Microsoft.Office.ClickToRun": { "skip": "updates itself" }` to `packages`.

### Command-line tools with their own updater

Some tools are installed by their own script, so `winget` does not know them. Every run lets them update themselves and shows what changed: **Claude Code**, **Codex** (from OpenAI's installer or npm), the **Antigravity CLI** and **OpenCode** out of the box. Running copies are not closed; they switch over when you restart them. Add more under `tools` in your `settings.json`; a tool that is not installed is not mentioned and nothing is started for it. Settings you leave out keep their built-in value:

```jsonc
"tools": {
  "My tool": { "exe": "%USERPROFILE%\\bin\\mytool.exe", "version": ["--version"], "update": ["update"] },
  "Claude Code": { "skip": "managed manually" }
}
```

`update` must check first, need no answers, and exit with 0 when there is nothing new. If another program does the updating, name it in `updater`. If that one would install the same version again, as npm does, `latest` is how to make it print the newest version; `update` then only runs when that differs:

```jsonc
"My npm tool": { "exe": "%APPDATA%\\npm\\mytool.cmd", "updater": "npm.cmd", "latest": ["view", "mytool", "version"], "update": ["install", "-g", "mytool@latest"] }
```

### Windows Update

- Uses the built-in Windows Update service at foreground priority so updates aren't background-throttled.
- **Optional and preview updates** are only listed by default (previews usually need a restart of their own, about once a month). Opt in during installation (or via `/TASKS=optional_wu`), or set `"optional": true` in `settings.json`. Two kinds are always listed and left to Windows Settings: updates that ask questions while installing, and a new Windows version offered as optional.
- **Drivers & firmware are skipped by default:** Hardware drivers, GPU packages, and BIOS/firmware updates happen far less frequently than everyday OS and app updates and carry higher risk, so they are intentionally left to dedicated tools rather than bundled into a daily updater. (If you still want Windows Update drivers included, opt in during installation via `/TASKS=drivers` or set `"drivers": true` in your `settings.json`.)
- **Transient failures** are automatically retried once during the same run.
- **Agreements & direct downloads:** Update license agreements (Windows Update EULAs and `winget` package agreements) are accepted automatically. On first run, if you haven't chosen a custom `winget` downloader, Winoma Update sets `network.downloader = "wininet"` in `winget`'s `settings.json` (saving a `.bak-winoma-update` backup) because Windows Delivery Optimization can stall for 60 seconds per app before falling back to direct HTTPS.

---

## Settings (`settings.json`)

Sensible defaults are built into the program ([`rules.json`](rules.json) in the source). For your own settings, which stay when you update Winoma Update, create:

```text
%LOCALAPPDATA%\winoma-update\settings.json
```

Your file is applied on top of the built-in defaults at startup. A setting you write replaces the built-in value, lists included; whatever you leave out keeps it. `null` puts a setting back to normal: `"Microsoft.Edge": { "skip": null }` stops skipping Edge. Standard `//` comments and trailing commas are allowed. A setting name that does not exist is refused, and nothing is updated until it is corrected.

Winoma Update only reads this file, never writes it, and uninstalling leaves it in place. The rest of that folder is the app's own: `logs`, `cache` (safe to delete) and `state` (updates waiting for their app to close).

### Example `%LOCALAPPDATA%\winoma-update\settings.json`

```jsonc
{
  "packages": {
    // Never update a specific app through Winoma Update
    "SomeVendor.SomeApp": {
      "skip": "managed manually"
    },

    // Update while running instead of closing first
    "SomeVendor.OverlayTool": {
      "keepOpen": true
    },

    // Restore a config file that an app's installer deletes on upgrade
    "Zen-Team.Zen-Browser": {
      "keepOpen": true,
      "preserve": ["C:\\Program Files\\Zen Browser\\distribution\\policies.json"]
    },

    // Keep a Windows service's startup type (Manual/Disabled) and stopped/running state across upgrades
    "Surfshark.Surfshark": {
      "services": ["Surfshark Service"]
    }
  },
  "hosts": {
    // Use "*" (or your PC's name from $env:COMPUTERNAME) for machine-level options
    "*": {
      "drivers": true
    }
  }
}
```

### All available `packages` rule fields

| Field | Type | What it does |
|---|---|---|
| `skip` | `string` | Skips this package and displays the reason string |
| `keepOpen` | `bool` | Updates underneath the running app without closing it first |
| `selfClosing` | `bool` | Leaves the app open because its own installer closes and restarts it cleanly |
| `show` | `bool` | Lists the app even when it is already up to date (grey); normally only apps with an update are listed |
| `order` | `int` | Install order (`0` default; `90+` waits until all normal system and user updates have finished) |
| `busy` | `string[]` | Child process names that mean the app is actively in use (`["*"]` = any non-shell child process) |
| `skipWhile` | `string[]` | Defers the update whenever any of these process names are running anywhere in your session |
| `processes` | `string[]` | Extra process names belonging to this app when its install directory isn't registered in Windows |
| `watch` | `string[]` | Extra folders to watch for live file-write progress |
| `preserve` | `string[]` | File paths to back up in memory before the upgrade and restore if the installer deletes them (with your own rights for a per-user app) |
| `services` | `string[]` | Windows service names whose startup mode and running/stopped state should be restored after the upgrade. This needs admin rights, also for a per-user app |

### All available `hosts` rule fields

| Field | Type | What it does |
|---|---|---|
| `drivers` | `bool` | Also install driver and firmware updates offered by Windows Update (`false` by default; can also be enabled during installation). With `optional`, that includes optional drivers |
| `optional` | `bool` | Install optional and preview updates (`false` by default; can also be enabled during installation) |

---

## Command-line options

| Option | Description |
|---|---|
| `--dry-run` | Lists pending Windows and app updates without changing anything or asking for UAC |
| `--only id1,id2` | Only considers apps whose `winget` ID contains one of the given strings |
| `--now` | Immediately asks in-use apps to close, updates them, and reopens them instead of scheduling for later |
| `--yes`, `-y` | Skips the 10-second notice before asking open apps to close |
| `--fresh` | Asks Microsoft online right now, ignoring any background search from the last 6 hours |
| `--no-windows` | Skips Windows Update |
| `--no-apps` | Skips `winget` app updates |
| `--window` | Opens in a separate classic console window instead of the current terminal (the Start Menu shortcut always uses its own window) |
| `--prepare` | Runs the headless background search & pre-download pass (used by the scheduled task) |
| `--version`, `-V` | Shows the version |
| `--help`, `-h` | Shows the options |

When standard output is redirected/piped, Winoma Update automatically outputs plain text lines instead of opening a TUI window. An option it does not know is refused, and nothing is updated.

Exit code `0` means success, `1` that an update or check failed or it could not start, `2` a wrong option, and `130` that you stopped it early.

---

## Troubleshooting

| Symptom | What to do |
|---|---|
| `"needs admin rights"` shown on items | The UAC prompt was declined: Windows Update and system-wide apps were skipped, while per-user apps still updated normally |
| An app update fails | Press **`L`** at the end of the run, or check `%LOCALAPPDATA%\winoma-update\logs` (`<time>.log`, `<time>-admin.log`, and `installer-<id>.log`) |

---

## How it works under the hood

- **Split user / admin architecture (`src/Worker.cs`):** The UI runs as your normal user account and launches a single elevated worker process over a private named pipe (verifying client/server PIDs on both ends) with a fixed set of operations. System-wide apps and Windows Update take turns in the elevated lane, except Defender signatures, which install alongside as soon as they are downloaded; per-user apps run in your normal user lane simultaneously, so per-user installs never leave admin-owned files in your user profile.
- **From an administrator terminal (`src/AsUser.cs`):** This works too, without a UAC prompt. A hidden copy with your normal rights then does the per-user installs and tools, and what Winoma Update itself wrote is given back to your account at the end.
- **Parallel lanes & MSI coordination (`src/Runner.cs`):** Up to 4 app downloads run ahead of two concurrent install lanes (one system-wide, one per-user). MSI-based installers (`Msi`, `Wix`, `Burn`) automatically share a machine-wide turn lock because Windows Installer only allows one active MSI transaction at a time.
- **Pre-download cache (`src/Winget.cs`, `src/Prepare.cs`):** Pre-downloaded installers are hashed with SHA-256 and placed in `%TEMP%\WinGet\<Id>.<Version>\<sha256>`, where `winget` checks first and re-verifies the hash before installing.
- **Version verification:** `winget` reporting success isn't always proof an app actually updated; Winoma Update re-scans installed versions afterwards to confirm.
- **Explorer relaunch (`src/Apps.cs`):** Reopened desktop apps are started through `explorer.exe` so GUI/Electron apps don't inherit the updater's console handle.
