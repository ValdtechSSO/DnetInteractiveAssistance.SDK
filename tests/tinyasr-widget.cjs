// Widget publicado, motor WASM real y clips WebM sintéticos. Ningún acceso a dispositivos o proveedores.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const pw = require(process.env.PLAYWRIGHT_PACKAGE ||
  process.env.HOME + "/.nuget/packages/microsoft.playwright/1.61.0/.playwright/package");
const [engine = "chromium", widget = "artifacts/tiny-1/widget", assets = "artifacts/tiny-0",
  corpus = "artifacts/prod6/dictation-expanded-01"] = process.argv.slice(2);
const origin = "https://tiny.example";
const provider = "/_content/InteractiveAssistance.Dictation.TinyASR/tinyasr.mjs";
const cacheName = "interactiveassistance.tinyasr.v10";
const read = file => fs.readFileSync(path.join(corpus, file + ".webm")).toString("base64");

// Comparación opcional del módulo publicado con la ejecución Web Audio de TINY-0.
async function parity(page, baseline) {
  const { createHash } = require("node:crypto");
  const group = JSON.parse(fs.readFileSync(baseline, "utf8"));
  assert.equal(group.engine, engine);
  assert.ok(group.webAudio && group.mode === "file" && !group.priority);
  const contrasts = process.env.IA_TINY_CONTRASTS || "artifacts/prod6/english-precision-02/control";
  const profiles = JSON.parse(fs.readFileSync(path.join(corpus, "batch.json"), "utf8")).profiles;
  const terms = Object.fromEntries(profiles.map(p => [p.locale.slice(0, 2), p.terms]));
  await page.evaluate(async ({ provider, terms }) => {
    const { createTinyAsr } = await import(provider);
    lab.batch = createTinyAsr({ terms, confirmDownload: () => false });
  }, { provider, terms });
  const differences = [];
  let count = 0;
  for (const run of group.runs) {
    for (const row of run.rows.filter(r => r.glossary)) {
      const file = row.locale + "-" + row.sample + ".webm";
      assert.match(file, /^[a-zA-Z0-9-]+\.webm$/);
      const clip = fs.readFileSync(path.join(row.group === "original" ? corpus : contrasts, file));
      assert.equal(createHash("sha256").update(clip).digest("hex"), row.audioSha256);
      const actual = await page.evaluate(async ({ locale, audio }) => {
        const lifetime = new AbortController();
        try {
          const session = await lab.batch.prepare(locale, lifetime.signal);
          const draft = await session.transcribe(Uint8Array.from(atob(audio), c => c.charCodeAt(0)));
          if (lab.workers) throw Error("worker retained");
          return draft;
        } finally { lifetime.abort(); }
      }, { locale: row.locale, audio: clip.toString("base64") });
      if (actual !== row.draft) differences.push(file);
      count++;
    }
    console.log(engine, run.locale, count, "TinyASR clips checked");
  }
  assert.equal(count, 120);
  assert.deepEqual(differences, []);
}

