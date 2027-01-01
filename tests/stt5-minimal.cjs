// Publicaciones del consumidor externo. Ninguna petición sale del navegador de prueba.
const assert = require("node:assert/strict");
const path = require("node:path");
const { chromium } = require(process.env.PLAYWRIGHT_PACKAGE ||
    process.env.HOME + "/.nuget/packages/microsoft.playwright/1.61.0/.playwright/package");

async function smoke(browser, variant) {
    const base = path.resolve(process.argv[2]);
    const root = process.argv.includes("--published") ? path.join(base, variant) :
        path.join(variant === "full" ? base : base + "-" + variant, "bin/Release/net10.0-netwasm/publish");
    const page = await browser.newPage();
    const errors = [], frames = [];
    const capture = variant === "both" || variant === "dictation";
    const voice = variant === "both" || variant === "voice";
    const origin = "https://minimal.example";
    page.setDefaultTimeout(7000);
    page.on("pageerror", error => errors.push(error.message));
    await page.addInitScript(require("./stt5-capture.cjs"), "minimal");
    await page.addInitScript(() => {
        window[Symbol.for("interactiveassistance.narration")] = {
            appId: "minimal", appVersion: "1", endpoint: "https://media.example/voice",
            proof() { window.audioRequested = true; return ""; }
        };
    });
    await page.route("**/*", route => {
        const url = new URL(route.request().url());
        const asset = path.resolve(root, "." + decodeURIComponent(url.pathname));
        if (url.origin !== origin || !asset.startsWith(root + path.sep)) {
            errors.push("Unexpected request");
            return route.abort();
        }
        return route.fulfill({ path: asset });
    });
    await page.routeWebSocket("**/assistance", socket => socket.onMessage(raw => {
        const { type, body } = JSON.parse(raw);
        frames.push({ type, body });
        if (type === "sessionStart") socket.send(JSON.stringify({
            type: "sessionReady", body: { schemaVersion: "0.7.0", sessionId: body.sessionId,
                mode: "guided", commands: ["highlight", "explain"], knowledgeAvailable: true, stateOnQuestion: true }
        }));
    }));
    try {
        await page.goto(origin + "/index.html");
        await page.click("#minimal-button");
        assert.equal(await page.textContent("#minimal-count"), "1");
        if (variant === "plain") {
            assert.equal(await page.locator(".ia-toggle").count(), 0);
            assert.deepEqual(frames, []);
        } else {
            const toggle = page.locator(".ia-toggle");
            await toggle.press("Enter");
            await page.locator(".ia-input:focus").waitFor();
            if (variant === "full") {
                assert.equal(await toggle.getAttribute("aria-expanded"), "true");
                for (const control of ["move", "close"]) {
                    assert.ok((await page.locator(".ia-" + control).getAttribute("aria-label"))?.trim());
                }
                const panel = page.locator(".ia-panel");
                const before = await panel.boundingBox();
                await page.press(".ia-move", "Space");
                await page.waitForFunction(([x, y]) => {
                    const now = document.querySelector(".ia-panel").getBoundingClientRect();
                    return Math.abs(now.x - x) + Math.abs(now.y - y) > 10;
                }, [before.x, before.y]);
                await page.press(".ia-auto", "Enter");
                await page.locator(".ia-move:focus").waitFor();
                await page.press(".ia-close", "Enter");
                await page.locator(".ia-toggle:focus").waitFor();
                assert.equal(await toggle.getAttribute("aria-expanded"), "false");
                await toggle.press("Space");
                await page.locator(".ia-input:focus").waitFor();
            }
            assert.equal(await page.locator(".ia-speak").count(), Number(voice));
            assert.equal(await page.locator(".ia-dictate").count(), Number(capture));
            assert.deepEqual(frames, []);
            const text = "¿Cómo pulso el botón?";
            if (capture) {
                await page.click(".ia-dictate");
                await page.waitForFunction(() => trial.chunks > 0);
                await page.click(".ia-finish");
                await page.fill(".ia-draft", text);
                assert.deepEqual(frames.map(f => f.type), ["sessionStart"]);
                assert.equal(await page.evaluate(() => trial.released), true);
                await page.click(".ia-confirm");
            } else {
                await page.fill(".ia-input", text);
                await page.press(".ia-input", "Enter");
            }
            await page.waitForSelector(".ia-user");
            for (let i = 0; i < 80 && frames.length < 2; i++) await new Promise(resolve => setTimeout(resolve, 25));
            assert.deepEqual(frames.map(f => f.type), ["sessionStart", "userMessage"]);
            assert.equal(frames[0].body.appId, "minimal");
            assert.equal(frames[1].body.sessionId, frames[0].body.sessionId);
            assert.equal(frames[1].body.text, text);
            assert.equal(await page.textContent("#minimal-count"), "1");
        }
        assert.equal(await page.evaluate(() => !!window.audioRequested), false);
        assert.deepEqual(await page.evaluate(() => [trial.opens, trial.submits, trial.checks]), Array(3).fill(Number(capture)));
        assert.deepEqual(errors, []);
        console.log("minimal", variant, "OK");
    } catch (error) {
        console.error(variant, errors, frames.map(f => f.type));
        throw error;
    } finally { await page.close(); }
}

(async () => {
    const browser = await chromium.launch();
    try {
        for (const variant of ["plain", "full", "voice", "dictation", "both"]) await smoke(browser, variant);
    } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
