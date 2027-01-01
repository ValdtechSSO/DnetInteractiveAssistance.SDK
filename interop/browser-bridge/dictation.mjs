// Configuración privada de la aplicación. La página puede compartir el mismo coordinador entre runtimes.
const configuration = () => globalThis[Symbol.for("interactiveassistance.dictation")];
const local = Symbol.for("interactiveassistance.microphone");
const types = { WebMOpus: "audio/webm;codecs=opus", Mp4Aac: "audio/mp4;codecs=mp4a.40.2" };
const supported = name => Object.hasOwn(types, name) && MediaRecorder.isTypeSupported(types[name]);

// La parada automática mide volumen. Si el ruido impide detectar silencio se puede terminar a mano.
const silence = { step: 50, stop: 2000, noSpeech: 8000, minSpeech: 250, overFloor: 3, share: 0.6, minThreshold: 0.012, floor: 0.01, rise: 0.02 };

function silenceDetector() {
  let floor = silence.floor, speaking = false, speech = 0, quiet = 0, elapsed = 0;
  return (level, ms) => {
    elapsed += ms;
    const threshold = Math.max(silence.minThreshold, floor * silence.overFloor);
    if (level >= threshold) speaking = true;
    else if (level < threshold * silence.share) speaking = false;
    // El ruido de fondo solo se aprende mientras nadie habla.
    if (!speaking) floor = level < floor ? level : floor + (level - floor) * silence.rise;
    if (speaking) { quiet = 0; speech += ms; }
    else if (speech >= silence.minSpeech) quiet += ms;
    if (speech >= silence.minSpeech) return quiet >= silence.stop ? "silence" : "";
    return elapsed >= silence.noSpeech ? "empty" : "";
  };
}

function listen(d, stream) {
  if (!d.audio) return;
  try {
    const analyser = d.audio.createAnalyser();
    analyser.fftSize = 1024;
    // Solo mide: no se conecta a los altavoces.
    d.audio.createMediaStreamSource(stream).connect(analyser);
    void d.audio.resume().catch(() => {});
    const samples = new Float32Array(analyser.fftSize), detect = silenceDetector();
    let last = performance.now();
    d.meter = setInterval(() => {
      const now = performance.now(), ms = Math.min(now - last, 4 * silence.step);
      last = now;
      analyser.getFloatTimeDomainData(samples);
      const level = Math.sqrt(samples.reduce((sum, v) => sum + v * v, 0) / samples.length);
      // Digital silence is valid input. A suspended context cannot measure it.
      if (d.audio?.state !== "running" || !Number.isFinite(level)) return;
      const verdict = detect(level, ms);
      if (verdict === "silence") finish(d);
      else if (verdict) d.cancel?.(verdict);
    }, silence.step);
  } catch { deafen(d); /* Queda el botón de terminar. */ }
}

function deafen(d) {
  clearInterval(d.meter);
  const audio = d.audio;
  d.audio = null;
  if (audio && audio.state !== "closed") void audio.close().catch(() => {});
}

export function createCoordinator() {
  let active;
  return {
    tryReserve(owner, id) {
      if (active || !id) return null;
      const loss = new AbortController();
      const lease = { owner, id, signal: loss.signal, release() {
        if (active === lease) active = null;
      }};
      active = lease;
      return lease;
    }
  };
}

export function isLocal() { return configuration()?.provider?.kind === "tinyasr"; }

export function available(app, build) {
  const c = configuration();
  if (!c || c.appId !== app || c.appVersion !== build) return false;
  const configured = c.provider === undefined
    ? typeof c.proof === "function" && new URL(c.endpoint, location.href).protocol === "https:"
    : isLocal() && c.endpoint === undefined && c.proof === undefined && c.provider.supported();
  return configured && !c.signal?.aborted &&
    (!c.applicationRecords || typeof c.coordinator?.tryReserve === "function") &&
    isSecureContext && !!navigator.mediaDevices?.getUserMedia && !!globalThis.MediaRecorder &&
    typeof AbortSignal.any === "function" && typeof AbortSignal.timeout === "function" &&
    Object.keys(types).some(supported);
}

