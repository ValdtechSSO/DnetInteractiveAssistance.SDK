# Inventario de JavaScript escrito a mano

El agente no puede invocar las primitivas. C# controla la sesión y la guía. El navegador gestiona los recursos locales y el transporte.

| Módulo | Primitivas | Por qué no basta C# | Prueba |
|---|---|---|---|
| [`browser-bridge/dictation.mjs`](browser-bridge/dictation.mjs) | `available`, `isLocal`, `create`, `invalidated`, `authorize`, `createCoordinator`, `reserve`, `release`, `start`, `finish`, `read`, `reason`, `submit`, `check`, `close` | Selección del motor, permiso HTTPS o local, exclusión entre grabadores, visibilidad, MediaRecorder y cierre de canales tardíos | `tests/stt3-widget.cjs`, `tests/tinyasr-widget.cjs` |
| [`tinyasr.mjs`](../src/InteractiveAssistance.Dictation.TinyASR/tinyasr.mjs) y [worker](../src/InteractiveAssistance.Dictation.TinyASR/tinyasr-worker.mjs) | `createTinyAsr`, `supported`, `prepare`, `transcribe` | Descarga consentida, verificación y caché de modelos, Web Audio y reconocimiento en un Web Worker de un solo uso | `tests/tinyasr-widget.cjs` |
| [`browser-bridge/narration.mjs`](browser-bridge/narration.mjs) | `available`, `create`, `read`, `save`, `observe`, `configure`, `unlock`, `stop`, `close`, `presented`, `order`, `load`, `play`, `confirmMove`, `resume` | Web Audio, comprobación del pintado y la visibilidad, preferencias y captura de la página, lectura HTTPS cancelable y verificación de bytes en el navegador | `tests/run-guide.sh`, `NarrationPlaybackTests` |
| [`browser-bridge/websocket.mjs`](browser-bridge/websocket.mjs) | `open`, `send`, `receive`, `close` | `ClientWebSocket` funciona en NetWasm sobre Node, pero la app no arranca en el navegador: pide `wasi:sockets/ip-name-lookup@0.3.2`, que no existe allí | `tests/E2E.Tests` |
| [`browser-bridge/page.mjs`](browser-bridge/page.mjs) | `open`, `scan`, `names`, `next`, `rect`, `reveal`, `mark`, `hasMarker`, `focus`, `close` | Busca por rótulo y sección y compara el nodo con una marca temporal si también está registrado directamente. NwUi solo da acceso a los elementos propios, y leer la página elemento a elemento cruzaría la frontera miles de veces por cambio | `PageLocatorTests`, `tests/run-guide.sh` |

`page.mjs` lee la geometría y gestiona el foco sin pulsar controles ni enviar el contenido de los campos.

Geometría, desplazamiento, foco y eventos usan las API C# de NwUi 0.25.0 (`GetRect`, `ScrollIntoView`, `OnWindow`, `OnDocument`). El movimiento
del cursor usa una transición CSS. C# fija el destino una vez por paso.

Fuera del SDK, la app de ejemplo tiene un arranque de tres líneas (`samples/fictional-saas/Client/wwwroot/app.mjs`). El resto del `.mjs`
publicado lo generan NetWasm y NwUi o pertenece a Dnet.
