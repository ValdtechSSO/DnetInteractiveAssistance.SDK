# NetWasm compatibility / Compatibilidad de NetWasm

The table describes the source build. Run `python3 tests/check-compatibility.py` from the SDK root. Add the path to a restored client's `obj/project.assets.json` to verify its resolved packages and their origin in a clean environment.

Esta tabla describe la compilación desde fuentes. Ejecuta `python3 tests/check-compatibility.py` desde la raíz. Añade la ruta a `obj/project.assets.json` de un cliente restaurado para comprobar sus paquetes efectivos y su procedencia en un entorno limpio.

| Component | Version | Scope |
|---|---|---|
| .NET SDK | 11.0.101 | 11.0.1xx |
| .NET runtime | 10.0.9 | net10.0 |
| NetWasm.Sdk | 0.18.1 | Release |
| NetWasm.Wit.Bindings.Tool | 0.18.1 | Optional WIT generator |
| NwUi | 0.25.0 | Browser, Server, Testing |
| DnetNetWasmUI | 9483396307623321fce448f5a088f03ead4e9868 | Public Git revision |
| SemaTrail | b9a76ea2b05b011575fd79013a13ddc0dd0c3207 | Contracts 0.7.0-preview.1 |
| Node | 24.18.0 | Browser tests |
| Playwright | 1.61.0 | Chromium 149.0.7827.55 |

| System | Architecture | Browser | Status |
|---|---|---|---|
| macOS 27.3.1 | ARM64 | Chromium 149 | Verified / Verificado |
| Linux | x64 | Chromium | Candidate / Pendiente |

Install Git, Bash, Python 3.11+, curl, unzip and shasum. Git fetches pinned public sources. The SDK itself can be extracted from a verified ZIP. Docker and FFmpeg are for additional tests. Keep NuGet and HTTP caches separate from any internal development environment.

Instala Git, Bash, Python 3.11+, curl, unzip y shasum. Git obtiene fuentes públicas fijadas. El SDK puede proceder de un ZIP verificado. Docker y FFmpeg se usan en pruebas adicionales. Separa las cachés de NuGet y HTTP de las de desarrollo interno.
