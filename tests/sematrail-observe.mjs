// Instrumentación exclusiva de la prueba. El socket del consumidor se observa
// sin modificar sus tramas. Solo salen contadores y marcas, nunca su contenido.
import { createRequire } from 'node:module';
import { once } from 'node:events';
import { pathToFileURL } from 'node:url';
const { decode } = await import(pathToFileURL(process.env.SEMATRAIL_ROOT + '/transport-bindings/validate.mjs'));
const WebSocket = createRequire(process.argv[1])('ws');
const emit = WebSocket.prototype.emit;
WebSocket.prototype.emit = function(event, ...args) {
    if (event === 'open') {
        WebSocket.prototype.emit = emit;
        let grant, revision, revoked;
        this.on('message', data => {
            const json = JSON.parse(data.toString());
            const leaked = /PrivadoB654|Sintético A|example\.com/.test(JSON.stringify(json));
            process.stderr.write(leaked ? 'leak\n' : 'frame\n');
            if (json.type === 'sessionReady') grant = json.body;
            if (json.type === 'uiSnapshot') revision = json.body.revision;
            if (json.type === 'sessionEnd') revoked = json.body.reason === 'revoked';
        });
        this.once('close', async () => {
            if (!revoked || !process.env.SEMATRAIL_TEST_RECONNECT) return;
            await checkRevocation(this.url, grant, revision);
        });
    }
    return emit.call(this, event, ...args);
};

// Tras el cierre se vuelve a autenticar el mismo agente, sin una nueva aprobación.
// La concesión retirada no puede servir para leer ni para volver a señalar.
async function checkRevocation(url, { sessionId, mapVersion }, expectedRevision) {
    const socket = new WebSocket(url, 'sematrail.consumer.v1', {
        headers: { Authorization: 'Bearer ' + process.env.SEMATRAIL_TOKEN }, perMessageDeflate: false
    });
    try {
        await once(socket, 'open');
        for (const [type, fields] of [
            ['getUiState', {}],
            ['proposeCommand', { mapVersion, expectedRevision, action: 'highlight', timeoutMs: 5000,
                procedureId: 'customers.create.guided', stepId: 'open', target: { scope: 'customers.list', id: 'customers.create.open' },
                payload: { durationMs: 0 } }]
        ]) {
            const frame = JSON.stringify({ type, body: { schemaVersion: '0.7.0', requestId: type, sessionId, ...fields } });
            decode('consumer', frame);
            socket.send(frame);
            const [data] = await once(socket, 'message');
            const reply = decode('host', data.toString());
            if (reply.type !== 'protocolError' || reply.body.requestId !== type) throw Error('Se aceptó una concesión revocada.');
            process.stderr.write('rejected ' + type + '\n');
        }
    } finally { socket.close(); }
}
