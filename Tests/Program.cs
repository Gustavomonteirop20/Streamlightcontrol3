using System.Collections.ObjectModel;
using System.Diagnostics;
using StreamLightControl2.Core;
using StreamLightControl2.Core.Models;
using StreamLightControl2.Core.Services;
using StreamLightControl2.Tests;

// ======================================================================================
//  Stream Light Control – testrunner voor de kernlogica
//  Uitvoeren:  dotnet run  (in de map Tests)
// ======================================================================================

var tests = new List<(string name, Func<Task> run)>();
void Test(string name, Func<Task> run) => tests.Add((name, run));
void TestSync(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));

static void Eq<T>(T expected, T actual, string what = "")
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{what} verwacht '{expected}', kreeg '{actual}'");
}
static void True(bool cond, string what) { if (!cond) throw new Exception(what); }
static async Task WaitFor(Func<bool> cond, int timeoutMs, string what)
{
    var sw = Stopwatch.StartNew();
    while (!cond()) { if (sw.ElapsedMilliseconds > timeoutMs) throw new Exception("Time-out: " + what); await Task.Delay(20); }
}
static string TempDir() { var d = Path.Combine(Path.GetTempPath(), "slc-test-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }
static AppSettings DefaultSettings() { var s = new AppSettings(); SettingsStore.EnsureDefaults(s, true); s.Lighting.ShowBrightness = 100; s.Spotify.Rave = RaveMode.Never; return s; }

// ---------------------------------------------------------------- BetterTok parser

TestSync("Parser: Local follow", () =>
{
    var f = BetterTokEventParser.Parse("{\"event\":\"follow\",\"data\":{\"uniqueId\":\"anna_01\",\"nickname\":\"Anna\",\"msgId\":\"7311\"}}");
    Eq(FrameKind.Event, f.Kind);
    Eq(EventTypes.Follow, f.Event!.Type);
    Eq("anna_01", f.Event.User);
    Eq("Anna", f.Event.UserLabel);
    Eq(false, f.Event.FromCloud);
});

TestSync("Parser: Local gift-combo bezig (giftType 1, repeatEnd false)", () =>
{
    var e = BetterTokEventParser.Parse("{\"event\":\"gift\",\"data\":{\"uniqueId\":\"bob\",\"giftName\":\"Rose\",\"giftId\":5655,\"giftType\":1,\"repeatCount\":3,\"repeatEnd\":false,\"diamondCount\":1,\"msgId\":\"99\"}}").Event!;
    Eq(true, e.StreakInProgress, "streak");
    Eq(3L, e.TotalCoins, "coins");
});

TestSync("Parser: Local gift-combo klaar → coins = diamondCount × repeatCount", () =>
{
    var e = BetterTokEventParser.Parse("{\"event\":\"gift\",\"data\":{\"uniqueId\":\"bob\",\"giftName\":\"Doughnut\",\"giftType\":1,\"repeatCount\":5,\"repeatEnd\":true,\"diamondCount\":30,\"msgId\":\"100\"}}").Event!;
    Eq(false, e.StreakInProgress);
    Eq(150L, e.TotalCoins);
    Eq(5, e.GiftCount);
    Eq("Doughnut", e.GiftName);
});

TestSync("Parser: Cloud gift (voorbeeld uit de BetterTok-docs)", () =>
{
    var raw = "{\"v\":1,\"id\":\"evt_9f1c0f7a-1\",\"type\":\"gift\",\"data\":{\"username\":\"yourhandle\",\"viewer_id\":\"6829471055\",\"viewer_username\":\"someviewer\",\"display_name\":\"Some Viewer\",\"gift_id\":5655,\"gift_name\":\"Rose\",\"gift_count\":10,\"gift_value\":1,\"gift_total_value\":10}}";
    var e = BetterTokEventParser.Parse(raw).Event!;
    Eq(EventTypes.Gift, e.Type);
    Eq(10L, e.TotalCoins);
    Eq(10, e.GiftCount);
    Eq("evt_9f1c0f7a-1", e.DedupeKey);
    Eq("someviewer", e.User, "Cloud gebruikt viewer_username (username = creator)");
    Eq(true, e.FromCloud);
});

TestSync("Parser: Local/Cloud-namen worden genormaliseerd", () =>
{
    Eq(EventTypes.Comment, BetterTokEventParser.Parse("{\"event\":\"chat\",\"data\":{\"comment\":\"hoi\"}}").Event!.Type);
    Eq(EventTypes.Member, BetterTokEventParser.Parse("{\"event\":\"member\",\"data\":{}}").Event!.Type);
    Eq(EventTypes.Member, BetterTokEventParser.Parse("{\"type\":\"join\",\"id\":\"evt_2\",\"data\":{}}").Event!.Type);
    Eq(EventTypes.Subscribe, BetterTokEventParser.Parse("{\"type\":\"superfan\",\"id\":\"evt_3\",\"data\":{}}").Event!.Type);
    Eq(EventTypes.Follow, BetterTokEventParser.Parse("{\"event\":\"social\",\"data\":{\"displayType\":\"pm_main_follow_message_viewer_2\"}}").Event!.Type);
    Eq(EventTypes.Share, BetterTokEventParser.Parse("{\"event\":\"social\",\"data\":{\"displayType\":\"pm_mt_guidance_share\"}}").Event!.Type);
    Eq(25, BetterTokEventParser.Parse("{\"event\":\"like\",\"data\":{\"likeCount\":25}}").Event!.LikeCount);
});

TestSync("Parser: control frames (connected / pong / error)", () =>
{
    Eq(FrameKind.Connected, BetterTokEventParser.Parse("{\"type\":\"connected\",\"username\":\"x\"}").Kind);
    Eq(FrameKind.Pong, BetterTokEventParser.Parse("{\"type\":\"pong\"}").Kind);
    var err = BetterTokEventParser.Parse("{\"type\":\"error\",\"code\":\"TIER_REQUIRED\",\"message\":\"Creator plan\"}");
    Eq(FrameKind.Error, err.Kind);
    Eq("TIER_REQUIRED", err.ErrorCode);
});

// ---------------------------------------------------------------- Regels

TestSync("Regels: gift-regels gelijk aan BetterTok – juiste song per coin-bedrag", () =>
{
    var s = DefaultSettings();
    string Pick(long coins, string gift = "X") => s.FindShow(RuleEngine.SelectTrigger(StreamEvent.Test(EventTypes.Gift, gift, coins), s.Triggers)!.ShowId)!.Name;
    Eq("Kleine gift", Pick(1));
    Eq("Kleine gift", Pick(89));
    Eq("♪ Just the way you are", Pick(90));
    Eq("♪ Kickpong", Pick(100));
    Eq("♪ Kickpong", Pick(198));
    Eq("Middelgrote gift", Pick(199), "199 muziek");
    Eq("♪ Incoming (Adjuzt)", Pick(200));
    Eq("♪ Hit the gas", Pick(299));
    Eq("♪ Hit the gas", Pick(498));
    Eq("♪ Surging Sparks", Pick(499));
    Eq("♪ Krachwhore", Pick(600));
    Eq("♪ Krachwhore", Pick(998));
    Eq("♪ Numb", Pick(999));
    Eq("♪ Pyrotechnik (Noiseflow)", Pick(1500));
    Eq("♪ Sweet zaagoline", Pick(2000));
    Eq("♪ Noah – Shivers", Pick(3999));
    Eq("♪ Dual Damage – Everywhere I go", Pick(5000));
    Eq("♪ Mirror", Pick(6000));
    Eq("♪ Mirror", Pick(9999));
    Eq("♪ Fireflies remix", Pick(10000));
    Eq("♪ Runaway", Pick(15000), "Aura Dono sound");
    Eq("♪ Runaway", Pick(29999));
    Eq("♪ Titanium (Rebelion)", Pick(30000));
    Eq("♪ Never Coming Down", Pick(3000, "Diamantboom"), "Diamantboom gaat altijd voor");
    Eq("♪ Party Rock Remix", Pick(1, "Vuurwerk"));
    Eq("♪ So good to be bad", Pick(1, "Sportwagen"));
    Eq("♪ One kiss (Cyber Gunz)", Pick(1, "Hartjes"));
    Eq("♪ F1 hardstyle remix", Pick(1, "Sterke finish"));
    Eq("♪ F1 hardstyle remix", Pick(1, "Racedebuut"));
    Eq("♪ F#ck the haters (Multilator)", Pick(1, "Super GG"));
    Eq("♪ Can can", Pick(1, "Misha-beer"));
    Eq("♪ So Incredible", Pick(1, "Sterrenstelsel"));
    Eq("♪ El sonidito", Pick(1, "Hoed en snor"));
    Eq("♪ 1 team (Outsiders)", Pick(1, "Side by Side"));
    Eq("♪ Feelin' high (Krowdexx)", Pick(1, "Harthanden"));
    Eq(0, RuleEngine.ValidateGiftRules(s).Count, "geen overlap of gaten");
});

TestSync("Opslag: versie 4 → 5 vervangt oude coin-bereiken door de BetterTok-regels", () =>
{
    var s = new AppSettings { Version = 4 };
    s.Triggers.Add(new EventTrigger { Id = "tf-10000", Name = "Gift 10000+ coins", EventType = EventTypes.Gift, MinCoins = 10000, ShowId = "preset-megagift" });
    s.Triggers.Add(new EventTrigger { Name = "Gift 100–499 coins", EventType = EventTypes.Gift, MinCoins = 100, MaxCoins = 499 });
    s.Triggers.Add(new EventTrigger { Name = "Mijn Rose", EventType = EventTypes.Gift, GiftNames = "Rose", ShowId = "preset-police" });
    SettingsStore.Migrate(s);
    SettingsStore.EnsureDefaults(s, false);
    Eq(35, s.Version);
    True(s.Triggers.All(t => t.Name != "Gift 100–499 coins"), "oude standaard weg");
    Eq(14999, s.Triggers.Single(t => t.Id == "tf-10000").MaxCoins, "bestaande regel bijgewerkt");
    True(s.Triggers.Any(t => t.Name == "Mijn Rose"), "eigen regel blijft");
    Eq(26, s.Triggers.Count(t => t.Name.StartsWith("♪") && t.EventType == EventTypes.Gift), "26 dono-sounds gekoppeld");
    Eq(0, RuleEngine.ValidateGiftRules(s).Count);
    SettingsStore.Migrate(s); // nogmaals: niets dubbel
    Eq(26, s.Triggers.Count(t => t.Name.StartsWith("♪") && t.EventType == EventTypes.Gift));
});

TestSync("Regels: specifieke giftnaam gaat voor coin-bereik", () =>
{
    var s = DefaultSettings();
    s.Triggers.Add(new EventTrigger { Name = "Rose/Heart", EventType = EventTypes.Gift, GiftNames = "Rose, Heart Me", ShowId = "preset-police", Priority = 1 });
    var t = RuleEngine.SelectTrigger(StreamEvent.Test(EventTypes.Gift, "rose", 1), s.Triggers)!;
    Eq("Rose/Heart", t.Name);
    Eq("Rose/Heart", RuleEngine.SelectTrigger(StreamEvent.Test(EventTypes.Gift, "Heart Me", 1), s.Triggers)!.Name, "meerdere gifts → zelfde show");
    Eq("Gift 1–89 coins", RuleEngine.SelectTrigger(StreamEvent.Test(EventTypes.Gift, "Finger Heart", 5), s.Triggers)!.Name);
});

TestSync("Regels: uitgeschakelde koppeling wordt overgeslagen", () =>
{
    var s = DefaultSettings();
    foreach (var t in s.Triggers.Where(t => t.EventType == EventTypes.Follow)) t.Enabled = false;
    Eq(null, RuleEngine.SelectTrigger(StreamEvent.Test(EventTypes.Follow), s.Triggers));
});

TestSync("Regels: dubbel bericht, follow-herhaling en bundelen", () =>
{
    var s = DefaultSettings();
    s.Follow.GroupWindowSeconds = 0;
    var r = new RuleEngine();
    var now = new DateTime(2026, 1, 1, 20, 0, 0);
    r.Clock = () => now;
    StreamEvent Follow(string user, string id) => new() { Type = EventTypes.Follow, User = user, DedupeKey = id };
    Eq(DecisionKind.Play, r.Evaluate(Follow("a", "1"), s, _ => 0).Kind);
    Eq(DecisionKind.Duplicate, r.Evaluate(Follow("a", "1"), s, _ => 0).Kind);
    Eq(DecisionKind.FollowRepeat, r.Evaluate(Follow("a", "2"), s, _ => 0).Kind);
    Eq(DecisionKind.Play, r.Evaluate(Follow("b", "3"), s, _ => 0).Kind);
    s.Follow.GroupWindowSeconds = 5;
    now = now.AddSeconds(2);
    Eq(DecisionKind.FollowGrouped, r.Evaluate(Follow("c", "4"), s, _ => 0).Kind);
    now = now.AddSeconds(10);
    Eq(DecisionKind.Play, r.Evaluate(Follow("d", "5"), s, _ => 0).Kind);
});

TestSync("Regels: likes optellen tot drempel + cooldown", () =>
{
    var s = DefaultSettings();
    var like = s.Triggers.First(t => t.EventType == EventTypes.Like);
    like.LikeThreshold = 50;
    like.CooldownSeconds = 10;
    var r = new RuleEngine();
    var now = DateTime.Now;
    r.Clock = () => now;
    StreamEvent L(int n) => new() { Type = EventTypes.Like, LikeCount = n, DedupeKey = Guid.NewGuid().ToString() };
    Eq(DecisionKind.BelowThreshold, r.Evaluate(L(30), s, _ => 0).Kind);
    Eq(DecisionKind.Play, r.Evaluate(L(30), s, _ => 0).Kind);
    Eq(DecisionKind.BelowThreshold, r.Evaluate(L(10), s, _ => 0).Kind);
    Eq(DecisionKind.Cooldown, r.Evaluate(L(60), s, _ => 0).Kind);
    now = now.AddSeconds(11);
    Eq(DecisionKind.Play, r.Evaluate(L(60), s, _ => 0).Kind);
});

TestSync("Regels: combo bezig wordt niet afgespeeld, Cloud-naschot samengevoegd, wachtrijlimiet", () =>
{
    var s = DefaultSettings();
    var r = new RuleEngine();
    Eq(DecisionKind.StreakInProgress, r.Evaluate(new StreamEvent { Type = EventTypes.Gift, StreakInProgress = true, TotalCoins = 5, DedupeKey = "s1" }, s, _ => 0).Kind);
    var cloud1 = new StreamEvent { Type = EventTypes.Gift, FromCloud = true, User = "v", GiftId = "5655", GiftName = "Rose", TotalCoins = 10, DedupeKey = "evt_a" };
    var cloud2 = new StreamEvent { Type = EventTypes.Gift, FromCloud = true, User = "v", GiftId = "5655", GiftName = "Rose", TotalCoins = 3, DedupeKey = "evt_b" };
    Eq(DecisionKind.Play, r.Evaluate(cloud1, s, _ => 0).Kind);
    Eq(DecisionKind.ComboRemainder, r.Evaluate(cloud2, s, _ => 0).Kind);
    var follow = s.Triggers.First(t => t.EventType == EventTypes.Follow);
    Eq(DecisionKind.QueueLimit, r.Evaluate(new StreamEvent { Type = EventTypes.Follow, User = "z", DedupeKey = "f9" }, s, id => id == follow.Id ? 3 : 0).Kind);
});

TestSync("Regelbouwer: waarschuwt voor overlap en gaten", () =>
{
    var s = DefaultSettings();
    Eq(0, RuleEngine.ValidateGiftRules(s).Count, "standaardregels zijn netjes");
    s.Triggers.First(t => t.Id == "tf-199").MinCoins = 150;
    True(RuleEngine.ValidateGiftRules(s).Any(w => w.Contains("overlappen")), "overlap gemeld");
    s.Triggers.First(t => t.Id == "tf-199").MinCoins = 199;
    s.Triggers.First(t => t.Id == "tf-incomingadjuzt").MinCoins = 250;
    True(RuleEngine.ValidateGiftRules(s).Any(w => w.Contains("Gat")), "gat gemeld");
});

// ---------------------------------------------------------------- Opslag

TestSync("Opslag: settings.json van versie 2.0 wordt omgezet", () =>
{
    var dir = TempDir();
    File.WriteAllText(Path.Combine(dir, "settings.json"), """
    {
      "BetterTokUrl": "ws://127.0.0.1:21215/",
      "GoveeIp": "192.168.1.42",
      "GoveeSku": "H619E",
      "GoveeName": "Govee LED-strip",
      "Rules": [
        { "EventName": "follow", "MatchText": "", "DisplayName": "Follow blauw", "ColorHex": "#3478F6", "Brightness": 90, "Flashes": 2, "FlashDurationMs": 400, "Enabled": true },
        { "EventName": "gift", "MatchText": "Rose", "DisplayName": "Rose", "ColorHex": "#FF3B5C", "Brightness": 80, "Flashes": 1, "FlashDurationMs": 500, "Enabled": false }
      ]
    }
    """);
    var store = new SettingsStore(dir);
    var s = store.Load();
    True(store.Migrated, "gemigreerd");
    Eq("ws://127.0.0.1:21215/", s.BetterTok.LocalUrl);
    Eq("192.168.1.42", s.Devices.Single().Ip);
    var follow = s.Triggers.First(t => t.Name == "Follow blauw");
    var show = s.FindShow(follow.ShowId)!;
    Eq("#3478F6", show.Steps[0].ColorHex);
    Eq(2, show.Steps[0].Flashes);
    Eq(800, show.Steps[0].DurationMs);
    var rose = s.Triggers.First(t => t.Name == "Rose");
    Eq("Rose", rose.GiftNames);
    Eq(false, rose.Enabled);
    Eq(Presets.AllKeys.Count, s.Shows.Count(x => x.IsPreset), "presets toegevoegd");
    var text = File.ReadAllText(Path.Combine(dir, "settings.json"));
    True(!text.Contains("\"Rules\""), "oude velden verwijderd na opslaan");
    store.Dispose();
});

TestSync("Opslag: alles blijft bewaard na herstart", () =>
{
    var dir = TempDir();
    var a = new SettingsStore(dir);
    var s = a.Load();
    var show = new LightShow { Name = "Mijn show", Repeats = 3, Steps = new ObservableCollection<LightStep> { LightStep.Color("#112233", 700, 55, 3, 0) } };
    s.Shows.Add(show);
    s.Triggers.Add(new EventTrigger { Name = "Lion", EventType = EventTypes.Gift, GiftNames = "Lion", ShowId = show.Id, Priority = 5, CooldownSeconds = 7 });
    s.Devices.Add(new GoveeDeviceConfig { Name = "Bureau", Ip = "10.0.0.5", Enabled = false });
    s.General.SafeMode = true;
    s.Lighting.FlashMode = FlashMode.Black;
    s.Dashboard.VisibleStats = new() { "coins", "likes" };
    Eq(true, a.SaveNow(), "opgeslagen");
    a.Dispose();

    var b = new SettingsStore(dir);
    var t = b.Load();
    var show2 = t.Shows.First(x => x.Name == "Mijn show");
    Eq(3, show2.Repeats);
    Eq("#112233", show2.Steps[0].ColorHex);
    Eq(3, show2.Steps[0].Flashes);
    var lion = t.Triggers.First(x => x.Name == "Lion");
    Eq(show2.Id, lion.ShowId);
    Eq(7, lion.CooldownSeconds);
    Eq(false, t.Devices.First(d => d.Name == "Bureau").Enabled);
    Eq(true, t.General.SafeMode);
    Eq(FlashMode.Black, t.Lighting.FlashMode);
    Eq("coins,likes", string.Join(",", t.Dashboard.VisibleStats));
    b.Dispose();
});

Test("Opslag: automatisch opslaan na een wijziging", async () =>
{
    var dir = TempDir();
    var store = new SettingsStore(dir);
    var s = store.Load();
    var saved = 0;
    store.Saved += (ok, _) => { if (ok) saved++; };
    s.Triggers[0].Name = "Hernoemd";
    await WaitFor(() => saved > 0, 3000, "auto-save");
    True(File.ReadAllText(store.SettingsPath).Contains("Hernoemd"), "wijziging staat in bestand");
    store.Dispose();
});

TestSync("Opslag: beschadigd bestand → back-up en waarschuwing", () =>
{
    var dir = TempDir();
    File.WriteAllText(Path.Combine(dir, "settings.json"), "{ dit is geen json");
    var store = new SettingsStore(dir);
    store.Load();
    True(store.LoadWarning != null, "waarschuwing");
    True(Directory.GetFiles(dir, "settings.json.kapot-*").Length == 1, "back-up gemaakt");
    store.Dispose();
});

TestSync("Opslag: API-key wordt niet als leesbare tekst bewaard", () =>
{
    var p = SecretProtector.Protect("btk_live_abcdef123456");
    True(!p.Contains("btk_live_abcdef123456"), "niet leesbaar");
    Eq("btk_live_abcdef123456", SecretProtector.Unprotect(p));
    Eq("btk_live_••••••••3456", SecretProtector.Mask("btk_live_abcdef123456"));
});

// ---------------------------------------------------------------- Govee + engine (nagebootste lamp)

const int ScanPort = 24001, ListenPort = 24002, ControlPort = 24003;
GoveeLanClient NewGovee()
{
    var g = new GoveeLanClient { ScanPort = ScanPort, ListenPort = ListenPort, ControlPort = ControlPort, UseMulticast = false, CommandDelayMs = 30 };
    g.ExtraScanTargets.Add(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, ScanPort));
    return g;
}

Test("Govee: zoeken, status opvragen en bedienen via LAN-protocol", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var found = await govee.DiscoverAsync(800);
    Eq(1, found.Count, "gevonden");
    Eq("H619E", found[0].Sku);
    Eq(lamp.Mac, found[0].Mac);
    var status = await govee.GetStatusAsync("127.0.0.1", 1500);
    True(status != null, "status ontvangen");
    Eq(40, status!.Brightness);
    await govee.ColorAsync("127.0.0.1", 10, 20, 30);
    await govee.BrightnessAsync("127.0.0.1", 77);
    await Task.Delay(100);
    Eq((10, 20, 30), lamp.Color);
    Eq(77, lamp.Brightness);
    lamp.RespondToStatus = false;
    Eq(null, await govee.GetStatusAsync("127.0.0.1", 600), "geen antwoord → null");
});

Test("Engine: Follow-preset = 2× blauw knipperen, timing klopt", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, FlashMode = FlashMode.PowerToggle };
    var engine = new LightShowEngine(govee, () => opts);
    var frames = new List<LightFrame>();
    engine.Frame += f => { lock (frames) frames.Add(f); };
    var sw = Stopwatch.StartNew();
    await engine.PlayAsync(Presets.Create(Presets.Follow), new[] { "127.0.0.1" }, CancellationToken.None);
    sw.Stop();
    await Task.Delay(100);
    var colors = lamp.ColorHistory();
    Eq(2, colors.Count(c => c == "#3478F6"), "2 flitsen, laatste blijft staan");
    True(lamp.Commands.Count(c => c.cmd == "turn" && c.data.GetProperty("value").GetInt32() == 0) >= 1, "lamp gaat tussendoor uit");
    True(sw.ElapsedMilliseconds is >= 2300 and < 3000, $"duur {sw.ElapsedMilliseconds} ms ≈ 2400 ms");
    True(frames.Count >= 3, "preview kreeg frames");
});

Test("Engine: overgang (fade) stuurt tussenkleuren", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, MinChangeMs = 100 };
    var engine = new LightShowEngine(govee, () => opts);
    var show = new LightShow { Steps = new ObservableCollection<LightStep> { LightStep.Color("#000000", 200), LightStep.Color("#FF0000", 700, transitionMs: 600) } };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(100);
    var reds = lamp.ColorHistory().Skip(1).ToList();
    True(reds.Count >= 3, $"meerdere tussenstappen ({reds.Count}), rustig genoeg voor de strip");
    Eq("#FF0000", reds.Last());
});

Test("Engine: toestand van vóór de show wordt hersteld", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    govee.StartListener();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, RestoreMode = RestoreMode.Previous };
    var engine = new LightShowEngine(govee, () => opts);
    var ips = new[] { "127.0.0.1" };
    var baseline = await engine.CaptureAsync(ips);
    Eq(1, baseline.States.Count, "baseline");
    await engine.PlayAsync(Presets.Create(Presets.Like), ips, CancellationToken.None);
    await engine.RestoreAsync(baseline, ips);
    await Task.Delay(150);
    Eq((255, 255, 255), lamp.Color, "kleur terug");
    Eq(40, lamp.Brightness, "helderheid terug");
});

Test("Engine: Police wisselt rood/blauw in een tempo dat de strip aankan", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 80 };
    Eq(FlashMode.Black, opts.FlashMode, "standaard snelle modus");
    var engine = new LightShowEngine(govee, () => opts);
    var police = Presets.Create(Presets.Police);
    police.Repeats = 1;
    var sw = Stopwatch.StartNew();
    await engine.PlayAsync(police, new[] { "127.0.0.1" }, CancellationToken.None);
    sw.Stop();
    await Task.Delay(150);
    var colors = lamp.ColorHistory();
    Eq(2, colors.Count(c => c == "#FF0000"), "rood 2×");
    Eq(2, colors.Count(c => c == "#0033FF"), "blauw 2×");
    Eq(1, colors.Count(c => c == "#FFFFFF"), "witte klap");
    Eq(0, lamp.Commands.Count(c => c.cmd == "turn" && c.data.GetProperty("value").GetInt32() == 0), "geen trage uit/aan-commando's");
    True(Math.Abs(sw.ElapsedMilliseconds - police.TotalDurationMs) < 250, $"timing {sw.ElapsedMilliseconds} ≈ {police.TotalDurationMs} ms");
});

TestSync("Presets: geen flitsfase sneller dan de standaard snelheidslimiet", () =>
{
    var limit = new LightingOptions().MinChangeMs * 0.8;
    foreach (var key in Presets.AllKeys.Where(k => !k.StartsWith("song-")))
        foreach (var st in Presets.Create(key).Steps)
        {
            var phase = st.Flashes > 1 ? st.DurationMs / (double)st.Flashes * 0.45 : st.DurationMs;
            True(phase >= limit, $"{key}: fase {phase:0} ms < {limit:0} ms");
        }
});

