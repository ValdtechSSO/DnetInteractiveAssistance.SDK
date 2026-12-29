// Chromium, Kestrel y WebSocket reales. Micrófono virtual y transcriptor local de prueba.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const { execFileSync, spawn } = require("node:child_process");
const { once } = require("node:events");
const { randomBytes } = require("node:crypto");
const { chromium } = require(process.env.PLAYWRIGHT_PACKAGE ||
    process.env.HOME + "/.nuget/packages/microsoft.playwright/1.61.0/.playwright/package");

const [samples, version, out, action] = process.argv.slice(2);
const acoustic = action === "--acoustic" || action === "--acoustic-test";
const listening = acoustic || action === "--listen" || action === "--listen-test";
const automated = action === "--listen-test" || action === "--acoustic-test";
const project = path.resolve(samples, "media-reference");
const server = path.join(project, "bin/Release/net10.0/MediaReference.dll");
const scripts = JSON.parse(fs.readFileSync(path.join(project, "guide.json")));
const executable = name => execFileSync("which", [name], { encoding: "utf8" }).trim();
const ffmpeg = process.env.IA_FFMPEG || executable("ffmpeg");
const ffprobe = process.env.IA_FFPROBE || executable("ffprobe");

const marin = process.env.IA_REFERENCE_CLIPS && fs.existsSync(path.join(process.env.IA_REFERENCE_CLIPS, "marin.txt"));
function prepare(directory) {
    if (marin) fs.copyFileSync(path.join(process.env.IA_REFERENCE_CLIPS, "marin.txt"), path.join(directory, "marin.txt"));
    for (const script of scripts) {
        const mp3 = path.join(directory, script.Locale + ".mp3");
        if (process.env.IA_REFERENCE_CLIPS) {
            fs.copyFileSync(path.join(process.env.IA_REFERENCE_CLIPS, script.Locale + ".mp3"), mp3);
            continue;
        }
        const file = path.join(directory, script.Locale + ".aiff");
        execFileSync("/usr/bin/say", ["-v", script.Voice, "-o", file, script.Step]);
        const bytes = execFileSync(ffmpeg, ["-v", "error", "-nostdin", "-i", file, "-ar", "24000",
            "-ac", "1", "-c:a", "libmp3lame", "-f", "mp3", "pipe:1"]);
        fs.writeFileSync(mp3, bytes);
    }
}

function observe() {
    // Solo contadores. No se exportan audio, borradores, órdenes ni identificadores.
    const stats = window.probe = { opens: 0, overlap: 0, starts: 0, audible: 0, active: 0, live: 0 };
    const record = MediaRecorder.prototype.start;
    stats.chunks = 0;
    MediaRecorder.prototype.start = function (...args) {
        this.addEventListener("dataavailable", event => { if (event.data.size) stats.chunks++; });
        return record.apply(this, args);
    };
    const original = AudioBufferSourceNode.prototype.start;
    const stop = AudioBufferSourceNode.prototype.stop;
    const playing = new Set();
    function ended(source) { playing.delete(source); stats.active = playing.size; }
    AudioBufferSourceNode.prototype.stop = function (...args) {
        ended(this);
        return stop.apply(this, args);
    };
    AudioBufferSourceNode.prototype.start = function (...args) {
        if (stats.live) stats.overlap++;
        playing.add(this);
        stats.active = playing.size;
        this.addEventListener("ended", () => ended(this));
        const analyser = this.context.createAnalyser();
        this.connect(analyser);
        const pcm = new Float32Array(analyser.fftSize);
        const poll = () => {
            if (!playing.has(this)) return;
            analyser.getFloatTimeDomainData(pcm);
            if (pcm.some(x => Math.abs(x) > .005)) stats.audible++;
            else requestAnimationFrame(poll);
        };
        requestAnimationFrame(poll);
        stats.starts++;
        return original.apply(this, args);
    };
    navigator.mediaDevices.getUserMedia = async () => {
        stats.opens++;
        if (playing.size) stats.overlap++;
        const permit = await navigator.permissions.query({ name: "microphone" });
        if (permit.state !== "granted") throw new DOMException("Denied", "NotAllowedError");
        // Señal local sin conexión a la salida. El grabador y los códecs son los del navegador.
        const audio = new AudioContext();
        await audio.resume();
        const signal = audio.createOscillator(), input = audio.createMediaStreamDestination();
        signal.connect(input);
        signal.start();
        const stream = input.stream;
        for (const track of stream.getTracks()) {
            stats.live++;
            const stop = track.stop.bind(track);
            track.stop = () => {
                if (track.readyState === "live") { stats.live--; signal.stop(); void audio.close(); }
                stop();
            };
        }
        return stream;
    };
}

