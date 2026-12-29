using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.ProtocolFixtures;

/// <summary>Fixtures del contrato, compiladas tal cual en las pruebas .NET y en la app NetWasm.</summary>
public static class Fixtures
{
    private static string Command(string action, string rest, string sequence = "5") =>
        $$$"""{"type":"agentCommand","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":{{{sequence}}},"expectedRevision":14,"action":"{{{action}}}",{{{rest}}}"timeoutMs":8000}}""";

    private const string Target = """
        "target":{"scope":"customers.list","id":"customers.import.open"},
        """;

    private const string Element = """{"scope":"customers.list","id":"customers.import.open","label":"Importar clientes","role":"button","visible":true,"enabled":true,"operations":["highlight","activate"],"impact":"navigation"}""";

    private static string Snapshot(string elements) =>
        $$$"""{"type":"uiSnapshot","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","appVersion":"release-abc123","revision":14,"routeId":"customers.list","locale":"es-ES","activeScopes":["customers.list"],"elements":[{{{elements}}}],"capabilities":["customers.import"],"partial":false}}""";

    private const string WaitState = """{"schemaVersion":"0.7.0","sessionId":"s_demo","appVersion":"release-abc123","revision":15,"locale":"es-ES","activeScopes":["list"],"elements":[],"capabilities":[],"partial":false}""";
    private static string Question(string state) =>
        $$$"""{"type":"userMessage","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","text":"Ayuda","state":{{{state}}}}}""";
    private static string WaitResult(string state, string outcome = """ "status":"succeeded", """) =>
        $$$"""{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"observedRevision":15,{{{outcome}}}"result":{"event":"activated"},"state":{{{state}}}}}""";

