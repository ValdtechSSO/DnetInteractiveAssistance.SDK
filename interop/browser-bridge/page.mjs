// Localiza en la página los controles que nombra la guía y avisa cuando el usuario los usa. Solo lee: nunca pulsa, escribe ni envía nada,
// y no entrega a C# lo que el usuario ha escrito o elegido. Los criterios de búsqueda llegan con la aplicación, no del servidor de ayuda.
const VIEW = "data-ia-view", ANCHOR = "data-ia-target", OWN = ".ia-root";
const LIMIT = ".cdk-overlay-pane, dialog, [role=dialog], main, body"; // un botón fuera de aquí ya no es de la misma pantalla
const FIELD = "input:not([type=checkbox]):not([type=radio]):not([type=hidden]), textarea, [contenteditable=true], [role=textbox]";
const CHOICE = "[role=combobox], select, [role=tablist], [role=radiogroup], [role=group], [role=listbox]";
const TOGGLE = "input[type=checkbox], input[type=radio], [role=switch], [role=checkbox]";
const BUTTON = "button, a, summary, [role=button], [role=tab], [role=menuitem], [role=option]";
const KIND = {
  click: BUTTON, link: "a", text: FIELD, choose: CHOICE, toggle: TOGGLE, date: `${FIELD}, [role=combobox], ${BUTTON}`,
  grid: "[role=grid], [role=treegrid], table", component: `${FIELD}, ${CHOICE}, ${TOGGLE}, ${BUTTON}`, drag: "[draggable=true]", drop: "*",
};

const plain = (text) => (text ?? "").replace(/\s+/g, " ").trim().replace(/\s*[*:]$/, "").toLowerCase();

// Lo que se lee dentro de un elemento, sin iconos.
function content(node) {
  if (node.nodeType === Node.TEXT_NODE) return node.data;
  if (node.nodeType !== Node.ELEMENT_NODE || node.getAttribute("aria-hidden") === "true") return "";
  return [...node.childNodes].map(content).join(" ");
}

