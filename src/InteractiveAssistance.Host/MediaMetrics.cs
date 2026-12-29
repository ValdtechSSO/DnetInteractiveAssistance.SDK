using System.Diagnostics.Metrics;

namespace InteractiveAssistance.Host;

/// <summary>Resultados agregados sin dimensiones de identidad, contenido ni proveedor.</summary>
public enum MediaOutcome
{
    /// <summary>Resultado entregable.</summary>
    Success,
    /// <summary>Revocación, cancelación, duplicado o entrada no utilizable.</summary>
    Discarded,
    /// <summary>Capacidad de procesamiento agotada.</summary>
    Busy,
    /// <summary>Cuota económica insuficiente.</summary>
    Quota,
    /// <summary>Tiempo máximo superado.</summary>
    Timeout,
    /// <summary>Fallo de servicio o respuesta no válida.</summary>
    Error,
    /// <summary>Se desconoce si el envío produjo un cargo.</summary>
    Uncertain
}

/// <summary>Señales opcionales de servidor. Solo se publican categorías cerradas y cantidades agregables.</summary>
public static class MediaMetrics
{
    /// <summary>Nombre del medidor para el recolector de la aplicación.</summary>
    public const string MeterName = "InteractiveAssistance.Media";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("ia.media.duration", "s");
    private static readonly Histogram<double> Delivery = Meter.CreateHistogram<double>("ia.media.delivery", "s");
    private static readonly Counter<long> Decisions = Meter.CreateCounter<long>("ia.media.budget.operations");
    private static readonly UpDownCounter<double> Change = Meter.CreateUpDownCounter<double>("ia.media.budget.change", "USD");
    private static readonly Histogram<double> Balance = Meter.CreateHistogram<double>("ia.media.budget.remaining", "USD");
    private static readonly Counter<long> Alerts = Meter.CreateCounter<long>("ia.media.alerts");

    /// <summary>Registra duración y resultado de una operación sin incluir detalles de la petición.</summary>
    public static void Record(MediaUse use, MediaOutcome outcome, TimeSpan elapsed)
    {
        if (!Enum.IsDefined(use) || !Enum.IsDefined(outcome)) return;
        try
        {
            Duration.Record(elapsed.TotalSeconds, new("use", use.ToString()), new("outcome", outcome.ToString()));
            if (outcome is MediaOutcome.Busy or MediaOutcome.Timeout or MediaOutcome.Error or MediaOutcome.Uncertain)
                Alert(outcome.ToString());
        }
        catch (Exception) { /* Un fallo del recolector no debe cambiar la respuesta. */ }
    }

    /// <summary>Mide solo la entrega HTTPS del clip o borrador. Nunca recibe ruta, cabeceras ni cuerpo.</summary>
    public static void RecordDelivery(MediaUse use, int status, TimeSpan elapsed)
    {
        if (use is not (MediaUse.Dictation or MediaUse.Narration)) return;
        var outcome = status switch
        {
            200 => MediaOutcome.Success,
            429 => MediaOutcome.Busy,
            504 => MediaOutcome.Timeout,
            >= 500 => MediaOutcome.Error,
            _ => MediaOutcome.Discarded
        };
        try { Delivery.Record(elapsed.TotalSeconds, new("use", use.ToString()), new("outcome", outcome.ToString())); }
        catch (Exception) { /* La entrega real prevalece sobre la observación. */ }
    }

    internal static void RecordBudget(MediaUse use, MediaReservation outcome, bool confirmed, decimal delta, decimal balance)
    {
        if (!Enum.IsDefined(use)) return;
        try
        {
            KeyValuePair<string, object?> tag = new("use", use.ToString());
            Decisions.Add(1, tag, new("action", confirmed ? "settle" : "reserve"), new("outcome", outcome.ToString()));
            if (outcome == MediaReservation.Reserved)
            {
                Change.Add((double)delta, tag);
                if (!confirmed) Balance.Record((double)balance, tag);
            }
            if (outcome == MediaReservation.Exhausted || (!confirmed && outcome == MediaReservation.Reserved && balance == 0))
                Alert("Quota");
            if (confirmed && outcome == MediaReservation.Denied) Alert("Settlement");
        }
        catch (Exception) { /* La escritura ya se confirmó en disco. */ }
    }

    internal static void LedgerFailure()
    {
        try { Alert("Ledger"); }
        catch (Exception) { /* Conservar el error de almacenamiento original. */ }
    }

    private static void Alert(string reason) => Alerts.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