TestSync("Song-shows: alle 50 aanwezig (47 dono + 3 binnenkomst), lengte gelijk aan de sound, uitvoerbaar", () =>
{
    var expected = new Dictionary<string, double>
    {
        ["song-runaway"] = 56.79, ["song-numb"] = 38.35, ["song-justthewayyouare"] = 27.74, ["song-mirror"] = 73.35,
        ["song-shivers"] = 81.74, ["song-microwave"] = 16.67, ["song-mysterybag"] = 18.96, ["song-krachwhore"] = 53.58,
        ["song-numbepic"] = 47.54, ["song-nevercomingdown"] = 43.81, ["song-surgingsparks"] = 24.06, ["song-moveit"] = 18.96,
        ["song-somebody"] = 86.83, ["song-sweetzaagoline"] = 19.44, ["song-kickpong"] = 34.77,
        ["song-c4"] = 42.79, ["song-cancan"] = 29.23, ["song-dualdamage"] = 35.57, ["song-elsonidito"] = 24.58, ["song-f1hardstyle"] = 25.78, ["song-feelinhigh"] = 34.51, ["song-fireflies"] = 65.72, ["song-fuckthehaters"] = 29.6, ["song-hitthegas"] = 33.67, ["song-incomingadjuzt"] = 35.66, ["song-onekiss"] = 29.91, ["song-outsiders"] = 28.86, ["song-partyrock"] = 22.31, ["song-pyrotechnik"] = 26.67, ["song-sogoodtobebad"] = 67.0, ["song-soincredible"] = 26.02, ["song-titanium"] = 51.38,
        ["song-banger"] = 28.5, ["song-boa"] = 19.7, ["song-burningskies"] = 27.64, ["song-christmaslunos"] = 40.75, ["song-citylights"] = 34.13, ["song-deadlyguns"] = 13.54, ["song-helpless"] = 29.71, ["song-imaginary"] = 31.97, ["song-moveitfull"] = 21.8, ["song-oceans"] = 27.08, ["song-paradise"] = 22.65, ["song-pumpit"] = 35.7, ["song-savetik"] = 27.11, ["song-sound2708"] = 24.83, ["song-twilightzone"] = 46.21,
        ["song-thomas"] = 28.4, ["song-diego"] = 31.97
    };
    Eq(50, SongShows.All.Length, "één show per sound");
    foreach (var (key, seconds) in expected)
    {
        var show = Presets.Create(key);
        True(show.Name.StartsWith("♪ "), key + " naam");
        True(Math.Abs(show.TotalDurationMs / 1000.0 - seconds) < 0.1, $"{key}: {show.TotalDurationMs} ms ≠ {seconds} s");
        True(show.Steps.Skip(1).SkipLast(1).All(s => s.DurationMs >= 550), key + ": geen wissel sneller dan ±550 ms (de strip pakt anders niet elke kleur)");
        Eq(0, show.Steps.Count(s => s.IsSplit), key + ": geen helft/helft");
        var rate = show.Steps.Count / seconds;
        True(rate >= 0.6 && rate <= 1.8, $"{key}: {rate:0.0} wissels per seconde (doel ±1, nooit sneller dan de strip)");
        True(show.Steps.Skip(1).Count(s => s.ColorHex == "#000000") <= show.Steps.Count * 0.15, key + ": zwarte stukjes, maar niet te veel");
    }
    var s = DefaultSettings();
    Eq(50, s.Shows.Count(x => x.PresetKey.StartsWith("song-")), "staan in de lijst met lichtshows");
});

TestSync("Binnenkomst Thomas is gezellig: warme kleuren, zachte overgangen, geen wit, zwart of strobe", () =>
{
    True(Presets.CozySongs.Contains("song-thomas"), "Thomas staat bij de gezellige shows");
    // wie de rave-versie al had (versie 27), krijgt de gezellige
    var old = DefaultSettings(); var th = old.Shows.First(x => x.PresetKey == "song-thomas");
    th.Steps.Clear(); th.Steps.Add(LightStep.Color("#FFFFFF", 100)); old.Version = 27; SettingsStore.Migrate(old);
    Eq(0, old.Shows.First(x => x.PresetKey == "song-thomas").Steps.Count(st => st.ColorHex == "#FFFFFF"), "oude rave-versie vervangen");
    foreach (var fast in new[] { true, false })
    {
        var show = Presets.Create("song-thomas", fast);
        Eq(0, show.Steps.Count(st => st.ColorHex is "#FFFFFF" or "#000000"), (fast ? "snel" : "veilig") + ": geen wit of zwart");
        Eq(0, show.Steps.Count(st => st.Flashes > 1), "geen strobe");
        True(show.Steps.All(st => st.TransitionMs > 0), "overal een zachte overgang");
        True(Math.Abs(show.TotalDurationMs - 28395) <= 5, $"precies zo lang als de sound ({show.TotalDurationMs} ms)");
        True(show.Steps.Count / 28.4 <= 1.8, "rustig tempo, geen geflits");
    }
    True(Presets.Create("song-thomas", true).Steps.Count > Presets.Create("song-thomas", false).Steps.Count, "snelle versie gaat in het refrein op elke beat mee");
});

TestSync("Song-shows: opeenvolgende kleuren verschillen sterk (≥ 100°) en er zijn witte flitsen", () =>
{
    static double Hue(string hex)
    {
        ColorUtil.TryParseHex(hex, out var r, out var g, out var b);
        double R = r / 255.0, G = g / 255.0, B = b / 255.0, max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B)), d = max - min;
        if (d == 0) return 0;
        var h = max == R ? 60 * ((G - B) / d % 6) : max == G ? 60 * ((B - R) / d + 2) : 60 * ((R - G) / d + 4);
        return h < 0 ? h + 360 : h;
    }
    foreach (var song in SongShows.All.Where(x => !Presets.CozySongs.Contains(x.Key) && !Presets.ExactSongs.Contains(x.Key)))   // gezellige shows: zie aparte test
    {
        var show = Presets.Create(song.Key);
        var colored = show.Steps.Where(st => st.ColorHex is not ("#FFFFFF" or "#000000")).Select(st => st.ColorHex).ToList();
        for (var i = 1; i < colored.Count; i++)
        {
            if (colored[i] == colored[i - 1]) continue;
            var dist = Math.Abs(Hue(colored[i]) - Hue(colored[i - 1])) % 360;
            dist = Math.Min(dist, 360 - dist);
            True(dist >= 100, $"{song.Key}: {colored[i - 1]} → {colored[i]} lijkt te veel op elkaar ({dist:0}°)");
        }
        var flashes = show.Steps.Count(st => st.ColorHex == "#FFFFFF");
        True(flashes >= 1, $"{song.Key}: geen witte klap op de drop");
        True(colored.Distinct().Count() >= 5, $"{song.Key}: te weinig verschillende kleuren");
    }
});

TestSync("Opslag: versie 9 → 10: Rave-varianten weg, koppelingen omgezet, 4 wissels/s, geen helft/helft", () =>
{
    var s = new AppSettings { Version = 9 };
    s.Lighting.MinChangeMs = 300;
    s.Lighting.SegmentEffects = true;
    s.Shows.Add(Presets.Create("song-numb"));
    s.Shows.Add(new LightShow { Id = "preset-song-numb-rave", Name = "♪ Numb · Rave", PresetKey = "song-numb-rave" });
    s.Triggers.Add(new EventTrigger { Name = "eigen", EventType = EventTypes.Gift, GiftNames = "Rose", ShowId = "preset-song-numb-rave" });
    SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(0, s.Shows.Count(x => x.PresetKey.EndsWith("-rave")), "Rave-shows weg");
    Eq("preset-song-numb", s.Triggers.Single(t => t.Name == "eigen").ShowId, "koppeling omgezet");
    Eq(550, s.Lighting.MinChangeMs, "versie 12 zet de limiet op 550 ms");
    Eq(false, s.Lighting.SegmentEffects);
});

TestSync("Opslag: versie 11 → 12: limiet 550 ms, songs en presets vernieuwd, eigen tragere limiet blijft", () =>
{
    var s = new AppSettings { Version = 11 };
    s.Lighting.MinChangeMs = 250;
    var police = Presets.Create(Presets.Police); police.Steps[0].DurationMs = 320; s.Shows.Add(police);
    var song = Presets.Create("song-numb"); song.Steps.Add(LightStep.Color("#FF0000", 100, 100, 1, 0)); s.Shows.Add(song);
    SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(550, s.Lighting.MinChangeMs);
    Eq(600, s.Shows.Single(x => x.PresetKey == Presets.Police).Steps[0].DurationMs, "Police vernieuwd");
    Eq(Presets.Create("song-numb").Steps.Count, s.Shows.Single(x => x.PresetKey == "song-numb").Steps.Count, "song vernieuwd");
    var t = new AppSettings { Version = 11 }; t.Lighting.MinChangeMs = 800;
    SettingsStore.Migrate(t);
    Eq(800, t.Lighting.MinChangeMs, "eigen tragere instelling blijft");
});

TestSync("Opslag: versie 3 → 4 zet snelle flitsmodus aan en vernieuwt Police", () =>
{
    var s = new AppSettings { Version = 3 };
    s.Lighting.FlashMode = FlashMode.PowerToggle;
    var oldPolice = Presets.Create(Presets.Police);
    oldPolice.Steps = new ObservableCollection<LightStep> { LightStep.Color("#FF1A1A", 700, flashes: 3) };
    s.Shows.Add(oldPolice);
    SettingsStore.Migrate(s);
    Eq(FlashMode.Black, s.Lighting.FlashMode);
    Eq(35, s.Version);
    True(s.Shows.Single(x => x.PresetKey == Presets.Police).Steps.Count > 1, "Police vernieuwd");
});

Test("Song-show ‘Turn on the microwave’ volledig afgespeeld: timing loopt niet weg", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 80 };
    var engine = new LightShowEngine(govee, () => opts);
    var show = Presets.Create("song-microwave");
    var starts = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
    var sw = Stopwatch.StartNew();
    engine.Frame += f => starts.TryAdd(f.StepIndex, sw.ElapsedMilliseconds);
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    var total = sw.ElapsedMilliseconds;
    True(Math.Abs(total - show.TotalDurationMs) < 200, $"duur {total} ms ≈ {show.TotalDurationMs} ms");
    // elke stap begint op zijn geplande moment (geen opstapelende vertraging)
    long planned = 0; var worst = 0L;
    for (var i = 0; i < show.Steps.Count; i++)
    {
        if (i > 0 && starts.TryGetValue(i, out var at)) worst = Math.Max(worst, Math.Abs(at - planned));
        planned += show.Steps[i].DurationMs;
    }
    True(worst < 120, $"grootste afwijking per stap {worst} ms");
    Console.WriteLine($"      (song-show: {show.Steps.Count} stappen, {lamp.Commands.Count} UDP-commando's, max. afwijking {worst} ms)");
});

TestSync("Govee: segmentpakket (ptReal) heeft juiste opbouw, masker en checksum", () =>
{
    var p = GoveeLanClient.SegmentPacket(0x00, 0x33, 0xFF, GoveeLanClient.SecondHalfMask(15));
    Eq(20, p.Length);
    Eq((byte)0x33, p[0]); Eq((byte)0x05, p[1]); Eq((byte)0x15, p[2]); Eq((byte)0x01, p[3]);
    Eq((byte)0x33, p[5]); Eq((byte)0xFF, p[6]);
    Eq(0b0111_1111_1000_0000, GoveeLanClient.SecondHalfMask(15), "segment 8 t/m 15");
    byte x = 0; for (var i = 0; i < 19; i++) x ^= p[i];
    Eq(x, p[19], "checksum");
});

Test("Engine: helft/helft – 1 lamp via segmenten, 2 lampen elk een eigen kleur", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var lamp2 = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort, "127.0.0.2");
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, SegmentEffects = true, SegmentCount = 15, MinChangeMs = 100 };
    var engine = new LightShowEngine(govee, () => opts);
    var show = new LightShow { Steps = new ObservableCollection<LightStep> { LightStep.Split("#FF0000", "#0000FF", 500) } };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(100);
    Eq("#FF0000", lamp.ColorHistory().Last(), "hele strip rood");
    var pt = lamp.Commands.Single(c => c.cmd == "ptReal");
    var bytes = Convert.FromBase64String(pt.data.GetProperty("command")[0].GetString()!);
    Eq((byte)0xFF, bytes[6], "tweede helft blauw");
    lamp.Reset();
    await engine.PlayAsync(show, new[] { "127.0.0.1", "127.0.0.2" }, CancellationToken.None);
    await Task.Delay(100);
    Eq("#FF0000", lamp.ColorHistory().Last(), "lamp 1 rood");
    Eq("#0000FF", lamp2.ColorHistory().Last(), "lamp 2 blauw");
    Eq(0, lamp.Commands.Count(c => c.cmd == "ptReal"), "met 2 lampen geen segmenten nodig");
});

Test("Engine: snelheidslimiet dunt Rave uit tot wat de strip aankan, beats blijven", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, MinChangeMs = 300 };
    var engine = new LightShowEngine(govee, () => opts);
    // 160 BPM: klap op de beat (375 ms) + halve-beat-flits ertussen
    var show = new LightShow();
    for (var i = 0; i < 8; i++) { show.Steps.Add(LightStep.Color(i % 2 == 0 ? "#FF0000" : "#00FF00", 188)); show.Steps.Add(LightStep.Color("#0000FF", 187)); }
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(100);
    var times = lamp.Commands.Where(c => c.cmd == "colorwc").Select(c => c.at).ToList();
    var gaps = times.Zip(times.Skip(1), (x, y) => (y - x).TotalMilliseconds).ToList();
    True(gaps.All(g => g >= 230), "nooit sneller dan de limiet (min " + gaps.Min().ToString("0") + " ms)");
    var colors = lamp.ColorHistory();
    Eq(0, colors.Count(c => c == "#0000FF"), "tussenflitsen overgeslagen");
    Eq(8, colors.Count(c => c is "#FF0000" or "#00FF00"), "alle 8 beats doorgekomen");
});

Test("Updates: nieuwere release vinden, downloaden, controlecode checken, uitpakken, vervangscript", async () =>
{
    var dir = TempDir();
    // Nep-release: zip met StreamLightControl.exe + sha256
    var zipSrc = Path.Combine(dir, "src"); Directory.CreateDirectory(Path.Combine(zipSrc, "app"));
    File.WriteAllText(Path.Combine(zipSrc, "app", "StreamLightControl.exe"), "nieuwe exe");
    var zipPath = Path.Combine(dir, "pkg.zip");
    System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(zipSrc, "app"), zipPath);
    var zipBytes = File.ReadAllBytes(zipPath);
    var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zipBytes)).ToLowerInvariant();
    var badSha = false;
    var http = new System.Net.HttpListener();
    http.Prefixes.Add("http://127.0.0.1:21299/");
    http.Start();
    _ = Task.Run(async () =>
    {
        while (http.IsListening)
        {
            System.Net.HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); } catch { return; }
            var path = ctx.Request.Url!.AbsolutePath;
            byte[] body = path switch
            {
                "/repos/naam/slc/releases/latest" => System.Text.Encoding.UTF8.GetBytes("""
                    {"tag_name":"v9.4.1","draft":false,"prerelease":false,"body":"Nieuwe shows","published_at":"2026-11-11T12:00:00Z",
                     "assets":[{"name":"StreamLightControl-9.4.1-win-x64.zip","browser_download_url":"http://127.0.0.1:21299/dl/pkg.zip"},
                               {"name":"StreamLightControl-9.4.1-win-x64.zip.sha256","browser_download_url":"http://127.0.0.1:21299/dl/pkg.sha"}]}
                    """),
                "/dl/pkg.zip" => zipBytes,
                "/dl/pkg.sha" => System.Text.Encoding.ASCII.GetBytes(badSha ? new string('0', 64) : sha),
                _ => Array.Empty<byte>()
            };
            ctx.Response.StatusCode = body.Length == 0 ? 404 : 200;
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
    });
    try
    {
        var svc = new UpdateService(dir) { ApiBase = "http://127.0.0.1:21299" };
        var info = await svc.CheckAsync("naam/slc", new Version(3, 1, 0));
        True(info != null, "nieuwere versie gevonden");
        Eq(new Version(9, 4, 1), info!.Version);
        Eq(null, await svc.CheckAsync("naam/slc", new Version(9, 4, 1)), "zelfde versie → geen update");
        var files = await svc.DownloadAsync(info);
        Eq("nieuwe exe", File.ReadAllText(Path.Combine(files, "StreamLightControl.exe")));
        badSha = true;
        var rejected = false;
        try { await svc.DownloadAsync(info); } catch (InvalidDataException) { rejected = true; }
        True(rejected, "beschadigde download wordt geweigerd");
        var script = File.ReadAllText(UpdateService.WriteApplyScript(files, @"C:\Users\x\Desktop\Stream Light Control", 1234, "StreamLightControl.exe", Path.Combine(dir, "u")));
        True(script.Contains("Wait-Process -Id 1234") && script.Contains("Copy-Item") && script.Contains("--updated"), "vervangscript");
        Eq(new Version(3, 2, 0), UpdateService.ParseTag("v3.2.0"));
        Eq(false, UpdateService.CanSelfUpdate(Path.Combine(dir, "bin", "Debug")).ok, "niet vanuit Visual Studio");
        var gone = false;
        try { await svc.CheckAsync("naam/bestaatniet", new Version(1, 0, 0)); } catch (InvalidOperationException) { gone = true; }
        True(gone, "duidelijke fout als er geen release is");
    }
    finally { http.Stop(); http.Close(); }
});

// ---------------------------------------------------------------- Wachtrij

Test("Wachtrij: prioriteit, verwijderen, verplaatsen, leegmaken, limiet", async () =>
{
    using var govee = NewGovee();
    var engine = new LightShowEngine(govee, () => new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, RestoreMode = RestoreMode.None });
    var qopt = new QueueOptions { MaxLength = 4, InOrder = false };   // prioriteit-modus
    using var q = new AutomationQueue(engine, () => new[] { "127.0.0.1" }, () => qopt);
    var finished = new System.Collections.Concurrent.ConcurrentQueue<(string, FinishReason)>();
    q.Finished += (i, r, _) => finished.Enqueue((i.User, r));
    q.StopCurrent(); // gepauzeerd: niets wordt afgespeeld
    q.Start();
    var show = Presets.Create(Presets.Like);
    var a = q.Enqueue(show, 2, "a", "follow", "t1", QueueSource.Event, false);
    var b = q.Enqueue(show, 4, "b", "gift", "t2", QueueSource.Event, false);
    var c = q.Enqueue(show, 2, "c", "follow", "t1", QueueSource.Event, false);
    Eq("b,a,c", string.Join(",", q.PendingSnapshot().Select(x => x.User)), "hoogste prioriteit eerst");
    Eq(2, q.CountForTrigger("t1"));
    q.Move(c.Id, -1);
    Eq("b,c,a", string.Join(",", q.PendingSnapshot().Select(x => x.User)), "omhoog verplaatst");
    q.SetPriority(a.Id, 5);
    Eq("a,b,c", string.Join(",", q.PendingSnapshot().Select(x => x.User)), "prioriteit aangepast");
    q.Enqueue(show, 3, "d", "share", "t3", QueueSource.Event, false);
    q.Enqueue(show, 1, "e", "like", "t4", QueueSource.Event, false); // wachtrij vol (4) → laagste valt af
    Eq(4, q.PendingSnapshot().Count);
    True(finished.Any(f => f == ("e", FinishReason.Dropped)), "laagste prioriteit afgevallen");
    Eq(true, q.Remove(b.Id));
    Eq("a,d,c", string.Join(",", q.PendingSnapshot().Select(x => x.User)));
    q.Clear();
    Eq(0, q.PendingSnapshot().Count);
    await Task.CompletedTask;
});

Test("Wachtrij: overslaan, onderbreken en stoppen werken tijdens afspelen", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var engine = new LightShowEngine(govee, () => new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, RestoreMode = RestoreMode.None });
    using var q = new AutomationQueue(engine, () => new[] { "127.0.0.1" }, () => new QueueOptions { GapMs = 0, InOrder = false });
    var finished = new System.Collections.Concurrent.ConcurrentQueue<(string user, FinishReason r)>();
    q.Finished += (i, r, _) => finished.Enqueue((i.User, r));
    q.Start();
    var longShow = new LightShow { Name = "Lang", Steps = new ObservableCollection<LightStep> { LightStep.Color("#00FF00", 5000) } };
    q.Enqueue(longShow, 2, "lang1", "follow", "t", QueueSource.Event, false);
    await WaitFor(() => q.Current != null, 2000, "start");
    q.SkipCurrent();
    await WaitFor(() => finished.Any(f => f.user == "lang1"), 2000, "overgeslagen");
    Eq(FinishReason.Skipped, finished.First(f => f.user == "lang1").r);

    q.Enqueue(longShow, 2, "lang2", "follow", "t", QueueSource.Event, false);
    await WaitFor(() => q.Current?.User == "lang2", 2000, "lang2 speelt");
    q.Enqueue(Presets.Create(Presets.Like), 5, "groot", "gift", "g", QueueSource.Event, interrupt: true);
    await WaitFor(() => finished.Any(f => f.user == "groot"), 3000, "groot afgespeeld");
    Eq(FinishReason.Interrupted, finished.First(f => f.user == "lang2").r);
    Eq(FinishReason.Completed, finished.First(f => f.user == "groot").r);

    q.Enqueue(longShow, 2, "lang3", "follow", "t", QueueSource.Event, false);
    await WaitFor(() => q.Current?.User == "lang3", 2000, "lang3 speelt");
    q.StopAll();
    await WaitFor(() => finished.Any(f => f.user == "lang3"), 2000, "gestopt");
    Eq(FinishReason.Stopped, finished.First(f => f.user == "lang3").r);
});

Test("Wachtrij achter elkaar (standaard): nooit door elkaar, volgorde van binnenkomst, ook bij hoge prioriteit", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var engine = new LightShowEngine(govee, () => new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, RestoreMode = RestoreMode.None });
    var qopt = new QueueOptions { GapMs = 0 };
    Eq(true, qopt.InOrder, "standaard aan");
    using var q = new AutomationQueue(engine, () => new[] { "127.0.0.1" }, () => qopt);
    var order = new System.Collections.Concurrent.ConcurrentQueue<(string user, FinishReason r)>();
    q.Finished += (i, r, _) => order.Enqueue((i.User, r));
    q.Start();
    LightShow Show(int ms) => new() { Name = "S", Steps = new ObservableCollection<LightStep> { LightStep.Color("#00FF00", ms) } };
    q.Enqueue(Show(700), 2, "titanium", "gift", "a", QueueSource.Event, false);
    await WaitFor(() => q.Current?.User == "titanium", 2000, "titanium speelt");
    q.Enqueue(Show(300), 5, "mega", "gift", "b", QueueSource.Event, interrupt: true);      // kritiek + onderbreken
    q.Enqueue(Show(300), 3, "tip", "tip", "c", QueueSource.Event, false);
    Eq("mega,tip", string.Join(",", q.PendingSnapshot().Select(x => x.User)), "volgorde van binnenkomst");
    await WaitFor(() => order.Count == 3, 4000, "alle drie klaar");
    Eq("titanium,mega,tip", string.Join(",", order.Select(o => o.user)));
    True(order.All(o => o.r == FinishReason.Completed), "niets onderbroken");
});

Test("Wachtrij: show wacht op de sound (na de animatie) en haalt een paar seconden achterstand in", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var engine = new LightShowEngine(govee, () => new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, RestoreMode = RestoreMode.None });
    using var q = new AutomationQueue(engine, () => new[] { "127.0.0.1" }, () => new QueueOptions { GapMs = 0 });
    var started = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
    var done = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
    q.Started += i => started[i.User] = DateTime.UtcNow;
    q.Finished += (i, r, _) => done[i.User] = DateTime.UtcNow;
    q.Start();
    var show = new LightShow { Name = "S", Steps = new ObservableCollection<LightStep> { LightStep.Color("#FF0000", 600), LightStep.Color("#00FF00", 1400) } };
    // shout-out: animatie van 0,8 s → show begint pas daarna
    var t0 = DateTime.UtcNow;
    q.Enqueue(show, 3, "shoutout", "tip", "s", QueueSource.Event, false, null, t0.AddMilliseconds(800), 2000);
    await WaitFor(() => done.ContainsKey("shoutout"), 5000, "shout-out klaar");
    var wait = (started["shoutout"] - t0).TotalMilliseconds;
    True(wait >= 750 && wait < 1100, $"begint na de animatie ({wait:0} ms)");
    // tip die 1,2 s geleden begon (polling): show begint 1,2 s ver, dus is ~0,8 s later klaar
    var t1 = DateTime.UtcNow;
    q.Enqueue(show, 3, "laat", "tip", "s", QueueSource.Event, false, null, t1.AddMilliseconds(-1200), 1500);
    await WaitFor(() => done.ContainsKey("laat"), 5000, "late tip klaar");
    var len = (done["laat"] - t1).TotalMilliseconds;
    True(len > 600 && len < 1300, $"achterstand ingehaald ({len:0} ms in plaats van 2000)");
    // meer dan 3 s te laat: gewoon vooraan beginnen
    var t2 = DateTime.UtcNow;
    q.Enqueue(show, 3, "heel laat", "tip", "s", QueueSource.Event, false, null, t2.AddSeconds(-10), 1500);
    await WaitFor(() => done.ContainsKey("heel laat"), 5000, "heel late tip klaar");
    True((done["heel laat"] - t2).TotalMilliseconds > 1800, "hele show afgespeeld");
});

// ---------------------------------------------------------------- BetterTok verbinding

Test("BetterTok Local: poortscan, events ontvangen en automatisch opnieuw verbinden", async () =>
{
    using var server = new FakeBetterTokServer(21292);
    var errors = new ErrorCenter();
    using var client = new BetterTokClient(errors) { LocalPortsOverride = new[] { 21290, 21291, 21292 } };
    var events = new List<StreamEvent>();
    client.EventReceived += e => { lock (events) events.Add(e); };
    var ok = await client.ConnectAsync(new BetterTokOptions { LocalUrl = "ws://127.0.0.1:21290", ScanPorts = true, AutoReconnect = true }, "");
    True(ok, "verbonden");
    Eq(ConnectionState.Connected, client.State);
    True(client.ConnectedUrl!.Contains("21292"), "juiste poort gevonden");
    await server.SendAsync("{\"event\":\"follow\",\"data\":{\"uniqueId\":\"x\"}}");
    await WaitFor(() => events.Count == 1, 2000, "event ontvangen");
    await server.DropConnectionAsync();
    await WaitFor(() => client.State == ConnectionState.Reconnecting, 3000, "reconnect gestart");
    await WaitFor(() => client.State == ConnectionState.Connected && server.Connections >= 2, 6000, "opnieuw verbonden");
    await server.SendAsync("{\"event\":\"share\",\"data\":{\"uniqueId\":\"y\"}}");
    await WaitFor(() => events.Count == 2, 2000, "event na reconnect");
});

