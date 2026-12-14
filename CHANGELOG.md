# Changelog

All notable changes to **OpenSMB** are documented in this file.

## [v1.5.7] - 2026-12-14

### Fixed
- **Users & Shared Folders Right-Click Crash (`InvalidOperationException`):**
  - Fixed `MainWindow.DataGrid_PreviewMouseRightButtonDown` calling `SelectedItems.Clear()` on single-select DataGrids (`UsersGrid` and `SharesGrid`), which threw `System.InvalidOperationException: Can only change SelectedItems collection in multiple selection modes` when right-clicking an unselected row.
  - Extracted `MainWindow.ApplyRightClickSelection` to assign `SelectedItem` in `Single` selection mode while keeping `SelectedItems.Clear()` + `IsSelected = true` for `Extended` multi-select grids (`SessionsGrid`), covered by an STA regression test in `UpdaterTests`.

## [v1.5.6] - 2026-12-14

### Fixed
- **Windows Account Persistence (`UseWindowsAuth`):**
  - Fixed `ConfigStore.WriteSecuredFile` omitting `UseWindowsAuth` when writing `config.json` to disk, which previously caused imported Windows accounts to reload as `OpenSMB Account` with `Credentials: Not Set` immediately after saving or restarting.
  - Added disk reload verification (`new ConfigStore(path).LoadOrCreateDefault()`) in `CoreSecurityTests`.

### Added
- **Resizable Table Columns & Persistent Layout (`UiLayoutPreferences`):**
  - Enabled interactive column resizing with visible hoverable column dividers (`PART_LeftHeaderGripper` / `PART_RightHeaderGripper`) and horizontal scrolling across **Connected Devices (`SessionsGrid`)**, **Shared Folders (`SharesGrid`)**, and **Users & Access (`UsersGrid`)**, plus a **Reset Column Widths** right-click option.
  - Saved resized column widths and main window size/position/maximized state per Windows user (`HKCU\Software\OpenSMB`), preserving layout across tray hides, restarts, and updates (with off-screen bounds clamping).
  - Moved **Import Windows Users...** to the bottom action bar on the **Users & Access** page.

## [v1.5.5] - 2026-12-14

### Fixed
- **SMB Share Access Regression from `v1.5.3` (`SEC_E_INVALID_TOKEN`):**
  - Fixed `HybridNtlmMechanism.AcceptSecurityContext` returning `NTStatus.STATUS_MORE_PROCESSING_REQUIRED` instead of `NTStatus.SEC_I_CONTINUE_NEEDED` during Type 1 Negotiate, which caused `SMBLibrary.GSSProvider` to emit `NegState.Reject` (`SEC_E_INVALID_TOKEN`) when clients connected to shares in `v1.5.3`.
  - Added full `GSSProvider` SPNEGO (`NegState.AcceptIncomplete` -> `NegState.AcceptCompleted`) + `AuditingNtlmMechanism` regression coverage in `ServiceEngineTests`.

### Added & Improved
- **Session Details — Sticky Accessed Files & Folders Log (Latest-First):**
  - Added `SessionAccessTracker` (`OpenSmbServerEngine` + `ObservableFileStore` hook) to retain up to 100 accessed file and folder paths per active session even after short-lived SMB handles close.
  - **Session Details** now pins the most recently accessed file or folder at the **top** alongside live **`OPEN`** vs **`RECENT`** state badges and activity timestamps.
- **About Page Overhaul & Donate Placeholder:**
  - Refreshed **PageAbout** headline, badges (`LAN NAS • Unlimited Sessions`), **Community & Support** card copy, and **Credits & Licenses** summary.
  - Added a **Donate / Support (Coming Soon)** button on **About**.
- **Documentation & Repository Preview:**
  - Added Dashboard screenshot ([SS-Dashboard-01.png](assets/SS-Dashboard-01.png)) and NAS-focused positioning to `README.md`, plus a known-issue notice on `v1.5.3`.

## [v1.5.3] - 2026-12-14