// El rótulo del campo: el "label" más cercano que no sea el de otro control.
function fieldLabel(element) {
  for (let up = element.parentElement, i = 0; up && i < 8 && !up.matches(LIMIT); up = up.parentElement, i++) {
    const before = (a, b) => (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    const label = [...up.querySelectorAll("label")].filter((l) => before(l, element) && !l.contains(element) && !l.querySelector("input, select, textarea")).at(-1);
    // Con otro campo entre medias, ese rótulo es del otro.
    if (label) return [...up.querySelectorAll(`${FIELD}, select, [role=combobox]`)].some((e) => before(label, e) && before(e, element) && !e.contains(element)) ? "" : content(label);
  }
  return "";
}

function namesOf(element) {
  const by = element.getAttribute("aria-labelledby")?.split(/\s+/).map((id) => document.getElementById(id)).filter(Boolean).map(content).join(" ");
  const names = [element.getAttribute("aria-label"), by, element.getAttribute("title"), element.getAttribute("placeholder"), ...[...(element.labels ?? [])].map(content)];
  names.push(element.matches(BUTTON) ? content(element) : fieldLabel(element));
  return names.map(plain).filter(Boolean); // el primero es como se llama; los demás lo aclaran
}

// Títulos de las secciones que contienen un elemento.
function headingsOf(element) {
  const found = [];
  for (let up = element.parentElement; up && up !== document.body; up = up.parentElement)
    for (const child of up.children) {
      if (/^(H[1-6]|LEGEND|SUMMARY)$/.test(child.tagName)) found.push(plain(content(child)));
      else if (child.tagName === "HEADER") found.push(...[...child.querySelectorAll("h1, h2, h3, h4, h5, h6")].map((h) => plain(content(h))));
    }
  return found;
}

const unfolded = (element) => element.matches("input") && element.isConnected && element.getAttribute("aria-expanded") === "true";

const ROWS = "[role=grid], [role=treegrid], table";
// De una tabla se señala la primera fila: entera puede no caber en la pantalla.
const row = (table) => { const cell = table.querySelector("[role=gridcell], td"); return cell?.closest("[role=row], tr") ?? cell; };
const shape = (element) => (element.matches(TOGGLE) && element.closest("label")) || (element.matches(ROWS) && row(element)) || element;

function visible(element) {
  const box = shape(element).getBoundingClientRect();
  return box.width > 0 && box.height > 0 && (element.checkVisibility?.({ visibilityProperty: true }) ?? true);
}

// El panel de la aplicación que está encima de todo. Una lista desplegada también flota, pero no es una pantalla.
const front = () => [...document.querySelectorAll(".cdk-overlay-pane, dialog[open], [role=dialog]")].filter((p) => !p.closest(OWN) && p.querySelector(`[${VIEW}]`) && visible(p)).at(-1);

// Queda debajo de ese panel: aunque se dibuje, no se puede usar.
function covered(element, pane) {
  if (!pane || pane.contains(element) || element.contains(pane)) return false;
  const box = shape(element).getBoundingClientRect(), at = (from, size, limit) => Math.min(Math.max(from + size / 2, 1), limit - 1);
  const top = document.elementsFromPoint(at(box.x, box.width, innerWidth), at(box.y, box.height, innerHeight)).find((e) => !e.closest(OWN));
  return !!top && !element.contains(top) && !shape(element).contains(top) && (pane.contains(top) || top.matches(".cdk-overlay-backdrop"));
}

// "Se aprueba «{}»": lo que va entre llaves lo pone la aplicación.
const pattern = (name) => new RegExp(`^${name.split("{}").map((part) => plain(part).replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join(".*")}$`);

const flag = (value) => (value === "true" ? 1 : value === "false" ? 0 : -1);

export async function open(url) {
  const address = new URL(url, document.baseURI);
  const integrity = address.hash.startsWith("#sha256-") ? address.hash.slice(1) : "";
  const response = await fetch(address, { credentials: "same-origin", integrity });
  if (!response.ok) throw new Error("targets");
  const targets = (await response.json()).targets.map((t) => ({ ...t, names: t.names?.map(pattern), not: t.not?.map(pattern), path: t.path?.map(plain) }));
  if (new Set(targets.map(t => JSON.stringify([t.scope, t.id]))).size !== targets.length)
    throw new Error("Duplicate control");
  const page = { targets, verified: !!integrity, screens: new Set(targets.map((t) => t.view)), ids: new WeakMap(), next: 1, nodes: new Map(), found: new Map(), seen: new WeakMap(), scans: 0, used: null, listing: null, told: null, queue: [], waiting: null, last: "", timer: 0, stop: [] };
  const push = (text) => { if (page.waiting) { page.waiting(text); page.waiting = null; } else if (page.queue.at(-1) !== text || text !== "changed") page.queue.push(text); };
  // Tras un clic guiado, agrupar las mutaciones del render antes de avisar al motor.
  // El resto de los cambios de la página conserva la cadencia habitual.
  let fastUntil = 0;
  const soon = () => {
    const fast = performance.now() < fastUntil;
    if (page.timer && !fast) return;
    clearTimeout(page.timer);
    page.timer = setTimeout(() => {
      page.timer = 0;
      settle();
      const last = page.last;
      if (scan(page) !== last) push("changed");
    }, fast ? 32 : 120);
  };
  const use = (test) => {
    read(page); // sin darlo por avisado: C# aún no sabe lo que haya cambiado
    for (const [index, all] of page.found) {
      const hit = all.find((element) => test(element, page.targets[index]));
      if (hit) {
        page.used = hit;
        if (shape(hit).hasAttribute(ANCHOR)) fastUntil = performance.now() + 48;
        push(String(index));
      }
    }
  };
  // Un campo que despliega una lista no está elegido hasta que la lista se cierra. Al apretar sobre una opción pierde el foco, y seguir entonces
  // pondría el panel de ayuda bajo el puntero antes de soltarlo. El valor solo se compara aquí: no sale de la página.
  const settle = () => {
    const list = page.listing;
    if (list && !unfolded(list.element)) {
      page.listing = null;
      if (list.element.isConnected && (list.changed || list.element.value !== list.value)) { page.told = { element: list.element, value: list.element.value }; use((element) => element === list.element); }
    }
    const open = page.listing ? null : [...document.querySelectorAll("input[aria-expanded=true]")].find((e) => !e.closest(OWN));
    if (open) page.listing = { element: open, value: open.value, changed: false };
  };
  const on = (type, handler) => {
    const guarded = (e) => { if (e.target instanceof Element && !e.target.closest(OWN)) handler(e); };
    document.addEventListener(type, guarded, { capture: true, passive: true });
    page.stop.push(() => document.removeEventListener(type, guarded, { capture: true }));
  };
  on("click", (e) => {
    const option = e.target.closest("[role=option]");
    // La lista se dibuja fuera de su campo: es del que está desplegado.
    const owner = option && [...document.querySelectorAll("[role=combobox][aria-expanded=true]")].at(-1);
    use((element, target) => {
      if (owner && element === owner) return true;
      if (!element.contains(e.target)) return false;
      if (target.kind === "text" || target.kind === "toggle" || target.kind === "drag" || target.kind === "drop") return false;
      if (element.matches("[role=combobox], select")) return false; // desplegar no es elegir
      if (element.matches("[role=tablist], [role=group], [role=radiogroup]")) return !!e.target.closest("button, [role=tab], [role=radio]");
      if (element.closest("[role=treeitem]") && e.target.closest("button")) return false; // desplegar una rama no es elegirla
      if (target.kind === "grid") return !!e.target.closest("[role=gridcell], [role=rowheader], td") && !e.target.closest("button, a, input");
      return !element.matches(FIELD);
    });
  });
  on("change", (e) => {
    if (unfolded(e.target)) { page.listing = { element: e.target, value: e.target.value, changed: true }; return; }
    const told = page.told?.element === e.target && page.told.value === e.target.value;
    page.told = null;
    if (!told) use((element) => element === e.target || (element.contains(e.target) && element.matches(CHOICE)));
  });
  // Intro envía el formulario sin tocar el botón. Con el botón ya se ha visto el clic.
  on("submit", (e) => {
    if (e.submitter) return;
    const inside = (view) => !!e.target.closest(`[${VIEW}="${view}"]`) || !!e.target.querySelector(`[${VIEW}="${view}"]`);
    use((element, target) => !!target.form && e.target.matches(target.form) && inside(target.view) && enabled(element));
  });
  on("drop", (e) => use((element, target) => target.kind === "drop" && element.contains(e.target)));
  const watcher = new MutationObserver((changes) => {
    // Al retirar el editor puede quedar una mutación de aria-disabled sobre un botón ya
    // separado de .ia-root. Una retirada real de la página se observa en su padre conectado.
    if (changes.some(({ target }) => target.isConnected &&
      !(target instanceof Element ? target : target.parentElement)?.closest(OWN))) soon();
  });
  watcher.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ["disabled", "aria-disabled", "aria-expanded", "aria-selected", "aria-pressed", "aria-current", "hidden", "open", VIEW] });
  page.stop.push(() => watcher.disconnect());
  return page;
}

