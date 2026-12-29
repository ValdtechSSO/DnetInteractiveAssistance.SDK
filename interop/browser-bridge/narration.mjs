// La aplicación proporciona el vínculo HTTPS de su propia conexión. Nunca se obtiene de help.json.
const configuration = () => globalThis[Symbol.for("interactiveassistance.narration")];
export function available(app, build) {
  const c = configuration();
  return !!c && c.appId === app && c.appVersion === build && typeof c.proof === "function" &&
    new URL(c.endpoint, location.href).protocol === "https:" && !!globalThis.AudioContext && !!crypto.subtle;
}

export function create() {
  const config = configuration();
  return { config, serial: 0, endpoint: new URL(config.endpoint, location.href).href, volume: 1, speed: 1,
    identity: config.user && config.tenant ? JSON.stringify([config.tenant, config.appId, config.user]) : null };
}

const same = d => configuration() === d.config && (!d.identity ||
  JSON.stringify([d.config.tenant, d.config.appId, d.config.user]) === d.identity);

export async function read(d) {
  if (!same(d) || !d.identity || !d.config.preferences) return "";
  const p = await d.config.preferences.read(d.identity);
  return same(d) && p && p.enabled === true ? [1, p.volume, p.speed].join("|") : "";
}

export async function save(d, enabled, volume, speed) {
  if (same(d) && d.identity && d.config.preferences)
    await d.config.preferences.write(d.identity, { enabled, volume, speed });
  return "";
}

// Solo datos técnicos locales. No se transmite la orden, el sujeto ni la prueba de acceso.
function report(d, a, event, reason = "") {
  if (typeof d.config.onUsage !== "function" || !same(d)) return;
  const data = { app: d.config.appId, locale: a?.locale ?? d.locale, event, reason,
    sequence: a?.serial ?? d.serial, manual: !!a?.manual, cached: !!a?.reused,
    profile: a?.profile ?? "", bytes: a?.bytes ?? 0, ms: a?.paint ? Math.round(performance.now() - a.paint) : null };
  queueMicrotask(async () => {
    try { if (same(d)) await d.config.onUsage(data); } catch { /* Observador opcional. */ }
  });
}

export function observe(d, locale, state) {
  d.locale = locale;
  if (state !== "muted") d.serial++;
  if (state === "candidate" || state === "muted") report(d, null, state);
  else report(d, null, "skipped", state);
}

function context(d) {
  if (!d.context) {
    d.context = new AudioContext({ sampleRate: 24000 });
    d.gain = d.context.createGain();
    d.gain.gain.value = d.volume;
    d.gain.connect(d.context.destination);
  }
  return d.context;
}

export function unlock(d) {
  if (!document.hidden && same(d) && !d.config.capture?.blocked)
    context(d).resume().catch(() => {});
}

export function configure(d, volume, speed) {
  d.volume = volume / 100;
  d.speed = speed / 100;
  if (d.gain) d.gain.gain.value = d.volume;
  const a = d.current;
  if (a?.source) {
    a.elapsed += (d.context.currentTime - a.started) * a.source.playbackRate.value;
    a.started = d.context.currentTime;
    a.source.playbackRate.value = d.speed;
  }
}

export function order(d, session, command, sequence, revision, scope, id, instance) {
  d.order = { session, command, sequence: Number(sequence), revision: Number(revision),
    target: id ? { scope, id, instance: instance || null } : null };
}

function endSource(a) {
  cancelAnimationFrame(a.frame);
  if (!a.source) return;
  a.source.onended = null;
  a.source.stop();
  a.source.disconnect();
  a.source = null;
}

export function stop(d, reason = "interrupted") {
  const a = d.current;
  d.current = null;
  if (!a) return;
  if (!a.finished) report(d, a, a.source ? "interrupted" : "skipped", reason);
  a.controller.abort();
  if (a.held && d.context) d.context.resume().catch(() => {});
  clearTimeout(a.expiry);
  clearTimeout(a.eviction);
  endSource(a);
  a.buffer = null;
  a.finishHold?.();
  a.release?.();
}

export function close(d) {
  stop(d);
  d.context?.close().catch(() => {});
  d.context = d.gain = d.order = null;
}

