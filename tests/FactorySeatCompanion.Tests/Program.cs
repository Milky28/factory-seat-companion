using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FactorySeatCompanion.Core;
using FactorySeatCompanion.SimHub;

// Dependency-free executable test runner. A failing assertion yields a nonzero exit code.
var tests = new List<(string Name, Func<Task> Run)>();
var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
var now = DateTimeOffset.Parse("2026-10-09T12:00:00Z");
var options = new CompanionOptions
{
    SafeSetupStates = ["SYNTHETIC_SETUP_ONLY"], RequestTimeoutSeconds = 2,
    LayoutMappings = [new("BahrainWEC_2023", "BAHRAINWEC_ENDCE", "layoutEndurance"),
        new("BahrainWEC_2023", "BAHRAINWEC_OUTER", "layoutOuter")]
};
string Fixture(string name) => File.ReadAllText(Path.Combine(fixtures, name));
var briefingJson = Fixture("briefing.json");
var sessions = Fixture("lmu/sessions.json");
var durations = Fixture("lmu/durations.json");
var setup = Fixture("lmu/setup.json");
var navigation = Fixture("lmu/navigation.setup.synthetic.json");
var replay = Fixture("lmu/navigation.replay.synthetic.json");
Func<bool> running = () => true;
var briefing = FactorySeatBriefingReader.Parse(briefingJson, running);
var live = LmuJsonParser.Parse(sessions, durations, setup, now);
var validator = new SettingsValidator(options);

void Test(string name, Action action) => tests.Add((name, () => { action(); return Task.CompletedTask; }));
void AsyncTest(string name, Func<Task> action) => tests.Add((name, action));
void Assert(bool value, string message = "Assertion failed") { if (!value) throw new Exception(message); }
void Status(ValidationReport report, string id, CheckStatus expected) =>
    Assert(report.Checks.Single(c => c.Id == id).Status == expected, $"{id}: expected {expected}");
ValidationReport Report(LmuSnapshot? snapshot = null, RoundRequirement? requirement = null) =>
    validator.Validate(requirement is null ? briefing : briefing with { Briefing = requirement }, snapshot ?? live, now);
string Change(string json, Action<JsonNode> update)
{
    var node = JsonNode.Parse(json)!; update(node); return node.ToJsonString();
}

Test("Complete synthetic setup is ready", () => Assert(Report().ReadyToRace));
Test("Duration comes from RACE lengthTime, never percentage", () =>
{
    Assert(live.RaceMinutes == 360);
    var parsed = LmuJsonParser.Parse(sessions, "{}", setup, now);
    Assert(parsed.RaceMinutes is null);
});
Test("Duration is unknown unless the finish criteria is Time", () =>
{
    // Live LMU: "% Track Time" at 10% showed 2h24 in the menu while RACE lengthTime was 48.
    var percent = Change(sessions, n => n["SESSSET_Finish_Criteria"]!["stringValue"] = "% Track Time");
    var race = "{\"scheduledSessions\":[{\"name\":\"RACE\",\"lengthTime\":48}]}";
    var parsed = LmuJsonParser.Parse(percent, race, setup, now);
    Assert(parsed.RaceMinutes is null);
    var missing = Change(sessions, n => n.AsObject().Remove("SESSSET_Finish_Criteria"));
    Assert(LmuJsonParser.Parse(missing, durations, setup, now).RaceMinutes is null);
    var timed = Change(sessions, n => n["SESSSET_Finish_Criteria"]!["stringValue"] = " time ");
    Assert(LmuJsonParser.Parse(timed, durations, setup, now).RaceMinutes == 360);
});
Test("12/24-hour start-time normalization", () =>
{
    Assert(Normalization.Time("11:15 AM") == "11:15");
    Assert(Normalization.Time("12:00 AM") == "00:00");
    Assert(Normalization.Time("12:00 PM") == "12:00");
    Assert(Normalization.Time("1:05 PM") == "13:05");
    Assert(Normalization.Time("25:15") is null);
    Assert(Normalization.Time("Default ( 11:00 AM )") == "11:00");
    Assert(Normalization.Time("default (1:05 PM)") == "13:05");
    Assert(Normalization.Time("Default") is null && Normalization.Time("Default ( noon )") is null);
});
Test("Numeric labels normalize without interpreting percent/enum", () =>
{
    Assert(Normalization.Multiplier("Realistic") == 1);
    Assert(Normalization.Multiplier("Normal") == 1);
    Assert(Normalization.Multiplier("x 2") == 2);
    Assert(Normalization.Multiplier("2×") == 2);
    Assert(Normalization.Multiplier("Off") == 0);
    Assert(Normalization.Multiplier("100%") is null);
    Assert(Normalization.Number("NaN") is null);
    Assert(Normalization.Number("Infinity") is null);
    Assert(Normalization.Number("-1") is null);
});
Test("currentValue alone remains unknown", () =>
{
    var json = Change(sessions, n => n["SESSSET_Fuel_Usage"]!.AsObject().Remove("stringValue"));
    Status(Report(LmuJsonParser.Parse(json, durations, setup, now)), "fuel", CheckStatus.Unknown);
});
Test("Race duration compares in Time mode, otherwise is a manual check", () =>
{
    Assert(live.FinishCriteria == "Time");
    var wrong = Report(live with { RaceMinutes = 30 }).Checks.Single(c => c.Id == "duration");
    Assert(wrong.Status == CheckStatus.Mismatch && wrong.Hint == "Set Race Time to 6 hrs 0 mins", wrong.Hint ?? "(none)");
    // "% Track Time" (or no criteria): minute-only changes never reach the API, so the driver checks it.
    foreach (var snapshot in new[] { live with { FinishCriteria = "% Track Time", RaceMinutes = null }, live with { FinishCriteria = null } })
    {
        var report = Report(snapshot);
        var duration = report.Checks.Single(c => c.Id == "duration");
        Assert(report.ReadyToRace && duration.Status == CheckStatus.Manual && duration.Current == "Set in menu");
        Assert(duration.Required == "360" && duration.Hint == "Set Race Time to 6 hrs 0 mins (change it once and back so LMU confirms it)",
            duration.Hint ?? "(none)");
        Assert(SettingCheck.DisplayStatus(duration.Status) == "Check");
    }
    var noLength = Report(live with { FinishCriteria = "% Track Time" }, briefing.Briefing! with { RaceMinutes = null });
    Status(noLength, "duration", CheckStatus.Unknown);
    Status(Report(live with { FinishCriteria = "% Track Time", ObservedAt = now.AddMinutes(-1) }), "duration", CheckStatus.Unknown);
});
Test("Missing requirements cannot default to matching", () =>
{
    var r = Report(requirement: briefing.Briefing! with { RaceMinutes = null, FuelMultiplier = null, Car = null });
    Assert(!r.ReadyToRace);
    Status(r, "duration", CheckStatus.Unknown); Status(r, "fuel", CheckStatus.Unknown); Status(r, "carModel", CheckStatus.Unknown);
});
Test("Numeric tolerance and invalid values", () =>
{
    Status(Report(live with { FuelMultiplier = 1.0005 }), "fuel", CheckStatus.Match);
    Status(Report(live with { FuelMultiplier = 1.01 }), "fuel", CheckStatus.Mismatch);
    Status(Report(live with { FuelMultiplier = double.NaN }), "fuel", CheckStatus.Unknown);
    Status(Report(live with { TimeScale = 0 }), "timeScale", CheckStatus.Unknown);
    Status(Report(live with { RaceMinutes = 0 }), "duration", CheckStatus.Unknown);
});

var missing = new (string Id, LmuSnapshot Snapshot)[]
{
    ("circuit", live with { TrackFolder = null }), ("layout", live with { SceneDescription = null }),
    ("carModel", live with { CarFolder = null }), ("carClass", live with { Classes = null }),
    ("carNumber", live with { Number = null }), ("team", live with { Team = null }),
    ("duration", live with { RaceMinutes = null }), ("fuel", live with { FuelMultiplier = null }),
    ("tyres", live with { TireMultiplier = null }), ("timeScale", live with { TimeScale = null }),
    ("startTime", live with { StartTime = null })
};
foreach (var item in missing) Test($"Missing live {item.Id} blocks readiness", () =>
{
    var r = Report(item.Snapshot); Assert(!r.ReadyToRace); Status(r, item.Id, CheckStatus.Unknown);
});
var mismatches = new (string Id, LmuSnapshot Snapshot)[]
{
    ("circuit", live with { TrackFolder = "Spa_2023" }),
    ("layout", live with { SceneDescription = "BAHRAINWEC_OUTER" }),
    ("carModel", live with { CarFolder = "BMW_M_Hybrid_V8_2023" }),
    ("carClass", live with { Classes = ["Hyper", "WEC2024"] }),
    ("carNumber", live with { Number = "32" }), ("team", live with { Team = "Other team" }),
    ("duration", live with { RaceMinutes = 100 }), ("fuel", live with { FuelMultiplier = 2 }),
    ("tyres", live with { TireMultiplier = 1 }), ("timeScale", live with { TimeScale = 1 }),
    ("startTime", live with { StartTime = "13:15" })
};
foreach (var item in mismatches) Test($"Mismatch {item.Id} blocks readiness", () =>
{
    var r = Report(item.Snapshot); Assert(!r.ReadyToRace); Status(r, item.Id, CheckStatus.Mismatch);
});