async function test(browser) {
  const page = await browser.newPage();
  const failures = [], downloads = [], frames = [];
  let corrupt = false;
  page.setDefaultTimeout(15000);
  page.on("pageerror", e => failures.push(e.message));
  await page.routeWebSocket("**/*", socket => {
    assert.equal(socket.url(), "wss://tiny.example/assistance");
    socket.onMessage(raw => {
      const frame = JSON.parse(raw);
      frames.push(frame);
      if (frame.type === "sessionStart") socket.send(JSON.stringify({ type: "sessionReady", body: {
        schemaVersion: "0.7.0", sessionId: frame.body.sessionId, mode: "guided",
        commands: ["highlight", "explain"], knowledgeAvailable: true, stateOnQuestion: true
      } }));
    });
  });
  await page.route("**/*", route => {
    const req = route.request(), url = new URL(req.url()), file = url.pathname;
    if (url.protocol === "blob:" && url.origin === origin) return route.continue();
    if (url.origin !== origin || req.method() !== "GET" || req.postDataBuffer() || url.search) {
      failures.push("unexpected request");
      return route.abort();
    }
    if (file === "/") return route.fulfill({ contentType: "text/html", body:
      '<!doctype html><html lang="es-ES"><body><main>Example</main></body></html>' });
    if (file === "/help.json") return route.fulfill({ json: { appId: "test", appVersion: "1" } });
    if (file === "/controls.json") return route.fulfill({ json: { targets: [] } });
    if (file === "/theme.css") return route.fulfill({ contentType: "text/css", body: "" });
    if (file.startsWith("/tinyasr/")) {
      const name = path.basename(file);
      assert.ok(["en-es-it-pt.tzf.gz", "en-ru-uk.tzf.gz", "tinyasr.wasm", "silero_vad.onnx.gz"].includes(name));
      downloads.push(name);
      const body = fs.readFileSync(path.join(assets, name));
      if (corrupt) body[0] ^= 1;
      return route.fulfill({ body, contentType: "application/octet-stream" });
    }
    const asset = path.resolve(widget, "." + file);
    if (!asset.startsWith(path.resolve(widget) + path.sep) || !fs.existsSync(asset)) {
      if (file !== "/favicon.ico") failures.push(file);
      return route.abort();
    }
    const mime = { ".wasm": "application/wasm", ".js": "text/javascript", ".mjs": "text/javascript", ".css": "text/css" };
    return route.fulfill({ path: asset, contentType: mime[path.extname(asset)] });
  });
  await page.goto(origin);
  await page.evaluate(async url => {
    const { createTinyAsr } = await import(url);
    const lab = window.lab = { opens: 0, live: 0, workers: 0, prompts: [], accept: false, revoke: new AbortController(),
      nativeRecorder: window.MediaRecorder };
    window.Worker = class extends Worker {
      constructor(url, options) {
        super(url, options);
        if (String(url).endsWith("/tinyasr-worker.mjs")) {
          this.local = true;
          lab.workers++;
        }
      }
      terminate() {
        if (this.local) { this.local = false; lab.workers--; }
        super.terminate();
      }
    };
    const decode = OfflineAudioContext.prototype.decodeAudioData;
    OfflineAudioContext.prototype.decodeAudioData = async function (...args) {
      if (lab.delayDecode) await new Promise(resolve => lab.resume = resolve);
      return decode.apply(this, args);
    };
    Object.defineProperty(navigator, "mediaDevices", { value: { async getUserMedia() {
      lab.opens++;
      if (lab.native) {
        const context = lab.context = new AudioContext();
        await context.resume();
        const source = context.createBufferSource(), output = context.createMediaStreamDestination();
        source.buffer = await context.decodeAudioData(Uint8Array.from(atob(lab.audio), c => c.charCodeAt(0)).buffer);
        source.connect(output);
        source.onended = () => { lab.ended = true; };
        source.start(context.currentTime + 0.3);
        lab.track = output.stream.getAudioTracks()[0];
        return output.stream;
      }
      lab.live++;
      const track = { readyState: "live", stop() {
        if (this.readyState === "live") lab.live--;
        this.readyState = "ended";
      } };
      return { getTracks: () => [track], getAudioTracks: () => [track] };
    } } });
    window.MediaRecorder = class {
      static isTypeSupported(type) { return type.startsWith("audio/webm"); }
      mimeType = "audio/webm;codecs=opus";
      start() { this.state = "recording"; }
      stop() {
        this.state = "inactive";
        queueMicrotask(() => {
          this.ondataavailable({ data: new Blob([Uint8Array.from(atob(lab.audio), c => c.charCodeAt(0))]) });
          this.onstop();
        });
      }
    };
    lab.config = window[Symbol.for("interactiveassistance.dictation")] = {
      appId: "test", appVersion: "1", signal: lab.revoke.signal,
      provider: createTinyAsr({ terms: { es: ["Guardar", "CSV"], en: ["Save", "CSV"] },
        confirmDownload: async ({ language, bytes }) => {
          lab.prompts.push([language, bytes]);
          if (lab.hold) await new Promise(resolve => lab.proceed = resolve);
          return lab.accept;
        } })
    };
    await import("/help.mjs");
  }, provider);
  const el = key => page.locator(".ia-" + key);
  const click = key => el(key).click();
  const idle = () => el("dictate").waitFor();
  const questions = () => frames.filter(f => f.type === "userMessage").map(f => f.body.text);
  const audio = async name => page.evaluate(bytes => { lab.audio = bytes; }, read(name));
  const dictate = async () => {
    await click("dictate");
    await el("finish").waitFor();
    await click("finish");
  };
  const draft = async expected => {
    await dictate();
    await el("draft").waitFor();
    assert.match(await el("draft").inputValue(), expected);
    assert.equal(await page.evaluate(() => lab.live), 0);
    await page.waitForFunction(() => document.activeElement?.classList.contains("ia-draft"));
  };
  try {
    await click("toggle");
    await idle();
    assert.match(await el("dictation-status").innerText(), /este dispositivo/);
    assert.deepEqual(await page.evaluate(() => [lab.opens, lab.prompts.length]), [0, 0]);
    assert.deepEqual(downloads, []);
    // Impedir que otra configuración convierta el panel local en una subida HTTPS.
    await page.evaluate(() => {
      window[Symbol.for("interactiveassistance.dictation")] = {
        appId: "test", appVersion: "1", endpoint: "/dictation", proof: () => "unused"
      };
    });
    await click("dictate");
    await idle();
    await page.evaluate(() => { window[Symbol.for("interactiveassistance.dictation")] = lab.config; });
    await click("dictate"); // rechazar la primera descarga
    await idle();
    assert.equal(await page.evaluate(() => lab.opens), 0);
    assert.deepEqual(downloads, []);
    await page.evaluate(() => { lab.accept = true; lab.hold = true; });
    await click("dictate");
    await page.waitForFunction(() => !!lab.proceed);
    await click("discard");
    await page.evaluate(() => { lab.hold = false; lab.proceed(); });
    await idle();
    assert.deepEqual(downloads, []);
    corrupt = true;
    await click("dictate");
    await idle();
    assert.equal(await page.evaluate(() => lab.opens), 0);
    assert.deepEqual(downloads, ["tinyasr.wasm"]);
    corrupt = false;
    downloads.length = 0;
    await audio("es-ES-create-02-clean");
    await draft(/tres clientes/i);
    assert.equal(await page.evaluate(() => lab.workers), 0);
    assert.deepEqual(downloads, ["tinyasr.wasm", "silero_vad.onnx.gz", "en-es-it-pt.tzf.gz"]);
    assert.deepEqual(frames.map(f => f.type), ["sessionStart"]);
    await click("discard");
    await idle();
    await page.evaluate(() => { lab.delayDecode = true; });
    await dictate();
    await page.waitForFunction(() => !!lab.resume);
    assert.deepEqual(await page.evaluate(() => [lab.live, lab.workers]), [0, 1]);
    await click("discard");
    await idle();
    await page.evaluate(() => { lab.delayDecode = false; lab.resume(); });
    assert.equal(await page.evaluate(() => lab.workers), 0);
    // Grabar una fuente sintética con el MediaRecorder del navegador, sin abrir el micrófono real.
    await page.evaluate(() => {
      lab.fakeRecorder = window.MediaRecorder;
      window.MediaRecorder = lab.nativeRecorder;
      lab.native = true;
    });
    await click("dictate");
    await el("finish").waitFor();
    await page.waitForFunction(() => lab.ended);
    await page.waitForTimeout(300);
    await click("finish");
    await el("draft").waitFor();
    assert.match(await el("draft").inputValue(), /tres clientes/i);
    assert.equal(await page.evaluate(() => lab.track.readyState), "ended");
    await page.evaluate(async () => {
      await lab.context.close();
      window.MediaRecorder = lab.fakeRecorder;
      lab.native = false;
    });
    await click("discard");
    await idle();
    await audio("es-ES-control-silence");
    await dictate();
    await idle();
    assert.match(await el("dictation-status").innerText(), /No se detectó voz/);
    assert.equal(downloads.length, 3);
    await audio("es-ES-create-02-clean");
    await draft(/tres clientes/i);
    assert.equal(downloads.length, 3);
    await page.evaluate(() => document.documentElement.lang = "en-US");
    await idle();
    assert.equal(await el("draft").count(), 0);
    assert.match(await el("dictation-status").innerText(), /this device/);
    await audio("en-US-create-02-clean");
    await draft(/three customers/i);
    assert.deepEqual(downloads.slice(3), ["en-ru-uk.tzf.gz"]);
    assert.deepEqual(questions(), []);
    await el("draft").fill("Edited question");
    await click("confirm");
    await el("user").waitFor();
    assert.deepEqual(questions(), ["Edited question"]);
    assert.equal(await page.evaluate(async () => {
      const { provider } = lab.config;
      return await provider.prepare("fr-FR", new AbortController().signal) === null;
    }), true);
    await page.evaluate(async name => {
      const cache = await caches.open(name);
      await cache.put("/tinyasr/tinyasr.wasm", new Response("corrupt"));
    }, cacheName);
    await draft(/three customers/i);
    assert.deepEqual(downloads.slice(4), ["tinyasr.wasm"]);
    await page.evaluate(() => lab.revoke.abort());
    await idle();
    assert.deepEqual(await page.evaluate(() => [lab.workers, lab.live]), [0, 0]);
    assert.equal(await el("draft").count(), 0);
    assert.deepEqual(questions(), ["Edited question"]);
    assert.deepEqual(await page.evaluate(async name => {
      const keys = await (await caches.open(name)).keys();
      return keys.map(k => new URL(k.url).pathname).sort();
    }, cacheName), [...new Set(downloads)].map(n => "/tinyasr/" + n).sort());
    if (process.env.IA_TINY_BATCH) {
      await parity(page, process.env.IA_TINY_BATCH);
      assert.equal(downloads.length, 5);
    }
    assert.deepEqual(failures, []);
    console.log(engine, browser.version(), "TinyASR ES/EN, consent, cache, cancellation, review and confirmation OK");
  } catch (e) {
    console.error(await page.evaluate(() => [document.body.innerText.slice(-340), lab.opens, lab.prompts]),
      failures, downloads, frames.map(f => f.type));
    throw e;
  } finally { await page.close(); }
}

(async () => {
  const browser = await pw[engine].launch({ timeout: 30000 });
  try { await test(browser); } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
