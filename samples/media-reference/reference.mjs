import { open } from "/browser/Minimal.mjs";

const locale = new URLSearchParams(location.search).get("lang") === "en-US" ? "en-US" : "es-ES";
document.documentElement.lang = locale;
const response = await fetch("/bind/" + locale, { method: "POST", cache: "no-store" });
if (!response.ok) throw Error("Session unavailable");
const { id, binding, voice, dictation, ...identity } = await response.json();
const base = location.origin + "/tab/" + id;

async function post(path, signal, headers = {}) {
    const result = await fetch(base + path, { method: "POST", signal, cache: "no-store", redirect: "error",
        headers: { ...headers, "X-Reference-Binding": binding } });
    if (!result.ok) throw Error("Permission denied");
    return result.text();
}

// La aplicación y la ayuda reservan el mismo dispositivo. El aviso es síncrono y anterior a la captura.
function sharedRecorder() {
    let owner;
    const observers = new Set();
    const capture = {
        get blocked() { return !!owner; },
        subscribe(callback) { observers.add(callback); return () => observers.delete(callback); }
    };
    const coordinator = {
        tryReserve(who, attempt) {
            if (owner || !attempt) return null;
            const source = new AbortController();
            const lease = { owner: who, id: attempt, signal: source.signal, release() {
                if (owner === lease) owner = null;
            } };
            owner = lease;
            for (const stop of observers) stop();
            return lease;
        }
    };
    let stream, lease, recorder;
    function stop() {
        if (recorder?.state === "recording") recorder.stop();
        recorder = null;
        stream?.getTracks().forEach(track => track.stop());
        stream = null;
        lease?.release();
        lease = null;
    }
    addEventListener("pagehide", stop);
    return { capture, coordinator, stop, async start() {
        const reservation = coordinator.tryReserve("application", crypto.randomUUID());
        if (!reservation) return false;
        lease = reservation;
        try {
            const audio = await navigator.mediaDevices.getUserMedia({ audio: true });
            if (lease !== reservation) {
                audio.getTracks().forEach(track => track.stop());
                return false;
            }
            stream = audio;
            recorder = new MediaRecorder(stream);
            // En este ensayo se descartan los fragmentos de la aplicación sin enviarlos.
            recorder.start(250);
            return true;
        } catch {
            if (lease === reservation) stop();
            return false;
        }
    } };
}

const recorder = new URLSearchParams(location.search).has("recorder") ? sharedRecorder() : null;
if (voice) globalThis[Symbol.for("interactiveassistance.narration")] = {
    ...identity, endpoint: base + "/voice", capture: recorder?.capture,
    proof: signal => post("/voice-proof", signal),
    preferences: {
        read: key => JSON.parse(localStorage.getItem(key)),
        write: (key, value) => localStorage.setItem(key, JSON.stringify(value))
    }
};
if (dictation) globalThis[Symbol.for("interactiveassistance.dictation")] = {
    ...identity, endpoint: base + "/dictation", coordinator: recorder?.coordinator, applicationRecords: !!recorder,
    proof: (attempt, language, signal) => post("/dictation-proof", signal,
        { "X-IA-Attempt": attempt, "X-Locale": language })
};

// Controles exclusivos del ensayo. La prueba, la sesión y la credencial permanecen privadas.
globalThis.reference = {
    withdraw: feature => post("/withdraw/" + feature),
    startRecorder: recorder?.start,
    stopRecorder: recorder?.stop
};
const app = await open();
app.startLocalized(base, locale);
