using InteractiveAssistance.ProtocolFixtures;

#if EXPORT_FIXTURES
// Preserve invalid syntax and duplicate keys for the independent schema validator.
if (args is ["--export-frames"])
{
    foreach (var (name, json) in Fixtures.Valid)
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name, json, valid = true }));
    foreach (var (name, json, _) in Fixtures.Invalid)
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { name, json, valid = false }));
    return;
}
#endif

foreach (var line in Fixtures.Run()) Console.WriteLine(line);
foreach (var line in await SessionScenario.RunAsync()) Console.WriteLine("session " + line);
