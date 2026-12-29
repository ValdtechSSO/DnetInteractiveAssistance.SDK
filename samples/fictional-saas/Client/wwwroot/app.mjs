// Arranque de la aplicación de ejemplo; no contiene lógica de asistencia.
import { open } from "/browser/FictionalSaas.Client.mjs";
const app = await open();
app.start(location.origin);
