# DayBell for Windows — operations guide

## Supported distribution

DayBell is distributed as a self-contained Windows x64 per-user application through GitHub Releases. The installer is `DayBell-Setup.exe`; it includes the .NET runtime and does not require a separate .NET installation.

- Releases: https://github.com/whobscr/daybell-windows/releases
- Installer: `DayBell-Setup.exe`
- Default application directory: `%LOCALAPPDATA%\\Programs\\DayBell`
- Start menu shortcut: `DayBell`
- Desktop shortcut: selected by default during interactive setup
- Installation privileges: current user; administrator rights are not required

The repository is currently distributed unsigned unless signing secrets are explicitly configured. Windows SmartScreen may show an unknown-publisher warning. This is expected for an unsigned build; do not describe the installer as signed.

## Install, update and uninstall

1. Download `DayBell-Setup.exe` from the desired GitHub Release.
2. Run it as the intended Windows user.
3. Keep the desktop shortcut option enabled if desired.
4. Launch DayBell from the desktop or Start menu.

To update, close DayBell and run the newer release installer under the same Windows account. The installer has a stable Inno Setup AppId and remembers the previous installation directory.

Uninstall from **Settings → Apps → Installed apps** or the Start menu uninstall entry. Uninstalling removes the application but intentionally preserves user data.

Do not install DayBell as a Windows service or under a different administrative account: it is an interactive per-user desktop app and uses CurrentUser DPAPI, the current user's Task Scheduler context, tray UI and HKCU startup settings.

## User data, credentials and backup

DayBell stores local state under the current user's LocalAppData scope, not in the application installation directory. The main data root is:

```text
%LOCALAPPDATA%\\DayBell
```

This includes the SQLite database and application settings. Google Calendar OAuth token material is stored under:

```text
%LOCALAPPDATA%\\DayBell\\google-calendar-tokens
```

Credentials are protected with Windows DPAPI CurrentUser. A backup copied to another Windows account or machine is not guaranteed to be decryptable there. Treat the entire data directory as sensitive because it may contain meeting metadata and synchronization state.

Recommended backup procedure:
1. Exit DayBell from the tray menu.
2. Copy `%LOCALAPPDATA%\\DayBell` to an access-controlled backup location.
3. Protect the backup with encryption and retention controls.
4. Restore under the same Windows user profile where possible; validate application startup and account reconnection afterward.

Do not copy the directory while the application is running unless using a SQLite-aware backup mechanism. Never publish database files, OAuth token files, PersonalHub bearer tokens or logs in public issue reports.

## Runtime and networking

DayBell is designed to keep local alarms available without a live PersonalHub connection. PersonalHub remains the authority for confirmed shared meeting state; local SQLite is the immediate working copy. REST is used for mutations and WebSocket is a recoverable event-delivery channel.

Allow outbound HTTPS to the configured PersonalHub host. WebSocket synchronization requires secure WebSocket connectivity to the configured PersonalHub endpoint. Google Calendar functionality additionally requires outbound access to Google's OAuth and Calendar API endpoints when enabled.

The application runs in the signed-in interactive session. Windows Task Scheduler is used for alarm launch/recovery; the app also uses a per-user tray icon, mutex/named-pipe activation, and optional HKCU startup registration. Logging out, terminating the user session, restrictive sleep policies, or vendor-specific firmware behavior can affect alarm delivery.

## Troubleshooting

### SmartScreen says Windows protected your PC

The release may be unsigned. Verify that the installer came from the official repository's Releases page and that the downloaded file is named `DayBell-Setup.exe`. For an unsigned build, SmartScreen may require **More info → Run anyway**. Do not bypass warnings for files from untrusted sources.

### DayBell does not start after installation

- Confirm the installation completed under the same Windows account.
- Try launching `%LOCALAPPDATA%\\Programs\\DayBell\\DayBell.Windows.exe`.
- Check whether another DayBell process is already running in the tray.
- Confirm Windows has not quarantined the executable.
- Capture the exact error and application version before reporting the issue.

### Alarms do not fire

- Keep the Windows user session signed in for the expected interactive alarm experience.
- Check Task Scheduler for the per-user DayBell alarm task.
- Confirm the meeting is enabled and its time zone is correct.
- Test restart and sleep/wake behavior on the actual device; CI cannot validate hardware/firmware wake behavior.
- Remember that missed alarms older than the application's recovery window are intentionally not delivered as stale alerts.

### PersonalHub does not synchronize

- Verify the configured HTTPS base URL and that the long-lived PersonalHub bearer token is valid and has the required scopes.
- Confirm the device has not been revoked in PersonalHub.
- Check network/proxy/firewall access to the PersonalHub HTTPS and WSS endpoints.
- Resolve persisted conflicts in the DayBell conflict center; an aggregate queue pauses after a conflict.

### Google Calendar does not synchronize

- Confirm Google Calendar is connected and a writable calendar is selected.
- Check that projection is enabled; it is opt-in and disabled by default.
- Use manual sync to surface current provider errors.
- Reauthorize if Google access has been revoked. Do not share OAuth token files.

## Release and rollback

Releases are created by pushing a version tag in the form `vMAJOR.MINOR.PATCH`. The GitHub Actions release workflow validates the tag, builds/tests the solution, publishes self-contained win-x64 output and attaches `DayBell-Setup.exe` to a GitHub Release.

For rollback, download the previous known-good release and run its installer. The installer does not automatically downgrade or migrate the user's data backward; before a rollback involving database schema changes, preserve a backup and verify compatibility. Do not assume an older application can read a database written by a newer version.

## Deployment boundary

This repository documents and builds the Windows application; it does not own server provisioning or infrastructure deployment. The central Ansible source of truth is `whobscr/arch-server`, which owns deployment automation for server applications and infrastructure. Long-lived DayBell tokens are created and revoked in PersonalHub. The token is stored locally with DPAPI CurrentUser and must be configured in the intended Windows user's own session.
