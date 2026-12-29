// Selección de un archivo de texto: el usuario lo elige siempre en el diálogo del navegador.
export function pickText(accept, maxBytes) {
  return new Promise((resolve, reject) => {
    const input = document.createElement("input");
    input.type = "file";
    input.accept = accept;
    input.hidden = true;
    input.addEventListener("cancel", () => { input.remove(); resolve(null); });
    input.addEventListener("change", async () => {
      input.remove();
      const file = input.files?.[0];
      if (!file) return resolve(null);
      if (file.size > maxBytes) return reject(new Error("too-large"));
      const bytes = await file.arrayBuffer();
      // Excel guarda "CSV UTF-8" o, según la opción elegida, la página de códigos de Windows.
      try { resolve(new TextDecoder("utf-8", { fatal: true }).decode(bytes)); }
      catch { resolve(new TextDecoder("windows-1252").decode(bytes)); }
    });
    document.body.append(input);
    input.click();
  });
}