Test("BetterTok Local: duidelijke fout als BetterTok niet draait", async () =>
{
    var errors = new ErrorCenter();
    using var client = new BetterTokClient(errors) { LocalPortsOverride = new[] { 21280, 21281 } };
    var ok = await client.ConnectAsync(new BetterTokOptions { LocalUrl = "ws://127.0.0.1:21280", AutoReconnect = false }, "");
    Eq(false, ok);
    Eq(ConnectionState.Failed, client.State);
    var e = errors.Snapshot().Single();
    Eq("bt.local.notfound", e.Key);
    True(e.Solution.Contains("Local Mode"), "oplossing noemt Local Mode");
    True(e.Detail.Contains("geweigerd") || e.Detail.Contains("refused") || e.Detail.Length > 0, "reden: " + e.Detail);
});

Test("BetterTok Cloud: Bearer-key, connected-frame, ping/pong en events", async () =>
{
    using var server = new FakeBetterTokServer(21295) { RequiredKey = "btk_live_goed", SendConnectedFrame = true };
    var errors = new ErrorCenter();
    using var client = new BetterTokClient(errors) { CloudUrlOverride = "ws://127.0.0.1:21295/" };
    var events = new List<StreamEvent>();
    client.EventReceived += e => { lock (events) events.Add(e); };
    True(await client.ConnectAsync(new BetterTokOptions { Mode = BetterTokMode.Cloud }, "btk_live_goed"), "verbonden");
    Eq("Bearer btk_live_goed", server.LastAuthorization);
    await WaitFor(() => client.CloudUsername == "mhstreams", 2000, "connected-frame verwerkt");
    var (pingOk, _) = await client.TestAsync();
    True(pingOk, "pong ontvangen");
    await server.SendAsync("{\"v\":1,\"id\":\"evt_1\",\"type\":\"gift\",\"data\":{\"viewer_username\":\"v\",\"gift_name\":\"Lion\",\"gift_count\":1,\"gift_value\":29999,\"gift_total_value\":29999}}");
    await WaitFor(() => events.Count == 1, 2000, "cloud-event");
    Eq(29999L, events[0].TotalCoins);
});

Test("BetterTok Cloud: UNAUTHORIZED → duidelijke fout en géén reconnect-lus", async () =>
{
    using var server = new FakeBetterTokServer(21296) { RequiredKey = "btk_live_goed" };
    var errors = new ErrorCenter();
    using var client = new BetterTokClient(errors) { CloudUrlOverride = "ws://127.0.0.1:21296/" };
    await client.ConnectAsync(new BetterTokOptions { Mode = BetterTokMode.Cloud, AutoReconnect = true }, "btk_live_fout");
    await WaitFor(() => client.State == ConnectionState.Failed, 3000, "status Failed");
    Eq("API-key geweigerd", client.StatusText);
    True(errors.Snapshot().Any(e => e.Key == "bt.unauthorized"), "fout in Error Center");
    await Task.Delay(2500);
    Eq(1, server.Connections, "niet opnieuw geprobeerd");

    var errors2 = new ErrorCenter();
    using var client2 = new BetterTokClient(errors2);
    Eq(false, await client2.ConnectAsync(new BetterTokOptions { Mode = BetterTokMode.Cloud }, "verkeerd"));
    Eq("bt.key.format", errors2.Snapshot().Single().Key);
});

// ---------------------------------------------------------------- DonateWave

Test("DonateWave: tips ophalen volgens de documentatie (Bearer-header, cursor pas na verwerken, dubbel/oud/onbekend genegeerd)", async () =>
{
    var http = new FakeDonateWave();
    var now = DateTime.UtcNow;
    http.Responses.Add((200, FakeDonateWave.Tip("1", "ev1", 500, now)));
    http.Responses.Add((200, FakeDonateWave.Tip("2", "ev1", 500, now)));                       // zelfde id → dubbel
    http.Responses.Add((200, FakeDonateWave.Tip("3", "ev3", 2500, now.AddMinutes(-30))));      // te oud
    http.Responses.Add((200, FakeDonateWave.Tip("4", "ev4", 1234, now, type: "payout.created"))); // onbekend type
    http.Responses.Add((200, FakeDonateWave.Tip("5", "ev5", 0, now, type: "integration.test", name: "Test")));
    http.Responses.Add((200, "{\"events\":[],\"next_cursor\":\"5\",\"poll_after_seconds\":2}"));
    var errors = new ErrorCenter();
    using var dw = new DonateWaveClient(errors, http) { BaseUrl = "https://dw.test", DelayScale = 0.01 };
    var got = new List<StreamEvent>(); var cursors = new List<string>();
    dw.EventReceived += e => { lock (got) got.Add(e); };
    dw.CursorChanged += c => { lock (cursors) { cursors.Add(c); True(got.Count >= (c == "1" ? 1 : 0), "cursor pas ná verwerken"); } };
    dw.Start("dw_evt_geheim123", "");
    await WaitFor(() => cursors.Contains("5") && http.Requests.Count >= 7, 5000, "alle antwoorden verwerkt");
    await dw.StopAsync();
    Eq(2, got.Count, "één echte tip + één test");
    Eq(EventTypes.Tip, got[0].Type); Eq(500L, got[0].TotalCoins); Eq("Supporter", got[0].DisplayName); Eq("€ 5,00", got[0].GiftName); Eq(false, got[0].IsTest);
    Eq(true, got[1].IsTest, "integration.test is een test"); Eq(500L, got[1].TotalCoins, "test zonder bedrag = € 5");
    Eq("https://dw.test/api/v1/events?after=0", http.Requests[0].Url, "eerste keer vanaf 0");
    Eq("https://dw.test/api/v1/events?after=1", http.Requests[1].Url, "daarna vanaf de cursor");
    True(http.Requests.All(r => r.Auth == "Bearer dw_evt_geheim123"), "sleutel in de Authorization-header");
    True(http.Requests.All(r => !r.Url.Contains("dw_evt")), "sleutel nooit in de URL");
    True(http.Requests.All(r => !r.HasOrigin), "geen Origin-header");
    Eq(ConnectionState.Disconnected, dw.State);
});

TestSync("DonateWave: echt antwoord van de API (zoals opgehaald op 12-11-2026) wordt goed gelezen", () =>
{
    const string body = "{\"events\":[{\"id\":\"99b4ec4e-e46f-4c07-af3b-0996585032cf\",\"data\":{\"test\":true,\"currency\":\"eur\",\"amount_cents\":500,\"display_name\":\"DonateWave test\"},\"type\":\"integration.test\",\"cursor\":\"2\",\"created_at\":\"2026-11-12T14:22:31.56423+00:00\",\"expires_at\":\"2026-11-19T14:22:31.56423+00:00\"},{\"id\":\"5d391cea-5904-4ed6-9d43-b0a9a022f06e\",\"data\":{\"test\":true,\"currency\":\"eur\",\"amount_cents\":500,\"display_name\":\"DonateWave test\"},\"type\":\"integration.test\",\"cursor\":\"3\",\"created_at\":\"2026-11-12T14:24:59.154589+00:00\",\"expires_at\":\"2026-11-19T14:24:59.154589+00:00\"}],\"next_cursor\":\"3\",\"poll_after_seconds\":2,\"retention_days\":7}";
    var dw = new DonateWaveClient(new ErrorCenter()) { UtcNow = () => new DateTime(2026, 11, 12, 14, 26, 0, DateTimeKind.Utc) };
    var got = new List<StreamEvent>(); var cur = "";
    dw.EventReceived += e => got.Add(e); dw.CursorChanged += c => cur = c;
    var wait = dw.Process(body);
    Eq(2.0, wait, "elke 2 s");
    Eq("3", cur, "cursor");
    Eq(1, got.Count, "eerste is ouder dan 3 minuten → overgeslagen, tweede afgespeeld");
    Eq(true, got[0].IsTest); Eq(500L, got[0].TotalCoins); Eq("Test · DonateWave test", got[0].DisplayName);
    Eq(new DateTime(2026, 11, 12, 14, 24, 59, 154, DateTimeKind.Utc).Ticks / 10000, got[0].OccurredAtUtc!.Value.Ticks / 10000, "tijd van de tip");
    True(dw.LastBatchText.Contains("2 gebeurtenis") && dw.LastBatchText.Contains("ouder dan 3 min"), "zichtbaar waarom er een is overgeslagen: " + dw.LastBatchText);
});

Test("DonateWave: 401 stopt met vragen, 429 wacht, netwerkfout probeert opnieuw met dezelfde cursor", async () =>
{
    var http = new FakeDonateWave();
    http.Responses.Add((500, "kapot"));
    http.Responses.Add((429, "{}"));
    http.Responses.Add((401, "{}"));
    var errors = new ErrorCenter();
    using var dw = new DonateWaveClient(errors, http) { BaseUrl = "https://dw.test", DelayScale = 0.005 };
    dw.Start("dw_evt_x", "42");
    await WaitFor(() => dw.State == ConnectionState.Failed, 5000, "gestopt na 401");
    await Task.Delay(100);
    Eq(3, http.Requests.Count, "na 401 geen verzoeken meer");
    True(http.Requests.All(r => r.Url.EndsWith("after=42")), "steeds dezelfde cursor");
    var keys = errors.Snapshot().Select(e => e.Key).ToList();
    True(keys.Contains("dw.unauthorized") && keys.Contains("dw.ratelimit") && keys.Contains("dw.network"), "fouten gemeld: " + string.Join(",", keys));
    using var dw2 = new DonateWaveClient(errors, http);
    dw2.Start("", "");
    Eq(ConnectionState.Failed, dw2.State, "zonder sleutel niet starten");
    True(errors.Snapshot().Any(e => e.Key == "dw.key.missing"), "melding: geen sleutel");
});

TestSync("Opslag: versie 23 → 24 zet naam/bedrag-tijd op 2 s, eigen waarde blijft", () =>
{
    var s = DefaultSettings(); s.DonateWave.AlertGapMs = 300; s.Version = 23; SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(3240, s.DonateWave.AlertGapMs, "via 2000 naar de gemeten 3240");
    var s2 = DefaultSettings(); s2.DonateWave.AlertGapMs = 1500; s2.Version = 23; SettingsStore.Migrate(s2);
    Eq(1500, s2.DonateWave.AlertGapMs, "zelf ingesteld blijft");
});

TestSync("Opslag: versie 25 → 26 zet DonateWave-tijden op de metingen, eigen waarden blijven", () =>
{
    var s = DefaultSettings(); s.DonateWave.OverlayDelayMs = 250; s.DonateWave.AlertGapMs = 2000; s.DonateWave.BetweenAnimationsMs = 1200;
    s.Version = 25; SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(0, s.DonateWave.OverlayDelayMs); Eq(3240, s.DonateWave.AlertGapMs); Eq(1735, s.DonateWave.BetweenAnimationsMs);
    var s2 = DefaultSettings(); s2.DonateWave.OverlayDelayMs = 400; s2.DonateWave.AlertGapMs = 2500; s2.DonateWave.BetweenAnimationsMs = 900;
    s2.Version = 25; SettingsStore.Migrate(s2);
    Eq(400, s2.DonateWave.OverlayDelayMs, "eigen correctie blijft"); Eq(2500, s2.DonateWave.AlertGapMs); Eq(900, s2.DonateWave.BetweenAnimationsMs);
});

TestSync("Opslag: versie 22 → 23 werkt gemeten animatietijden bij, zelf afgestelde tijden blijven", () =>
{
    var s = DefaultSettings();
    s.Triggers.Single(t => t.Id == "tw-special-desertking").StartDelayMs = 10560;   // oude meting
    s.Triggers.Single(t => t.Id == "tw-special-spikygroove").StartDelayMs = 8200;   // zelf afgesteld
    s.Version = 22; SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(10560, s.Triggers.Single(t => t.Id == "tw-special-desertking").StartDelayMs, "videoduur (na alle updates)");
    Eq(8200, s.Triggers.Single(t => t.Id == "tw-special-spikygroove").StartDelayMs, "eigen afstelling blijft");
});

TestSync("Opslag: versie 18 → 19 zet DonateWave-regels op de sounds die DonateWave afspeelt, eigen keuze blijft", () =>
{
    var s = DefaultSettings();
    s.Triggers.Single(t => t.Id == "tw-1").ShowId = "preset-" + Presets.BigGift;           // oude standaard
    s.Triggers.Single(t => t.Id == "tw-10").ShowId = "preset-party";                      // zelf gekozen
    s.Triggers.Single(t => t.Id == "tw-30").ShowId = "preset-song-nevercomingdown";       // oude standaard
    s.Version = 18; SettingsStore.Migrate(s);
    Eq("preset-song-savetik", s.Triggers.Single(t => t.Id == "tw-1").ShowId);
    Eq("preset-party", s.Triggers.Single(t => t.Id == "tw-10").ShowId, "eigen keuze blijft");
    Eq("preset-song-christmaslunos", s.Triggers.Single(t => t.Id == "tw-30").ShowId);
    foreach (var k in new[] { "savetik", "boa", "christmaslunos", "oceans", "twilightzone", "deadlyguns" })
        True(s.FindShow("preset-song-" + k) != null, k + " aanwezig");
});

TestSync("Opslag: versie 17 → 18 voegt de DonateWave-regels toe zonder eigen regels te wijzigen", () =>
{
    var s = DefaultSettings();
    foreach (var t in s.Triggers.Where(t => t.Id.StartsWith("tw-")).ToList()) s.Triggers.Remove(t);
    var mine = new EventTrigger { Name = "Mijn tip-regel", EventType = EventTypes.Tip, MinCoins = 2000, ShowId = "preset-party" };
    s.Triggers.Add(mine); var count = s.Triggers.Count;
    s.Version = 17; SettingsStore.Migrate(s);
    Eq(35, s.Version); Eq(count + 14, s.Triggers.Count, "14 regels erbij (3 bedragen + shout-out + 10 specials)");
    Eq(2000, mine.MinCoins, "eigen regel ongewijzigd");
    SettingsStore.Migrate(s); Eq(count + 14, s.Triggers.Count, "niet dubbel");
});

Test("DonateWave: shout-out krijgt een eigen lichtshow, Lucky Wheel volgt het bedrag", async () =>
{
    var s = DefaultSettings();
    StreamEvent Ev(long cents, string kind) => new() { Type = EventTypes.Tip, TotalCoins = cents, TipKind = kind };
    Eq("tw-special-spikygroove", RuleEngine.SelectTrigger(Ev(500, TipKinds.Shoutout), s.Triggers)?.Id, "shout-out € 5 = Spiky Groove");
    Eq("tw-special-desertking", RuleEngine.SelectTrigger(Ev(50000, TipKinds.Shoutout), s.Triggers)?.Id, "shout-out € 500 = Desert King");
    Eq("tw-special-starlightkingdom", RuleEngine.SelectTrigger(Ev(1000, TipKinds.Shoutout), s.Triggers)?.Id, "€ 10: Starlight Kingdom gaat voor");
    Eq("tw-special-acornfortune", RuleEngine.SelectTrigger(new StreamEvent { Type = EventTypes.Tip, TotalCoins = 1000, TipKind = TipKinds.Shoutout, Comment = "Acorn Fortune" }, s.Triggers)?.Id, "op naam als DonateWave die meestuurt");
    Eq("tw-shoutout", RuleEngine.SelectTrigger(Ev(1234, TipKinds.Shoutout), s.Triggers)?.Id, "onbekende shout-out = algemene regel");
    var spiky = s.Triggers.Single(t => t.Id == "tw-special-spikygroove");
    Eq(7500, spiky.StartDelayMs, "show pas na de animatievideo (7,500 s)");
    Eq("7,5", spiky.StartDelaySeconds);
    var changed = new List<string>(); spiky.PropertyChanged += (_, e) => changed.Add(e.PropertyName!);
    spiky.StartDelayMs += 100;                                   // knop + bij Shout-outs afstellen
    Eq("7,6", spiky.StartDelaySeconds); True(changed.Contains(nameof(EventTrigger.StartDelaySeconds)), "invulveld ververst");
    spiky.StartDelaySeconds = "8,25"; Eq(8250, spiky.StartDelayMs, "seconden invullen met komma");
    spiky.StartDelayMs = 7500;
    Eq("preset-song-helpless", spiky.ShowId, "extra sound Helpless");
    Eq("tw-10", RuleEngine.SelectTrigger(Ev(1500, TipKinds.Wheel), s.Triggers)?.Id, "Lucky Wheel zonder eigen regel = bedrag");
    Eq("tw-1", RuleEngine.SelectTrigger(Ev(500, ""), s.Triggers)?.Id, "gewone tip");
    foreach (var t in s.Triggers.Where(t => t.TipKind == TipKinds.Shoutout)) t.Enabled = false;
    Eq("tw-1", RuleEngine.SelectTrigger(Ev(500, TipKinds.Shoutout), s.Triggers)?.Id, "shout-out-regels uit → gewone bedrag-regel");
    True(s.FindShow(s.Triggers.Single(t => t.Id == "tw-shoutout").ShowId) != null, "shout-out heeft een show");
    Eq("Shout-out", s.Triggers.Single(t => t.Id == "tw-shoutout").ConditionSummary);
    foreach (var (id, name, cents, animMs, song, prio) in Presets.Specials)
        True(s.FindShow("preset-song-" + song) != null, name + ": show bestaat");
    // de client leest special / lucky_wheel uit de API
    var http = new FakeDonateWave();
    http.Responses.Add((200, FakeDonateWave.Tip("1", "so1", 300, DateTime.UtcNow, special: true)));
    http.Responses.Add((200, FakeDonateWave.Tip("2", "lw1", 300, DateTime.UtcNow, wheel: true)));
    using var dw = new DonateWaveClient(new ErrorCenter(), http) { BaseUrl = "https://dw.test", DelayScale = 0.01 };
    var got = new List<StreamEvent>(); dw.EventReceived += e => { lock (got) got.Add(e); };
    dw.Start("dw_evt_x", "");
    await WaitFor(() => got.Count == 2, 3000, "twee tips");
    await dw.StopAsync();
    Eq(TipKinds.Shoutout, got[0].TipKind); Eq("€ 3,00 · shout-out", got[0].GiftName);
    Eq(TipKinds.Wheel, got[1].TipKind); Eq("€ 3,00 · Lucky Wheel", got[1].GiftName);
});

Test("Verbindingsdetails: API-adres, HTTP-status en foutcode zichtbaar, sleutel nooit volledig", async () =>
{
    var dir = TempDir();
    var http = new FakeDonateWave();
    http.Responses.Add((503, "{\"error\":\"onderhoud\"}"));
    http.Responses.Add((200, "{\"events\":[],\"next_cursor\":\"\",\"poll_after_seconds\":2}"));
    using var app = new AutomationController(dir, NewGovee(), donateWaveHttp: http);
    app.Initialize();
    app.DonateWave.BaseUrl = "https://dw.test"; app.DonateWave.DelayScale = 0.01;
    app.SetDonateWaveKey("dw_evt_supergeheim1234567890");
    app.Settings.DonateWave.Enabled = true;
    app.ApplyDonateWave();
    await WaitFor(() => app.DonateWave.RequestCount >= 2, 4000, "twee verzoeken");
    var rep = app.ConnectionReport();
    await app.DonateWave.StopAsync();
    True(rep.Contains("GET https://dw.test/api/v1/events?after=0"), "API-adres");
    True(rep.Contains("HTTP 503") && rep.Contains("onderhoud"), "foutcode en antwoord van de server");
    True(rep.Contains("HTTP 200"), "laatste geslaagde verzoek");
    True(!rep.Contains("supergeheim1234567890"), "sleutel niet volledig");
    True(rep.Contains("BETTERTOK") && rep.Contains("GOVEE"), "ook BetterTok en lampen");
});

TestSync("Rustige shows: alle 49 sounds zonder wit, zones op de beat maar < 3 wissels/s, kleur per sectie van ±3,5 s", () =>
{
    var z = new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false);
    var patternOrders = new HashSet<string>();
    foreach (var song in SongShows.All)
    {
        foreach (var fast in new[] { true, false })
        {
            var show = Presets.Create(song.Key, fast);
            var cozy = Presets.CozySongs.Contains(song.Key);
            var frames = CalmShow.Build(show, cozy);
            True(frames.Count > 0, song.Key);
            Eq((long)show.TotalDurationMs, frames[^1].AtMs + frames[^1].DurationMs, song.Key + ": even lang als de sound");
            True(CalmShow.ChangesPerSecond(frames) < 3.0, $"{song.Key}: {CalmShow.ChangesPerSecond(frames):0.00} wissels/s");
            if (!cozy && fast)
            {
                var drop = frames.Where(f => f.Energy == 2).ToList();
                if (drop.Count >= 4)
                {
                    var gaps = drop.Zip(drop.Skip(1), (a, b) => b.AtMs - a.AtMs).Where(g => g < 2000).ToList();
                    var beat = 60000.0 / song.Bpm; while (beat < CalmShow.MinTickMs) beat *= 2;
                    True(gaps.Count > 0 && gaps.Average() <= Math.Max(620, beat * 1.2), $"{song.Key}: drop-tempo ({(gaps.Count > 0 ? gaps.Average() : 0):0} ms per wissel) – zones bewegen op de beat");
                }
                True(CalmShow.ChangesPerSecond(frames) >= 0.9, $"{song.Key}: genoeg beweging ({CalmShow.ChangesPerSecond(frames):0.00} wissels/s)");
            }
            for (var i = 1; i < frames.Count; i++)
                True(frames[i].AtMs - frames[i - 1].AtMs >= (cozy ? CalmShow.CozyMinTickMs : CalmShow.MinTickMs), $"{song.Key}: twee wissels te kort na elkaar");
            True(frames.All(f => !(f.Color.r > 235 && f.Color.g > 235 && f.Color.b > 235) && f.Color != (0, 0, 0)), song.Key + ": geen wit of zwart als sectiekleur");
            var sections = frames.Where(f => f.SectionStart).ToList();
            for (var i = 1; i < sections.Count - 1; i++)
                if (!sections[i].Impact && !sections[i + 1].Impact)   // rond een drop schuift de grens naar de drop-kick
                    True(sections[i + 1].AtMs - sections[i].AtMs >= CalmShow.SectionMs - 50, $"{song.Key}: kleur blijft ±3,5 s staan");
            foreach (var f in frames)
            {
                var zones = CalmShow.Render(z, f, cozy);
                True(zones.Take(10).Distinct().Count() == 1, song.Key + ": zone 1–10 één gelijke gloed (geen beweging buiten beeld)");
                True(zones.All(c => !(c.r > 235 && c.g > 235 && c.b > 235)), song.Key + ": geen wit");
            }
            if (fast) patternOrders.Add(string.Join("", frames.Where(f => f.SectionStart).Take(4).Select(f => f.Pattern)));
        }
    }
    True(patternOrders.Count >= 10, $"shows verschillen van elkaar ({patternOrders.Count} verschillende patroonvolgordes)");
});

TestSync("Rustige shows: zones 11–20 bewegen per tik, de rest blijft staan behalve bij 'hele strip één kleur'", () =>
{
    var z = new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false);
    var show = Presets.Create("song-titanium", true);
    var frames = CalmShow.Build(show, false);
    var start = frames.First(x => x.SectionStart && x.AtMs > 0 && !x.Build && !x.Impact && x.Energy >= 1).AtMs;
    var sec = frames.Where(f => f.AtMs >= start).TakeWhile((f, i) => i == 0 || !f.SectionStart).ToList();
    True(sec.Count >= 3, "meerdere tikken per sectie");
    var rendered = sec.Select(f => CalmShow.Render(z, f, false)).ToList();
    True(sec.Zip(rendered).Where(p => p.First.Pattern < CalmShow.FullA).Select(p => p.Second[0]).Distinct().Count() <= 1, "zone 1 verandert niet tussen de segment-beelden");
    True(rendered.Select(r => string.Join("", r.Skip(10))).Distinct().Count() >= 2, "zones 11–20 veranderen op de tikken");
    True(rendered[0].Skip(10).All(c => c == sec[0].Color), "begin van een sectie: alle zichtbare zones aan");
    // gezellig: alleen vullen en ademen, nooit helemaal donker
    var cozy = CalmShow.Build(Presets.Create("song-thomas", true), true);
    True(cozy.All(f => f.Pattern is 1 or 4), "gezellig: vullen en ademen");
    True(cozy.Select(f => CalmShow.Render(z, f, true)).All(r => r.All(c => c.r + c.g + c.b > 60)), "gezellig: nooit helemaal donker");
});

TestSync("Lijpe opbouw: tikken op de echte kicks, opbouw vóór de drop, drop-klap, twee kleuren in de drop", () =>
{
    var z = new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false);
    var songsWithDrop = 0; var kickHits = 0; var kickTotal = 0;
    foreach (var song in SongShows.All.Where(x => !Presets.CozySongs.Contains(x.Key)))
    {
        var festival = Presets.Create(song.Key, true);
        var frames = CalmShow.Build(festival, false);
        // De witte flitsen van de festival-versie = gemeten kicks; de tikken liggen er exact op (waar ze passen)
        long t = 0; var kicks = new List<long>();
        foreach (var st in festival.Steps) { if (st.ColorHex == "#FFFFFF") kicks.Add(t); t += st.DurationMs; }
        var tickSet = frames.Select(f => f.AtMs).ToHashSet();
        long lastKick = long.MinValue / 2;
        foreach (var k in kicks)
        {
            if (k - lastKick < CalmShow.MinTickMs) continue;   // te dicht op de vorige: mag overgeslagen worden
            kickTotal++; if (tickSet.Contains(k)) kickHits++;
            lastKick = k;
        }
        var drops = frames.Where(f => f.Impact).ToList();
        if (drops.Count > 0) songsWithDrop++;
        foreach (var d in drops)
        {
            var r = CalmShow.Render(z, d, false);
            True(r.All(c => c == d.Color), $"{song.Key}: drop-klap = hele strip vol in de sectiekleur");
            var before = frames.LastOrDefault(f => f.AtMs < d.AtMs);
            if (before != null && before.Build)
            {
                var buildFrames = frames.Where(f => f.Build && f.AtMs < d.AtMs && f.AtMs >= frames.Last(x => x.SectionStart && x.AtMs < d.AtMs).AtMs).ToList();
                var lit = buildFrames.Select(f => CalmShow.Render(z, f, false).Skip(10).Sum(c => c.r + c.g + c.b)).ToList();
                for (var i = 1; i < lit.Count; i++) True(lit[i] >= lit[i - 1], $"{song.Key}: opbouw wordt steeds voller/feller");
            }
        }
        foreach (var f in frames.Where(f => f.Energy == 2 && f.Pattern is 6 or 8 or 9 && !f.SectionStart && !f.Impact))
        {
            var vis = CalmShow.Render(z, f, false).Skip(10).ToList();
            True(vis.Contains(f.Accent) || vis.All(c => c != f.Color) || vis.Any(c => c != f.Color), $"{song.Key}: tweede kleur in de drop");
        }
        True(frames.Where(f => f.Energy == 0 && !f.Build).Zip(frames.Where(f => f.Energy == 0 && !f.Build).Skip(1)).All(p => p.Second.SectionStart || p.Second.AtMs - p.First.AtMs >= 2 * CalmShow.MinTickMs - 5),
            $"{song.Key}: rustige stukken om de 2 beats");
    }
    True(songsWithDrop >= 30, $"de meeste nummers hebben een drop-klap ({songsWithDrop})");
    True(kickHits >= kickTotal * 0.97, $"tikken exact op de kicks: {kickHits}/{kickTotal}");
});

