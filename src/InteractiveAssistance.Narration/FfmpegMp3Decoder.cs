using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;

namespace InteractiveAssistance.Narration;

/// <summary>Decodificador opcional del generador. Requiere la ruta absoluta de un ejecutable FFmpeg de confianza.</summary>
public sealed class FfmpegMp3Decoder : IClipDecoder
{
    private readonly string executable;

    /// <summary>No busca el ejecutable en PATH ni interpreta opciones del proveedor.</summary>
    public FfmpegMp3Decoder(string executable)
    {
        if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("Expected an absolute FFmpeg path.", nameof(executable));
        this.executable = executable;
    }

    /// <inheritdoc/>
    public async Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckFrames(audio.AsSpan());
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        using var process = new Process
        {
            StartInfo = new(executable, "-nostdin -loglevel error -xerror -protocol_whitelist pipe -f mp3 -i pipe:0 -map 0:a:0 -c:a pcm_s16le -f framecrc pipe:1")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        process.Start();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.StandardInput.BaseStream.WriteAsync(audio.AsMemory(), token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var report = await output.ConfigureAwait(false);
            if ((await errors.ConfigureAwait(false)).Length != 0 || process.ExitCode != 0)
                throw new InvalidDataException("MP3 decoding failed.");
            return Measure(report);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    // FFmpeg puede completar con silencio el último paquete truncado. Exigir tramas Layer III enteras,
    // con tasa variable o fija, y admitir una cabecera ID3v2 sin interpretar sus metadatos.
    private static void CheckFrames(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("ID3"u8))
        {
            if (data.Length < 10 || data[6..10].ContainsAnyInRange((byte)128, byte.MaxValue))
                throw new InvalidDataException("Invalid ID3 header.");
            int size = 10 + (data[6] << 21) + (data[7] << 14) + (data[8] << 7) + data[9];
            if (size >= data.Length) throw new InvalidDataException("Missing MP3 frames.");
            data = data[size..];
        }

        ReadOnlySpan<int> mpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> mpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        int sampleRate = 0;
        do
        {
            if (!BinaryPrimitives.TryReadUInt32BigEndian(data, out var header) || (header & 0xffe60000) != 0xffe20000)
                throw new InvalidDataException("Expected MPEG Layer III.");
            int version = (int)(header >> 19 & 3), bitrate = (int)(header >> 12 & 15), rate = (int)(header >> 10 & 3);
            if (version == 1 || bitrate is 0 or 15 || rate == 3) throw new InvalidDataException("Invalid MP3 parameters.");
            int hz = rates[rate] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            if (sampleRate != 0 && sampleRate != hz) throw new InvalidDataException("Variable sample rate.");
            sampleRate = hz;
            int length = (version == 3 ? 144000 * mpeg1[bitrate] : 72000 * mpeg2[bitrate]) / hz + (int)(header >> 9 & 1);
            if (data.Length < length) throw new InvalidDataException("Incomplete MP3 frame.");
            data = data[length..];
        } while (!data.IsEmpty);
    }

    private static DecodedClip Measure(string report)
    {
        // framecrc informa del PCM decodificado sin transferir las muestras al proceso del SDK.
        int rate = 0;
        long samples = 0;
        foreach (var line in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("#sample_rate 0:", StringComparison.Ordinal))
                rate = int.Parse(line.AsSpan(line.IndexOf(':') + 1), CultureInfo.InvariantCulture);
            else if (!line.StartsWith('#'))
            {
                var fields = line.Split(',');
                if (fields.Length < 5 || !int.TryParse(fields[3], CultureInfo.InvariantCulture, out int count) || count <= 0)
                    throw new InvalidDataException("Invalid decoded frame.");
                samples += count;
            }
        }
        if (rate <= 0 || samples == 0) throw new InvalidDataException("No decoded audio.");
        return new("audio/mpeg", rate, TimeSpan.FromSeconds((double)samples / rate));
    }
}
