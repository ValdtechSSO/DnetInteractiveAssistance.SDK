using System.Diagnostics;
using System.Text;
using InteractiveAssistance.Dictation;

namespace InteractiveAssistance.Transcription;

/// <summary>Medición local tras comprobar contenedor, pista única y códec.</summary>
public readonly record struct DictationMeasurement(TimeSpan Duration, bool HasSignal);

/// <summary>Validación independiente. Lanzar InvalidDataException ante contenido inválido o incompleto.</summary>
public interface IDictationDecoder
{
    /// <summary>Puede detener la lectura al detectar más de treinta segundos.</summary>
    Task<DictationMeasurement> MeasureAsync(DictationClip clip, CancellationToken ct);
}

/// <summary>Comprobación de WebM/Opus y MP4/AAC con ejecutables locales de confianza y tuberías privadas.</summary>
public sealed class FfmpegDictationDecoder : IDictationDecoder
{
    private readonly string ffmpeg;
    private readonly string ffprobe;

    /// <summary>Rutas absolutas configuradas en el servidor. No se crean archivos temporales.</summary>
    public FfmpegDictationDecoder(string ffmpeg, string ffprobe)
    {
        if (!Path.IsPathFullyQualified(ffmpeg) || !Path.IsPathFullyQualified(ffprobe))
            throw new ArgumentException("Expected absolute FFmpeg and FFprobe paths.");
        this.ffmpeg = ffmpeg;
        this.ffprobe = ffprobe;
    }

    /// <inheritdoc/>
    public async Task<DictationMeasurement> MeasureAsync(DictationClip clip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (clip.Audio.Length is < 16 or > TranscriptionService.MaxBytes) throw new InvalidDataException();
        bool webm = clip.Format == DictationFormat.WebMOpus;
        if (webm ? !clip.Audio.Span.StartsWith((ReadOnlySpan<byte>)[0x1a, 0x45, 0xdf, 0xa3]) ||
            clip.Audio.Span[..Math.Min(256, clip.Audio.Length)].IndexOf("webm"u8) < 0
            : clip.Format != DictationFormat.Mp4Aac || !clip.Audio.Span[4..8].SequenceEqual("ftyp"u8))
            throw new InvalidDataException();

        var format = webm ? "matroska" : "mov";
        var codec = webm ? "opus" : "aac";
        var input = $"-v error -max_alloc 16777216 -protocol_whitelist pipe -f {format} -codec_whitelist {codec}";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var streams = await RunAsync(ffprobe, $"{input} -show_entries stream=codec_type,codec_name -of csv=p=0 pipe:0",
            clip.Audio, 256, limit.Token);
        if (Encoding.ASCII.GetString(streams).Trim() != codec + ",audio") throw new InvalidDataException();

        // Medir muestras decodificadas en vez de confiar en la duración declarada o en las marcas temporales.
        var pcm = await RunAsync(ffmpeg, $"-nostdin -xerror {input} -i pipe:0 -map 0:a:0 -ac 1 -ar 16000 " +
            "-af asetpts=N/SR/TB -t 30.1 -f s16le pipe:1", clip.Audio, 970000, limit.Token);
        if (pcm.Length == 0 || pcm.Length % 2 != 0) throw new InvalidDataException();
        bool signal = false;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            if ((short)(pcm[i] | pcm[i + 1] << 8) is < -32 or > 32) { signal = true; break; }
        }
        var duration = TimeSpan.FromSeconds(pcm.Length / 32000d);
        Array.Clear(pcm);
        return new(duration, signal);
    }

    private static async Task<byte[]> RunAsync(string path, string arguments, ReadOnlyMemory<byte> input,
        int capacity, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new(path, arguments)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        process.Start();
        try
        {
            var errors = DrainErrorsAsync();
            var output = new byte[capacity];
            var read = process.StandardOutput.BaseStream.ReadAtLeastAsync(output, capacity, false, ct);
            // FFprobe puede terminar de identificar las pistas antes de consumir el archivo.
            var write = WriteAsync();
            int size = await read;
            if (size == capacity) throw new InvalidDataException();
            await write;
            await process.WaitForExitAsync(ct);
            if (await errors || process.ExitCode != 0) throw new InvalidDataException();
            return output[..size];

            async Task<bool> DrainErrorsAsync()
            {
                var pipe = process.StandardError.BaseStream;
                bool any = await pipe.ReadAsync(new byte[1], ct) != 0;
                await pipe.CopyToAsync(Stream.Null, ct);
                return any;
            }

            async Task WriteAsync()
            {
                using var pipe = process.StandardInput.BaseStream;
                try { await pipe.WriteAsync(input, ct); }
                catch (IOException) when (!ct.IsCancellationRequested) { }
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
