using AssistanceEval;
using InteractiveAssistance.Agent.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

const string Usage = """
    assistance-eval intents [--dir evaluation] [--model] [--reps 3] [--max-calls 300] [--out <resultados.json>]
                            --model llama a un modelo de pago: exige ASSISTANCE_EVAL_REAL_AI=1 y LlmProviderConfig en las
                            variables de entorno o en --settings (por defecto, el appsettings.Development.json del ejemplo)
    assistance-eval bilingual [--dir evaluation] [--questions <archivo.json>] [--aliases <archivo.json>] [--strict]
    assistance-eval map     --map <mapa.json> [--dir evaluation]
    """;
string? Optional(string name) => Array.IndexOf(args, "--" + name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
var directory = Optional("dir") ?? "evaluation";
try
{
    switch (args.FirstOrDefault())
    {
        case "intents":
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Optional("settings") ?? "samples/fictional-saas/Server/appsettings.Development.json"), optional: true).AddEnvironmentVariables().Build();
            string? Setting(string name) => configuration[name];
            ModelCaller? model = null;
            var repetitions = int.Parse(Optional("reps") ?? "3");
            if (args.Contains("--model"))
            {
                if (Environment.GetEnvironmentVariable("ASSISTANCE_EVAL_REAL_AI") != "1") throw new ArgumentException("Set ASSISTANCE_EVAL_REAL_AI=1 to confirm the cost of calling a real model.");
                model = OpenAIModel.TryCreate(Setting, NullLoggerFactory.Instance) ?? throw new ArgumentException("Set LlmProviderConfig:ApiKey and LlmProviderConfig:InferenceModels:Intent:ModelId.");
                var calls = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "questions.v1.json"))).RootElement.GetProperty("questions").GetArrayLength() * repetitions;
                if (calls > int.Parse(Optional("max-calls") ?? "300")) throw new ArgumentException($"{calls} calls exceed --max-calls.");
            }
            return await new IntentEval(directory).RunAsync(model, Setting(OpenAIModel.ModelSetting), Setting(OpenAIModel.EffortSetting), repetitions, Optional("out"));
        }
        case "bilingual": return await BilingualEval.RunAsync(Path.Combine(directory, "bilingual.v1.json"), args.Contains("--strict"), Optional("aliases"), Optional("questions"));
        case "map": return MapEval.Run(Path.Combine(directory, "map.v1.json"), Optional("map") ?? throw new ArgumentException("Missing --map."));
        default: Console.Error.WriteLine(Usage); return 2;
    }
}
catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}
