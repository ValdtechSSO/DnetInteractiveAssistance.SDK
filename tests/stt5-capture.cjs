// Se instala antes de cargar el producto. El único canal real es el de ayuda en loopback.
// La señal alimenta MediaRecorder sin abrir el micrófono ni conectarse a los altavoces.
module.exports = (appId = "guided") => {
    const trial = window.trial = { opens: 0, proofs: 0, submits: 0, checks: 0, chunks: 0 };
    let stream, finished, attempt;
    Object.defineProperty(navigator, "mediaDevices", { value: { async getUserMedia() {
        trial.opens++;
        const context = new AudioContext();
        await context.resume();
        const signal = context.createOscillator(), output = context.createMediaStreamDestination();
        signal.connect(output);
        signal.start();
        return stream = output.stream;
    } } });
    const start = MediaRecorder.prototype.start;
    MediaRecorder.prototype.start = function (...args) {
        this.addEventListener("dataavailable", e => { if (e.data.size) trial.chunks++; });
        return start.apply(this, args);
    };
    document.addEventListener("click", e => {
        if (!e.target.closest(".ia-finish")) return;
        finished = performance.now();
        const observer = new MutationObserver(() => {
            if (!document.querySelector(".ia-draft")) return;
            trial.draftMs = performance.now() - finished;
            observer.disconnect();
        });
        observer.observe(document.querySelector(".ia-panel"), { childList: true, subtree: true });
    }, true);
    const endpoint = "https://media.example/dictation";
    let locale;
    window[Symbol.for("interactiveassistance.dictation")] = {
        appId, appVersion: "1", endpoint,
        proof(id, language) { trial.proofs++; attempt = id; locale = language; return "test"; }
    };
    const fetch = window.fetch;
    window.fetch = async function (url, options) {
        if (url !== endpoint) return fetch.apply(this, arguments);
        if (!attempt || options.headers["X-IA-Attempt"] !== attempt) throw Error("attempt");
        const headers = { "X-IA-Attempt": attempt, "X-IA-Locale": locale };
        switch (options.headers["X-IA-Operation"]) {
            case "authorize":
                Object.assign(headers, { "X-IA-Formats": "WebMOpus", "X-IA-Grant": "test", "X-IA-Remaining": "30000" });
                break;
            case "watch":
                await new Promise(resolve => setTimeout(resolve, 200));
                break;
            case "submit":
                trial.submitMs = performance.now() - finished;
                trial.released = stream.getTracks().every(t => t.readyState === "ended");
                trial.bytes = options.body.byteLength;
                trial.submits++;
                return new Response(locale === "en-US" ? "How do I create a process?" : "¿Cómo creo un proceso?", { headers });
            case "check":
                trial.checks++;
                break;
            default: throw Error("operation");
        }
        return new Response(null, { status: 204, headers });
    };
};
