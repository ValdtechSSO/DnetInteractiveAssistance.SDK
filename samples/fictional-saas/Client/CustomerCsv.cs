using System.Text;

namespace FictionalSaas.Client;

/// <summary>Contenido de un archivo de clientes. No sale del navegador hasta que el usuario confirma la importación.</summary>
/// <param name="Valid">Filas que se pueden importar.</param>
/// <param name="Errors">Filas que no, con su número en el archivo.</param>
/// <param name="Problem">Motivo por el que el archivo entero no sirve.</param>
public sealed record CustomerCsv(IReadOnlyList<Customer> Valid, IReadOnlyList<string> Errors, string? Problem = null)
{
    public const int MaxRows = 500;
    public const int MaxBytes = 1024 * 1024;
    // Los mismos textos aparecen en la pantalla y en la ayuda.
    public const string FormatHelp = "El archivo debe ser CSV: en Excel, «Guardar como» y «CSV UTF-8». La primera fila lleva los títulos «Nombre» y, si quieres, «Correo». Admite hasta 500 clientes.";
    public const string ErrorsHelp = "Cada fila necesita un nombre, y el correo, si está, debe llevar una @. Las filas con error se muestran con su número y no se importan: corrígelas en el archivo y vuelve a elegirlo.";

    public static CustomerCsv Parse(string text)
    {
        static CustomerCsv Rejected(string problem) => new([], [], problem);
        var rows = Split(text.TrimStart('\uFEFF'));
        if (rows is null) return Rejected("El archivo tiene unas comillas sin cerrar.");
        if (rows.Count == 0) return Rejected("El archivo está vacío.");
        var titles = rows[0].Cells.Select(c => c.Trim().ToLowerInvariant()).ToList();
        var (name, email) = (titles.IndexOf("nombre"), titles.IndexOf("correo"));
        if (name < 0) return Rejected("No encuentro la columna «Nombre» en la primera fila.");
        if (rows.Count - 1 > MaxRows) return Rejected("El archivo tiene más de 500 clientes.");

        var valid = new List<Customer>();
        var errors = new List<string>();
        foreach (var (line, cells) in rows.Skip(1))
        {
            string Cell(int index) => index >= 0 && index < cells.Count ? cells[index].Trim() : "";
            if (Cell(name).Length == 0) errors.Add($"Fila {line}: falta el nombre.");
            else if (Cell(email) is { Length: > 0 } mail && !mail.Contains('@')) errors.Add($"Fila {line}: el correo no es válido.");
            else valid.Add(new Customer(Cell(name), Cell(email) is { Length: > 0 } value ? value : null));
        }
        return new(valid, errors);
    }

    /// <summary>Filas no vacías con su número. Admite punto y coma, coma o tabulador, y celdas entre comillas con saltos de línea.</summary>
    private static List<(int Line, List<string> Cells)>? Split(string text)
    {
        var first = text.AsSpan()[..(text.IndexOf('\n') is >= 0 and var end ? end : text.Length)];
        var separator = first.Contains(';') ? ';' : first.Contains('\t') ? '\t' : ',';
        var rows = new List<(int, List<string>)>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var (quoted, line) = (false, 1);
        void EndRow()
        {
            cells.Add(cell.ToString());
            cell.Clear();
            if (cells.Any(c => !string.IsNullOrWhiteSpace(c))) rows.Add((line, cells));
            cells = [];
            line++;
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == separator) { cells.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n') EndRow();
            else if (c != '\r') cell.Append(c);
        }
        if (quoted) return null;
        if (cell.Length > 0 || cells.Count > 0) EndRow();
        return rows;
    }
}
