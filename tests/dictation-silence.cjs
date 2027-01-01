// Parada automática al dejar de hablar: grabadora real del navegador y señal de Web Audio. Ningún micrófono.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const pw = require(process.env.PLAYWRIGHT_PACKAGE ||
  process.env.HOME + "/.nuget/packages/microsoft.playwright/1.61.0/.playwright/package");
const script = fs.readFileSync(path.join(__dirname, "../interop/browser-bridge/dictation.mjs"), "utf8");
const origin = "https://silence.example";

// voice: tramos [inicio, fin] en segundos. noise: ruido de fondo. manual: segundos hasta pulsar terminar.
const cases = {
  "se para tras dejar de hablar": { voice: [[0.3, 1.8]], end: [3.5, 5], reason: "" },
  "respeta una pausa corta": { voice: [[0.3, 1.3], [2.8, 3.8]], end: [5.5, 7], reason: "" },
  "con ruido de fondo": { voice: [[0.5, 2]], noise: 0.004, end: [3.7, 5.4], reason: "" },
  "silencio digital": { voice: [], noise: 0, end: [7.7, 9.8], reason: "empty" },
  "un golpe no es voz": { voice: [[0.5, 0.6]], noise: 0.002, end: [7.7, 9.8], reason: "empty" },
  "terminar a mano": { voice: [[0, 9]], manual: 1.5, end: [1.4, 2.5], reason: "" },
  "sin medidor no decide": { voice: [[0, 1]], blind: true, manual: 4, end: [3.9, 5], reason: "" },
};

async function run(browser, name, test) {
  const context = await browser.newContext(), page = await context.newPage();
  try {
    await page.route("**/*", route => route.fulfill(route.request().url().endsWith(".mjs")
      ? { contentType: "text/javascript", body: script } : { contentType: "text/html", body: "<button>Dictar</button>" }));
    await page.goto(origin);
    await page.evaluate(test => {
      const contexts = window.contexts = [], Native = AudioContext;
      window.AudioContext = class extends Native {
        constructor() { super(); contexts.push(this); }
        createMediaStreamSource(stream) {
          if (test.blind) throw Error("no meter");
          return super.createMediaStreamSource(stream);
        }
      };
      Object.defineProperty(navigator, "mediaDevices", { value: { async getUserMedia() {
        const audio = new Native(), out = audio.createMediaStreamDestination(), tone = audio.createOscillator(), gain = audio.createGain();
        await audio.resume();
        const at = audio.currentTime;
        gain.gain.value = 0;
        for (const [from, to] of test.voice) {
          gain.gain.setValueAtTime(0.2, at + from);
          gain.gain.setValueAtTime(0, at + to);
        }
        tone.connect(gain).connect(out);
        tone.start();
        const buffer = audio.createBuffer(1, audio.sampleRate, audio.sampleRate), data = buffer.getChannelData(0);
        for (let i = 0; i < data.length; i++) data[i] = (Math.random() * 2 - 1) * (test.noise ?? 0.0005);
        const noise = audio.createBufferSource();
        noise.buffer = buffer;
        noise.loop = true;
        noise.connect(out);
        noise.start();
        return window.stream = out.stream;
      } } });
      window[Symbol.for("interactiveassistance.dictation")] = { appId: "a", appVersion: "1",
        provider: { kind: "tinyasr", supported: () => true, prepare: async () => ({ transcribe: async bytes => "clip " + bytes.length }) } };
      document.querySelector("button").onclick = () => {
        window.result = (async () => {
          const m = await import("/dictation.mjs"), d = m.create("a", "1", true);
          await m.authorize(d, "1", "es-ES");
          m.reserve(d);
          const started = await m.start(d), from = performance.now();
          if (test.manual) setTimeout(() => m.finish(d), test.manual * 1000);
          const audio = await m.read(d), seconds = (performance.now() - from) / 1000;
          m.release(d);
          const draft = audio.length ? await m.submit(d, audio) : "";
          m.close(d);
          return { started, seconds, reason: m.reason(d), draft, live: stream.getTracks().some(t => t.readyState === "live") };
        })();
      };
    }, test);
    await page.click("button");
    const result = await page.evaluate(() => window.result);
    assert.equal(result.started, "ok");
    assert.ok(result.seconds >= test.end[0] && result.seconds <= test.end[1], `${result.seconds} s`);
    assert.equal(result.reason, test.reason);
    if (test.reason) assert.equal(result.draft, "");
    else assert.match(result.draft, /^=clip \d+$/);
    assert.equal(result.live, false);
    await page.waitForFunction(() => contexts.length === 1 && contexts[0].state === "closed");
    console.log(browser.browserType().name(), "OK ·", name, result.seconds.toFixed(1) + " s");
  } catch (error) { throw Error(name + ": " + error.message, { cause: error }); }
  finally { await context.close(); }
}

(async () => {
  const names = process.argv.slice(2);
  await Promise.all((names.length ? names : ["chromium", "webkit"]).map(async engine => {
    const browser = await pw[engine].launch(engine === "chromium" ? { args: ["--mute-audio"] } : {});
    try { await Promise.all(Object.entries(cases).map(([name, test]) => run(browser, name, test))); }
    finally { await browser.close(); }
  }));
})().catch(error => { console.error(error); process.exitCode = 1; });
