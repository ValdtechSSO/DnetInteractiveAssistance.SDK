using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace E2E.Tests;

/// <summary>Escenario A: importación guiada, sin que la ayuda importe nada.</summary>
public class ImportTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    private static FilePayload Csv(string text) => new() { Name = "clientes.csv", MimeType = "text/csv", Buffer = System.Text.Encoding.UTF8.GetBytes(text) };

    [Fact]
    public async Task The_guide_reaches_the_preview_explains_it_and_ends_before_importing()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        var imports = new List<string>();
        p.Page.Request += (_, r) => { if (r.Method == "POST") imports.Add(r.Url); };
        await p.AskAsync("¿Cómo importo clientes desde Excel?");
        await p.HearsAsync("Primero abre «Ventas»");
        await p[SaasPage.Group].ClickAsync();
        await p.HearsAsync("Abre «Clientes»");
        await p.AssertPointsAtAsync(SaasPage.Customers);
        await p[SaasPage.Customers].ClickAsync();
        await p.HearsAsync("Pulsa «Importar clientes»");
        await p.AssertPointsAtAsync("#customer-import");
        await p["#customer-import"].ClickAsync();
        await p.HearsAsync("Pulsa «Elegir archivo». El archivo debe ser CSV");
        await p.AssertPointsAtAsync("#import-choose");

        // Una pregunta por el camino se responde con la regla declarada en el código y se retoma el paso.
        await p.AskAsync("¿Qué formato debe tener el archivo?");
        await Expect(p.Said("La primera fila lleva los títulos")).ToHaveCountAsync(3); // paso, respuesta y paso retomado

        // Un archivo que no sirve no hace avanzar la guía.
        var chooser = await p.Page.RunAndWaitForFileChooserAsync(() => p["#import-choose"].ClickAsync());
        await chooser.SetFilesAsync(Csv("Teléfono\n600000000"));
        await Expect(p["#import-problem"]).ToHaveTextAsync("No encuentro la columna «Nombre» en la primera fila.");
        await Expect(p.Said("yo termino aquí")).ToHaveCountAsync(0);

        chooser = await p.Page.RunAndWaitForFileChooserAsync(() => p["#import-choose"].ClickAsync());
        await chooser.SetFilesAsync(Csv("Nombre;Correo\r\nPrimera Inventada;primera@example.com\r\n;sin@example.com\r\n\"Segunda; Inventada\";\r\nTercera Inventada;sin-arroba\r\n"));
        await Expect(p["#import-summary"]).ToHaveTextAsync("2 clientes listos para importar y 2 filas con error.");
        await Expect(p["#import-errors li"]).ToHaveTextAsync(["Fila 3: falta el nombre.", "Fila 5: el correo no es válido."]);
        await p.HearsAsync("Las filas con error se muestran con su número y no se importan");
        await p.HearsAsync("Todavía no se ha guardado nada. Revísalo y, si estás conforme, pulsa tú «Importar»: yo termino aquí.");
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        await Expect(p[".ia-status"]).ToHaveTextAsync("Guía: tú tienes el control"); // no espera ni prepara nada más
        Assert.Empty(imports);

        await p["#import-confirm"].ClickAsync();
        await Expect(p["#customer-list [role=gridcell]", "Primera Inventada"]).ToHaveCountAsync(1);
        await Expect(p["#customer-list [role=gridcell]", "Segunda; Inventada"]).ToHaveCountAsync(1);
        Assert.EndsWith("/api/customers/import", Assert.Single(imports));
        // Ni el contenido del archivo ni su nombre han salido por la asistencia.
        Assert.DoesNotContain(p.Sent, m => m.Contains("Inventada", StringComparison.Ordinal) || m.Contains("example.com", StringComparison.Ordinal) || m.Contains("clientes.csv", StringComparison.Ordinal));
        p.AssertNoErrors();
    }

    [Fact]
    public async Task A_demonstration_does_not_choose_a_file_or_import_by_itself()
    {
        await using var p = await SaasPage.OpenAsync(saas, "demo");
        await p.AskAsync("importar clientes");
        await p.HearsAsync("Pulsa «Importar clientes»", 15_000);
        await p.Page.WaitForTimeoutAsync(1_000);
        await Expect(p["#import-choose"]).ToHaveCountAsync(0); // no hay acción registrada: espera al usuario
        await Expect(p[".ia-status"]).ToHaveTextAsync("Esperando a que completes el paso");
    }

    [Fact]
    public async Task The_backend_decides_who_imports_and_what_is_valid()
    {
        const string Import = "rows => fetch('/api/customers/import', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(rows) }).then(r => r.status)";
        await using var reader = await SaasPage.OpenAsync(saas, "reader");
        await reader.AskAsync("importar clientes");
        await reader.HearsAsync("No tienes permiso para esa operación");
        Assert.Equal(403, await reader.Page.EvaluateAsync<int>(Import, new[] { new { name = "X" } }));
        await using var editor = await SaasPage.OpenAsync(saas, "editor");
        Assert.Equal(400, await editor.Page.EvaluateAsync<int>(Import, new[] { new { name = "Válida" }, new { name = " " } }));
        Assert.Equal(400, await editor.Page.EvaluateAsync<int>(Import, Enumerable.Range(0, 501).Select(i => new { name = "N" + i }).ToArray()));
        Assert.False(await editor.Page.EvaluateAsync<bool>("fetch('/api/customers').then(r => r.json()).then(c => c.some(x => x.name === 'Válida'))")); // todo o nada
    }
}
