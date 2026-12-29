# De una pregunta a una guía

1. Compila la [instalación completa](../README.es.md) y prepara Chromium según el [procedimiento de pruebas](../README.md#run-the-checks).
2. Abre [la guía en español](../samples/guided/guia.json). En la tarea `crear-proceso` cambia el campo `explain` de `Board/OpenEditor`. Mantén primero la pestaña Plantillas y después el botón de apertura. Si alteras el orden, asegúrate de que cada control esté visible cuando se pida. Revisa la [traducción](../samples/guided/guia.en-US.json).
3. Ejecuta `tests/run-guide.sh`. El guion analiza el proyecto con Roslyn, extrae la superficie y los textos de cada idioma, valida las acciones y genera `map.json` y `controls.json`. Arranca el host y comprueba la guía en Chromium. Si cambias un texto que valida la prueba, adapta la expectativa al nuevo texto.
4. Sustituye el proyecto de la muestra por el tuyo siguiendo [el guion ejecutable](../tests/run-guide.sh). Usa el identificador de tu producto, versión, recursos, revisión y acciones reales. Conserva juntos los controles y el mapa de la misma compilación. Prueba la [publicación a PostgreSQL](../tests/run-functional-map.sh) únicamente en una base temporal.

## Integración

La aplicación solicita una sesión por HTTPS. El servidor obtiene identidad, organización, permisos y caducidad de tu sistema. Vincula cada pestaña a una edición compatible. Carga el widget desde un origen fijo. Comprueba origen y autenticación antes de aceptar WSS. El host recibe pregunta y estado, interpreta la tarea, valida la propuesta de ProcedureAgent y espera el resultado de la interfaz. Tu API vuelve a comprobar permisos al guardar. Al salir, revoca la sesión y los permisos de medios. El agente externo requiere consentimiento aparte.

Puedes editar los JSON a mano o usar un editor opcional como Studio. El host puede funcionar con archivos locales. El ejemplo de servidor local utiliza identidades ficticias y debe sustituirse en producción.

## Medios y operación

En el [ejemplo HTTPS](../samples/media-reference/Program.cs), distingue las autorizaciones de narración y dictado. La voz empieza desactivada. No descargues clips antes de que el usuario la active. Al cambiar una frase, invalida la toma anterior, genera otra con el texto e idioma revisados, apruébala y vincúlala al paso actual. Mantén el texto si falta el audio. Para dictar solicita el micrófono al pulsar el botón, transmite al terminar y deja editar o cancelar el borrador antes de enviar.

Si el texto funciona pero el puntero falla, comprueba los identificadores y la huella de los controles. Si falla la restauración, comprueba `artifacts/local-nuget` y las revisiones fijadas en el instalador. Al actualizar, ensaya juntos host, widget, controles y mapa en un entorno aislado. Conserva la última combinación verificada para revertir. [Integración completa y ejemplos](https://sematrail.com/es/implementations).
