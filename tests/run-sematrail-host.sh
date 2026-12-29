#!/usr/bin/env bash
# Prueba local de SUI-3 con dos superficies simuladas y el consumidor independiente de SUI-2.
set -euo pipefail
cd "$(dirname "$0")/.."
export SEMATRAIL_ROOT="$(cd "${SEMATRAIL_ROOT:-../SemaTrail}" && pwd)"
export SEMATRAIL_TS_CLIENT="$SEMATRAIL_ROOT/examples/minimal-consumer-ts/client.ts"
export SEMATRAIL_TRACE_DIR="$PWD/artifacts/sematrail/host"
npm --prefix "$SEMATRAIL_ROOT" run check
dotnet test tests/SemaTrail.Tests -v minimal --filter 'FullyQualifiedName~SemaTrail'
node --input-type=module <<'JS'
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
const { decode } = await import(pathToFileURL(process.env.SEMATRAIL_ROOT + '/transport-bindings/validate.mjs'));
// Inspeccionar solo las dependencias resueltas. El catálogo central también enumera paquetes opcionales.
for (const name of ['Host', 'Core', 'Browser', 'Transport']) {
    const path = './src/InteractiveAssistance.' + name + '/obj/project.assets.json';
    const resolved = Object.keys(JSON.parse(readFileSync(path, 'utf8')).libraries);
    const allowed = new Set(['Microsoft.NET.ILLink.Tasks', 'SemaTrail.Contracts', 'InteractiveAssistance.Agent.Abstractions',
        'InteractiveAssistance.Transport', 'InteractiveAssistance.Core']);
    const unexpected = resolved.filter(id => !allowed.has(id.split('/')[0]));
    if (unexpected.length) throw new Error(name + ' tiene dependencias inesperadas: ' + unexpected.join(', '));
    const contracts = resolved.filter(id => id.startsWith('SemaTrail.Contracts/'));
    if (contracts.length !== 1) throw new Error('Dependencias SemaTrail incorrectas en ' + name);
}
for (const name of ['A-first', 'B-first']) {
    const lines = readFileSync(process.env.SEMATRAIL_TRACE_DIR + '/' + name + '.jsonl', 'utf8').trim().split('\n');
    for (const line of lines) {
        const { from, message } = JSON.parse(line);
        decode(from, JSON.stringify(message));
    }
    console.log(name, lines.length, 'mensajes válidos');
}
JS
