// Widget publicado, MediaRecorder real, señal de Web Audio y transporte interceptado en el navegador.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { execFileSync } = require("node:child_process");
const playwright = require(process.env.PLAYWRIGHT_PACKAGE ||
  process.env.HOME + "/.nuget/packages/microsoft.playwright/1.61.0/.playwright/package");
const root = path.resolve(process.argv[2] || "artifacts/stt3/widget");
const origin = "https://widget.example";
const manual = process.argv.includes("--device");
const aac = process.argv.includes("--aac") && !manual;
const rollback = process.argv.includes("--rollback") && !manual;
const previous = rollback && process.env.IA_PREVIOUS_WEB ? path.resolve(process.env.IA_PREVIOUS_WEB) : null;
const sustained = rollback && process.argv.includes("--sustained");
const measureRss = sustained && process.argv.includes("--rss");
const phrase = "No eliminar la cuenta 📄";
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

// Solo se consultan los procesos de renderizado de este navegador de prueba.
// La suma RSS incluye memoria compartida y la máquina virtual, además del montón JS.
async function rendererMemory(session) {
  const { processInfo } = await session.send("SystemInfo.getProcessInfo");
  const ids = processInfo.filter(p => p.type === "renderer").map(p => p.id);
  assert.ok(ids.length > 0 && ids.every(id => Number.isSafeInteger(id) && id > 0));
  const sizes = execFileSync("ps", ["-o", "rss=", "-p", ids.join(",")], { encoding: "utf8" })
    .trim().split(/\s+/).map(Number);
  assert.equal(sizes.length, ids.length);
  assert.ok(sizes.every(value => Number.isFinite(value) && value > 0));
  return { renderers: sizes.length, rssBytes: sizes.reduce((n, size) => n + size * 1024, 0) };
}

