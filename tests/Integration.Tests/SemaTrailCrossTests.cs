using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using InteractiveAssistance.Core;

namespace Integration.Tests;

public class SemaTrailCrossTests
{
    private sealed class ConsumerFactAttribute : FactAttribute
    {
        public ConsumerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("SEMATRAIL_TS_CLIENT") is not { Length: > 0 })
                Skip = "Opt-in TypeScript fixture. Run tests/run-sematrail-host.sh.";
        }
    }

    [ConsumerFact]
    public void Unmodified_TypeScript_consumer_over_WSS() => UiThread.Run(async () =>
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        await using var f = new SemaTrailFixture(certificate: cert);
        await f.StartAsync();
        await using var a = await f.ConnectAsync(f.A);
        await using var b = await f.ConnectAsync(f.B);
        var pem = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(pem, cert.ExportCertificatePem());
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(Environment.GetEnvironmentVariable("SEMATRAIL_TS_CLIENT")!);
            start.ArgumentList.Add(f.Endpoint.AbsoluteUri);
            start.Environment["NODE_EXTRA_CA_CERTS"] = pem;
            start.Environment["SEMATRAIL_TOKEN"] = f.ConsumerKey;
            using var child = Process.Start(start)!;
            try
            {
                var output = child.StandardOutput.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                Action[] actions = [() => f.A.App.Click(FakeApp.Open), () => f.A.App.Type("Sintético"), () => f.A.App.Click(FakeApp.Save)];
                for (int i = 0; i < actions.Length; i++)
                {
                    while (!child.HasExited && (a.Engine.State != SessionState.WaitingForUser || f.A.App.Pointed.Count != i + 1))
                        await Task.Delay(10, deadline.Token);
                    if (child.HasExited) break;
                    actions[i]();
                }
                await child.WaitForExitAsync(deadline.Token);
                var json = await output;
                Assert.True(child.ExitCode == 0, json);
                var result = JsonNode.Parse(json)!;
                Assert.Equal("OBSERVED", result["outcome"]!.GetValue<string>());
                Assert.True(result["stopped"]!.GetValue<bool>());
                Assert.Equal([FakeApp.Open.Id, FakeApp.Name.Id, FakeApp.Save.Id], f.A.App.Pointed);
                Assert.Empty(f.B.App.Pointed);
                Assert.Equal(actions.SelectMany(_ => new[] { "moveCursor", "highlight", "explain", "waitForUser" }), f.Actions);
                if (Environment.GetEnvironmentVariable("SEMATRAIL_TRACE_DIR") is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                    await File.WriteAllTextAsync(Path.Combine(directory, "consumer.json"), json);
                }
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        finally { File.Delete(pem); }
    });
}