function candidates(page, target, all, info) {
  const inView = document.querySelectorAll(`[${VIEW}="${target.view}"]`);
  if (target.view && inView.length === 0) return [];
  let list = target.css ? [...document.querySelectorAll(target.css)].filter((e) => !e.closest(OWN)) : all(target.kind);
  if (target.names) list = list.filter((e) => { const names = info(e).names; return target.names.some((n) => names.some((name) => n.test(name))); });
  if (target.not) list = list.filter((e) => !info(e).names.some((name) => target.not.some((n) => n.test(name))));
  if (target.notCss) list = list.filter((e) => !e.matches(target.notCss));
  if (target.by) list = list.filter((e) => e.closest(`[${VIEW}]`)?.getAttribute(VIEW) === target.by);
  if (target.view) {
    const near = list.filter((e) => e.closest(`[${VIEW}]`)?.getAttribute(VIEW) === target.view);
    // Lo dibuja un componente propio, dentro de la pantalla o alrededor de ella, como los botones de un panel.
    list = near.length > 0 ? near : list.filter((e) => {
      const owner = e.closest(`[${VIEW}]`)?.getAttribute(VIEW);
      for (let up = e.parentElement; up; up = up.parentElement) {
        if (up.getAttribute(VIEW) === target.view) return true;
        if (up.matches("main, body, .cdk-overlay-container")) return false;
        const beside = up.querySelector(`[${VIEW}="${target.view}"]`);
        if (beside) return !!target.by || ((target.kind !== "click" || !!target.names || !!target.css) && !page.screens.has(owner)) || (!!target.names && !!beside.closest(`[${VIEW}="${owner}"]`)); // un botón del que no se sabe nada, no; de otra pantalla de la guía, solo si la contiene y se llama igual
        if (up.matches(LIMIT)) return false;
      }
      return false;
    });
  }
  if (target.strict) list = list.filter((e) => within(target, e, info) > 0); // el que se llama igual en otra sección
  if (list.length < 2) return list;
  const best = Math.max(...list.map((e) => within(target, e, info)));
  return list.filter((e) => within(target, e, info) === best);
}