Test("Unknown/duplicate layout mapping is never inferred from name", () =>
{
    Status(Report(live with { SceneDescription = "BAHRAIN_NEW_LAYOUT" }), "layout", CheckStatus.Unknown);
    var v = new SettingsValidator(options with { LayoutMappings = options.LayoutMappings.Concat(options.LayoutMappings).ToArray() });
    Status(v.Validate(briefing, live, now), "layout", CheckStatus.Unknown);
});
Test("Vehicle folder extracted from installed path, not manufacturer", () =>
{
    Assert(live.CarFolder == "BMW_M4_LMGT3_2023");
    Assert(Normalization.VehicleFolder("Installed/Vehicles/BMW_M4_LMGT3_2023/1.0/file.veh") == live.CarFolder);
    Assert(Normalization.VehicleFolder("BMW/file.veh") is null);
    Assert(Normalization.VehicleFolder("Installed/Vehicles/../file.veh") is null);
});
Test("Locked number compares exactly", () =>
{
    Status(Report(live with { Number = "#31" }), "carNumber", CheckStatus.Match);
    Status(Report(live with { Number = "46" }), "carNumber", CheckStatus.Mismatch);
});
Test("Null number and team mean any livery", () =>
{
    var b = briefing.Briefing! with { Car = briefing.Briefing!.Car! with { Number = null, AnyNumber = true, Team = null } };
    var r = Report(live with { Number = null, Team = null }, b);
    Assert(r.ReadyToRace); Status(r, "carNumber", CheckStatus.NotApplicable); Status(r, "team", CheckStatus.NotApplicable);
});
Test("Missing number field remains unknown", () =>
{
    var b = briefing.Briefing! with { Car = briefing.Briefing!.Car! with { Number = null, AnyNumber = null } };
    Status(Report(requirement: b), "carNumber", CheckStatus.Unknown);
    var json = Change(briefingJson, n => n["round"]!["car"]!.AsObject().Remove("number"));
    Assert(FactorySeatBriefingReader.Parse(json, running).Briefing!.Car!.AnyNumber is null);
});
Test("Custom team cannot be proved by matching team name", () =>
{
    var b = briefing.Briefing! with { Car = briefing.Briefing!.Car! with { Number = null, CustomTeam = true } };
    var r = Report(requirement: b); Status(r, "customTeam", CheckStatus.NotApplicable);
    Assert(r.Checks.Single(c => c.Id == "customTeam").Current == "Not checkable");
    // A briefing that doesn't say whether the team is custom still blocks readiness.
    var unknown = Report(requirement: b with { Car = b.Car! with { CustomTeam = null } });
    Assert(!unknown.ReadyToRace); Status(unknown, "customTeam", CheckStatus.Unknown);
});
Test("Guest drive uses effective round car", () =>
{
    var b = briefing.Briefing! with { Car = briefing.Briefing!.Car! with { Folder = "Ferrari_499P_2023", Class = "Hyper" } };
    Status(Report(requirement: b), "carModel", CheckStatus.Mismatch);
    Status(Report(live with { CarFolder = "Ferrari_499P_2023", Classes = ["Hyper"] }, b), "carModel", CheckStatus.Match);
});
Test("Null start time means LMU default; missing stays unknown", () =>
{
    Status(Report(requirement: briefing.Briefing! with { StartTime = null, StartTimeDefault = null }), "startTime", CheckStatus.Unknown);
    var json = Change(briefingJson, n => n["round"]!["settings"]!["startTime"] = null);
    var parsed = FactorySeatBriefingReader.Parse(json, running);
    Assert(parsed.Briefing!.StartTimeDefault == true);
    Status(validator.Validate(parsed, live, now), "startTime", CheckStatus.NotApplicable);
});
Test("Factory Seat example briefing parses", () =>
{
    var parsed = FactorySeatBriefingReader.Parse(Fixture("briefing.spec-example.json"), running);
    var r = parsed.Briefing!;
    Assert(parsed.Status == SourceStatus.Available, parsed.Diagnostic);
    Assert(r.CareerName == "Road to Hypercar" && r.EventName == "Qatar 1812 km" && r.RoundNumber == 1 && r.RoundCount == 8);
    Assert(r.TrackFolder == "Qatar_2024" && r.LayoutFile == "layoutQatar" && r.Guest == false);
    Assert(r.RaceMinutes == 30 && r.FuelMultiplier == 3 && r.TireMultiplier == 3 && r.TimeScale == 20);
    Assert(r.StartTime == "11:00" && r.StartTimeDefault == false);
    Assert(r.Car!.Folder == "Ford_Mustang_GT3_2024" && r.Car.Class == "GT3");
    Assert(r.Car.AnyNumber == true && r.Car.Number is null && r.Car.Team is null && r.Car.CustomTeam == false);
});
Test("Unknown fields are ignored", () =>
{
    var json = Change(briefingJson, n => { n["futureField"] = 1; n["round"]!["car"]!["futureCarField"] = "x"; });
    Assert(FactorySeatBriefingReader.Parse(json, running).Status == SourceStatus.Available);
});
Test("Closed career is shown but never verified", () =>
{
    bool probed = false;
    var closed = FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["open"] = false), () => probed = true);
    Assert(closed.Status == SourceStatus.Stale && closed.Briefing!.RoundNumber == 3 && !probed);
    Assert(validator.Validate(closed, live, now).Checks.All(c => c.Status == CheckStatus.Unknown));
});
Test("Open flag left by a crash is stale when Factory Seat is not running", () =>
{
    var crashed = FactorySeatBriefingReader.Parse(briefingJson, () => false);
    Assert(crashed.Status == SourceStatus.Stale && crashed.Diagnostic.Contains("not running"));
    Assert(!validator.Validate(crashed, live, now).ReadyToRace);
});
Test("No round between seasons", () =>
{
    var parsed = FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["round"] = null), running);
    Assert(parsed.Status == SourceStatus.Unavailable && parsed.Briefing is null);
});
Test("Invalid briefings are rejected", () =>
{
    foreach (var json in new[] { "{}", "{", Change(briefingJson, n => n["version"] = 2),
        Change(briefingJson, n => n["format"] = "factory-seat-companion-provisional"),
        Change(briefingJson, n => n.AsObject().Remove("version")), Change(briefingJson, n => n.AsObject().Remove("open")),
        Change(briefingJson, n => n["open"] = "true"),
        Change(briefingJson, n => n["round"]!["state"] = "Completed"), Change(briefingJson, n => n["round"]!["state"] = "Skipped") })
        Assert(FactorySeatBriefingReader.Parse(json, running).Status == SourceStatus.Invalid, json);
    Assert(FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["version"] = 2), running).Diagnostic.Contains("update the companion"));
});
Test("Upcoming round is accepted", () =>
    Assert(FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["round"]!["state"] = "Upcoming"), running).Status == SourceStatus.Available));
