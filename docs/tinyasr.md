# Dictado local con TinyASR

El paquete experimental `InteractiveAssistance.Dictation.TinyASR` procesa una grabación terminada en el navegador. El usuario puede editar el borrador, descartarlo o grabar de nuevo. Solo «Enviar pregunta» o «Reanudar y enviar» entregan el texto confirmado a la guía. La sesión Guided sigue necesitando su conexión y sus permisos habituales. La narración se configura por separado.

## 1. Seleccionar el paquete

En una aplicación NetWasm instala `InteractiveAssistance.Dictation.TinyASR` de la misma versión que el SDK. Incluye la dependencia del panel de dictado. Una vez definidos el identificador y la versión de la aplicación, registra la extensión en `AddDnetAssistance`.

```csharp
// using InteractiveAssistance.Browser.NetWasm;
options.Dictation = BrowserDictation.TryCreate(options.AppId, options.AppVersion);
```

La [aplicación mínima](../samples/minimal/Minimal.csproj) permite seleccionar esta variante con `-p:Dictation=true -p:TinyASR=true` al consumir los paquetes. Si usas el widget independiente, genera la publicación desde la raíz del SDK con `IA_DICTATION=true IA_TINYASR=true tools/build-widget.sh`. Ambos casos publican los módulos bajo `_content/InteractiveAssistance.Dictation.TinyASR/`. Sin configuración de la página no se instala el botón de dictado.

## 2. Alojar los recursos