export function create(app, build, onDevice) {
  // La fuente anunciada en el panel queda fijada antes de la pulsación.
  if (!available(app, build) || onDevice !== isLocal() || document.hidden) throw Error("unavailable");
  const config = configuration();
  const controller = new AbortController();
  const d = { config, controller, app, build, url: location.href, identity: [config.tenant, config.user],
    provider: config.provider, revocation: config.signal,
    endpoint: onDevice ? null : new URL(config.endpoint, location.href).href, coordinator: config.coordinator,
    shared: !!config.applicationRecords };
  // Dentro de la pulsación, antes de cualquier espera: Safari solo activa el audio desde un gesto.
  try { d.audio = new AudioContext(); } catch { /* Sin medidor no hay parada automática. */ }
  const cancel = () => close(d);
  const options = { signal: controller.signal };
  config.signal?.addEventListener("abort", cancel, options);
  document.addEventListener("visibilitychange", cancel, options);
  for (const event of ["pagehide", "hashchange", "popstate"]) window.addEventListener(event, cancel, options);
  d.check = setInterval(() => { if (!valid(d)) close(d); }, 200);
  return d;
}

function valid(d) {
  const c = configuration();
  return !d.controller.signal.aborted && !document.hidden && location.href === d.url && c === d.config &&
    c.appId === d.app && c.appVersion === d.build && c.user === d.identity[1] && c.tenant === d.identity[0] &&
    !!c.applicationRecords === d.shared && c.coordinator === d.coordinator && c.provider === d.provider &&
    c.signal === d.revocation && !d.revocation?.aborted &&
    (!d.until || performance.now() < d.until);
}

export function invalidated(d) {
  return new Promise(resolve => {
    if (!valid(d)) resolve("");
    else d.controller.signal.addEventListener("abort", () => resolve(""), { once: true });
  });
}

function stop(stream) {
  for (const track of stream?.getTracks() ?? []) track.stop();
}

export function release(d) {
  const lease = d.lease;
  d.lease = null;
  if (!lease) return;
  lease.signal.removeEventListener("abort", d.lost);
  try { lease.release(); } catch { close(d); }
}

export function close(d) {
  if (d.controller.signal.aborted) return;
  clearInterval(d.check);
  d.controller.abort();
  d.session = null;
  d.cancel?.("cancel");
  deafen(d);
  stop(d.stream);
  d.stream = null;
  d.grant = null;
  release(d);
}

async function request(d, operation, proof, body) {
  if (d.provider || !d.endpoint) throw Error("unavailable");
  const headers = { "X-IA-Operation": operation, "X-IA-Proof": proof, "X-IA-Attempt": d.id };
  if (body) headers["Content-Type"] = types[d.format].split(";")[0];
  const signal = AbortSignal.any([d.controller.signal, AbortSignal.timeout(body ? 40000 : 6000)]);
  const response = await fetch(d.endpoint, { method: "POST", cache: "no-store", credentials: "include",
    redirect: "error", referrerPolicy: "no-referrer", headers, body, signal });
  if (!valid(d) || (response.ok && response.headers.get("X-IA-Attempt") !== d.id)) throw Error("expired");
  return response;
}

async function watch(d) {
  try {
    while (valid(d)) {
      if ((await request(d, "watch", d.grant)).status !== 204) break;
    }
  } catch { /* La pérdida de supervisión invalida todo el intento. */ }
  close(d);
}

export async function authorize(d, id, locale) {
  if (!valid(d) || d.id) return "";
  d.id = id;
  if (d.provider) {
    const format = Object.keys(types).find(supported);
    if (!format) return "";
    const session = await d.provider.prepare(locale, d.controller.signal);
    if (!session || !valid(d)) return "";
    d.session = session;
    d.locale = locale;
    d.format = format;
    d.until = performance.now() + 120000;
    return format + "|120000";
  }
  const proof = await d.config.proof(id, locale, d.controller.signal);
  if (!proof || !valid(d)) return "";
  const before = performance.now();
  const response = await request(d, "authorize", proof);
  if (response.status !== 204 || response.headers.get("X-IA-Locale") !== locale) return "";
  d.grant = response.headers.get("X-IA-Grant");
  const ms = Number(response.headers.get("X-IA-Remaining"));
  if (!d.grant || !Number.isInteger(ms) || ms <= 0 || ms > 120000) return "";
  d.until = before + ms;
  d.format = response.headers.get("X-IA-Formats")?.split(",").find(supported);
  if (!d.format || !valid(d)) return "";
  void watch(d);
  return d.format + "|" + Math.floor(d.until - performance.now());
}

