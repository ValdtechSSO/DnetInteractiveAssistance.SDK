# Interactive Assistance SDK

[Español](README.es.md) · [SemaTrail 0.7.0](https://sematrail.com/implementations) · [Licensing](LICENSING.md) · [Security](SECURITY.md) · [NetWasm](docs/compatibility.md)

Guide people through a real UI. The host chooses a step from a reviewed map, the widget points to a control and the user acts. The guide checks the resulting state before moving on. Text guidance works with a lexical interpreter, without model credentials or a hosted editor.

**0.1.0-preview.4 · Source preview.** Build packages locally. For an extracted source ZIP, follow [the release notes](release/README.md) first.

[Upgrade from preview.2 or preview.3](docs/upgrade.md) · [Local dictation](docs/tinyasr.md) · [Browser bridges](interop/JS_INTEROP_INVENTORY.md)

## Try the core

Use Git, Bash, .NET SDK 11.0.1xx and the .NET 10 runtime. Use an empty dependency directory outside this checkout. The script downloads the pinned public protocol source, creates the local SemaTrail.Contracts package, builds the host and agent, then tests the wire format and core. No browser, Dnet checkout, Docker or microphone required.

```bash
deps="$(mktemp -d)"
tools/bootstrap.sh core "$deps"
```

## Run the UI

Review the [additional dependencies and terms](THIRD_PARTY.md) before choosing this route. The reference environment is macOS ARM64 with the .NET versions above, NetWasm.Sdk 0.18.1, NwUi 0.25.0, Python 3.11+, Node 24, Git, Bash, curl, unzip and shasum. The script also builds the pinned Dnet revision and creates local SDK packages.

```bash
deps="$(mktemp -d)"
tools/bootstrap.sh full "$deps"
tools/run-sample.sh
```

Open [the editor](http://127.0.0.1:5199/login/editor), choose **Ayuda** and ask “¿Cómo creo un cliente?”. Compare the [restricted role](http://127.0.0.1:5199/login/reader). These loopback identities are for testing only. Leave provider credentials unset.

[Build your first guide](docs/guide.md) · [Standalone example](samples/guided) · [Media example](samples/media-reference) · [Package list](docs/nuget/README.md)

## Run the checks

After a full bootstrap, install Chromium for Playwright 1.61, start Docker and install FFmpeg. Use a disposable local environment. The full test runner creates a PostgreSQL container. A manually supplied database can be modified by the tests.

```bash
unset FUNCTIONALMAP_DATABASE
export SEMATRAIL_ROOT="$deps/SemaTrail"
npm --prefix "$SEMATRAIL_ROOT" ci --ignore-scripts --no-audit --no-fund
export IA_FFMPEG="$(command -v ffmpeg)"
export PLAYWRIGHT_PACKAGE="${NUGET_PACKAGES:-$HOME/.nuget/packages}/microsoft.playwright/1.61.0/.playwright/package"
dotnet build tests/E2E.Tests -c Release
node "$PLAYWRIGHT_PACKAGE/cli.js" install chromium
tests/run-all.sh
tests/run-sematrail-host.sh
tests/run-sematrail-browser.sh
```

The optional four-mode media rehearsal uses `IA_PROD5=true tests/run-package-consumer.sh` on macOS with system speech and ffprobe. It uses simulated capture and transcription. See [Contributing](CONTRIBUTING.md) for limitations and reporting.

Run `tests/run-media-widget.sh` after building the tests and installing Chromium. It simulates microphone input and intercepts the transport. Set `TINYASR_ASSETS` to an absolute directory of [verified assets](docs/tinyasr.md) to include local recognition. The optional recognition test generates speech with macOS Mónica and Samantha and converts it with FFmpeg. Alternatively set `TINYASR_FIXTURES` to a directory of WebM Opus clips named `es-ES-create-02-clean.webm` (¿Cómo añado tres clientes?), `en-US-create-02-clean.webm` (How do I add three customers?) and `es-ES-control-silence.webm` (silence).