async function exercise(report, variant) {
    const voice = ["voice", "both"].includes(variant);
    const dictation = ["dictation", "both"].includes(variant);
    const client = path.join(samples, "minimal" + (variant === "full" ? "" : "-" + variant));
    const root = process.env.IA_PROD5_PUBLISHED ? path.resolve(process.env.IA_PROD5_PUBLISHED, variant) :
        path.resolve(client, "bin/Release/net10.0-netwasm/publish");
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "ia-prod5-"));
    const login = randomBytes(32).toString("hex");
    let child, browser, context, page, phase, operations, questions, bytes, errors, responses;
    const results = [];
    try {
        if (voice) prepare(directory);
        if (voice && marin) report.voice = "marin";
        child = spawn("dotnet", [server, root, variant, directory], { cwd: directory, stdio: ["ignore", "pipe", "inherit"],
            env: { ...process.env, IA_REFERENCE_LOGIN: login, IA_FFMPEG: ffmpeg, IA_FFPROBE: ffprobe } });
        const [origin, pin] = await new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(Error("Startup timeout")), 20000);
            child.once("exit", () => { clearTimeout(timer); reject(Error("Startup failed")); });
            child.stdout.once("data", data => { clearTimeout(timer); resolve(data.toString().trim().split(" ")); });
        });
        assert.match(origin, /^https:\/\/127\.0\.0\.1:\d+$/);
        assert.match(pin, /^[a-zA-Z0-9+/]{43}=$/);
        browser = await chromium.launch({ headless: !listening || automated,
            args: [...(acoustic && !automated ? [] : ["--use-fake-device-for-media-stream"]), "--ignore-certificate-errors-spki-list=" + pin] });
        report.chromium = browser.version();
        context = await browser.newContext({ viewport: { width: 1400, height: 900 } });
        // Solo el cliente HTTP del ejecutor necesita aceptar el certificado local para iniciar sesión.
        assert.equal((await context.request.get(origin + "/index.html", { ignoreHTTPSErrors: true })).status(), 401);
        assert.equal((await context.request.post(origin + "/login", { ignoreHTTPSErrors: true,
            headers: { Authorization: "Bearer " + login } })).status(), 204);
        if (dictation) await context.grantPermissions(["microphone"], { origin });
        await context.addInitScript(observe);
        const open = async (label, script, preference = null, recorder = false) => {
            phase = label;
            operations = [];
            errors = [];
            responses = {};
            questions = bytes = 0;
            page = await context.newPage();
            page.setDefaultTimeout(7500);
            page.on("pageerror", e => errors.push(e.name));
            page.on("websocket", socket => socket.on("framesent", ({ payload }) => {
                if (JSON.parse(payload).type === "userMessage") questions++;
            }));
            page.on("request", r => {
                if (new URL(r.url()).origin !== origin) errors.push("external");
                const op = r.headers()["x-ia-operation"];
                if (op) operations.push(op);
                if (r.url().endsWith("/voice-proof")) operations.push("voice-proof");
            });
            page.on("response", r => {
                const op = r.request().headers()["x-ia-operation"];
                if (listening && op === "clip" && r.status() === 403 && r.headers()["content-length"] !== "0")
                    errors.push("nonempty-denial");
                if (op) responses[op + "-" + r.status()] = (responses[op + "-" + r.status()] ?? 0) + 1;
                if (r.status() >= 400 && r.status() !== 403) errors.push("HTTP " + r.status());
                if (r.request().headers()["x-ia-operation"] === "clip" && r.status() === 200)
                    bytes += Number(r.headers()["content-length"]);
            });
            await page.addInitScript(value => {
                const key = JSON.stringify(["reference", "minimal", "tester"]);
                if (value === null) localStorage.removeItem(key);
                else localStorage.setItem(key, value);
            }, preference);
            await page.goto(origin + "/index.html?lang=" + script.Locale + (recorder ? "&recorder" : ""));
            await page.click(".ia-toggle");
            await page.waitForSelector(".ia-input");
            assert.equal(await page.locator(".ia-speak").count(), Number(voice));
            assert.equal(await page.locator(".ia-dictate").count(), Number(dictation));
            assert.equal(await page.evaluate(() => probe.opens), 0);
            assert.equal(questions, 0);
        };
        const written = async script => {
            await page.fill(".ia-input", script.Question);
            await page.press(".ia-input", "Enter");
            await step(script);
        };
        const step = async script => {
            await page.locator(".ia-agent").filter({ hasText: script.Step }).waitFor();
            await page.waitForSelector(".ia-next");
            assert.equal(await page.textContent("#minimal-count"), "0");
            assert.equal(questions, 1);
        };
        const finish = async () => {
            await page.click("#minimal-button");
            await page.waitForSelector(".ia-next", { state: "detached" });
            assert.equal(await page.textContent("#minimal-count"), "1");
        };
        const end = async (expectedVoice, expectedQuestions = 1) => {
            const stats = await page.evaluate(() => probe);
            assert.equal(stats.live, 0);
            assert.equal(stats.overlap, 0);
            assert.equal(questions, expectedQuestions);
            assert.deepEqual(errors, []);
            if (!expectedVoice) {
                assert.equal(operations.includes("voice-proof") || operations.includes("clip"), false);
                assert.equal(bytes, 0);
                assert.equal(stats.starts, 0);
            }
            if (!dictation) {
                assert.equal(stats.opens, 0);
                assert.equal(operations.includes("authorize") || operations.includes("submit"), false);
            }
            const modules = await page.evaluate(() => performance.getEntriesByType("resource")
                .filter(r => r.name.endsWith(".wasm")).map(r => r.transferSize));
            if (phase === "written-es-ES") assert.ok(modules.some(bytes => bytes > 0));
            if (phase === "written-en-US") assert.deepEqual(modules, [0]);
            results.push({ phase, questions, responses, operations: Object.fromEntries([...new Set(operations)]
                .map(op => [op, operations.filter(v => v === op).length])), bytes, ...stats, wasmTransfers: modules });
            await page.close();
            console.log("OK", variant, phase);
        };
        const [es, en] = scripts;
        if (acoustic) {
            const { observeStep, meter, summarize } = require("./prod6-acoustic.cjs");
            const sensor = await meter(browser, origin, automated);
            report.acoustic = [];
            const trials = automated ? 2 : 20;
            try {
                for (const script of scripts) {
                    const rows = [];
                    for (let i = 1; i <= trials; ++i) {
                        assert.equal(await sensor.evaluate(() => window.state), "ready");
                        await open("acoustic-" + script.Locale + "-" + i, script);
                        await page.exposeFunction("stopMeasurement", () => sensor.evaluate(() => window.closeMeter()));
                        await page.evaluate(label => {
                            const stop = document.createElement("button");
                            stop.textContent = label + " · Detener prueba y micrófono";
                            stop.style.cssText = "position:fixed;top:3em;left:1em;padding:1em;z-index:1000";
                            stop.onclick = () => {
                                document.querySelector('.ia-speak[aria-pressed="true"]')?.click();
                                void window.stopMeasurement();
                            };
                            document.body.append(stop);
                        }, script.Locale + " " + i + "/" + trials);
                        await page.evaluate(observeStep, script.Step);
                        await page.click(".ia-speak");
                        await page.waitForSelector('.ia-speak[aria-pressed="true"]');
                        assert.equal(operations.includes("voice-proof"), false);
                        await page.waitForTimeout(500);
                        assert.equal(await sensor.evaluate(() => window.state), "ready");
                        await written(script);
                        await page.waitForFunction(() => acoustic.start, null, { timeout: 3000 })
                            .catch(e => { if (e.name !== "TimeoutError") throw e; });
                        const marker = await page.evaluate(() => window.acoustic);
                        if (automated && marker.reference)
                            await sensor.evaluate(ref => window.inject(ref), marker.reference);
                        if (marker.start) {
                            await page.waitForFunction(() => !probe.active);
                            await page.waitForTimeout(400);
                        }
                        const result = await sensor.evaluate(data => window.measure(data), marker);
                        assert.equal(await sensor.evaluate(() => window.state), "ready");
                        rows.push(result);
                        console.log(script.Locale, i, result.status, result.ms ?? "-");
                        await end(true);
                    }
                    report.acoustic.push({ locale: script.Locale, ...summarize(rows), rows });
                }
            } finally { await sensor.evaluate(() => window.closeMeter()).catch(() => {}); }
            return results;
        }
        if (listening) {
            for (const script of scripts) {
                await open("listen-" + script.Locale, script);
                const manual = { timeout: automated ? 8000 : 180000 };
                assert.equal(await page.getAttribute(".ia-speak", "aria-pressed"), "false");
                await page.evaluate(({ locale, marin }) => {
                    const box = document.createElement("section");
                    box.style.cssText = "position:fixed;left:2%;top:6%;width:40%;padding:20px;z-index:1000;" +
                        "font:18px/1.5 system-ui;background:white;color:#142339;border:1px solid #526886;border-radius:12px";
                    box.id = "listening";
                    const intro = document.createElement("p");
                    intro.textContent = locale === "es-ES" ?
                        "1 de 2 · Español. Pulsa «Activar voz» en la ayuda. Sonará una instrucción." :
                        "2 de 2 · Inglés. Pulsa «Enable voice» en la ayuda. Sonará una instrucción.";
                    if (marin) intro.textContent = "Marin · Voz generada por IA. " + intro.textContent;
                    box.append(intro);
                    document.body.append(box);
                }, { locale: script.Locale, marin: !!marin });
                console.log("Preparado", script.Locale);
                if (automated) await page.click(".ia-speak");
                await page.waitForSelector('.ia-speak[aria-pressed="true"]', manual);
                assert.equal(bytes, 0);
                assert.equal(operations.includes("voice-proof"), false);
                await written(script);
                await page.waitForFunction(() => probe.audible > 0 && probe.active === 0);
                await page.evaluate(() => {
                    const box = document.getElementById("listening");
                    box.querySelector("p").textContent = "¿Se entendió toda la instrucción y coincidió con el texto? Elige una respuesta aquí para continuar.";
                    for (const [value, label] of [["clear", "Sí"], ["partial", "Con problemas"], ["silent", "No se oyó"]]) {
                        const button = document.createElement("button");
                        button.type = "button";
                        button.textContent = label;
                        button.style.cssText = "padding:10px;margin:6px;font:inherit";
                        button.onclick = event => {
                            if (event.isTrusted && !probe.active) box.dataset.result = value;
                        };
                        box.append(button);
                    }
                });
                if (automated) {
                    await page.click(".ia-repeat");
                    await page.waitForFunction(() => probe.audible === 2 && probe.active === 0);
                    assert.equal(operations.filter(op => op === "clip").length, 1);
                    // El catálogo solo aprueba el paso. La explicación final queda en texto.
                    await finish();
                    await page.click("#listening button");
                }
                await page.waitForSelector("#listening[data-result]", manual);
                const result = await page.getAttribute("#listening", "data-result");
                assert.equal(responses["clip-200"], 1);
                const completed = await page.textContent("#minimal-count") === "1";
                if (automated) assert.ok(completed);
                if (completed) {
                    await page.waitForSelector(".ia-next", { state: "detached" });
                    if (!responses["clip-403"]) await page.waitForResponse(r =>
                        r.request().headers()["x-ia-operation"] === "clip" && r.status() === 403);
                }
                assert.equal(operations.filter(op => op === "clip").length, 1 + Number(completed));
                assert.equal(responses["clip-403"] ?? 0, Number(completed));
                const { starts, audible, active } = await page.evaluate(() => probe);
                assert.equal(active, 0);
                assert.equal(starts, audible);
                if (automated) assert.equal(starts, 2);
                assert.ok(bytes > 0);
                await end(true);
                results.at(-1).review = automated ? "simulated" : result;
                results.at(-1).completed = completed;
                console.log(script.Locale, results.at(-1).review);
            }
            return results;
        }
        for (const script of scripts) {
            await open("written-" + script.Locale, script);
            await written(script);
            await page.click(".ia-pause");
            await page.waitForSelector(".ia-next", { state: "detached" });
            await page.click(".ia-pause");
            await page.waitForSelector(".ia-next");
            await finish();
            await end(false);
        }
        if (voice) {
            for (const [label, preference] of [["off", '{"enabled":false}'], ["unreadable", "{"]]) {
                await open(label, es, preference);
                await written(es);
                await finish();
                await end(false);
            }
            for (const script of scripts) {
                await open("narrate-" + script.Locale, script);
                await page.click(".ia-speak");
                await written(script);
                await page.waitForFunction(() => probe.audible === 1);
                assert.ok(bytes > 0);
                const denied = await page.evaluate(async () => {
                    const { endpoint } = globalThis[Symbol.for("interactiveassistance.narration")];
                    return (await fetch(endpoint + "-proof", { method: "POST" })).status;
                });
                assert.equal(denied, 403);
                responses["unbound-403"] = 1;
                await page.click(".ia-repeat");
                await page.waitForFunction(() => probe.audible === 2);
                assert.equal(operations.filter(op => op === "clip").length, 1);
                await page.evaluate(() => reference.withdraw("voice"));
                await page.waitForFunction(() => !probe.active);
                await finish();
                await end(true);
            }
        }
        if (voice) {
            await open("mute-in-flight", es);
            // Se retiene la respuesta HTTPS auténtica entre el servidor y el reproductor.
            const delivery = await context.newCDPSession(page);
            await delivery.send("Fetch.enable", { patterns: [{ urlPattern: "*/voice", requestStage: "Response" }] });
            const paused = Promise.withResolvers();
            delivery.once("Fetch.requestPaused", e => paused.resolve({ id: e.requestId, status: e.responseStatusCode }));
            await page.click(".ia-speak");
            await written(es);
            const held = await Promise.race([paused.promise, page.waitForTimeout(5000).then(() => null)]);
            assert.equal(held?.status, 200);
            responses["held-200"] = 1;
            await page.click(".ia-speak");
            await page.waitForSelector(".ia-speak[aria-pressed=false]");
            // La cancelación puede haber retirado ya la petición interceptada.
            await delivery.send("Fetch.continueRequest", { requestId: held.id }).catch(() => {});
            await delivery.detach();
            await page.waitForTimeout(250);
            await finish();
            await page.fill(".ia-input", es.Question);
            await page.press(".ia-input", "Enter");
            await page.waitForSelector(".ia-next");
            await page.waitForTimeout(200);
            assert.equal(operations.filter(op => op === "clip").length, 1);
            assert.equal(await page.evaluate(() => probe.starts), 0);
            await end(true, 2);
        }
        if (dictation) {
            const start = async () => {
                await page.click(".ia-dictate");
                await page.waitForSelector(".ia-finish");
                assert.equal(await page.evaluate(() => probe.live), 1);
            };
            const draft = async () => {
                await start();
                // MediaRecorder necesita una muestra no vacía del micrófono virtual de Chromium.
                await page.waitForTimeout(650);
                await page.click(".ia-finish");
                await page.waitForSelector(".ia-draft");
                assert.equal(await page.evaluate(() => probe.live), 0);
            };
            for (const script of scripts) {
                await open("dictate-" + script.Locale, script);
                await draft();
                assert.equal(await page.inputValue(".ia-draft"), script.Draft);
                assert.equal(questions, 0);
                await page.fill(".ia-draft", script.Question);
                await page.click(".ia-confirm");
                await step(script);
                assert.equal(operations.filter(op => op === "submit").length, 1);
                assert.equal(operations.filter(op => op === "check").length, 1);
                await finish();
                await end(false);
            }
            if (voice) {
                await open("withdraw-voice", es);
                await page.click(".ia-speak");
                await written(es);
                await page.waitForFunction(() => probe.audible === 1);
                await page.evaluate(() => reference.withdraw("voice"));
                await page.waitForFunction(() => !probe.active);
                await draft();
                await page.fill(".ia-draft", es.Question);
                await page.click(".ia-confirm");
                await page.waitForFunction(() => document.querySelectorAll(".ia-user").length === 2);
                await page.waitForTimeout(250);
                assert.equal(await page.evaluate(() => probe.starts), 1);
                await end(true, 2);
            }
            await open("cancel", es);
            await start();
            await page.click(".ia-discard");
            await page.waitForFunction(() => !probe.live);
            assert.ok(!operations.includes("submit"));
            await written(es);
            await end(false);

            await open("denied", es);
            const cdp = await context.newCDPSession(page);
            await cdp.send("Browser.setPermission", { permission: { name: "microphone" }, setting: "denied",
                origin, browserContextId: (await cdp.send("Target.getTargetInfo")).targetInfo.browserContextId });
            await page.click(".ia-dictate");
            await page.waitForFunction(() => probe.opens === 1 && document.querySelector(".ia-dictate"));
            assert.ok(!operations.includes("submit"));
            assert.match(await page.textContent(".ia-dictation-status"), /denegado/);
            await written(es);
            await end(false);
            await context.grantPermissions(["microphone"], { origin });

            await open("withdraw-dictation", es);
            await start();
            await page.evaluate(() => reference.withdraw("dictation"));
            await page.waitForFunction(() => !probe.live);
            assert.ok(!operations.includes("submit"));
            if (voice) await page.click(".ia-speak");
            await written(es);
            if (voice) await page.waitForFunction(() => probe.audible === 1);
            await end(voice);

            await open("change-language", es);
            await start();
            await page.goto(origin + "/index.html?lang=en-US");
            await page.click(".ia-toggle");
            await written(en);
            assert.equal(await page.evaluate(() => document.documentElement.lang), "en-US");
            assert.ok(!operations.includes("submit"));
            await end(false);

            await open("disconnect", es);
            await start();
            await page.evaluate(() => reference.withdraw("connection"));
            await page.waitForFunction(() => !probe.live);
            assert.ok(!operations.includes("submit"));
            await page.click("#minimal-button");
            assert.equal(await page.textContent("#minimal-count"), "1");
            await end(false, 0);

            if (voice) {
                for (const own of [false, true]) {
                    await open(own ? "shared-recorder" : "assistant-recorder", es, null, own);
                    await page.click(".ia-speak");
                    await written(es);
                    await page.waitForFunction(() => probe.audible === 1);
                    if (own) {
                        assert.ok(await page.evaluate(() => reference.startRecorder()));
                        assert.equal(await page.evaluate(() => probe.active), 0);
                        await page.waitForFunction(() => probe.chunks > 0);
                        const denied = page.waitForResponse(r => r.request().headers()["x-ia-operation"] === "authorize");
                        await page.click(".ia-dictate");
                        await denied;
                        await page.waitForSelector(".ia-dictate");
                        assert.equal(await page.evaluate(() => probe.opens), 1);
                        await page.evaluate(() => reference.stopRecorder());
                        await page.click(".ia-repeat");
                        await page.waitForFunction(() => probe.audible === 2);
                    }
                    await start();
                    if (own) assert.equal(await page.evaluate(() => reference.startRecorder()), false);
                    assert.equal(await page.evaluate(() => probe.active), 0);
                    await page.waitForTimeout(650);
                    await page.click(".ia-finish");
                    await page.waitForSelector(".ia-draft");
                    assert.equal(await page.evaluate(() => probe.active), 0);
                    assert.equal(questions, 1);
                    await page.fill(".ia-draft", es.Question);
                    await page.click(".ia-confirm");
                    await page.waitForFunction(() => document.querySelectorAll(".ia-user").length === 2);
                    await page.waitForFunction(n => probe.audible > n, own ? 2 : 1);
                    await end(true, 2);
                }
            }
        }
        return results;
    } catch (e) {
        console.error("PROD-5", variant, phase, operations, errors, "questions", questions, "clip bytes", bytes, responses);
        if (page && !page.isClosed()) console.error(await page.evaluate(() => window.probe).catch(() => "unavailable"));
        throw e;
    } finally {
        await context?.close();
        await browser?.close();
        if (child && child.exitCode === null && child.signalCode === null) { child.kill(); await once(child, "exit"); }
        fs.rmSync(directory, { recursive: true, force: true });
    }
}

