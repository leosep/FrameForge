# Changelog

All notable changes to FrameForge are documented here. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).

## [1.1.0] - 2026-12-17

### Fixed
- *Ultimate Performance* always ended in error, and reverting it activated *Balanced* instead of the plan you had: the active plan was never read correctly.
- Original values are saved to disk **before** anything changes, and the files are written atomically with a previous copy. A damaged backup is recovered or set aside, never silently replaced; if backups can't be read or saved, nothing is changed.
- A tweak that fails or is interrupted halfway can be reverted. If a revert fails, the originals are kept so you can retry.
- Reapplying *Nagle* no longer records FrameForge's own values as the originals.
- Minimum processor state and PCIe power saving are restored on the power plan they were changed on, not on whichever is active.
- Reverting `disabledynamictick` respects a value set before FrameForge; delayed automatic services get their exact start mode back.
- `REG_MULTI_SZ` and `REG_NONE` originals are restored correctly.
- Windowed-game optimizations and the Games tab keep other settings stored in the same value (VRR, *Run as administrator*…).
- With several users signed in, HKCU tweaks go to the user of the current session, and each user has their own backups.
- *Revert all* also reverts games, and reverts in reverse order.
- *Clean temp files* skips files from the last 24 hours and the libraries of running .NET apps, FrameForge included.
- The installer's “Launch FrameForge” option could fail with error 740.

### Added
- One instance at a time; all actions are disabled while one is running, and the window can't be closed halfway through a change.
- Unexpected errors are logged and shown instead of closing the app.
- `--selftest --quiet` runs without dialogs; the exit code is 0 (passed), 1 (failed) or 2 (already running).
- Automated tests (`tests/`), run by `build.bat`.

### Security
- System tools are started by full path, so a fake `cmd.exe` next to the portable exe can't run elevated.
- Permissions other accounts already had on the backup folder are removed, and a linked folder is rejected.
- Bundled .NET runtime updated to 8.0.34.

## [1.0.2] - 2026-10-14

### Security
- Backup files under `%ProgramData%\FrameForge` are now readable/writable by SYSTEM and Administrators only.
- Saved command values are validated (letters, digits, dashes) before being substituted into revert commands.

### Added
- Post-apply verification: a tweak is marked applied only if a live system check confirms the change stuck.
- Restore-point flow: the result is checked, the user is asked before continuing without one, and the 24h-creation-frequency limit is restored afterwards.
- Games tab: IFEO High-CPU priority is now optional via an (unchecked by default) checkbox with an anticheat warning; per-game markers use the full `.exe` path; empty IFEO keys are pruned on revert.
- Revert skips tweaks FrameForge never changed (“— no changes”).
- Self-test extended (DWord/String/QWord/Binary values, exit-code propagation, placeholder fallback) plus `FrameForge.exe --selftest` for headless runs.
- File logging to `%ProgramData%\FrameForge\logs` (14-day rotation).
- Cleaning skips reparse points/system entries and isolates per-folder errors.
- Full English UI (previously Spanish); installer speaks English/Spanish via `CustomMessages`.
- `EnableCompressionInSingleFile` (smaller download), version metadata 1.0.2, `.pdb` excluded from the installer.

### Fixed
- Game-tab handlers no longer touch UI controls from background threads.
- `Engine.Run` deadlock (sync stdout + fire-and-forget stderr) replaced with async reads on both streams; command output and exit codes are now logged and enforced.
- HKCU tweaks applied under a different elevated account are redirected to the interactive user's hive (`HKU\<SID>`), with a visible warning.
- Exact-original revert for power-plan values, service start modes, Nagle per-adapter values, `disablelastaccess`, hibernation, and the active power scheme (the duplicate Ultimate plan it created is deleted on revert).
- Mouse settings apply instantly via `SystemParametersInfo` (no sign-out needed for those).
- IFEO priority is mirrored to the 32-bit registry view so 32-bit games see it.

## [1.0.1 and earlier]

Early development history. See GitHub releases for published binaries: https://github.com/leosep/FrameForge/releases