    public static IReadOnlyList<(string Name, string Json)> Valid { get; } =
    [
        ("session-start", """{"type":"sessionStart","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","appId":"fictional-saas","appVersion":"release-abc123","requestedMode":"guided","locale":"es-ES"}}"""),
        ("session-ready", """{"type":"sessionReady","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","mode":"guided","commands":["highlight","explain"],"knowledgeAvailable":true}}"""),
        ("session-end", """{"type":"sessionEnd","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","error":"SESSION_EXPIRED"}}"""),
        ("user-message-unicode", """{"type":"userMessage","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","text":"¿Cómo añado un cliente? 🧭"}}"""),
        ("question-state", Question(WaitState)),
        ("snapshot", Snapshot(Element)),
        ("snapshot-instances", Snapshot(Element.Replace("\"label\"", "\"instance\":\"i1\",\"label\"") + "," + Element.Replace("\"label\"", "\"instance\":\"i2\",\"label\""))),
        ("snapshot-hidden", Snapshot(Element.Replace("\"visible\":true", "\"visible\":false,\"revealedBy\":{\"scope\":\"app.shell\",\"id\":\"menu.sales\"}"))),
        ("state-changed", """{"type":"stateChanged","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","revision":15}}"""),
        ("highlight", Command("highlight", Target + """ "payload":{"durationMs":4000}, """)),
        ("explain-no-target", Command("explain", """ "payload":{"text":"Pulsa aquí."}, """)),
        ("sequence", Command("executeSequence", Target + """ "payload":{"durationMs":600,"text":"Aquí","condition":{"activated":{"scope":"customers.list","id":"customers.import.open"}},"effectTimeoutMs":5000}, """)),
        ("wait-state", WaitResult(WaitState)),
        ("sequence-result", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"observedRevision":15,"status":"succeeded","result":{"steps":[{"action":"moveCursor","status":"succeeded"},{"action":"highlight","status":"succeeded"},{"action":"explain","status":"succeeded"},{"action":"waitForUser","status":"succeeded"}],"event":"activated"}}}"""),
        ("wait-activated", Command("waitForUser", """ "payload":{"activated":{"scope":"customers.list","id":"customers.import.open"}}, """)),
        ("wait-visible", Command("waitForUser", """ "payload":{"visible":{"scope":"app.shell","id":"menu.customers"}}, """)),
        ("navigate", Command("navigate", """ "payload":{"routeId":"customers.list"}, """)),
        ("activate", Command("activate", Target)),
        ("stop", Command("stop", "")),
        ("acknowledged", """{"type":"commandAcknowledged","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5}}"""),
        ("result-succeeded", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"status":"succeeded","observedRevision":14,"result":{"targetVisible":true}}}"""),
        ("result-stale", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"status":"rejected","observedRevision":15,"error":"STALE_STATE"}}"""),
        ("intervention", """{"type":"userIntervention","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","revision":15}}"""),
        ("pause", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":"s_demo"}}"""),
        ("resume", """{"type":"resume","body":{"schemaVersion":"0.7.0","sessionId":"s_demo"}}"""),
        ("cancel", """{"type":"cancel","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005"}}"""),
        ("protocol-error", """{"type":"protocolError","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","error":"VERSION_MISMATCH"}}"""),
        ("resync", """{"type":"resyncRequired","body":{"schemaVersion":"0.7.0","sessionId":"s_demo"}}"""),
    ];

    public static IReadOnlyList<(string Name, string Json, ErrorCode Error)> Invalid { get; } =
    [
        ("wait-state-session", WaitResult(WaitState.Replace("s_demo", "other")), ErrorCode.InvalidMessage),
        ("question-state-session", Question(WaitState.Replace("s_demo", "other")), ErrorCode.InvalidMessage),
        ("question-state-version", Question(WaitState.Replace("0.7.0", "0.6.0")), ErrorCode.InvalidMessage),
        ("question-state-partial", Question(WaitState.Replace("false", "true")), ErrorCode.InvalidMessage),
        ("question-state-extra", Question(WaitState.Replace("false", "false,\"input\":true")), ErrorCode.InvalidMessage),
        ("question-state-demo", """{"type":"sessionReady","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","mode":"demonstration","commands":[],"knowledgeAvailable":true,"stateOnQuestion":true}}""", ErrorCode.InvalidMessage),
        ("wait-state-version", WaitResult(WaitState.Replace("0.7.0", "0.5.0")), ErrorCode.InvalidMessage),
        ("wait-state-revision", WaitResult(WaitState.Replace("15", "14")), ErrorCode.InvalidMessage),
        ("wait-state-partial", WaitResult(WaitState.Replace("false", "true")), ErrorCode.InvalidMessage),
        ("wait-state-private-field", WaitResult(WaitState.Replace("false", """false,"value":"forbidden" """)), ErrorCode.InvalidMessage),
        ("wait-state-cancelled", WaitResult(WaitState, """ "status":"cancelled","error":"USER_INTERRUPTED", """), ErrorCode.InvalidMessage),
        ("sequence-no-target", Command("executeSequence", """ "payload":{"durationMs":600,"text":"Aquí","condition":{"scopeActive":"app"},"effectTimeoutMs":5000}, """), ErrorCode.InvalidMessage),
        ("sequence-nested", Command("executeSequence", Target + """ "payload":{"durationMs":600,"text":"Aquí","condition":{"scopeActive":"app"},"effectTimeoutMs":5000,"action":"invokeAction"}, """), ErrorCode.InvalidMessage),
        ("sequence-multiple-conditions", Command("executeSequence", Target + """ "payload":{"durationMs":600,"text":"Aquí","condition":{"scopeActive":"app","routeActive":"edit"},"effectTimeoutMs":5000}, """), ErrorCode.InvalidMessage),
        ("sequence-empty-text", Command("executeSequence", Target + """ "payload":{"durationMs":600,"text":" ","condition":{"scopeActive":"app"},"effectTimeoutMs":5000}, """), ErrorCode.InvalidMessage),
        ("sequence-incomplete", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"observedRevision":15,"status":"succeeded","result":{"steps":[{"action":"moveCursor","status":"succeeded"}]}}}""", ErrorCode.InvalidMessage),
        ("sequence-reordered", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c_005","sequence":5,"observedRevision":15,"status":"failed","error":"ACTION_FAILED","result":{"steps":[{"action":"explain","status":"failed"}]}}}""", ErrorCode.InvalidMessage),
        ("not-json", "{", ErrorCode.InvalidMessage),
        ("null", "null", ErrorCode.InvalidMessage),
        ("unknown-type", """{"type":"eval","body":{"schemaVersion":"0.7.0","sessionId":"s_demo"}}""", ErrorCode.InvalidMessage),
        ("extra-envelope-property", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":"s_demo"},"extra":1}""", ErrorCode.InvalidMessage),
        ("extra-body-property", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","script":"x"}}""", ErrorCode.InvalidMessage),
        ("missing-version", """{"type":"pause","body":{"sessionId":"s_demo"}}""", ErrorCode.InvalidMessage),
        ("future-version", """{"type":"pause","body":{"schemaVersion":"2.0","sessionId":"s_demo","future":true}}""", ErrorCode.VersionMismatch),
        ("missing-session", """{"type":"pause","body":{"schemaVersion":"0.7.0"}}""", ErrorCode.InvalidMessage),
        ("null-session", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":null}}""", ErrorCode.InvalidMessage),
        ("duplicate-property", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","sessionId":"s_other"}}""", ErrorCode.InvalidMessage),
        ("unknown-action", Command("eval", ""), ErrorCode.InvalidMessage),
        ("host-only-action", Command("getProductKnowledge", ""), ErrorCode.InvalidMessage),
        ("css-selector-target", Command("highlight", """ "target":{"scope":"customers.list","id":"#app > button"},"payload":{"durationMs":1}, """), ErrorCode.InvalidMessage),
        ("missing-target", Command("highlight", """ "payload":{"durationMs":1}, """), ErrorCode.InvalidMessage),
        ("unexpected-target", Command("navigate", Target + """ "payload":{"routeId":"customers.list"}, """), ErrorCode.InvalidMessage),
        ("url-route", Command("navigate", """ "payload":{"routeId":"https://example.com"}, """), ErrorCode.InvalidMessage),
        ("negative-duration", Command("highlight", Target + """ "payload":{"durationMs":-1}, """), ErrorCode.InvalidMessage),
        ("long-duration", Command("highlight", Target + """ "payload":{"durationMs":30001}, """), ErrorCode.InvalidMessage),
        ("payload-extra", Command("highlight", Target + """ "payload":{"durationMs":1,"onDone":"x"}, """), ErrorCode.InvalidMessage),
        ("payload-missing", Command("explain", ""), ErrorCode.InvalidMessage),
        ("payload-on-stop", Command("stop", """ "payload":{}, """), ErrorCode.InvalidMessage),
        ("free-fill-value", Command("fillField", Target + """ "payload":{"value":"secreto"}, """), ErrorCode.InvalidMessage),
        ("wait-two-conditions", Command("waitForUser", """ "payload":{"scopeActive":"a","routeActive":"b"}, """), ErrorCode.InvalidMessage),
        ("wait-no-condition", Command("waitForUser", """ "payload":{}, """), ErrorCode.InvalidMessage),
        ("zero-sequence", Command("stop", "", "0"), ErrorCode.InvalidMessage),
        ("enum-as-number", """{"type":"protocolError","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","error":0}}""", ErrorCode.InvalidMessage),
        ("enum-wrong-case", """{"type":"protocolError","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","error":"stale_state"}}""", ErrorCode.InvalidMessage),
        ("operational-mode", """{"type":"sessionStart","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","appId":"a","appVersion":"b","requestedMode":"assistedExecution","locale":"es"}}""", ErrorCode.InvalidMessage),
        ("success-with-error", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c","sequence":1,"status":"succeeded","observedRevision":1,"error":"TIMEOUT"}}""", ErrorCode.InvalidMessage),
        ("failure-without-error", """{"type":"commandResult","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","commandId":"c","sequence":1,"status":"failed","observedRevision":1}}""", ErrorCode.InvalidMessage),
        ("duplicate-element", Snapshot(Element + "," + Element), ErrorCode.InvalidMessage),
        ("field-value-in-snapshot", Snapshot(Element.Replace("\"label\"", "\"value\":\"x\",\"label\"")), ErrorCode.InvalidMessage),
        ("revealed-but-visible", Snapshot(Element.Replace("\"visible\":true", "\"visible\":true,\"revealedBy\":{\"scope\":\"a\",\"id\":\"b\"}")), ErrorCode.InvalidMessage),
        ("null-element", Snapshot("null"), ErrorCode.InvalidMessage),
        ("null-command-name", """{"type":"sessionReady","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","mode":"guided","commands":[null],"knowledgeAvailable":true}}""", ErrorCode.InvalidMessage),
        ("too-deep", """{"type":"pause","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","x":[[[[[[[[[[[[[[1]]]]]]]]]]]]]]}}""", ErrorCode.InvalidMessage),
        ("too-large", $$$"""{"type":"userMessage","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","text":"{{{new string('a', ProtocolLimits.MaxMessageBytes)}}}"}}""", ErrorCode.InvalidMessage),
        ("long-text", $$$"""{"type":"userMessage","body":{"schemaVersion":"0.7.0","sessionId":"s_demo","text":"{{{new string('a', ProtocolLimits.MaxTextLength + 1)}}}"}}""", ErrorCode.InvalidMessage),
    ];

    /// <summary>Una línea por fixture. Dos entornos son equivalentes si producen exactamente las mismas líneas.</summary>
    public static IEnumerable<string> Run()
    {
        foreach (var (name, json) in Valid)
            yield return SemaTrailJson.TryDeserialize(json, out var m, out var e) ? $"ok {name} {SemaTrailJson.Serialize(m)}" : $"FAIL {name} {e}";
        foreach (var (name, json, expected) in Invalid)
            yield return SemaTrailJson.TryDeserialize(json, out _, out var e) ? $"FAIL {name} accepted" : e == expected ? $"rejected {name} {e}" : $"FAIL {name} {e}";
    }
}
