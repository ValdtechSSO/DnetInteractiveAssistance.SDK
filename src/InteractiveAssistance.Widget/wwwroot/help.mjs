// Lo único que carga la página del producto: <script type="module" src="https://servidor-de-ayuda/help.mjs"></script>
// Pone el botón. La ayuda entera, con su propio motor, solo se descarga cuando alguien lo pulsa. Todo sale del servidor que sirve este archivo.
const at = (path) => new URL(path, import.meta.url);
const language = () => document.documentElement.lang || navigator.language;
const spanish = () => language().toLowerCase().startsWith("es");

const sheet = (path) => new Promise((done) => {
  const link = document.createElement("link");
  link.rel = "stylesheet";
  link.href = at(path);
  link.onload = link.onerror = done;
  document.head.append(link);
});

// Los enlaces de NwUi con los campos de texto se guardan en una variable de la página, con estado propio: si la ayuda los cambiara, el producto
// perdería el suyo. Mientras se carga, los del producto no se pueden sustituir; la ayuda usa los mismos.
async function keepingBindings(load) {
  const key = Symbol.for("nwui.binding"), own = globalThis[key];
  if (!own) return load();
  Object.defineProperty(globalThis, key, { configurable: true, enumerable: true, get: () => own, set() {} });
  try { return await load(); }
  finally { Object.defineProperty(globalThis, key, { configurable: true, enumerable: true, writable: true, value: own }); }
}

const response = await fetch(at("help.json"));
if (!response.ok) throw new Error(`La ayuda no está disponible (${response.status}).`);
const settings = await response.json();
const edition = (locale) => Object.hasOwn(settings.editions ?? {}, locale) ? settings.editions[locale] : null;
const texts = () => settings.editions ? edition(language())?.texts : settings.texts;
function selection() {
  const locale = language(), selected = edition(locale), socket = at("assistance");
  socket.protocol = socket.protocol === "https:" ? "wss:" : "ws:";
  let controls = at("controls.json").href;
  if (settings.editions) {
    socket.searchParams.set("edition", selected?.revision ?? "missing");
    controls = "";
    if (selected && typeof selected.path === "string" && /^sha256-[a-zA-Z0-9+/]{43}=$/.test(selected.integrity)) {
      try {
        const file = at(selected.path);
        file.hash = selected.integrity;
        if (file.origin === at("").origin) controls = file.href;
      } catch { /* La guía escrita sigue disponible sin localizadores. */ }
    }
  }
  return [socket.href, controls, locale, JSON.stringify({ appId: settings.appId, appVersion: settings.appVersion, texts: texts() })];
}
await Promise.all([sheet("_content/Dnet.NetWasm.Assistance/assets/assistance.css"), sheet("theme.css")]);

const host = document.createElement("div");
host.id = "ia-help";
host.className = "ia-root"; // el lector de la página no mira aquí dentro
const button = document.createElement("button");
button.type = "button";
button.className = "ia-toggle";
const label = () => { button.textContent = texts()?.open ?? (spanish() ? "Ayuda" : "Help"); };
label();
button.setAttribute("aria-expanded", "false");
host.append(button);
document.body.append(host);

let widget;
const watcher = new MutationObserver((changes) => {
  if (!host.isConnected) { watcher.disconnect(); widget?.stop(); return; }
  if (!changes.some(c => c.attributeName === "lang")) return;
  if (widget) widget.changeLocale(...selection());
  else label();
});
watcher.observe(document.documentElement, { attributes: true, attributeFilter: ["lang"] });
watcher.observe(document.body, { childList: true });

button.addEventListener("click", async () => {
  if (button.ariaBusy === "true") return;
  button.ariaBusy = "true";
  try {
    const app = await keepingBindings(async () => (await import(at("browser/InteractiveAssistance.Widget.mjs"))).open());
    if (!host.isConnected) return;
    button.remove();
    host.className = "";
    app.start("#ia-help", ...selection());
    widget = app;
    host.querySelector(".ia-toggle").click();
  } catch (error) {
    button.ariaBusy = "false";
    button.textContent = texts()?.unavailable ?? (spanish() ? "La ayuda no está disponible" : "Help is not available");
    if (!button.isConnected) { host.className = "ia-root"; host.replaceChildren(button); }
    throw error;
  }
});
