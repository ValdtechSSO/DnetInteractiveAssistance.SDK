# Upgrade to preview.4 / Actualizar a preview.4

[Español](#español) · [Compatibility / Compatibilidad](compatibility.md) · [Packages / Paquetes](nuget/README.md)

## English

**From preview.3** · Rebuild and redeploy the dictation-enabled client with preview.4. For a standalone widget use `IA_DICTATION=true tools/build-widget.sh` after bootstrap and keep your existing provider options. Replace the whole widget directory, including the browser bridge, and invalidate cached assets. The protocol and map format are unchanged. Test a silent input for eight seconds and check that capture stops without a transcript.

Keep the previous UI, server, map and widget together for rollback. Extract the verified preview.4 source ZIP into an empty directory or check out its tag. Use a fresh dependency directory because preview.2 pins a different controls revision. Run these commands from the SDK root.

```bash
python3 release/check.py
python3 tests/check-compatibility.py
deps="$(mktemp -d)"
tools/bootstrap.sh full "$deps"
dotnet publish samples/minimal -c Release
python3 tests/check-compatibility.py samples/minimal/obj/project.assets.json
tools/build-widget.sh
```

1. Move the client to NetWasm.Sdk 0.18.1, NwUi 0.25.0 and the Dnet controls from the [matrix](compatibility.md). The old NwUi 0.22 package range is incompatible. Use `ExceptionTypeNamesOnly` in place of the old `false` value of `NetWasmTypeNames`. Release checks the compiler path and versions.
2. Point the consumer at `artifacts/local-nuget`. Read the full SDK package version from `artifacts/sdk-version` and the Dnet version from `Directory.Local.props`. Upgrade all SDK references and the FunctionalMap CLI together. These local versions include a source fingerprint. Restore and rebuild the client and host. SemaTrail stays at 0.7.0.
3. Rebuild the map for the deployed UI revision and check its controls fingerprint. For a detached widget replace the entire published folder including its browser bridge and styles. Review any custom CSS or tests that rely on the old button markup. Use accessible names for icon controls. Check keyboard movement, focus return, a permitted question and a restricted role before rollout.
4. Start with text. Narration stays off until activated. Dictation is a separate option. A recording can now finish automatically after about two seconds of silence following speech. With no speech it is discarded after about eight seconds when the level detector is available. Remote mode may send audio for transcription on automatic stop. Update consent text before enabling it. Only explicit confirmation submits a question. Experimental [TinyASR](tinyasr.md) processes audio locally. Its engine and models are separate downloads. Test cancellation, microphone denial and the keyboard fallback.
5. If verification fails, restore the previous set and its versioned assets. Leave optional providers disabled while investigating.

## Español

**Desde preview.3** · Recompila y despliega el cliente con dictado usando preview.4. Para el widget independiente ejecuta `IA_DICTATION=true tools/build-widget.sh` tras preparar las dependencias y conserva las opciones del proveedor. Sustituye la carpeta completa, incluido el puente del navegador, e invalida la caché. El protocolo y el formato del mapa se mantienen. Prueba ocho segundos de silencio y comprueba que la captura termina sin transcripción.

Conserva juntos el cliente, el servidor, el mapa y el widget anteriores para poder volver atrás. Extrae el ZIP verificado de preview.4 en una carpeta vacía o usa su etiqueta de Git. Ejecuta las órdenes de arriba desde la raíz. Usa una carpeta nueva de dependencias si vienes de preview.2, que usa otra revisión de los controles.

1. Actualiza el cliente a NetWasm.Sdk 0.18.1, NwUi 0.25.0 y los controles Dnet de la [matriz](compatibility.md). El rango de NwUi 0.22 es incompatible. Cambia el valor `false` de `NetWasmTypeNames` por `ExceptionTypeNamesOnly`. Release comprueba la versión y la ruta del compilador.
2. Añade `artifacts/local-nuget` al consumidor. Lee la versión completa del SDK en `artifacts/sdk-version` y la de Dnet en `Directory.Local.props`. Las versiones incluyen una huella de las fuentes. Actualiza juntos los paquetes y la CLI de FunctionalMap. Restaura y recompila el cliente y el host. SemaTrail sigue en 0.7.0.
3. Regenera el mapa para la revisión desplegada y verifica la huella de los controles. Sustituye la carpeta completa del widget independiente, incluidos el puente web y los estilos. Revisa los selectores personalizados de los botones. Usa sus nombres accesibles. Comprueba el movimiento por teclado, el retorno del foco, una pregunta permitida y un rol restringido.
4. Prueba primero el texto. La narración sigue apagada hasta que se activa. El dictado se configura aparte. Cuando hay medidor de nivel, la grabación puede terminar tras unos dos segundos de silencio después de hablar y se descarta a los ocho segundos sin habla. En modo remoto el fin automático puede enviar el audio a transcribir. Actualiza el aviso previo. La pregunta requiere confirmación expresa. [TinyASR](tinyasr.md) es experimental y procesa el audio localmente. El motor y los modelos se descargan por separado. Prueba cancelación, permiso denegado y escritura por teclado.
5. Si falla la verificación, restaura el conjunto anterior y sus recursos versionados. Mantén desactivados los proveedores opcionales durante el diagnóstico.
