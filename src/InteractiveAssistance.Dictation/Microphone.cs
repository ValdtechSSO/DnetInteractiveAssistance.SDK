namespace InteractiveAssistance.Dictation;

/// <summary>Propietario de una reserva. Cada grabador genera un identificador por intento.</summary>
public enum MicrophoneOwner
{
    /// <summary>Dictado del asistente.</summary>
    Assistant,
    /// <summary>Grabador independiente de la aplicación.</summary>
    Application
}

/// <summary>Arbitraje por página, local o compartido con todos los grabadores de la aplicación.</summary>
public interface IMicrophoneCoordinator
{
    /// <summary>
    /// Reserva exclusiva antes de pedir acceso al dispositivo. Devuelve null si está ocupado o no
    /// puede coordinarse. No sustituir un coordinador compartido ausente por una reserva local.
    /// </summary>
    ValueTask<IMicrophoneReservation?> TryReserveAsync(MicrophoneOwner owner, DictationId id, CancellationToken ct);
}

/// <summary>
/// Liberar solo esta reserva al cerrar sus canales y antes de subir. Dispose es idempotente.
/// La reserva es independiente del bloqueo de reproducción durante transcripción y revisión.
/// </summary>
public interface IMicrophoneReservation : IDisposable
{
    /// <summary>Grabador que obtuvo la reserva.</summary>
    MicrophoneOwner Owner { get; }
    /// <summary>Intento propietario. Una liberación tardía no afecta a otra reserva.</summary>
    DictationId Id { get; }
    /// <summary>Cancelar la captura y cerrar también sus canales tardíos si se pierde la exclusión.</summary>
    CancellationToken Lost { get; }
}