Publica los dos módulos y los recursos de reconocimiento por HTTPS en el origen de la página. El motor y los modelos se distribuyen por separado. Revisa las licencias y avisos de [TinyASR](https://github.com/dkaraush/tinyasr), sus [modelos](https://huggingface.co/TelegramMessenger/TinyASR) y [Silero VAD](https://github.com/snakers4/silero-vad) antes de redistribuirlos.

| Archivo en `/tinyasr/` | Uso | Bytes |
|---|---|---:|
| `tinyasr.wasm` | Motor de un hilo, API 10 | 885 977 |
| `silero_vad.onnx.gz` | Detección de voz | 1 936 861 |
| `en-es-it-pt.tzf.gz` | Español | 32 201 841 |
| `en-ru-uk.tzf.gz` | Inglés | 33 400 935 |

Para preparar una copia local desde el sitio del proyecto usa un directorio nuevo. Este paso es de administración y se realiza fuera de la aplicación.

```sh
mkdir tinyasr
base=https://dkaraush.github.io/tinyasr
for asset in web/tinyasr.wasm models/silero_vad.onnx.gz models/en-es-it-pt.tzf.gz models/en-ru-uk.tzf.gz
do
  curl -fsSL "$base/$asset" -o "tinyasr/${asset##*/}" || exit 1
done
shasum -a 256 tinyasr/*
```

Compara los resultados con las huellas SHA-256 de [tinyasr.mjs](../src/InteractiveAssistance.Dictation.TinyASR/tinyasr.mjs). El sitio de origen puede cambiar. Conserva los archivos de la revisión compatible en tu infraestructura. El navegador rechaza los bytes distintos aunque vengan de la caché. Sirve los `.gz` como `application/octet-stream` sin `Content-Encoding: gzip` para preservar el archivo comprimido. Sirve los módulos `.mjs` como JavaScript. Permite el worker del mismo origen, WebAssembly y la lectura de estos recursos en la política de seguridad de contenido. Excluye la carpeta del precache y de la precarga de la página.

## 3. Configurar la página

Carga el módulo antes de montar la ayuda. Ajusta la ruta de importación si el widget vive en un subdirectorio. Los identificadores deben coincidir con la sesión. Usa términos de la interfaz, sin datos personales.

```js
import { createTinyAsr } from "/_content/InteractiveAssistance.Dictation.TinyASR/tinyasr.mjs";

const lifetime = new AbortController();
globalThis[Symbol.for("interactiveassistance.dictation")] = {
  appId: "example",
  appVersion: "1",
  signal: lifetime.signal,
  provider: createTinyAsr({
    baseUrl: "/tinyasr/",
    terms: { es: ["Guardar", "Plantillas"], en: ["Save", "Templates"] }
  })
};
```

- Habilita la configuración solo para las identidades autorizadas por la aplicación. Llama a `lifetime.abort()` al retirar el permiso o cerrar sesión. Sustituye la configuración al cambiar de identidad. Si el producto también graba, añade `applicationRecords: true` y el mismo `coordinator` que usa su grabador. Sin coordinador compartido se conserva la entrada escrita.
- La selección del proveedor queda fijada al montar el panel. El modo local es incompatible con `endpoint` y `proof`. Para cambiar de modalidad desmonta la ayuda y vuelve a configurarla. Nunca se llama al servicio de transcripción como alternativa automática.
- La preparación comienza cuando el usuario pulsa «Dictar» y la sesión Guided está disponible. Antes de abrir el micrófono se pide confirmación para descargar los recursos que falten en el idioma de sesión. Variantes como `es-MX` y `en-GB` usan `es` y `en`. Si el usuario rechaza la descarga o el dispositivo es incompatible, puede seguir escribiendo.
- Para ofrecer un diálogo propio pasa `confirmDownload` a `createTinyAsr`. Recibe `{ language, bytes, signal }` y debe devolver `true` solo tras la aceptación explícita. Admite una promesa. Cierra el diálogo si se cancela la señal.
- La caché `interactiveassistance.tinyasr.v10` solo contiene recursos públicos del motor. Puede borrarse con `await caches.delete("interactiveassistance.tinyasr.v10")`. Si el navegador impide guardar los archivos, volverá a solicitar la descarga cuando falten. No almacenes audios, borradores o términos en registros ni en esa caché.
- «Terminar», o dos segundos de silencio después de hablar, cierra las pistas y libera la reserva antes de decodificar el clip a PCM mono de 16 kHz. El worker procesa un solo intento y se destruye al responder o cancelar. Se mantienen los límites de 30 s y 2 MiB. Cambiar de contexto, perder la sesión u ocultar la página invalida el intento y la revisión.

## 4. Comprobar la captura

Con el medidor activo, ocho segundos sin habla descartan el intento y liberan las pistas incluso cuando la señal es silencio digital. Tras detectar habla, el cierre automático espera dos segundos de silencio. Si el navegador no puede medir, usa «Terminar» o «Cancelar». El límite de 30 segundos permanece activo. La revisión del borrador es obligatoria en los dos modos.

Desde las fuentes del SDK preparadas con las dependencias de interfaz ejecuta `node tests/dictation-silence.cjs chromium webkit` con Playwright disponible mediante `PLAYWRIGHT_PACKAGE`. La prueba usa señales sintéticas y el grabador del navegador. Para probar reconocimiento real, configura `TINYASR_ASSETS` con el directorio de los cuatro recursos verificados y ejecuta `bash tests/run-media-widget.sh`. Este segundo recorrido usa el widget compilado, Chromium y clips sintéticos. En macOS puede crearlos con las voces locales Mónica y Samantha y FFmpeg. Sin ese directorio se omite el reconocimiento.

La narración se activa con su propio control. El dictado local solo descarga recursos del mismo origen tras el consentimiento. La consulta de texto confirmada viaja al host de asistencia. Si eliges un transcriptor remoto en otra instalación, el servidor recibe la grabación al finalizar para obtener el borrador, antes de confirmar la pregunta. Mantén su clave y los límites de gasto en el servidor. Cancelar después del envío descarta el resultado y puede dejar consumo facturable.

Comprueba con tus idiomas, formatos y dispositivos que se reconocen nombres, cantidades, negaciones y siglas antes de habilitar el proveedor. El resultado depende del dispositivo y del vocabulario. Conserva la revisión manual.