TestSync("Festival: drop precies op een kick met flits en nieuwe kleur, één kleur ↔ segmenten, < 3 flitsen/s", () =>
{
    var z = new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false);
    var exactDrops = 0; var drops = 0;
    foreach (var song in SongShows.All.Where(x => !Presets.CozySongs.Contains(x.Key)))
    {
        foreach (var fast in new[] { true, false })
        {
            var frames = CalmShow.Build(Presets.Create(song.Key, fast), false);
            True(CalmShow.MaxFlashesPerSecond(frames) < 3, $"{song.Key}: {CalmShow.MaxFlashesPerSecond(frames)} flitsen in 1 s");
            foreach (var d in frames.Where(f => f.Impact))
            {
                drops++; if (d.OnKick) exactDrops++;
                True(d.FlashMs > 0, $"{song.Key}: flits op de drop");
                True(CalmShow.Render(z, d, false).All(c => c == d.Color), $"{song.Key}: drop = hele strip één kleur");
                var before = frames.LastOrDefault(f => f.AtMs < d.AtMs);
                if (before != null) True(before.Color != d.Color, $"{song.Key}: drop = ander licht dan ervoor");
            }
            var drop = frames.Where(f => f.Energy == 2 && !f.Impact).ToList();
            if (drop.Count >= 8)
            {
                True(drop.Any(f => f.Pattern == CalmShow.FullA) && drop.Any(f => f.Pattern == CalmShow.FullB), $"{song.Key}: hele strip in hoofd- én accentkleur");
                True(drop.Any(f => f.Pattern < CalmShow.FullA), $"{song.Key}: en weer terug naar segmenten");
                True(drop.Select(f => f.Pattern).Where(p => p < CalmShow.FullA).Distinct().Count() >= 2, $"{song.Key}: meerdere segmentpatronen in de drop");
                True(drop.Any(f => f.FlashMs > 0), $"{song.Key}: flitsen in de drop");
            }
        }
    }
    True(drops >= 30, $"drops gevonden ({drops})");
    True(exactDrops >= drops * 0.9, $"drops precies op een kick: {exactDrops}/{drops}");
});

Test("Festival: engine stuurt eerst een witte flits en precies 80 ms later het beeld; flitsen uit = geen wit", async () =>
{
    foreach (var flashes in new[] { true, false })
    {
        using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
        using var govee = NewGovee();
        var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = true, CalmShows = true, CalmFlashes = flashes };
        var engine = new LightShowEngine(govee, () => opts) { Zones = _ => new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false) };
        var show = Presets.Create("song-titanium", true);
        var frames = CalmShow.Build(show, false);
        var impact = frames.First(f => f.Impact);
        var hexes = new List<string>();
        engine.Frame += f => { lock (hexes) hexes.Add(f.ColorHex); };
        using var cts = new CancellationTokenSource(1200);
        try { await engine.PlayAsync(show, new[] { "127.0.0.1" }, cts.Token, startOffsetMs: (int)impact.AtMs - 300); } catch (OperationCanceledException) { }
        await Task.Delay(300);
        int white; lock (lamp.ZoneFrames) white = lamp.ZoneFrames.Count(z => z.All(c => c == "#FFFFFF"));
        if (flashes) True(white >= 1 && hexes.Contains("#FFFFFF"), $"witte flits verstuurd ({white})");
        else True(white == 0 && !hexes.Contains("#FFFFFF"), "geen flits als het uit staat");
    }
});

TestSync("Precieze timing: wachten tot het juiste moment, nooit te vroeg, mediaan < 0,5 ms", () =>
{
    // Net als de app tijdens een show: Windows-timer op 1 ms en dezelfde marge
    using var hires = TimerResolution.High();
    var margin = hires.Active ? 10 : 20;
    // Gedeelde test-pc's (GitHub) hebben soms een drukke buur: beste van 3 metingen telt
    string last = "";
    for (var attempt = 0; attempt < 3; attempt++)
    {
        var clock = Stopwatch.StartNew();
        var errors = new List<double>();
        for (var i = 1; i <= 20; i++)
        {
            var target = i * 37L;
            LightShowEngine.HoldPrecise(clock, target, margin, CancellationToken.None).GetAwaiter().GetResult();
            errors.Add(clock.Elapsed.TotalMilliseconds - target);
        }
        True(errors.All(e => e >= 0), "nooit te vroeg");
        var sorted = errors.OrderBy(e => e).ToList();
        last = $"mediaan {sorted[sorted.Count / 2]:0.0000} ms, 90% {sorted[(int)(sorted.Count * 0.9)]:0.000} ms, max {errors.Max():0.000} ms";
        if (sorted[sorted.Count / 2] < 0.5 && sorted[(int)(sorted.Count * 0.9)] < 1.0) return;
    }
    True(false, "te onnauwkeurig: " + last);
});

Test("Rustige shows: engine stuurt per tik de zones, zone 1–10 houdt dezelfde gloed", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = true, CalmShows = true, CalmFlashes = false };
    var engine = new LightShowEngine(govee, () => opts) { Zones = _ => new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false) };
    var show = new LightShow { Id = "c", Name = "Rustig", Steps = new ObservableCollection<LightStep>() };
    for (var i = 0; i < 16; i++) show.Steps.Add(LightStep.Color(i % 4 == 0 ? "#FFFFFF" : i < 8 ? "#8A2BFF" : "#2040FF", 450));
    var sw = Stopwatch.StartNew();
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    sw.Stop();
    await Task.Delay(150);
    List<string[]> frames; lock (lamp.ZoneFrames) frames = lamp.ZoneFrames.ToList();
    Eq(0, lamp.BadPackets);
    True(frames.Count is >= 14 and <= 17, $"{frames.Count} beelden in 7,2 s (elke beat van 450 ms)");
    True(frames.All(f => f.Length == 20), "20 zones");
    True(frames.All(f => f.All(c => c != "#FFFFFF")), "nooit wit");
    True(frames.All(f => f.Take(10).Distinct().Count() == 1), "zone 1–10 per beeld één gelijke kleur");
    True(frames.Any(f => f.Skip(10).Distinct().Count() > 1), "zones 11–20 bewegen");
    True(sw.ElapsedMilliseconds is >= 7000 and < 7800, $"duur {sw.ElapsedMilliseconds} ms = lengte van de show");
});

TestSync("Zone-effecten: alleen de zichtbare zones bewegen, de rest houdt de showkleur, wit = hele strip", () =>
{
    var z = new ZoneSetup(20, Enumerable.Range(9, 8).ToList(), false);
    (byte, byte, byte) blue = (0, 60, 255);
    for (var pat = 0; pat < ZoneEffects.Patterns; pat++)
        for (var f = 0; f < 3; f++)
        {
            var zones = ZoneEffects.Render(z, blue, pat, f, 3, cozy: false);
            Eq(20, zones.Count);
            True(zones.Take(8).All(c => c == blue) && zones.Skip(16).All(c => c == blue), $"patroon {pat}: zone 1–8 en 17–20 blijven showkleur");
            True(zones.Skip(8).Take(8).Any(c => c != blue), $"patroon {pat}: zichtbare zones krijgen een effect");
        }
    // om-en-om wisselt per beeld
    var a = ZoneEffects.Render(z, blue, 0, 0, 2, false); var b = ZoneEffects.Render(z, blue, 0, 1, 2, false);
    True(a[8] != b[8] && a[9] != b[9], "beams wisselen halverwege de stap");
    // scanner loopt van zone 9 naar 16
    var s0 = ZoneEffects.Render(z, blue, 1, 0, 8, false); var s7 = ZoneEffects.Render(z, blue, 1, 7, 8, false);
    True(s0[8] == (255, 215, 240) && s7[15] == (255, 215, 240) && s0[15] != s0[8], "scanner begint links en eindigt rechts");
    // partner is een festivalkleur die afsteekt (magenta/rood/paars eerst)
    var p = ZoneEffects.Partner(blue, 0);
    True(p != blue, "contrastkleur");
    // wit en uit: hele strip hetzelfde
    True(ZoneEffects.Render(z, (255, 255, 255), 1, 0, 3, false).All(c => c == (255, 255, 255)), "witte klap = hele strip wit");
    True(ZoneEffects.Render(z, (0, 0, 0), 1, 0, 3, false).All(c => c == (0, 0, 0)), "uit = alles uit");
    // gezellig: zacht verloop, geen wit
    var cz = ZoneEffects.Render(z, (255, 200, 61), 1, 0, 1, cozy: true);
    True(cz.All(c => !(c.r > 235 && c.g > 235 && c.b > 235)), "gezellig: geen wit");
    True(cz[8] == (255, 200, 61) && cz[15] != cz[8], "gezellig: verloop over het zichtbare stuk");
    Eq(1, ZoneEffects.FramesFor(1, 2000, 100, 8, cozy: true), "gezellig: niet bewegen");
    Eq(8, ZoneEffects.FramesFor(1, 2000, 100, 8, cozy: false), "scanner: 8 beelden in een lange stap");
    Eq(2, ZoneEffects.FramesFor(0, 2000, 100, 8, cozy: false), "beams: 2 beelden");
});

Test("Zone-effecten: engine stuurt per zone een kleur naar de strip (Direct), zones 9–16 bewegen", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, DirectColor = true, MinChangeMs = 100, LatencyMs = 0, ZoneEffects = true };
    var engine = new LightShowEngine(govee, () => opts) { Zones = _ => new ZoneSetup(20, Enumerable.Range(9, 8).ToList(), false) };
    var show = new LightShow { Id = "z", Name = "Zones", Steps = new ObservableCollection<LightStep>
    {
        LightStep.Color("#0040FF", 900), LightStep.Color("#FFFFFF", 300), LightStep.Color("#FF1020", 900), LightStep.Color("#00FF40", 900), LightStep.Color("#8A2BFF", 900)
    } };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(150);
    List<string[]> frames; lock (lamp.ZoneFrames) frames = lamp.ZoneFrames.ToList();
    Eq(0, lamp.BadPackets, "alle pakketten geldig");
    var zoneFrames = frames.Where(f => f.Length == 20).ToList();
    True(zoneFrames.Count >= 6, $"meerdere beelden met 20 zones ({zoneFrames.Count})");
    True(zoneFrames.All(f => f.Take(8).Distinct().Count() == 1 && f.Skip(16).Distinct().Count() == 1 && f[0] == f[19]), "zone 1–8 en 17–20 steeds één showkleur");
    True(zoneFrames.Any(f => f.Skip(8).Take(8).Any(c => c != f[0])), "zones 9–16 krijgen eigen kleuren");
    True(zoneFrames.Any(f => f.All(c => c == "#FFFFFF")), "witte klap op de hele strip");
    True(zoneFrames.Select(f => f[0]).Distinct().Count() >= 4, "showkleuren komen langs");
    // zonder zones of met de schakelaar uit: weer de hele strip één kleur
    opts.ZoneEffects = false; lock (lamp.ZoneFrames) lamp.ZoneFrames.Clear();
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(150);
    lock (lamp.ZoneFrames) True(lamp.ZoneFrames.All(f => f.Distinct().Count() == 1), "schakelaar uit: hele strip één kleur");
});

Test("Zone-effecten: segmentmethode stuurt ptReal met de zichtbare segmenten", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, DirectColor = false, MinChangeMs = 100, LatencyMs = 0, ZoneEffects = true };
    var engine = new LightShowEngine(govee, () => opts) { Zones = _ => new ZoneSetup(16, Enumerable.Range(9, 8).ToList(), true) };
    var show = new LightShow { Id = "s", Name = "Seg", Steps = new ObservableCollection<LightStep> { LightStep.Color("#0040FF", 900), LightStep.Color("#FF1020", 900) } };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(150);
    var pt = lamp.Commands.Where(c => c.cmd == "ptReal").ToList();
    True(pt.Count >= 2, $"ptReal per stap ({pt.Count})");
    var masks = pt.SelectMany(c => c.data.GetProperty("command").EnumerateArray()).Select(e => Convert.FromBase64String(e.GetString()!))
        .Select(b => b[12] | (b[13] << 8)).ToList();
    True(masks.Aggregate(0, (m, x) => m | x) == 0xFFFF, "alle 16 segmenten gekleurd");
    True(masks.Any(m => (m & 0x00FF) == 0x00FF), "segment 1–8 samen in de showkleur");
    True(masks.All(m => (m & 0x00FF) == 0 || (m & 0x00FF) == 0x00FF), "segment 1–8 nooit gesplitst (rest van de strip blijft één kleur)");
    True(masks.Any(m => (m & 0xFF00) != 0 && (m & 0x00FF) == 0), "segment 9–16: effectkleuren");
});

TestSync("Binnenkomst Nick: show zoals de video – precies afspelen, op de kicks, veilig", () =>
{
    var s = DefaultSettings();
    var t = s.Triggers.Single(x => x.Id == "te-nickstreams2");
    Eq("preset-song-nick", t.ShowId); Eq(EventTypes.Member, t.EventType);
    var show = Presets.Create("song-nick", true);
    True(show.PlayExact, "speelt precies af");
    True(s.Shows.Single(x => x.PresetKey == "song-nick").PlayExact, "ook in de instellingen");
    True(Math.Abs(show.TotalDurationMs - 50852) <= 5, $"lengte {show.TotalDurationMs}");
    True(show.Steps.All(x => x.DurationMs >= 50), "geen te korte stappen");
    // kleuren uit de video: rood, amber, blauw, blauw met amber
    var hex = show.Steps.Where(x => x.Kind == StepKind.Color).Select(x => x.ColorHex).Distinct().ToList();
    foreach (var h in new[] { "#FF1400", "#FF8A1E", "#1E32FF" }) True(hex.Contains(h), "kleur " + h);
    True(show.Steps.Any(x => x.IsSplit), "blauw met amber (zoals in de video)");
    True(!hex.Contains("#FFFFFF"), "geen witte strobes");
    // donkere tikken: hooguit 2 per seconde
    long at = 0; var offs = new List<long>();
    foreach (var st in show.Steps) { if (st.Kind == StepKind.Off) offs.Add(at); at += st.DurationMs; }
    True(offs.Count > 20, "donkere tik op de beat");
    True(offs.All(o => offs.Count(x => x >= o && x < o + 1000) <= 2), "≤ 2 donkere tikken per seconde");
    // safe-versie voor strips met fade
    True(Presets.Create("song-nick", false).Steps.All(x => x.DurationMs >= 550), "veilige versie ≥ 550 ms");
    Eq("te-nickstreams2", RuleEngine.SelectTrigger(new StreamEvent { Type = EventTypes.Member, User = "nickstreams2" }, s.Triggers)?.Id);
});

TestSync("Opslag: versie 31 → 32 zet Nick z'n eigen regel op de nieuwe show, of voegt er een toe", () =>
{
    // 1. eigen regel van de streamer blijft, krijgt alleen de nieuwe show
    var s = DefaultSettings();
    foreach (var x in s.Triggers.Where(x => x.Id == "te-nickstreams2").ToList()) s.Triggers.Remove(x);
    var own = new EventTrigger { Id = "eigen-nick", Name = "Nick komt binnen", EventType = EventTypes.Member, MatchText = "@NickStreams2", ShowId = "mijn-show", SoundDurationMs = 41000, Priority = 2 };
    s.Triggers.Add(own);
    foreach (var sh in s.Shows.Where(x => x.PresetKey == "song-nick")) sh.PlayExact = false;
    s.Version = 31; SettingsStore.Migrate(s);
    Eq("preset-song-nick", own.ShowId, "eigen regel → nieuwe show");
    Eq(41000, own.SoundDurationMs, "eigen sound-duur blijft");
    Eq(2, own.Priority, "eigen prioriteit blijft");
    Eq(0, s.Triggers.Count(x => x.Id == "te-nickstreams2"), "geen tweede regel");
    True(s.Shows.Single(x => x.PresetKey == "song-nick").PlayExact, "precies afspelen");
    // 2. nog geen regel → toevoegen
    var s2 = DefaultSettings();
    foreach (var x in s2.Triggers.Where(x => x.Id == "te-nickstreams2").ToList()) s2.Triggers.Remove(x);
    s2.Version = 31; SettingsStore.Migrate(s2);
    Eq(1, s2.Triggers.Count(x => x.Id == "te-nickstreams2"));
    Eq(35, s2.Version);
});

Test("Precies afspelen: elke stap op zijn moment, hele strip één kleur, kleur B om-en-om op de zones", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = true, CalmShows = true };
    var engine = new LightShowEngine(govee, () => opts) { Zones = _ => new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false) };
    var show = new LightShow { Id = "x", Name = "Exact", PlayExact = true };
    show.Steps.Clear();
    show.Steps.Add(LightStep.Color("#FF1400", 300));
    show.Steps.Add(LightStep.Off(100));
    show.Steps.Add(LightStep.Color("#FF8A1E", 300));
    show.Steps.Add(LightStep.Split("#1E32FF", "#FF8A1E", 300));
    var times = new List<(long, string)>(); var sw = System.Diagnostics.Stopwatch.StartNew();
    engine.Frame += f => { lock (times) times.Add((sw.ElapsedMilliseconds, f.ColorHex)); };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(200);
    Eq(4, times.Count, "4 stappen = 4 beelden (geen omzetting naar rustige show)");
    Eq("#FF1400", times[0].Item2); Eq("#000000", times[1].Item2); Eq("#FF8A1E", times[2].Item2);
    True(Math.Abs((times[2].Item1 - times[0].Item1) - 400) < 40, $"stap 3 op 400 ms ({times[2].Item1 - times[0].Item1})");
    List<string[]> zf; lock (lamp.ZoneFrames) zf = lamp.ZoneFrames.ToList();
    True(zf.Any(z => z.All(c => c == "#FF1400")), "hele strip rood");
    True(zf.Any(z => z.All(c => c == "#000000")), "hele strip uit");
    var split = zf.Last();
    Eq("#1E32FF", split[10]); Eq("#FF8A1E", split[11]); Eq("#1E32FF", split[12]);
    Eq("#1E32FF", split[0], "buiten beeld kleur A");
});

// Nep-nummer: 160 BPM, groove (kick + hi-hats), melodie (kick zonder hats), stil stukje, zware drop
static (float[] mono, int rate, int[] kinds) SynthSong(int rate = 22050)
{
    var rnd = new Random(7); var beat = 60.0 / 160; var bar = beat * 4;
    // 0 = groove, 1 = melodie, 2 = rustig (geen kick), 3 = drop
    var kinds = Enumerable.Repeat(0, 8).Concat(Enumerable.Repeat(1, 6)).Concat(new[] { 2 }).Concat(Enumerable.Repeat(3, 8)).ToArray();
    var lead = 0.25;
    var n = (int)((lead + kinds.Length * bar + 0.5) * rate);
    var x = new float[n];
    void Kick(double t, double amp)
    {
        var i0 = (int)(t * rate);
        for (var i = 0; i < (int)(0.18 * rate) && i0 + i < n; i++)
        {
            var tt = i / (double)rate; var f = 50 + 90 * Math.Exp(-tt * 30);
            x[i0 + i] += (float)(amp * Math.Exp(-tt * 14) * Math.Sin(2 * Math.PI * f * tt));
        }
    }
    for (var b = 0; b < kinds.Length; b++)
    {
        var t0 = lead + b * bar;
        for (var k = 0; k < 4; k++)
        {
            var t = t0 + k * beat;
            if (kinds[b] != 2) Kick(t, kinds[b] == 3 ? 0.9 : 0.45);
            for (var h = 0; h < 2 && kinds[b] == 0; h++)   // hi-hats op de achtsten
            {
                var i0 = (int)((t + h * beat / 2) * rate);
                for (var i = 0; i < (int)(0.04 * rate) && i0 + i < n; i++) x[i0 + i] += (float)(0.25 * (rnd.NextDouble() * 2 - 1) * Math.Exp(-i / (0.008 * rate)));
            }
        }
        // melodie/pad: middentoon (in de melodie- en rustige maten luider)
        var amp = kinds[b] is 1 or 2 ? 0.2 : 0.08;
        for (var i = (int)(t0 * rate); i < (int)((t0 + bar) * rate) && i < n; i++)
            x[i] += (float)(amp * Math.Sin(2 * Math.PI * 440 * i / rate) + amp * 0.5 * Math.Sin(2 * Math.PI * 660 * i / rate));
    }
    return (x, rate, kinds);
}

TestSync("Showmaker: hoort 160 BPM, de kicks, groove/melodie/drop en maakt een show zoals Nick z'n video", () =>
{
    var (x, rate, kinds) = SynthSong();
    var a = ShowGenerator.Analyze(x, rate);
    True(Math.Abs(a.Bpm - 160) < 1.5, $"tempo {a.Bpm}");
    var expectedKicks = kinds.Count(k => k != 2) * 4;
    True(Math.Abs(a.Kicks.Count - expectedKicks) <= 3, $"kicks {a.Kicks.Count} (verwacht {expectedKicks})");
    // kicks precies (± 15 ms) op de echte kick-momenten
    var beat = 60000.0 / 160; var bar = beat * 4;
    var real = Enumerable.Range(0, kinds.Length).Where(b => kinds[b] != 2).SelectMany(b => Enumerable.Range(0, 4).Select(k => 250 + b * bar + k * beat)).ToList();
    var close = a.Kicks.Count(k => real.Any(r => Math.Abs(k - r) <= 25));
    True(close >= a.Kicks.Count - 2, $"kicks op de beat: {close}/{a.Kicks.Count}");
    // soort maat per stuk (de maat-indeling kan een paar maten opschuiven door de lead-in)
    BarKind At(double ms) { var i = (int)((ms - a.FirstBeatMs) / (a.BeatMs * 4)); return a.Bars[Math.Clamp(i, 0, a.Bars.Count - 1)]; }
    True(new[] { 2, 4, 6 }.All(b => At(250 + (b + 0.5) * bar) == BarKind.Groove), "groove met hi-hats: " + string.Join("", a.Bars.Select(k => k.ToString()[0])));
    True(new[] { 9, 11 }.All(b => At(250 + (b + 0.5) * bar) == BarKind.Melodic), "melodie zonder hats: " + string.Join("", a.Bars.Select(k => k.ToString()[0])));
    True(new[] { 16, 18, 20 }.All(b => At(250 + (b + 0.5) * bar) == BarKind.Drop), "zware drop: " + string.Join("", a.Bars.Select(k => k.ToString()[0])));
    True(a.Bars.Contains(BarKind.Build), "opbouw vlak voor de drop");

    var show = ShowGenerator.Generate(a, "♪ Test");
    True(show.PlayExact, "speelt precies af");
    True(Math.Abs(show.TotalDurationMs - a.DurationMs) <= 5, $"even lang als de sound ({show.TotalDurationMs} / {a.DurationMs})");
    True(show.Steps.All(st => st.DurationMs >= 50), "geen te korte stappen");
    True(show.Steps.All(st => st.Kind == StepKind.Off || st.ColorHex != "#FFFFFF"), "geen wit");
    long t = 0; var offs = new List<long>(); var timeline = new List<(long at, LightStep st)>();
    foreach (var st in show.Steps) { if (st.Kind == StepKind.Off) offs.Add(t); timeline.Add((t, st)); t += st.DurationMs; }
    True(offs.All(o => offs.Count(y => y >= o && y < o + 1000) <= 2), "hooguit 2 donkere tikken per seconde");
    LightStep StepAt(double ms) => timeline.Last(p => p.at <= ms).st;
    // drop = blauw, melodie = rood, groove = amber en rood
    True(Enumerable.Range(16, 5).Count(b => StepAt(250 + b * bar + beat * 1.5).ColorHex == "#1E32FF") >= 4, "drop blauw");
    True(Enumerable.Range(9, 4).Count(b => StepAt(250 + b * bar + beat * 0.5).ColorHex == "#FF1400") >= 3, "melodie rood");
    True(Enumerable.Range(2, 5).Count(b => StepAt(250 + b * bar + beat * 0.6).ColorHex == "#FF8A1E") >= 3, "groove amber na de tik");
    True(show.Steps.Any(st => st.IsSplit), "blauw met amber ertussen");
    var safe = Presets.ParseData(show.SafeData);
    True(safe.All(st => st.DurationMs >= 550), "veilige versie ≥ 550 ms");
    True(Math.Abs(safe.Sum(st => (long)st.DurationMs) - a.DurationMs) <= 5, "veilige versie even lang");
    // andere kleurenset
    var neon = ShowGenerator.Generate(a, "neon", "neon");
    True(neon.Steps.Any(st => st.ColorHex == "#00E5FF"), "neon: cyaan in de drop");
    // delen/importeren houdt 'precies afspelen'
    var file = ShowFile.FromJson(ShowFile.FromShow(show).ToJson());
    var s = DefaultSettings();
    True(file.AddTo(s, false).PlayExact, "geïmporteerd: precies afspelen");
});

TestSync("Showmaker festival: flitsen op de drop, kleur op elke kick, black-out voor de drop, nooit > 2 flitsen/s", () =>
{
    var (x, rate, kinds) = SynthSong();
    var a = ShowGenerator.Analyze(x, rate);
    foreach (var pal in ShowGenerator.Palettes)
    {
        var show = ShowGenerator.Generate(a, "♪ Rave", pal.Key, ShowStyle.Festival);
        True(show.PlayExact, "speelt precies af");
        True(Math.Abs(show.TotalDurationMs - a.DurationMs) <= 5, "even lang als de sound");
        True(show.Steps.All(st => st.DurationMs >= 50), "geen te korte stappen");
        long t = 0; var flashes = new List<long>(); var timeline = new List<(long at, LightStep st)>();
        foreach (var st in show.Steps)
        {
            if (st.Kind == StepKind.Off || st.ColorHex == "#FFFFFF") flashes.Add(t);
            timeline.Add((t, st)); t += st.DurationMs;
        }
        var whites = show.Steps.Count(st => st.ColorHex == "#FFFFFF");
        True(whites >= 8, $"{pal.Key}: witte flitsen ({whites})");
        True(show.Steps.Where(st => st.ColorHex == "#FFFFFF").All(st => st.DurationMs <= 200), "flitsen kort");
        True(flashes.All(o => flashes.Count(y => y >= o && y < o + 1000) <= 2), $"{pal.Key}: hooguit 2 flitsen per seconde");
        // drop: elke beat een andere kleur
        var beat = 60000.0 / 160; var bar = beat * 4;
        var dropColors = Enumerable.Range(16, 4).SelectMany(b => Enumerable.Range(0, 4).Select(k => timeline.Last(p => p.at <= 250 + b * bar + k * beat + 150).st.ColorHex)).Distinct().Count();
        True(dropColors >= 3, $"{pal.Key}: drop in {dropColors} kleuren");
        True(show.Steps.Count >= 4 * a.Bars.Count, $"{pal.Key}: veel gebeurt ({show.Steps.Count} stappen)");
        True(Presets.ParseData(show.SafeData).All(st => st.DurationMs >= 550 && st.ColorHex != "#FFFFFF"), "veilige versie zonder flitsen");
    }
});