async function test(browser, locale, shared, disabled = false, confirm = false) {
  let published = rollback ? path.join(root, "both") : root;
  const page = await browser.newPage({ viewport: { width: shared ? 375 : 1200, height: 800 } });
  page.setDefaultTimeout(5000);
  const errors = [], frames = [], uploads = [], ops = [];
  const modules = new Map();
  const questions = [];
  let ready, revoked = false, hold = false, check = "ok", disconnect, session;
  page.on("pageerror", e => errors.push(e.message));
  page.on("requestfailed", r => { if (!r.url().endsWith("/dictation")) console.error(r.url(), r.failure()); });
  page.on("console", event => { if (event.type() === "error" && !event.text().includes("403")) console.error(event.text().slice(0, 400)); });
  await page.addInitScript(({shared, manual, rollback, sustained}) => {
    window.lab = { tracks: [], opens: 0, events: [], mode: "normal" };
    const timer = window.setTimeout;
    window.setTimeout = (fn, ms, ...args) => timer(fn, lab.mode === "limit" && ms === 30000 ? 400 : ms, ...args);
    const coordinator = {
      tryReserve(owner, id) {
        if (lab.active) return null;
        const loss = new AbortController();
        const lease = lab.active = { owner, id, signal: loss.signal, lose: () => loss.abort(),
          release() { if (lab.active === lease) { lab.active = null; lab.events.push("release"); } } };
        return lease;
      }
    };
    window[Symbol.for("interactiveassistance.dictation")] = {
      appId: "test", appVersion: "1", endpoint: location.origin + "/dictation",
      proof: async () => { lab.events.push("proof"); return "test-proof"; },
      applicationRecords: shared, coordinator: shared ? coordinator : undefined
    };
    window[Symbol.for("interactiveassistance.narration")] = {
      appId: "test", appVersion: "1", endpoint: location.origin + "/voice",
      proof: () => { lab.events.push("voice"); return ""; }
    };
    if (rollback) Object.assign(window[Symbol.for("interactiveassistance.narration")], {
      user: "test", tenant: "test", preferences: {
        read: key => JSON.parse(sessionStorage.getItem(key) || "null"),
        write: (key, value) => sessionStorage.setItem(key, JSON.stringify(value))
      }
    });
    if (sustained) {
      // Solo referencias débiles. La escucha de visibilidad pertenece al intento de dictado.
      lab.signals = [];
      const listen = document.addEventListener.bind(document);
      document.addEventListener = (name, callback, options) => {
        if (name === "visibilitychange" && options?.signal)
          lab.signals.push(new WeakRef(options.signal));
        return listen(name, callback, options);
      };
      const start = MediaRecorder.prototype.start;
      MediaRecorder.prototype.start = function (...args) {
        const cycle = lab.opens;
        this.addEventListener("dataavailable", e => {
          if (e.data.size && lab.opens === cycle) lab.ready = cycle;
        });
        return start.apply(this, args);
      };
    }
    lab.mock = async () => {
      lab.opens++;
      lab.events.push("open");
      if (lab.mode === "denied") throw new DOMException("denied", "NotAllowedError");
      const context = lab.context ??= new AudioContext();
      await context.resume();
      // Una sola fuente sintética. Cada adquisición entrega al widget una pista propia y cerrable.
      if (!sustained || !lab.source) {
        const tone = context.createOscillator(), output = context.createMediaStreamDestination();
        tone.connect(output);
        tone.start();
        lab.source = { tone, output };
      }
      const stream = sustained ? lab.source.output.stream.clone() : lab.source.output.stream;
      lab.tracks.push(stream.getAudioTracks()[0]);
      if (lab.mode === "late") await new Promise(resolve => lab.grant = resolve);
      return stream;
    };
    const fetch = window.fetch;
    window.fetch = function(url, options) {
      if (options?.headers?.["X-IA-Operation"] === "submit") {
        lab.events.push(lab.tracks.some(t => t.readyState === "live") || lab.active ? "leak" : "submit");
        // En modo manual ni siquiera sale el clip de la página de prueba.
        if (manual) return (async () => {
          const bytes = await new Response(options.body).arrayBuffer();
          const decoded = await new OfflineAudioContext(1, 1, 16000).decodeAudioData(bytes);
          lab.decoded = decoded.duration > 0 && decoded.getChannelData(0).some(sample => sample !== 0);
          lab.mime = options.headers["Content-Type"];
          return new Response("Prueba de cancelación. Pulsa Cancelar.", {
            headers: { "Content-Type": "text/plain", "X-IA-Attempt": options.headers["X-IA-Attempt"] }
          });
        })();
      }
      return fetch.apply(this, arguments);
    };
  }, { shared, manual, rollback, sustained });
  await page.routeWebSocket("**/assistance**", ws => ws.onMessage(raw => {
    const frame = JSON.parse(raw);
    frames.push(frame.type);
    if (!manual && frame.type === "userMessage") questions.push(frame.body);
    if (frame.type === "sessionStart") {
      session = frame.body.sessionId;
      disconnect = () => ws.close();
    }
    if (frame.type === "sessionStart") ready = () => ws.send(JSON.stringify({
      type: "sessionReady", body: { schemaVersion: "0.7.0", sessionId: frame.body.sessionId,
        mode: "guided", commands: ["highlight", "explain"], knowledgeAvailable: true, stateOnQuestion: true }
    }));
    if ((manual || confirm || rollback) && frame.type === "sessionStart") ready();
  }));
  await page.route(origin + "/**", async r => {
    const request = r.request(), url = new URL(request.url());
    assert.equal(url.origin, origin);
    // Cada publicación conserva su URL completa. El módulo JS y el WASM deben ser de la misma edición.
    const release = previous ? path.basename(path.dirname(path.dirname(published))) + "/" : "";
    const prefix = rollback ? "/releases/" + release + path.basename(published) : "";
    const file = url.pathname.startsWith(prefix + "/") ? url.pathname.slice(prefix.length) : url.pathname;
    if (file === "/") return r.fulfill({ contentType: "text/html",
      body: '<!doctype html><html lang="' + locale + '"><body><main><button id="real">Example</button></main><script type="module" src="' + prefix + '/help.mjs"></script></body></html>' });
    if (file === "/help.json") return r.fulfill({ json: { appId: "test", appVersion: "1" } });
    if (file === "/controls.json") return r.fulfill({ json: { targets: [
      { scope: "example", kind: "click", id: "real", css: "#real", names: ["Example"] }
    ] } });
    if (file === "/theme.css") return r.fulfill({ contentType: "text/css", body: "" });
    if (file === "/dictation") {
      const op = request.headers()["x-ia-operation"];
      ops.push(op);
      const headers = { "x-ia-attempt": request.headers()["x-ia-attempt"], "cache-control": "private, no-store" };
      if (op === "authorize") return r.fulfill({ status: 204, headers: { ...headers, "x-ia-locale": locale,
        "x-ia-remaining": "90000", "x-ia-grant": "test", "x-ia-formats": aac ? "Mp4Aac" : "WebMOpus,Mp4Aac" } });
      if (op === "watch") {
        await wait(150);
        return r.fulfill({ status: revoked ? 403 : 204, headers }).catch(() => {});
      }
      if (op === "check") {
        assert.equal(request.postDataBuffer()?.length ?? 0, 0);
        assert.equal(request.headers()["x-ia-proof"], "test");
        const mode = check;
        if (mode === "slow") await wait(450);
        headers["x-ia-locale"] = mode === "locale" ? "fr-FR" : locale;
        return r.fulfill({ status: mode === "denied" ? 403 : 204, headers }).catch(() => {});
      }
      assert.equal(op, "submit");
      assert.equal(request.headers()["content-type"], aac ? "audio/mp4" : "audio/webm");
      uploads.push(request.postDataBuffer());
      if (hold) await wait(700);
      return r.fulfill({ status: 200, headers, contentType: "text/plain; charset=utf-8", body: phrase }).catch(() => {});
    }
    const asset = path.resolve(published, "." + file);
    if (!asset.startsWith(published + path.sep) || !fs.existsSync(asset)) return r.abort();
    if (file.startsWith("/browser/")) modules.set(file, fs.statSync(asset).size);
    const type = { ".wasm": "application/wasm", ".js": "text/javascript", ".mjs": "text/javascript", ".css": "text/css" };
    return r.fulfill({ path: asset, contentType: type[path.extname(asset)] });
  });
  const button = name => page.locator(".ia-" + name);
  const click = name => button(name).click();
  const stopped = () => page.waitForFunction(() => lab.tracks.every(t => t.readyState === "ended"));
  try {
    await page.goto(origin);
    if (manual) {
      await page.evaluate(() => {
        lab.focus = [];
        document.addEventListener("focusin", event => {
          for (const name of ["finish", "draft", "dictate"])
            if (event.target.matches(".ia-" + name)) lab.focus.push(name);
        });
        document.querySelector("main").textContent = "Solo captura, sin transcripción. Pulsa Dictar, concede acceso y di una frase de prueba. Pulsa Terminar y luego Cancelar. El audio permanece en esta página.";
        document.addEventListener("click", event => {
          if (!event.isTrusted || !document.querySelector(".ia-draft")) return;
          if (event.target.closest(".ia-discard")) lab.action = "discard";
          if (event.target.closest(".ia-confirm")) lab.action = "confirm";
        }, true);
        const get = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
        navigator.mediaDevices.getUserMedia = async options => {
          const stream = await get(options);
          lab.tracks.push(...stream.getTracks());
          return stream;
        };
      });
      await click("toggle");
      await page.waitForFunction(() => document.querySelector(".ia-draft") || lab.action, null, { timeout: 300000 });
      await stopped();
      assert.deepEqual(await page.evaluate(() => [lab.tracks.length > 0, ...lab.events]), [true, "proof", "submit"]);
      await button("dictate").waitFor({ timeout: 60000 });
      assert.equal(uploads.length, 0);
      const { action, decoded, mime } = await page.evaluate(() => ({
        action: lab.action, decoded: lab.decoded, mime: lab.mime
      }));
      assert.equal(decoded, true, "No se detectó señal en la captura");
      assert.ok(["audio/webm", "audio/mp4"].includes(mime));
      console.log("Captura física, señal y cierre verificados.", browser.browserType().name(), browser.version(), mime);
      assert.equal(action, "discard", "Se requiere pulsar Cancelar en el borrador");
      assert.deepEqual(frames, ["sessionStart"]);
      assert.equal(await button("draft").count(), 0);
      await page.waitForFunction(() => document.activeElement?.classList.contains("ia-dictate"));
      assert.ok(await page.evaluate(() => lab.focus.includes("finish") &&
        lab.focus.indexOf("finish") < lab.focus.indexOf("draft")));
      console.log("Cancelación verificada. Sin envío de audio ni pregunta.");
      return;
    }
    const installMock = () => page.evaluate(() => {
      Object.defineProperty(navigator, "mediaDevices", { value: { getUserMedia: lab.mock } });
      if (navigator.mediaDevices.getUserMedia !== lab.mock) throw Error("Missing media mock");
    });
    await installMock();
    if (disabled) await page.evaluate(shared => {
      const key = Symbol.for("interactiveassistance.dictation");
      if (shared) delete window[key].coordinator;
      else delete window[key];
    }, shared);
    await click("toggle");
    await button("input").waitFor();
    assert.deepEqual(frames, []);
    assert.deepEqual(ops, []);
    assert.equal(await page.evaluate(() => lab.opens), 0);
    if (disabled) {
      assert.equal(await button("dictate").count(), 0);
      assert.deepEqual(errors, []);
      return;
    }
    await button("dictate").waitFor();
    if (rollback) {
      const deploy = async (name, voice, dictation, directory = root) => {
        published = path.join(directory, name);
        await page.reload();
        await installMock();
        await click("toggle");
        await button("input").waitFor();
        assert.equal(await button("speak").count(), Number(voice));
        assert.equal(await button("dictate").count(), Number(dictation));
        if (voice) await page.waitForSelector('.ia-speak[aria-pressed="true"]');
        assert.equal(await button("draft").count(), 0);
        assert.equal(await page.evaluate(() => lab.opens), 0);
        assert.equal(await page.evaluate(() => document.documentElement.lang), locale);
        assert.deepEqual(await page.evaluate(() => lab.events), []);
      };
      const typed = async () => {
        const n = questions.length;
        await button("input").fill("Typed");
        await button("input").press("Enter");
        await button("user").waitFor();
        for (let i = 0; i < 80 && questions.length === n; i++) await wait(25);
        assert.equal(questions.length, n + 1);
        assert.equal(questions[n].text, "Typed");
      };
      const review = async () => {
        await click("dictate");
        await button("finish").waitFor();
        if (sustained) await page.waitForFunction(() => lab.ready === lab.opens);
        else await wait(550);
        await click("finish");
        await button("draft").waitFor();
        await stopped();
      };
      if (sustained) {
        await page.evaluate(() => { lab.signals.length = 0; });
        const cdp = await page.context().newCDPSession(page);
        const browserCdp = measureRss ? await browser.newBrowserCDPSession() : null;
        const samples = [];
        const start = Date.now();
        const sample = async cycle => {
          await cdp.send("HeapProfiler.collectGarbage");
          const { usedSize, backingStorageSize } = await cdp.send("Runtime.getHeapUsage");
          const dom = await cdp.send("Memory.getDOMCounters");
          const resident = browserCdp ? await rendererMemory(browserCdp) : {};
          const retainedSignals = await page.evaluate(() => {
            const batch = lab.signals.splice(0);
            return { observed: batch.length, retained: batch.filter(ref => ref.deref()).length };
          });
          samples.push({ cycle, elapsedMs: Date.now() - start, usedSize, backingStorageSize, ...dom, ...resident, ...retainedSignals });
          if (cycle % 100 === 0) console.error(locale, cycle, usedSize, resident.rssBytes, dom.jsEventListeners);
        };
        const cycles = Number(process.env.IA_STT_CYCLES || 25);
        assert.ok(Number.isSafeInteger(cycles) && cycles >= 5 && cycles % 5 === 0);
        for (let cycle = 1; cycle <= cycles; cycle++) {
          await review();
          await click("discard");
          await button("dictate").waitFor();
          assert.equal(await button("draft").count(), 0);
          assert.equal(uploads.length, 1);
          uploads.length = 0;
          assert.ok(await page.evaluate(() => {
            const tracks = lab.tracks.splice(0);
            const released = tracks.length === 1 && tracks[0].readyState === "ended" && !lab.active &&
              lab.events.includes("submit") && !lab.events.includes("leak");
            lab.events.length = 0;
            return released;
          }));
          if (cycle % 5 === 0) await sample(cycle);
        }
        await wait(1000);
        await sample("settled");
        await page.evaluate(async () => {
          lab.source.tone.stop();
          lab.source.tone.disconnect();
          lab.source.output.stream.getTracks().forEach(t => t.stop());
          lab.source = null;
          await lab.context.close();
          lab.context = null;
        });
        await wait(1000);
        await sample("idle");
        await browserCdp?.detach();
        assert.deepEqual(frames, ["sessionStart"]);
        assert.deepEqual(errors, []);
        console.log(JSON.stringify({ locale, browser: browser.version(), samples }));
        assert.equal(samples.reduce((n, s) => n + s.observed, 0), cycles);
        assert.ok(samples.every(s => s.retained === 0), "Se retuvieron señales de capturas canceladas");
        return;
      }
      // Activación por teclado y restauración del foco tras cancelar una grabación.
      if (previous) {
        await button("speak").focus();
        await page.keyboard.press("Space");
        await page.waitForSelector('.ia-speak[aria-pressed="true"]');
        await button("dictate").focus();
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.activeElement?.classList.contains("ia-finish"));
        await button("discard").focus();
        await page.keyboard.press("Space");
        await stopped();
        await page.waitForFunction(() => document.activeElement?.classList.contains("ia-dictate"));
        assert.equal(uploads.length, 0);
      } else await click("speak");
      await click("dictate");
      await button("finish").waitFor();
      revoked = true;
      await stopped();
      await button("dictate").waitFor();
      assert.equal(uploads.length, 0);
      assert.equal(await page.evaluate(() => !!lab.active), false);
      assert.equal(await button("speak").getAttribute("aria-pressed"), "true");
      await typed();
      const before = ops.length;
      await deploy("voice", true, false);
      await typed();
      assert.equal(ops.length, before);
      revoked = false;
      await deploy("both", true, true);
      await review();
      await page.evaluate(() => { delete window[Symbol.for("interactiveassistance.dictation")]; });
      await button("dictate").waitFor();
      assert.equal(await button("draft").count(), 0);
      assert.equal(questions.length, 2);
      await deploy("dictation", false, true);
      await review();
      await click("confirm");
      await button("user").waitFor();
      await deploy("text", false, false);
      await typed();
      await deploy("both", true, true);
      await review();
      await click("discard");
      assert.equal(uploads.length, 3);
      assert.deepEqual(questions.map(q => q.text), ["Typed", "Typed", phrase, "Typed"]);
      assert.equal(ops.filter(op => op === "check").length, 1);
      assert.deepEqual(errors, []);
      if (previous) {
        assert.notEqual(path.basename(path.dirname(previous)), path.basename(path.dirname(root)));
        await deploy("both", true, true, previous);
        await typed();
        await deploy("both", true, true);
        await typed();
        assert.equal(questions.length, 6);
        assert.equal(uploads.length, 3);
      }
      console.log(locale, browser.version(), previous ? "rollback + upgrade OK" : "rollback OK");
      return;
    }
    if (confirm) {
      const draft = button("draft"), send = button("confirm");
      const checks = () => ops.filter(op => op === "check").length;
      const record = async () => {
        await click("dictate");
        await button("finish").waitFor();
        await wait(550);
        await click("finish");
        await draft.waitFor();
        await stopped();
        assert.equal(await draft.inputValue(), phrase);
      };
      const idle = () => button("dictate").waitFor();
      const checked = async () => {
        for (let i = 0; i < 80 && await send.getAttribute("aria-disabled") === "true"; i++) await wait(25);
        assert.equal(await send.getAttribute("aria-disabled"), "false");
      };
      const expectQuestions = async count => {
        for (let i = 0; i < 80 && questions.length < count; i++) await wait(25);
        assert.equal(questions.length, count);
        assert.equal(await button("user").count(), count);
      };
      await record();
      assert.equal(await send.textContent(), shared ? "Send question" : "Enviar pregunta");
      const text = "a".repeat(1995) + "😀 not";
      for (const invalid of ["   ", "x" + text]) {
        await draft.fill(invalid);
        await button("validation").waitFor();
        if (invalid.length > 3) assert.match(await button("validation").textContent(), /1\./);
        await send.evaluate(e => e.click());
        assert.equal(await draft.inputValue(), invalid);
        assert.equal(checks(), 0);
        await expectQuestions(0);
      }
      check = "slow";
      await draft.fill(text.slice(1));
      await checked();
      await send.evaluate(e => { e.click(); e.click(); });
      await draft.fill(text);
      await checked();
      assert.equal(checks(), 1);
      assert.equal(await draft.inputValue(), text);
      await expectQuestions(0);
      check = "ok";
      await send.evaluate(e => { e.click(); e.click(); });
      await idle();
      await expectQuestions(1);
      assert.equal(checks(), 2);
      assert.equal(questions[0].text, text);
      assert.equal(questions[0].sessionId, session);
      assert.equal(questions[0].state?.sessionId, session);
      assert.deepEqual(frames.slice(0, 2), ["sessionStart", "userMessage"]);
      assert.ok(frames.slice(2).every(type => type === "stateChanged"));

      const voice = await button("speak").count() === 1;
      if (voice) {
        assert.equal(await button("speak").getAttribute("aria-pressed"), "false");
        await click("speak");
      }
      for (const mode of ["denied", "locale"]) {
        check = mode;
        await record();
        // En pantalla estrecha, los ajustes de voz dejan su sitio al borrador.
        if (voice) {
          const narrow = await page.evaluate(() => innerWidth < 600);
          assert.equal(await button("repeat").isVisible(), !narrow);
          if (!narrow) await click("repeat");
        }
        await click("confirm");
        await idle();
        await expectQuestions(1);
      }
      check = "slow";
      await record();
      await click("confirm");
      // El campo escrito vuelve al cancelar. La comprobación pendiente ya no puede enviar el borrador.
      await click("discard");
      await button("input").fill("Typed");
      await button("input").press("Enter");
      await idle();
      await wait(550);
      await expectQuestions(2);
      assert.equal(questions[1].text, "Typed");
      await click("pause");
      await record();
      assert.equal(await send.textContent(), shared ? "Resume and send" : "Reanudar y enviar");
      assert.ok(!frames.includes("resume"));
      check = "ok";
      await draft.fill("  " + phrase + "  ");
      await click("confirm");
      await idle();
      await expectQuestions(3);
      assert.deepEqual(frames.filter(type => type !== "stateChanged").slice(-3), ["pause", "resume", "userMessage"]);
      assert.equal(questions[2].text, "  " + phrase + "  ");
      assert.ok(!questions[2].state);
      if (voice) assert.equal(await button("speak").getAttribute("aria-pressed"), "true");

      check = "slow";
      await record();
      await click("confirm");
      const old = session;
      await disconnect();
      await idle();
      await record();
      assert.notEqual(session, old);
      await expectQuestions(3);
      await page.evaluate(() => document.documentElement.lang = document.documentElement.lang === "es-ES" ? "en-US" : "es-ES");
      await idle();
      await wait(500);
      assert.equal(questions.length, 3);
      assert.equal(await button("user").count(), 0);
      assert.equal(await page.evaluate(() => lab.opens), 7);
      assert.ok(await page.evaluate(() => !lab.events.includes("voice") && !lab.events.includes("leak")));
      assert.deepEqual(errors, []);
      console.log(locale, "confirmation OK", frames, "open", [...modules.values()].reduce((a, b) => a + b, 0));
      return;
    }
    await click("dictate");
    for (let i = 0; i < 80 && !ready; i++) await wait(25);
    assert.deepEqual(frames, ["sessionStart"]);
    assert.deepEqual(ops, []);
    ready();
    await button("finish").waitFor();
    await page.waitForFunction(() => document.activeElement.matches(".ia-finish"));
    await page.waitForFunction(() => document.querySelector(".ia-timer")?.textContent === "29 s");
    await click("finish");
    await button("draft").waitFor();
    await page.waitForFunction(() => document.activeElement.matches(".ia-draft"));
    if (process.env.IA_STT_PREVIEW) await page.screenshot({path: "artifacts/stt3/" + locale + ".png"});
    assert.equal(await button("draft").inputValue(), phrase);
    assert.equal(await page.locator(".ia-user").count(), 0);
    assert.equal(uploads.length, 1);
    const codec = execFileSync("ffprobe", ["-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", "pipe:0"], { input: uploads[0] });
    assert.equal(codec.toString().trim(), aac ? "aac" : "opus");
    assert.deepEqual(await page.evaluate(() => lab.events), shared ? ["proof", "open", "release", "submit"] : ["proof", "open", "submit"]);
    await button("draft").fill("Corregido");
    await button("draft").press("Enter");
    await click("discard");
    await click("dictate");
    await button("finish").waitFor();
    await page.locator(".ia-panel").evaluate(e => e.classList.add("ia-compact"));
    for (const name of ["timer", "finish", "discard"]) assert.ok(await button(name).evaluate(e => {
      const box = e.getBoundingClientRect();
      return e.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2));
    }), name);
    await click("discard");
    await page.locator(".ia-panel").evaluate(e => e.classList.remove("ia-compact"));
    await stopped();
    await page.waitForFunction(() => document.activeElement.matches(".ia-dictate"));
    const lab = fn => page.evaluate(fn);
    const idle = () => button("dictate").waitFor();
    await lab(() => window.lab.mode = "denied");
    await click("dictate");
    await idle();
    assert.match(await button("dictation-status").textContent(), /denegado|denied/);

    await lab(() => window.lab.mode = "limit");
    await click("dictate");
    await idle();
    await stopped();
    assert.match(await button("dictation-status").textContent(), /límite|Limit/);

    await lab(() => window.lab.mode = "late");
    await click("dictate");
    await page.waitForFunction(() => !!lab.grant);
    await click("close");
    await click("toggle");
    await idle();
    await lab(() => { window.lab.grant(); window.lab.mode = "normal"; });
    await stopped();
    if (shared) {
      await lab(() => window.lab.app = window[Symbol.for("interactiveassistance.dictation")].coordinator.tryReserve("app", "1"));
      await click("dictate");
      await idle();
      assert.match(await button("dictation-status").textContent(), /busy/);
      assert.ok(await lab(() => window.lab.active === window.lab.app));
      await lab(() => window.lab.app.release());
      await click("dictate");
      await button("finish").waitFor();
      assert.ok(await lab(() => !window[Symbol.for("interactiveassistance.dictation")].coordinator.tryReserve("app", "2")));
      await lab(() => window.lab.active.lose());
      await stopped();
      await idle();
    }

    await click("dictate");
    await button("finish").waitFor();
    // Un solo botón a la derecha: micrófono con el campo vacío, enviar con texto. Al dictar, el campo cede su sitio.
    const visible = () => Promise.all(["input", "dictate", "send"].map(name => button(name).isVisible()));
    assert.deepEqual(await visible(), [false, false, false]);
    await click("discard");
    await idle();
    await stopped();
    assert.deepEqual(await visible(), [true, true, false]);
    await button("input").fill("Typed");
    assert.deepEqual(await visible(), [true, false, true]);
    await button("input").fill("");
    assert.deepEqual(await visible(), [true, true, false]);
    await click("dictate");
    await button("finish").waitFor();
    await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    await stopped();
    await idle();
    await click("dictate");
    await button("finish").waitFor();
    await page.evaluate(() => location.hash = "changed");
    await idle();
    await stopped();
    assert.equal(uploads.length, 1);
    hold = true;
    await click("dictate");
    await button("finish").waitFor();
    await wait(600);
    await click("finish");
    for (let i = 0; i < 50 && uploads.length < 2; i++) await wait(20);
    assert.equal(uploads.length, 2);
    await click("discard");
    await wait(800);
    assert.equal(await button("draft").count(), 0);
    hold = false;
    await click("dictate");
    await button("finish").waitFor();
    await wait(600);
    await click("finish");
    await button("draft").waitFor();
    revoked = true;
    await idle();
    await stopped();
    assert.equal(await button("draft").count(), 0);
    assert.equal(await button("input").inputValue(), "");
    assert.ok(await page.evaluate(() => !lab.events.includes("voice") && !lab.events.includes("leak")));
    assert.deepEqual(frames, ["sessionStart"]);
    assert.equal(uploads.length, 3);
    revoked = false;
    await click("dictate");
    await button("finish").waitFor();
    await click("pause");
    await idle();
    await stopped();
    await click("dictate");
    await button("finish").waitFor();
    await page.evaluate(() => document.getElementById("ia-help").remove());
    await stopped();
    assert.equal(uploads.length, 3);
    assert.ok(!frames.includes("userMessage") && !frames.includes("resume"));
    assert.deepEqual(errors, []);
    console.log(locale, "OK", frames, uploads.map(b => b.length), "open", [...modules.values()].reduce((a, b) => a + b, 0));
  } catch (e) {
    if (!manual) console.error(await page.evaluate(() => [document.body.innerText.slice(-320), lab.events]), errors, ops.slice(-10), frames);
    throw e;
  } finally { await page.close(); }
}

(async () => {
  const engine = process.argv[3] || "chromium";
  const browser = await (engine === "chrome" ? playwright.chromium : playwright[engine])
    .launch({ headless: !manual && process.env.IA_STT_HEADED !== "true",
      channel: engine === "chrome" ? "chrome" : undefined, timeout: 30000 });
  try {
    if (rollback) {
      const language = sustained && process.env.IA_STT_LOCALE;
      assert.ok(!language || ["es-ES", "en-US"].includes(language));
      if (!language || language === "es-ES") await test(browser, "es-ES", false);
      if (!language || language === "en-US") await test(browser, "en-US", true);
      return;
    }
    if (!manual && process.argv.includes("--confirm")) {
      await test(browser, "es-ES", false, false, true);
      await test(browser, "en-US", true, false, true);
      return;
    }
    await test(browser, "es-ES", false);
    if (!manual) {
      await test(browser, "en-US", true);
      await test(browser, "es-ES", false, true);
      await test(browser, "en-US", true, true);
    }
  }
  finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