(async () => {
    if (listening) {
        assert.ok(process.env.IA_PROD5_PUBLISHED);
        const report = { version, automated };
        report.listening = await exercise(report, "voice");
        fs.mkdirSync(out, { recursive: true });
        const name = (acoustic ? "acoustic" : "listen") + (automated ? "-test" : "") + ".json";
        fs.writeFileSync(path.join(out, name),
            JSON.stringify(report, null, 2), { flag: "wx" });
        if (acoustic && automated) assert.ok(report.acoustic.every(s => s.detected === 2));
        return;
    }
    const report = { version, chromium: null, authentication: "401/204", dependencies: {}, scenarios: {} };
    if (!process.env.IA_PROD5_PUBLISHED) {
        for (const name of ["media-reference", "minimal", "minimal-voice", "minimal-dictation", "minimal-both"]) {
            const graph = JSON.parse(fs.readFileSync(path.resolve(samples, name, "obj/project.assets.json")));
            assert.ok(Object.values(graph.libraries).every(entry => entry.type !== "project"));
            const packages = Object.keys(graph.libraries).filter(id =>
                /^(InteractiveAssistance\.|Dnet\.NetWasm|SemaTrail\.Contracts)/.test(id)).sort();
            assert.ok(packages.length > 0);
            assert.ok(packages.filter(id => id.startsWith("InteractiveAssistance.")).every(id => id.endsWith("/" + version)));
            report.dependencies[name] = packages;
        }
    }
    for (const variant of ["dictation", "both", "voice", "full"]) {
        report.scenarios[variant] = await exercise(report, variant);
    }
    fs.mkdirSync(out, { recursive: true });
    fs.writeFileSync(path.join(out, process.env.IA_PROD5_PUBLISHED ? "development.json" : "reference.json"), JSON.stringify(report, null, 2));
})().catch(error => {
    // Playwright puede adjuntar a la excepción cabeceras, credenciales y cuerpos privados.
    const line = error.stack?.match(/prod5-reference[.]cjs:\d+:\d+/)?.[0];
    console.error("PROD-5 failed", error.name, line ?? "");
    process.exitCode = 1;
});
