# Modelo de seguridad de V1

Regla central: **el agente propone, el servidor autoriza, el cliente vuelve a comprobar y el backend del producto decide**.

| Amenaza | Defensa | Prueba |
|---|---|---|
| El agente pide algo no registrado, una URL o un selector | Contrato cerrado: identificadores ASCII, propiedades desconocidas rechazadas, 11 comandos | `Protocol.Tests` |
| Agente manipulado por texto de la pantalla o de la pregunta | La política no depende del modelo; tres denegaciones detienen el objetivo | `A_misbehaving_agent_is_denied_and_stopped` |
| Escalada de modo | La demostración exige certificado del servidor **y** del cliente; sin el primero se degrada a guía | `Demonstration_degrades…`, `A_client_that_is_not_isolated…` |
| Escritura repetida | Deduplicación por comando; un resultado incierto se declara `outcomeUnknown` y no se repite | `A_resent_command…`, `A_write_that_does_not_answer…` |
| Cambio de estado entre decidir y actuar | Revisión esperada, y comprobación de visibilidad y habilitación justo antes | `EngineTests` |
| Fuga de lo que escribe el usuario | No existe campo de valor en el contrato ni en el hook de Dnet | `Guided_flow…` (E2E inspecciona los mensajes) |
| WebSocket desde otra web | `Origin` y cookie `SameSite=Strict` | `A_socket_from_another_origin…` |
| Catálogo de otra app o build | Claves compuestas en PostgreSQL y huella por build | `PostgresTests` |
| El modelo inventa una función, un paso o un permiso | Solo elige claves de una lista del host; una clave desconocida invalida la respuesta entera. No redacta nada que lea el usuario durante la sesión | `An_unsupported_answer_is_discarded_whole`, `Facts_come_from_the_catalog…` |
| El modelo revela funciones restringidas | Se le envía la misma lista tenga o no permiso el usuario, sin decir cuáles lo exigen; el permiso se aplica a su respuesta | `The_model_never_sees_identifiers…`, `Ambiguity_never_names…` |
| Gasto o espera sin límite en el modelo | 60 textos por sesión, 48 KB, 4000 tokens y 10 s por llamada; al agotarlos decide el intérprete léxico | `A_whole_session_calls_the_model_once…`, `The_deadline_holds…` |
| Jev elige una tarea que no existe o restringida | Solo reparte probabilidades entre opciones del host; una respuesta incompleta se descarta. Se envía lo mismo tenga o no permiso el usuario | `JevTests` |
| El proveedor conserva lo que escribe el usuario | Se envía `store: false`. Aun así, la pregunta sale del servidor: el producto debe informar de ello | `The_real_adapter_sends…` |
| Textos de IA en el catálogo presentados como hechos | Guardan modelo, versión y huella; se rechazan sin evidencia del mapa, con enlaces o con marcado. No tocan pasos, permisos ni estado | `InterpreterTests` |
| Hechos inventados en el catálogo | Cada paso referencia un objetivo y una evidencia existentes | `Invented_facts_are_refused` |

## Fuera de V1

Ejecución real, confirmaciones, voz, auditoría persistente y límites de coste por usuario o tenant (el límite es por sesión: quien abre muchas sesiones puede
multiplicarlo). Antes de activar la asistencia en producción, realizar una revisión de seguridad independiente.