// Qué parte de las secciones que lo contienen según el código se reconoce a su alrededor. No siempre todas: un título puede no ser un encabezado.
const within = (target, element, info) => (target.path ? target.path.filter((title) => info(element).headings().includes(title)).length / target.path.length : 1);

const enabled = (element) => !element.matches(":disabled, [aria-disabled=true], [readonly]") && !element.closest("[inert]");

// Ya está elegido. De una lista de iguales no se sabe cuál quiere el usuario, y un botón suelto que cambia de rótulo o no lo tiene fijo se pone y se quita.
function chosen(target, element, alike) {
  if ((!target.names && !target.css) || alike.length > 1) return -1;
  const pressed = element.getAttribute("aria-pressed");
  if (pressed !== null && target.names?.length !== 1 && !element.parentElement?.querySelector(":scope > [aria-pressed] ~ [aria-pressed]")) return -1;
  return flag(element.getAttribute("aria-selected") ?? pressed ?? (element.getAttribute("aria-current") === "page" ? "true" : null));
}

// Lo que se arrastra se suelta en otra zona, no en la que ya lo contiene.
const elsewhere = (zones, usable) => { const card = [...document.querySelectorAll("[draggable=true]")].find((e) => !e.closest(OWN) && usable(e)); return zones.find((z) => !z.contains(card)); };

// De varios iguales, el que acaba de aparecer; si no, el que está junto a lo último que se usó; si no, el primero que se ve.
function choose(page, kind, list, usable) {
  let shown = list.filter(usable);
  if (shown.length < 2) return shown[0] ?? list[0];
  if (kind === "drop") return elsewhere(shown, usable) ?? shown[0];
  const newest = Math.max(...shown.map((e) => page.seen.get(e)));
  const fresh = shown.filter((e) => page.seen.get(e) === newest);
  if (fresh.length < shown.length) return fresh[0];
  const ready = shown.filter(enabled);
  if (ready.length > 0) shown = ready; // una casilla que no se puede quitar no es la que se le pide que marque
  for (let up = page.used?.isConnected ? page.used : null; up && !up.matches(LIMIT); up = up.parentElement) {
    const beside = shown.filter((e) => up.contains(e));
    if (beside.length > 0) return beside[0];
  }
  return shown[0];
}

