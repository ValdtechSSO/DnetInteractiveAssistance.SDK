# Interactive Assistance SDK

Asistente que explica una aplicación sobre su interfaz real: señala el control, explica el paso y espera a que el usuario actúe. Para apps NetWasm.UI con
Dnet.NetWasm y servidores .NET. Vista previa.

| Dónde | Paquetes que se instalan |
|---|---|
| Cliente | `Dnet.NetWasm.Assistance` e `InteractiveAssistance.Browser.NetWasm` |
| Servidor | `InteractiveAssistance.Host`, `InteractiveAssistance.Agent` e `InteractiveAssistance.FunctionalMap.Postgres` |
| Servidor, opcional | `InteractiveAssistance.Agent.OpenAI` (modelo de IA) e `InteractiveAssistance.Agent.Jev` (clasificador para catálogos grandes) |
| Desarrollo y CI | `InteractiveAssistance.FunctionalMap.Tool`, herramienta `functionalmap` |
| Generación opcional en servidor | `InteractiveAssistance.Narration` para preparar y validar clips con adaptadores de síntesis y almacenamiento |
| Reproducción opcional | `InteractiveAssistance.Narration.NetWasm` en el cliente y `InteractiveAssistance.Narration.AspNetCore` en el servidor para servir clips privados a la conexión autorizada |
| Publicación opcional en PostgreSQL | `InteractiveAssistance.FunctionalMap.Narration.Postgres` para vincular el manifiesto con los snapshots del mapa |
| Dictado con servidor | `InteractiveAssistance.Dictation.NetWasm` incorpora la captura y revisión en el panel. `InteractiveAssistance.Transcription` e `InteractiveAssistance.Transcription.AspNetCore` procesan clips privados en el servidor. Para enviar la pregunta se requiere confirmación explícita y un servidor que admita la operación HTTPS `check`. |
| Dictado local experimental | `InteractiveAssistance.Dictation.TinyASR` incluye el panel como dependencia y dos módulos web. La aplicación aloja el motor y los modelos por separado. Solo se envía el texto confirmado. |

Para dictado local, antes de llamar a `BrowserDictation.TryCreate(appId, appVersion)`, configura la página de confianza. Mantén el servidor de ayuda Guided y sirve los recursos verificados de TinyASR v10 bajo `/tinyasr/` en el mismo origen. El módulo declara los nombres y huellas SHA-256 necesarios. Los modelos y el motor no se distribuyen en NuGet.

```js
import { createTinyAsr } from "/_content/InteractiveAssistance.Dictation.TinyASR/tinyasr.mjs";
globalThis[Symbol.for("interactiveassistance.dictation")] = {
  appId: "example", appVersion: "1", provider: createTinyAsr()
};
```

Los demás paquetes llegan como dependencias. Todos deben tener la misma versión. Nunca instales en el cliente los del servidor.

Guía completa: <https://github.com/ValdtechSSO/DnetInteractiveAssistance.SDK/blob/main/README.es.md>