> **Known Issue (Fixed in [v1.5.5](#v155---2026-12-14)):** `v1.5.3` shipped with an SPNEGO NTLM negotiation regression (`SEC_E_INVALID_TOKEN`) that prevented SMB share access for clients. Upgrade directly to **v1.5.5** or later.

### Added
- **Selective Windows User Account Integration & Import (`UseWindowsAuth`):**
  - Added **Import Windows Users...** to both **Users & Access** and the **Welcome** setup screen, listing enabled local Windows accounts (`NetworkAPI.EnumerateEnabledUsers` + `NetUserGetInfo`) with search filtering, multi-select checkboxes, blank-password warnings, and duplicate detection.
  - Added `HybridNtlmMechanism` (`IntegratedNTLMAuthenticationProvider` via Windows SSPI + `IndependentNTLMAuthenticationProvider` for OpenSMB accounts) so selectively imported Windows accounts authenticate seamlessly with their existing Windows passwords alongside custom OpenSMB accounts — without ever reading, copying, or storing Windows passwords.
  - Enforced strict selective access control: unimported or disabled Windows accounts are denied immediately (`STATUS_LOGON_FAILURE`), while imported Windows accounts integrate fully with per-share permissions, **Brute-Force Auto-Ban Shield**, `Active` toggles, and `.opensmb` backups.
  - Added an **Account Type** column (`Windows Account` vs `OpenSMB Account`) to **Users & Access** and updated the user editor modal to hide password prompts for Windows-authenticated accounts.

## [v1.5.2] - 2026-12-12

### Added
- **Low-Disk Write Protection (`MinFreeDiskGb`) & Drive Free Display:**
  - Added a **Drive Free** column to the **Shared Folders** grid showing remaining free space on each share's host drive.
  - Added a configurable minimum free disk threshold (`0`, `2`, `5`, `10`, `25`, `50 GB`) under **Server Settings**. When free space falls below the threshold, SMB write/create/overwrite requests return `NTSTATUS.STATUS_DISK_FULL` while reads and deletes remain allowed, preventing a full host drive from hanging Windows.
- **Brute-Force Shield (Auto-Ban After Failed Logins):**
  - Wrapped the SMB NTLM authentication mechanism with `AuditingNtlmMechanism` + `BruteForceTracker` to track failed authentication attempts per client IP (`ConnectionRequested` blocks banned IPs immediately; loopback addresses remain exempt).
  - Configurable **Auto-Ban** toggle, max failed attempts threshold, and ban duration in **Server Settings**.
  - Live **Dashboard Alert Banner**, **System Tray** balloon notifications, and a **Currently Auto-Banned IPs** list in **Server Settings** with 1-click **Unban** and **Unban All** controls.
- **2.5 Gbps / 10 Gbps High-Speed Bandwidth Presets:**
  - Expanded **Max Read Speed** and **Max Write Speed** dropdown presets with `150 MB/s`, `200 MB/s`, `250 MB/s (~2 Gbps)`, `300 MB/s (~2.5 Gbps)`, `500 MB/s`, and `1000 MB/s (~10 Gbps)` to support high-speed NICs without artificial 100 MB/s ceilings.
- **Sessions Multi-Select & Details Popup Actions:**
  - Enabled multi-row selection (`Ctrl` / `Shift`) in **Connected Devices**, preserving selected rows during live 1-second refreshes and right-click menu actions.
  - Added **Disconnect** and **Block** action buttons directly inside the **Session Details** popup.

### Changed
- **Sessions UI Polish:** Renamed **Disconnect Selected** -> **Disconnect** and **Disconnect & Block IP** -> **Block** across the toolbar and right-click context menu, and refined the **Session Details** status badge corner radius (`CornerRadius="7"`).
- **Installer Metadata Cleanup:** Updated `installer/OpenSMB.iss` so Windows **Programs and Features** registers the display name cleanly as `OpenSMB` alongside version `1.5.2` for cleaner WinGet upgrades.

## [v1.5.1] - 2026-12-11

### Added
- **Session Details Double-Click Popup (`SessionDetailsOverlay`):** Replaced the bottom raw text strip in Connected Devices with a centered live-updating Session Details modal (triggered via row double-click or right-click -> `View Session Details...`) featuring status badge, 4 summary cards, grouped duplicate open handles (`×N`), color-coded `Read` / `Read/Write` access pills, and `Copy Session Info`.
- **Right-Click Context Menus Across Lists:** Added dark themed right-click `ContextMenu` actions on Connected Devices (`View Session Details...`, `Disconnect Selected`, `Disconnect & Block IP`), Shared Folders (`Edit / Permissions...`, `Copy Network Path`, `Copy Drive Command`, `Open Folder`, `Enable / Disable`, `Remove Share`), and Users & Access (`Edit / Reset Password...`, `Enable / Disable`, `Remove User`).
- **Inline Row Controls in Shared Folders & Users:** Made the `Active` checkbox directly clickable for instant live enable/disable, and added a per-row Trash/Delete icon button while removing redundant bottom `Enable / Disable` and `Remove` buttons.
- **Search & IP Filter Placeholders:** Added `"Search here..."` placeholder watermarks across Shared Folders, Users & Access, and Activity Logs search boxes, plus multi-line example rules in Allowed/Blocked IP Access Control fields.

### Changed & Fixed
- **Fixed Half-Clipped Input Text (`TextBox` & `PasswordBox`):** Removed duplicate border padding inside custom `ControlTemplate`s so single-line fields (`Height="36"`, `ViewportH=34`) render text cleanly without clipping descenders.
- **Unified Control Heights:** Aligned field and button heights (`36px` standard rows, `34px` custom log time-range bar) across Shared Folders, Users & Access, Activity Logs, and Server Settings (`Sharing Port` vs `Network Address`).
- **Fixed Empty Shares/Users List on Service Boot Race:** `SmbHostWorker` now starts the Named Pipe control server alongside SMB engine initialization, and `MainWindow` automatically tracks `_configLoaded` and syncs config as soon as the service becomes reachable.
- **Interactive Cell Double-Click Guard:** Double-clicking `Active` checkboxes or row delete icons no longer triggers row edit modals accidentally.

## [v1.5.0] - 2026-12-11

### Added
- **Live 10-Minute Disk Throughput Graph:** Added a real-time Read & Write speed chart on the Dashboard plotting the last 10 minutes at 1-second resolution with gradient fills and dynamic scaling.
- **Persistent Activity Logs Across Restarts & Updates:** `RollingFileLoggerProvider` now restores prior entries from `%ProgramData%\OpenSMB\logs\opensmb-*.log` into the 5,000-line live buffer at startup so log history stays visible after restarts or updates.
- **Log Time Range Filtering (Preset & Custom):** Filter Activity Logs by `All Recorded`, `Last 15 Minutes`, `Last 1 Hour`, `Last 24 Hours`, `Last 7 Days`, or a `Custom Range...` with From/To date and `HH:mm` time pickers.
- **Hybrid IP Access Control (Allow + Block Together):** Configure Allowed IPs/Subnets and Blocked IPs/Subnets simultaneously (e.g., allow `192.168.1.0/24` while blocking `192.168.1.50`), with block rules always taking priority and automatic migration from v1.4 rules.

### Changed & Fixed
- **1-Second Realtime Sessions:** Tightened live polling to 1 second so connected devices refresh automatically and removed the redundant `Refresh` button from Sessions.
- **No-Clip Sessions Grid Sizing:** Updated minimum window width (`980px`), sidebar width (`240px`), and proportional column sizing so `Connected (UTC)` and `Open Files` remain visible even at minimum window size.
- **Unified Rounded Input Fields & Compact Settings:** Applied `CornerRadius="8"` styling across `TextBox`, `PasswordBox`, `ComboBox`, and `DatePicker`, tightened field spacing, and moved wide side-column field hints into compact hover/click `?` info buttons with dark popovers.

## [v1.4.7] - 2026-12-10

### Added
- **Encrypted Config Backup & Restore:** Export and restore password-protected `.opensmb` backups using PBKDF2-SHA256 + AES-256-GCM for easy PC migration.
- **Bandwidth Throttling (MB/s Limits):** Live-configurable `Max Read Speed` and `Max Write Speed` limits in Server Settings.
- **Disconnect & Block IP:** One-click button in Sessions to disconnect a client and add its IP to the live blocklist.
- **Dashboard Share Selector:** Pick any shared folder directly in Quick Connect to preview and copy its exact UNC path and `net use` command.
- **Column Header Sorting:** Click any column header in Sessions, Shared Folders, or Users & Access to sort ascending/descending.
- **Improved About Page:** Redesigned hero card, system summary, runtime detection status, and direct GitHub issue/community links.

### Changed & Fixed
- **Stale Share ACL Cleanup:** Deleting a user now automatically removes that username from all share `ReadOnlyUsers` and `ReadWriteUsers` lists (enforced in both UI and `ConfigStore`).
- **Streamlined Auto-Refreshing Activity Logs:** Simplified log filters to 5 complete categories (`All Events`, `Errors & Warnings`, `Connections & Security`, `File Activity`, `Server & System`) and enabled 2-second live auto-refresh (removed manual `Refresh Logs` button).
- **Exact Port 445 Button States:** `Use OpenSMB on Port 445` is enabled only when Windows occupies Port 445; `Restore Built-in Windows Sharing` is enabled only when Windows is not occupying Port 445.
- **Default Tray Autostart:** `Start OpenSMB minimized in System Tray when Windows starts` is now enabled by default on fresh setups.

## [v1.4.6] - 2026-12-10

### Added
- **Auto-Relaunch After In-App Update:** In-app updates pass `/SILENT /LAUNCH=1` to `OpenSMB-Setup.exe` so OpenSMB Dashboard reopens automatically when the update finishes.
- **Smart Slim/Full Update Selection:** Automatically downloads `OpenSMB-Setup-Slim.exe` (~3.2 MB) when global `.NET 8 Desktop Runtime` is detected on the PC, and falls back to standalone `OpenSMB-Setup.exe` (~69.6 MB) when it is not.
- **Clean Upgrade File Swap:** Added `[InstallDelete]` for `{app}\Service` and `{app}\UI` in `OpenSMB.iss` so switching between Full and Slim builds leaves zero stale runtime DLLs while keeping `%ProgramData%\OpenSMB` intact.

## [v1.4.5] - 2026-12-10

### Added
- **Complete Activity Log Type Filters:** Added dedicated filter options in Activity Logs for `Info Only`, `Warnings Only`, `Errors Only`, `Warnings & Errors`, `Connections & Auth`, `Security & Blocked IPs`, `File Activity ([FILE])`, and `Server, Shares & Config`.
- **Port 445 Active Button State:** `Use OpenSMB on Port 445` in Server Settings is now automatically disabled (`OpenSMB Active on Port 445`) whenever OpenSMB is actively running on Port 445.

## [v1.4.0] - 2026-12-10

### Added
- **IP Access Control:** Allowlist or Blocklist by single IP address or CIDR subnet (e.g. `192.168.1.0/24`), applied live without restarting the server.
- **Live Transfer Throughput & File Audit:** Real-time Read/Write speed (`KB/s` / `MB/s`) and Total Sent/Received counters on the Dashboard, plus `[FILE]` audit logs for file creation, overwrite, deletion, and rename.
- **Idle Connection Timeout:** Configurable inactivity timeout (`Never`, `15m`, `30m`, `60m`, `120m`) in Server Settings.
- **Search & Log Filters:** Live search across Shared Folders and Users & Access, plus keyword and category filtering in Activity Logs.
- **Rich Open Files Info:** Displays `Read`/`Write` access mode and open duration per open file handle in Sessions.
- **Tray Autostart:** Option to launch OpenSMB minimized in the System Tray on Windows startup (`--minimized`).
- **Slim Installer Variant:** Added framework-dependent `OpenSMB-Setup-Slim.exe` (`3.20 MB`) alongside standalone `OpenSMB-Setup.exe` (`69.62 MB`).
- **Tests & CI/CD:** Added `tests/OpenSMB.Tests` (19 xUnit tests) and GitHub Actions CI + tag-based Release workflows.

### Fixed
- Handled unelevated ACL directory creation safely in `ConfigStore.EnsureSecureDirectory` during non-admin test runs.

## [v1.3.0] - 2026-12-10

### Added
- **DPAPI Credential Encryption & Strict ACLs:** Passwords are encrypted at rest using Windows DPAPI (`LocalMachine`) in `%ProgramData%\OpenSMB\config.json` with `SYSTEM` + `Administrators` NTFS permissions, and stripped from IPC responses.
- **First-Run Setup Wizard:** Removed default `admin` / `ChangeMe123!` credentials and open `Public` share; guided initial account creation on first launch.
- **NTLM Rate Limiting:** Built-in brute-force protection (`10` attempts per `5` minutes).
- **Per-User Share Permissions:** Added per-user `No Access` / `Read-Only` / `Read & Write` policy editor.
- **Zero-Reload Live Updates:** User, share, and permission edits apply live without dropping active client sessions.
- **Dedicated Sessions & Activity Logs Pages:** Added client disconnect button, open file paths, rolling daily logs, and sanitized diagnostics ZIP export.
- **In-App GitHub Updater:** Automatic update check with Skip, Remind Later, One-Click Update, and SHA-256 verification.
- **Licensing & Size Optimization:** Added MIT `LICENSE`, `THIRD-PARTY-NOTICES.md` (`LGPL-3.0-or-later` compliance with unmerged `SMBLibrary` DLLs), and stripped unused satellite resource packs.

## [v1.2.0] - 2026-12-09

### Added
- Smart seamless upgrade mode in `OpenSMB.iss` preserving existing shares, users, and Port 445 settings.
- Single-instance UI guard (`Global\OpenSMB.UI.SingleInstance`) and System Tray icon with quick-action menu.
- Share path normalization in `OpenSmbServerEngine`.

## [v1.1.0] - 2026-12-09

### Added
- Multi-session stress-testing console tool (`tools/OpenSMB.StressTest`).
- UI and installer refinements.

## [v1.0.0] - 2026-12-09

### Added
- Inno Setup 6 single-executable Windows installer (`OpenSMB-Setup.exe`) and `Build-Installer.ps1`.

## [v0.1.0] - 2026-12-08

### Added
- Initial `.NET 8` solution (`OpenSMB.Core`, `OpenSMB.Service`, `OpenSMB.UI`) with `SMBLibrary` SMB2/3 server and Port 445 scripts.