Test("Unknown car folder blocks readiness", () =>
{
    var parsed = FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["round"]!["car"]!["folder"] = null), running);
    var r = validator.Validate(parsed, live, now);
    Assert(!r.ReadyToRace); Status(r, "carModel", CheckStatus.Unknown);
});
Test("Empty team is not compared", () =>
{
    var parsed = FactorySeatBriefingReader.Parse(Change(briefingJson, n => n["round"]!["car"]!["team"] = ""), running);
    Status(validator.Validate(parsed, live with { Team = "Other team" }, now), "team", CheckStatus.NotApplicable);
});
Test("Missing header metadata blocks readiness", () => Assert(!Report(requirement: briefing.Briefing! with { RoundNumber = null }).ReadyToRace));
Test("Stale observation clears matches", () => Assert(!Report(live with { ObservedAt = now.AddMinutes(-1) }).ReadyToRace));
Test("Endpoint failure clears only affected observations", () =>
{
    var r = Report(LmuJsonParser.Parse("{", durations, setup, now));
    // Without the sessions endpoint the finish criteria is unknown, so duration becomes a manual check.
    Status(r, "fuel", CheckStatus.Unknown); Status(r, "duration", CheckStatus.Manual); Status(r, "carModel", CheckStatus.Match);
    Assert(!r.ReadyToRace);
});
Test("Duplicate RACE sessions are ambiguous", () =>
{
    var json = "{\"scheduledSessions\":[{\"name\":\"RACE\",\"lengthTime\":360},{\"name\":\"RACE\",\"lengthTime\":360}]}";
    Assert(LmuJsonParser.Parse(sessions, json, setup, now).RaceMinutes is null);
});
Test("Duplicate JSON properties are rejected", () =>
{
    Assert(LmuJsonParser.Parse(sessions, durations, "{\"selectedCar\":{},\"selectedCar\":{}}", now).CarFolder is null);
    Assert(FactorySeatBriefingReader.Parse(briefingJson.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"),
        running).Status == SourceStatus.Invalid);
});
Test("Wrapped setting records accepted only when unique", () =>
{
    var wrapped = "{\"settings\":[{\"name\":\"SESSSET_Fuel_Usage\",\"stringValue\":\"Realistic\"}]}";
    Assert(LmuJsonParser.Parse(wrapped, durations, setup, now).FuelMultiplier == 1);
    Assert(LmuJsonParser.Parse("{\"a\":" + sessions + ",\"b\":" + sessions + "}", durations, setup, now).FuelMultiplier is null);
});
Test("Unknown navigation denied by default", () =>
{
    Assert(!NavigationPolicy.Evaluate(navigation, new CompanionOptions()).Safe);
    Assert(!NavigationPolicy.Evaluate("{}", options).Safe);
    Assert(!NavigationPolicy.Evaluate("{", options).Safe);
    Assert(!NavigationPolicy.Evaluate(null, options).Safe);
    Assert(NavigationPolicy.Evaluate(navigation, options).Safe);
});
Test("Replay/loading incl string-encoded loadingData denied", () =>
{
    Assert(!NavigationPolicy.Evaluate(replay, options).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(navigation, n => n["isLoading"] = true), options).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(navigation, n => n["loadingStatus"]!["loadingData"] = "not JSON"), options).Safe);
});
Test("Embedded explicit false replay flags do not trigger a replay", () =>
{
    var json = Change(navigation, n => n["loadingStatus"]!["loadingData"] = "{\"isReplay\":false,\"isLoading\":false}");
    Assert(NavigationPolicy.Evaluate(json, options).Safe);
});
Test("Unrecognized readable labels are diagnosed, not guessed", () =>
{
    var json = Change(sessions, n => n["SESSSET_Fuel_Usage"]!["stringValue"] = "Enum value 3");
    var parsed = LmuJsonParser.Parse(json, durations, setup, now);
    Assert(parsed.FuelMultiplier is null);
    Assert(parsed.Diagnostics.Any(d => d.Contains("unsupported readable value")));
});
Test("Live navigation shape: object state and loadingStatus.loading", () =>
{
    var liveNav = Fixture("lmu/navigation.live-shape.synthetic.json");
    var gameState = options with { NavigationStatePointer = "/state/gameState", SafeSetupStates = ["GSTATE_SETUP"] };
    var objectPointer = NavigationPolicy.Evaluate(liveNav, options with { NavigationStatePointer = "/state", SafeSetupStates = ["GSTATE_SETUP"] });
    Assert(!objectPointer.Safe && objectPointer.Diagnostic.Contains("single value"));
    Assert(!NavigationPolicy.Evaluate(liveNav, new CompanionOptions { NavigationStatePointer = "/state/gameState" }).Safe);
    Assert(NavigationPolicy.Evaluate(liveNav, gameState).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(liveNav, n => n["loadingStatus"]!["loading"] = true), gameState).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(liveNav, n => n["loadingStatus"]!["loading"] = 1), gameState).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(liveNav, n => n["state"]!["gameState"] = "GSTATE_DYN"), gameState).Safe);
});
Test("Screen comes from live navigation values", () =>
{
    // Values captured on 2026-10-10; the main menu and race setup are both GSTATE_SETUP / NAV_MAIN_MENU.
    var liveNav = Fixture("lmu/navigation.live-shape.synthetic.json");
    string Nav(string game, string navigationState, bool loading = false) => Change(liveNav, n =>
    {
        n["state"]!["gameState"] = game; n["state"]!["navigationState"] = navigationState; n["loadingStatus"]!["loading"] = loading;
    });
    Assert(LmuScreenClassifier.Classify(liveNav) == LmuScreen.Menu);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_SETUP", "NAV_MAIN_MENU", loading: true)) == LmuScreen.Loading);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_INIT", "NAV_EVENT")) == LmuScreen.Loading);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_RESTART", "NAV_EVENT")) == LmuScreen.Loading);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_DYN", "NAV_EVENT")) == LmuScreen.InSession);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_DYN", "NAV_REALTIME")) == LmuScreen.InSession);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_POST", "NAV_MAIN_MENU")) == LmuScreen.InSession);
    Assert(LmuScreenClassifier.Classify(Nav("GSTATE_SOMETHING", "NAV_ELSEWHERE")) == LmuScreen.Unknown);
    Assert(LmuScreenClassifier.Classify(null) == LmuScreen.Unknown);
    Assert(LmuScreenClassifier.Classify("not JSON") == LmuScreen.Unknown);
    Assert(LmuScreenClassifier.Classify(navigation) == LmuScreen.Unknown);
});
Test("JSON-pointer nested state supported", () =>
    Assert(NavigationPolicy.Evaluate("{\"navigation\":{\"route\":\"SYNTHETIC_SETUP_ONLY\"}}", options with { NavigationStatePointer = "/navigation/route" }).Safe));
Test("Polling configuration rejects unsafe bounds", () =>
{
    foreach (var o in new[] { options with { PollSeconds = 0 }, options with { RequestTimeoutSeconds = 0 },
        options with { SnapshotMaxAgeSeconds = double.NaN }, options with { SafeSetupStates = ["Replay"] } })
    {
        try { o.Validate(); throw new Exception("Should reject config"); } catch (InvalidDataException) { }
    }
});

AsyncTest("File refresh, partial write, deletion, and recovery", async () =>
{
    var directory = Path.Combine(Path.GetTempPath(), "FactorySeatTests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "briefing.json");
    try
    {
        var reader = new FactorySeatBriefingReader(path, running);
        Assert((await reader.ReadAsync(now)).Status == SourceStatus.Unavailable);
        await File.WriteAllTextAsync(path, briefingJson);
        Assert((await reader.ReadAsync(now)).Briefing!.RoundNumber == 3);
        await File.WriteAllTextAsync(path, Change(briefingJson, n => n["round"]!["number"] = 4));
        Assert((await reader.ReadAsync(now)).Briefing!.RoundNumber == 4);
        await File.WriteAllTextAsync(path, "{");
        Assert((await reader.ReadAsync(now)).Briefing is null);
        await File.WriteAllTextAsync(path, briefingJson);
        Assert((await reader.ReadAsync(now)).Status == SourceStatus.Available);
        File.Delete(path);
        Assert((await reader.ReadAsync(now)).Briefing is null);
    }
    finally { if (File.Exists(path)) File.Delete(path); Directory.Delete(directory); }
});

HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
HttpResponseMessage Endpoint(HttpRequestMessage request, string nav) => Response(request.RequestUri!.AbsolutePath switch
{
    "/navigation/state" => nav,
    "/rest/sessions/" => sessions,
    "/rest/sessions/GetSessionsInfoForEvent" => durations,
    "/rest/garage/UIScreen/SessionSetup" => setup,
    _ => throw new Exception("Unexpected endpoint")
});
AsyncTest("Live transport issues only loopback GETs", async () =>
{
    using var handler = new FakeHandler((request, _) => Task.FromResult(Endpoint(request, navigation)));
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.CarFolder == live.CarFolder && parsed.RaceMinutes == 360, string.Join("; ", parsed.Diagnostics));
    Assert(handler.Requests.Count == 6, $"Expected 6 requests, got {handler.Requests.Count}.");
    Assert(handler.Requests.All(r => r.Method == HttpMethod.Get && r.Uri.Host == "127.0.0.1" && r.Uri.Port == 6397));
});
AsyncTest("Replay never requests garage/settings", async () =>
{
    using var handler = new FakeHandler((r, _) => Task.FromResult(Endpoint(r, replay)));
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.Status == SourceStatus.UnsafeState && handler.Requests.Count == 1);
});
AsyncTest("Navigation inspection works without allowlist and makes only one GET", async () =>
{
    using var handler = new FakeHandler((r, _) => Task.FromResult(Endpoint(r, replay)));
    using var http = new HttpClient(handler);
    Assert(await new LmuApiClient(http, new CompanionOptions()).InspectNavigationAsync() == replay);
    Assert(handler.Requests.Count == 1 && handler.Requests[0].Uri.AbsolutePath == "/navigation/state");
});
AsyncTest("State transition before garage suppresses endpoint", async () =>
{
    int navReads = 0;
    using var handler = new FakeHandler((r, _) =>
    {
        var nav = r.RequestUri!.AbsolutePath == "/navigation/state" && ++navReads > 1 ? replay : navigation;
        return Task.FromResult(Endpoint(r, nav));
    });
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.Status == SourceStatus.UnsafeState);
    Assert(handler.Requests.All(r => !r.Uri.AbsolutePath.Contains("garage")));
});
AsyncTest("State transition after garage discards complete setup", async () =>
{
    int navReads = 0;
    using var handler = new FakeHandler((r, _) => Task.FromResult(Endpoint(r,
        r.RequestUri!.AbsolutePath == "/navigation/state" && ++navReads > 2 ? replay : navigation)));
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.Status == SourceStatus.UnsafeState && parsed.CarFolder is null);
});
AsyncTest("Timeout and connection recovery do not reuse values", async () =>
{
    bool offline = true;
    using var handler = new FakeHandler(async (r, token) =>
    {
        if (offline) await Task.Delay(Timeout.Infinite, token);
        return Endpoint(r, navigation);
    });
    using var http = new HttpClient(handler);
    var client = new LmuApiClient(http, options with { RequestTimeoutSeconds = 0.1 });
    Assert((await client.PollAsync()).Status == SourceStatus.Unavailable);
    offline = false;
    Assert((await client.PollAsync()).CarFolder == live.CarFolder);
    offline = true;
    Assert((await client.PollAsync()).CarFolder is null);
});
AsyncTest("Failed endpoint still allows independent checks", async () =>
{
    using var handler = new FakeHandler((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath == "/rest/sessions/"
        ? new HttpResponseMessage(HttpStatusCode.NotFound) : Endpoint(r, navigation)));
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.FuelMultiplier is null && parsed.RaceMinutes is null && parsed.CarFolder == live.CarFolder);
});
AsyncTest("Oversized HTTP response becomes unavailable evidence", async () =>
{
    using var handler = new FakeHandler((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath == "/rest/sessions/"
        ? Response(new string('x', 2 * 1024 * 1024 + 1)) : Endpoint(r, navigation)));
    using var http = new HttpClient(handler);
    var parsed = await new LmuApiClient(http, options).PollAsync();
    Assert(parsed.FuelMultiplier is null && parsed.CarFolder == live.CarFolder);
    Assert(parsed.Diagnostics.Any(d => d.Contains("size limit")));
});
AsyncTest("Cancellation propagates to caller", async () =>
{
    using var handler = new FakeHandler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Response("{}"); });
    using var http = new HttpClient(handler);
    using var cts = new CancellationTokenSource(); cts.Cancel();
    try { await new LmuApiClient(http, options).PollAsync(cts.Token); throw new Exception("Expected cancellation"); }
    catch (OperationCanceledException) { }
});
// SimHub plugin bridge: the CLI's --jsonl line feeds DashboardState.
var jsonl = new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false };
CompanionMessage Bridge(ValidationReport report) => JsonSerializer.Deserialize<CompanionMessage>(
    JsonSerializer.Serialize(new { mode = "Fixture", report }, jsonl), JsonDefaults.Options)!;
