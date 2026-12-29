using System.Runtime.InteropServices.JavaScript;
using Dnet.NetWasm.Components.Button;
using Dnet.NetWasm.Components.Dialog.Infrastructure.Interfaces;
using Dnet.NetWasm.Components.Dialog.Infrastructure.Models;
using Dnet.NetWasm.Components.Overlay.Infrastructure.Enums;
using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Core;
using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;

namespace FictionalSaas.Client;

internal static partial class FilePicker
{
    [JSImport("pickText", "saas.files")]
    internal static partial Task<string?> PickTextAsync(string accept, int maxBytes);
}

/// <summary>Primer paso de la importación: el usuario elige el archivo.</summary>
[AssistanceFact("customers.import.format", CustomerCsv.FormatHelp, "formato archivo", "columnas archivo", "archivo csv", "formato importación", "tipo archivo")]
public sealed class ImportDialog(Action close, Action imported) : Component
{
    private readonly Signal<string> problem = new("");
    private IDialogService dialogs = null!;

    protected override Node Build()
    {
        DnetAssistance.ProvideScope("customers.import.dialog");
        dialogs = Inject<IDialogService>();
        return Div(Class("customer-form"),
            P(CustomerCsv.FormatHelp),
            P(Id("import-problem"), Attr("role", "alert"), Text(() => problem.Value)),
            new DnetButton
            {
                OnClick = Choose, Attributes = [Id("import-choose")], ChildContent = new Slot(() => Text("Elegir archivo")),
                Assistance = new() { Id = "customers.import.choose", Label = () => "Elegir archivo" },
            });
    }

    private async void Choose()
    {
        string? text;
        try { text = await FilePicker.PickTextAsync(".csv,text/csv", CustomerCsv.MaxBytes); }
        catch (JSException) { Scheduler.Batch(() => problem.Value = "No se pudo leer el archivo. El tamaño máximo es 1 MB."); return; }
        if (text is null) return; // canceló la selección
        var file = CustomerCsv.Parse(text);
        if (file.Problem is { } reason) { Scheduler.Batch(() => problem.Value = reason); return; }
        close();
        OpenPreview(file);
    }

    private void OpenPreview(CustomerCsv file) =>
        dialogs.Open(r => new ImportPreview(file, () => r.Detach(CloseReason.Ok), imported).Render(), new DialogConfig { Title = "Vista previa de la importación", Width = "520px", Height = "auto" });
}

/// <summary>Vista previa: nada se envía al servidor hasta que el usuario pulsa «Importar».</summary>
[AssistanceFact("customers.import.errors", CustomerCsv.ErrorsHelp, "errores importación", "fila error", "filas error", "corregir error")]
public sealed class ImportPreview(CustomerCsv file, Action close, Action imported) : Component
{
    private const int Shown = 5;

    protected override Node Build()
    {
        DnetAssistance.ProvideScope("customers.import.preview");
        var api = Inject<Api>();
        var error = new Signal<string>("");

        async Task ImportAsync()
        {
            var problem = await api.ImportAsync([.. file.Valid]);
            Scheduler.Batch(() => error.Value = problem ?? "");
            if (problem is not null) return;
            close();
            imported();
        }

        return Div(Class("customer-form"),
            P(Id("import-summary"), $"{file.Valid.Count} clientes listos para importar y {file.Errors.Count} filas con error."),
            Ul(Id("import-rows"), Spread([.. file.Valid.Take(Shown).Select(c => (Content)Li(c.Email is null ? c.Name : $"{c.Name} · {c.Email}"))])),
            file.Errors.Count == 0 ? Spread() : Spread(P(CustomerCsv.ErrorsHelp), Ul(Id("import-errors"), Spread([.. file.Errors.Take(Shown).Select(e => (Content)Li(e))]))),
            P(Id("import-error"), Attr("role", "alert"), Text(() => error.Value)),
            new DnetButton
            {
                OnClick = () => _ = ImportAsync(), Attributes = file.Valid.Count == 0 ? [Id("import-confirm"), Attr("disabled", "")] : [Id("import-confirm")], ChildContent = new Slot(() => Text("Importar")),
                Assistance = new() { Id = "customers.import.confirm", Label = () => "Importar", Enabled = () => file.Valid.Count > 0 },
            });
    }
}