TestSync("Flitslimiet: showmaker houdt zich aan de instelling (standaard 2, hoger alleen als gekozen)", () =>
{
    var (x, rate, _) = SynthSong();
    var a = ShowGenerator.Analyze(x, rate);
    int MaxPerSecond(LightShow sh)
    {
        long t = 0; var f = new List<long>();
        foreach (var st in sh.Steps) { if (st.ColorHex == "#FFFFFF" || st.Kind == StepKind.Off) f.Add(t); t += st.DurationMs; }
        return f.Count == 0 ? 0 : f.Max(o => f.Count(y => y >= o && y < o + 1000));
    }
    var safe = ShowGenerator.Generate(a, "x", "nick", ShowStyle.Festival);
    var wild = ShowGenerator.Generate(a, "x", "nick", ShowStyle.Festival, 4);
    True(MaxPerSecond(safe) <= 2, $"standaard ≤ 2 ({MaxPerSecond(safe)})");
    True(MaxPerSecond(wild) <= 4 && MaxPerSecond(wild) >= 3, $"op 4 gezet: 3–4 ({MaxPerSecond(wild)})");
    True(wild.Steps.Count(st => st.ColorHex == "#FFFFFF") > safe.Steps.Count(st => st.ColorHex == "#FFFFFF"), "meer flitsen als de limiet hoger staat");
    var o = new LightingOptions(); Eq(2, o.MaxFlashesPerSecond); True(o.LimitStrobes, "2 = strobes beperkt");
    o.MaxFlashesPerSecond = 20; Eq(8, o.MaxFlashesPerSecond, "hooguit 8"); True(!o.LimitStrobes, "hoger = niet beperkt");
    o.MaxFlashesPerSecond = 0; Eq(1, o.MaxFlashesPerSecond, "minstens 1");
});

Test("Flitslimiet bij afspelen: snelle flitsen in een show worden tegengehouden volgens de instelling", async () =>
{
    foreach (var max in new[] { 2, 5 })
    {
        using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
        using var govee = NewGovee();
        var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = false, CalmShows = true, MaxFlashesPerSecond = max };
        var engine = new LightShowEngine(govee, () => opts);
        var show = new LightShow { Id = "f", Name = "Flitsen", PlayExact = true };
        show.Steps.Clear();
        for (var i = 0; i < 12; i++) { show.Steps.Add(LightStep.Color("#FFFFFF", 70)); show.Steps.Add(LightStep.Color("#FF0000", 80)); }
        var whites = new List<long>(); var sw = Stopwatch.StartNew();
        engine.Frame += f => { if (f.ColorHex == "#FFFFFF") lock (whites) whites.Add(sw.ElapsedMilliseconds); };
        await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
        var most = whites.Count == 0 ? 0 : whites.Max(w => whites.Count(y => y >= w && y < w + 1000));
        True(most <= max, $"limiet {max}: hooguit {max} per seconde (was {most})");
        True(most >= Math.Min(max, 3) - 1, $"limiet {max}: de toegestane flitsen komen wel ({most})");
    }
});

TestSync("Showmaker: .wav lezen (16/24-bit, stereo, float) en duidelijke fout bij stilte of onzin", () =>
{
    byte[] Wav(int rate, short ch, short bits, short fmt, Func<int, int, double> sample, int frames)
    {
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        var bps = bits / 8; var dataLen = frames * ch * bps;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + dataLen); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write(fmt); w.Write(ch); w.Write(rate); w.Write(rate * ch * bps); w.Write((short)(ch * bps)); w.Write(bits);
        w.Write("data"u8.ToArray()); w.Write(dataLen);
        for (var f = 0; f < frames; f++) for (var c = 0; c < ch; c++)
        {
            var v = sample(f, c);
            if (fmt == 3) w.Write((float)v);
            else if (bits == 16) w.Write((short)Math.Round(v * 32767));
            else { var iv = (int)Math.Round(v * 8388607); w.Write((byte)iv); w.Write((byte)(iv >> 8)); w.Write((byte)(iv >> 16)); }
        }
        return ms.ToArray();
    }
    foreach (var (bits, fmt) in new[] { ((short)16, (short)1), ((short)24, (short)1), ((short)32, (short)3) })
    {
        var (m, r) = WavReader.Read(Wav(8000, 2, bits, fmt, (f, c) => c == 0 ? 0.5 : -0.1, 800));
        Eq(8000, r); Eq(800, m.Length);
        True(Math.Abs(m[10] - 0.2f) < 0.001, $"{bits}-bit stereo → mono ({m[10]})");
    }
    var threw = false;
    try { WavReader.Read(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 }); } catch (InvalidDataException) { threw = true; }
    True(threw, "onzin → nette fout");
    threw = false;
    try { ShowGenerator.Analyze(new float[22050 * 3], 22050); } catch (InvalidDataException ex) { threw = ex.Message.Contains("stil"); }
    True(threw, "stilte → 'De sound is stil.'");
});

TestSync("Thema's: standaard, kerst, herfst, zomer – alle kleuren, goed leesbaar, automatisch per seizoen", () =>
{
    double Lum(string hex)
    {
        var h = hex.TrimStart('#'); if (h.Length == 8) h = h[2..];
        double C(int i) { var c = Convert.ToInt32(h.Substring(i, 2), 16) / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        return 0.2126 * C(0) + 0.7152 * C(2) + 0.0722 * C(4);
    }
    double Contrast(string a, string b) { var (x, y) = (Lum(a), Lum(b)); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
    Eq(4, AppThemes.All.Count);
    foreach (var t in AppThemes.All)
    {
        foreach (var k in AppThemes.Keys)
            True(t.Colors.TryGetValue(k, out var v) && System.Text.RegularExpressions.Regex.IsMatch(v, "^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$"), $"{t.Key}: kleur {k}");
        True(Contrast(t.Colors["Text"], t.Colors["Bg"]) >= 12, $"{t.Key}: tekst op achtergrond ({Contrast(t.Colors["Text"], t.Colors["Bg"]):0.0})");
        True(Contrast(t.Colors["Text2"], t.Colors["Card"]) >= 6, $"{t.Key}: grijze tekst op kaart ({Contrast(t.Colors["Text2"], t.Colors["Card"]):0.0})");
        True(Contrast(t.Colors["Text3"], t.Colors["Card"]) >= 3, $"{t.Key}: lichte tekst op kaart ({Contrast(t.Colors["Text3"], t.Colors["Card"]):0.0})");
        True(Contrast(t.Colors["OnAccent"], t.Colors["Accent"]) >= 3.8, $"{t.Key}: knoptekst op accent ({Contrast(t.Colors["OnAccent"], t.Colors["Accent"]):0.0})");
    }
    Eq("kerst", AppThemes.Resolve("auto", new DateTime(2026, 12, 5)).Key);
    Eq("herfst", AppThemes.Resolve("auto", new DateTime(2026, 10, 5)).Key);
    Eq("zomer", AppThemes.Resolve("auto", new DateTime(2026, 7, 5)).Key);
    Eq("standaard", AppThemes.Resolve("auto", new DateTime(2026, 3, 5)).Key);
    Eq("herfst", AppThemes.Resolve("HERFST", DateTime.Today).Key);
    Eq("standaard", AppThemes.Resolve("onzin", DateTime.Today).Key);
    Eq("standaard", AppThemes.Resolve(null, DateTime.Today).Key);
    var g = new GeneralOptions(); Eq("standaard", g.Theme); g.Theme = " Kerst "; Eq("kerst", g.Theme);
    // wordt bewaard
    var s = DefaultSettings(); s.General.Theme = "zomer";
    var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(s, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;
    Eq("zomer", back.General.Theme);
});

TestSync("Binnenkomst maar 1× per live: tweede keer niet, testknop wel, nieuwe live na 45 min of 'Nieuwe stream'", () =>
{
    var s = DefaultSettings();
    var now = new DateTime(2026, 11, 23, 20, 0, 0);
    var rules = new RuleEngine { Clock = () => now };
    StreamEvent Join(string user, bool test = false) => new() { Type = EventTypes.Member, User = user, DedupeKey = Guid.NewGuid().ToString("N"), IsTest = test };
    True(s.Triggers.Single(t => t.Id == "te-thomas").OncePerLive, "standaard aan voor binnenkomst-regels");
    Eq(DecisionKind.Play, rules.Evaluate(Join("thomas"), s, _ => 0).Kind, "eerste keer");
    now = now.AddMinutes(10);
    var second = rules.Evaluate(Join("thomas"), s, _ => 0);
    Eq(DecisionKind.AlreadyThisLive, second.Kind, "tweede keer zelfde live");
    True(second.Reason.Contains("al"), second.Reason);
    Eq(DecisionKind.Play, rules.Evaluate(Join("diego"), s, _ => 0).Kind, "andere kijker wel");
    now = now.AddMinutes(2);
    Eq(DecisionKind.Play, rules.Evaluate(Join("thomas", test: true), s, _ => 0).Kind, "testknop altijd");
    // nog steeds dezelfde live (events tussendoor)
    for (var i = 0; i < 5; i++) { now = now.AddMinutes(20); rules.Evaluate(new StreamEvent { Type = EventTypes.Like, User = "x", DedupeKey = Guid.NewGuid().ToString("N") }, s, _ => 0); }
    Eq(DecisionKind.AlreadyThisLive, rules.Evaluate(Join("thomas"), s, _ => 0).Kind, "na 100 min met events: nog dezelfde live");
    // bewaren en terugzetten (app herstart midden in de live)
    var saved = System.Text.Json.JsonSerializer.Deserialize<LiveState>(System.Text.Json.JsonSerializer.Serialize(rules.ExportLiveState()))!;
    var restarted = new RuleEngine { Clock = () => now.AddMinutes(3) };
    restarted.ImportLiveState(saved);
    Eq(DecisionKind.AlreadyThisLive, restarted.Evaluate(Join("thomas"), s, _ => 0).Kind, "na herstarten van de app");
    // 45+ minuten niets = nieuwe live
    now = now.AddMinutes(50);
    Eq(DecisionKind.Play, rules.Evaluate(Join("thomas"), s, _ => 0).Kind, "nieuwe live na 45 min stilte");
    var old = new RuleEngine { Clock = () => now.AddHours(5) };
    old.ImportLiveState(rules.ExportLiveState());
    Eq(DecisionKind.Play, old.Evaluate(Join("thomas"), s, _ => 0).Kind, "oude stand van een vorige live telt niet");
    // Nieuwe stream-knop
    now = now.AddMinutes(1);
    Eq(DecisionKind.AlreadyThisLive, rules.Evaluate(Join("thomas"), s, _ => 0).Kind);
    rules.ResetSession();
    Eq(DecisionKind.Play, rules.Evaluate(Join("thomas"), s, _ => 0).Kind, "na 'Nieuwe stream'");
    // uitgezet: speelt elke keer (na de cooldown)
    s.Triggers.Single(t => t.Id == "te-thomas").OncePerLive = false;
    now = now.AddMinutes(2);
    Eq(DecisionKind.Play, rules.Evaluate(Join("thomas"), s, _ => 0).Kind, "uit = elke keer");
});

TestSync("Opslag: versie 32 → 33 zet 'maar 1× per live' aan voor binnenkomst-regels van een kijker", () =>
{
    var s = DefaultSettings();
    var own = new EventTrigger { Id = "eigen", EventType = EventTypes.Member, MatchText = "nickstreams2", ShowId = "x" };
    var all = new EventTrigger { Id = "iedereen", EventType = EventTypes.Member, MatchText = "", ShowId = "x" };
    s.Triggers.Add(own); s.Triggers.Add(all);
    foreach (var t in s.Triggers) t.OncePerLive = false;
    s.Version = 32; SettingsStore.Migrate(s);
    True(own.OncePerLive, "eigen regel voor één kijker");
    True(s.Triggers.Single(t => t.Id == "te-thomas").OncePerLive, "Thomas");
    True(!all.OncePerLive, "regel voor iedereen blijft zoals hij was");
    True(own.Clone().OncePerLive, "kopie houdt de instelling");
});

Test("Helderheid: aanpassen tijdens een show werkt meteen", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var govee = NewGovee();
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = false, CalmShows = true };
    var engine = new LightShowEngine(govee, () => opts);
    var show = new LightShow { Id = "b", Name = "Helder", PlayExact = true };
    show.Steps.Clear();
    for (var i = 0; i < 6; i++) show.Steps.Add(LightStep.Color(i % 2 == 0 ? "#FF0000" : "#FE0000", 120));
    var hexes = new List<string>();
    engine.Frame += f => { lock (hexes) hexes.Add(f.ColorHex); };
    var play = engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(250);
    opts.ShowBrightness = 50;
    await play;
    Eq("#FF0000", hexes[0], "eerst vol");
    True(hexes.Last() is "#800000" or "#7F0000", "daarna half: " + string.Join(" ", hexes));
});

Test("Alleen zichtbare zones: bij elke soort show veranderen alleen zones 11–20, de rest blijft vast (uit of vaste kleur)", async () =>
{
    var shows = new (string name, bool calm, bool exact, bool zoneEffects, string rest)[]
    {
        ("precies", true, true, true, "#000000"),
        ("rustig + flitsen", true, false, true, "#3A1A08"),
        ("festival (rustig uit)", false, false, true, "#000000"),
        ("zonder zone-effecten", false, false, false, "#1E0A33"),
    };
    foreach (var (name, calm, exact, fx, rest) in shows)
    {
        using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
        using var govee = NewGovee();
        var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 20, LatencyMs = 0, ZoneEffects = fx, CalmShows = calm, CalmFlashes = true, FlashMode = FlashMode.PowerToggle };
        var engine = new LightShowEngine(govee, () => opts)
        { Zones = _ => new ZoneSetup(20, Enumerable.Range(11, 10).ToList(), false, true, ColorUtil.ParseHex(rest)) };
        LightShow show;
        if (exact)
        {
            show = new LightShow { Id = "e", Name = "e", PlayExact = true };
            show.Steps.Clear();
            show.Steps.Add(LightStep.Color("#FF1400", 150)); show.Steps.Add(LightStep.Off(100)); show.Steps.Add(LightStep.Split("#1E32FF", "#FF8A1E", 150));
        }
        else
        {
            show = Presets.Create("song-titanium", true);
        }
        using var cts = new CancellationTokenSource(exact ? 3000 : 2500);
        var start = exact ? 0 : (int)CalmShow.Build(show, false).First(f => f.Impact).AtMs - 600;
        try { await engine.PlayAsync(show, new[] { "127.0.0.1" }, cts.Token, startOffsetMs: Math.Max(0, start)); } catch (OperationCanceledException) { }
        await Task.Delay(200);
        List<string[]> zf; lock (lamp.ZoneFrames) zf = lamp.ZoneFrames.ToList();
        True(zf.Count >= 3, $"{name}: beelden via de zones ({zf.Count})");
        True(zf.All(z => z.Take(10).All(c => c == rest)), $"{name}: zones 1–10 altijd {rest}");
        True(zf.Select(z => string.Join(",", z.Skip(10))).Distinct().Count() >= 2, $"{name}: zones 11–20 veranderen wel");
        True(!lamp.Commands.Any(c => c.cmd == "turn" && c.data.TryGetProperty("value", out var v) && v.ToString() == "0"), $"{name}: lamp nooit helemaal uit (rest moet blijven)");
        True(zf.All(z => z.Length == 20), $"{name}: altijd per zone verstuurd, nooit één kleur voor de hele strip");
        True(!lamp.Commands.Any(c => c.cmd == "colorwc"), $"{name}: geen kleurcommando voor de hele strip");
    }
});

TestSync("Alleen zichtbare zones: instelling, restkleur en migratie naar versie 34", () =>
{
    var d = new GoveeDeviceConfig();
    Eq("#000000", d.RestZonesColor, "standaard uit");
    d.RestZonesColor = "3a1a08"; Eq("#3A1A08", d.RestZonesColor);
    d.RestZonesColor = "onzin"; Eq("#000000", d.RestZonesColor, "ongeldig = uit");
    var z = new ZoneSetup(5, new[] { 2, 3 }, false, true, (9, 9, 9));
    var m = z.Mask(Enumerable.Repeat(((byte)200, (byte)0, (byte)0), 5).ToList());
    Eq((byte)9, m[0].r); Eq((byte)200, m[1].r); Eq((byte)200, m[2].r); Eq((byte)9, m[4].r);
    var off = new ZoneSetup(5, new[] { 2 }, false);
    Eq((byte)200, off.Mask(Enumerable.Repeat(((byte)200, (byte)0, (byte)0), 5).ToList())[0].r, "uit = niets veranderen");
    var s = DefaultSettings();
    s.Devices.Add(new GoveeDeviceConfig { Ip = "1.2.3.4", VisibleZones = "11-20" });
    s.Devices.Add(new GoveeDeviceConfig { Ip = "1.2.3.5", VisibleZones = "" });
    s.Version = 33; SettingsStore.Migrate(s);
    True(s.Devices.Single(x => x.Ip == "1.2.3.4").OnlyVisibleZones, "zones ingevuld → aan");
    True(!s.Devices.Single(x => x.Ip == "1.2.3.5").OnlyVisibleZones, "geen zones → uit");
    Eq(35, s.Version);
    var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(s, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;
    True(back.Devices.Single(x => x.Ip == "1.2.3.4").OnlyVisibleZones, "bewaard");
});

TestSync("Opslag: versie 30 → 31 voegt de binnenkomst van Martin toe, eigen regels blijven", () =>
{
    var s = DefaultSettings();
    foreach (var t in s.Triggers.Where(t => t.Id == "te-martin").ToList()) s.Triggers.Remove(t);
    s.Triggers.Single(t => t.Id == "te-thomas").MatchText = "thomas, tommie";
    s.Version = 30; SettingsStore.Migrate(s);
    Eq(1, s.Triggers.Count(t => t.Id == "te-martin"), "Martin toegevoegd");
    Eq("thomas, tommie", s.Triggers.Single(t => t.Id == "te-thomas").MatchText, "aanpassing Thomas blijft");
    Eq(35, s.Version);
    SettingsStore.Migrate(s);
    Eq(1, s.Triggers.Count(t => t.Id == "te-martin"), "niet dubbel");
});

TestSync("Opslag: versie 28 → 29 zet de zichtbare segmenten 9–16 bij één strip (alleen als leeg)", () =>
{
    var s = DefaultSettings(); s.Devices.Add(new GoveeDeviceConfig { Ip = "192.168.1.5", Sku = "H619E" });
    s.Version = 28; SettingsStore.Migrate(s);
    Eq("11-20", s.Devices[0].VisibleZones, "via 9-16 naar de Direct-zones 11-20 (versie 30)");
    Eq("direct", s.Devices[0].ZoneMethod);
    var s2 = DefaultSettings(); s2.Devices.Add(new GoveeDeviceConfig { Ip = "192.168.1.5", VisibleZones = "1-4" });
    s2.Version = 28; SettingsStore.Migrate(s2);
    Eq("1-4", s2.Devices[0].VisibleZones, "eigen waarde blijft");
});

TestSync("Zones: Direct-pakket met eigen kleur per zone en segmentpakket (ptReal) byte voor byte", () =>
{
    var p = GoveeLanClient.DirectZonesPacket(new (byte, byte, byte)[] { (255, 0, 0), (0, 255, 0), (0, 0, 255) });
    Eq("BB 00 0B B0 01 03 FF 00 00 00 FF 00 00 00 FF", string.Join(" ", p.Take(15).Select(b => b.ToString("X2"))), "kop, aantal en kleuren per zone");
    Eq(p.Take(p.Length - 1).Aggregate((byte)0, (x, b) => (byte)(x ^ b)), p[^1], "controlebyte");
    // zelfde kleur overal = oude pakket voor de hele strip
    True(GoveeLanClient.DirectZonesPacket(Enumerable.Repeat(((byte)1, (byte)2, (byte)3), 20).ToList()).SequenceEqual(GoveeLanClient.DirectColorPacket(1, 2, 3, 20)), "gelijk aan hele-strip-pakket");
    var f = GoveeLanClient.SegmentColorFrame(0x12, 0x34, 0x56, (1 << 0) | (1 << 9) | (1 << 14));
    Eq(20, f.Length);
    Eq("33 05 15 01 12 34 56 00 00 00 00 00 01 42 00 00 00 00 00", string.Join(" ", f.Take(19).Select(b => b.ToString("X2"))), "segment 1, 10 en 15");
    Eq(f.Take(19).Aggregate((byte)0, (x, b) => (byte)(x ^ b)), f[19], "XOR over byte 0–18");
    Eq("1,2,3,18,19,20", string.Join(",", GoveeDeviceConfig.ParseZones("1-3, 18–20", 20)), "zones uit tekst");
    Eq("5,6", string.Join(",", GoveeDeviceConfig.ParseZones("0, 5 6, 99, 20-18x", 15)), "alleen geldige nummers");
});

Test("Zones: segmentkleuren gaan als ptReal naar de strip (zelfde kleur samen, max 12 per bericht)", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var govee = NewGovee();
    var zones = Enumerable.Range(0, 15).Select(i => i is 13 or 14 ? ((byte)255, (byte)200, (byte)0) : ((byte)0, (byte)0, (byte)40)).ToList();
    await govee.SegmentColorsAsync("127.0.0.1", zones);
    await WaitFor(() => lamp.Commands.Any(m => m.cmd == "ptReal"), 2000, "ptReal ontvangen");
    var cmds = lamp.Commands.Last(m => m.cmd == "ptReal").data.GetProperty("command");
    Eq(2, cmds.GetArrayLength(), "twee kleuren = twee pakketjes");
    var masks = cmds.EnumerateArray().Select(c => Convert.FromBase64String(c.GetString()!)).Select(b => b[12] | (b[13] << 8)).OrderBy(x => x).ToArray();
    Eq((1 << 13) - 1, masks[0], "segment 1–13 blauw");
    Eq((1 << 13) | (1 << 14), masks[1], "segment 14 en 15 geel");
});

TestSync("Binnenkomst: Thomas, Diego en Martin krijgen hun eigen show, andere kijkers niet", () =>
{
    var s = DefaultSettings();
    var thomas = s.Triggers.Single(t => t.Id == "te-thomas");
    var diego = s.Triggers.Single(t => t.Id == "te-diego");
    Eq("preset-song-thomas", thomas.ShowId); Eq("preset-song-diego", diego.ShowId);
    True(s.Shows.Any(x => x.Id == "preset-song-thomas") || Presets.AllKeys.Contains("song-thomas"), "show Thomas bestaat");
    Eq(28440, thomas.SoundDurationMs, "volgende show wacht tot de sound van Thomas klaar is");
    Eq(31974, diego.SoundDurationMs);
    var martin = s.Triggers.Single(t => t.Id == "te-martin");
    Eq("preset-song-c4", martin.ShowId, "Martin: show op de C4-sound");
    Eq(42841, martin.SoundDurationMs, "volgende show wacht tot de C4-sound klaar is");
    True(Math.Abs(Presets.Create("song-c4").TotalDurationMs - 42841) <= 60, "show C4 even lang als de sound");
    StreamEvent Join(string user, string display = "") => new() { Type = EventTypes.Member, RawType = "member", User = user, DisplayName = display };
    Eq("te-thomas", RuleEngine.SelectTrigger(Join("thomas"), s.Triggers)?.Id, "Thomas");
    Eq("te-thomas", RuleEngine.SelectTrigger(Join("@Thomas"), s.Triggers)?.Id, "hoofdletters en @ maken niet uit");
    Eq("te-diego", RuleEngine.SelectTrigger(Join("diego_123", "Diego"), s.Triggers)?.Id, "op weergavenaam");
    Eq("te-martin", RuleEngine.SelectTrigger(Join("martin"), s.Triggers)?.Id, "Martin");
    True(RuleEngine.SelectTrigger(Join("martina"), s.Triggers) == null, "Martina is niet Martin");
    True(RuleEngine.SelectTrigger(Join("thomasvdb"), s.Triggers) == null, "andere kijker met bijna dezelfde naam: geen show");
    True(RuleEngine.SelectTrigger(Join("piet"), s.Triggers) == null, "andere kijker: geen show");
    // een algemene binnenkomst-regel blijft voor iedereen werken, maar Thomas krijgt zijn eigen
    s.Triggers.Add(new EventTrigger { Id = "alle", Name = "Iedereen", EventType = EventTypes.Member, ShowId = "preset-" + Presets.Party, Priority = Priorities.Critical });
    Eq("alle", RuleEngine.SelectTrigger(Join("piet"), s.Triggers)?.Id);
    Eq("te-thomas", RuleEngine.SelectTrigger(Join("thomas"), s.Triggers)?.Id, "eigen regel gaat voor, ook bij hogere prioriteit van de algemene");
    // meerdere namen
    thomas.MatchText = "thomas, tommie";
    Eq("te-thomas", RuleEngine.SelectTrigger(Join("tommie"), s.Triggers)?.Id, "tweede naam");
    // songs: 49, de nieuwe twee precies zo lang als de sound
    var th = SongShows.All.Single(x => x.Key == "song-thomas"); var di = SongShows.All.Single(x => x.Key == "song-diego");
    var thMs = Presets.Create("song-thomas").TotalDurationMs; var diMs = Presets.Create("song-diego").TotalDurationMs;
    True(Math.Abs(thMs - 28395) <= 50, $"show Thomas {thMs} ms ≈ sound 28,4 s");
    True(Math.Abs(diMs - 31974) <= 50, $"show Diego {diMs} ms ≈ sound 32,0 s");
    Eq(50, SongShows.All.Count());
});

TestSync("Opslag: versie 26 → 28 voegt de binnenkomst-regels toe (één keer)", () =>
{
    var s = DefaultSettings();
    foreach (var t in s.Triggers.Where(t => t.Id.StartsWith("te-")).ToList()) s.Triggers.Remove(t);
    s.Version = 26; SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(4, s.Triggers.Count(t => t.Id.StartsWith("te-")));
    SettingsStore.Migrate(s);
    Eq(4, s.Triggers.Count(t => t.Id.StartsWith("te-")), "niet dubbel");
});

