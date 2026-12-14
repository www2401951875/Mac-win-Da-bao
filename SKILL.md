---
name: desktop-release-kit
description: Package Web/Node desktop applications for macOS (WKWebView) and Windows (WebView2 + NSIS) from macOS, and ship zero-token ECDSA-signed delta updates. Use when setting up desktop packaging, restoring startup splash animations, adding Jianying-style auto-update UI, or publishing Windows delta updates from a Mac development environment.
---

# Desktop Release Kit Skill

Read this file before integrating `desktop-release-kit` into any project or building/publishing desktop releases from macOS.

## Core Architecture

1. **Single Config Source (`desktop-kit.json`)**: Never hardcode app names, ports, repo names, or public keys inside `host-win/` or `host-mac/`. Everything is injected at build time via `desktop-host.json` (Windows) and `Info.plist` (macOS).
2. **Public Signed Updates Repo (`updates.repo`)**: Store ONLY signed `update.zip` + `update.json` in a dedicated public GitHub repository so Windows clients need **zero GitHub tokens**. Private source code stays in the main private repository.
3. **Host Self-Updates (`host/<file>`)**: `UpdatePackage.cs` and `AutoUpdater.cs` support replacing locked host files (`<ExeName>.exe`, `<ExeName>.dll`, `Splash.html`, etc.) after process exit using a Unicode-safe PowerShell swap script with automatic `--trial` verification and rollback.

## Critical macOS Cross-Build Rules

- **NEVER rely on Homebrew `dotnet@8`** to build `host-win/DesktopHost.csproj`: Homebrew builds from source without `Microsoft.NET.Sdk.WindowsDesktop`, causing `MSB4019`. Always install Microsoft's official `.NET 8.0 SDK` to `~/.dotnet`:
  ```bash
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --channel 8.0 --install-dir "$HOME/.dotnet"
  ```
- **Always escape `$` as `$$`** when generating NSIS `install.nsh` / `uninstall.nsh` paths.
- **Never commit private keys (`*.pem` private key)** or `desktop-kit.json` if it contains local machine paths/secrets; keep the ECDSA P-256 private key at `~/.config/<slug>/windows-update.pem` with `0600` permissions and remind the user to back it up offline.
- **Keep previous full `.exe` installers** as the baseline for `cli/publish_delta.py`. If `Runtime/node.exe` changes, a full installer is required; all UI, backend, asset, and host `.cs` / `Splash.html` changes can ship via delta updates.

## Integration Checklist

1. Run `python3 cli/init.py --project <dir> --app-name ... --app-id ... --updates-repo ... --create-repo`.
2. Copy or import `ui-react/useDesktopUpdate.ts`, `ui-react/UpdateBadge.tsx`, and `ui-react/ReleaseDialog.tsx` into the frontend header and version dialog.
3. Build macOS app via `bash host-mac/build-mac.sh <project> <project>/desktop-kit.json`.
   - Never kill a running macOS desktop process automatically; replace the `.app` atomically via temp path and remind the user to reopen it if running.
4. Build Windows x64 installer via `python3 cli/build_win.py --project <dir> --base-installer <prev.exe>`.
5. Publish delta updates via `python3 cli/publish_delta.py <prev.exe> <curr.exe> --project <dir> --summary "..." --detail "..." --publish`.