export function reserve(d) {
  if (!valid(d) || !(d.provider ? d.session : d.grant) || d.lease) return false;
  const coordinator = d.shared ? d.coordinator : (globalThis[local] ??= createCoordinator());
  const lease = coordinator.tryReserve("assistant", d.id);
  if (!lease) return false;
  if (lease.owner !== "assistant" || lease.id !== d.id || !(lease.signal instanceof AbortSignal) || lease.signal.aborted ||
      typeof lease.release !== "function") {
    if (lease.owner === "assistant" && lease.id === d.id) lease.release?.();
    return false;
  }
  d.lease = lease;
  d.lost = () => close(d);
  lease.signal.addEventListener("abort", d.lost, { once: true });
  return true;
}

export async function start(d) {
  if (!valid(d) || !d.lease || d.recording) return "unavailable";
  d.recording = true;
  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
    if (!valid(d) || !d.lease || !stream.getAudioTracks().some(t => t.readyState === "live")) {
      stop(stream);
      return "unavailable";
    }
    d.stream = stream;
    const recorder = new MediaRecorder(stream, { mimeType: types[d.format], audioBitsPerSecond: 64000 });
    const chunks = [];
    let size = 0, timer, settled = false;
    d.recorder = recorder;
    d.done = new Promise(resolve => {
      const end = reason => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        deafen(d);
        d.reason = reason;
        if (recorder.state !== "inactive") recorder.stop();
        stop(stream);
        d.stream = null;
        d.recorder = null;
        d.cancel = null;
        resolve(reason ? null : new Blob(chunks, { type: recorder.mimeType }));
        chunks.length = 0;
      };
      d.cancel = end;
      recorder.ondataavailable = e => {
        if (settled) return;
        size += e.data.size;
        if (size >= 2097152) end("limit");
        else if (e.data.size) chunks.push(e.data);
      };
      recorder.onstop = () => end(d.finished && size && valid(d) ? "" : "invalid");
      recorder.onerror = () => end("invalid");
      for (const track of stream.getAudioTracks()) track.onended = () => end("invalid");
      timer = setTimeout(() => end("limit"), 30000);
    });
    d.started = performance.now();
    recorder.start(250);
    listen(d, stream);
    return "ok";
  } catch (e) {
    d.cancel?.("invalid");
    stop(stream);
    return e.name === "NotAllowedError" ? "denied" : "unavailable";
  }
}

export function finish(d) {
  if (!valid(d) || d.recorder?.state !== "recording") return;
  if (performance.now() - d.started >= 30000) return d.cancel("limit");
  d.finished = true;
  d.recorder.stop();
}

export async function read(d) {
  const blob = await d.done;
  d.done = null;
  if (!blob || !valid(d)) return new Uint8Array();
  return new Uint8Array(await blob.arrayBuffer());
}

export function reason(d) { return d.reason ?? ""; }

// La confirmación vuelve a autorizar el intento sin transferir texto ni repetir la subida.
export async function check(d, locale) {
  if (!valid(d) || !d.sent) return false;
  if (d.provider) return d.review === true && locale === d.locale;
  if (!d.grant) return false;
  try {
    const response = await request(d, "check", d.grant);
    return response.status === 204 && response.headers.get("X-IA-Locale") === locale && valid(d);
  } catch { return false; }
}

export async function submit(d, bytes) {
  if (!valid(d) || !d.finished || d.sent || d.lease || d.stream || !bytes.length || bytes.length >= 2097152)
    return "!InvalidClip";
  d.sent = true;
  if (d.provider) {
    try {
      const text = await d.session.transcribe(bytes);
      if (!valid(d)) return "!Unauthorized";
      if (!text.trim()) return "!NoSpeech";
      d.review = true;
      return "=" + text;
    } catch { return "!Unavailable"; }
    finally { d.session = null; bytes.fill(0); }
  }
  try {
    const response = await request(d, "submit", d.grant, bytes);
    if (response.status !== 200) return "!" + (response.headers.get("X-IA-Error") ?? "Unavailable");
    if (response.headers.get("Content-Type")?.split(";")[0] !== "text/plain") return "!InvalidResponse";
    const text = await response.text();
    return valid(d) ? "=" + text : "!Unauthorized";
  } catch { return "!Uncertain"; }
}
