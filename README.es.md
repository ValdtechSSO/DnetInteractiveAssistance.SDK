# SDK de asistencia interactiva

[English](README.md) · [Implementaciones](https://sematrail.com/es/implementations) · [Licencias](LICENSING.md) · [Seguridad](SECURITY.md) · [NetWasm](docs/compatibility.md)

El usuario pregunta cómo completar una tarea. El host interpreta su intención, selecciona una guía autorizada e indica al widget qué control señalar. La persona hace clic y la guía comprueba el resultado. El modo de texto funciona sin credenciales de IA ni editor privado.

**0.1.0-preview.4 · Vista previa de fuentes.** Si tienes un ZIP, sigue [estas instrucciones](release/README.md). Los paquetes se crean en local.

[Actualizar desde preview.2 o preview.3](docs/upgrade.md#español) · [Dictado local](docs/tinyasr.md) · [Puentes del navegador](interop/JS_INTEROP_INVENTORY.md)

## Probar el núcleo

Requisitos mínimos para esta ruta — Git, Bash, SDK de .NET 11.0.1xx y runtime .NET 10. Elige un directorio de dependencias vacío fuera del proyecto. Se compilan los contratos públicos de SemaTrail, el host y el agente, y se comprueban el núcleo y el protocolo.

```bash
deps="$(mktemp -d)"
tools/bootstrap.sh core "$deps"
```

## Ejecutar la aplicación

Consulta primero las [condiciones de las dependencias adicionales](THIRD_PARTY.md). El entorno de referencia usa macOS ARM64, NetWasm.Sdk 0.18.1, NwUi 0.25.0, Python 3.11+, Node 24, curl, unzip y shasum, además de las herramientas anteriores. La instalación completa obtiene una revisión pública de Dnet con soporte de ayuda.

```bash
deps="$(mktemp -d)"
tools/bootstrap.sh full "$deps"
tools/run-sample.sh
```

Abre [la aplicación](http://127.0.0.1:5199/login/editor), pulsa **Ayuda** y pregunta «¿Cómo creo un cliente?». Compara el resultado con [un usuario sin permiso](http://127.0.0.1:5199/login/reader). Son identidades locales de prueba. Deja las claves de proveedores sin configurar.

[Crear una guía paso a paso](docs/guide.es.md) · [Paquetes](docs/nuget/README.md) · [Pruebas con Chromium y PostgreSQL](README.md#run-the-checks) · [Ejemplo de voz y dictado](samples/media-reference)

La batería completa requiere Docker y Chromium. Deja `FUNCTIONALMAP_DATABASE` sin definir para que las pruebas no escriban en una base existente. La prueba opcional de audio usa FFmpeg, ffprobe y las voces locales de macOS. El micrófono y la transcripción se simulan.