TestSync("Kerst-overlays: tips tellen voor doel, ranking, recent, vandaag en weekkampioen", () =>
{
    var dir = TempDir();
    var stats = new DonationStats(dir);
    var o = new OverlayOptions { GoalCents = 10000, GoalStartUtc = DateTime.UtcNow.AddHours(-1) };
    var now = DateTime.UtcNow;
    StreamEvent Tip(string id, string name, long cents, bool test = false, string kind = "", int q = 1, string msg = "", double minAgo = 0) => new()
    {
        Type = EventTypes.Tip, DedupeKey = "dw:" + id, User = name, TotalCoins = cents, IsTest = test, TipKind = kind, GiftCount = q,
        TipMessage = msg, OccurredAtUtc = now.AddMinutes(-minAgo)
    };
    stats.Add(Tip("1", "Anna", 500, msg: "Fijne kerst!", minAgo: 3), now.AddMinutes(-3));
    stats.Add(Tip("2", "Bram", 2000, kind: TipKinds.Shoutout, minAgo: 2), now.AddMinutes(-2));
    stats.Add(Tip("3", "anna", 1000, minAgo: 1), now.AddMinutes(-1));
    stats.Add(Tip("4", "TestViewer", 500, test: true), now);
    True(stats.Add(Tip("1", "Anna", 500), now) == null, "dubbele tip telt niet");
    var j = System.Text.Json.JsonSerializer.SerializeToElement(stats.Snapshot(o, now));
    Eq("€ 35,00", j.GetProperty("goal").GetProperty("current").GetString(), "doel zonder testtips");
    Eq(35.0, j.GetProperty("goal").GetProperty("percent").GetDouble());
    Eq("€ 65,00", j.GetProperty("goal").GetProperty("remaining").GetString());
    var rk = j.GetProperty("ranking");
    Eq("Bram", rk[0].GetProperty("name").GetString()); Eq("€ 20,00", rk[0].GetProperty("amount").GetString());
    Eq("anna", rk[1].GetProperty("name").GetString(), "Anna + anna samen"); Eq("€ 15,00", rk[1].GetProperty("amount").GetString());
    Eq(4, j.GetProperty("recent").GetArrayLength(), "testtip wel zichtbaar in recent");
    Eq("TestViewer", j.GetProperty("recent")[0].GetProperty("name").GetString(), "nieuwste eerst");
    True(j.GetProperty("recent")[0].GetProperty("test").GetBoolean(), "gemarkeerd als test");
    Eq("TestViewer", j.GetProperty("last").GetProperty("name").GetString(), "laatste supporter ook bij test");
    Eq("Fijne kerst!", j.GetProperty("recent")[3].GetProperty("message").GetString());
    Eq(3, j.GetProperty("today").GetProperty("count").GetInt32(), "vandaag zonder testtip");
    Eq("Bram", j.GetProperty("weekChampion").GetProperty("name").GetString());
    Eq(1, j.GetProperty("alerts").GetArrayLength(), "alleen de nieuwe alert (testtip ook), oude zijn al voorbij");
    Eq("TestViewer", j.GetProperty("alerts")[0].GetProperty("name").GetString());
    // 3 tips tegelijk: alerts na elkaar, nooit over elkaar
    stats.Add(Tip("5", "Cor", 100), now); stats.Add(Tip("6", "Dirk", 200), now); stats.Add(Tip("7", "Eva", 300), now);
    var al = System.Text.Json.JsonSerializer.SerializeToElement(stats.Snapshot(o, now)).GetProperty("alerts");
    Eq(4, al.GetArrayLength());
    for (var i = 1; i < al.GetArrayLength(); i++)
        True(al[i].GetProperty("showAt").GetInt64() >= al[i - 1].GetProperty("showAt").GetInt64() + o.AlertMs, "alert na de vorige");
    // Testtips meetellen
    o.CountTests = true;
    j = System.Text.Json.JsonSerializer.SerializeToElement(stats.Snapshot(o, now));
    Eq("€ 46,00", j.GetProperty("goal").GetProperty("current").GetString(), "35 + 5 test + 6");
    // Doel terugzetten
    o.GoalStartUtc = now.AddSeconds(1);
    j = System.Text.Json.JsonSerializer.SerializeToElement(stats.Snapshot(o, now));
    Eq("€ 0,00", j.GetProperty("goal").GetProperty("current").GetString());
    // Bewaard na herstart
    var again = new DonationStats(dir);
    Eq(7, again.Count, "tips bewaard in donations.json");
    again.Clear(); Eq(0, new DonationStats(dir).Count, "wissen");
});

Test("Kerst-overlays: server op localhost geeft pagina's en de stand", async () =>
{
    var dir = TempDir();
    var stats = new DonationStats(dir);
    var o = new OverlayOptions { Port = 7590 };
    using var server = new OverlayServer(stats, () => o);
    server.Apply();
    True(server.IsRunning, server.Status);
    stats.Add(new StreamEvent { Type = EventTypes.Tip, DedupeKey = "dw:x", User = "<b>Hacker</b>", TotalCoins = 750, OccurredAtUtc = DateTime.UtcNow }, DateTime.UtcNow);
    using var http = new HttpClient();
    var state = await http.GetStringAsync("http://127.0.0.1:7590/api/state");
    True(state.Contains("\\u003Cb\\u003EHacker") || state.Contains("\\u003cb\\u003eHacker"), "naam als JSON-tekst (geen HTML): " + state[..Math.Min(200, state.Length)]);
    foreach (var v in OverlayServer.Views)
    {
        var html = await http.GetStringAsync($"http://127.0.0.1:7590/kerst/{v.Path}");
        True(html.Contains($"data-view=\"{v.Path}\""), v.Path);
        True(!html.Contains("__"), "geen lege plaatshouders in " + v.Path);
        var html2 = await http.GetStringAsync(OverlayServer.ViewUrl(7590, v.Path));
        True(html2.Contains($"data-view=\"{v.Path}\""), v.Path + ".html (voor TikTok LIVE Studio)");
        True(OverlayServer.ViewUrl(7590, v.Path).EndsWith(".html"), "eindigt op .html");
    }
    True((await http.GetStringAsync("http://127.0.0.1:7590/")).Contains("/kerst/alert"), "overzicht");
    var nf = await http.GetAsync("http://127.0.0.1:7590/geheim");
    Eq(System.Net.HttpStatusCode.NotFound, nf.StatusCode);
    // Poort bezet → duidelijke melding, geen crash
    using var second = new OverlayServer(stats, () => o);
    second.Apply();
    True(!second.IsRunning && second.Status.Contains("7590"), second.Status);
    o.Enabled = false; server.Apply();
    True(!server.IsRunning, "uit");
});

Test("Kerst-overlays: https met eigen certificaat voor kerst.slc-overlay.nl (TikTok LIVE Studio)", async () =>
{
    var dir = TempDir();
    var cert = OverlayCert.LoadOrCreate(dir);
    True(cert.Leaf.HasPrivateKey, "sleutel aanwezig");
    Eq(cert.Ca.Subject, cert.Leaf.Issuer, "ondertekend door eigen basiscertificaat");
    True(cert.Leaf.NotAfter > DateTime.Now.AddDays(700), "ruim 2 jaar geldig");
    var again = OverlayCert.LoadOrCreate(dir);
    Eq(cert.Leaf.Thumbprint, again.Leaf.Thumbprint, "zelfde certificaat na herstart (niet steeds opnieuw vertrouwen)");
    var stats = new DonationStats(dir);
    var o = new OverlayOptions { Port = 7594 };
    var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var server = new OverlayServer(stats, () => o, logs.Enqueue, () => cert.Leaf);
    server.Apply();
    True(server.TlsRunning, "https draait");
    Eq(7595, server.TlsPort);
    Eq("https://kerst.slc-overlay.nl:7595/kerst/alles.html", OverlayServer.TikTokUrl(7594, "alles"));
    string? chainError = null;
    var handler = new SocketsHttpHandler
    {
        UseProxy = false,   // rechtstreeks naar de app, niet via een proxy
        // de domeinnaam naar 127.0.0.1 laten wijzen, zoals het hosts-bestand doet
        ConnectCallback = async (ctx, ct) =>
        {
            var sock = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            await sock.ConnectAsync(System.Net.IPAddress.Loopback, ctx.DnsEndPoint.Port, ct);
            return new System.Net.Sockets.NetworkStream(sock, true);
        },
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            // zoals een browser die het basiscertificaat vertrouwt: keten + domeinnaam moeten kloppen
            RemoteCertificateValidationCallback = (_, c, _, errors) =>
            {
                if ((errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) != 0) { chainError = "naam klopt niet"; return false; }
                using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
                chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(cert.Ca);
                chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                var ok = chain.Build(new System.Security.Cryptography.X509Certificates.X509Certificate2(c!));
                if (!ok) chainError = string.Join(", ", chain.ChainStatus.Select(x => x.StatusInformation));
                return ok;
            }
        }
    };
    using var http = new HttpClient(handler);
    string html;
    try { html = await http.GetStringAsync("https://kerst.slc-overlay.nl:7595/kerst/alles.html"); }
    catch (Exception ex) { await Task.Delay(300); throw new Exception($"https mislukt: {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message} | {ex.InnerException?.InnerException?.Message} | keten: {chainError} | server: {string.Join(" / ", logs)}"); }
    True(chainError == null, "certificaat geldig: " + chainError);
    True(html.Contains("data-view=\"alles\""), "pagina via https");
    var state = await http.GetStringAsync("https://kerst.slc-overlay.nl:7595/api/state");
    True(state.Contains("\"goal\""), "stand via https");
    // gewoon http blijft werken (OBS)
    using var plain = new HttpClient();
    True((await plain.GetStringAsync(OverlayServer.ViewUrl(7594, "doel"))).Contains("data-view=\"doel\""), "http voor OBS");
    server.Stop();
    True(!server.TlsRunning && !server.IsRunning, "alles uit");
});

Test("Kerst-overlays: DonateWave-tip komt in de overlays, ook zonder lichtregel", async () =>
{
    var dir = TempDir();
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    var t0 = DateTime.UtcNow;
    app.HandleEvent(new StreamEvent { Type = EventTypes.Tip, RawType = "tip.received", DedupeKey = "dw:a1", User = "Kees", TotalCoins = 1500, OccurredAtUtc = t0 });
    app.HandleEvent(new StreamEvent { Type = EventTypes.Tip, RawType = "tip.received", DedupeKey = "dw:a2", User = "Lies", TotalCoins = 500, TipKind = TipKinds.Shoutout, GiftCount = 1, CoinsPerItem = 500, OccurredAtUtc = t0 });
    Eq(2, app.Donations.Count);
    var j = System.Text.Json.JsonSerializer.SerializeToElement(app.Donations.Snapshot(app.Settings.Overlays, t0));
    Eq("Lies", j.GetProperty("last").GetProperty("name").GetString());
    var al = j.GetProperty("alerts");
    var tip = al.EnumerateArray().First(a => a.GetProperty("name").GetString() == "Kees");
    var so = al.EnumerateArray().First(a => a.GetProperty("name").GetString() == "Lies");
    var ms0 = new DateTimeOffset(t0).ToUnixTimeMilliseconds();
    True(Math.Abs(tip.GetProperty("showAt").GetInt64() - (ms0 - 140)) < 5, "gewone tip: tegelijk met DonateWave");
    True(so.GetProperty("showAt").GetInt64() >= ms0 + 790 + 7500 + 795 - 5, "shout-out: na de animatie");
    await Task.CompletedTask;
    app.Queue.StopAll();
});

TestSync("Kerst-TikTok-overlays: leaderboard, Gift Gallery, grootste gift, laatste volger/sub en giftalerts", () =>
{
    var dir = TempDir();
    var t = new TikTokStats(dir);
    var o = new OverlayOptions { TikTokAlertMs = 5000 };
    StreamEvent G(string id, string user, string gift, int n, long per, bool streak = false, bool test = false, string display = "") => new()
    { Type = EventTypes.Gift, RawType = "gift", DedupeKey = id, User = user, DisplayName = display, GiftName = gift, GiftCount = n, CoinsPerItem = per, TotalCoins = per * n, StreakInProgress = streak, IsTest = test };
    True(t.Add(G("g0", "kees", "Rose", 3, 1, streak: true)) == null, "lopende combo telt nog niet");
    t.Add(G("g1", "kees", "Rose", 5, 1, display: "Kees 🎅"));
    t.Add(G("g2", "lies", "Galaxy", 1, 1000));
    t.Add(G("g3", "@Kees", "Rose", 10, 1));
    t.Add(G("g4", "piet", "Doughnut", 2, 30));
    True(t.Add(G("g4", "piet", "Doughnut", 2, 30)) == null, "dubbel event telt niet");
    t.Add(G("g5", "test", "Lion", 1, 29999, test: true));
    t.Add(new StreamEvent { Type = EventTypes.Follow, DedupeKey = "f1", User = "anna", DisplayName = "Anna" });
    t.Add(new StreamEvent { Type = EventTypes.Subscribe, DedupeKey = "s1", User = "bob" });
    True(t.Add(new StreamEvent { Type = EventTypes.Like, DedupeKey = "l1", User = "x", LikeCount = 5 }) == null, "likes niet");
    var j = System.Text.Json.JsonSerializer.SerializeToElement(t.Snapshot(o, DateTime.UtcNow));
    var rk = j.GetProperty("ranking").EnumerateArray().ToList();
    Eq(3, rk.Count, "test-gift telt niet mee in de ranking");
    Eq("lies", rk[0].GetProperty("name").GetString());
    Eq(1000, rk[0].GetProperty("coins").GetInt64());
    Eq(60, rk[1].GetProperty("coins").GetInt64(), "Piet 2 × 30");
    Eq(15, rk[2].GetProperty("coins").GetInt64(), "kees en @Kees samen: 5 + 10 rozen");
    Eq("1.000 coins", rk[0].GetProperty("coinsText").GetString());
    var gal = j.GetProperty("gallery").EnumerateArray().ToList();
    Eq("Galaxy", gal[0].GetProperty("gift").GetString(), "duurste gift eerst");
    var rose = gal.Single(x => x.GetProperty("gift").GetString() == "Rose");
    Eq(15, rose.GetProperty("count").GetInt32(), "15 rozen");
    Eq(1, rose.GetProperty("tier").GetInt32(), "roos = zuurstokje");
    Eq(4, gal[0].GetProperty("tier").GetInt32(), "Galaxy (1000) = kerstboom");
    Eq("lies", j.GetProperty("topGift").GetProperty("name").GetString(), "grootste gift: Galaxy van lies");
    Eq("Kees 🎅", rk[2].GetProperty("name").GetString(), "weergavenaam");
    Eq("Anna", j.GetProperty("lastFollower").GetProperty("name").GetString());
    Eq("bob", j.GetProperty("lastSub").GetProperty("name").GetString());
    var al = j.GetProperty("alerts").EnumerateArray().ToList();
    Eq(5, al.Count, "alerts: elke gift (ook de test) – zo zie je bij testen dat het werkt");
    for (var i = 1; i < al.Count; i++)
        True(al[i].GetProperty("showAt").GetInt64() >= al[i - 1].GetProperty("showAt").GetInt64() + 5000, "alerts nooit over elkaar");
    Eq(5, al.Last().GetProperty("tier").GetInt32(), "Lion = kerstster");
    o.CountTests = true;
    var j2 = System.Text.Json.JsonSerializer.SerializeToElement(t.Snapshot(o, DateTime.UtcNow));
    Eq(29999, j2.GetProperty("topGift").GetProperty("coins").GetInt64(), "testgifts meetellen");
    // Nieuwe stream
    o.TikTokStartUtc = DateTime.UtcNow.AddSeconds(1);
    var j3 = System.Text.Json.JsonSerializer.SerializeToElement(t.Snapshot(o, DateTime.UtcNow.AddSeconds(2)));
    Eq(0, j3.GetProperty("ranking").GetArrayLength(), "nieuwe stream: leeg");
    True(j3.GetProperty("lastFollower").ValueKind == System.Text.Json.JsonValueKind.Null, "nieuwe stream: geen volger");
    t.SaveNow();
    Eq(t.Count, new TikTokStats(dir).Count, "bewaard in tiktok.json");
});

Test("Kerst-TikTok-overlays: pagina's en /api/tiktok, giften komen binnen ook als de lampen uit staan", async () =>
{
    var dir = TempDir();
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    app.Settings.Overlays.Port = 7596; app.Overlays.Apply();
    True(app.Overlays.IsRunning, app.Overlays.Status);
    app.HandleEvent(new StreamEvent { Type = EventTypes.Gift, RawType = "gift", DedupeKey = "x1", User = "<img src=x onerror=alert(1)>", GiftName = "Rose", GiftCount = 1, CoinsPerItem = 1, TotalCoins = 1 });
    app.HandleEvent(new StreamEvent { Type = EventTypes.Follow, RawType = "follow", DedupeKey = "x2", User = "anna" });
    Eq(2, app.TikTok.Count);
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
    var api = await http.GetStringAsync("http://127.0.0.1:7596/api/tiktok");
    True(!api.Contains("<img"), "kijkersnaam als JSON-tekst, nooit als HTML");
    True(api.Contains("anna"), "volger in de stand");
    foreach (var v in OverlayServer.Views.Where(v => OverlayServer.IsTikTokView(v.Path)))
    {
        var html = await http.GetStringAsync(OverlayServer.ViewUrl(7596, v.Path));
        True(html.Contains($"data-view=\"{v.Path}\"") && html.Contains("/api/tiktok"), v.Path);
        True(!html.Contains("__"), "geen lege plaatshouders in " + v.Path);
        True(!html.Contains("innerHTML"), "geen innerHTML in " + v.Path);
    }
    app.ResetTikTokStream();
    var after = System.Text.Json.JsonSerializer.SerializeToElement(app.TikTok.Snapshot(app.Settings.Overlays, DateTime.UtcNow.AddSeconds(1)));
    Eq(0, after.GetProperty("ranking").GetArrayLength(), "nieuwe stream");
    app.Overlays.Stop();
    app.Queue.StopAll();
});

Test("Follow: 2 follows na elkaar – licht voor de tweede pas als de sound van de eerste klaar is", async () =>
{
    var dir = TempDir();
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    app.Settings.Lighting.CommandDelayMs = 30; app.Settings.Lighting.LatencyMs = 0; app.Settings.Queue.GapMs = 0;
    app.Settings.Devices.Add(new GoveeDeviceConfig { Name = "H619E", Ip = "127.0.0.1", Sku = "H619E" });
    var follow = app.Settings.Triggers.First(t => t.EventType == EventTypes.Follow && t.Enabled);
    follow.CooldownSeconds = 0; follow.MaxInQueue = 0;
    var showMs = app.Settings.Shows.Single(x => x.Id == follow.ShowId).TotalDurationMs;
    follow.SoundDurationSeconds = "4,5";
    Eq(4500, follow.SoundDurationMs, "4,5 s ingevuld");
    True(showMs < 4500, $"show ({showMs} ms) is korter dan de sound");
    var starts = new List<DateTime>();
    app.Queue.Started += _ => { lock (starts) starts.Add(DateTime.UtcNow); };
    StreamEvent Ev(string u) => new() { Type = EventTypes.Follow, RawType = "follow", User = u, IsTest = true, DedupeKey = "f:" + u + Guid.NewGuid().ToString("N") };
    app.HandleEvent(Ev("anna"));
    app.HandleEvent(Ev("bram"));
    await WaitFor(() => { lock (starts) return starts.Count == 2; }, 9000, "beide follows gestart");
    var gap = (starts[1] - starts[0]).TotalMilliseconds;
    True(gap >= 4480 && gap < 4900, $"tweede follow pas na 4,5 s sound ({gap:0} ms)");
    // Zonder sound-duur: direct na de show
    follow.SoundDurationMs = 0;
    starts.Clear();
    app.HandleEvent(Ev("cor")); app.HandleEvent(Ev("dirk"));
    await WaitFor(() => { lock (starts) return starts.Count == 2; }, 9000, "beide follows gestart (zonder sound-duur)");
    var gap2 = (starts[1] - starts[0]).TotalMilliseconds;
    True(gap2 < showMs + 600, $"zonder sound-duur direct na de show ({gap2:0} ms, show {showMs} ms)");
    app.Queue.StopAll();
});

Test("DonateWave shout-out: show start = tip + 790 ms + animatie + 795 ms (gemeten op de overlay)", async () =>
{
    var dir = TempDir();
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    app.Settings.Lighting.CommandDelayMs = 30; app.Settings.Lighting.LatencyMs = 0; app.Settings.Queue.GapMs = 0;
    app.Settings.Devices.Add(new GoveeDeviceConfig { Name = "H619E", Ip = "127.0.0.1", Sku = "H619E" });
    app.Settings.DonateWave.OverlayDelayMs = 300;
    var spiky = app.Settings.Triggers.Single(t => t.Id == "tw-special-spikygroove");
    Eq(7500, spiky.StartDelayMs, "animatie Spiky Groove");
    spiky.StartDelayMs = 400;                       // korter voor de test
    DateTime? started = null;
    app.Queue.Started += _ => started ??= DateTime.UtcNow;
    var t0 = DateTime.UtcNow;
    app.HandleEvent(new StreamEvent { Type = EventTypes.Tip, RawType = "tip.received", TotalCoins = 500, TipKind = TipKinds.Shoutout,
                                      IsTest = true, OccurredAtUtc = t0, DedupeKey = "dw:t-" + Guid.NewGuid().ToString("N") });
    await WaitFor(() => started != null, 4000, "show gestart");
    var ms = (started!.Value - t0).TotalMilliseconds;
    True(ms >= 2265 && ms < 2650, $"start na 300 + 790 + 400 + 795 = 2285 ms ({ms:0} ms)");
    app.Queue.StopAll();
});

Test("DonateWave: 2 shout-outs tegelijk = animatie 1, animatie 2 + sound 2, dan sound 1 (gemeten)", async () =>
{
    var dir = TempDir();
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    app.Settings.Lighting.CommandDelayMs = 30; app.Settings.Lighting.LatencyMs = 0; app.Settings.Queue.GapMs = 0;
    app.Settings.Devices.Add(new GoveeDeviceConfig { Name = "H619E", Ip = "127.0.0.1", Sku = "H619E" });
    app.Settings.DonateWave.OverlayDelayMs = 200;
    app.Settings.DonateWave.AlertGapMs = 300;
    app.Settings.DonateWave.BetweenAnimationsMs = 500;
    var shortShow = new LightShow { Id = "kort", Name = "Kort", Steps = new ObservableCollection<LightStep> { LightStep.Color("#FF0000", 500), LightStep.Color("#00FF00", 500) } };
    app.Settings.Shows.Add(shortShow);
    foreach (var id in new[] { "tw-special-spikygroove", "tw-special-enchantedhat" })
    {
        var t = app.Settings.Triggers.Single(x => x.Id == id);
        t.ShowId = "kort"; t.StartDelayMs = 400;
    }
    var starts = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
    app.Queue.Started += i => starts[i.TriggerId] = DateTime.UtcNow;
    var t0 = DateTime.UtcNow;
    StreamEvent Ev(long cents, string id) => new() { Type = EventTypes.Tip, RawType = "tip.received", TotalCoins = cents, TipKind = TipKinds.Shoutout,
                                                     IsTest = true, OccurredAtUtc = t0, DedupeKey = "dw:" + id + Guid.NewGuid().ToString("N") };
    app.HandleEvent(Ev(500, "a"));   // Spiky Groove
    app.HandleEvent(Ev(800, "b"));   // Enchanted Hat, op hetzelfde moment gestuurd
    await WaitFor(() => starts.Count == 2, 10000, "beide shows gestart");
    var spiky = (starts["tw-special-spikygroove"] - t0).TotalMilliseconds;
    var hat = (starts["tw-special-enchantedhat"] - t0).TotalMilliseconds;
    // anim 1: 200+790 → 990..1390 · anim 2: 1390+500 → 1890..2290 · sound 2: +795 = 3085 · klaar: 3085 + max(1000+300, 2200) = 5285
    // sound 1: 5285 + 1500 = 6785
    True(hat >= 3065 && hat < 3400, $"tweede shout-out speelt als eerste zijn sound ({hat:0} ms)");
    True(spiky >= 6765 && spiky < 7100, $"sound van de eerste komt als laatste ({spiky:0} ms)");
    app.Queue.StopAll();
});