DashboardState Dash(ValidationReport report, double ageSeconds = 0) =>
    DashboardState.Create(Bridge(report), report.ObservedAt.AddSeconds(ageSeconds), TimeSpan.FromSeconds(10), "Running");
Test("Bridge line is single-line and round-trips rows", () =>
{
    var line = JsonSerializer.Serialize(new { mode = "Fixture", report = Report() }, jsonl);
    Assert(!line.Contains('\n'), "JSONL output must be one line");
    var state = Dash(Report());
    Assert(state.ReadyToRace && state.OverallStatus == "READY TO RACE" && state.Mode == "Fixture");
    Assert(state.Rows.Count == DashboardState.RowSlots);
    Assert(state.Rows[0].Visible && state.Rows[0].Id == "circuit" && state.Rows[0].Status == "Match");
    Assert(state.Rows.Count(r => r.Visible) == Report().Checks.Count);
    Assert(state.Headline.Contains("Round"), state.Headline);
});
Test("All optional rows fit the dashboard slots", () =>
{
    var report = Report(requirement: briefing.Briefing! with { Car = briefing.Briefing!.Car! with { CustomTeam = true }, AiStrengthStep = 3 });
    Assert(report.Checks.Any(c => c.Id == "customTeam") && report.Checks.Any(c => c.Id == "aiStrength") &&
        report.Checks.Count <= DashboardState.RowSlots, $"{report.Checks.Count} rows");
    Assert(Dash(report).Rows.Count(r => r.Visible) == report.Checks.Count);
});
Test("Dashboard mismatch is shown, not ready", () =>
{
    var state = Dash(Report(live with { FuelMultiplier = 2 }));
    Assert(!state.ReadyToRace && state.OverallStatus == "SETUP MISMATCH");
    Assert(state.Rows.Single(r => r.Id == "fuel").Status == "Mismatch");
});
Test("Mismatched rows carry a one-line fix hint in LMU's wording", () =>
{
    var report = Report(live with { FuelMultiplier = 2, TireMultiplier = 1, TimeScale = 1, StartTime = "09:00", Number = "46",
        TrackFolder = "Qatar_2024", CarFolder = "Ford_Mustang_GT3_2024" });
    string Hint(string id) => report.Checks.Single(c => c.Id == id).Hint ?? "(none)";
    Assert(Hint("fuel") == "Set Fuel Usage to Realistic", Hint("fuel"));
    Assert(Hint("tyres") == "Set Tyre Wear to X2", Hint("tyres"));
    Assert(Hint("timeScale") == "Set Time Scale to X4", Hint("timeScale"));
    Assert(Hint("startTime") == "Set Start Time to 11:15 AM", Hint("startTime"));
    Assert(Hint("carNumber") == "Select car #31", Hint("carNumber"));
    Assert(Hint("circuit") == "Select Bahrain International Circuit", Hint("circuit"));
    Assert(Hint("layout") == "Select the Endurance Circuit layout", Hint("layout"));
    Assert(Hint("carModel") == "Select the BMW M4 LMGT3", Hint("carModel"));
    Assert(report.Checks.Where(c => c.Status is not (CheckStatus.Mismatch or CheckStatus.Manual)).All(c => c.Hint is null));
    Assert(Report().Checks.All(c => c.Hint is null));
    var normal = Report(requirement: briefing.Briefing! with { TimeScale = 1, TireMultiplier = 3 });
    Assert(normal.Checks.Single(c => c.Id == "timeScale").Hint == "Set Time Scale to Normal");
    Assert(normal.Checks.Single(c => c.Id == "tyres").Hint == "Set Tyre Wear to X3");
    // Not current sources give Unknown rows, never hints.
    Assert(Report(live with { FuelMultiplier = 2, ObservedAt = now.AddMinutes(-1) }).Checks.All(c => c.Hint is null));
});
Test("Rows show briefing names, not identifiers", () =>
{
    var report = Report();
    SettingCheck Row(ValidationReport r, string id) => r.Checks.Single(c => c.Id == id);
    Assert(Row(report, "circuit").Required == "Bahrain International Circuit" && Row(report, "circuit").Current == "Bahrain International Circuit");
    Assert(Row(report, "layout").Required == "Endurance Circuit" && Row(report, "carModel").Current == "BMW M4 LMGT3");
    Assert(Row(report, "carClass").Current == "GT3", Row(report, "carClass").Current);
    // A mismatch keeps LMU's own identifier so the driver sees what is actually selected.
    var wrongCar = Report(live with { CarFolder = "Ford_Mustang_GT3_2024" });
    Assert(Row(wrongCar, "carModel").Current == "Ford_Mustang_GT3_2024");
    var noNames = Report(requirement: briefing.Briefing! with { TrackName = null });
    Assert(Row(noNames, "circuit").Required == "BahrainWEC_2023");
    // Unmapped layouts still give the identifiers needed to add a mapping.
    var unmapped = Report(live with { SceneDescription = "BAHRAIN_NEW_LAYOUT" });
    Assert(unmapped.Diagnostics.Any(d => d.Contains("trackFolder BahrainWEC_2023") && d.Contains("BAHRAIN_NEW_LAYOUT")));
    Assert(!Report().Diagnostics.Any(d => d.Contains("No layout mapping")));
});
Test("Dashboard shows NotApplicable as Any and lists fix hints", () =>
{
    var any = Dash(Report(requirement: briefing.Briefing! with { Car = briefing.Briefing!.Car! with { AnyNumber = true, Team = null } }));
    var number = any.Rows.Single(r => r.Id == "carNumber");
    Assert(any.ReadyToRace && number.Status == "NotApplicable" && number.StatusText == "Any", number.StatusText);
    Assert(any.Rows.Single(r => r.Id == "fuel").StatusText == "Match" && any.Hints == "", any.Hints);
    Assert(number.Icon == "\u2013" && any.Rows.Single(r => r.Id == "fuel").Icon == "\u2713" && DashboardRow.Hidden.Icon == "");
    Assert(SettingCheck.DisplayStatus(CheckStatus.NotApplicable) == "Any");
    var mismatch = Dash(Report(live with { FuelMultiplier = 2, TimeScale = 1 }));
    Assert(mismatch.Rows.Single(r => r.Id == "fuel").Hint == "Set Fuel Usage to Realistic");
    Assert(mismatch.Rows.Single(r => r.Id == "fuel").Icon == "\u2717");
    var percent = Dash(Report(live with { FinishCriteria = "% Track Time", RaceMinutes = null }));
    var manual = percent.Rows.Single(r => r.Id == "duration");
    Assert(percent.ReadyToRace && manual.Icon == "\u2610" && manual.StatusText == "Check" && manual.Hint.StartsWith("Set Race Time to 6 hrs 0 mins"));
    Assert(mismatch.Hints == "Set Fuel Usage to Realistic \u00B7 Set Time Scale to X4", mismatch.Hints);
    var stale = Dash(Report(live with { FuelMultiplier = 2 }), 11);
    // Stale or unreadable LMU still lists every required setting, each with an open circle.
    Assert(stale.Hints == "" && stale.Rows.All(r => r.Hint == "") &&
        stale.Rows.Where(r => r.Visible).All(r => r.Icon == "\u25CB" && r.Required != ""));
    Assert(stale.ManualCheck == DashboardState.ManualCheckText && mismatch.ManualCheck == "" && any.ManualCheck == "");
    var offline = Dash(Report(live with { Status = SourceStatus.Unavailable }));
    Assert(offline.ManualCheck.Contains("by hand") && offline.Rows.Where(r => r.Visible).All(r => r.Icon == "\u25CB"));
    var noBriefing = Dash(Report() with { BriefingStatus = SourceStatus.Stale, LmuStatus = SourceStatus.Unavailable });
    Assert(noBriefing.ManualCheck == "");
});
Test("Stale or future report is never ready", () =>
{
    var stale = Dash(Report(), 11);
    Assert(!stale.ReadyToRace && stale.OverallStatus == "NOT VERIFIED" && stale.LmuStatus == "Stale");
    Assert(stale.Rows.Where(r => r.Visible).All(r => r.Status == "Unknown" && r.Current == "Unknown"));
    Assert(stale.Diagnostics.Contains("observed 11s ago"), stale.Diagnostics);
    Assert(!Dash(Report(), -5).ReadyToRace);
    Assert(!Dash(Report(live with { FuelMultiplier = 2 }), 11).OverallStatus.Contains("MISMATCH"));
});
Test("Missing report waits with hidden rows", () =>
{
    var state = DashboardState.Create(null, now, TimeSpan.FromSeconds(10), "Companion CLI not found: x");
    Assert(!state.ReadyToRace && state.Rows.All(r => !r.Visible) && state.BridgeStatus.Contains("not found"));
});
Test("Dashboard does not trust a ready flag over row statuses", () =>
{
    var message = Bridge(Report());
    message.Report!.Checks[2].Status = "Unknown";
    Assert(!DashboardState.Create(message, message.Report.ObservedAt, TimeSpan.FromSeconds(10), "Running").ReadyToRace);
    message = Bridge(Report());
    while (message.Report!.Checks.Count <= DashboardState.RowSlots) message.Report.Checks.Add(message.Report.Checks[0]);
    Assert(!DashboardState.Create(message, message.Report!.ObservedAt, TimeSpan.FromSeconds(10), "Running").ReadyToRace);
});
Test("Bridge carries the screen; only a fresh report vouches for it", () =>
{
    var line = JsonSerializer.Serialize(new { mode = "Live", screen = LmuScreen.InSession, report = Report() }, jsonl);
    var message = JsonSerializer.Deserialize<CompanionMessage>(line, JsonDefaults.Options)!;
    var observed = message.Report!.ObservedAt;
    Assert(OverlayVisibility.ScreenOf(message, observed, TimeSpan.FromSeconds(10)) == "InSession");
    Assert(OverlayVisibility.ScreenOf(message, observed.AddSeconds(11), TimeSpan.FromSeconds(10)) == "Unknown");
    Assert(OverlayVisibility.ScreenOf(Bridge(Report()), observed, TimeSpan.FromSeconds(10)) == "Unknown");
    Assert(OverlayVisibility.ScreenOf(null, observed, TimeSpan.FromSeconds(10)) == "Unknown");
});
Test("Overlay shows in menus, hides in sessions, and a dismissal lasts until the next session", () =>
{
    var overlay = new OverlayVisibility();
    Assert(!overlay.Visible, "hidden until LMU's menus are seen");
    overlay.Observe("Menu");
    Assert(overlay.Visible);
    overlay.Toggle();
    Assert(!overlay.Visible, "dismissed on the menu");
    overlay.Observe("Unknown");
    overlay.Observe("Menu");
    Assert(!overlay.Visible, "a brief unknown read does not undo a dismissal");
    overlay.Observe("Loading");
    Assert(!overlay.Visible);
    overlay.Observe("InSession");
    Assert(!overlay.Visible);
    overlay.Toggle();
    Assert(overlay.Visible, "the action can show it in a session");
    overlay.Observe("Menu");
    Assert(overlay.Visible && overlay.Screen == "Menu", "back in the menus it shows again");
});
Test("Overlay stays hidden while LMU isn't running; the toggle still works", () =>
{
    var overlay = new OverlayVisibility();
    overlay.Observe("Unknown", lmuRunning: false);
    Assert(!overlay.Visible && overlay.Screen == "NotRunning", "hidden before LMU starts");
    overlay.Toggle();
    Assert(overlay.Visible, "the action can show it anyway");
    overlay.Observe("Unknown", lmuRunning: true);
    Assert(!overlay.Visible, "LMU starting up, before its menus, stays hidden");
    overlay.Observe("Loading", lmuRunning: true);
    Assert(!overlay.Visible);
    overlay.Observe("Menu", lmuRunning: true);
    Assert(overlay.Visible, "shows once LMU reaches its menus");
    overlay.Observe("Unknown", lmuRunning: true);
    Assert(overlay.Visible, "the API breaking in the menus keeps the checklist up");
    overlay.Observe("InSession", lmuRunning: true);
    overlay.Observe("Unknown", lmuRunning: true);
    Assert(!overlay.Visible, "an unknown read after a session stays hidden");
    overlay.Observe("Menu", lmuRunning: false);
    Assert(!overlay.Visible, "hidden again once LMU exits");
    overlay.Observe("Unknown", lmuRunning: true);
    Assert(!overlay.Visible, "hidden while LMU starts again");
});
Test("LMU process check is throttled", () =>
{
    int probes = 0;
    var process = new LmuProcess(() => { probes++; return true; });
    var t = DateTimeOffset.Parse("2026-10-10T12:00:00Z");
    Assert(process.IsRunning(t) && process.IsRunning(t.AddSeconds(1)) && probes == 1);
    process.IsRunning(t.AddSeconds(2));
    Assert(probes == 2);
});
Test("Plugin command line quoting", () =>
{
    Assert(WindowsCommandLine.Quote("plain") == "plain");
    Assert(WindowsCommandLine.Quote("") == "\"\"");
    Assert(WindowsCommandLine.Quote(@"C:\Program Files\SimHub\") == @"""C:\Program Files\SimHub\\""");
    Assert(WindowsCommandLine.Quote("a\"b") == @"""a\""b""");
    Assert(WindowsCommandLine.Join(["--briefing", @"C:\My Docs\b.json"]) == @"--briefing ""C:\My Docs\b.json""");
});
Test("Plugin config: setting, then player override, then installed default", () =>
{
    var appData = Path.Combine("C:", "Users", "p", "AppData", "Roaming");
    var cli = Path.Combine("C:", "SimHub", "FactorySeatCompanion", "FactorySeatCompanion.Cli.exe");
    var user = Path.Combine(appData, "FactorySeatCompanion", "companion.json");
    var shipped = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(cli))!, "companion.json");
    Assert(ConfigLocator.Resolve("x.json", cli, appData, _ => true) == "x.json");
    Assert(ConfigLocator.Resolve("", cli, appData, _ => true) == user);
    Assert(ConfigLocator.Resolve(" ", cli, appData, p => p == shipped) == shipped);
    Assert(ConfigLocator.Resolve("", cli, appData, _ => false) is null);
});
Test("Installed player config allows only the menu state", () =>
{
    var player = JsonSerializer.Deserialize<CompanionOptions>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config", "companion.player.json")), JsonDefaults.Options)!;
    player.Validate();
    Assert(player.SafeSetupStates.SequenceEqual(["GSTATE_SETUP"]));
    Assert(NavigationPolicy.Evaluate(Fixture("lmu/navigation.live-shape.synthetic.json"), player).Safe);
    Assert(!NavigationPolicy.Evaluate(Change(Fixture("lmu/navigation.live-shape.synthetic.json"),
        n => n["state"]!["gameState"] = "GSTATE_DYN"), player).Safe);
});