function valid(d, a) {
  return !!a && d.current === a && !a.controller.signal.aborted && !document.hidden && same(d) &&
    (!d.config.capture || d.config.capture.blocked === false) && (!a.until || performance.now() < a.until);
}

function visible(a) {
  const row = document.querySelector('#ia-panel .ia-lines > .ia-agent:last-child');
  if (!row || row.dataset.iaEntry !== String(a.entry) || row.textContent !== a.text ||
      !row.getClientRects().length || getComputedStyle(row).visibility !== "visible") return false;
  const box = row.getBoundingClientRect(), log = row.closest(".ia-log").getBoundingClientRect();
  return box.bottom > Math.max(0, log.top) && box.top < Math.min(innerHeight, log.bottom) &&
    box.right > 0 && box.left < innerWidth;
}

export async function presented(d, entry, text) {
  // Cada fila recibe su propia generación. Solo se conserva el búfer para una repetición explícita de esa fila.
  const prior = d.current;
  const cached = valid(d, prior) && prior.entry === entry && prior.text === text ? prior.buffer : null;
  stop(d, "repeat");
  const a = d.current = { entry, text, serial: d.serial, locale: d.locale, controller: new AbortController(), cached };
  const signal = a.controller.signal;
  const cancel = () => { if (d.current === a) stop(d, "hidden"); };
  document.addEventListener("visibilitychange", cancel, { signal });
  for (const name of ["pagehide", "popstate", "hashchange"]) window.addEventListener(name, cancel, { signal });
  if (d.config.capture) {
    a.release = d.config.capture.subscribe(() => { if (d.current === a) stop(d, "capture"); });
    if (typeof a.release !== "function") { cancel(); return ""; }
  }
  if (!valid(d, a)) { if (d.current === a) stop(d, document.hidden ? "hidden" : "capture"); return ""; }
  await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
  if (!valid(d, a) || !visible(a)) { cancel(); return ""; }
  a.paint = performance.now();
  return "ok";
}

const digest = async data => Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", data)),
  b => b.toString(16).padStart(2, "0")).join("");

async function request(d, a, op, proof, order) {
  if (!valid(d, a) || !proof) throw new Error("Inactive");
  const response = await fetch(d.endpoint, {
    method: "POST", cache: "no-store", credentials: "include", redirect: "error", referrerPolicy: "no-referrer",
    headers: { "Content-Type": "application/json", "X-IA-Operation": op, "X-IA-Proof": proof },
    body: JSON.stringify(order), signal: a.controller.signal
  });
  const attempt = response.headers.get("X-IA-Attempt");
  if (!valid(d, a) || response.status !== (op === "clip" ? 200 : 204) || !attempt || (a.attempt && attempt !== a.attempt))
    throw new Error("Denied");
  return response;
}

async function watch(d, a) {
  try {
    while (valid(d, a)) {
      const timer = setTimeout(() => { if (d.current === a) stop(d, "supervision"); }, 2500);
      try { await request(d, a, "watch", a.grant, a.order); }
      finally { clearTimeout(timer); }
    }
  } catch { /* La pérdida de supervisión revoca también el búfer. */ }
  if (d.current === a) stop(d, "supervision");
}

async function fetchClip(d, a) {
  const proof = await d.config.proof(a.controller.signal);
  const sent = performance.now();
  const response = await request(d, a, "clip", proof, a.order);
  const header = name => response.headers.get("X-IA-" + name);
  const bytes = Number(response.headers.get("Content-Length")), duration = Number(header("Duration"));
  const seconds = duration / 1000;
  a.until = sent + Number(header("Remaining"));
  if (!Number.isFinite(a.until) || a.until <= performance.now() || a.until > sent + 120000 ||
      response.headers.get("Content-Type") !== "audio/mpeg" || !Number.isInteger(bytes) || bytes <= 0 || bytes > 262144 ||
      !(seconds > 0) || seconds * 24000 * 8 + bytes > 8388608 ||
      await digest(new TextEncoder().encode(a.text)) !== header("Text")) throw new Error("Invalid clip");
  if (!valid(d, a)) return "";
  a.profile = /^[0-9a-f]{64}$/.test(header("Profile")) ? header("Profile") : "";
  if (!a.manual) report(d, a, "eligible");
  a.grant = header("Grant");
  a.attempt = header("Attempt");
  a.expiry = setTimeout(() => { if (d.current === a) stop(d); }, a.until - performance.now());
  const encoded = new ArrayBuffer(bytes);
  const data = new Uint8Array(encoded), stream = response.body.getReader();
  let size = 0;
  for (;;) {
    const part = await stream.read();
    if (part.done) break;
    if (size + part.value.length > bytes || !valid(d, a)) return "";
    data.set(part.value, size);
    size += part.value.length;
  }
  if (size !== bytes || await digest(encoded) !== header("Sha256") || !valid(d, a)) return "";
  a.bytes = bytes;
  const buffer = await context(d).decodeAudioData(encoded);
  if (!valid(d, a) || buffer.length * buffer.numberOfChannels * 4 + bytes > 8388608 ||
      Math.abs(buffer.duration - seconds) > 0.25) return "";
  a.buffer = { audio: buffer, profile: a.profile, attempt: a.attempt, order: a.order, grant: a.grant, until: a.until,
    marks: JSON.parse(header("Marks") || "[]") };
  return "ok";
}