TestSync("DonateWave-overlaywachtrij: volgorde en tijden zoals gemeten op de echte overlay", () =>
{
    var dir = TempDir();
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    Eq(0, app.Settings.DonateWave.OverlayDelayMs, "standaard geen correctie");
    Eq(3240, app.Settings.DonateWave.AlertGapMs, "voorleesstem gemeten");
    Eq(1735, app.Settings.DonateWave.BetweenAnimationsMs, "animatie → animatie gemeten");
    var t0 = DateTime.UtcNow.AddSeconds(5);
    // Meting: Spiky Groove alleen → sound ±9,1 s na created_at; Desert King → ±12,2 s
    Eq(790.0 + 7500 + 795, (app.DonateWaveSoundStart(t0, 7500, 29727) - t0).TotalMilliseconds, "Spiky Groove");
    var tDk = t0.AddSeconds(100);
    Eq(790.0 + 10560 + 795, (app.DonateWaveSoundStart(tDk, 10560, 35709) - tDk).TotalMilliseconds, "Desert King");
    // Gewone tip, overlay vrij: sound 140 ms vóór created_at
    var tN = t0.AddSeconds(300);
    Eq(-140.0, (app.DonateWaveSoundStart(tN, 0, 27115) - tN).TotalMilliseconds, "gewone tip");
    // Gewone tip terwijl de overlay bezig is: wacht tot sound + voorleesstem klaar zijn, dan +1500
    var tB = t0.AddSeconds(500);
    var s1 = app.DonateWaveSoundStart(tB, 7000, 50000);
    var s2 = app.DonateWaveSoundStart(tB.AddSeconds(10), 0, 20000);
    Eq(790.0 + 7000 + 795, (s1 - tB).TotalMilliseconds);
    Eq(790.0 + 7000 + 795 + 50000 + 3240 + 1500, (s2 - tB).TotalMilliseconds, "na sound 1 + voorleesstem + 1500");
    // 3 shout-outs vlak na elkaar (gemeten: Royal Voyage, Spiky Groove, Enchanted Hat)
    var t3 = t0.AddSeconds(800);
    app.DonateWaveSoundStart(t3, 6374, 28500);
    app.DonateWaveSoundStart(t3.AddMilliseconds(300), 7500, 29727);
    app.DonateWaveSoundStart(t3.AddMilliseconds(600), 7300, 27637);
    var p = app.DonateWavePlannedStarts().TakeLast(3).Select(x => (x - t3).TotalMilliseconds).ToArray();
    var aEnd = 790 + 6374;                            // animatie 1 klaar
    var bSound = aEnd + 1735 + 7500 + 795;            // animatie 2 + sound 2
    var bEnd = bSound + 29727 + 3240;
    var cSound = bEnd + 2437 + 7300 + 795;            // animatie 3 + sound 3
    var cEnd = cSound + 27637 + 3240;
    Eq((double)bSound, p[1], "shout-out 2 direct na zijn animatie");
    Eq((double)cSound, p[2], "shout-out 3 daarna");
    Eq((double)(cEnd + 1500), p[0], "sound van shout-out 1 als laatste");
    True(p[1] < p[2] && p[2] < p[0], "volgorde 2, 3, 1");
    // Gewone tip tijdens een animatie: duwt de shout-out niet opzij
    var t4 = t0.AddSeconds(1200);
    var q1 = app.DonateWaveSoundStart(t4, 6000, 10000, quantity: 2);
    var q2 = app.DonateWaveSoundStart(t4.AddSeconds(1), 0, 5000);
    Eq(790.0 + 6000 + 795, (q1 - t4).TotalMilliseconds, "shout-out ×2 niet uitgesteld");
    Eq(790.0 + 6000 + 795 + 20000 + 3240 + 1500, (q2 - t4).TotalMilliseconds, "gewone tip na 2× de sound");
    // Shout-out komt binnen terwijl gewone tips wachten: gaat vóór die tips
    var t5 = t0.AddSeconds(1600);
    var n1 = app.DonateWaveSoundStart(t5, 0, 30000);
    var n2 = app.DonateWaveSoundStart(t5.AddSeconds(1), 0, 30000);
    var sp = app.DonateWaveSoundStart(t5.AddSeconds(2), 5000, 20000);
    var n2b = app.DonateWavePlannedStarts()[^2];
    var n1End = -140 + 30000 + 3240;
    Eq((double)(n1End + 2437 + 5000 + 795), (sp - t5).TotalMilliseconds, "shout-out met voorrang");
    Eq((double)(n1End + 2437 + 5000 + 795 + 20000 + 3240 + 1500), (n2b - t5).TotalMilliseconds, "gewone tip daarna");
    // Correctie verschuift alles
    app.Settings.DonateWave.OverlayDelayMs = 250;
    var t6 = t0.AddSeconds(2200);
    Eq(250.0 + 790 + 6000 + 795, (app.DonateWaveSoundStart(t6, 6000, 30000) - t6).TotalMilliseconds, "correctie +250");
});

TestSync("DonateWave: overlay-testtip (special, quantity) uit de echte API wordt goed gelezen en gekozen", () =>
{
    var s = DefaultSettings();
    const string body = "{\"events\":[{\"id\":\"a1\",\"type\":\"integration.test\",\"cursor\":\"60\",\"created_at\":\"2026-11-12T17:43:17.159312+00:00\",\"data\":{\"test\":true,\"source\":\"overlay_test_tip\",\"tip_id\":\"x\",\"special\":true,\"currency\":\"eur\",\"quantity\":1,\"lucky_wheel\":false,\"amount_cents\":800,\"display_name\":\"TestViewer\"}},{\"id\":\"a2\",\"type\":\"tip.received\",\"cursor\":\"61\",\"created_at\":\"2026-11-12T17:43:18.381191+00:00\",\"data\":{\"special\":true,\"currency\":\"eur\",\"quantity\":2,\"lucky_wheel\":false,\"amount_cents\":1000,\"display_name\":\"Fan\"}}],\"next_cursor\":\"61\",\"poll_after_seconds\":2}";
    var dw = new DonateWaveClient(new ErrorCenter()) { UtcNow = () => new DateTime(2026, 11, 12, 17, 43, 20, DateTimeKind.Utc) };
    var got = new List<StreamEvent>(); dw.EventReceived += e => got.Add(e);
    dw.Process(body);
    Eq(2, got.Count);
    Eq(TipKinds.Shoutout, got[0].TipKind); Eq(true, got[0].IsTest); Eq(1, got[0].GiftCount);
    Eq("tw-special-enchantedhat", RuleEngine.SelectTrigger(got[0], s.Triggers)?.Id, "€ 8 shout-out = Enchanted Hat");
    Eq(2, got[1].GiftCount, "quantity 2"); Eq(500L, got[1].CoinsPerItem); Eq("€ 10,00 · shout-out ×2", got[1].GiftName);
    Eq("tw-special-spikygroove", RuleEngine.SelectTrigger(got[1], s.Triggers)?.Id, "2× Spiky Groove (€ 5 per stuk), niet Starlight Kingdom (€ 10)");
});

TestSync("DonateWave: bedrag kiest de juiste regel (gelijk aan DonateWave › Alert-effecten)", () =>
{
    var s = DefaultSettings();
    EventTrigger? Pick(long cents) => RuleEngine.SelectTrigger(new StreamEvent { Type = EventTypes.Tip, TotalCoins = cents }, s.Triggers);
    Eq("tw-1", Pick(100)?.Id); Eq("tw-1", Pick(999)?.Id);
    Eq("tw-10", Pick(1000)?.Id); Eq("tw-10", Pick(2999)?.Id);
    Eq("tw-30", Pick(3000)?.Id); Eq("tw-30", Pick(50000)?.Id);
    Eq("€ 10,00 – € 29,99", s.Triggers.Single(t => t.Id == "tw-10").ConditionSummary);
    var t = new EventTrigger { EventType = EventTypes.Tip };
    t.MinEuro = "4,50"; t.MaxEuro = "€ 9.99";
    Eq(450, t.MinCoins); Eq(999, t.MaxCoins); Eq("4,50", t.MinEuro);
    t.MaxEuro = ""; Eq(null, t.MaxCoins);
    foreach (var r in Presets.DonateWaveRules()) True(s.FindShow(r.ShowId) != null, r.Name + " heeft een show");
});

Test("DonateWave: test vanuit DonateWave › Koppelingen speelt de show van de app, cursor wordt bewaard", async () =>
{
    var dir = TempDir();
    var http = new FakeDonateWave();
    http.Responses.Add((200, FakeDonateWave.Tip("77", "t1", 1500, DateTime.UtcNow, type: "integration.test", name: "Gustavo")));
    http.Responses.Add((200, "{\"events\":[],\"next_cursor\":\"77\",\"poll_after_seconds\":2}"));
    using var app = new AutomationController(dir, NewGovee(), donateWaveHttp: http);
    app.Initialize();
    app.DonateWave.BaseUrl = "https://dw.test"; app.DonateWave.DelayScale = 0.01;
    app.SetDonateWaveKey("dw_evt_abc");
    True(!app.Settings.DonateWave.ApiKeyProtected.Contains("dw_evt_abc"), "sleutel niet leesbaar opgeslagen");
    app.Settings.DonateWave.Enabled = true;
    app.ApplyDonateWave();
    await WaitFor(() => app.History.Snapshot().Any(h => h.Type == EventTypes.Tip), 4000, "tip in de geschiedenis");
    var h = app.History.Snapshot().First(x => x.Type == EventTypes.Tip);
    Eq("♪ B.O.A.", h.ShowName, "€ 15 → regel € 10 – € 29,99 = B.O.A., net als in DonateWave");
    Eq(true, h.IsTest);
    await WaitFor(() => app.Settings.DonateWave.Cursor == "77", 2000, "cursor bewaard");
    await app.DonateWave.StopAsync();
});

// ---------------------------------------------------------------- Volledige workflow

Test("End-to-end: BetterTok follow → regel → wachtrij → 2× blauw op de lamp", async () =>
{
    var dir = TempDir();
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var server = new FakeBetterTokServer(21297);
    using var app = new AutomationController(dir, NewGovee());
    app.Initialize();
    True(app.Settings.Lighting.CalmShows, "nieuwe installatie: rustige shows staan aan");
    app.Settings.Lighting.CalmShows = false;   // dit test de klassieke knipper-show
    app.Settings.Lighting.CommandDelayMs = 30;
    app.Settings.Lighting.ShowBrightness = 100;
    app.Settings.Lighting.RestoreMode = RestoreMode.Previous;
    app.Settings.Queue.GapMs = 0;
    app.Settings.BetterTok.LocalUrl = "ws://127.0.0.1:21297";
    app.Settings.BetterTok.ScanPorts = false;
    app.Settings.Devices.Add(new GoveeDeviceConfig { Name = "H619E", Ip = "127.0.0.1", Sku = "H619E" });
    await app.StartAutomationAsync();
    Eq(ConnectionState.Connected, app.BetterTok.State, "BetterTok verbonden");

    await server.SendAsync("{\"event\":\"follow\",\"data\":{\"uniqueId\":\"nieuwe_fan\",\"nickname\":\"Nieuwe Fan\",\"msgId\":\"501\"}}");
    await WaitFor(() => app.History.Snapshot().Any(h => h.Status == ProcessingStatus.Played), 4000, "show afgespeeld");
    var h = app.History.Snapshot().First();
    Eq("Nieuwe Fan", h.User);
    Eq("Follow", h.ShowName);
    Eq(1, app.Stats.Follows);
    await WaitFor(() => app.Stats.ShowsPlayed == 1, 1000, "teller shows");
    Eq(2, lamp.ColorHistory().Count(c => c == "#3478F6"), "2× blauw geknipperd");
    True(lamp.ColorHistory().Contains("#000000"), "knipperen via zwart (snelle modus is standaard)");
    await WaitFor(() => lamp.Color == (255, 255, 255), 2000, "lamp hersteld naar wit");

    // Gift-combo: 3 tussenberichten + eindbericht = precies één effect, coins één keer geteld
    lamp.Reset();
    for (var i = 1; i <= 3; i++)
        await server.SendAsync($"{{\"event\":\"gift\",\"data\":{{\"uniqueId\":\"g\",\"giftName\":\"Doughnut\",\"giftType\":1,\"repeatCount\":{i},\"repeatEnd\":false,\"diamondCount\":20,\"msgId\":\"700\"}}}}");
    await server.SendAsync("{\"event\":\"gift\",\"data\":{\"uniqueId\":\"g\",\"giftName\":\"Doughnut\",\"giftType\":1,\"repeatCount\":4,\"repeatEnd\":true,\"diamondCount\":20,\"msgId\":\"700\"}}");
    await WaitFor(() => app.History.Snapshot().Count(x => x.Type == EventTypes.Gift && x.Status == ProcessingStatus.Played) == 1, 5000, "gift afgespeeld");
    await Task.Delay(800);
    Eq(1, app.History.Snapshot().Count(x => x.Type == EventTypes.Gift), "één regel in geschiedenis");
    Eq("Kleine gift", app.History.Snapshot().First(x => x.Type == EventTypes.Gift).ShowName);
    Eq(80L, app.Stats.Coins, "coins");
    Eq(4, app.Stats.Gifts, "gifts");

    // Safe Mode: event wordt gelogd maar niet afgespeeld
    app.SetSafeMode(true);
    lamp.Reset();
    await server.SendAsync("{\"event\":\"follow\",\"data\":{\"uniqueId\":\"tweede_fan\",\"msgId\":\"502\"}}");
    await WaitFor(() => app.History.Snapshot().Any(x => x.User == "tweede_fan"), 2000, "gelogd");
    await Task.Delay(400);
    Eq(ProcessingStatus.Ignored, app.History.Snapshot().First(x => x.User == "tweede_fan").Status);
    Eq(0, lamp.ColorHistory().Count, "geen licht in Safe Mode");
    app.SetSafeMode(false);

    // Testknop van een koppeling speelt echt af
    var trig = app.Settings.Triggers.First(t => t.EventType == EventTypes.Share);
    app.TestTrigger(trig);
    await WaitFor(() => lamp.ColorHistory().Contains("#9B5CFF"), 4000, "test-share paars");
    await Task.Delay(1500);
    Eq(2, app.Stats.ShowsPlayed, "follow + gift geteld, test telt niet mee");

    // Geschiedenis blijft bewaard
    app.History.SaveNow();
    var reloaded = new HistoryStore(dir);
    reloaded.Load();
    True(reloaded.Snapshot().Count >= 3, "geschiedenis opgeslagen");
});

// ---------------------------------------------------------------- Spotify-modus

TestSync("Spotify: nummer uit de vensternaam halen (spelen, pauze, reclame)", () =>
{
    var p = SpotifyWindowSource.ParseTitles(new[] { "", "Default IME", "Martin Garrix - Animals" });
    Eq(PlayerState.Playing, p.State);
    Eq("Martin Garrix", p.Track!.Artist);
    Eq("Animals", p.Track.Title);
    var dash = SpotifyWindowSource.ParseTitles(new[] { "Avicii - Wake Me Up - Radio Edit" });
    Eq("Wake Me Up - Radio Edit", dash.Track!.Title, "streepje in de titel blijft heel");
    foreach (var idle in new[] { "Spotify", "Spotify Premium", "Spotify Free", "Advertisement" })
    {
        var x = SpotifyWindowSource.ParseTitles(new[] { idle });
        Eq(PlayerState.Paused, x.State, idle);
        Eq(null, x.Track, idle);
    }
    Eq(PlayerState.Paused, SpotifyWindowSource.ParseTitles(Array.Empty<string>()).State, "venster zonder titel");
});

TestSync("Spotify: elk nummer eigen kleurvolgorde met alle 8 kleuren, altijd hetzelfde, elke wissel sterk contrast", () =>
{
    Eq(16, SpotifyPalette.CycleCount);
    var a = SpotifyPalette.For("martin garrix\u0001animals");
    Eq(string.Join(",", a), string.Join(",", SpotifyPalette.For("martin garrix\u0001animals")), "zelfde nummer = zelfde kleuren");
    var distinct = new HashSet<string>();
    for (var i = 0; i < 40; i++)
    {
        var pal = SpotifyPalette.For("artiest" + i + "\u0001nummer" + i);
        Eq(8, pal.Distinct().Count(), "alle 8 kleuren");
        for (var k = 0; k < 8; k++)
            True(SpotifyPalette.HueDistance(pal[k], pal[(k + 1) % 8]) >= 100, $"{pal[k]} → {pal[(k + 1) % 8]} lijkt te veel op elkaar");
        distinct.Add(string.Join(",", pal));
    }
    True(distinct.Count >= 10, $"verschillende nummers krijgen een andere volgorde ({distinct.Count}/40)");
});

TestSync("Spotify: beatdetectie vindt de kicks, niet de ruis", () =>
{
    var d = new BeatDetector { Sensitivity = 0.5 };
    var rnd = new Random(3);
    var beats = 0;
    // 20 s op 150 BPM (400 ms per beat), meting elke 20 ms
    for (long t = 0; t < 20000; t += 20)
    {
        var phase = t % 400;
        var peak = phase < 60 ? 0.9 : 0.2 + rnd.NextDouble() * 0.08;
        if (d.Push(peak, t)) beats++;
    }
    True(beats is >= 40 and <= 52, $"{beats} beats gevonden, verwacht ±50");
    var flat = new BeatDetector { Sensitivity = 0.5 };
    var noise = 0;
    for (long t = 0; t < 20000; t += 20) if (flat.Push(0.3 + rnd.NextDouble() * 0.05, t)) noise++;
    True(noise <= 3, $"{noise} beats in constante ruis");
    var silent = new BeatDetector();
    for (long t = 0; t < 3000; t += 20) silent.Push(0, t);
    True(silent.IsSilent(3000), "stilte herkend");
});

Test("Spotify-modus: kleuren op de beat, nooit sneller dan de limiet, nieuw nummer = nieuwe kleuren, pauze, terug naar Stream", async () =>
{
    var dir = TempDir();
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var player = new FakeNowPlaying();
    var audio = new FakeAudio { Bpm = 150 };
    using var app = new AutomationController(dir, NewGovee(), player, () => audio);
    app.Initialize();
    app.Settings.Lighting.CommandDelayMs = 30;
    app.Settings.Lighting.ShowBrightness = 100;
    app.Settings.Lighting.MinChangeMs = 550;
    app.Settings.Spotify.Rave = RaveMode.Never;   // dit test de gewone Spotify-stijl
    app.Settings.BetterTok.ScanPorts = false;
    app.Settings.BetterTok.LocalUrl = "ws://127.0.0.1:21299";
    app.Settings.Devices.Add(new GoveeDeviceConfig { Name = "H619E", Ip = "127.0.0.1", Sku = "H619E" });

    player.Play("Martin Garrix", "Animals");
    await app.SetModeAsync(AppMode.Spotify);
    Eq(AppMode.Spotify, app.Mode);
    True(app.Spotify.Running, "Spotify-modus draait");
    Eq(false, app.IsRunning, "BetterTok-automatisering staat uit");
    await Task.Delay(9000);

    var pal = SpotifyPalette.For(new NowPlaying("Martin Garrix", "Animals").Key);
    var colors = lamp.Commands.Where(c => c.cmd == "colorwc").ToList();
    True(colors.Count is >= 8 and <= 18, $"{colors.Count} kleurwissels in 9 s (verwacht ±1,25 per seconde)");
    for (var i = 1; i < colors.Count; i++)
    {
        var gap = (colors[i].at - colors[i - 1].at).TotalMilliseconds;
        True(gap >= 520, $"wissel {i} na {gap:0} ms, sneller dan de strip aankan");
    }
    var hist = lamp.ColorHistory();
    Eq(pal[0], hist[0], "begint met de eerste kleur van dit nummer");
    var colored = hist.Where(h => h is not ("#FFFFFF" or "#000000")).ToList();
    True(colored.Distinct().Count() >= 4, "meerdere kleuren: " + string.Join(" ", colored.Distinct()));
    for (var i = 1; i < colored.Count; i++)
        True(colored[i] == colored[i - 1] || SpotifyPalette.HueDistance(colored[i], colored[i - 1]) >= 100, $"{colored[i - 1]} → {colored[i]} te weinig contrast");
    True(hist.Contains("#FFFFFF"), "flashbang gezien: " + string.Join(" ", hist));
    True(hist.Contains("#000000"), "zwart stukje gezien");
    True(Math.Abs(app.Spotify.Bpm - 150) < 6, $"tempo herkend ({app.Spotify.Bpm:0} BPM)");
    True(app.Spotify.BeatCount >= 10, $"beats gemeten ({app.Spotify.BeatCount})");
    Eq("Animals", app.Spotify.Snapshot.Track!.Title);

    // BetterTok-event tijdens Spotify-modus doet niets
    var ev = app.Simulate(new StreamEvent { Type = EventTypes.Follow, RawType = "follow", User = "spotifytest", DisplayName = "x", DedupeKey = "sp-1" });
    Eq(ProcessingStatus.Ignored, ev!.Status);
    Eq("Spotify-modus staat aan", ev.Detail);

    // Ander nummer → andere kleuren
    var pal2 = SpotifyPalette.For(new NowPlaying("Avicii", "Levels").Key);
    lamp.Reset();
    player.Play("Avicii", "Levels");
    await WaitFor(() => lamp.ColorHistory().Count >= 3, 4000, "kleuren voor het nieuwe nummer");
    Eq(pal2[0], lamp.ColorHistory()[0], "nieuw nummer begint met zijn eigen eerste kleur");

    // Pauze → strip brandt zacht in de eerste kleur
    player.Pause();
    await WaitFor(() => app.Spotify.Snapshot.State == PlayerState.Paused, 2000, "pauze gezien");
    await Task.Delay(1200);
    lamp.Reset();
    await Task.Delay(1500);
    Eq(0, lamp.ColorHistory().Count, "geen wissels tijdens pauze");
    var c = lamp.Color;
    True(c.r + c.g + c.b < 200, $"zacht licht bij pauze ({c})");

    // Safe Mode: niets naar de lamp
    player.Play("Avicii", "Levels");
    app.SetSafeMode(true);
    await Task.Delay(300);
    lamp.Reset();
    await Task.Delay(1500);
    Eq(0, lamp.ColorHistory().Count, "Safe Mode stopt ook Spotify-licht");
    app.SetSafeMode(false);

    // Terug naar Stream-modus: Spotify-licht stopt
    await app.SetModeAsync(AppMode.Stream);
    Eq(false, app.Spotify.Running);
    Eq(AppMode.Stream, app.Settings.General.Mode);
    await Task.Delay(300);
    lamp.Reset();
    await Task.Delay(1500);
    Eq(0, lamp.ColorHistory().Count, "geen Spotify-licht meer in Stream-modus");
});

Test("Spotify-modus: zonder geluidsmeting wisselt het op een rustig vast tempo, stijl Rustig en Eén kleur", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var player = new FakeNowPlaying();
    var audio = new FakeAudio { Broken = true };
    var s = DefaultSettings();
    s.Lighting.CommandDelayMs = 30;
    s.Lighting.MinChangeMs = 550;
    var engine = new LightShowEngine(NewGovee(), () => s.Lighting);
    var errors = new ErrorCenter();
    var sp = new SpotifyLightController(engine, () => new[] { "127.0.0.1" }, () => s, null, errors, player, () => audio);
    player.Play("Noah", "Shivers");
    sp.Start();
    await Task.Delay(5500);
    var n = lamp.ColorHistory().Count;
    True(n is >= 3 and <= 7, $"{n} wissels in 5,5 s zonder geluid (±1 per seconde)");
    True(errors.Snapshot().Any(e => e.Key == "sp.audio"), "melding dat geluid niet gemeten kan worden");
    True(!sp.AudioAvailable, "geen geluid beschikbaar");

    // Eén kleur per nummer: alleen de hoofdkleur, helderheid pulseert
    audio.Broken = false;
    s.Spotify.Style = SpotifyStyle.PerSong;
    player.Play("Noah", "Andere");
    await Task.Delay(1500);
    lamp.Reset();
    await Task.Delay(3000);
    var main = SpotifyPalette.For(new NowPlaying("Noah", "Andere").Key)[0];
    True(lamp.ColorHistory().Count >= 2, "pulseert op de beat");
    True(lamp.ColorHistory().All(h => SpotifyPalette.HueDistance(h, main) < 3), "alleen de kleur van het nummer");

    // Rustig: één kleur per ±2 s met zachte overgang
    s.Spotify.Style = SpotifyStyle.Calm;
    s.Spotify.CalmSeconds = 2;
    lamp.Reset();
    await Task.Delay(4600);
    var calm = lamp.Commands.Where(x => x.cmd == "colorwc").ToList();
    for (var i = 1; i < calm.Count; i++)
        True((calm[i].at - calm[i - 1].at).TotalMilliseconds >= 520, "overgang niet sneller dan de limiet");
    await sp.StopAsync();
    Eq(false, sp.Running);
    sp.Dispose();
});

TestSync("Spotify: tempo volgen, drop herkennen, vertraging uitrekenen", () =>
{
    var t = new TempoTracker();
    var rnd = new Random(5);
    for (long b = 0; b < 4000; b += 400)
    {
        t.AddBeat(b + rnd.Next(-8, 9));
        if (b % 1600 == 800) t.AddBeat(b + 200);        // tussenklap (hi-hat)
    }
    True(t.Locked, "tempo vast");
    True(Math.Abs(t.Bpm - 150) < 4, $"150 BPM herkend ({t.Bpm:0})");
    var next = t.NextBeatAtOrAfter(4010);
    True(Math.Abs(next - 4000) < 25 || Math.Abs(next - 4400) < 25, $"volgende beat voorspeld op {next}");
    t.Update(9000);
    Eq(false, t.Locked, "tempo losgelaten na lange stilte");

    var d = new BeatDetector();
    var drops = 0;
    // 6 s hard, 6 s breakdown, dan de drop
    for (long ms = 0; ms < 18000; ms += 20)
    {
        var loud = ms < 6000 || ms >= 12000;
        var peak = loud ? (ms % 400 < 60 ? 0.95 : 0.7) : 0.12;
        d.Push(peak, ms);
        if (d.CheckDrop(ms)) { drops++; True(ms >= 12000 && ms < 13500, $"drop op {ms} ms"); }
    }
    Eq(1, drops, "precies één drop");

    var flashes = Enumerable.Range(0, 10).Select(i => (long)(i * 1200)).ToList();
    var taps = flashes.Select((f, i) => f + 180 + (i % 3 - 1) * 25).ToList();
    taps.Add(5000);                                         // verkeerde tik
    Eq(180, LatencyCalibration.Compute(flashes, taps), "180 ms gemeten");
    Eq(null, LatencyCalibration.Compute(flashes, taps.Take(3).ToList()), "te weinig tikken");
});

Test("Spotify: met ‘licht eerder sturen’ gaat de wissel vóór de beat de deur uit (vertraging weg)", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var player = new FakeNowPlaying();
    var audio = new FakeAudio { Bpm = 150 };   // 400 ms per beat
    var s = DefaultSettings();
    s.Lighting.CommandDelayMs = 30;
    s.Lighting.MinChangeMs = 550;
    s.Lighting.LatencyMs = 150;
    var engine = new LightShowEngine(NewGovee(), () => s.Lighting);
    using var sp = new SpotifyLightController(engine, () => new[] { "127.0.0.1" }, () => s, null, null, player, () => audio);
    player.Play("Test", "Tempo");
    sp.Start();
    await WaitFor(() => sp.Bpm > 0, 6000, "tempo vast");
    await Task.Delay(800);
    lamp.Reset();
    await Task.Delay(5000);
    var sends = lamp.Commands.Where(c => c.cmd == "colorwc").Select(c => c.at).ToList();
    True(sends.Count >= 4, $"{sends.Count} wissels");
    // fase t.o.v. de kick: 150 ms vóór de beat = fase ±250 van 400 (plus een paar ms meet- en verzendtijd)
    var phases = sends.Select(a => audio.PhaseOf(a)).ToList();
    var early = phases.Count(p => p is >= 190 and <= 320);
    True(early >= sends.Count * 0.75, "wissels ±150 ms vóór de beat verstuurd, fasen: " + string.Join(", ", phases.Select(p => p.ToString("0"))));
    for (var i = 1; i < sends.Count; i++)
        True((sends[i] - sends[i - 1]).TotalMilliseconds >= 520, "niet sneller dan de limiet");
    await sp.StopAsync();
});

// ---------------------------------------------------------------- Direct springen (realtime-protocol)