Test("Installed player config maps every Factory Seat layout exactly once", () =>
{
    var path = Path.Combine(AppContext.BaseDirectory, "config", "companion.player.json");
    var player = JsonSerializer.Deserialize<CompanionOptions>(File.ReadAllText(path), JsonDefaults.Options)!;
    player.Validate();
    // Factory Seat's catalog layouts (src/LmuCareer.Core/Content/catalog.json) for every LMU track.
    var catalog = new Dictionary<string, string[]>
    {
        ["LeMans_2023"] = ["layoutLeMans", "layoutMulsanne"],
        ["Spa_2023"] = ["layoutSpa", "layoutSpaELMS", "layoutSpaEnd"],
        ["Monza_2023"] = ["layoutMonza", "layoutGrande"],
        ["Sebring_2023"] = ["layoutSebring", "layoutSchool"],
        ["BahrainWEC_2023"] = ["layoutBahrain", "layoutEndurance", "layoutOuter", "layoutPaddock"],
        ["PortimaoWEC_2023"] = ["layoutPortimao", "layoutPortimaoELMS"],
        ["FujiWEC_2023"] = ["layoutFuji", "layoutFujiCl"],
        ["ImolaWEC_2024"] = ["layoutImola", "layoutImolaELMS"],
        ["CotAWEC_2024"] = ["layoutCota", "layoutNational"],
        ["Interlagos_2024"] = ["layoutInterlagos"],
        ["Qatar_2024"] = ["layoutQatar", "layoutQatarShort"],
        ["Silverstone_2025"] = ["layoutELMS", "layoutWEC", "layoutInternational", "layoutNational"],
        ["PaulRicard_2025"] = ["layoutELMS", "layout1A", "layout1AV2", "layout1AV2Short", "layout3A"],
        ["Barcelona_2025"] = ["layoutELMS"],
        ["Daytona_2026"] = ["layoutDaytona"],
        ["LagunaSeca_2026"] = ["layoutLaguna"],
        ["RoadAtlanta_2026"] = ["layoutRoadAtlanta"],
        ["LongBeach_2026"] = ["layoutLongBeach"],
        ["Indianapolis_2026"] = ["layoutIndianapolis_RC"],
        ["WatkinsGlen_2026"] = ["layoutWatkinsGlen", "layoutWatkinsGlenShort"],
    };
    var expected = catalog.SelectMany(t => t.Value.Select(l => $"{t.Key}/{l}")).OrderBy(x => x).ToArray();
    var mapped = player.LayoutMappings.Select(m => $"{m.TrackFolder}/{m.LayoutFile}").OrderBy(x => x).ToArray();
    Assert(mapped.SequenceEqual(expected), string.Join(", ", mapped.Except(expected).Concat(expected.Except(mapped))));
    // Each LMU scene resolves to one layout, so the validator never sees an ambiguous mapping.
    var scenes = player.LayoutMappings.Select(m => m.SceneDescription.ToUpperInvariant()).ToArray();
    Assert(scenes.Distinct().Count() == scenes.Length, "duplicate sceneDescription");
    var example = JsonSerializer.Deserialize<CompanionOptions>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config", "companion.example.json")), JsonDefaults.Options)!;
    Assert(example.LayoutMappings.SequenceEqual(player.LayoutMappings), "example and player layout mappings differ");
});
Test("LMU's default start time is compared as the time it shows", () =>
{
    var json = Change(sessions, n => n["SESSSET_race_starting_time"]!["stringValue"] = "Default ( 11:15 AM )");
    var snapshot = LmuJsonParser.Parse(json, durations, setup, now);
    Assert(snapshot.StartTime == "11:15" && !snapshot.Diagnostics.Any(d => d.Contains("start time")), snapshot.StartTime ?? "(null)");
    Status(Report(snapshot), "startTime", CheckStatus.Match);
});
Test("Player config matches layouts that share a layoutFile name across tracks", () =>
{
    var path = Path.Combine(AppContext.BaseDirectory, "config", "companion.player.json");
    var player = JsonSerializer.Deserialize<CompanionOptions>(File.ReadAllText(path), JsonDefaults.Options)!;
    var v = new SettingsValidator(player);
    ValidationReport Run(string folder, string scene, string layout) => v.Validate(
        briefing with { Briefing = briefing.Briefing! with { TrackFolder = folder, LayoutFile = layout } },
        live with { TrackFolder = folder, SceneDescription = scene }, now);
    Status(Run("RoadAtlanta_2026", "ROADATLANTA", "layoutRoadAtlanta"), "layout", CheckStatus.Match);
    Status(Run("Silverstone_2025", "SILVERSTONEELMS", "layoutELMS"), "layout", CheckStatus.Match);
    Status(Run("PaulRicard_2025", "PAULRICARDELMS", "layoutELMS"), "layout", CheckStatus.Match);
    Status(Run("Silverstone_2025", "SILVERSTONE_NATIONAL", "layoutELMS"), "layout", CheckStatus.Mismatch);
    Status(Run("CotAWEC_2024", "COTAWEC_NATIONAL", "layoutNational"), "layout", CheckStatus.Match);
    Assert(!Run("LongBeach_2026", "LONGBEACH", "layoutLongBeach").Diagnostics.Any(d => d.Contains("No layout mapping")));
});

