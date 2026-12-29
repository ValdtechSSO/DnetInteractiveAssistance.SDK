// Arranque de la app mínima.
import { open } from "/browser/Minimal.mjs";
const app = await open();
app.start(location.origin);
