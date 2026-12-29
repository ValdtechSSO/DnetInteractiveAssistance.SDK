// Medida local. El micrófono solo existe en una página sin red, aislada del cliente.
const assert = require("node:assert/strict");

// Los dos perfiles son series de energía, sin muestras de voz. Se comparan ventanas de 10 ms.
// El instante de recepción incluye la latencia de entrada y de entrega del navegador.
function detect({ presented, start, reference }, levels) {
    if (!presented || !start || !reference?.length) return { status: "skipped" };
    const peak = Math.max(...reference);
    const first = reference.findIndex(x => x > peak * 0.06);
    const lost = reason => ({ status: "unmatched", reason });
    if (first < 0 || !levels.length) return lost("missing-signal");
    const baseline = levels.filter(([t]) => t >= start - 300 && t < start).map(([, x]) => x).sort((a,b) => a-b);
    if (baseline.length < 15) return lost("insufficient-baseline");
    const threshold = Math.max(0.00015, baseline[Math.floor(baseline.length * .9)] * 3);
    const ref = reference.slice(0, 130);
    const mean = values => values.reduce((a,b) => a+b, 0) / values.length;
    const center = values => {
        const avg = mean(values);
        return values.map(x => x - avg);
    };
    const dot = (a,b) => a.reduce((s,x,i) => s + x*b[i], 0);
    const a = center(ref);
    let best = .45, match, reason = "incomplete-window";
    for (let i = 0; i + ref.length <= levels.length; i++) {
        const [t] = levels[i];
        if (t < start || t > start + 1400) continue;
        const window = levels.slice(i, i + ref.length);
        if (Math.abs(window.at(-1)[0] - t - (ref.length-1)*10) > 60) continue;
        if (reason === "incomplete-window") reason = "low-similarity";
        const b = center(window.map(([,x]) => x));
        const score = dot(a,b) / Math.sqrt(dot(a,a)*dot(b,b));
        if (!(score > best)) continue;
        reason = "no-clear-onset";
        const onset = window.findIndex(([,x], j) => j >= first - 2 && j <= first + 8 &&
            x > threshold && window[j+1]?.[1] > threshold);
        if (onset < 0) continue;
        best = score;
        match = { status: "detected", ms: Math.ceil(window[onset][0] - presented), similarity: Math.round(score*100)/100 };
    }
    return match || lost(reason);
}

function summarize(rows) {
    const times = rows.filter(r => r.status === "detected").map(r => r.ms).sort((a,b) => a-b);
    const p95 = times.length ? times[Math.ceil(times.length*.95)-1] : null;
    return { trials: rows.length, detected: times.length, missed: rows.length - times.length, p95,
        belowTarget: rows.length >= 20 && times.length === rows.length && p95 < 800 };
}

// Se ejecuta dentro del cliente. El audio de referencia es la instrucción pública del ejemplo.
function observeStep(step) {
    const now = () => performance.timeOrigin + performance.now();
    const marker = window.acoustic = {};
    const observer = new MutationObserver(() => {
        if ([...document.querySelectorAll(".ia-agent")].some(el => el.textContent.includes(step) && el.getClientRects().length)) {
            marker.presented = now();
            observer.disconnect();
        }
    });
    observer.observe(document.body, { childList: true, subtree: true, characterData: true });
    const start = AudioBufferSourceNode.prototype.start;
    AudioBufferSourceNode.prototype.start = function (...args) {
        const { buffer } = this;
        const samples = buffer.getChannelData(0), size = Math.round(buffer.sampleRate/100);
        marker.reference = [];
        for (let i = 0; i+size <= Math.min(samples.length, size*130); i+=size) {
            let sum = 0;
            for (let j=i; j<i+size; j++) sum += samples[j] ** 2;
            marker.reference.push(Math.sqrt(sum/size));
        }
        marker.start = now();
        return start.apply(this,args);
    };
}

// La página de medición no tiene credenciales ni canal de salida. Descarta los niveles tras cada intento.
async function installDetector({ source, synthetic }) {
    const button = document.querySelector("button");
    button.onclick = async event => {
        if (!event.isTrusted) return;
        button.disabled = true;
        let stream, audio;
        const close = () => {
            stream?.getTracks().forEach(t => t.stop());
            if (audio && audio.state !== "closed") void audio.close();
            window.state = "closed";
        };
        window.addEventListener("pagehide", close);
        try {
            audio = new AudioContext();
            await audio.resume();
            const input = synthetic ? audio.createMediaStreamDestination() : null;
            if (input) window.inject = reference => {
                const size = Math.round(audio.sampleRate/100);
                const buffer = audio.createBuffer(1, size * reference.length, audio.sampleRate);
                const data = buffer.getChannelData(0);
                for (let i=0; i<data.length; ++i) data[i] = Math.sin(i*2*Math.PI*440/audio.sampleRate) * reference[Math.floor(i/size)];
                const node = audio.createBufferSource();
                node.buffer = buffer;
                node.connect(input);
                node.start();
            };
            stream = input?.stream ?? await navigator.mediaDevices.getUserMedia({ audio: {
                echoCancellation: false, noiseSuppression: false, autoGainControl: false
            } });
            const url = URL.createObjectURL(new Blob([source], { type: "text/javascript" }));
            try { await audio.audioWorklet.addModule(url); } finally { URL.revokeObjectURL(url); }
            const meter = new AudioWorkletNode(audio, "level");
            const levels = [];
            meter.port.onmessage = ({ data }) => {
                levels.push([performance.timeOrigin + performance.now(), data]);
                if (levels.length > 700) levels.shift();
            };
            audio.createMediaStreamSource(stream).connect(meter);
            meter.connect(audio.destination); // La salida del procesador es silencio.
            window.measure = marker => {
                const result = window.detect(marker, levels);
                levels.length = 0;
                return result;
            };
            window.closeMeter = close;
            button.textContent = "Detener y cerrar el micrófono";
            button.disabled = false;
            button.onclick = close;
            stream.getAudioTracks()[0].onended = close;
            window.state = "ready";
            setTimeout(close, 300000);
        } catch { close(); }
    };
}

const worklet = `registerProcessor("level", class extends AudioWorkletProcessor {
    n = 0; sum = 0;
    process(inputs) {
        for (const x of inputs[0][0] || []) {
            this.sum += x*x;
            if (++this.n >= Math.round(sampleRate/100)) {
                this.port.postMessage(Math.sqrt(this.sum/this.n));
                this.sum = 0; this.n = 0;
            }
        }
        return true;
    }
});`;

async function meter(browser, origin, synthetic) {
    const isolated = await browser.newContext();
    const page = await isolated.newPage();
    await page.route("**/*", route => route.request().isNavigationRequest()
        ? route.fulfill({ contentType: "text/html; charset=utf-8",
            headers: { "Content-Security-Policy": "default-src 'none'; script-src blob:; connect-src 'none'" },
            body: "<h1>Latencia de los altavoces</h1><p>20 instrucciones por idioma. Mantén el volumen habitual y la habitación en silencio. El micrófono se analiza en esta pestaña sin guardar ni enviar audio. Puedes volver a esta pestaña para detenerlo.</p><button>Iniciar prueba y permitir micrófono</button>" })
        : route.abort());
    await page.goto(origin + "/local-meter");
    await page.evaluate("window.detect = " + detect.toString());
    await page.evaluate(installDetector, { source: worklet, synthetic });
    if (synthetic) await page.click("button");
    await page.waitForFunction(() => window.state, null, { timeout: 180000 });
    assert.equal(await page.evaluate(() => window.state), "ready");
    return page;
}

module.exports = { observeStep, meter, detect, summarize };