Test("Custom team round shows Team as Any, not a mismatch against LMU's car name", () =>
{
    var b = briefing.Briefing! with { Car = briefing.Briefing!.Car! with { Team = "Milky Racing", CustomTeam = true } };
    var r = Report(live with { Team = "Lexus Custom Team 2026", LiveryName = "Lexus Custom Team 2026 #397" }, b);
    Status(r, "team", CheckStatus.NotApplicable);
    var team = r.Checks.Single(c => c.Id == "team");
    Assert(team.Required == "Any team" && team.Hint is null, team.Required);
    Assert(!r.Checks.Any(c => c.Status == CheckStatus.Mismatch));
    // Everything checkable matches, so the round is ready; the custom team row says it can't be checked.
    var dash = Dash(r);
    Assert(r.ReadyToRace && dash.ReadyToRace && dash.OverallStatus == "READY TO RACE", dash.OverallStatus);
    var row = dash.Rows.Single(x => x.Id == "customTeam");
    Assert(row.StatusText == "Not checkable" && row.Icon == "\u2013" && row.Hint == "", row.StatusText);
    Assert(dash.Rows.Single(x => x.Id == "team").StatusText == "Any");
    // A real mismatch or another unknown still decides the banner.
    Assert(Dash(Report(live with { FuelMultiplier = 2, Team = "Lexus Custom Team 2026" }, b)).OverallStatus == "SETUP MISMATCH");
    Assert(Dash(Report(live with { StartTime = null, Team = "Lexus Custom Team 2026" }, b)).OverallStatus == "NOT VERIFIED");
});
Test("Overlay headline shows the career name in capitals, as Factory Seat does", () =>
{
    var report = Report(requirement: briefing.Briefing! with { CareerName = "rags to riches" });
    Assert(Dash(report).Headline.StartsWith("RAGS TO RICHES / "), Dash(report).Headline);
});
Test("Factory Seat 1.2 pace advice and stakes lines are read", () =>
{
    var json = Change(Fixture("briefing.spec-example.json"), n =>
    {
        var round = n["round"]!;
        round["stakes"] = JsonNode.Parse("""{"position":1,"points":139.5,"ahead":null,"openBet":null, "behind":{"name":"Matt Bell","position":2,"gap":76.5,"finish":null,"settled":true}, "lines":["You're P1 in the championship with 139.5 points.","Matt Bell is 76.5 behind in P2.","Double points: 50 for a class win."]}""");
        round["history"] = new JsonArray();
        round["practice"] = JsonNode.Parse("""{"sessions":1,"laps":6,"bestLap":245.9572,"aiBestLap":249.2532,"aiBestDriver":"Richard Lietz", "gap":-3.296,"targetLap":null,"aiStrength":"TooEasy","aiStrengthStep":3}""");
        round["pace"] = JsonNode.Parse("""{"advice":"TooEasy","step":3,"source":"Practice","gap":-3.296,"visits":0}""");
    });
    var parsed = FactorySeatBriefingReader.Parse(json, running);
    Assert(parsed.Status == SourceStatus.Available, parsed.Diagnostic);
    var r = parsed.Briefing!;
    Assert(r.AiStrengthStep == 3 && r.AiStrengthSource == "Practice", $"{r.AiStrengthStep} {r.AiStrengthSource}");
    Assert(r.Stakes.Count == 3 && r.Stakes[0].StartsWith("You're P1"));
    // Track advice says how many races it comes from; practice alone still gives a step.
    var track = FactorySeatBriefingReader.Parse(Change(json, n => n["round"]!["pace"] =
        JsonNode.Parse("""{"advice":"BitHard","step":-1,"source":"Track","gap":0.8,"visits":2}""")), running).Briefing!;
    Assert(track.AiStrengthStep == -1 && track.AiStrengthSource == "Track" && track.AiStrengthVisits == 2);
    var practiceOnly = FactorySeatBriefingReader.Parse(Change(json, n => n["round"]!["pace"] = null), running).Briefing!;
    Assert(practiceOnly.AiStrengthStep == 3 && practiceOnly.AiStrengthSource == "Practice");
    // A guest drive has no stakes and a first race no pace: nothing is shown, nothing is blocked.
    var none = FactorySeatBriefingReader.Parse(Change(json, n =>
    {
        n["round"]!["stakes"] = null; n["round"]!["pace"] = null; n["round"]!["practice"] = null;
    }), running).Briefing!;
    Assert(none.AiStrengthStep is null && none.Stakes.Count == 0);
    var old = FactorySeatBriefingReader.Parse(Fixture("briefing.spec-example.json"), running).Briefing!;
    Assert(old.AiStrengthStep is null && old.Stakes.Count == 0);
});
Test("AI Strength advice is a non-blocking manual row worded as a change", () =>
{
    Assert(!Report().Checks.Any(c => c.Id == "aiStrength"));
    SettingCheck Row(int step, string? source = "Practice", int? visits = null) =>
        Report(requirement: briefing.Briefing! with { AiStrengthStep = step, AiStrengthSource = source, AiStrengthVisits = visits })
            .Checks.Single(c => c.Id == "aiStrength");
    var raise = Row(3);
    Assert(raise.Status == CheckStatus.Manual && raise.Required == "Raise 3%" && raise.Hint == "Raise AI Strength 3%", raise.Hint ?? "(none)");
    Assert(raise.Reason!.Contains("this weekend's practice"), raise.Reason);
    var lower = Row(-1, "Track", 2);
    Assert(lower.Required == "Lower 1%" && lower.Hint == "Lower AI Strength 1%" && lower.Reason!.Contains("2 earlier races here"));
    var keep = Row(0, "Season");
    Assert(keep.Status == CheckStatus.Manual && keep.Required == "Keep as is" && keep.Hint is null && keep.Reason!.Contains("recent rounds"));
    var report = Report(requirement: briefing.Briefing! with { AiStrengthStep = -3 });
    Assert(report.ReadyToRace, "advice never blocks READY TO RACE");
    var state = Dash(report);
    Assert(state.ReadyToRace && state.Hints == "Lower AI Strength 3%", state.Hints);
    Assert(state.Rows.Single(r => r.Id == "aiStrength").StatusText == "Check");
    // Unreadable sources make it Unknown like every other row, with no hint.
    Assert(Report(live with { Status = SourceStatus.Unavailable }, briefing.Briefing! with { AiStrengthStep = 3 })
        .Checks.Single(c => c.Id == "aiStrength") is { Status: CheckStatus.Unknown, Hint: null });
});
Test("Overlay shows the first two stakes lines", () =>
{
    var report = Report(requirement: briefing.Briefing! with { Stakes = ["You're P3 with 40 points.", "A Driver is 4.5 ahead in P2.", "Double points."] });
    Assert(report.Stakes.Count == 3);
    var state = Dash(report);
    Assert(state.Stakes == "You're P3 with 40 points. \u00B7 A Driver is 4.5 ahead in P2.", state.Stakes);
    Assert(Dash(Report()).Stakes == "");
});
Test("Pit plan and standings reach the dashboard as numbers", () =>
{
    var json = Change(Fixture("briefing.spec-example.json"), n => n["round"]!["stakes"] = JsonNode.Parse(
        """{"position":3,"points":40,"ahead":{"name":"A Driver","position":2,"gap":4.5,"finish":4},"behind":{"name":"B Driver","position":4,"gap":12,"finish":null,"settled":false},"openBet":null,"lines":["You're P3 in the championship with 40 points."]}"""));
    var b = FactorySeatBriefingReader.Parse(json, running).Briefing!;
    Assert(b.PitPlan == new PitPlan(2, 15, 1), $"{b.PitPlan}");
    Assert(b.Standings is { Position: 3, Points: 40, TargetPosition: 6 } s &&
        s.Ahead == new Rival("A Driver", 2, 4.5) && s.Behind == new Rival("B Driver", 4, 12), $"{b.Standings}");
    var state = Dash(Report(requirement: briefing.Briefing! with { PitPlan = b.PitPlan, Standings = b.Standings }));
    Assert(state.PitStints == 2 && state.StintMinutes == 15 && state.PitStops == 1);
    Assert(state.ChampionshipPosition == 3 && state.ChampionshipPoints == 40 && state.TargetPosition == 6);
    Assert(state.AheadName == "A Driver" && state.AheadPosition == 2 && state.AheadGap == 4.5);
    Assert(state.BehindName == "B Driver" && state.BehindPosition == 4 && state.BehindGap == 12);
    // The leader has no one ahead; before any points the position is null.
    var leader = Dash(Report(requirement: briefing.Briefing! with { Standings = new Standings(null, 0, 6, null, null) }));
    Assert(leader.ChampionshipPosition is null && leader.ChampionshipPoints == 0 && leader.AheadName == "" && leader.AheadGap is null);
    // A guest drive (stakes null) and a 1.1 briefing (no stakes) have no standings; a test day has no pit plan.
    var guest = FactorySeatBriefingReader.Parse(Change(json, n => n["round"]!["stakes"] = null), running).Briefing!;
    Assert(guest.Standings is null && guest.PitPlan is not null);
    Assert(FactorySeatBriefingReader.Parse(Fixture("briefing.spec-example.json"), running).Briefing!.Standings is null);
    var test = Report(requirement: briefing.Briefing! with { PitPlan = b.PitPlan, Test = new TestDay("Toyota Racing", 8, 0.005) });
    Assert(test.PitPlan is null && Dash(test).PitStops is null);
    Assert(Dash(Report()).PitStops == 5, "fixture pit plan");
});
Test("Factory Seat 1.3 test day is read; races have no test", () =>
{
    var json = Change(Fixture("briefing.spec-example.json"), n =>
    {
        n["round"]!["series"] = "imsa";
        n["round"]!["test"] = JsonNode.Parse("""{"team":"Toyota Racing","minLaps":8,"passShare":0.005}""");
    });
    var parsed = FactorySeatBriefingReader.Parse(json, running);
    Assert(parsed.Status == SourceStatus.Available, parsed.Diagnostic);
    Assert(parsed.Briefing!.Test == new TestDay("Toyota Racing", 8, 0.005), $"{parsed.Briefing!.Test}");
    var race = Change(Fixture("briefing.spec-example.json"), n => n["round"]!["test"] = null);
    Assert(FactorySeatBriefingReader.Parse(race, running).Briefing!.Test is null);
    Assert(FactorySeatBriefingReader.Parse(Fixture("briefing.spec-example.json"), running).Briefing!.Test is null);
    Assert(parsed.Briefing!.Series == "imsa" && FactorySeatBriefingReader.Parse(race, running).Briefing!.Series is null);
});
Test("An IMSA round says so in the overlay headline", () =>
{
    var imsa = Report(requirement: briefing.Briefing! with { Series = "imsa" });
    Assert(imsa.Series == "imsa" && Dash(imsa).Headline.EndsWith("Round 3 (IMSA)"), Dash(imsa).Headline);
    Assert(Dash(Report()).Headline.EndsWith("Round 3"), Dash(Report()).Headline);
});
Test("A test day checks only the track and car, and reads READY TO TEST", () =>
{
    // Factory Seat still writes race settings on a test day; they don't apply, so a mismatch there is ignored.
    var b = briefing.Briefing! with { Test = new TestDay("Toyota Racing", 8, 0.005), RaceMinutes = 30, FuelMultiplier = 3 };
    var report = Report(requirement: b);
    foreach (var id in new[] { "duration", "fuel", "tyres", "timeScale", "startTime" })
        Assert(!report.Checks.Any(c => c.Id == id), $"{id} shown on a test day");
    Assert(report.ReadyToRace && report.OverallStatus == "READY TO TEST" && report.TestDay, report.OverallStatus);
    Assert(report.Stakes.Count == 1 &&
        report.Stakes[0] == "Test day for Toyota Racing: 8 laps in practice, within 0.5% of the fastest AI lap in class.", report.Stakes[0]);
    var state = Dash(report);
    Assert(state.ReadyToRace && state.OverallStatus == "READY TO TEST" && state.TestDay, state.OverallStatus);
    Assert(state.Stakes.StartsWith("Test day for Toyota Racing"), state.Stakes);
    // The car still has to be the team's.
    var wrongCar = Report(live with { CarFolder = "Other_Car" }, b);
    Assert(wrongCar.OverallStatus == "SETUP MISMATCH" && Dash(wrongCar).OverallStatus == "SETUP MISMATCH");
    // A race keeps every row, and a stale report never reads READY TO TEST.
    Assert(Report().Checks.Any(c => c.Id == "fuel") && !Report().TestDay);
    Assert(Dash(report, 30).OverallStatus == "NOT VERIFIED");
    Assert(Report(requirement: b with { Test = new TestDay(null, null, null) }).Stakes[0] == "Test day.");
});
Test("An Upcoming round asks to start the race weekend before READY TO RACE", () =>
{
    var upcoming = briefing.Briefing! with { State = "Upcoming" };
    var report = Report(requirement: upcoming);
    Assert(!report.ReadyToRace && report.OverallStatus == "START RACE WEEKEND" && report.WeekendStarted == false, report.OverallStatus);
    Assert(report.Hint == "Press Start race weekend in Factory Seat");
    var state = Dash(report);
    Assert(!state.ReadyToRace && state.OverallStatus == "START RACE WEEKEND" && state.Weekend == "Not started", state.OverallStatus);
    Assert(state.Hints == "Press Start race weekend in Factory Seat", state.Hints);
    // A setup mismatch still reads SETUP MISMATCH, with the weekend first on the To do line.
    var mismatch = Dash(Report(live with { FuelMultiplier = 2 }, upcoming));
    Assert(mismatch.OverallStatus == "SETUP MISMATCH" && mismatch.Hints.StartsWith("Press Start race weekend in Factory Seat \u00B7 Set Fuel Usage"),
        mismatch.Hints);
    // Started: ready as before. Stale or unreadable sources never say START RACE WEEKEND.
    var armed = Report();
    Assert(armed.ReadyToRace && armed.WeekendStarted == true && armed.Hint is null && Dash(armed).Weekend == "Started");
    Assert(Dash(report, 30).OverallStatus == "NOT VERIFIED" && Dash(report, 30).Hints == "");
    Assert(Report(live with { Status = SourceStatus.Unavailable }, upcoming).OverallStatus == "NOT VERIFIED");
    var unreadable = Report(live with { Status = SourceStatus.Unavailable }, upcoming);
    Assert(unreadable.Hint is not null, "the weekend reminder needs only the briefing");
    // The overlay has one line for both; while LMU can't be read, the manual-check note takes it.
    Assert(Dash(unreadable).Hints == "" && Dash(unreadable).ManualCheck == DashboardState.ManualCheckText);
    // A test day needs its weekend started too.
    Assert(Report(requirement: upcoming with { Test = new TestDay("Toyota Racing", 8, 0.005) }).OverallStatus == "START RACE WEEKEND");
});
// Keys as LMU reported them on SIMRIG, 2026-11-11 (GET /rest/sessions/).
var ngSessions = Change(sessions, n =>
{
    n["SESSSET_AI_Strength"] = JsonNode.Parse("""{"currentValue":94,"stringValue":"94%"}""");
    n["SESSSET_AI_Aggression"] = JsonNode.Parse("""{"currentValue":2,"stringValue":"High"}""");
    n["SESSSET_Damage_Multi"] = JsonNode.Parse("""{"currentValue":100,"stringValue":"100%"}""");
    n["SESSSET_Mech_Failures"] = JsonNode.Parse("""{"currentValue":1,"stringValue":"Normal"}""");
    n["SESSSET_weather"] = JsonNode.Parse("""{"currentValue":2,"stringValue":"Rain"}""");
});
var ngLive = LmuJsonParser.Parse(ngSessions, durations, setup, now);
var ngFloor = new FloorRequirement(94, 2, true, 100);
Test("Factory Seat 1.4 floor and LMU's floor settings are read", () =>
{
    var json = Change(Fixture("briefing.spec-example.json"), n =>
        n["round"]!["floor"] = JsonNode.Parse("""{"aiStrength":94,"aiAggression":2,"wet":true,"minDamage":100}"""));
    Assert(FactorySeatBriefingReader.Parse(json, running).Briefing!.Floor == ngFloor);
    Assert(FactorySeatBriefingReader.Parse(Fixture("briefing.spec-example.json"), running).Briefing!.Floor is null);
    Assert(ngLive is { AiStrength: 94, AiAggression: 2, DamagePercent: 100, MechFailures: 1, Weather: 2, WeatherText: "Rain" },
        $"{ngLive.AiStrength} {ngLive.AiAggression} {ngLive.DamagePercent} {ngLive.MechFailures} {ngLive.Weather}");
    // A career without a floor never needs these, so missing keys add no diagnostics.
    Assert(live.AiStrength is null && live.Weather is null && live.Diagnostics.Length == LmuJsonParser.Parse(sessions, durations, setup, now).Diagnostics.Length);
    Assert(!live.Diagnostics.Any(d => d.Contains("AI_Strength") || d.Contains("weather")));
});
Test("A New Game+ round checks the floor and replaces the AI advice", () =>
{
    var b = briefing.Briefing! with { Floor = ngFloor, AiStrengthStep = 3 };
    var report = Report(ngLive, b);
    Assert(report.ReadyToRace, string.Join("; ", report.Checks.Where(c => c.Status != CheckStatus.Match).Select(c => c.Id + "=" + c.Status)));
    Assert(!report.Checks.Any(c => c.Id == "aiStrength"), "the floor's exact AI Strength replaces the advice row");
    Assert(report.Checks.Single(c => c.Id == "floorAi") is { Required: "94%, High", Current: "94%, High", Status: CheckStatus.Match });
    Status(report, "floorDamage", CheckStatus.Match);
    Status(report, "floorWet", CheckStatus.Match);
    // Wrong AI and damage block READY TO RACE, with one hint per setting.
    var low = Report(ngLive with { AiStrength = 92, AiAggression = 1, AiAggressionText = "Medium", DamagePercent = 75, MechFailures = 0 }, b);
    var ai = low.Checks.Single(c => c.Id == "floorAi");
    Assert(ai.Status == CheckStatus.Mismatch && ai.Current == "92%, Medium" && ai.Hint == "Set AI Strength to 94% \u00B7 Set AI Aggression to High", ai.Hint ?? "");
    var damage = low.Checks.Single(c => c.Id == "floorDamage");
    Assert(damage.Status == CheckStatus.Mismatch && damage.Hint == "Set Damage to 100% or more \u00B7 Turn Mechanical Failures on", damage.Hint ?? "");
    Assert(!low.ReadyToRace && low.OverallStatus == "SETUP MISMATCH");
    // More damage than the floor is fine; scripted weather is a non-blocking reminder.
    var scripted = Report(ngLive with { DamagePercent = 100, Weather = 4, WeatherText = "Scripted" }, b with { Floor = ngFloor with { MinDamage = 60 } });
    Status(scripted, "floorDamage", CheckStatus.Match);
    Assert(scripted.Checks.Single(c => c.Id == "floorWet") is { Status: CheckStatus.Manual, Current: "Scripted", Hint: "Set Weather to Rain" });
    Assert(scripted.ReadyToRace);
    // A dry floor has no weather row; LMU not reporting a setting leaves it Unknown.
    Assert(!Report(ngLive, b with { Floor = ngFloor with { Wet = false } }).Checks.Any(c => c.Id == "floorWet"));
    Status(Report(live, b), "floorAi", CheckStatus.Unknown);
    Assert(!Report(live, b).ReadyToRace);
});
Test("The most rows a round can have fit the overlay", () =>
{
    var b = briefing.Briefing! with { Floor = ngFloor, Car = briefing.Briefing!.Car! with { CustomTeam = true } };
    var report = Report(ngLive, b);
    Assert(report.Checks.Count == DashboardState.RowSlots, $"{report.Checks.Count} rows");
    Assert(Dash(report).Rows.All(r => r.Visible) && Dash(report).ReadyToRace);
});
Test("Start race weekend is requested only when Factory Seat could start it", () =>
{
    const string id = "3f2b8c1e-0000-4000-8000-000000000001";
    Assert(StartWeekendRequest.Refusal(true, true, "Upcoming", id) is null);
    Assert(StartWeekendRequest.Refusal(false, true, "Upcoming", id) is not null, "Factory Seat closed");
    Assert(StartWeekendRequest.Refusal(true, false, "Upcoming", id) is not null, "career closed");
    Assert(StartWeekendRequest.Refusal(true, null, "Upcoming", id) is not null, "open flag missing");
    Assert(StartWeekendRequest.Refusal(true, true, "Armed", id) is not null, "already started");
    Assert(StartWeekendRequest.Refusal(true, true, null, id) is not null, "no round");
    Assert(StartWeekendRequest.Refusal(true, true, "Upcoming", " ") is not null, "no career id");
});
Test("Start race weekend request holds only the career id and leaves no temp file", () =>
{
    var folder = Directory.CreateTempSubdirectory("fsc-request-").FullName;
    try
    {
        StartWeekendRequest.Write(folder, " first-id ");
        StartWeekendRequest.Write(folder, "second-id");
        Assert(File.ReadAllText(Path.Combine(folder, StartWeekendRequest.FileName)) == "second-id");
        Assert(Directory.GetFiles(folder).Length == 1, "temp file left behind");
    }
    finally { Directory.Delete(folder, true); }
});
int failures = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {test.Name}: {ex.Message}"); }
}
Console.WriteLine($"{tests.Count - failures}/{tests.Count} tests passed.");
return failures == 0 ? 0 : 1;

sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.Method, request.RequestUri!));
        return respond(request, cancellationToken);
    }
}
