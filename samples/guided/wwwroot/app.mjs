// Arranque de la app guiada. La ayuda no es suya: la carga del servidor de ayuda, y si no está, la app sigue igual.
import { open } from "/browser/Guided.mjs";
const app = await open();
app.start(document.documentElement.lang);
// Las pruebas usan un puerto efímero. Nunca importar código de un origen indicado por el visitante.
if (["localhost", "127.0.0.1"].includes(location.hostname)) {
    const requested = new URLSearchParams(location.search).get("ayuda") ?? "";
    const port = /^http:\/\/127\.0\.0\.1:(\d{1,5})\/?$/.exec(requested)?.[1];
    const localPort = Number(port) > 0 && Number(port) <= 65535 ? port : "5310";
    import(`http://127.0.0.1:${localPort}/help.mjs`).catch(error => console.warn(String(error)));
}