export async function load(d, text, repeat) {
  const a = d.current;
  if (!valid(d, a) || a.text !== text) return "";
  a.manual = repeat;
  a.order = d.order;
  if (repeat && a.cached && JSON.stringify(a.cached.order) === JSON.stringify(a.order)) {
    a.reused = true;
    a.profile = a.cached.profile;
    a.buffer = a.cached;
    a.until = a.cached.until;
    a.grant = a.cached.grant;
    a.attempt = a.cached.attempt;
    a.expiry = setTimeout(() => { if (d.current === a) stop(d); }, a.until - performance.now());
  }
  a.cached = null;
  a.loading = a.buffer ? Promise.resolve("ok") : fetchClip(d, a).catch(() => "");
  const ok = await a.loading;
  if (ok && valid(d, a)) return "ok";
  if (d.current === a) stop(d, "load");
  return "";
}

export async function confirmMove(d) {
  const a = d.current, movement = d.order;
  if (!valid(d, a)) return "";
  a.held = true;
  a.hold = new Promise(resolve => a.finishHold = resolve);
  if (a.source) await d.context.suspend();
  if (!await a.loading || !valid(d, a)) return "";
  await request(d, a, "move", a.grant, movement);
  return valid(d, a) ? "ok" : "";
}

export function resume(d) {
  const a = d.current;
  if (!valid(d, a)) return;
  a.held = false;
  a.finishHold?.();
  if (a.source) d.context.resume().catch(() => { if (d.current === a) stop(d); });
}

export async function play(d, manual) {
  const a = d.current;
  if (!valid(d, a) || !a.buffer || !visible(a)) return "";
  try { await request(d, a, "check", a.grant, a.order); }
  catch { if (d.current === a) stop(d, "authorization"); return ""; }
  if (a.held) await a.hold;
  if (!valid(d, a) || a.held || !visible(a) || (!manual && performance.now() - a.paint > 1200)) return "";
  const ctx = context(d);
  const evict = () => { a.eviction = setTimeout(() => { if (d.current === a) stop(d); }, 60000); };
  if (ctx.state !== "running") {
    a.finished = true;
    report(d, a, "skipped", "blocked");
    evict();
    return "";
  }
  const source = a.source = ctx.createBufferSource();
  source.buffer = a.buffer.audio;
  source.playbackRate.value = d.speed;
  source.connect(d.gain);
  source.onended = () => {
    if (d.current !== a || a.source !== source) return;
    a.finished = true;
    report(d, a, "ended");
    endSource(a);
    evict();
  };
  a.elapsed = 0;
  a.started = ctx.currentTime;
  source.start();
  report(d, a, "started");
  void watch(d, a);
  let index = 0;
  const tick = () => {
    if (!valid(d, a) || !visible(a)) { if (d.current === a) stop(d); return; }
    const position = a.elapsed + (ctx.currentTime - a.started) * source.playbackRate.value;
    const marks = a.buffer.marks;
    while (index < marks.length && marks[index].seconds <= position) {
      const mark = marks[index++];
      try { d.config.onMark?.(mark.name); } catch { /* Una pista secundaria no afecta a la guía. */ }
    }
    a.frame = requestAnimationFrame(tick);
  };
  a.frame = requestAnimationFrame(tick);
  return "ok";
}