// "índice,nodo,visible,habilitado,desplegado,elegido" por cada control presente.
function read(page) {
  page.scans++;
  page.nodes.clear();
  page.found.clear();
  const kinds = new Map(), known = new Map();
  const all = (kind) => { if (!kinds.has(kind)) kinds.set(kind, [...document.querySelectorAll(KIND[kind] ?? KIND.component)].filter((e) => !e.closest(OWN))); return kinds.get(kind); };
  const info = (e) => { if (!known.has(e)) { let headings; known.set(e, { names: namesOf(e), headings: () => (headings ??= headingsOf(e)) }); } return known.get(e); };
  const pane = front(), usable = (e) => visible(e) && !covered(e, pane);
  const lines = [], lists = page.targets.map((target) => candidates(page, target, all, info)), fits = new Map();
  // Dos campos iguales en secciones distintas: si solo está uno, no puede pasar por el otro.
  const each = (visit) => lists.forEach((list, index) => list.forEach((e) => visit(e, page.targets[index], index)));
  each((e, target) => { const key = target.view ?? "", of = fits.get(e) ?? fits.set(e, new Map()).get(e); of.set(key, Math.max(of.get(key) ?? 0, within(target, e, info))); });
  // «Eliminar» como aclaración de «Eliminar: Nota» no es el botón «Eliminar».
  const own = (target, e) => target.names.some((n) => n.test(info(e).names[0])), called = new Map();
  each((e, target) => { if (target.names && own(target, e)) called.set(e, (called.get(e) ?? new Set()).add(target.view ?? "")); });
  page.targets.forEach((target, index) => {
    let list = lists[index].filter((e) => within(target, e, info) === fits.get(e).get(target.view ?? "") && (!target.names || own(target, e) || !called.get(e)?.has(target.view ?? "")));
    if (list.length === 0) return;
    if (target.names && list.some((e) => own(target, e))) list = list.filter((e) => own(target, e));
    for (const e of list) if (!page.seen.has(e)) page.seen.set(e, page.scans);
    // Un archivo de edición exige un único candidato salvo colecciones declaradas.
    if (page.verified && !target.repeated && !["drag", "drop", "grid"].includes(target.kind) &&
        list.filter(e => usable(e) && enabled(e)).length > 1) return;
    page.found.set(index, list);
    const element = choose(page, target.kind, list, usable);
    if (!page.ids.has(element)) page.ids.set(element, page.next++);
    const id = page.ids.get(element);
    page.nodes.set(id, element);
    lines.push([index, id, usable(element) ? 1 : 0, enabled(element) ? 1 : 0, flag(element.getAttribute("aria-expanded")), chosen(target, element, list.filter(usable))].join(","));
  });
  return lines.join(";");
}

// Lo mismo, y queda como lo último que C# conoce.
export const scan = (page) => (page.last = read(page));

// "ámbito \t identificador \t papel \t rótulo" por control, en el orden de los índices.
export const names = (page) => page.targets.map((t) => [t.scope, t.id, t.kind, t.label ?? ""].join("\t")).join("\n");

// El índice del control que se ha usado, "changed", o "" al cerrar.
export function next(page) {
  if (page.queue.length > 0) return Promise.resolve(page.queue.shift());
  if (page.stop.length === 0) return Promise.resolve("");
  return new Promise((resolve) => { page.waiting = resolve; });
}

export function rect(page, id) {
  const element = page.nodes.get(id);
  if (!element?.isConnected) return "0,0,0,0";
  const box = shape(element).getBoundingClientRect();
  return [box.x, box.y, box.width, box.height].join(",");
}

export const reveal = (page, id, block) => { const e = page.nodes.get(id); if (e) shape(e).scrollIntoView({ block, inline: "nearest" }); };
export const mark = (page, id, on) => { document.querySelectorAll(`[${ANCHOR}]`).forEach((e) => e.removeAttribute(ANCHOR)); const e = on && page.nodes.get(id); if (e) shape(e).setAttribute(ANCHOR, ""); };
export const focus = (page, id) => page.nodes.get(id)?.focus();

export function close(page) {
  for (const stop of page.stop.splice(0)) stop();
  clearTimeout(page.timer);
  page.waiting?.("");
  page.waiting = null;
}

export const hasMarker = (page, node, marker) => page.nodes.get(node)?.hasAttribute(marker) === true;
