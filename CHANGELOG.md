# Changes

## 0.1.0-preview.4

- Dictation now discards a recording after about eight seconds of digital silence when the audio context is running. A silent track no longer keeps the microphone open until the recording limit.
- Added a regression test with a synthetic silent track. Manual stop remains available when the meter cannot run.
- [Upgrade and rollback / Actualización y reversión](docs/upgrade.md)

## 0.1.0-preview.3

- Updated NetWasm.Sdk to 0.18.1 and NwUi to 0.25.0 with matching Dnet controls. Build directly from the source ZIP and publish the minimal example after a full bootstrap.
- Redesigned the widget with automatic placement, keyboard movement, focus restoration and accessible icon buttons.
- Added silence detection and the optional experimental TinyASR adapter. The engine, models and recordings are excluded. Review automatic stop and remote transcription consent before enabling dictation.
- Added browser checks for keyboard navigation, microphone release and local dictation. The text path remains independent of media packages.

[Upgrade and rollback / Actualización y reversión](docs/upgrade.md)

## 0.1.0-preview.2

First source preview of the standalone SDK with SemaTrail 0.7.0. Includes the guided host, lexical planner, browser widget, optional media, Roslyn-based Functional Map tooling and PostgreSQL integration. Build from the pinned public sources. Package registry distribution is outside this preview.

For a migration, rebuild the map from the same UI revision, match the controls fingerprint and update all SDK packages and the widget as one tested deployment. Start with text. Enable narration and dictation separately after verifying permissions.