TestSync("Govee direct: razer-pakketten hebben de juiste opbouw en controlecode", () =>
{
    Eq("uwABsQEK", Convert.ToBase64String(GoveeLanClient.DirectEnablePacket(true)), "aanzetten = BB 00 01 B1 01 0A (zoals OpenRGB)");
    Eq("uwABsQAL", Convert.ToBase64String(GoveeLanClient.DirectEnablePacket(false)), "uitzetten = BB 00 01 B1 00 0B");
    var p = GoveeLanClient.DirectColorPacket(0xFF, 0x00, 0x80, 20);
    Eq(0xBB, (int)p[0]); Eq(0xB0, (int)p[3]); Eq(1, (int)p[4], "geen verloop"); Eq(20, (int)p[5], "20 vakken");
    Eq(62, (p[1] << 8) | p[2], "lengte 2 + 3×20");
    Eq(5 + 62, p.Length);
    byte x = 0; for (var i = 0; i < p.Length - 1; i++) x ^= p[i];
    Eq(x, p[^1], "XOR-controlecode");
});

Test("Govee direct: lichtshow springt via realtime-protocol, vaste kleur en herstel weer via standaardcommando", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 30, MinChangeMs = 300, DirectColor = true, RestoreMode = RestoreMode.Previous };
    var engine = new LightShowEngine(NewGovee(), () => opts);
    var ips = new[] { "127.0.0.1" };
    var baseline = await engine.CaptureAsync(ips);
    var show = new LightShow { Name = "t", Steps = new ObservableCollection<LightStep>
        { LightStep.Color("#FF0000", 400, 100, 1, 0), LightStep.Color("#0047FF", 400, 100, 1, 0), LightStep.Color("#00FF3C", 400, 100, 1, 0) } };
    await engine.PlayAsync(show, ips, CancellationToken.None);
    Eq(0, lamp.BadPackets, "geen kapotte pakketten");
    Eq("#FF0000,#0047FF,#00FF3C", string.Join(",", lamp.DirectColors), "kleuren direct ontvangen");
    Eq(0, lamp.ColorHistory().Count, "geen gewone colorwc tijdens de show");
    Eq(1, lamp.Commands.Count(c => c.cmd == "razer" && Convert.FromBase64String(c.data.GetProperty("pt").GetString()!)[3] == 0xB1), "directe modus één keer aangezet");
    True(lamp.DirectOn, "strip in realtime-modus");
    await engine.RestoreAsync(baseline, ips);
    Eq(false, lamp.DirectOn, "na de show uit de realtime-modus");
    Eq((255, 255, 255), lamp.Color, "vorige kleur hersteld via het standaardcommando");

    // Uitgezet: weer gewoon colorwc
    lamp.Reset();
    opts.DirectColor = false;
    engine.ForgetState();
    await engine.PlayAsync(show, ips, CancellationToken.None);
    Eq(3, lamp.ColorHistory().Count, "gewone modus gebruikt colorwc");
    Eq(0, lamp.DirectColors.Count);
});

// ---------------------------------------------------------------- Club-versies en lichtshow-afbeeldingen

static string FixturePath(string name)
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Fixtures", name))) dir = dir.Parent;
    return dir == null ? throw new FileNotFoundException(name) : Path.Combine(dir.FullName, "Fixtures", name);
}

TestSync("Festival-versies: drops uit de audio, overal felle kleur (nergens zwart), flash op de kicks, strobe wit ↔ kleur ≤ 2 maten, strip A/B", () =>
{
    foreach (var song in SongShows.All.Where(x => !Presets.CozySongs.Contains(x.Key) && !Presets.ExactSongs.Contains(x.Key)))   // gezellige shows hebben bewust geen flashes
    {
        var show = Presets.Create(song.Key, fast: true);
        var safe = Presets.Create(song.Key, fast: false);
        True(Math.Abs(show.TotalDurationMs - safe.TotalDurationMs) < 100, $"{song.Key}: festival en veilig even lang");
        True(show.Steps.All(st => st.Kind == StepKind.Color && st.ColorHex != "#000000"), song.Key + ": nergens zwart");
        True(show.Steps.All(st => st.Brightness >= 50), song.Key + ": overal fel (≥ 50 %)");
        True(show.Steps.All(st => st.DurationMs >= 60), song.Key + ": kortste stap ≥ 60 ms");
        var beatMs = 60000 / song.Bpm;
        bool Quarter(LightStep st) => Math.Abs(st.DurationMs - beatMs / 4) < 3;
        True(show.Steps.Count(st => st.ColorHex == "#FFFFFF" && Quarter(st)) >= 12, song.Key + ": witte flashes op de kicks");
        True(show.Steps.Any(st => st.IsSplit), song.Key + ": strip A/B om-en-om");
        // strobe = aaneengesloten ¼-beat-stappen waarvan elke tweede wit: minstens één maat, nooit langer dan 2 maten
        double run = 0, longest = 0;
        for (var i = 0; i < show.Steps.Count; i++)
        {
            var st = show.Steps[i];
            var inStrobe = Quarter(st) && i + 1 < show.Steps.Count && Quarter(show.Steps[i + 1])
                           && (st.ColorHex == "#FFFFFF") != (show.Steps[i + 1].ColorHex == "#FFFFFF") && !st.IsSplit && !show.Steps[i + 1].IsSplit;
            run = inStrobe ? run + st.DurationMs : 0;
            longest = Math.Max(longest, run);
        }
        True(longest >= 4 * beatMs * 0.85, $"{song.Key}: strobe-maat aanwezig ({longest:0} ms)");
        True(longest <= 2 * 4 * beatMs + 5, $"{song.Key}: strobe {longest:0} ms > 2 maten");
        var colored = show.Steps.Where(st => st.ColorHex is not "#FFFFFF").Select(st => st.ColorHex).Distinct().ToList();
        True(colored.Count >= 3, song.Key + ": minstens 3 felle kleuren");
    }
    var expected = new Dictionary<string, int> { ["song-nevercomingdown"] = 43807, ["song-shivers"] = 81737, ["song-numb"] = 38348, ["song-microwave"] = 16666 };
    foreach (var (key, ms) in expected) Eq(ms, Presets.Create(key, true).TotalDurationMs, key + ": exact de lengte van de sound");
    // elk nummer zijn eigen herkenbare kleurenpaar (Numb en Numb epic verwant maar niet gelijk)
    string Pair(string k) => string.Join("+", Presets.Create(k, true).Steps.Where(st => st.ColorHex != "#FFFFFF").Select(st => st.ColorHex).Distinct().OrderBy(x => x));
    True(SongShows.All.Select(x => Pair(x.Key)).Distinct().Count() >= 26, "(bijna) elke song een eigen kleurenset");
    True(Pair("song-numb") != Pair("song-numbepic") && Pair("song-numb").Split('+').Intersect(Pair("song-numbepic").Split('+')).Any(), "Numb en Numb (epic) delen één kleur");
    foreach (var key in Presets.FastKeys)
        foreach (var st in Presets.Create(key, fast: true).Steps)
        {
            var phase = st.Flashes > 1 ? st.DurationMs / (double)st.Flashes * 0.45 : st.DurationMs;
            True(phase >= 300 * 0.8, $"{key} club: fase {phase:0} ms te snel voor 300 ms-limiet");
        }
});

Test("Engine: strip A/B om-en-om met 2 lampen (geen segmenten), 1 lamp = hele strip kleur A; ¼-beat-strobe in directe modus", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    using var lamp2 = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort, "127.0.0.2");
    var opts = new LightingOptions { ShowBrightness = 100, CommandDelayMs = 80, MinChangeMs = 40, DirectColor = true, LimitStrobes = false };   // test van wat de engine kan; standaard staan strobes beperkt
    var engine = new LightShowEngine(NewGovee(), () => opts);
    var show = new LightShow { Steps = new ObservableCollection<LightStep> { LightStep.Split("#FF0000", "#00E5FF", 188), LightStep.Split("#00E5FF", "#FF0000", 188) } };
    await engine.PlayAsync(show, new[] { "127.0.0.1", "127.0.0.2" }, CancellationToken.None);
    await Task.Delay(100);
    Eq("#FF0000,#00E5FF", string.Join(",", lamp.DirectColors), "strip A: rood → cyaan");
    Eq("#00E5FF,#FF0000", string.Join(",", lamp2.DirectColors), "strip B: cyaan → rood");
    Eq(0, lamp.Commands.Count(c => c.cmd == "ptReal"), "geen segmenten");
    lamp.Reset(); lamp2.Reset(); engine.ForgetState();
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    await Task.Delay(100);
    Eq("#FF0000,#00E5FF", string.Join(",", lamp.DirectColors), "1 lamp: hele strip kleur A");
    Eq(0, lamp.Commands.Count(c => c.cmd == "ptReal"), "1 lamp: geen helft/helft");

    // 1 maat witte strobe op ¼ beats (160 BPM): 16 flitsen in 1500 ms, allemaal aangekomen
    lamp.Reset(); engine.ForgetState();
    var strobe = new LightShow { Steps = new ObservableCollection<LightStep> { LightStep.Color("#FFFFFF", 1500, 100, 16), LightStep.Color("#FF0000", 200) } };
    var sw = Stopwatch.StartNew();
    await engine.PlayAsync(strobe, new[] { "127.0.0.1" }, CancellationToken.None);
    var whites = lamp.DirectColors.Count(c => c == "#FFFFFF");
    True(whites >= 15, $"{whites} van de 16 flitsen verstuurd");
    True(sw.ElapsedMilliseconds < 1850, $"op tijd ({sw.ElapsedMilliseconds} ms)");

    // Strobe-veiligheid aan: hooguit 3 flitsen per seconde
    lamp.Reset(); engine.ForgetState();
    opts.LimitStrobes = true;
    await engine.PlayAsync(strobe, new[] { "127.0.0.1" }, CancellationToken.None);
    True(lamp.DirectColors.Count(c => c == "#FFFFFF") <= 5, "strobe beperkt tot ±3 per seconde");
    lamp.Reset(); engine.ForgetState();
    var colorStrobe = new LightShow();
    for (var q = 0; q < 16; q++) colorStrobe.Steps.Add(LightStep.Color(q % 2 == 0 ? "#FFFFFF" : "#FF00CC", 94));
    await engine.PlayAsync(colorStrobe, new[] { "127.0.0.1" }, CancellationToken.None);
    True(lamp.DirectColors.Count(c => c == "#FFFFFF") <= 5, "ook wit ↔ kleur-strobe beperkt");
    opts.LimitStrobes = false;
});

TestSync("Opslag: versie 13 → 14: rave-shows en geen snelheidslimiet bij direct springen", () =>
{
    var s = new AppSettings { Version = 13 };
    s.Lighting.DirectColor = true; s.Lighting.MinChangeMs = 300;
    var old = Presets.Create("song-numb"); old.Steps.RemoveAt(0); s.Shows.Add(old);
    SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(40, s.Lighting.MinChangeMs);
    ShowTiers.Apply(s);
    Eq(Presets.ToData(Presets.Create("song-numb", true).Steps), Presets.ToData(s.Shows[0].Steps), "rave-versie actief");
});

TestSync("Club/veilig: app kiest vanzelf de versie die past bij de strip, eigen aanpassingen blijven", () =>
{
    var s = DefaultSettings();
    ShowTiers.Apply(s);
    var numb = s.Shows.Single(x => x.PresetKey == "song-numb");
    var police = s.Shows.Single(x => x.PresetKey == Presets.Police);
    var mine = s.Shows.Single(x => x.PresetKey == "song-kickpong");
    Eq(Presets.ToData(Presets.Create("song-numb", false).Steps), Presets.ToData(numb.Steps), "550 ms → veilige versie");
    mine.Steps[3].ColorHex = "#123456";                                   // zelf aangepast
    s.Lighting.MinChangeMs = 300;
    True(ShowTiers.Apply(s) >= 20, "songs en presets gewisseld");
    Eq(Presets.ToData(Presets.Create("song-numb", true).Steps), Presets.ToData(numb.Steps), "300 ms → club-versie");
    Eq(250, police.Steps[0].DurationMs, "Police club-versie");
    Eq("#123456", mine.Steps[3].ColorHex, "zelf aangepaste show niet overschreven");
    s.Lighting.MinChangeMs = 550;
    ShowTiers.Apply(s);
    Eq(600, police.Steps[0].DurationMs, "terug naar veilig");
    Eq("#123456", mine.Steps[3].ColorHex);
});

TestSync("Opslag: versie 12 → 13: songs krijgen twee versies, direct springen → club-tempo", () =>
{
    var s = new AppSettings { Version = 12 };
    s.Lighting.DirectColor = true;
    s.Lighting.MinChangeMs = 550;
    var old = Presets.Create("song-numb"); old.FastData = ""; old.SafeData = ""; old.Steps.RemoveAt(0); s.Shows.Add(old);
    SettingsStore.Migrate(s);
    Eq(35, s.Version);
    Eq(40, s.Lighting.MinChangeMs, "versie 13 zet 300, versie 14 daarna 40");
    True(s.Shows[0].HasTiers, "song heeft club + veilig");
    ShowTiers.Apply(s);
    Eq(Presets.ToData(Presets.Create("song-numb", true).Steps), Presets.ToData(s.Shows[0].Steps), "club-versie actief");
});

TestSync("Lichtshow-afbeelding: maken, inlezen, importeren, vervangen en koppelen aan coins", () =>
{
    // 1. Afbeelding gemaakt door Claude (Python) wordt door de app gelezen
    var bytes = File.ReadAllBytes(FixturePath("numb-lichtshow.png"));
    True(ShowFile.IsPng(bytes), "is een PNG");
    var f = ShowFile.Load(bytes);
    Eq("song-numb", f.Key);
    Eq("♪ Numb", f.Name);
    var song = SongShows.All.Single(x => x.Key == "song-numb");
    Eq(song.Data, f.Fast, "club-versie uit de afbeelding = ingebouwde versie");
    Eq(song.SafeData, f.Safe);

    // 2. Importeren vervangt de bestaande Numb-show; koppeling blijft werken
    var s = DefaultSettings();
    var numb = s.Shows.Single(x => x.PresetKey == "song-numb");
    var id = numb.Id;
    var trig = s.Triggers.Single(t => t.ShowId == id);
    numb.Steps.Clear();
    var count = s.Shows.Count;
    var imported = f.AddTo(s, replaceExisting: true);
    Eq(id, imported.Id, "zelfde show (Id) → gift-koppeling blijft");
    Eq(count, s.Shows.Count, "geen dubbele show");
    True(imported.Steps.Count > 10, "stappen terug");
    Eq(id, trig.ShowId);

    // 3. Eigen show exporteren als afbeelding en weer importeren als nieuwe show
    var mine = new LightShow { Name = "Mijn drop", Steps = new ObservableCollection<LightStep>
        { LightStep.Color("#FF0000", 300), LightStep.Off(250), LightStep.Color("#00E5FF", 900, 80, 3), LightStep.Color("#FFFFFF", 400, 100, 1, 200) } };
    var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    var png = ShowFile.EmbedInPng(tinyPng, ShowFile.FromShow(mine).ToJson());
    True(ShowFile.IsPng(png), "nog steeds een geldige PNG");
    var png2 = ShowFile.EmbedInPng(png, ShowFile.FromShow(mine).ToJson());
    Eq(png.Length, png2.Length, "opnieuw insluiten vervangt het oude blok");
    var back = ShowFile.Load(png).AddTo(s, replaceExisting: true);
    Eq("Mijn drop", back.Name);
    Eq(Presets.ToData(mine.Steps), Presets.ToData(back.Steps), "stappen exact gelijk (ook uit-stap, flitsen, overgang)");
    Eq(StepKind.Off, back.Steps[1].Kind);
    Eq(3, back.Steps[2].Flashes);

    // 4. Koppelen aan 1234 coins: gaat vóór het bredere bereik 999–1499
    ShowFile.LinkToCoins(s, back, 1234);
    var d = new RuleEngine().Evaluate(new StreamEvent { Type = EventTypes.Gift, RawType = "gift", User = "u", DedupeKey = "g1", GiftName = "x", GiftCount = 1, CoinsPerItem = 1234, TotalCoins = 1234 },
        s, _ => 0, checkDuplicate: false);
    Eq(DecisionKind.Play, d.Kind);
    Eq("Mijn drop", d.Show!.Name, "1234 coins speelt de geïmporteerde show");

    // 5. Kapotte bestanden geven een duidelijke fout
    var bad = 0;
    try { ShowFile.Load(tinyPng); } catch (FormatException) { bad++; }
    try { ShowFile.Load(System.Text.Encoding.UTF8.GetBytes("{\"format\":\"iets\"}")); } catch (FormatException) { bad++; }
    try { ShowFile.Load(System.Text.Encoding.UTF8.GetBytes("{\"format\":\"slc-show\",\"fast\":\"ZZ\"}")); } catch (FormatException) { bad++; }
    Eq(3, bad, "3× duidelijke fout");
});

Test("Helderheid lichtshows: alles naar verhouding lager (camera), standaard 60 %", async () =>
{
    Eq(60, new LightingOptions().ShowBrightness);
    var old = new AppSettings { Version = 14 }; old.Lighting.ShowBrightness = 100;
    SettingsStore.Migrate(old);
    Eq(60, old.Lighting.ShowBrightness, "update zet 60 %");
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var opts = new LightingOptions { CommandDelayMs = 30, MinChangeMs = 40, ShowBrightness = 50 };
    var engine = new LightShowEngine(NewGovee(), () => opts);
    var show = new LightShow { Steps = new ObservableCollection<LightStep> { LightStep.Color("#FFFFFF", 200), LightStep.Color("#FF0000", 200, 50) } };
    await engine.PlayAsync(show, new[] { "127.0.0.1" }, CancellationToken.None);
    Eq("#808080,#400000", string.Join(",", lamp.ColorHistory()), "wit op 50 %, rood 50 % van 50 %");
    lamp.Reset(); engine.ForgetState();
    await engine.LiveColorAsync(new[] { "127.0.0.1" }, "#00E5FF", 100, "spotify");
    Eq("#007280", lamp.ColorHistory().Last(), "Spotify ook op 50 %");
});

TestSync("Opslag: versie 15 → 16 voegt alle dono-sounds toe, koppelt ze zoals in BetterTok en haalt sounds weg die er niet meer zijn", () =>
{
    var s = new AppSettings(); SettingsStore.EnsureDefaults(s, true);
    s.Version = 15;
    foreach (var key in new[] { "song-partyrock", "song-titanium", "song-cancan" })
        s.Shows.Remove(s.Shows.Single(x => x.PresetKey == key));                         // stond nog niet in versie 15
    var weg = new LightShow { Id = "preset-song-oud", Name = "♪ Oude sound", PresetKey = "song-oud" };
    s.Shows.Add(weg);
    s.Triggers.Add(new EventTrigger { Id = "tf-oud", Name = "♪ Oude sound", EventType = EventTypes.Gift, GiftNames = "Rose", ShowId = weg.Id });
    s.Triggers.Add(new EventTrigger { Name = "Mijn eigen regel", EventType = EventTypes.Gift, GiftNames = "Leeuw", ShowId = weg.Id });
    var t30000 = s.Triggers.Single(t => t.Id == "tf-30000"); t30000.ShowId = "preset-megagift"; t30000.Name = "Gift 30000+ coins";
    SettingsStore.Migrate(s); SettingsStore.EnsureDefaults(s, false);
    Eq(35, s.Version);
    Eq(50, s.Shows.Count(x => x.PresetKey.StartsWith("song-")), "50 song-shows");
    True(s.Shows.All(x => x.PresetKey != "song-oud"), "sound die niet meer bestaat is weg");
    True(s.Triggers.All(t => t.Id != "tf-oud"), "standaardkoppeling naar die sound is weg");
    Eq("", s.Triggers.Single(t => t.Name == "Mijn eigen regel").ShowId, "eigen regel blijft, zonder show");
    Eq("preset-song-titanium", s.Triggers.Single(t => t.Id == "tf-30000").ShowId, "30000 coins = Titanium");
    foreach (var song in SongShows.All)
        True(s.FindShow("preset-" + song.Key) != null, song.Key + " aanwezig");
    var warn = RuleEngine.ValidateGiftRules(s);
    True(warn.All(w => !w.Contains("overlappen") && !w.Contains("Gat")), "geen overlap of gaten: " + string.Join(" | ", warn));
    True(warn.Any(w => w.Contains("Mijn eigen regel")), "eigen regel zonder show wordt gemeld");
});

Test("Opstarten met instellingen van elke oudere versie (ook met ontbrekende onderdelen) geeft geen fout", async () =>
{
    // Elke versie compleet, en ontbrekende onderdelen bij de oudste, een middelste en de nieuwste versie
    // (alle combinaties samen duurden op een trage Windows-machine langer dan 30 s)
    var cases = new[] { 4, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30 }
        .SelectMany(v => new[] { false, true }.Select(d => (v, d, strip: "")))
        .Concat(new[] { 4, 17, 30 }.SelectMany(v => new[] { "Spotify", "Updates", "Lighting", "Shows", "Overlays", "DonateWave" }.Select(st => (v, v % 2 == 0, strip: st))));
    foreach (var (v, direct, strip) in cases)
    {
        var dir = TempDir();
        var s = new AppSettings(); SettingsStore.EnsureDefaults(s, true);
        s.Version = v; s.Lighting.DirectColor = direct;
        foreach (var sh in s.Shows.Where(x => x.PresetKey.StartsWith("song-"))) { sh.FastData = ""; sh.SafeData = ""; }
        var node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(s, SettingsStore.JsonOptions))!.AsObject();
        if (strip != "") node[strip] = null;                       // onderdeel ontbreekt of is null
        File.WriteAllText(Path.Combine(dir, "settings.json"), node.ToJsonString());
        var app = new AutomationController(dir, NewGovee(), new FakeNowPlaying(), () => new FakeAudio());
        try
        {
            app.Initialize();
            app.Settings.Lighting.MinChangeMs = 40; app.ApplyShowTier();
            app.Settings.Lighting.MinChangeMs = 550; app.ApplyShowTier();
            foreach (var show in app.Settings.Shows) { _ = Presets.ToData(show.Steps); _ = show.TotalDurationMs; _ = ShowFile.FromShow(show).ToJson(); }
            // Niet echt naar BetterTok zoeken (op Windows wacht dat ~2 s op geweigerde poorten)
            app.Settings.BetterTok.Mode = BetterTokMode.Cloud;
            await app.SetModeAsync(AppMode.Spotify);
            await app.SetModeAsync(AppMode.Stream);
        }
        catch (Exception ex) { throw new Exception($"versie {v}, direct={direct}, zonder '{strip}': {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); }
        finally { app.Dispose(); }
    }
});

TestSync("Rave-herkenning: 160 BPM met vaste kick = rave, 100 BPM of stilte niet", () =>
{
    RaveDetector Run(double bpm, bool silent, int ms)
    {
        var d = new BeatDetector(); var t = new TempoTracker(); var r = new RaveDetector(); var per = 60000 / bpm;
        for (long now = 0; now < ms; now += 20)
        {
            var ph = now % per;
            var peak = silent ? 0 : (ph < 60 ? 0.95 : 0.22);
            var beat = d.Push(peak, now);
            if (beat) t.AddBeat(now);
            t.Update(now);
            r.Update(now, beat, t, d);
        }
        return r;
    }
    True(Run(160, false, 9000).IsRave, "uptempo 160 BPM herkend");
    True(Run(150, false, 9000).IsRave, "hardstyle 150 BPM herkend");
    Eq(false, Run(100, false, 9000).IsRave, "100 BPM is geen rave");
    Eq(false, Run(160, true, 9000).IsRave, "stilte is geen rave");
    Eq(false, Run(160, false, 3000).IsRave, "pas na een paar seconden zeker");
});

Test("Spotify + rave/zaag: festival-licht zoals de dono-sounds (flash op de kick, kleur op ¼ beat, strobe), ander nummer niet", async () =>
{
    using var lamp = new FakeGoveeDevice(ScanPort, ControlPort, ListenPort);
    var player = new FakeNowPlaying();
    var audio = new FakeAudio { Bpm = 160 };
    var s = DefaultSettings();
    s.Lighting.CommandDelayMs = 30; s.Lighting.MinChangeMs = 40; s.Lighting.DirectColor = true;
    s.Spotify.Rave = RaveMode.Auto;
    var engine = new LightShowEngine(NewGovee(), () => s.Lighting);
    using var sp = new SpotifyLightController(engine, () => new[] { "127.0.0.1" }, () => s, null, null, player, () => audio);
    player.Play("Rave", "Zaag");
    sp.Start();
    await WaitFor(() => sp.RaveActive, 9000, "rave herkend");
    await Task.Delay(1000);
    lamp.Reset();
    await Task.Delay(4500);
    var cmds = lamp.Commands.Where(c => c.cmd == "razer" && Convert.FromBase64String(c.data.GetProperty("pt").GetString()!)[3] == 0xB0).ToList();
    var cols = lamp.DirectColors.ToList();
    True(cols.Count(c => c == "#FFFFFF") >= 8, $"witte flashes op de kicks ({cols.Count(c => c == "#FFFFFF")})");
    True(cols.Distinct().Count() >= 3, "meerdere kleuren");
    // na elke witte flash komt ±¼ beat (94 ms) later een kleur
    var gaps = new List<double>();
    for (var i = 1; i < cmds.Count; i++)
    {
        var prev = Convert.FromBase64String(cmds[i - 1].data.GetProperty("pt").GetString()!);
        if (prev[6] == 0xFF && prev[7] == 0xFF && prev[8] == 0xFF) gaps.Add((cmds[i].at - cmds[i - 1].at).TotalMilliseconds);
    }
    var med = gaps.OrderBy(x => x).ElementAt(gaps.Count / 2);
    True(med is > 60 and < 140, $"kleur ±¼ beat na de flash (mediaan {med:0} ms)");
    // ander nummer, 100 BPM: geen rave
    audio.Bpm = 100;
    player.Play("Pop", "Rustig");
    await Task.Delay(7000);
    Eq(false, sp.RaveActive, "100 BPM: gewone Spotify-stijl");
    // instelling Nooit
    s.Spotify.Rave = RaveMode.Never; audio.Bpm = 160; player.Play("Rave", "Twee");
    await Task.Delay(7000);
    Eq(false, sp.RaveActive, "Rave-herkenning uit");
    await sp.StopAsync();
});

// ---------------------------------------------------------------- uitvoeren

var failed = 0;
var total = Stopwatch.StartNew();
foreach (var (name, run) in tests)
{
    var sw = Stopwatch.StartNew();
    try
    {
        var task = run();
        if (await Task.WhenAny(task, Task.Delay(30000)) != task) throw new Exception("Test duurde langer dan 30 s");
        await task;
        Console.WriteLine($"  ✔ {name}  ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  ✘ {name}\n      {ex.Message}");
    }
}
Console.WriteLine($"\n{tests.Count - failed}/{tests.Count} tests geslaagd in {total.Elapsed.TotalSeconds:0.0} s");
return failed == 0 ? 0 : 1;
