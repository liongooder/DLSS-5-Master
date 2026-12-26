using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLSS5Master.Core;

// Keep the real %LOCALAPPDATA%\DLSS5Master (log, settings, install ID) out of the tests.
var testData = Path.Combine(Path.GetTempPath(), "d5m-tests-" + Guid.NewGuid().ToString("N")[..8]);
Environment.SetEnvironmentVariable("DLSS5MASTER_DATA", testData);

int passed = 0, failed = 0;
void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++;
    else { failed++; Console.WriteLine($"FAIL {name}{(detail is null ? "" : "  -> " + detail)}"); }
}
void Throws<T>(string name, Action a) where T : Exception
{
    try { a(); Check(name, false, "no exception"); }
    catch (T) { Check(name, true); }
    catch (Exception e) { Check(name, false, e.GetType().Name + ": " + e.Message); }
}
string Show(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n");
ReinstallSettingsRaceTests.Run(Check);

// =============================================================== Steam cover lookup
{
    using var catalog = JsonDocument.Parse("""
        {"response":{"store_items":[
          {"appid":99,"assets":{"library_capsule":"other/library_capsule.jpg"}},
          {"appid":4080220,"assets":{
            "library_capsule":"cover/library_capsule.jpg",
            "library_capsule_2x":"cover2/library_capsule_2x.jpg",
            "last_modified":1793610006}},
          {"appid":100,"assets":{
            "library_capsule":"../99/library_capsule.jpg",
            "library_capsule_2x":"https://other.example/poster.jpg"}}
        ]}}
        """);
    const string cdn = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/4080220/";
    Check("Steam cover metadata resolves the exact app's larger portrait first",
        Artwork.PublishedPosterUrls(4080220, catalog.RootElement).SequenceEqual(new[]
        {
            cdn + "cover2/library_capsule_2x.jpg?t=1793610006",
            cdn + "cover/library_capsule.jpg?t=1793610006",
        }));
    Check("Steam cover metadata rejects URLs and path traversal and skips unlisted apps",
        Artwork.PublishedPosterUrls(100, catalog.RootElement).Length == 0 &&
        Artwork.PublishedPosterUrls(101, catalog.RootElement).Length == 0);
}

// ====================================================================== Native MFG disk-selection policy (no DLL loading)
{
    var old = new MfgProviderImage("old.dll", "310.5.2.0", 64, "old");
    var current = new MfgProviderImage("current.dll", "310.9.16.0", 64, "working");
    var changed = current with { Path = "same-version-other.dll", Sha256 = "different" };
    var log = new List<string>();
    Check("mfg runtime: preserve current if configured runtime has no FG", NativeMfgProviders.Select(current, null, log.Add) == current);
    Check("mfg runtime: select explicitly supplied newer provider", NativeMfgProviders.Select(old, current, log.Add) == current);
    Check("mfg runtime: never select lower configured provider", NativeMfgProviders.Select(current, old, log.Add) == current);
    Check("mfg runtime: equal version different hash keeps current", NativeMfgProviders.Select(current, changed, log.Add) == current);
    Check("mfg runtime: hash ambiguity explained", log.Count == 1 && log[0].Contains("differ in SHA256"));
    Check("mfg runtime: identical bytes preserve current source", NativeMfgProviders.Select(current, changed with { Sha256 = current.Sha256 }, log.Add) == current);
    Throws<InstallException>("mfg runtime: wrong source bitness rejected", () => NativeMfgProviders.Select(old, current with { Bitness = 32 }, log.Add));
    Throws<InstallException>("mfg runtime: wrong destination bitness rejected", () => NativeMfgProviders.Select(old with { Bitness = 32 }, current, log.Add));
    Throws<InstallException>("mfg runtime: missing version is explicit, not guessed", () => NativeMfgProviders.Select(old, current with { Version = null }, log.Add));
}

// ====================================================================== Ini
{
    var crlf = "; c\r\n[Menu]\r\nShortcutKey = auto\r\n\r\n[X]\r\na=1\r\n";
    var r = Ini.Set(crlf, "Menu", "ShortcutKey", "0x24");
    Check("ini crlf replace keeps prefix", r == "; c\r\n[Menu]\r\nShortcutKey = 0x24\r\n\r\n[X]\r\na=1\r\n", Show(r));
    r = Ini.Set(r, "New", "k", "v");
    Check("ini crlf new section", r == "; c\r\n[Menu]\r\nShortcutKey = 0x24\r\n\r\n[X]\r\na=1\r\n\r\n[New]\r\nk=v\r\n", Show(r));
    r = Ini.Set(r, "menu", "Other", "5");
    Check("ini insert into existing section after last non-blank", r == "; c\r\n[Menu]\r\nShortcutKey = 0x24\r\nOther=5\r\n\r\n[X]\r\na=1\r\n\r\n[New]\r\nk=v\r\n", Show(r));
    Check("ini get case-insensitive", Ini.Get(r, "MENU", "shortcutkey") == "0x24");

    var lf = "# top comment\nTechniques=A@a.fx\nKey2 = b\n\n[S]\n; about x\n; second line\nx= 1 \n[T]\ny=2";
    Check("ini lf root get", Ini.Get(lf, "", "Techniques") == "A@a.fx");
    Check("ini get trims", Ini.Get(lf, "S", "x") == "1");
    Check("ini missing section", Ini.Get(lf, "Nope", "x") is null);
    Check("ini missing key", Ini.Get(lf, "S", "nope") is null);
    Check("ini comment is not key", Ini.Get("[A]\n;k=1\n", "A", ";k") is null && Ini.Get("[A]\n#k=1\n", "A", "#k") is null);
    var r2 = Ini.Set(lf, "", "New", "v");
    Check("ini lf root insert", r2 == "# top comment\nTechniques=A@a.fx\nKey2 = b\nNew=v\n\n[S]\n; about x\n; second line\nx= 1 \n[T]\ny=2\n", Show(r2));
    var r3 = Ini.Set(lf, "T", "y", "3");
    Check("ini lf no CR introduced + trailing newline", !r3.Contains('\r') && r3.EndsWith("y=3\n") && !r3.EndsWith("\n\n"), Show(r3));
    Check("ini comments preserved", r3.Contains("; about x\n; second line\n") && r3.StartsWith("# top comment\n"));
    var root = Ini.Set("[A]\nk=1\n", "", "Top", "1");
    Check("ini root key into file without root lines", root == "Top=1\n[A]\nk=1\n", Show(root));
    Check("ini null input", Ini.Set(null, "S", "k", "v") == "[S]\nk=v\n", Show(Ini.Set(null, "S", "k", "v")));
    Check("ini empty root", Ini.Set("", "", "k", "v") == "k=v\n");
    Check("ini bom ignored", Ini.Get("\uFEFFa=1\n[S]\nb=2", "", "a") == "1");
    Check("ini trailing blank lines collapse", Ini.Set("[S]\nk=1\n\n\n", "S", "k", "2") == "[S]\nk=2\n");

    var e = Ini.Entries(lf);
    Check("ini entries count", e.Count == 4, e.Count.ToString());
    Check("ini entries root comment", e[0] == ("", "Techniques", "A@a.fx", "top comment"), e[0].ToString());
    Check("ini entries no comment", e[1] == ("", "Key2", "b", ""), e[1].ToString());
    Check("ini entries multi-line comment", e[2] == ("S", "x", "1", "about x\nsecond line"), e[2].ToString());
    Check("ini entries section", e[3] == ("T", "y", "2", ""), e[3].ToString());
    Check("ini entries crlf", Ini.Entries(crlf).Count == 2 && Ini.Entries(crlf)[0].section == "Menu");

    var tmp = Path.Combine(Path.GetTempPath(), "dlss5cr-ini-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmp);
    File.WriteAllBytes(Path.Combine(tmp, "u16.ini"), new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("[A]\r\nk=ü\r\n")).ToArray());
    File.WriteAllBytes(Path.Combine(tmp, "u8.ini"), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("[A]\nk=é\n")).ToArray());
    Check("ini readtext utf16", Ini.Get(Ini.ReadText(Path.Combine(tmp, "u16.ini")), "A", "k") == "ü");
    Check("ini readtext utf8 bom", Ini.ReadText(Path.Combine(tmp, "u8.ini")) == "[A]\nk=é\n");
    Check("ini readtext missing", Ini.ReadText(Path.Combine(tmp, "missing.ini")) == "");
    Directory.Delete(tmp, true);
}

// ====================================================================== Journal / Session
{
    var game = Path.Combine(Path.GetTempPath(), "dlss5cr-game-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(game, "bin", "sub"));
    var exe = Path.Combine(game, "bin", "Game.exe");
    File.WriteAllBytes(exe, RandomNumberGenerator.GetBytes(4096));
    File.WriteAllText(Path.Combine(game, "bin", "config.ini"), "[A]\r\nk=1\r\n");
    File.WriteAllBytes(Path.Combine(game, "bin", "sub", "data.bin"), RandomNumberGenerator.GetBytes(10000));
    var ro = Path.Combine(game, "bin", "readonly.dll");
    File.WriteAllBytes(ro, RandomNumberGenerator.GetBytes(2000));
    File.SetAttributes(ro, FileAttributes.ReadOnly);
    Directory.CreateDirectory(Path.Combine(game, "emptyexisting"));

    Dictionary<string, string> Snapshot()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Directory.EnumerateDirectories(game, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(game, d);
            if (rel.StartsWith(Journal.BackupDir, StringComparison.OrdinalIgnoreCase)) continue;
            map["D:" + rel] = "";
        }
        foreach (var f in Directory.EnumerateFiles(game, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(game, f);
            if (rel.StartsWith(Journal.BackupDir, StringComparison.OrdinalIgnoreCase)) continue;
            map["F:" + rel] = Components.Sha256(f) + "|" + ((File.GetAttributes(f) & FileAttributes.ReadOnly) != 0);
        }
        return map;
    }
    bool SameSnap(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    var before = Snapshot();
    var logs = new List<string>();
    var src = Path.Combine(Path.GetTempPath(), "dlss5cr-src-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(src, "tree", "deeper"));
    File.WriteAllBytes(Path.Combine(src, "new.dll"), RandomNumberGenerator.GetBytes(3000));
    File.WriteAllBytes(Path.Combine(src, "tree", "t1.txt"), RandomNumberGenerator.GetBytes(30));
    File.WriteAllBytes(Path.Combine(src, "tree", "deeper", "t2.txt"), RandomNumberGenerator.GetBytes(30));

    Check("journal no manifest", Journal.ReadManifest(game) is null);
    Check("journal restore without manifest = false", Session.Restore(game, logs.Add) == false);
    Throws<InstallException>("journal safepath escape", () => Journal.SafePath(game, @"..\outside.txt"));
    Throws<InstallException>("journal safepath rooted", () => Journal.SafePath(game, @"C:\Windows\x.txt"));
    Check("journal safepath ok", Journal.SafePath(game, @"bin\x.dll") == Path.Combine(game, "bin", "x.dll"));
    Check("journal canwrite", Journal.CanWrite(game) && Directory.GetFiles(game).Length == 0);

    var s = Session.Begin(game, exe, "test", "dxgi", 64, logs.Add);
    s.Save();
    Check("session exe relative", s.Manifest.Exe == @"bin\Game.exe", s.Manifest.Exe);
    Check("session prefix", s.Manifest.BackupPrefix.StartsWith("originals/") && s.Manifest.BackupPrefix.Length == "originals/".Length + 32);

    // add a file in brand-new nested folders
    var nested = Path.Combine(game, "bin", "new1", "new2", "new3", "new.dll");
    s.CopyTracked(Path.Combine(src, "new.dll"), nested, "test");
    Check("session added", s.WasAdded(@"bin\new1\new2\new3\new.dll"));
    Check("session addeddirs", new[] { @"bin\new1", @"bin\new1\new2", @"bin\new1\new2\new3" }.All(d => s.Manifest.AddedDirs.Contains(d)), string.Join(";", s.Manifest.AddedDirs));
    // replace existing files (one read-only)
    s.WriteTracked(Path.Combine(game, "bin", "config.ini"), "[A]\r\nk=2\r\n");
    s.CopyTracked(Path.Combine(src, "new.dll"), ro, "test");
    s.WriteTracked(Path.Combine(game, "bin", "config.ini"), "[A]\r\nk=3\r\n"); // second write must not re-backup
    Check("session replaced count", s.Manifest.Replaced.Count == 2, s.Manifest.Replaced.Count.ToString());
    // delete a tracked original
    s.DeleteTracked(Path.Combine(game, "bin", "sub", "data.bin"));
    Check("session deleted original", !File.Exists(Path.Combine(game, "bin", "sub", "data.bin")) && s.Manifest.Replaced.Count == 3);
    // add then delete our own file
    var temp = Path.Combine(game, "bin", "temp.txt");
    s.WriteTracked(temp, "x");
    s.DeleteTracked(temp);
    Check("session delete own removes from Added", !s.WasAdded(@"bin\temp.txt") && !File.Exists(temp));
    // a tracked-only file that the "game" creates later
    s.TrackBeforeWrite(Path.Combine(game, "bin", "ReShade.log"));
    File.WriteAllText(Path.Combine(game, "bin", "ReShade.log"), "created by game");
    // copy a tree into an existing empty folder and a new one
    s.CopyTreeTracked(Path.Combine(src, "tree"), Path.Combine(game, "emptyexisting", "shaders"));
    Check("session tree copied", File.Exists(Path.Combine(game, "emptyexisting", "shaders", "deeper", "t2.txt")));
    s.Save();

    var m = Journal.ReadManifest(game);
    Check("manifest roundtrip", m is not null && m.Added.Count == s.Manifest.Added.Count && m.Replaced.Count == 3 && m.Route == "test");
    var json = File.ReadAllText(Path.Combine(Journal.BackupRoot(game), "manifest.json"));
    Check("manifest pascal-case indented", json.Contains("\"BackupPrefix\"") && json.Contains("\n  "));

    // reuse on a second Begin keeps lists and prefix
    var s2 = Session.Begin(game, exe, "test2", "dxgi", 64, logs.Add);
    Check("session begin reuses manifest", s2.Manifest.BackupPrefix == s.Manifest.BackupPrefix && s2.Manifest.Added.Count == s.Manifest.Added.Count);
    s2.Save();

    // missing backup -> exception and no change
    var prefixDir = Path.Combine(Journal.BackupRoot(game), s.Manifest.BackupPrefix.Replace('/', '\\'));
    var aBackup = Path.Combine(prefixDir, @"bin\config.ini");
    var held = File.ReadAllBytes(aBackup);
    File.Delete(aBackup);
    var mid = Snapshot();
    Throws<InstallException>("restore refuses with missing backup", () => Session.Restore(game, logs.Add));
    Check("restore changed nothing on failure", SameSnap(mid, Snapshot()) && File.Exists(Path.Combine(Journal.BackupRoot(game), "manifest.json")));
    File.WriteAllBytes(aBackup, held);

    Check("restore returns true", Session.Restore(game, logs.Add));
    var after = Snapshot();
    Check("restore byte-identical", SameSnap(before, after),
        string.Join(", ", after.Keys.Except(before.Keys).Concat(before.Keys.Except(after.Keys)).Concat(before.Keys.Where(k => after.ContainsKey(k) && after[k] != before[k]))));
    Check("restore manifest renamed", !File.Exists(Path.Combine(Journal.BackupRoot(game), "manifest.json"))
        && Directory.GetFiles(Journal.BackupRoot(game), "manifest.json.done-*").Length == 1);
    Check("restore originals deleted", !Directory.Exists(prefixDir));
    Check("restore logged", logs.Any(l => l.Contains("Restored")) && logs.Any(l => l.Contains("Removed")));

    // a record whose backup folder points outside the backup root: Restore must refuse, and never delete that folder
    var victim = Path.Combine(Path.GetTempPath(), "dlss5cr-victim-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(victim);
    File.WriteAllText(Path.Combine(victim, "keep.txt"), "not the game's");
    foreach (var (label, prefix) in new[] { ("dotdot", @"..\..\" + Path.GetFileName(victim)), ("absolute", victim), ("root itself", ".") })
    {
        File.WriteAllText(Path.Combine(Journal.BackupRoot(game), "manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(new Manifest { BackupPrefix = prefix }));
        Throws<InstallException>($"restore refuses a backup folder outside the root ({label})", () => Session.Restore(game, logs.Add));
        Check($"restore left that folder alone ({label})", File.Exists(Path.Combine(victim, "keep.txt")) && Directory.Exists(Journal.BackupRoot(game)));
    }
    Directory.Delete(victim, true);

    // the DLL library's folder name comes from the DLL's own version text: it must stay one folder inside the library
    foreach (var v in new[] { @"..\..\outside", "C:/Windows/System32", "3.7.10.0", ".." })
    {
        var folder = Installers.LibraryFolder(v, 64);
        var lib = Path.Combine(Path.GetTempPath(), "lib");
        var full = Path.GetFullPath(Path.Combine(lib, "nvngx_dlss.dll", folder, "nvngx_dlss.dll"));
        Check($"dll library folder stays inside ({v})", full.StartsWith(Path.Combine(lib, "nvngx_dlss.dll") + "\\", StringComparison.OrdinalIgnoreCase)
            && folder.IndexOfAny(new[] { '\\', '/', ':' }) < 0, folder);
    }
    Check("dll library folder keeps a normal version", Installers.LibraryFolder("3.7.10.0", 64) == "3.7.10.0-x64");

    // corrupt manifest
    File.WriteAllText(Path.Combine(Journal.BackupRoot(game), "manifest.json"), "{ not json");
    Throws<InstallException>("corrupt manifest", () => Journal.ReadManifest(game));

    File.SetAttributes(ro, FileAttributes.Normal);
    Directory.Delete(game, true);
    Directory.Delete(src, true);
}

// ====================================================================== Restore: what the add-ons write while the game runs
{
    var game = Path.Combine(Path.GetTempPath(), "dlss5cr-runtime-" + Guid.NewGuid().ToString("N"));
    var bin = Path.Combine(game, "bin");
    Directory.CreateDirectory(bin);
    var exe = Path.Combine(bin, "Game.exe");
    File.WriteAllBytes(exe, RandomNumberGenerator.GetBytes(4096));
    // There before the install: the crash log of a RenoDX set up by hand earlier.
    var earlier = Path.Combine(bin, "RenoDX-DLSS5-crash.log");
    File.WriteAllText(earlier, "from before");
    File.SetCreationTimeUtc(earlier, DateTime.UtcNow.AddHours(-1));

    var logs = new List<string>();
    var s = Session.Begin(game, exe, "feeder", "dxgi", 32, logs.Add);
    s.WriteTracked(Path.Combine(bin, "ReShade.ini"), "[ADDON]\r\nAddonPath=.\\\r\n");
    s.WriteTracked(Path.Combine(bin, "host64", "ReShade.ini"), "[ADDON]\r\nAddonPath=.\\\r\n");
    s.Save();

    // The game runs later (past the file system's clock tick): the add-ons write their files, the player keeps a screenshot.
    Thread.Sleep(50);
    var written = new[] { "dlss5-feed.log", "dlss5-feed-crash.dmp", "ReShade.ini.v10-backup", "RenoDX-DLSS5-crash-4242-1.dmp",
        "MFGAdaUnlock.ini", @"host64\dlss5-feed-host.log", @"host64\dlss5-feed-host-crash.dmp" };
    foreach (var w in written) File.WriteAllText(Path.Combine(bin, w), "written while the game ran");
    File.WriteAllText(earlier, "rewritten by this run");
    Directory.CreateDirectory(Path.Combine(bin, "DLSS5 Screenshots"));
    File.WriteAllText(Path.Combine(bin, "DLSS5 Screenshots", "shot.png"), "the player's");
    File.WriteAllText(Path.Combine(bin, "save.dat"), "the game's");
    Check("runtime leftovers found", Journal.RuntimeLeftovers(game, s.Manifest).Count == written.Length,
        string.Join(", ", Journal.RuntimeLeftovers(game, s.Manifest).Select(f => Path.GetRelativePath(bin, f))));

    Check("restore after a run", Session.Restore(game, logs.Add));
    Check("restore removes what the add-ons wrote while the game ran", written.All(w => !File.Exists(Path.Combine(bin, w))),
        string.Join(", ", written.Where(w => File.Exists(Path.Combine(bin, w)))));
    Check("restore removes the host64 folder those files kept", !Directory.Exists(Path.Combine(bin, "host64")));
    Check("restore keeps a same-named file from before the install", File.Exists(earlier));
    Check("restore keeps the player's and the game's own files",
        File.Exists(Path.Combine(bin, "DLSS5 Screenshots", "shot.png")) && File.Exists(Path.Combine(bin, "save.dat")) && File.Exists(exe));
    Check("restore logs the runtime removals", logs.Count(l => l.Contains("written by an add-on while the game ran")) == written.Length);
    File.WriteAllText(Path.Combine(bin, "dlss5-feed.log"), "a later run");
    Check("runtime sweep needs the record's date", Journal.RuntimeLeftovers(game, new Manifest { Exe = @"bin\Game.exe" }).Count == 0
        && Journal.RuntimeLeftovers(game, new Manifest { Exe = @"bin\Game.exe", Date = DateTime.UtcNow.AddMinutes(-1) }).Count == 1);

    // A host64 planted as a junction out of the game folder: the sweep must not reach through it (audit 0.9.5, DEF-017).
    var outside = Path.Combine(Path.GetTempPath(), "dlss5cr-outside-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(outside);
    var outsideLog = Path.Combine(outside, "dlss5-feed-host.log");
    File.WriteAllText(outsideLog, "not the game's");
    var link = Path.Combine(bin, "host64");
    using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
        mk!.WaitForExit();
    var swept = Journal.RuntimeLeftovers(game, new Manifest { Exe = @"bin\Game.exe", Date = DateTime.UtcNow.AddMinutes(-1) });
    Check("runtime sweep never reaches through a junction out of the game", Directory.Exists(link)
        && !swept.Any(f => f.StartsWith(link, StringComparison.OrdinalIgnoreCase)) && File.Exists(outsideLog), string.Join(", ", swept));
    Directory.Delete(link);
    Directory.Delete(outside, true);
    Directory.Delete(game, true);
}

// ====================================================================== Install: DLSS 5 add-ons that other installs left behind
{
    var game = Path.Combine(Path.GetTempPath(), "dlss5cr-addons-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(game);
    var exe = Path.Combine(game, "Game.exe");
    File.WriteAllBytes(exe, RandomNumberGenerator.GetBytes(4096));
    // Left by another tool (as in House Party: an older MFG unlock), next to unrelated add-ons the player put there.
    // ...and neural add-ons players add themselves: nrDir's v11+, GITC Uplift (both builds), Deep Fried Chicken.
    var others = new[] { "renodx-mfgunlock.addon64", "renodx-dlss.addon64", "dlss5-feed-helper.addon64", "dlss5-feed.addon32",
                         "dlss5-nr.addon64", "gitc-uplift.addon64", "gitc-uplift.addon32", "deep-fried-chicken.addon64" };
    // Their other files are not add-ons, so ReShade does not load them: they stay.
    var unrelated = new[] { "renodx-houseparty.addon64", "ShaderToggler.addon64", "deep-fried-chicken-nvngx.dll", "Uplift.fx" };
    foreach (var n in others.Concat(unrelated).Append("renodx-dlss5.addon64"))
        File.WriteAllBytes(Path.Combine(game, n), RandomNumberGenerator.GetBytes(512));
    var before = Directory.EnumerateFiles(game).ToDictionary(f => new FileInfo(f).Name, Components.Sha256, StringComparer.OrdinalIgnoreCase);

    var logs = new List<string>();
    var s = Session.Begin(game, exe, "native", "dxgi", 64, logs.Add);
    var setAside = Installers.SetAsideOtherAddons(s, game, "renodx-dlss5.addon64", null);
    s.Save();
    Check("DLSS 5 add-ons from other installs are set aside", setAside.Count == others.Length && others.All(n => !File.Exists(Path.Combine(game, n))),
        string.Join(", ", setAside));
    Check("the add-on this install uses and unrelated add-ons stay",
        File.Exists(Path.Combine(game, "renodx-dlss5.addon64")) && unrelated.All(n => File.Exists(Path.Combine(game, n))));
    Check("each one set aside is logged", logs.Count(l => l.StartsWith("Set aside ")) == others.Length);
    Check("another neural add-on is named in the log", logs.Any(l => l.StartsWith("Set aside gitc-uplift.addon64 (GITC Uplift,"))
        && logs.Any(l => l.Contains("(Deep Fried Chicken,")) && logs.Any(l => l.Contains("(DLSS5 NR add-on,")), string.Join(" | ", logs));
    var bin = Path.Combine(game, "bin");
    Directory.CreateDirectory(bin);
    File.WriteAllBytes(Path.Combine(bin, "renodx-mfgunlock.addon64"), RandomNumberGenerator.GetBytes(512));
    Check("the MFG unlock stays when this install adds it", Installers.SetAsideOtherAddons(s, bin, "renodx-dlss5.addon64", "renodx-mfgunlock.addon64").Count == 0
        && File.Exists(Path.Combine(bin, "renodx-mfgunlock.addon64")));
    Check("restore puts the set-aside add-ons back byte for byte", Session.Restore(game, logs.Add)
        && before.All(kv => File.Exists(Path.Combine(game, kv.Key)) && Components.Sha256(Path.Combine(game, kv.Key)) == kv.Value));
    Directory.Delete(game, true);
}

// ====================================================================== Install: add-ons ReShade loads as soon as it starts (LoadFromDllMain)
{
    // Phantom Blade Zero's layout; ReShade could not start the add-ons there until they were loaded early.
    var game = Path.Combine(Path.GetTempPath(), "dlss5cr-early-" + Guid.NewGuid().ToString("N"));
    var bin = Path.Combine(game, "platform", "steam");
    Directory.CreateDirectory(bin);
    var exe = Path.Combine(bin, "PBZTest.exe");
    File.WriteAllBytes(exe, RandomNumberGenerator.GetBytes(4096));
    foreach (var n in new[] { "renodx-dlss5.addon64", "renodx-mfgunlock.addon64", "ShaderToggler.addon64" })
        File.WriteAllBytes(Path.Combine(bin, n), RandomNumberGenerator.GetBytes(512));
    var logs = new List<string>();
    Session.Begin(game, exe, "native", "dxgi", 64, logs.Add).Save();
    Manifest Record() => Journal.ReadManifest(game)!;

    // The lines ReShade 6.8 wrote there, once per graphics device the game created.
    var reshadeLog = Path.Combine(bin, "ReShade.log");
    File.WriteAllText(reshadeLog, string.Join("\r\n",
        $"09:34:24:610 [29068] | INFO  | Loading add-on from '{bin}\\renodx-dlss5.addon64' ...",
        $"09:34:24:673 [29068] | ERROR | Failed to load add-on from '{bin}\\renodx-dlss5.addon64' with error code 1114!",
        $"09:34:24:673 [29068] | ERROR | Failed to load add-on from '{bin}\\renodx-mfgunlock.addon64' with error code 1114!",
        $"09:34:27:169 [29068] | ERROR | Failed to load add-on from '{bin}\\renodx-dlss5.addon64' with error code 1114!",
        $"09:34:27:170 [29068] | ERROR | Failed to load add-on from '{bin}\\ShaderToggler.addon64' with error code 1114!",
        $"09:34:27:171 [29068] | ERROR | Failed to load add-on from '{bin}\\renodx-dlss.addon64' with error code 126!"));
    // NTFS timestamp resolution and wall-clock rounding must not decide this parser test.
    File.SetLastWriteTimeUtc(reshadeLog, Record().Date.AddSeconds(1));
    var failing = Installers.AddonsToLoadEarly(game, Record());
    Check("error 1114 in ReShade.log names the DLSS 5 add-ons to load early",
        failing.SequenceEqual(new[] { "renodx-dlss5.addon64", "renodx-mfgunlock.addon64" }), string.Join(", ", failing));
    File.SetLastWriteTimeUtc(reshadeLog, DateTime.UtcNow.AddDays(-1));
    Check("a ReShade.log from before the install counts for nothing", Installers.AddonsToLoadEarly(game, Record()).Count == 0);
    File.SetLastWriteTimeUtc(reshadeLog, DateTime.UtcNow.AddMinutes(1));
    using (new FileStream(reshadeLog, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        Check("ReShade.log is read while ReShade holds it open", Installers.AddonsToLoadEarly(game, Record()).Count == 2);

    // The player's own ReShade.ini, naming an add-on that is gone and an entry that is not a file.
    var ini = Path.Combine(bin, "ReShade.ini");
    var original = "[GENERAL]\r\nPresetPath=.\\ReShadePreset.ini\r\n\r\n[ADDON]\r\nLoadFromDllMain=old-gone.addon64,1\r\n";
    File.WriteAllText(ini, original);
    Installers.LoadAddonsEarly(game, logs.Add);
    var line = Ini.Get(Ini.ReadText(ini), "ADDON", "LoadFromDllMain");
    Check("load early lists the folder's DLSS 5 add-ons and drops the gone one", line == "1,renodx-dlss5.addon64,renodx-mfgunlock.addon64", line);
    Check("the rest of ReShade.ini stays", Ini.Get(Ini.ReadText(ini), "GENERAL", "PresetPath") == @".\ReShadePreset.ini");
    Check("nothing is offered once they load early", Installers.AddonsToLoadEarly(game, Record()).Count == 0);
    Check("loading early twice changes nothing", !Installers.UpdateEarlyAddons(new Session(game, Record(), logs.Add), bin, loadEarly: true));
    File.Delete(Path.Combine(bin, "renodx-mfgunlock.addon64"));
    var later = new Session(game, Record(), logs.Add);
    Check("a setup takes an add-on that is gone off the line", Installers.UpdateEarlyAddons(later, bin, loadEarly: false)
        && Ini.Get(Ini.ReadText(ini), "ADDON", "LoadFromDllMain") == "1,renodx-dlss5.addon64");
    later.Save();
    Check("restore puts the player's ReShade.ini back", Session.Restore(game, logs.Add) && File.ReadAllText(ini) == original);
    Check("with no ReShade.ini and nothing to load early, none is written",
        !Installers.UpdateEarlyAddons(Session.Begin(game, exe, "native", "dxgi", 64, logs.Add), Path.Combine(game, "platform"), loadEarly: false)
        && !File.Exists(Path.Combine(game, "platform", "ReShade.ini")));
    Directory.Delete(game, true);
}

// ---------------------------------------------------------------- Reinstall keeps in-game settings
{
    // What the player changed in the game comes back on Reinstall; Restore originals still puts back the folder as it was
    // before the first setup.
    Dictionary<string, string> Snapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, d);
            if (!rel.StartsWith(Journal.BackupDir, StringComparison.OrdinalIgnoreCase)) map["D:" + rel] = "";
        }
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, f);
            if (!rel.StartsWith(Journal.BackupDir, StringComparison.OrdinalIgnoreCase))
                map["F:" + rel] = Components.Sha256(f) + "|" + ((File.GetAttributes(f) & FileAttributes.ReadOnly) != 0);
        }
        return map;
    }
    string Diff(Dictionary<string, string> a, Dictionary<string, string> b) =>
        string.Join(", ", a.Keys.Where(k => !b.TryGetValue(k, out var v) || v != a[k]).Concat(b.Keys.Where(k => !a.ContainsKey(k))));
    bool Holds(string file, byte[] bytes) => File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(bytes);
    string Rels(List<KeptSetting> kept) => string.Join(", ", kept.Select(k => k.Rel));
    var logs = new List<string>();

    // A Native setup with the MFG unlock, recorded as InstallAsync records it.
    var game = Path.Combine(Path.GetTempPath(), "dlss5cr-keep-" + Guid.NewGuid().ToString("N"));
    var bin = Path.Combine(game, "bin");
    Directory.CreateDirectory(bin);
    string In(string name) => Path.Combine(bin, name);
    var exe = In("Game.exe");
    File.WriteAllBytes(exe, RandomNumberGenerator.GetBytes(4096));
    File.WriteAllText(In("game.cfg"), "the game's own");
    var before = Snapshot(game);
    var s = Session.Begin(game, exe, "native", "dxgi", 64, logs.Add);
    s.Save();
    foreach (var f in new[] { "ReShade.ini", "ReShadePreset.ini", "ReShade.log" }) s.TrackBeforeWrite(In(f), "reshade");
    foreach (var f in new[] { "dxgi.dll", "renodx-dlss5.addon64", "renodx-mfgunlock.addon64" }) s.WriteTracked(In(f), RandomNumberGenerator.GetBytes(512), "test");
    s.Manifest.MfgUnlock = "1.7.1";
    s.Save();

    // The game runs later (past the file system's clock tick): the player changes ReShade's and the add-on's settings, tunes
    // ReShade's preset and then switches to a second one of their own, and picks XeMFG; the add-ons write their logs, and the
    // player keeps a file of their own.
    Thread.Sleep(50);
    var ini = "[GENERAL]\r\nPresetPath=.\\Mine.ini\r\n\r\n[INPUT]\r\nKeyOverlay=36,0,0,0\r\n\r\n[RenoDX.DLSS5]\r\nConfigVersion=3\r\nNRHookPoint=2\r\n\r\n[ADDON]\r\nLoadFromDllMain=renodx-dlss5.addon64,other-addon.addon64\r\n";
    var settings = new (string Name, byte[] Bytes)[]
    {
        ("ReShade.ini", Encoding.UTF8.GetBytes(ini)),
        ("ReShadePreset.ini", Encoding.UTF8.GetBytes("Techniques=SMAA@SMAA.fx\r\n")),
        ("MFGAdaUnlock.ini", Encoding.UTF8.GetBytes("[Backend]\r\nSelected=XeMFG\r\n")),
        // A byte order mark and non-ASCII text: kept as bytes, never decoded and written again.
        ("MFGAdaUnlock.profiles.json", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"Café™ Game.exe\":{\"Mode\":4}}")).ToArray()),
    };
    foreach (var (name, bytes) in settings) File.WriteAllBytes(In(name), bytes);
    var runLogs = new[] { "ReShade.log", "MFGAdaUnlock-XeMFG.log", "MFGAdaUnlock-XeMFG-compatibility.json" };
    foreach (var name in runLogs) File.WriteAllText(In(name), "written while the game ran");
    File.WriteAllText(In("Mine.ini"), "Techniques=Clarity@Clarity.fx\r\n");
    File.WriteAllText(In("save.dat"), "the player's");
    var old = Journal.ReadManifest(game)!;

    // A new route starts afresh but keeps the MFG unlock's settings; unticked, the MFG unlock keeps none; another exe folder keeps nothing.
    var newRoute = Installers.KeepSettings(game, old, bin, Route.Feeder, 64, mfg: true, optiBuild: null, logs.Add);
    Check("a new route starts with fresh settings but keeps the MFG unlock's",
        Rels(newRoute) == @"bin\MFGAdaUnlock.ini, bin\MFGAdaUnlock.profiles.json", Rels(newRoute));
    Check("a new route says so", logs.Contains(
        $"The route changed from {Installers.RouteLabel("native")} to {Installers.RouteLabel("feeder")}, so this setup starts with fresh in-game settings."));
    var mfgOff = Installers.KeepSettings(game, old, bin, Route.Native, 64, mfg: false, optiBuild: null, logs.Add);
    Check("with the MFG unlock unticked its settings are not kept", Rels(mfgOff) == @"bin\ReShade.ini, bin\ReShadePreset.ini", Rels(mfgOff));
    var moved = Installers.KeepSettings(game, old, Path.Combine(game, "Win64"), Route.Native, 64, mfg: true, optiBuild: null, logs.Add);
    Check("another exe folder keeps nothing and says so", moved.Count == 0
        && logs.Contains("The game's executable is in another folder now, so this setup starts with fresh in-game settings."), Rels(moved));

    // Reinstall on the same route: keep, restore, begin the new record, put back.
    var kept = Installers.KeepSettings(game, old, bin, Route.Native, 64, mfg: true, optiBuild: null, logs.Add);
    Check("reinstall keeps the settings files, not the logs or the player's own files",
        Rels(kept) == string.Join(", ", settings.Select(x => Path.Combine("bin", x.Name))), Rels(kept));
    Check("the restore before the reinstall removes them", Session.Restore(game, logs.Add) && settings.All(x => !File.Exists(In(x.Name))));
    var s2 = Session.Begin(game, exe, "native", "dxgi", 64, logs.Add);
    s2.Save();
    Installers.PutBackSettings(s2, bin, kept);
    s2.Save();
    Check("reinstall puts the settings back byte for byte", settings.Skip(1).All(x => Holds(In(x.Name), x.Bytes)));
    Check("reinstall takes the DLSS 5 add-ons off LoadFromDllMain and keeps the rest of ReShade.ini",
        Holds(In("ReShade.ini"), Encoding.UTF8.GetBytes(Ini.Set(ini, "ADDON", "LoadFromDllMain", "other-addon.addon64"))), Show(File.ReadAllText(In("ReShade.ini"))));
    Check("the kept MFG unlock files are added files of the new record", s2.WasAdded(@"bin\MFGAdaUnlock.ini") && s2.WasAdded(@"bin\MFGAdaUnlock.profiles.json"));
    Check("the logs the add-ons wrote are not brought back", runLogs.All(n => !File.Exists(In(n))));
    Check("the player's own file stays through the reinstall", File.ReadAllText(In("save.dat")) == "the player's");
    Check("reinstall keeps ReShade's preset after the player switched to one of their own, which stays as it is",
        Holds(In("ReShadePreset.ini"), settings[1].Bytes) && File.ReadAllText(In("Mine.ini")) == "Techniques=Clarity@Clarity.fx\r\n");
    Check("reinstall lists the kept files", logs.Contains(@"Kept your in-game settings: bin\ReShade.ini, bin\ReShadePreset.ini, bin\MFGAdaUnlock.ini, bin\MFGAdaUnlock.profiles.json."));
    File.Delete(In("save.dat"));
    File.Delete(In("Mine.ini"));
    Check("restore originals after a reinstall runs", Session.Restore(game, logs.Add));
    var diff = Diff(before, Snapshot(game));
    Check("restore originals after a reinstall leaves the folder as it was before the first setup", diff.Length == 0, diff);
    Directory.Delete(game, true);

    // The player's ReShade.ini and preset from before the first setup, which the Feeder edits, and the profiles of an MFG
    // unlock set up by hand earlier, which no install recorded. That ReShade.ini already loads the RenoDX add-on early (the
    // player's own fix for error 1114); the setup, with "Load add-ons early" ticked, added the MFG unlock to that line.
    var game2 = Path.Combine(Path.GetTempPath(), "dlss5cr-keep-" + Guid.NewGuid().ToString("N"));
    var bin2 = Path.Combine(game2, "bin");
    Directory.CreateDirectory(Path.Combine(bin2, "Presets"));
    var exe2 = Path.Combine(bin2, "Game.exe");
    File.WriteAllBytes(exe2, RandomNumberGenerator.GetBytes(4096));
    var ini2 = Path.Combine(bin2, "ReShade.ini");
    var preset2 = Path.Combine(bin2, "Presets", "Mine.ini");
    var cfg2 = Path.Combine(bin2, "dlss5-feed.cfg");
    var profiles2 = Path.Combine(bin2, "MFGAdaUnlock.profiles.json");
    var originalIni = "[GENERAL]\r\nPresetPath=.\\Presets\\Mine.ini\r\n\r\n[INPUT]\r\nKeyOverlay=45,0,0,0\r\n\r\n[ADDON]\r\nLoadFromDllMain=renodx-dlss5.addon64\r\n";
    var installedIni = Ini.Set(Ini.Set(originalIni, "ADDON", "AddonPath", ".\\"), "ADDON", "LoadFromDllMain", "renodx-dlss5.addon64,renodx-mfgunlock.addon64");
    File.WriteAllText(ini2, originalIni);
    File.WriteAllText(preset2, "Techniques=SMAA@SMAA.fx\r\n");
    File.WriteAllText(profiles2, "{\"Game.exe\":{\"Mode\":3}}");
    File.SetCreationTimeUtc(profiles2, DateTime.UtcNow.AddHours(-1));
    var before2 = Snapshot(game2);
    var f1 = Session.Begin(game2, exe2, "feeder", "dxgi", 64, logs.Add);
    f1.WriteTracked(ini2, installedIni);
    f1.WriteTracked(preset2, "Techniques=DLSS5_Feed@DLSS5_Feed.fx,SMAA@SMAA.fx\r\n");
    f1.WriteTracked(cfg2, "enabled=1\r\nmode=2\r\n");
    f1.Manifest.MfgUnlock = "1.7.1";
    f1.Save();
    Thread.Sleep(50);
    var playedIni = Ini.Set(installedIni, "INPUT", "KeyOverlay", "46,0,0,0");
    var edited = new (string File, byte[] Bytes)[]
    {
        (ini2, Encoding.UTF8.GetBytes(playedIni)),
        (preset2, Encoding.UTF8.GetBytes("Techniques=SMAA@SMAA.fx,DLSS5_Feed@DLSS5_Feed.fx\r\n")),
        (cfg2, Encoding.UTF8.GetBytes("enabled=1\r\nmode=3\r\n")),
    };
    foreach (var (file, bytes) in edited) File.WriteAllBytes(file, bytes);
    var kept2 = Installers.KeepSettings(game2, Journal.ReadManifest(game2)!, bin2, Route.Feeder, 64, mfg: true, optiBuild: null, logs.Add);
    Check("reinstall keeps the preset ReShade.ini names and the Feeder's settings, not what the restore leaves alone",
        Rels(kept2) == @"bin\ReShade.ini, bin\Presets\Mine.ini, bin\dlss5-feed.cfg", Rels(kept2));
    Check("a settings file the restore leaves alone stays as it is", Session.Restore(game2, logs.Add) && File.ReadAllText(profiles2) == "{\"Game.exe\":{\"Mode\":3}}");
    var f2 = Session.Begin(game2, exe2, "feeder", "dxgi", 64, logs.Add);
    f2.Save();
    Installers.PutBackSettings(f2, bin2, kept2);
    f2.Save();
    Check("reinstall brings back the player's later edits of files from before the first setup", edited.Skip(1).All(x => Holds(x.File, x.Bytes))
        && Holds(ini2, Encoding.UTF8.GetBytes(Ini.Set(playedIni, "ADDON", "LoadFromDllMain", "renodx-dlss5.addon64"))), Show(File.ReadAllText(ini2)));
    Check("reinstall keeps the DLSS 5 add-on that the player's own ReShade.ini loaded early, and takes off the one the setup added",
        Installers.EarlyAddons(bin2).SequenceEqual(new[] { "renodx-dlss5.addon64" }), string.Join(",", Installers.EarlyAddons(bin2)));
    Check("those files keep their originals from before the first setup in the new record",
        f2.Manifest.Replaced.Select(r => r.Rel).SequenceEqual(new[] { @"bin\ReShade.ini", @"bin\Presets\Mine.ini" }) && f2.WasAdded(@"bin\dlss5-feed.cfg"));
    Check("restore originals after that reinstall runs", Session.Restore(game2, logs.Add));
    var diff2 = Diff(before2, Snapshot(game2));
    Check("restore originals puts back the player's files from before the first setup", diff2.Length == 0 && File.ReadAllText(ini2) == originalIni, diff2);
    Directory.Delete(game2, true);

    // OptiScaler's settings only for the same build, the 32-bit Feeder helper's only in a 32-bit game, and nothing from a
    // PresetPath that names no preset (a DLL of the install).
    var game4 = Path.Combine(Path.GetTempPath(), "dlss5cr-keep-" + Guid.NewGuid().ToString("N"));
    var bin4 = Path.Combine(game4, "bin");
    Directory.CreateDirectory(Path.Combine(bin4, "host64"));
    foreach (var name in new[] { "OptiScaler.ini", @"host64\ReShade.ini", "dxgi.dll" }) File.WriteAllText(Path.Combine(bin4, name), "written by the setup");
    File.WriteAllText(Path.Combine(bin4, "ReShade.ini"), "[GENERAL]\r\nPresetPath=.\\dxgi.dll\r\n");
    Manifest Record(string route, params string[] added) =>
        new() { Route = route, Exe = @"bin\Game.exe", Added = added.Select(a => Path.Combine("bin", a)).ToList() };
    var optiRecord = Record("optiscaler", "OptiScaler.ini");
    optiRecord.OptiScalerBuild = "a";
    var sameBuild = Installers.KeepSettings(game4, optiRecord, bin4, Route.OptiScaler, 64, mfg: false, optiBuild: "a", logs.Add);
    Check("reinstall keeps OptiScaler's settings for the same build", Rels(sameBuild) == @"bin\OptiScaler.ini", Rels(sameBuild));
    Check("another OptiScaler build starts with fresh settings",
        Installers.KeepSettings(game4, optiRecord, bin4, Route.OptiScaler, 64, mfg: false, optiBuild: "b", logs.Add).Count == 0);
    var helperRecord = Record("feeder", @"host64\ReShade.ini");
    var helper32 = Installers.KeepSettings(game4, helperRecord, bin4, Route.Feeder, 32, mfg: false, optiBuild: null, logs.Add);
    Check("a 32-bit game keeps the Feeder helper's ReShade.ini", Rels(helper32) == @"bin\host64\ReShade.ini", Rels(helper32));
    Check("a 64-bit game has no Feeder helper settings to keep",
        Installers.KeepSettings(game4, helperRecord, bin4, Route.Feeder, 64, mfg: false, optiBuild: null, logs.Add).Count == 0);
    var notPreset = Installers.KeepSettings(game4, Record("native", "ReShade.ini", "dxgi.dll"), bin4, Route.Native, 64, mfg: false, optiBuild: null, logs.Add);
    Check("a PresetPath that names no preset brings nothing back", Rels(notPreset) == @"bin\ReShade.ini", Rels(notPreset));
    var toNr = Installers.KeepSettings(game4, Record("native", "ReShade.ini", "dxgi.dll"), bin4, Route.NrAddon, 64, mfg: false, optiBuild: null, logs.Add);
    Check("Native to DLSS5 NR keeps ReShade.ini: both keep NR's settings in [RenoDX.DLSS5]", Rels(toNr) == @"bin\ReShade.ini", Rels(toNr));
    Directory.Delete(game4, true);

    // End to end and offline: a Native setup with the MFG unlock, a game run, Reinstall with and without loading the
    // add-ons early and two reinstalls that stop part-way, then Restore originals; then OptiScaler.
    var root3 = Path.Combine(Path.GetTempPath(), "dlss5cr-keep-" + Guid.NewGuid().ToString("N"));
    var bin3 = Path.Combine(root3, "game", "bin");
    var rt = Path.Combine(root3, "runtime");
    var rs = Path.Combine(root3, "reshade");
    var ad = Path.Combine(root3, "addons");
    foreach (var d in new[] { bin3, rt, rs, ad }) Directory.CreateDirectory(d);
    var game3 = Path.GetDirectoryName(bin3)!;
    var pe64 = Path.Combine(Environment.SystemDirectory, "version.dll"); // any 64-bit PE
    // A name of its own: AssertGameClosed matches running processes by name.
    var exe3 = Path.Combine(bin3, "OfflineGame" + Guid.NewGuid().ToString("N")[..6] + ".exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exe3);
    File.WriteAllText(Path.Combine(bin3, "nvngx_dlss.dll"), "not a pe"); // the game's own DLSS
    File.Copy(pe64, Path.Combine(bin3, "nvngx_dlssg.dll"));            // the MFG unlock needs a 64-bit frame generation DLL
    File.WriteAllBytes(Path.Combine(bin3, "other-addon.addon64"), RandomNumberGenerator.GetBytes(512));
    foreach (var n in new[] { "nvngx_dlss.dll", "nvngx_dlssnr.dll", "nvngx_dlssg.dll" }) File.Copy(pe64, Path.Combine(rt, n));
    File.WriteAllText(Path.Combine(rs, "ReShade64.dll"), "fake ReShade: Searching for add-ons");
    foreach (var n in new[] { "renodx-dlss5.addon64", "renodx-mfgunlock.addon64" }) File.WriteAllBytes(Path.Combine(ad, n), RandomNumberGenerator.GetBytes(1024));
    // A selected update must replace differing old backend copies instead of
    // failing the legacy-backend consistency check before staging the update.
    var mirror3 = Path.Combine(bin3, "_storage_");
    Directory.CreateDirectory(mirror3);
    File.Copy(pe64, Path.Combine(mirror3, "nvngx_dlssg.dll"));
    File.WriteAllText(Path.Combine(bin3, Components.MfgAddon), "old backend A");
    File.WriteAllText(Path.Combine(mirror3, Components.MfgAddon), "old backend B");
    var before3 = Snapshot(game3);
    var savedRecords = ForeignInstalls.OtherAppRecordsDir;
    ForeignInstalls.OtherAppRecordsDir = Path.Combine(root3, "no-records");
    Updates.State.Active["renodx-dlss5"] = new ActiveUpdate { Version = "test", Published = DateTime.UtcNow, Path = Path.Combine(ad, "renodx-dlss5.addon64") };
    Updates.State.Active["mfgunlock"] = new ActiveUpdate { Version = "test", Published = DateTime.UtcNow, Path = Path.Combine(ad, "renodx-mfgunlock.addon64") };
    try
    {
        var components = new Components(new AppSettings { RuntimeFolder = rt, ReShadeSource = rs });
        Task Install(bool early) => Installers.InstallAsync(new InstallRequest
        {
            GameDir = game3, ExePath = exe3, Api = RenderApi.DX12, Bitness = 64, Route = Route.Native, MfgUnlock = true, LoadAddonsEarly = early,
        }, components, logs.Add, null, CancellationToken.None);
        var ini3 = Path.Combine(bin3, "ReShade.ini");
        var mfgIni3 = Path.Combine(bin3, "MFGAdaUnlock.ini");
        string Early() => Ini.Get(Ini.ReadText(ini3), "ADDON", "LoadFromDllMain") ?? "";

        await Install(early: true);
        Check("end to end: selected MFG update replaces differing old backend mirrors",
            Holds(Path.Combine(bin3, Components.MfgAddon), File.ReadAllBytes(Path.Combine(ad, Components.MfgAddon)))
            && Holds(Path.Combine(mirror3, Components.MfgAddon), File.ReadAllBytes(Path.Combine(ad, Components.MfgAddon)))
            && Journal.ReadManifest(game3)?.MfgUnlockSha256 == NativeMfgProviders.Hash(Path.Combine(ad, Components.MfgAddon)));
        Check("end to end: the first setup loads the DLSS 5 add-ons early", Early() == "renodx-dlss5.addon64,renodx-mfgunlock.addon64", Early());
        var nativeBeforeMfg = Snapshot(game3);
        var newerMfg = RandomNumberGenerator.GetBytes(1536);
        File.WriteAllBytes(Path.Combine(ad, Components.MfgAddon), newerMfg);
        await Installers.InstallAsync(new InstallRequest
        {
            GameDir = game3, ExePath = exe3, Api = RenderApi.DX12, Bitness = 64, Route = Route.MfgOnly,
        }, components, logs.Add, null, CancellationToken.None);
        var nativeAfterMfg = Snapshot(game3);
        Check("standalone MFG update keeps the installed Native route and other files",
            Journal.ReadManifest(game3)?.Route == "native"
            && Diff(nativeBeforeMfg.Where(x => !x.Key.EndsWith(Components.MfgAddon, StringComparison.OrdinalIgnoreCase)).ToDictionary(),
                nativeAfterMfg.Where(x => !x.Key.EndsWith(Components.MfgAddon, StringComparison.OrdinalIgnoreCase)).ToDictionary()).Length == 0
            && Holds(Path.Combine(bin3, Components.MfgAddon), newerMfg)
            && Holds(Path.Combine(mirror3, Components.MfgAddon), newerMfg));
        // The game runs: ReShade saves the player's settings (with the DLSS 5 add-ons switched off in its overlay), the MFG
        // unlock its own.
        Thread.Sleep(50);
        var played = "[ADDON]\r\nDisabledAddons=renodx-dlss5,ShaderToggler,renodx-mfgunlock\r\nLoadFromDllMain=renodx-dlss5.addon64,renodx-mfgunlock.addon64,other-addon.addon64\r\n\r\n[INPUT]\r\nKeyOverlay=36,0,0,0\r\n\r\n[RenoDX.DLSS5]\r\nNRHookPoint=2\r\n";
        File.WriteAllText(ini3, played);
        var xemfg = Encoding.UTF8.GetBytes("[Backend]\r\nSelected=XeMFG\r\n");
        File.WriteAllBytes(mfgIni3, xemfg);
        // The setup switches its add-ons on again on top of the kept settings; the player's other choices stay.
        var reenabled = Ini.Set(played, "ADDON", "DisabledAddons", "ShaderToggler");

        await Install(early: true);
        var loadingEarly = Ini.Set(reenabled, "ADDON", "LoadFromDllMain", "other-addon.addon64,renodx-dlss5.addon64,renodx-mfgunlock.addon64");
        Check("end to end: reinstall keeps the player's settings, switches the add-ons on again and loads them early",
            Ini.ReadText(ini3) == loadingEarly && Holds(mfgIni3, xemfg) && logs.Contains(@"Kept your in-game settings: bin\ReShade.ini, bin\MFGAdaUnlock.ini."),
            Show(Ini.ReadText(ini3)));

        // Another program holds a file of the install open: the restore stops part-way, and the settings stay where they were.
        Exception? stopped = null;
        using (new FileStream(Path.Combine(bin3, "dxgi.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            try { await Install(early: true); } catch (IOException e) { stopped = e; }
        Check("end to end: a reinstall whose restore stops part-way keeps the settings where they were, and says so",
            stopped is not null && Ini.ReadText(ini3) == loadingEarly && Holds(mfgIni3, xemfg)
            && logs.Contains(@"Put back your in-game settings: bin\ReShade.ini, bin\MFGAdaUnlock.ini."), stopped is null ? "no error" : Show(Ini.ReadText(ini3)));

        // A reinstall that stops after the settings are back (a runtime file that is no DLL), then the retry.
        var neural = Path.Combine(rt, "nvngx_dlssnr.dll");
        File.WriteAllText(neural, "not a pe");
        string? refused = null;
        try { await Install(early: true); } catch (InstallException e) { refused = e.Message; }
        File.Copy(pe64, neural, true);
        Check("end to end: a reinstall that stops after putting the settings back leaves them in place", refused is not null && Holds(mfgIni3, xemfg),
            refused is null ? "no error" : Show(Ini.ReadText(mfgIni3)));
        Check("end to end: the record of that reinstall names the MFG unlock it was setting up", Journal.ReadManifest(game3)?.MfgUnlock == "unknown"
            && Journal.ReadManifest(game3)?.MfgUnlockSha256 == NativeMfgProviders.Hash(Path.Combine(ad, "renodx-mfgunlock.addon64")),
            Journal.ReadManifest(game3)?.MfgUnlock ?? "none");
        await Install(early: false);
        Check("end to end: the retry without loading early keeps the settings, the MFG unlock's too, and the player's other early add-on",
            Ini.ReadText(ini3) == Ini.Set(reenabled, "ADDON", "LoadFromDllMain", "other-addon.addon64") && Holds(mfgIni3, xemfg), Show(Ini.ReadText(ini3)));
        await Installers.RestoreAsync(game3, exe3, logs.Add);
        var diff3 = Diff(before3, Snapshot(game3));
        Check("end to end: restore originals after the reinstalls leaves the folder as it was before the first setup", diff3.Length == 0, diff3);

        // MFG alone needs no NR/SR model or neural consumer, and must not remove
        // an independently supplied NR add-on. Existing backend mirrors still update.
        var fgOnly = Path.Combine(root3, "fg-only");
        Directory.CreateDirectory(fgOnly);
        File.Copy(pe64, Path.Combine(fgOnly, "nvngx_dlssg.dll"));
        var independentNr = Path.Combine(bin3, NrAddon.Addon64);
        File.WriteAllText(independentNr, "independent NR must stay untouched");
        var beforeMfgOnly = Snapshot(game3);
        var mfgComponents = new Components(new AppSettings { RuntimeFolder = fgOnly, ReShadeSource = rs });
        Task InstallMfgOnly() => Installers.InstallAsync(new InstallRequest
        {
            GameDir = game3, ExePath = exe3, Api = RenderApi.DX12, Bitness = 64,
            Route = Route.MfgOnly, MfgUnlock = false,
        }, mfgComponents, logs.Add, null, CancellationToken.None);
        InstallPreview? mfgPreview = null;
        await Installers.InstallAsync(new InstallRequest
        {
            GameDir = game3, ExePath = exe3, Api = RenderApi.DX12, Bitness = 64, Route = Route.MfgOnly,
        }, mfgComponents, logs.Add, null, CancellationToken.None, p => mfgPreview = p, previewOnly: true);
        Check("MFG-only preview has no NR, SR, consumer or Streamline files",
            mfgPreview is not null && !mfgPreview.Copies.Any(c => Path.GetFileName(c.RelativePath) is "nvngx_dlssnr.dll" or "nvngx_dlss.dll" or "renodx-dlss5.addon64"
                || Path.GetFileName(c.RelativePath).StartsWith("sl.", StringComparison.OrdinalIgnoreCase)));
        Check("MFG-only preview leaves game untouched", Diff(beforeMfgOnly, Snapshot(game3)).Length == 0);
        await InstallMfgOnly();
        Check("MFG-only forces unlock on without neural runtime", Journal.ReadManifest(game3) is { Route: "mfgonly", MfgUnlockSha256: not null }
            && File.Exists(Path.Combine(bin3, "dxgi.dll")) && !File.Exists(Path.Combine(bin3, "nvngx_dlssnr.dll"))
            && !File.Exists(Path.Combine(bin3, "renodx-dlss5.addon64")));
        Check("MFG-only keeps independent NR add-on", File.ReadAllText(independentNr) == "independent NR must stay untouched");
        File.WriteAllBytes(mfgIni3, xemfg);
        await InstallMfgOnly();
        Check("MFG-only reinstall preserves tuning", Holds(mfgIni3, xemfg));
        var independentLog = Path.Combine(bin3, "RenoDX-DLSS5-crash.log");
        File.WriteAllText(independentLog, "independent NR log");
        Check("MFG-only route supports managed updates", RouteProfiles.Allowed("mfgonly"));
        Check("MFG-only accepts a game without its own FG and rejects an unsupported API or bitness",
            Installers.RoutesFor(RenderApi.DX12, 64, false, false).Single(r => r.Route == Route.MfgOnly).Unavailable is null
            && Installers.RoutesFor(RenderApi.DX11, 64, true, true).Single(r => r.Route == Route.MfgOnly).Unavailable is not null
            && Installers.RoutesFor(RenderApi.DX12, 32, true, true).Single(r => r.Route == Route.MfgOnly).Unavailable is not null);
        await Installers.RestoreAsync(game3, exe3, logs.Add);
        Check("MFG-only restore leaves independent NR logs alone", File.Exists(independentLog));
        File.Delete(independentLog);
        Check("MFG-only restore returns all original files", Diff(beforeMfgOnly, Snapshot(game3)).Length == 0, Diff(beforeMfgOnly, Snapshot(game3)));
        File.Delete(independentNr);

        // DLSS5 NR, the player's own copy. The game already has one, and a RenoDX DLSS5 add-on in a mirror folder
        // (Onimusha's _storage_). Native sets the game's copy aside; the NR route then takes it from the backup, then the
        // copy picked in Settings replaces it; Restore originals puts everything back.
        var copyL = Path.Combine(root3, "nrDir", "DLSS5 NR Add-on");
        Directory.CreateDirectory(Path.Combine(copyL, NrAddon.HostFolder));
        var copy64 = RandomNumberGenerator.GetBytes(700);
        File.WriteAllBytes(Path.Combine(copyL, NrAddon.Addon64), copy64);
        File.WriteAllBytes(Path.Combine(copyL, NrAddon.Addon32), RandomNumberGenerator.GetBytes(300));
        File.WriteAllBytes(Path.Combine(copyL, NrAddon.HostFolder, "nr-host64.exe"), RandomNumberGenerator.GetBytes(400));
        File.WriteAllBytes(Path.Combine(copyL, NrAddon.HostFolder, NrAddon.Addon64), copy64);
        Check("DLSS5 NR: the picked folder, its host folder or the folder around it find the copy",
            NrAddon.ResolveFolder(copyL) == copyL && NrAddon.ResolveFolder(Path.Combine(copyL, NrAddon.HostFolder)) == copyL
            && NrAddon.ResolveFolder(Path.GetDirectoryName(copyL)!) == copyL && NrAddon.ResolveFolder(rt) is null);

        var binL = Path.Combine(root3, "nrDir-game", "bin");
        var storageL = Path.Combine(root3, "nrDir-game", "_storage_");
        foreach (var d in new[] { binL, storageL }) Directory.CreateDirectory(d);
        var gameL = Path.GetDirectoryName(binL)!;
        var exeL = Path.Combine(binL, "OfflineNr" + Guid.NewGuid().ToString("N")[..6] + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exeL);
        File.WriteAllText(Path.Combine(binL, "nvngx_dlss.dll"), "not a pe");
        var game64 = RandomNumberGenerator.GetBytes(600);
        File.WriteAllBytes(Path.Combine(binL, NrAddon.Addon64), game64);
        File.WriteAllBytes(Path.Combine(storageL, "renodx-dlss5.addon64"), RandomNumberGenerator.GetBytes(256));
        var beforeL = Snapshot(gameL);
        Task InstallL(Route route, string? source) => Installers.InstallAsync(new InstallRequest
        {
            GameDir = gameL, ExePath = exeL, Api = RenderApi.DX12, Bitness = 64, Route = route, NrAddonSource = source,
        }, components, logs.Add, null, CancellationToken.None);
        var addonL = Path.Combine(binL, NrAddon.Addon64);

        Check("DLSS5 NR: the game's copy is a source", NrAddon.Source(null, gameL, binL, null) == binL && NrAddon.Source(copyL, gameL, binL, null) == copyL);
        await InstallL(Route.Native, null);
        Check("DLSS5 NR: Native sets the game's copy aside, and it is still found in the backup",
            !File.Exists(addonL) && NrAddon.InGame(gameL, binL, Journal.ReadManifest(gameL)) is { } aside && aside.Contains(Journal.BackupDir)
            && NrAddon.Source(null, gameL, binL, Journal.ReadManifest(gameL)) == binL);
        await InstallL(Route.NrAddon, binL);
        Check("DLSS5 NR: its route installs the game's copy back, with NVIDIA's neural runtime, and no RenoDX DLSS5 add-on anywhere",
            Holds(addonL, game64) && File.Exists(Path.Combine(binL, "nvngx_dlssnr.dll")) && !File.Exists(Path.Combine(binL, "renodx-dlss5.addon64"))
            && !File.Exists(Path.Combine(storageL, "renodx-dlss5.addon64")) && Journal.ReadManifest(gameL)?.Route == "nraddon",
            string.Join(" | ", logs.TakeLast(6)));
        // ReShade's preset still lists the Feeder's techniques (a Feeder install before, then played): the reinstall keeps the
        // preset and takes only DLSS5_Feed off it, as its INSTALL.txt asks.
        var presetL = Path.Combine(binL, "ReShadePreset.ini");
        File.WriteAllText(presetL, "Techniques=vort_MotionEffects@vort_Motion.fx,DLSS5_Feed@DLSS5_Feed.fx,SMAA@SMAA.fx\r\n" +
                                   "TechniqueSorting=DLSS5_Feed@DLSS5_Feed.fx,SMAA@SMAA.fx\r\n");
        await InstallL(Route.NrAddon, copyL);
        var presetText = Ini.ReadText(presetL);
        Check("DLSS5 NR: the preset loses DLSS5_Feed and keeps every other technique",
            Ini.Get(presetText, "", "Techniques") == "vort_MotionEffects@vort_Motion.fx,SMAA@SMAA.fx" && Ini.Get(presetText, "", "TechniqueSorting") == "SMAA@SMAA.fx",
            Show(presetText));
        Check("DLSS5 NR: from the copy in Settings, both add-ons and the host folder as it is",
            Holds(addonL, copy64) && File.Exists(Path.Combine(binL, NrAddon.Addon32))
            && File.Exists(Path.Combine(binL, NrAddon.HostFolder, "nr-host64.exe")) && Holds(Path.Combine(binL, NrAddon.HostFolder, NrAddon.Addon64), copy64));
        Check("DLSS5 NR: a reinstall leaves no staged copy behind",
            !Directory.Exists(Path.Combine(Path.GetTempPath(), "DLSS5Master-nrDir-nr")) || !Directory.EnumerateFileSystemEntries(Path.Combine(Path.GetTempPath(), "DLSS5Master-nrDir-nr")).Any());
        Throws<InstallException>("DLSS5 NR: a source without the copy is refused", () => InstallL(Route.NrAddon, rt).GetAwaiter().GetResult());

        // DLSS5 NR's own setup then installs NR over this install (its record beside the exe, newer than ours): neither a
        // setup nor Restore originals here may change its files until its Remove NR has run.
        var setupRecord = NrAddon.SetupRecord(binL);
        Directory.CreateDirectory(Path.GetDirectoryName(setupRecord)!);
        Thread.Sleep(50);
        File.WriteAllText(setupRecord, "{\"version\":1,\"entries\":[]}");
        var beforeSetup = Snapshot(gameL);
        string? setupRefused = null, restoreRefused = null;
        try { await InstallL(Route.Native, null); } catch (InstallException e) { setupRefused = e.Message; }
        try { await Installers.RestoreAsync(gameL, exeL, logs.Add); } catch (InstallException e) { restoreRefused = e.Message; }
        Check("DLSS5 NR: with DLSS5 NR's setup install in the game, setup and restore both stop and change nothing",
            setupRefused?.Contains("Remove NR") == true && restoreRefused?.Contains("Remove NR") == true && Diff(beforeSetup, Snapshot(gameL)).Length == 0,
            (setupRefused ?? "setup ran") + " | " + (restoreRefused ?? "restore ran"));
        Directory.Delete(Path.GetDirectoryName(setupRecord)!, true);
        await Installers.RestoreAsync(gameL, exeL, logs.Add);
        var diffL = Diff(beforeL, Snapshot(gameL));
        Check("DLSS5 NR: restore originals puts the game's own copy and the mirror folder's add-on back", diffL.Length == 0, diffL);

        // The player's copy in DLSS 5 Master's own folder (your-addons\dlss5-nr): used when Settings names none, the newest of
        // several (also one folder deeper: a zip unzipped with a folder of its own), never written by a setup or a restore;
        // a folder picked in Settings still comes first.
        var drop = NrAddon.DropFolder;
        Check("DLSS5 NR: DLSS 5 Master's folder for the copy is in its data folder and empty at first, so the game's copy is used",
            drop.StartsWith(AppPaths.Root, StringComparison.OrdinalIgnoreCase) && NrAddon.DropCopy() is null && NrAddon.DropHint() is null
            && NrAddon.Source(null, gameL, binL, Journal.ReadManifest(gameL)) == binL);
        Directory.CreateDirectory(drop);
        var dropZip = Path.Combine(drop, "DLSS5 NR Add-on v99.zip");
        File.WriteAllBytes(dropZip, RandomNumberGenerator.GetBytes(64));
        Check("DLSS5 NR: a zip not yet unzipped in the folder is no copy, and Settings says to unzip it",
            NrAddon.DropCopy() is null && NrAddon.DropHint()?.Contains("unzip it") == true, NrAddon.DropHint() ?? "no hint");
        File.Delete(dropZip);
        // Two copies of different versions, real PE files so each has a file version: the older one (.NET's CoreLib) in the
        // first folder listed, the newer one (notepad) one level deeper, so only the version order and the deeper look find it.
        var peNew = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var peOld = typeof(object).Assembly.Location;
        var dropA = Path.Combine(drop, "copy A");
        var dropB = Path.Combine(drop, "copy B", "DLSS5 NR Add-on");
        foreach (var (dir, pe) in new[] { (dropA, peOld), (dropB, peNew) })
        {
            Directory.CreateDirectory(Path.Combine(dir, NrAddon.HostFolder));
            File.Copy(pe, Path.Combine(dir, NrAddon.Addon64));
            File.Copy(pe, Path.Combine(dir, NrAddon.HostFolder, NrAddon.Addon64));
            File.WriteAllBytes(Path.Combine(dir, NrAddon.HostFolder, "nr-host64.exe"), RandomNumberGenerator.GetBytes(64));
        }
        // The copies' own versions decide (Windows reports another version for System32's notepad.exe than for a copy of it).
        Check("DLSS5 NR: the deeper test copy has the higher version", Scanner.CompareVersions(NrAddon.Version(dropB), NrAddon.Version(dropA)) > 0,
            $"{NrAddon.Version(dropA)} vs {NrAddon.Version(dropB)}");
        var newerDrop = dropB;
        Check("DLSS5 NR: of several copies in the folder the newest version is used, also one folder deeper, and Settings still comes first",
            NrAddon.DropCopy() == newerDrop && NrAddon.Source(null, gameL, binL, Journal.ReadManifest(gameL)) == newerDrop
            && NrAddon.Source(copyL, gameL, binL, Journal.ReadManifest(gameL)) == copyL,
            $"picked {NrAddon.DropCopy()}, expected {newerDrop}; source {NrAddon.Source(null, gameL, binL, Journal.ReadManifest(gameL))}");
        // A copy cut short (no version can be read) listed first, and a link to a folder that is gone: neither hides the copy.
        var dropPartial = Path.Combine(drop, "0 partial");
        Directory.CreateDirectory(dropPartial);
        File.WriteAllBytes(Path.Combine(dropPartial, NrAddon.Addon64), RandomNumberGenerator.GetBytes(64));
        var linkTarget = Path.Combine(root3, "drop-link-target");
        Directory.CreateDirectory(linkTarget);
        var brokenLink = Path.Combine(drop, "Z link");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{brokenLink}\" \"{linkTarget}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }))
            mklink?.WaitForExit();
        Directory.Delete(linkTarget);
        bool linkMade = false;
        try { linkMade = File.GetAttributes(brokenLink).HasFlag(FileAttributes.ReparsePoint); } catch (IOException) { }
        Check("DLSS5 NR: a copy with no version and a broken link in the folder hide nothing",
            linkMade && NrAddon.DropCopy() == newerDrop, $"link made: {linkMade}; picked {NrAddon.DropCopy()}");
        Directory.CreateDirectory(linkTarget); // the link works again, so it is removed like the other tests' links
        if (linkMade) Directory.Delete(brokenLink);
        Directory.Delete(linkTarget);
        Directory.Delete(dropPartial, true);
        var beforeDrop = Snapshot(drop);
        await InstallL(Route.NrAddon, NrAddon.Source(null, gameL, binL, Journal.ReadManifest(gameL)));
        Check("DLSS5 NR: from DLSS 5 Master's folder, its add-on and its host folder go into the game",
            Holds(addonL, File.ReadAllBytes(Path.Combine(newerDrop, NrAddon.Addon64)))
            && File.Exists(Path.Combine(binL, NrAddon.HostFolder, "nr-host64.exe")) && Journal.ReadManifest(gameL)?.Route == "nraddon",
            string.Join(" | ", logs.TakeLast(4)));
        await Installers.RestoreAsync(gameL, exeL, logs.Add);
        var diffDrop = Diff(beforeL, Snapshot(gameL));
        Check("DLSS5 NR: setup and restore never change DLSS 5 Master's folder, and restore puts the game back as it was",
            Diff(beforeDrop, Snapshot(drop)).Length == 0 && diffDrop.Length == 0, diffDrop);
        File.Copy(peOld, Path.Combine(drop, NrAddon.Addon64));
        Check("DLSS5 NR: an older copy unzipped straight into the folder does not hide a newer one in a folder in it",
            NrAddon.DropCopy() == newerDrop, $"picked {NrAddon.DropCopy()}");
        // The same version as the newest, complete with its host folder: right in the folder it wins the tie.
        File.Copy(peNew, Path.Combine(drop, NrAddon.Addon64), true);
        Directory.CreateDirectory(Path.Combine(drop, NrAddon.HostFolder));
        File.Copy(peNew, Path.Combine(drop, NrAddon.HostFolder, NrAddon.Addon64));
        Check("DLSS5 NR: a complete copy unzipped straight into the folder is a copy too, and wins a tie", NrAddon.DropCopy() == drop,
            $"picked {NrAddon.DropCopy()}");
        Directory.Delete(drop, true);

        // OptiScaler, offline: a build of its own whose package waits in the download cache. The player picks XeSS in
        // OptiScaler's overlay; then a loader of their own beside the game stops a reinstall part-way, and they retry.
        var binO = Path.Combine(root3, "opti", "bin");
        var pkgO = Path.Combine(root3, "opti-package");
        foreach (var d in new[] { binO, pkgO }) Directory.CreateDirectory(d);
        var gameO = Path.GetDirectoryName(binO)!;
        var exeO = Path.Combine(binO, "OfflineOpti" + Guid.NewGuid().ToString("N")[..6] + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exeO);
        File.Copy(pe64, Path.Combine(pkgO, "OptiScaler.dll"));
        File.WriteAllText(Path.Combine(pkgO, "OptiScaler.ini"), "[Menu]\r\nShortcutKey=auto\r\n\r\n[Upscalers]\r\nDx12Upscaler=auto\r\n");
        var zipO = Path.Combine(root3, "opti.zip");
        ZipFile.CreateFromDirectory(pkgO, zipO);
        var buildO = new OptiBuild("test-" + Guid.NewGuid().ToString("N")[..6], "OptiScaler test build", "https://example.invalid/OptiScaler.zip",
                                   Components.Sha256(zipO), null, null, Forwarded: false, NeuralRendering: false);
        Directory.CreateDirectory(AppPaths.Components);
        File.Copy(zipO, Path.Combine(AppPaths.Components, $"OptiScaler-{buildO.Id}.zip"));
        var beforeO = Snapshot(gameO);
        Task InstallOpti() => Installers.InstallAsync(new InstallRequest
        {
            GameDir = gameO, ExePath = exeO, Api = RenderApi.DX12, Bitness = 64, Route = Route.OptiScaler, OptiBuild = buildO,
        }, components, logs.Add, null, CancellationToken.None);
        var optiIni = Path.Combine(binO, "OptiScaler.ini");

        await InstallOpti();
        var xess = Ini.Set(Ini.ReadText(optiIni), "Upscalers", "Dx12Upscaler", "xess");
        File.WriteAllText(optiIni, xess);
        File.WriteAllBytes(Path.Combine(binO, "winmm.dll"), RandomNumberGenerator.GetBytes(512));
        string? conflict = null;
        try { await InstallOpti(); } catch (InstallException e) { conflict = e.Message; }
        File.Delete(Path.Combine(binO, "winmm.dll"));
        Check("end to end: an OptiScaler reinstall stopped by another loader leaves OptiScaler's settings in place",
            conflict?.Contains("winmm.dll") == true && Ini.ReadText(optiIni) == xess, conflict is null ? "no error" : conflict + " | " + Show(Ini.ReadText(optiIni)));
        Check("end to end: the record of that reinstall names the OptiScaler build", Journal.ReadManifest(gameO)?.OptiScalerBuild == buildO.Id,
            Journal.ReadManifest(gameO)?.OptiScalerBuild ?? "none");
        await InstallOpti();
        Check("end to end: the retry with the same build keeps OptiScaler's settings", Ini.ReadText(optiIni) == xess, Show(Ini.ReadText(optiIni)));
        await Installers.RestoreAsync(gameO, exeO, logs.Add);
        var diffO = Diff(beforeO, Snapshot(gameO));
        Check("end to end: restore originals after the OptiScaler reinstalls leaves the folder as it was before the first setup", diffO.Length == 0, diffO);
    }
    catch (Exception e) { Check("end to end: setup, reinstalls and restore run", false, e.GetType().Name + ": " + e.Message); }
    finally
    {
        // Process-wide: the later checks must not see them.
        Updates.State.Active.Remove("renodx-dlss5");
        Updates.State.Active.Remove("mfgunlock");
        ForeignInstalls.OtherAppRecordsDir = savedRecords;
    }
    Directory.Delete(root3, true);
}

// ====================================================================== Library: games added by hand (Unreal Engine layouts)
{
    var lib = Path.Combine(Path.GetTempPath(), "dlss5cr-lib-" + Guid.NewGuid().ToString("N"));
    void Make(string path, int bytes) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(bytes)); }
    string EngineDlss(string game) => Path.Combine(game, "Engine", "Plugins", "Runtime", "Nvidia", "DLSS", "Binaries", "ThirdParty", "Win64", "nvngx_dlss.dll");

    // The usual layout: a launcher stub on top, the game in <Project>\Binaries\Win64.
    var root = Path.Combine(lib, "Phantom Test™ café");
    var launcher = Path.Combine(root, "PhantomTest.exe");
    var shipping = Path.Combine(root, "PTGame", "Binaries", "Win64", "PTGame-Win64-Shipping.exe");
    Make(launcher, 300_000);
    Make(shipping, 2_000_000);
    Make(EngineDlss(root), 1000);
    Make(Path.Combine(root, "Engine", "Binaries", "Win64", "CrashReportClient.exe"), 4096);
    // Phantom Blade Zero's layout: the game in PBZ\platform\steam, its DLSS under PBZ\Engine\Plugins.
    var pbz = Path.Combine(lib, "PBZ");
    var pbzExe = Path.Combine(pbz, "platform", "steam", "PBZ.exe");
    Make(pbzExe, 2_000_000);
    Make(EngineDlss(pbz), 1000);

    Check("unreal launcher stub leads to the shipping exe", Scanner.UnrealGameFor(launcher) == shipping, Scanner.UnrealGameFor(launcher));
    Check("a game exe is not a launcher stub", Scanner.UnrealGameFor(shipping) is null && Scanner.UnrealGameFor(pbzExe) is null);
    Check("unreal top folder from Binaries\\Win64", Scanner.UnrealRootFor(shipping) == root, Scanner.UnrealRootFor(shipping));
    Check("unreal top folder from platform\\steam", Scanner.UnrealRootFor(pbzExe) == pbz, Scanner.UnrealRootFor(pbzExe));
    var far = Path.Combine(lib, "n1", "n2", "n3", "Plain2", "p.exe");
    Make(far, 10);
    Check("no unreal top folder without an Engine folder near the exe", Scanner.UnrealRootFor(far) is null, Scanner.UnrealRootFor(far));
    Directory.Delete(Path.Combine(lib, "n1"), true);
    Check("a picked launcher stub scans as the shipping exe", Scanner.Scan(root, launcher).Primary?.Path == shipping);
    Check("phantom blade zero's own DLSS is found from its top folder", Scanner.Scan(pbz, pbzExe).HasNativeDlss);
    // Another tool's backup beside the game holds copies, not the game's files: setup must not update the DLLs in it.
    var otherBackup = Path.Combine(pbz, "platform", "steam", "codex-dlss-manager-backup-20261030");
    Make(Path.Combine(otherBackup, "nvngx_dlss.dll"), 1000);
    Make(Path.Combine(otherBackup, "nvngx_dlssnr.dll"), 1000);
    var pbzScan = Scanner.Scan(pbz, pbzExe);
    Check("another tool's backup folder is not scanned for DLSS", pbzScan.Upscalers.Count == 1 && pbzScan.Upscalers[0].Path == EngineDlss(pbz),
        string.Join("; ", pbzScan.Upscalers.Select(u => u.Rel)));
    Directory.Delete(otherBackup, true);

    List<GameEntry> Ours(AppSettings st) => Library.Discover(st).Where(g => g.Dir.StartsWith(lib, StringComparison.OrdinalIgnoreCase)).ToList();
    string Describe(List<GameEntry> l) => string.Join(" | ", l.Select(g => $"{g.Name} @ {g.Dir} ({g.Exe})"));
    var byLauncher = Ours(new AppSettings { ManualExes = { launcher } });
    Check("adding the launcher stub adds the game at its top folder", byLauncher.Count == 1 && byLauncher[0].Dir == root && byLauncher[0].Exe == shipping
        && byLauncher[0].Name == "Phantom Test™ café", Describe(byLauncher));
    var byShipping = Ours(new AppSettings { ManualExes = { shipping } });
    Check("adding the shipping exe adds the game at its top folder", byShipping.Count == 1 && byShipping[0].Dir == root, Describe(byShipping));
    var byPbz = Ours(new AppSettings { ManualExes = { pbzExe } });
    Check("adding phantom blade zero's exe adds the game at its top folder", byPbz.Count == 1 && byPbz[0].Dir == pbz && byPbz[0].Exe == pbzExe, Describe(byPbz));
    var ownFolder = Ours(new AppSettings { ExtraFolders = { root } });
    Check("adding an unreal game's own folder adds that one game", ownFolder.Count == 1 && ownFolder[0].Dir == root, Describe(ownFolder));
    var pbzFolder = Ours(new AppSettings { ExtraFolders = { pbz } });
    Check("adding phantom blade zero's own folder adds that one game", pbzFolder.Count == 1 && pbzFolder[0].Dir == pbz, Describe(pbzFolder));
    var folderOfGames = Ours(new AppSettings { ExtraFolders = { lib } });
    Check("a folder of games still lists each game", folderOfGames.Count == 2 && folderOfGames.Any(g => g.Dir == root && g.Name == "Phantom Test™ café")
        && folderOfGames.Any(g => g.Dir == pbz), Describe(folderOfGames));

    // A plain game: its exe at the top, data below. Its own folder adds it; the folder of games now lists three.
    var plain = Path.Combine(lib, "Plain Game");
    Directory.CreateDirectory(Path.Combine(plain, "data"));
    File.WriteAllBytes(Path.Combine(plain, "PlainGame.exe"), RandomNumberGenerator.GetBytes(1_500_000));
    File.WriteAllBytes(Path.Combine(plain, "unins000.exe"), RandomNumberGenerator.GetBytes(2_000_000));
    var plainOwn = Ours(new AppSettings { ExtraFolders = { plain } });
    Check("adding a plain game's own folder adds that one game", plainOwn.Count == 1 && plainOwn[0].Dir == plain, Describe(plainOwn));
    // Onimusha: Way of the Sword: DLSS5 NR host beside the game and the installer's message box in Tool. Neither is a
    // program of the game's own: the folder stays one game, and a folder of games lists neither as a game.
    Directory.CreateDirectory(Path.Combine(plain, "dlss5-nr-host"));
    File.WriteAllBytes(Path.Combine(plain, "dlss5-nr-host", "nr-host64.exe"), RandomNumberGenerator.GetBytes(400_000));
    Directory.CreateDirectory(Path.Combine(plain, "Tool"));
    File.WriteAllBytes(Path.Combine(plain, "Tool", "InstallerMessage.exe"), RandomNumberGenerator.GetBytes(1_600_000));
    var withHost = Ours(new AppSettings { ExtraFolders = { plain } });
    Check("DLSS5 NR host and an installer helper beside the game keep its folder one game", withHost.Count == 1 && withHost[0].Dir == plain, Describe(withHost));
    Directory.CreateDirectory(Path.Combine(lib, "Tool"));
    File.WriteAllBytes(Path.Combine(lib, "Tool", "InstallerMessage.exe"), RandomNumberGenerator.GetBytes(1_600_000));
    var all = Ours(new AppSettings { ExtraFolders = { lib } });
    Check("a folder of three games lists all three", all.Count == 3, Describe(all));

    // An install made while the game's folder was read as a folder of games keeps working from where it is.
    var oldInstall = Path.Combine(root, "PTGame");
    Directory.CreateDirectory(Path.Combine(oldInstall, Journal.BackupDir));
    File.WriteAllText(Path.Combine(oldInstall, Journal.BackupDir, "manifest.json"), "{}");
    var kept = Ours(new AppSettings { ExtraFolders = { root } });
    Check("an older install below a folder keeps that folder's old reading", kept.Any(g => g.Dir == oldInstall), Describe(kept));
    Directory.Delete(lib, true);
}

// ====================================================================== Scanner
{
    Check("classify sr", Scanner.Classify("NVNGX_DLSS.dll") == UpscalerKind.DlssSR);
    Check("classify fg", Scanner.Classify("nvngx_dlssg.dll") == UpscalerKind.DlssFG);
    Check("classify rr", Scanner.Classify("nvngx_dlssd.dll") == UpscalerKind.DlssRR);
    Check("classify nr", Scanner.Classify("nvngx_dlssnr.dll") == UpscalerKind.DlssNR);
    Check("classify ngx", Scanner.Classify("nvngx.dll") == UpscalerKind.NgxCore && Scanner.Classify("_nvngx.dll") == UpscalerKind.NgxCore);
    Check("classify sl", Scanner.Classify("sl.interposer.dll") == UpscalerKind.Streamline && Scanner.Classify("sl.dlss_g.dll") == UpscalerKind.Streamline);
    Check("classify xess", Scanner.Classify("libxess_dx11.dll") == UpscalerKind.XeSS);
    Check("classify fsr", new[] { "amd_fidelityfx_dx12.dll", "ffx_fsr2_api_x64.dll", "ffx_backend_dx12_x64.dll", "ffx_frameinterpolation_x64.dll" }.All(n => Scanner.Classify(n) == UpscalerKind.Fsr));
    Check("classify other", Scanner.Classify("dxgi.dll") is null && Scanner.Classify("nvngx_dlss.txt") is null && Scanner.Classify("nvngx_dlssx.dll") is null);
    Check("classify path", Scanner.Classify(@"C:\g\bin\nvngx_dlss.dll") == UpscalerKind.DlssSR);

    Check("cmp newer", Scanner.CompareVersions("310.2.1.0", "310.1.0.0") > 0);
    Check("cmp older", Scanner.CompareVersions("3.7.10", "3.7.20.0") < 0);
    Check("cmp equal 3 vs 4", Scanner.CompareVersions("1.2.3", "1.2.3.0") == 0);
    Check("cmp numeric not lexical", Scanner.CompareVersions("10.0.0.0", "9.9.9.9") > 0);
    Check("cmp embedded", Scanner.CompareVersions("DLSS v310.5.0.0 build", "310.4.0") > 0);
    Check("cmp unparsable", Scanner.CompareVersions(null, "1.0.0") == 0 && Scanner.CompareVersions("abc", "1.0.0") == 0 && Scanner.CompareVersions("1.2", "1.0.0") == 0);

    HashSet<string> I(params string[] n) => new(n, StringComparer.OrdinalIgnoreCase);
    Check("api dx12", Scanner.ApiFromImports(I("kernel32.dll", "d3d12.dll", "d3d11.dll", "dxgi.dll")) == RenderApi.DX12);
    Check("api dx11", Scanner.ApiFromImports(I("d3d11.dll", "vulkan-1.dll")) == RenderApi.DX11);
    Check("api dx10", Scanner.ApiFromImports(I("d3d10_1.dll", "dxgi.dll")) == RenderApi.DX10);
    Check("api dxgi only", Scanner.ApiFromImports(I("dxgi.dll", "d3d9.dll")) == RenderApi.DX11);
    Check("api vulkan", Scanner.ApiFromImports(I("vulkan-1.dll", "opengl32.dll")) == RenderApi.Vulkan);
    Check("api dx9", Scanner.ApiFromImports(I("d3d9.dll", "ddraw.dll")) == RenderApi.DX9);
    Check("api dx8", Scanner.ApiFromImports(I("d3d8.dll")) == RenderApi.DX8);
    Check("api ddraw", Scanner.ApiFromImports(I("ddraw.dll", "opengl32.dll")) == RenderApi.DirectDraw);
    Check("api gl", Scanner.ApiFromImports(I("opengl32.dll")) == RenderApi.OpenGL);
    Check("api unknown", Scanner.ApiFromImports(I("kernel32.dll")) == RenderApi.Unknown);
    Check("labels", Scanner.Label(RenderApi.DX12) == "DirectX 12" && Scanner.Label(RenderApi.Unknown) == "Unknown" && Scanner.KindLabel(UpscalerKind.NgxCore) == "NGX");

    // Fake game folder made from a Windows executable (no real game involved).
    var fake = Path.Combine(Path.GetTempPath(), "dlss5cr-scan-" + Guid.NewGuid().ToString("N"));
    var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
    Directory.CreateDirectory(Path.Combine(fake, "Redist"));
    Directory.CreateDirectory(Path.Combine(fake, "EasyAntiCheat"));
    File.Copy(notepad, Path.Combine(fake, "FakeGame.exe"));
    File.Copy(notepad, Path.Combine(fake, "unins000.exe"));
    File.Copy(notepad, Path.Combine(fake, "Redist", "Other.exe"));
    File.WriteAllText(Path.Combine(fake, "nvngx_dlss.dll"), "not a pe");
    var scan = Scanner.Scan(fake);
    Check("scan primary", scan.Primary?.Rel == "FakeGame.exe", scan.Primary?.ToString());
    Check("scan ignores helpers and redist", scan.Executables.Count == 1, string.Join(";", scan.Executables.Select(x => x.Rel)));
    Check("scan anti-cheat", scan.AntiCheat && scan.AntiCheatName == "Easy Anti-Cheat", scan.AntiCheatName);
    Check("scan upscaler", scan.Upscalers.Count == 1 && scan.Dlss?.Name == "nvngx_dlss.dll" && scan.HasNativeDlss && !scan.HasFrameGen);
    var pref = Scanner.Scan(fake, Path.Combine(fake, "unins000.exe"));
    Check("scan preferred wins", pref.Primary?.Rel == "unins000.exe");
    Check("exe tostring", scan.Primary!.ToString().StartsWith("FakeGame.exe — ") && scan.Primary.ToString().Contains("-bit — ") && scan.Primary.ToString().EndsWith(" MB"), scan.Primary.ToString());
    Directory.Delete(fake, true);

    // Anti-cheat by the files and folders it leaves in a game's folder.
    foreach (var (file, expected) in new[]
    {
        ("EasyAntiCheat_EOS_Setup.exe", "Easy Anti-Cheat"), ("start_protected_game.exe", "Easy Anti-Cheat"),
        ("BEService_x64.exe", "BattlEye"), ("BEClient_x64.dll", "BattlEye"), ("ArkAscended_BE.exe", "BattlEye"),
        ("EAAntiCheat.GameServiceLauncher.exe", "EA Javelin"), ("Randgrid.sys", "RICOCHET"), ("x3_x64.xem", "XIGNCODE3"),
        ("NeacSafe64.sys", "NetEase"), ("HoYoKProtect.sys", "HoYoverse"), ("mhyprot2.sys", "HoYoverse"),
        ("denuvo-anti-cheat-runtime.dll", "Denuvo Anti-Cheat"), ("Denuvo Anti-Cheat Installer.exe", "Denuvo Anti-Cheat"),
        ("FACEIT_Start_Protected_Game.exe", "FACEIT"), ("equ8_conf.json", "EQU8"), ("GameMon64.des", "nProtect GameGuard"),
        ("npggNT64.des", "nProtect GameGuard"),
        ("Game.exe", null), ("bootstrapper.exe", null), ("anticheat_readme.txt", null), ("BE_Logo.png", null), ("GameMon.log", null),
    })
        Check($"anti-cheat file {file}", Scanner.AntiCheatOfFile(file) == expected, Scanner.AntiCheatOfFile(file));
    foreach (var (folder, expected) in new[]
    {
        ("EasyAntiCheat", "Easy Anti-Cheat"), ("EasyAntiCheatEOS", "Easy Anti-Cheat"), ("battleye", "BattlEye"), ("AntiCheatExpert", "Anti-Cheat Expert (ACE)"),
        ("GameGuard", "nProtect GameGuard"), ("XIGNCODE", "XIGNCODE3"), ("BlackCipher", "Nexon Game Security"), ("EAAntiCheat", "EA Javelin"),
        ("Binaries", null), ("AntiCheat", null),
    })
        Check($"anti-cheat folder {folder}", Scanner.AntiCheatOfFolder(folder) == expected, Scanner.AntiCheatOfFolder(folder));

    // An ARK-like layout: BattlEye beside the game deep in Binaries\Win64, its _BE launcher never taken for the game.
    var ark = Path.Combine(Path.GetTempPath(), "dlss5cr-ark-" + Guid.NewGuid().ToString("N"));
    var win64 = Path.Combine(ark, "ShooterGame", "Binaries", "Win64");
    Directory.CreateDirectory(Path.Combine(win64, "BattlEye"));
    File.Copy(notepad, Path.Combine(win64, "ArkLike.exe"));
    File.Copy(notepad, Path.Combine(win64, "ArkLike_BE.exe"));
    var arkScan = Scanner.Scan(ark);
    Check("scan: BattlEye deep in the game", arkScan.AntiCheatName == "BattlEye", arkScan.AntiCheatName);
    Check("scan: the _BE launcher is not the game", arkScan.Primary?.Rel.EndsWith("ArkLike.exe") == true && arkScan.Executables.Count == 1,
        string.Join(";", arkScan.Executables.Select(x => x.Rel)));
    Directory.Delete(ark, true);

    // A Call of Duty-like layout (RICOCHET's driver at the root), with Easy Anti-Cheat too: both named.
    var cod = Path.Combine(Path.GetTempPath(), "dlss5cr-cod-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(cod, "EasyAntiCheat"));
    File.Copy(notepad, Path.Combine(cod, "cod.exe"));
    File.WriteAllText(Path.Combine(cod, "randgrid.sys"), "not a driver");
    var codScan = Scanner.Scan(cod);
    Check("scan: two anti-cheats named", codScan.AntiCheatName is "RICOCHET and Easy Anti-Cheat" or "Easy Anti-Cheat and RICOCHET", codScan.AntiCheatName);
    Directory.Delete(cod, true);
    // ---- frame generation with too few real frames (the DLSS 5 add-on's own figures in ReShade.log)
    {
        string Cost(double ms, int without, int with) =>
            $"05:07:24:910 [421180] | INFO  | [DLSS 5 Neural Rendering] DLSS5 Generic: NR cost: gpu_ms={ms.ToString(System.Globalization.CultureInfo.InvariantCulture)} | NR: {ms.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} ms of GPU time per frame (estimate: {without} fps without NR, {with} fps with it)";
        const string Fg2 = "04:58:21:003 [421180] | INFO  | [DLSS 5 Neural Rendering] DLSS5 Generic: Present hook point: declared: frame generation detected (2x); source=DLSSG.MultiFrameCount";
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var speed = Installers.ReadRunSpeed(new[] { Cost(30.1, 9, 8), Fg2, Cost(14.4, 19, 15) });
            Check("run speed: last cost line, frame generation, decimal point on any regional format",
                speed is { FpsWithNr: 15, FpsWithoutNr: 19, FrameGen: 2 } && Math.Abs(speed.NrMs - 14.4) < 0.001, speed?.ToString());
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        Check("run speed: none without a cost line", Installers.ReadRunSpeed(new[] { Fg2 }) is null);
        Check("run speed: frame generation off by default", Installers.ReadRunSpeed(new[] { Cost(5, 70, 60) }) is { FrameGen: 1 });

        var game = Path.Combine(Path.GetTempPath(), "dlss5cr-fgspeed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(game);
        var log = Path.Combine(game, "ReShade.log");
        Manifest Record(string route) => new() { Route = route, Exe = "Game.exe", Date = DateTime.UtcNow.AddMinutes(-1) };
        File.WriteAllLines(log, new[] { Fg2, Cost(14.4, 19, 15) });
        Check("slow frame generation is reported", Installers.SlowFrameGeneration(game, Record("native")) is { FpsWithNr: 15 });
        Check("only for the routes whose add-on writes these figures", Installers.SlowFrameGeneration(game, Record("multipass")) is null);
        File.WriteAllLines(log, new[] { Fg2, Cost(6, 70, 60) });
        Check("enough real frames: nothing to report", Installers.SlowFrameGeneration(game, Record("native")) is null);
        File.WriteAllLines(log, new[] { Cost(14.4, 19, 15) });
        Check("without frame generation: nothing to report", Installers.SlowFrameGeneration(game, Record("feeder")) is null);
        File.WriteAllLines(log, new[] { Fg2, Cost(14.4, 19, 15) });
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddHours(-1));
        Check("a log from before the install is not this setup's", Installers.SlowFrameGeneration(game, Record("native")) is null);
        Directory.Delete(game, true);
    }
    Check("anti-cheat warning says it may not load", Installers.AntiCheatWarning("BattlEye").Contains("(BattlEye)") && Installers.AntiCheatWarning("BattlEye").Contains("stops injected DLLs such as ReShade and OptiScaler from loading"));
}

// ====================================================================== Installers
{
    var r = Installers.RoutesFor(RenderApi.DX12, 64, true);
    Check("routes order", r.Select(o => o.Route).SequenceEqual(new[] { Route.Native, Route.Multipass,
        Route.Feeder, Route.OptiScaler, Route.Uplift, Route.MfgOnly, Route.NeuralMaster }));
    Check("released routes dx12 x64", r.Where(o => o.Route is not (Route.NeuralMaster or Route.MfgOnly)).All(o => o.Unavailable is null));
    Check("routes labels", r[0].Label == "Native DLSS-NR (RenoDX DLSS5)" && r[1].Label == "RenoDX DLSS Tool (multipass)" && r[2].Label == "DLSS5 Feeder" && r[3].Label == "OptiScaler");
    Check("routes descriptions", r.All(o => o.Description.Length > 0));
    Check("NeuralMaster is not installable before native integration", r.Single(o => o.Route == Route.NeuralMaster).Unavailable == NeuralMasterDevelopmentPath.BuildStatus);
    Check("NeuralMaster rejects x86", Installers.RoutesFor(RenderApi.DX12, 32, false).Single(o => o.Route == Route.NeuralMaster).Unavailable is not null);
    Check("NeuralMaster rejects DX11", Installers.RoutesFor(RenderApi.DX11, 64, false).Single(o => o.Route == Route.NeuralMaster).Unavailable is not null);
    Check("NeuralMaster route identity", Installers.RouteKey(Route.NeuralMaster) == "neuralmaster" && Installers.RouteLabel("neuralmaster").Contains("NeuralMaster"));
    Check("NeuralMaster texts spelled one way", Installers.RoutesFor(RenderApi.DX11, 64, false).Single(o => o.Route == Route.NeuralMaster) is var nm
        && !(nm.Label + nm.Description + nm.Unavailable).Contains("Neuralmaster"));
    // Even stale callers are rejected before looking at or creating a game folder.
    var retiredGame = Path.Combine(testData, "retired-route-must-not-exist");
    Throws<InstallException>("retired renderer rejects direct installation", () => Installers.InstallAsync(new InstallRequest
    {
        GameDir = retiredGame, ExePath = Path.Combine(retiredGame, "game.exe"),
        Api = RenderApi.DX12, Bitness = 64, Route = Route.NeuralMaster,
    }, null!, _ => throw new Exception("must not log installation"), null, default).GetAwaiter().GetResult());
    Check("retired renderer touches no game folder", !Directory.Exists(retiredGame));
    r = Installers.RoutesFor(RenderApi.DX11, 64, false);
    Check("routes dx11", r[0].Unavailable is not null && r[1].Unavailable is null && r[2].Unavailable is null && r[3].Unavailable is null);
    Check("opti desc mentions own DLSS", r[3].Description.Contains("DLSS"));
    r = Installers.RoutesFor(RenderApi.DX11, 32, false);
    Check("routes dx11 x86", r[0].Unavailable is not null && r[1].Unavailable is not null && r[2].Unavailable is null && r[3].Unavailable is not null);
    r = Installers.RoutesFor(RenderApi.DX9, 64, false);
    Check("routes dx9", r[0].Unavailable is not null && r[1].Unavailable is null && r[2].Unavailable!.Contains("dgVoodoo") && r[3].Unavailable is not null);
    r = Installers.RoutesFor(RenderApi.Vulkan, 64, false);
    Check("routes vulkan", r[0].Unavailable is not null && r[1].Unavailable is not null && r[2].Unavailable!.Contains("Vulkan layer") && r[3].Unavailable is null);
    r = Installers.RoutesFor(RenderApi.OpenGL, 64, false);
    Check("routes OpenGL offers Feeder and Uplift for a game without native DLSS",
        r.Where(o => o.Unavailable is null).Select(o => o.Route).SequenceEqual(new[] { Route.Feeder, Route.Uplift }));
    Check("Uplift requires a matching Vulkan layer but permits native DLSS",
        Installers.RoutesFor(RenderApi.Vulkan, 64, true).Single(o => o.Route == Route.Uplift).Unavailable is not null &&
        Installers.RoutesFor(RenderApi.Vulkan, 64, true, vulkanFeederUnavailable: null)
            .Single(o => o.Route == Route.Uplift).Unavailable is null);

    Check("recommend native", Installers.RecommendedRoute(RenderApi.DX12, 64, true) == Route.Native);
    // Native on DirectX 11 games with their own DLSS; never on a game without it (it would only wait for DLSS calls).
    r = Installers.RoutesFor(RenderApi.DX11, 64, true);
    Check("native: DirectX 11 with the game's own DLSS", r[0].Unavailable is null && r[0].Description.Contains("DirectX 11"));
    Check("recommend native on DirectX 11", Installers.RecommendedRoute(RenderApi.DX11, 64, true) == Route.Native);
    Check("native: not without the game's own DLSS", Installers.RoutesFor(RenderApi.DX12, 64, false)[0].Unavailable?.Contains("Feeder") == true &&
          Installers.RoutesFor(RenderApi.DX11, 64, false)[0].Unavailable?.Contains("Feeder") == true);
    Check("native: still not on DirectX 9 or 32-bit", Installers.RoutesFor(RenderApi.DX9, 64, true)[0].Unavailable is not null &&
          Installers.RoutesFor(RenderApi.DX11, 32, true)[0].Unavailable is not null);
    Check("recommend feeder", Installers.RecommendedRoute(RenderApi.DX12, 64, false) == Route.Feeder);
    Check("recommend first avail", Installers.RecommendedRoute(RenderApi.Vulkan, 64, false) == Route.OptiScaler);
    Check("recommend Feeder for OpenGL without native DLSS", Installers.RecommendedRoute(RenderApi.OpenGL, 64, false) == Route.Feeder);

    Check("mfg ok", Installers.MfgUnavailable(RenderApi.DX12, 64, true) is null);
    Check("mfg 32", Installers.MfgUnavailable(RenderApi.DX12, 32, true) is not null);
    Check("mfg vulkan", Installers.MfgUnavailable(RenderApi.Vulkan, 64, true) is not null);
    Check("mfg without the game's own frame generation", Installers.MfgUnavailable(RenderApi.DX12, 64, false) is null);
    // Like a Dragon: Ishin! on DirectX 12: the Feeder saw the game's own DLSS loaded and switched itself off.
    Check("feeder note on DirectX 12 with the game's own DLSS", Installers.FeederStandsAside(RenderApi.DX12, true)?.Contains("Use Native") == true);
    Check("no feeder note on DirectX 11 or without DLSS", Installers.FeederStandsAside(RenderApi.DX11, true) is null && Installers.FeederStandsAside(RenderApi.DX12, false) is null);
    Check("the feeder stays selectable there", Installers.RoutesFor(RenderApi.DX12, 64, true).Single(o => o.Route == Route.Feeder).Unavailable is null);
    RouteOption FeederRouteOf(RenderApi api, int bits, bool native) =>
        Installers.RoutesFor(api, bits, native, vulkanFeederUnavailable: null).Single(o => o.Route == Route.Feeder);
    Check("Feeder offers 32- and 64-bit OpenGL and Vulkan without native DLSS",
        new[] { RenderApi.OpenGL, RenderApi.Vulkan }.All(api => new[] { 32, 64 }.All(bits =>
            FeederRouteOf(api, bits, native: false).Unavailable is null &&
            FeederRouteOf(api, bits, native: true).Unavailable is not null)));

    // DLSS5 NR: a Vulkan install also requires a compatible ReShade layer for the selected executable.
    RouteOption? NrRouteOf(RenderApi api, int bits) => Installers.RoutesFor(api, bits, false, nrCopy: true).SingleOrDefault(o => o.Route == Route.NrAddon);
    Check("DLSS5 NR: no route without a copy", Installers.RoutesFor(RenderApi.DX12, 64, true).All(o => o.Route != Route.NrAddon));
    Check("DLSS5 NR: with a copy, the last route", Installers.RoutesFor(RenderApi.DX12, 64, true, nrCopy: true)[^1].Route == Route.NrAddon);
    Check("DLSS5 NR: Direct3D 9 to 12 and OpenGL, 32-bit too", new[] { RenderApi.DX9, RenderApi.DX10, RenderApi.DX11, RenderApi.DX12, RenderApi.OpenGL }
        .All(api => NrRouteOf(api, 64) is { Unavailable: null } && NrRouteOf(api, 32) is { Unavailable: null }));
    Check("DLSS5 NR: Vulkan needs a verified ReShade layer", NrRouteOf(RenderApi.Vulkan, 64)?.Unavailable?.Contains("Vulkan layer") == true);
    Check("DLSS5 NR: 64-bit Vulkan is available with an enabled compatible layer",
        Installers.RoutesFor(RenderApi.Vulkan, 64, false, nrCopy: true, vulkanNrUnavailable: null).Single(o => o.Route == Route.NrAddon).Unavailable is null
        && Installers.RoutesFor(RenderApi.Vulkan, 32, false, nrCopy: true, vulkanNrUnavailable: null).Single(o => o.Route == Route.NrAddon).Unavailable is not null);
    Check("DLSS5 NR: route identity", Installers.RouteKey(Route.NrAddon) == "nraddon" && Installers.RouteLabel("nraddon").Contains("DLSS5 NR"));
    Check("DLSS5 NR: never recommended", Installers.RecommendedRoute(RenderApi.OpenGL, 64, false) != Route.NrAddon);

    // DLSS5 NR's own setup over a game (Like a Dragon: Ishin!): it backed up the game's dxgi.dll and renodx-dlss5, moved NVIDIA's
    // runtime into its shared store, added its add-on and host, and calls the player's ReShade.ini its own. Removing it here
    // puts the game back as it was, keeps ReShade.ini, and moves its record aside; a changed backup stops it before anything.
    {
        var rootR = Path.Combine(Path.GetTempPath(), "dlss5cr-nrsetup-" + Guid.NewGuid().ToString("N"));
        var binR = Path.Combine(rootR, "game", "bin");
        var gameR = Path.GetDirectoryName(binR)!;
        var setupR = Path.Combine(binR, "DLSS5-NR-setup");
        var storeR = Path.Combine(rootR, "store");
        foreach (var d in new[] { Path.Combine(setupR, "backup"), Path.Combine(binR, NrAddon.HostFolder), storeR }) Directory.CreateDirectory(d);
        var exeR = Path.Combine(binR, "OfflineIshin" + Guid.NewGuid().ToString("N")[..6] + ".exe");
        File.WriteAllBytes(exeR, RandomNumberGenerator.GetBytes(2048));
        byte[] dxgiOurs = RandomNumberGenerator.GetBytes(900), consumer = RandomNumberGenerator.GetBytes(700), runtime = RandomNumberGenerator.GetBytes(800);
        var ini = Encoding.UTF8.GetBytes("[RenoDX.DLSS5]\r\nNRPasses=2\r\n");
        string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(setupR, "backup", "dxgi.dll"), dxgiOurs);
        File.WriteAllBytes(Path.Combine(setupR, "backup", "renodx-dlss5.addon64"), consumer);
        File.WriteAllBytes(Path.Combine(storeR, "nvngx_dlssnr.dll"), runtime);
        File.WriteAllBytes(Path.Combine(binR, "dxgi.dll"), RandomNumberGenerator.GetBytes(950));       // NR's ReShade
        File.WriteAllBytes(Path.Combine(binR, NrAddon.Addon64), RandomNumberGenerator.GetBytes(600));
        File.WriteAllBytes(Path.Combine(binR, NrAddon.HostFolder, "nr-host64.exe"), RandomNumberGenerator.GetBytes(400));
        File.WriteAllBytes(Path.Combine(binR, NrAddon.HostFolder, "ReShade.ini"), RandomNumberGenerator.GetBytes(40));
        File.WriteAllBytes(Path.Combine(binR, "ReShade.ini"), ini);
        string Entry(string path, string? sha, bool shared = false) =>
            $"{{\"path\":{System.Text.Json.JsonSerializer.Serialize(path)},\"original_sha256\":{(sha is null ? "null" : "\"" + sha + "\"")}{(shared ? ",\"shared\":true" : "")}}}";
        File.WriteAllText(NrAddon.SetupRecord(binR), "{\"version\":1,\"entries\":[" + string.Join(",",
            Entry("renodx-dlss5.addon64", Sha(consumer)), Entry(NrAddon.Addon64, null), Entry(NrAddon.HostFolder, null),
            Entry(NrAddon.HostFolder + "\\nr-host64.exe", null), Entry(NrAddon.HostFolder + "\\ReShade.ini", null),
            Entry("nvngx_dlssnr.dll", Sha(runtime), shared: true), Entry("dxgi.dll", Sha(dxgiOurs)), Entry("ReShade.ini", null)) +
            "],\"shared_runtime\":" + System.Text.Json.JsonSerializer.Serialize(Path.Combine(storeR, "nvngx_dlssnr.dll")) + ",\"addon_version\":\"v12.9.5\"}");

        var logsR = new List<string>();
        var read = NrAddon.ReadSetupInstall(binR);
        Check("DLSS5 NR's setup: its record reads as 3 to put back, 3 added files, its host folder, and ReShade.ini kept",
            read.Problem is null && read.PutBack.Count == 3 && read.Delete.Count == 3 && read.Dirs.Count == 1 && read.Kept.Count == 1 && read.Version == "v12.9.5",
            read.Problem ?? $"{read.PutBack.Count}/{read.Delete.Count}/{read.Dirs.Count}/{read.Kept.Count}");

        // A backup changed since: nothing happens.
        File.WriteAllBytes(Path.Combine(setupR, "backup", "renodx-dlss5.addon64"), RandomNumberGenerator.GetBytes(700));
        string? refusedR = null;
        try { NrAddon.RemoveSetupInstallAsync(gameR, exeR, logsR.Add).GetAwaiter().GetResult(); } catch (InstallException e) { refusedR = e.Message; }
        Check("DLSS5 NR's setup: a backup that no longer matches its record stops the removal before any change",
            refusedR?.Contains("renodx-dlss5.addon64") == true && File.Exists(Path.Combine(binR, NrAddon.Addon64)) && File.Exists(NrAddon.SetupRecord(binR)),
            refusedR ?? "removed");
        File.WriteAllBytes(Path.Combine(setupR, "backup", "renodx-dlss5.addon64"), consumer);

        var moved = NrAddon.RemoveSetupInstallAsync(gameR, exeR, logsR.Add).GetAwaiter().GetResult();
        Check("DLSS5 NR's setup: removing it puts back dxgi.dll, the RenoDX DLSS5 add-on and the runtime, and keeps ReShade.ini",
            File.ReadAllBytes(Path.Combine(binR, "dxgi.dll")).SequenceEqual(dxgiOurs)
            && File.ReadAllBytes(Path.Combine(binR, "renodx-dlss5.addon64")).SequenceEqual(consumer)
            && File.ReadAllBytes(Path.Combine(binR, "nvngx_dlssnr.dll")).SequenceEqual(runtime)
            && File.ReadAllBytes(Path.Combine(binR, "ReShade.ini")).SequenceEqual(ini));
        Check("DLSS5 NR's setup: its add-on and host folder are gone, its record and backups moved into this app's backup folder",
            !File.Exists(Path.Combine(binR, NrAddon.Addon64)) && !Directory.Exists(Path.Combine(binR, NrAddon.HostFolder)) && !Directory.Exists(setupR)
            && File.Exists(Path.Combine(moved, "manifest.json")) && moved.StartsWith(Journal.BackupRoot(gameR), StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(storeR, "nvngx_dlssnr.dll")), moved);
        Directory.Delete(rootR, true);
    }

    Check("routelabel", Installers.RouteLabel("native") == "ReShade · Native DLSS-NR"
        && Installers.RouteLabel("multipass") == "ReShade · RenoDX DLSS Tool (multipass)"
        && Installers.RouteLabel("renodx") == "ReShade · RenoDX DLSS Tool (multipass)"
        && Installers.RouteLabel("feeder") == "ReShade · DLSS5 Feeder"
        && Installers.RouteLabel("optiscaler") == "OptiScaler"
        && Installers.RouteLabel("swap") == "DLL swap only"
        && Installers.RouteLabel(null) == "none" && Installers.RouteLabel("") == "none"
        && Installers.RouteLabel("weird") == "weird");
    Check("routekey", Installers.RouteKey(Route.Feeder) == "feeder" && Installers.RouteKey(Route.OptiScaler) == "optiscaler");
    Check("apikey", Installers.ApiKey(RenderApi.DX12) == "dxgi" && Installers.ApiKey(RenderApi.DX11) == "dxgi" && Installers.ApiKey(RenderApi.Unknown) == "unknown" && Installers.ApiKey(RenderApi.OpenGL) == "opengl");
    Check("menukeys", Installers.MenuKeys.Length == 21 && Installers.MenuKeys[0] == ("Insert", "0x2D") && Installers.MenuKeys[17] == ("F12", "0x7B") && Installers.MenuKeys[^1] == ("Scroll Lock", "0x91"));
    Check("NVIDIA signed model is an optional download, never part of the bundle",
        !Components.NvidiaNeuralRuntimePath.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)
        && Components.NvidiaNeuralRuntimePath.StartsWith(AppPaths.Components, StringComparison.OrdinalIgnoreCase)
        && !Components.NvidiaModelDownloaded
        && new Components(new AppSettings { NeuralModel = NeuralModelChoice.Nvidia }).NeuralModelStatus.Contains("not downloaded")
        && ComponentHealth.Groups.All(g => g.Files.All(p => !p.RelativePath.Contains("nvidia-neural"))));
    Check("opti builds", Components.OptiBuilds.Length == 2 && Components.OptiBuilds[0].Id == "0.10.17-shyvortex" && Components.OptiBuilds.All(b => b.Url is not null && b.Sha256 is { Length: 64 }));
    Check("opti 0.10.17 whole backend", Components.OptiBuilds.Single(b => b.Id == "0.10.17-shyvortex") is { WholeBackend: true, NeuralRendering: true, Forwarded: false, Sha256.Length: 64 });
    Check("opti compatible bundled and downloaded build IDs resolve to 0.10.17",
        new[] { "0.9.90-shyvortex", "0.9.91", "0.9.91-shyvortex", "0.9.95", "0.9.95-shyvortex", "0.9.96", "0.9.96-shyvortex", "0.10.17" }
            .All(id => Components.CurrentOptiBuildId(id) == "0.10.17-shyvortex")
        && Components.CurrentOptiBuildId("0.8.3-rtx40-mfg") == "0.8.3-rtx40-mfg");

    // Feeder helpers
    Check("searchpaths merge", Installers.MergeSearchPaths(@".\reshade-shaders\Shaders\, D:\My\Shaders\**\**,./reshade-shaders/Shaders/**", @".\reshade-shaders\Shaders\**")
        == @".\reshade-shaders\Shaders\**,D:\My\Shaders\**", Installers.MergeSearchPaths(@".\reshade-shaders\Shaders\, D:\My\Shaders\**\**,./reshade-shaders/Shaders/**", @".\reshade-shaders\Shaders\**"));
    Check("mv provider", Installers.EnsureMvProvider("A=1,DLSS5_MV_PROVIDER=1, B") == "DLSS5_MV_PROVIDER=2,A=1,B");
    Check("techniques", Installers.MergeTechniques("Launchpad@Launchpad.fx,SMAA@SMAA.fx,DLSS5_Feed@Other.fx")
        == "vort_MotionEffects@vort_Motion.fx,DLSS5_Feed@DLSS5_Feed.fx,SMAA@SMAA.fx");
    var cfg = Installers.BuildFeedCfg("# mine\nMODE = 3\ncustom=7\n");
    Check("feed cfg", cfg.StartsWith("# mine\r\nmode=3\r\ncustom=7\r\nenabled=1\r\nhdr=-1\r\n") && cfg.EndsWith("async_home=1\r\n") && !cfg.Contains("mode=2"), Show(cfg));
    var migrated = Installers.BuildFeedCfg("panel_key=0\nlive_panel_key=119\n");
    Check("Feeder keeps a shortcut from the retired panel", Ini.Get(migrated, "", "panel_key") == "119"
        && Ini.Get(migrated, "", "live_panel_key") is null, Show(migrated));
    var kept = Installers.BuildFeedCfg("panel_key=120\nlive_panel_key=119\n");
    Check("Feeder keeps an existing custom shortcut ahead of a legacy key", Ini.Get(kept, "", "panel_key") == "120"
        && Ini.Get(kept, "", "live_panel_key") is null, Show(kept));
}

// ====================================================================== ReShade setup extraction (synthetic)
{
    var dir = Path.Combine(Path.GetTempPath(), "dlss5cr-setup-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var setupName = "ReShade_Setup_Test_" + Guid.NewGuid().ToString("N")[..8] + "_Addon";
    var setup = Path.Combine(dir, setupName + ".exe");
    var payload = RandomNumberGenerator.GetBytes(5000);
    using (var ms = new MemoryStream())
    {
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var w = zip.CreateEntry("ReShade64.dll").Open()) w.Write(payload);
            using (var w = zip.CreateEntry("ReShade32.dll").Open()) w.Write(payload.Take(100).ToArray());
            using (var w = zip.CreateEntry("other.txt").Open()) w.Write(new byte[] { 1 });
        }
        File.WriteAllBytes(setup, RandomNumberGenerator.GetBytes(70000).Concat(ms.ToArray()).ToArray());
    }
    var got = Components.ExtractFromReShadeSetup(setup, "ReShade64.dll");
    Check("setup extract", got is not null && File.ReadAllBytes(got).SequenceEqual(payload), got);
    Check("setup extract skips non-ReShade", got is not null && !File.Exists(Path.Combine(Path.GetDirectoryName(got)!, "other.txt")));
    Check("setup missing entry", Components.ExtractFromReShadeSetup(setup, "ReShade99.dll") is null);
    Check("setup not a setup", Components.ExtractFromReShadeSetup(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "ReShade64.dll") is null);
    if (got is not null) Directory.Delete(Path.GetDirectoryName(got)!, true);
    Directory.Delete(dir, true);
}

// ---------------------------------------------------------------- other-app record for a game that was moved
{
    var tmp = Path.Combine(Path.GetTempPath(), "d5m-moved-" + Guid.NewGuid().ToString("N")[..8]);
    var records = Path.Combine(tmp, "records");
    var game = Path.Combine(tmp, "NewLibrary", "My Game");
    var bin = Path.Combine(game, "Bin");
    Directory.CreateDirectory(bin);
    Directory.CreateDirectory(records);
    File.WriteAllText(Path.Combine(bin, "Game.exe"), "exe");
    File.WriteAllText(Path.Combine(bin, "dxgi.dll"), "added");
    var old = @"C:\OldLibrary\My Game\Bin";
    File.WriteAllText(Path.Combine(records, "steam_1.json"), System.Text.Json.JsonSerializer.Serialize(new
    {
        ExecutablePath = old + @"\Game.exe", InstalledAtUtc = "2026-09-23T01:40:57Z", Mode = "dx12", Multipass = "1",
        Files = new[] { new { TargetPath = old + @"\dxgi.dll", BackupPath = "", WasExisting = false } },
    }));
    var other = Path.Combine(tmp, "NewLibrary", "Other Game");
    Directory.CreateDirectory(other);
    var saved = ForeignInstalls.OtherAppRecordsDir;
    ForeignInstalls.OtherAppRecordsDir = records;
    try
    {
        Check("moved game: record found", Scanner.OtherAppRecordRouteFor(game) == "multipass");
        Check("moved game: other game not matched", Scanner.OtherAppRecordRouteFor(other) is null);
        var found = ForeignInstalls.Find(game);
        Check("moved game: paths rebased", found.Count == 1 && found[0].Problem is null &&
              found[0].Delete.SequenceEqual(new[] { Path.Combine(bin, "dxgi.dll") }, StringComparer.OrdinalIgnoreCase));
        await ForeignInstalls.RemoveAllAsync(game, null, _ => { });
        Check("moved game: removed", !File.Exists(Path.Combine(bin, "dxgi.dll")) && File.Exists(Path.Combine(bin, "Game.exe"))
              && !File.Exists(Path.Combine(records, "steam_1.json")));
    }
    finally { ForeignInstalls.OtherAppRecordsDir = saved; Directory.Delete(tmp, true); }
}

// ---------------------------------------------------------------- a moved game keeps its page choices
{
    var tmp = Path.Combine(Path.GetTempPath(), "d5m-moved-" + Guid.NewGuid().ToString("N")[..8]);
    string Folder(params string[] parts)
    {
        var dir = Path.Combine(new[] { tmp }.Concat(parts).ToArray());
        Directory.CreateDirectory(dir);
        return dir;
    }
    GameEntry Steam(string id, string dir) => new() { Launcher = "Steam", Id = id, Name = "Moved Game™", Dir = dir };
    bool SamePath(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    var none = Array.Empty<GameEntry>();
    var logs = new List<string>();
    // Steam's Move install folder: the game left one library (its folder is gone) for another.
    var oldDir = Path.Combine(tmp, "OldLibrary", "steamapps", "common", "Moved Game");
    var newDir = Folder("NewLibrary", "steamapps", "common", "Moved Game");
    var newExe = Path.Combine(Folder("NewLibrary", "steamapps", "common", "Moved Game", "Bin"), "Game.exe");
    File.WriteAllText(newExe, "exe");
    var kept = Folder("KeptLibrary", "steamapps", "common", "Moved Game");
    var poster = Path.Combine(tmp, "artwork", "custom-1.jpg");
    var moved = Steam("1001", newDir);
    try
    {
        var s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Game.exe"), Api = "DX11", Poster = poster, LoadAddonsEarly = true };
        Check("moved, app open: choices changed", MovedGames.Follow(s, new[] { Steam("1001", oldDir) }, new[] { moved }, logs.Add));
        var o = s.OverrideOf(moved);
        Check("moved, app open: choices kept, under the new folder only", o is { Api: "DX11", LoadAddonsEarly: true } && o.Poster == poster
              && s.Overrides.Count == 1 && s.Overrides.ContainsKey(newDir));
        Check("moved, app open: exe in the new folder", SamePath(o?.Exe, newExe), o?.Exe);
        Check("moved, app open: marked with the game", o is { Launcher: "Steam", Id: "1001", Name: "Moved Game™" });
        Check("moved, app open: logged", logs.Count == 1 && logs[0].Contains("Moved Game™") && logs[0].Contains(oldDir) && logs[0].Contains(newDir), string.Join(" | ", logs));
        Check("moved: nothing more to do on the next read", !MovedGames.Follow(s, new[] { moved }, new[] { moved }, logs.Add) && logs.Count == 1);
        Check("moved without choices: nothing to keep", !MovedGames.Follow(new AppSettings(), new[] { Steam("1001", oldDir) }, new[] { moved }, logs.Add) && logs.Count == 1);
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Old.exe"), Api = "Vulkan", LoadAddonsEarly = true };
        MovedGames.Follow(s, new[] { Steam("1001", oldDir) }, new[] { moved }, logs.Add);
        Check("moved: an exe not in the new folder is dropped, the other choices stay",
              s.OverrideOf(moved) is { Exe: null, Api: "Vulkan", LoadAddonsEarly: true } && s.Overrides.Count == 1);

        // Moved while the app was closed: the choices know their game.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Game.exe"), Api = "DX12", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("moved, app closed: choices changed", MovedGames.Follow(s, none, new[] { moved }, logs.Add));
        o = s.OverrideOf(moved);
        Check("moved, app closed: choices follow the game", o?.Api == "DX12" && SamePath(o.Exe, newExe) && s.Overrides.Count == 1, o?.Exe);

        // Choices saved by an older version know no game: a Steam game is found by its folder's name in another library.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Game.exe"), Api = "DX11" };
        Check("older choices: moved by Steam folder name", MovedGames.Follow(s, none, new[] { moved }, logs.Add));
        o = s.OverrideOf(moved);
        Check("older choices: choices, exe and the game", o is { Api: "DX11", Launcher: "Steam", Id: "1001" } && SamePath(o.Exe, newExe) && s.Overrides.Count == 1);
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11" };
        s.Overrides[newDir] = new GameOverride { Api = "Vulkan" };
        MovedGames.Follow(s, none, new[] { moved }, logs.Add);
        Check("older choices: not onto a game with choices of its own", s.Overrides.Count == 2 && s.Overrides[oldDir].Api == "DX11" && s.OverrideOf(moved)?.Api == "Vulkan");
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11" };
        MovedGames.Follow(s, none, new[] { moved, Steam("1002", kept) }, logs.Add);
        Check("older choices: not when two games have that folder name", s.Overrides.Count == 1 && s.Overrides.ContainsKey(oldDir));
        s = new AppSettings();
        s.Overrides[kept] = new GameOverride { Api = "DX11" };
        MovedGames.Follow(s, none, new[] { moved }, logs.Add);
        Check("older choices: not while the old folder is still there", s.Overrides.Count == 1 && s.Overrides.ContainsKey(kept));
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Old.exe"), Api = "DX11" };
        MovedGames.Follow(s, none, new[] { moved }, logs.Add);
        Check("older choices: not when the picked exe is not in the new folder", s.Overrides.Count == 1 && s.Overrides.ContainsKey(oldDir));
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11" };
        s.Overrides[Path.Combine(tmp, "Older", "steamapps", "common", "Moved Game")] = new GameOverride { Api = "DX12" };
        MovedGames.Follow(s, none, new[] { moved }, logs.Add);
        Check("older choices: not when two old folders had that name", s.Overrides.Count == 2 && s.OverrideOf(moved) is null);
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11" };
        MovedGames.Follow(s, none, new[] { new GameEntry { Launcher = "Folder", Name = "Moved Game", Dir = newDir } }, logs.Add);
        Check("older choices: only onto a Steam game", s.Overrides.Count == 1 && s.Overrides.ContainsKey(oldDir));

        // The old folder is still in the library (here as one of the user's folders), or the game is there twice: no move.
        s = new AppSettings();
        s.Overrides[kept] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("still in the library: no move", !MovedGames.Follow(s, new[] { Steam("1001", kept) },
              new[] { moved, new GameEntry { Launcher = "Folder", Name = "Moved Game", Dir = kept } }, logs.Add) && s.Overrides.Count == 1 && s.Overrides.ContainsKey(kept));
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("the same game twice: no move", !MovedGames.Follow(s, none, new[] { moved, Steam("1001", kept) }, logs.Add) && s.Overrides.ContainsKey(oldDir));

        // A game added by hand or found in the user's own folders is its folder: never marked, never followed.
        var handOld = Path.Combine(tmp, "Hand", "Old");
        var hand = new GameEntry { Launcher = "Manual", Name = "Hand Game", Dir = Folder("Hand", "New") };
        var mine = new GameEntry { Launcher = "Folder", Name = "Folder Game", Dir = Folder("Mine", "Folder Game") };
        s = new AppSettings();
        s.Overrides[handOld] = new GameOverride { Api = "DX11" };
        s.OverrideFor(hand).Api = "DX12";
        s.OverrideFor(mine).Api = "Vulkan";
        Check("hand-added and folder games: never marked", !MovedGames.Followable(hand) && !MovedGames.Followable(mine)
              && s.Overrides.Values.All(v => v.Launcher is null && v.Id is null && v.Name is null));
        Check("hand-added and folder games: never followed", !MovedGames.Follow(s, new[] { new GameEntry { Launcher = "Manual", Name = "Hand Game", Dir = handOld } },
              new[] { hand, mine }, logs.Add) && s.Overrides.Count == 3 && s.Overrides[handOld].Api == "DX11" && s.OverrideOf(hand)?.Api == "DX12");

        // The new folder has choices of its own: they win, the moved ones fill in the rest.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Exe = Path.Combine(oldDir, "Bin", "Game.exe"), Api = "DX11", Poster = poster, LoadAddonsEarly = true,
                                                 Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.Overrides[newDir] = new GameOverride { Api = "Vulkan" };
        Check("moved onto choices: changed", MovedGames.Follow(s, none, new[] { moved }, logs.Add));
        o = s.OverrideOf(moved);
        Check("moved onto choices: those win, the moved ones fill in", s.Overrides.Count == 1 && o is { Api: "Vulkan", LoadAddonsEarly: true, Launcher: "Steam", Id: "1001" }
              && o.Poster == poster && SamePath(o.Exe, newExe));
        // Choices saved under two spellings of the old folder: the one the page used wins, the other fills in.
        s = new AppSettings();
        s.Overrides[oldDir + "\\"] = new GameOverride { Api = "DX12", LoadAddonsEarly = true };
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        MovedGames.Follow(s, none, new[] { moved }, logs.Add);
        Check("moved from two spellings: the page's own wins, the other fills in", s.Overrides.Count == 1 && s.OverrideOf(moved) is { Api: "DX11", LoadAddonsEarly: true });

        // Xbox games have no ID: they are followed by name.
        var xbox = new GameEntry { Launcher = "Xbox", Name = "Xbox Game", Dir = Folder("D2", "XboxGames", "Xbox Game", "Content") };
        var otherXbox = new GameEntry { Launcher = "Xbox", Name = "Other Xbox Game", Dir = Folder("D2", "XboxGames", "Other Xbox Game", "Content") };
        s = new AppSettings();
        s.Overrides[Path.Combine(tmp, "D1", "XboxGames", "Xbox Game", "Content")] = new GameOverride { Api = "DX12", Launcher = "Xbox", Name = "Xbox Game" };
        Check("Xbox: followed by name", MovedGames.Follow(s, none, new[] { otherXbox, xbox }, logs.Add) && s.OverrideOf(xbox)?.Api == "DX12"
              && s.Overrides.Count == 1 && s.OverrideOf(otherXbox) is null);

        // One game in two folders (a stale Steam manifest in a second library, an Xbox folder left on another drive): a copy
        // that leaves the library without moving keeps its choices, and the other copy keeps its own.
        var copy = Folder("CopyLibrary", "steamapps", "common", "Moved Game");
        s = new AppSettings();
        s.Overrides[kept] = new GameOverride { Api = "DX11", Poster = poster, LoadAddonsEarly = true, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.HiddenGames.Add(Library.Normalize(kept));
        Check("hidden copy: keeps its choices, app open", !MovedGames.Follow(s, new[] { Steam("1001", kept), Steam("1001", copy) }, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 1 && s.Overrides.GetValueOrDefault(kept)?.Api == "DX11");
        Check("hidden copy: keeps its choices, at start", !MovedGames.Follow(s, none, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 1 && s.Overrides.GetValueOrDefault(kept) is { Api: "DX11", LoadAddonsEarly: true } && s.OverrideOf(Steam("1001", copy)) is null);
        var xboxCopy = new GameEntry { Launcher = "Xbox", Name = "Xbox Game", Dir = Folder("D3", "XboxGames", "Xbox Game", "Content") };
        s = new AppSettings();
        s.Overrides[xboxCopy.Dir] = new GameOverride { Api = "DX12", Launcher = "Xbox", Name = "Xbox Game" };
        s.HiddenGames.Add(Library.Normalize(xboxCopy.Dir));
        Check("hidden Xbox copy: keeps its choices", !MovedGames.Follow(s, none, new[] { xbox }, logs.Add) && s.Overrides.Count == 1 && s.OverrideOf(xbox) is null);
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.HiddenGames.Add(Library.Normalize(oldDir));
        Check("hidden game that moved: choices follow it", MovedGames.Follow(s, none, new[] { moved }, logs.Add) && s.OverrideOf(moved)?.Api == "DX11" && s.Overrides.Count == 1);
        // A copy uninstalled, or on a drive that is not connected (Steam skips that library): the other copy was in the last
        // read (in this run, or kept from the last one), so it is not where a game moved.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", LoadAddonsEarly = true, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("copy gone: the other copy keeps its own choices", !MovedGames.Follow(s, new[] { Steam("1001", oldDir), Steam("1001", copy) }, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 1 && s.Overrides.GetValueOrDefault(oldDir)?.Api == "DX11" && s.OverrideOf(Steam("1001", copy)) is null);
        // Not in the last read, but its choices are marked with the game: it was in the library as that game before.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", LoadAddonsEarly = true, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.Overrides[copy] = new GameOverride { Poster = poster, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("copy gone: not onto a copy whose choices are marked with the game", !MovedGames.Follow(s, none, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 2 && s.Overrides.GetValueOrDefault(oldDir)?.Api == "DX11" && s.Overrides.GetValueOrDefault(copy) is { Api: null, LoadAddonsEarly: null });
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11" };
        Check("copy gone: older choices not onto a copy that was in the last read", !MovedGames.Follow(s, new[] { Steam("1001", copy) }, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 1 && s.Overrides.ContainsKey(oldDir));
        // A folder the last read found only as one of the user's folders (Steam still copying into it) did not hold the game.
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("moved into a folder read before as one of the user's", MovedGames.Follow(s, new[] { Steam("1001", oldDir), new GameEntry { Launcher = "Folder", Name = "Moved Game", Dir = newDir } },
              new[] { moved }, logs.Add) && s.OverrideOf(moved)?.Api == "DX11" && s.Overrides.Count == 1);
        // Choices a gone copy left behind do not mix with those of the game that moved.
        var older = Path.Combine(tmp, "Older", "steamapps", "common", "Moved Game");
        s = new AppSettings();
        s.Overrides[older] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.Overrides[oldDir] = new GameOverride { Poster = poster, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("moved, app open, beside an older copy's choices: changed", MovedGames.Follow(s, new[] { Steam("1001", oldDir) }, new[] { moved }, logs.Add));
        o = s.OverrideOf(moved);
        Check("moved, app open, beside an older copy's choices: only its own move", o is { Api: null } && o.Poster == poster
              && s.Overrides.Count == 2 && s.Overrides.GetValueOrDefault(older)?.Api == "DX11");
        s = new AppSettings();
        s.Overrides[older] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("moved, app open, with no choices of its own: an older copy's do not take their place",
              !MovedGames.Follow(s, new[] { Steam("1001", oldDir) }, new[] { moved }, logs.Add) && s.Overrides.Count == 1 && s.OverrideOf(moved) is null);
        s = new AppSettings();
        s.Overrides[older] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.Overrides[oldDir] = new GameOverride { Poster = poster, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("moved, app closed, two old folders: which one held it is not known", !MovedGames.Follow(s, none, new[] { moved }, logs.Add)
              && s.Overrides.Count == 2 && s.OverrideOf(moved) is null);

        // The library as last read is kept: at the next start it is the last read, so a copy that was in it is not where a
        // game went, while a game that moved since still takes its choices along.
        MovedGames.KeepLibrary(new[] { Steam("1001", oldDir), Steam("1001", copy), xbox });
        var last = MovedGames.LastLibrary();
        Check("last library: kept for the next start", last.Count == 3 && last[0] is { Launcher: "Steam", Id: "1001", Name: "Moved Game™" } && last[0].Dir == oldDir
              && last[2] is { Launcher: "Xbox", Id: null, Name: "Xbox Game" } && last[2].Dir == xbox.Dir);
        s = new AppSettings();
        s.Overrides[oldDir] = new GameOverride { Api = "DX11", Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        Check("last library: a copy that was in it keeps its own choices", !MovedGames.Follow(s, last, new[] { Steam("1001", copy) }, logs.Add)
              && s.Overrides.Count == 1 && s.Overrides.ContainsKey(oldDir));
        Check("last library: a game that moved since takes its choices along", MovedGames.Follow(s, last.Take(1).ToList(), new[] { moved }, logs.Add)
              && s.OverrideOf(moved)?.Api == "DX11" && s.Overrides.Count == 1);
        File.WriteAllText(AppPaths.LibraryCache, """[null,{"Launcher":"Steam","Id":"1001","Name":null,"Dir":null}]""");
        last = MovedGames.LastLibrary();
        Check("last library: empty entries read without harm", last.Count == 1 && !MovedGames.Follow(new AppSettings(), last, new[] { moved }, logs.Add));
        File.WriteAllText(AppPaths.LibraryCache, """[{"Launcher":""");
        Check("last library: unreadable is empty", MovedGames.LastLibrary().Count == 0);
        File.Delete(AppPaths.LibraryCache);
        Check("last library: none is empty", MovedGames.LastLibrary().Count == 0);

        // Choices saved before games were marked get their game when it is read, under any spelling of its folder.
        var epic = new GameEntry { Launcher = "Epic Games", Id = "test-app-1", Name = "Epic Game", Dir = Folder("Epic", "Epic Game") + "\\" };
        s = new AppSettings();
        s.Overrides[epic.Dir.TrimEnd('\\')] = new GameOverride { Api = "DX11" };
        Check("marked: older choices get their game", MovedGames.Follow(s, none, new[] { epic }, logs.Add)
              && s.OverrideOf(epic) is { Api: "DX11", Launcher: "Epic Games", Id: "test-app-1", Name: "Epic Game" });
        Check("marked: once", !MovedGames.Follow(s, none, new[] { epic }, logs.Add));
        var noId = new GameEntry { Launcher = "Epic Games", Name = "No ID Game", Dir = Folder("Epic", "No ID Game") };
        s.OverrideFor(noId).Api = "DX12";
        Check("marked: not an Epic game without its ID", !MovedGames.Followable(noId) && s.OverrideOf(noId) is { Api: "DX12", Launcher: null });

        // An older version saved some choices under the folder as the launcher gives it (artwork, Change .exe) and the rest as
        // the app writes it (the boxes): they come together when the game is read, those the page showed winning.
        var spelled = new GameEntry { Launcher = "Epic Games", Id = "test-app-2", Name = "Spelled Game", Dir = Folder("Epic", "Spelled Game") + "\\" };
        s = new AppSettings();
        s.Overrides[spelled.Dir.TrimEnd('\\')] = new GameOverride { Exe = Path.Combine(spelled.Dir, "Box.exe"), Api = "Vulkan", LoadAddonsEarly = true };
        s.Overrides[spelled.Dir] = new GameOverride { Exe = Path.Combine(spelled.Dir, "Picked.exe"), Poster = poster };
        Check("two spellings: brought together", MovedGames.Follow(s, none, new[] { spelled }, logs.Add) && s.Overrides.Count == 1 && s.Overrides.ContainsKey(spelled.Dir));
        o = s.OverrideOf(spelled);
        Check("two spellings: the page's own win, the others fill in", o is { Api: "Vulkan", LoadAddonsEarly: true, Launcher: "Epic Games", Id: "test-app-2" }
              && o.Poster == poster && o.Exe == Path.Combine(spelled.Dir, "Picked.exe"));
        Check("two spellings: once", !MovedGames.Follow(s, none, new[] { spelled }, logs.Add));
        var spelledNoId = new GameEntry { Launcher = "Epic Games", Name = "Spelled Game Without ID", Dir = Folder("Epic", "Spelled Game Without ID") + "\\" };
        s = new AppSettings();
        s.Overrides[spelledNoId.Dir.TrimEnd('\\')] = new GameOverride { Api = "DX12" };
        s.Overrides[spelledNoId.Dir] = new GameOverride { Poster = poster };
        Check("two spellings: also for a game that is not followed", MovedGames.Follow(s, none, new[] { spelledNoId }, logs.Add) && s.Overrides.Count == 1
              && s.OverrideOf(spelledNoId) is { Api: "DX12", Launcher: null } && s.OverrideOf(spelledNoId)?.Poster == poster);

        Check("rebase: no exe", MovedGames.RebaseExe(null, oldDir, newDir) is null);
        Check("rebase: inside the old folder, there in the new one", SamePath(MovedGames.RebaseExe(Path.Combine(oldDir, "Bin", "Game.exe"), oldDir + "\\", newDir), newExe));
        Check("rebase: inside the old folder, not in the new one", MovedGames.RebaseExe(Path.Combine(oldDir, "Bin", "Old.exe"), oldDir, newDir) is null);
        Check("rebase: elsewhere and there", MovedGames.RebaseExe(newExe, oldDir, kept) == newExe);
        Check("rebase: elsewhere and gone", MovedGames.RebaseExe(Path.Combine(tmp, "Elsewhere", "Game.exe"), oldDir, newDir) is null);
        Check("rebase: not a path", MovedGames.RebaseExe("Game\0.exe", oldDir, newDir) is null);

        // Settings: the game is saved with its choices; read back, lookups ignore case.
        s = new AppSettings();
        s.Overrides[newDir] = new GameOverride { Exe = newExe, Api = "DX11", Poster = poster, LoadAddonsEarly = true, Launcher = "Steam", Id = "1001", Name = "Moved Game™" };
        s.Save();
        var read = AppSettings.Load();
        o = read.OverrideOf(moved);
        Check("settings: the game is saved with its choices", o is { Api: "DX11", LoadAddonsEarly: true, Launcher: "Steam", Id: "1001", Name: "Moved Game™" }
              && o.Exe == newExe && o.Poster == poster);
        Check("settings: lookups ignore case after reading", read.Overrides.ContainsKey(newDir.ToUpperInvariant()) && read.OverrideOf(Steam("1001", newDir.ToLowerInvariant())) == o);
        File.WriteAllText(AppPaths.SettingsFile, """
            {"Overrides":{"C:\\Games\\Case Game":{"Api":"DX11"},
                          "c:\\games\\case game":{"Exe":"C:\\Games\\Case Game\\Game.exe","Api":"Vulkan","LoadAddonsEarly":true},
                          "C:\\Games\\Nothing":null}}
            """);
        read = AppSettings.Load();
        Check("settings: keys that differ only in case are merged, the first one's choices win", read.Overrides.Count == 1
              && read.OverrideOf(new GameEntry { Dir = @"C:\GAMES\CASE GAME" }) is { Api: "DX11", Exe: @"C:\Games\Case Game\Game.exe", LoadAddonsEarly: true });
        File.WriteAllText(AppPaths.SettingsFile, """
            {"ExtraFolders":[],"ManualExes":[],"HiddenGames":[],"RuntimeFolder":"","OptiScalerMenuKey":"0x2D",
             "Overrides":{"C:\\Games\\Old Game":{"Exe":null,"Api":"DX12","Poster":null,"LoadAddonsEarly":true}}}
            """);
        read = AppSettings.Load();
        Check("settings: a file from an older version reads", read.OverrideOf(new GameEntry { Dir = @"C:\Games\Old Game" })
              is { Api: "DX12", LoadAddonsEarly: true, Launcher: null, Id: null, Name: null });

        // Launchers report folders differently (Epic with a trailing \, GOG as written): choices are found under any spelling.
        s = new AppSettings();
        s.Overrides[newDir + "\\"] = new GameOverride { Api = "DX11" };
        s.Overrides[kept.Replace('\\', '/')] = new GameOverride { Api = "Vulkan" };
        Check("lookup: a folder saved with a trailing \\", s.OverrideOf(moved)?.Api == "DX11");
        Check("lookup: a folder saved with forward slashes", s.OverrideOf(new GameEntry { Dir = kept })?.Api == "Vulkan");
        s = new AppSettings();
        s.Overrides[newDir] = new GameOverride { Api = "DX11" };
        Check("lookup: a folder read with a trailing \\ or forward slashes", s.OverrideOf(new GameEntry { Dir = newDir + "\\" })?.Api == "DX11"
              && s.OverrideOf(new GameEntry { Dir = newDir.Replace('\\', '/') + "/" })?.Api == "DX11");
        Check("lookup: choices made there land in the same place", s.OverrideFor(Steam("1001", newDir + "\\")).Api == "DX11" && s.Overrides.Count == 1);
    }
    finally
    {
        try { File.Delete(AppPaths.SettingsFile); } catch { }
        try { File.Delete(AppPaths.LibraryCache); } catch { }
        Directory.Delete(tmp, true);
    }
}

// ---------------------------------------------------------------- ReShade that no app recorded: moved aside, never deleted
{
    var realReShade = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\src\DLSS5Master\payload\reshade\ReShade64.dll"));
    if (File.Exists(realReShade))
    {
        var tmp = Path.Combine(Path.GetTempPath(), "d5m-unrec-" + Guid.NewGuid().ToString("N")[..8]);
        var bin = Path.Combine(tmp, "Bin");
        Directory.CreateDirectory(Path.Combine(bin, "reshade-shaders", "Shaders"));
        File.WriteAllText(Path.Combine(bin, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(bin, "game-own.dll"), "keep");
        File.Copy(realReShade, Path.Combine(bin, "dxgi.dll"));
        File.WriteAllText(Path.Combine(bin, "ReShade.ini"), "x");
        File.WriteAllText(Path.Combine(bin, "renodx-dlss.addon64"), "x");
        File.WriteAllText(Path.Combine(bin, "reshade-shaders", "Shaders", "a.fx"), "x");
        var items = ForeignInstalls.UnrecordedReShadeFiles(bin, "dxgi.dll");
        Check("unrecorded: lists ReShade files only", items.Count == 4 && !items.Any(i => i.EndsWith("game-own.dll")), string.Join(",", items.Select(Path.GetFileName)));
        var dest = await ForeignInstalls.MoveAsideUnrecordedReShadeAsync(tmp, Path.Combine(bin, "Game.exe"), "dxgi.dll", _ => { });
        Check("unrecorded: moved out of the game", !File.Exists(Path.Combine(bin, "dxgi.dll")) && !Directory.Exists(Path.Combine(bin, "reshade-shaders"))
              && File.Exists(Path.Combine(bin, "game-own.dll")) && File.Exists(Path.Combine(bin, "Game.exe")));
        Check("unrecorded: kept in backup", File.Exists(Path.Combine(dest, "Bin", "dxgi.dll")) && File.Exists(Path.Combine(dest, "Bin", "reshade-shaders", "Shaders", "a.fx"))
              && File.Exists(Path.Combine(dest, "README.txt")));
        File.WriteAllText(Path.Combine(bin, "dxgi.dll"), "not reshade");
        Check("unrecorded: non-ReShade dxgi ignored", ForeignInstalls.UnrecordedReShadeFiles(bin, "dxgi.dll").Count == 0);

        var protectedGame = Directory.CreateDirectory(Path.Combine(tmp, "neuralmaster")).FullName;
        var reference = Directory.CreateDirectory(Path.Combine(tmp, "reference")).FullName;
        var protectedExe = Path.Combine(protectedGame, "D5M-ReShadeGuard-Fixture.exe");
        var siblingExe = Path.Combine(protectedGame, "D5M-ReShadeGuard-Sibling.exe");
        var hook = Path.Combine(protectedGame, "dxgi.dll");
        var observer = Path.Combine(protectedGame, "IndependentObserver.addon64");
        var addon = Path.Combine(protectedGame, "NeuralMaster-test.addon64");
        var referenceAddon = Path.Combine(reference, Path.GetFileName(addon));
        var referenceHost = Path.Combine(reference, "ReShade64.dll");
        File.WriteAllText(protectedExe, "synthetic game executable");
        File.WriteAllText(siblingExe, "second synthetic executable sharing the same hook");
        File.WriteAllText(observer, "independent observer");
        File.WriteAllText(addon, "synthetic NeuralMaster add-on");
        File.WriteAllText(Path.Combine(protectedGame, "ReShade.ini"), "[GENERAL]\n");
        File.Copy(addon, referenceAddon);
        File.Copy(realReShade, hook);
        File.Copy(realReShade, referenceHost);
        var snapshots = new NeuralMasterSnapshots();
        snapshots.ImportBuild(protectedGame, protectedExe, referenceAddon, referenceHost, "ReShade cleanup fixture");
        snapshots.Uninstall(protectedGame, protectedExe);
        var saved = snapshots.Inspect(protectedGame, protectedExe);
        Check("unrecorded: NeuralMaster's saved host is verified and its backup is ready to restore",
            saved is { CanRestore: true, BackupLocation: not null } && saved.VerifiedHostPaths.SequenceEqual(["dxgi.dll"])
            && Pe.VersionMentions(hook, "ReShade") && Journal.ReadManifest(protectedGame) is null);

        string[] Hashes(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(folder, file) + " " + Components.Sha256(file)).ToArray();
        var beforeGame = Hashes(protectedGame);
        var beforeBackup = Hashes(saved.BackupLocation!);
        foreach (var exe in new[] { protectedExe, siblingExe })
        {
            string? refusal = null;
            try { await ForeignInstalls.MoveAsideUnrecordedReShadeAsync(protectedGame, exe, "dxgi.dll", _ => { }); }
            catch (InstallException ex) { refusal = ex.Message; }
            Check("unrecorded: matching NeuralMaster host is protected for " + Path.GetFileName(exe),
                refusal?.Contains("verified NeuralMaster ReShade host", StringComparison.OrdinalIgnoreCase) == true,
                refusal ?? "cleanup accepted a saved host");
        }
        Check("unrecorded: refusal preserves the ReShade hook, observer, settings and NeuralMaster backup",
            beforeGame.SequenceEqual(Hashes(protectedGame)) && beforeBackup.SequenceEqual(Hashes(saved.BackupLocation!)));

        // Change the inert test file's checksum without changing the version metadata used to recognize ReShade.
        using (var variant = File.Open(hook, FileMode.Append)) variant.WriteByte(0xA5);
        var variantHash = Components.Sha256(hook);
        var otherDest = await ForeignInstalls.MoveAsideUnrecordedReShadeAsync(protectedGame, protectedExe, "dxgi.dll", _ => { });
        Check("unrecorded: a different ReShade hook can be parked without changing the NeuralMaster backup",
            !File.Exists(hook) && Components.Sha256(Path.Combine(otherDest, "dxgi.dll")) == variantHash
            && beforeBackup.SequenceEqual(Hashes(saved.BackupLocation!))
            && snapshots.Inspect(protectedGame, protectedExe).CanRestore);
        Directory.Delete(tmp, true);
    }
    else Check("unrecorded: payload ReShade64.dll present for test", false, realReShade);
}

// ---------------------------------------------------------------- community: game keys and GPU families
{
    Check("community key: steam id", Community.GameKey(new GameEntry { Launcher = "Steam", Id = "3751260", Name = "The Blood of Dawnwalker" }) == "steam:3751260");
    Check("community key: non-steam name", Community.GameKey(new GameEntry { Launcher = "Epic Games", Id = "abc", Name = "Gothic 1 Remake!" }) == "name:gothic1remake");
    Check("community key: steam without numeric id", Community.GameKey(new GameEntry { Launcher = "Steam", Id = "x1", Name = "Odd Game" }) == "name:oddgame");
    Check("community key: empty name", Community.GameKey(new GameEntry { Launcher = "Manual", Name = "***" }) == "name:unknown");
    Check("community key: long name capped", Community.GameKey(new GameEntry { Launcher = "Manual", Name = new string('a', 90) }).Length == "name:".Length + 60);
    Check("gpu family: RTX 4090", Community.GpuFamily("NVIDIA GeForce RTX 4090") == "RTX 40");
    Check("gpu family: RTX 5070 Ti", Community.GpuFamily("NVIDIA GeForce RTX 5070 Ti") == "RTX 50");
    Check("gpu family: RTX PRO 6000", Community.GpuFamily("NVIDIA RTX PRO 6000 Blackwell") == "RTX 60" || Community.GpuFamily("NVIDIA RTX PRO 6000 Blackwell") == "NVIDIA");
    Check("gpu family: GTX", Community.GpuFamily("NVIDIA GeForce GTX 1080 Ti") == "GTX");
    Check("gpu family: AMD", Community.GpuFamily("AMD Radeon RX 7900 XTX") == "AMD");
    Check("gpu family: unknown", Community.GpuFamily(null) == "Other");
    var id1 = Community.InstallId; var id2 = Community.InstallId;
    Check("install id: 32 hex, stable", id1.Length == 32 && id1.All(Uri.IsHexDigit) && id1 == id2);
}

// ---------------------------------------------------------------- community: the PC a report ran on, and every report on a game's page
{
    Check("cpu: AMD core count dropped", PcSpecs.CleanCpu("AMD Ryzen 7 7800X3D 8-Core Processor           ") == "AMD Ryzen 7 7800X3D", PcSpecs.CleanCpu("AMD Ryzen 7 7800X3D 8-Core Processor           "));
    Check("cpu: Intel trademarks and clock dropped", PcSpecs.CleanCpu("Intel(R) Core(TM) i7-8700K CPU @ 3.70GHz") == "Intel Core i7-8700K", PcSpecs.CleanCpu("Intel(R) Core(TM) i7-8700K CPU @ 3.70GHz"));
    Check("cpu: Intel 13th gen", PcSpecs.CleanCpu("13th Gen Intel(R) Core(TM) i7-13700K") == "13th Gen Intel Core i7-13700K");
    Check("cpu: Core Ultra", PcSpecs.CleanCpu("Intel(R) Core(TM) Ultra 9 285K") == "Intel Core Ultra 9 285K");
    Check("cpu: built-in Radeon dropped", PcSpecs.CleanCpu("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics") == "AMD Ryzen 7 7840HS", PcSpecs.CleanCpu("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics"));
    Check("cpu: with Radeon Graphics dropped", PcSpecs.CleanCpu("AMD Ryzen 5 5600G with Radeon Graphics") == "AMD Ryzen 5 5600G");
    Check("cpu: unknown", PcSpecs.CleanCpu(null) == "" && PcSpecs.CleanCpu("   ") == "");
    Check("cpu: capped at 64", PcSpecs.CleanCpu(new string('x', 90)).Length == 64);
    Check("nvidia driver: 581.57", Gpu.NvidiaDriver("32.0.15.8157") == "581.57", Gpu.NvidiaDriver("32.0.15.8157"));
    Check("nvidia driver: 536.23", Gpu.NvidiaDriver("31.0.15.3623") == "536.23", Gpu.NvidiaDriver("31.0.15.3623"));
    Check("nvidia driver: 456.71", Gpu.NvidiaDriver("27.21.14.5671") == "456.71", Gpu.NvidiaDriver("27.21.14.5671"));
    Check("nvidia driver: odd values kept", Gpu.NvidiaDriver("garbage") == "garbage" && Gpu.NvidiaDriver("1.2.3") == "1.2.3" && Gpu.NvidiaDriver("32.0.15.81570") == "32.0.15.81570");
    Check("windows: 11 with release", PcSpecs.WindowsLabel(26100, "24H2") == "Windows 11 24H2 (26100)", PcSpecs.WindowsLabel(26100, "24H2"));
    Check("windows: 10", PcSpecs.WindowsLabel(19045, "22H2") == "Windows 10 22H2 (19045)");
    Check("windows: odd release left out", PcSpecs.WindowsLabel(22631, "x y") == "Windows 11 (22631)" && PcSpecs.WindowsLabel(22631, null) == "Windows 11 (22631)"
        && PcSpecs.WindowsLabel(26300, "Losers") == "Windows 11 (26300)");
    Check("windows: release before 20H2", PcSpecs.WindowsLabel(18363, "1909") == "Windows 10 1909 (18363)");
    Check("windows: unknown", PcSpecs.WindowsLabel(0, "24H2") == "");
    Check("gpu family: known ones only", Community.IsKnownFamily("RTX 40") && Community.IsKnownFamily("GTX") && Community.IsKnownFamily("AMD")
        && !Community.IsKnownFamily("Other") && !Community.IsKnownFamily("visit scam.example") && !Community.IsKnownFamily(""));
    Check("gpu: adapters present now, each with its driver", Gpu.Names.Count > 0 && Gpu.Names.All(n => n.Length > 0) && Gpu.Names.Distinct().Count() == Gpu.Names.Count,
        string.Join(" | ", Gpu.Names.Select(n => n + " " + Gpu.DriverFor(n))));
    Check("specs line: full", Community.SpecsLine("NVIDIA GeForce RTX 4070", "581.57", "AMD Ryzen 7 7800X3D", 32, "Windows 11 24H2 (26100)")
        == "NVIDIA GeForce RTX 4070 · driver 581.57 · AMD Ryzen 7 7800X3D · 32 GB RAM · Windows 11 24H2 (26100)");
    Check("specs line: unknowns left out", Community.SpecsLine("NVIDIA GeForce RTX 4070", "", "", 0, "") == "NVIDIA GeForce RTX 4070");
    Check("versions line: known add-ons only", Community.VersionsLine("0.9.8", new Dictionary<string, string> { ["renodx-dlss5"] = "10.8.0", ["mfgunlock"] = "1.7.0", ["made-up"] = "1.0", ["optiscaler"] = "0.9.81" })
        == "DLSS 5 Master 0.9.8 · RenoDX DLSS5 add-on 10.8.0 · MFG unlock (MFGAdaUnlock) 1.7.0 · OptiScaler 0.9.81",
        Community.VersionsLine("0.9.8", new Dictionary<string, string> { ["renodx-dlss5"] = "10.8.0", ["mfgunlock"] = "1.7.0", ["made-up"] = "1.0", ["optiscaler"] = "0.9.81" }));
    Check("versions line: text that is not a version is not shown", Community.VersionsLine("free text", new Dictionary<string, string> { ["renodx-dlss5"] = "<b>hello</b>" }) == "");

    // This PC's own values must pass the community server's checks (community/src/worker.js), or they would be stored empty.
    var cpu = PcSpecs.Cpu; var os = PcSpecs.Windows; var driver = Gpu.DriverFor(Community.LocalGpu);
    Check("this pc: processor fits the server", cpu.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(cpu, @"^[A-Za-z0-9 ()@.,+_/-]{1,64}$"), cpu);
    Check("this pc: Windows fits the server", System.Text.RegularExpressions.Regex.IsMatch(os, @"^Windows 1[01]( [0-9A-Za-z]{2,8})? \(\d{4,6}\)$"), os);
    Check("this pc: driver fits the server", driver.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(driver, @"^\d{1,5}(\.\d{1,6}){1,3}$"), driver);
    Check("this pc: memory", PcSpecs.RamGb is > 0 and <= 4096, PcSpecs.RamGb.ToString());
    Check("this pc: app version fits the server", System.Text.RegularExpressions.Regex.IsMatch(Updates.CurrentAppVersion.ToString(), @"^\d{1,3}(\.\d{1,5}){1,3}$"), Updates.CurrentAppVersion.ToString());

    var page = Community.ParseSummary("steam:1", """
        {"key":"steam:1","total":3,"counts":{"works":1,"partly":0,"broken":2},
         "byRoute":[{"route":"native","mfg":1,"gpu_family":"RTX 40","works":0,"partly":0,"broken":1}],
         "reports":[
           {"id":7,"rating":"broken","route":"native","mfg":true,"api":"dx12","gpu":"NVIDIA GeForce RTX 4070","gpu_family":"RTX 40","driver":"581.57",
            "cpu":"AMD Ryzen 7 7800X3D","ram_gb":32,"os":"Windows 11 24H2 (26100)","versions":{"renodx-dlss5":"10.8.0"},"app_version":"0.9.8",
            "note":"","hidden":false,"updated_at":1793404800000,"nickname":null,"is_dev":false},
           {"id":6,"rating":"broken","route":"feeder","mfg":false,"api":"","gpu":"","gpu_family":"RTX 30","driver":"","cpu":"","ram_gb":16,"os":"",
            "versions":{},"app_version":"0.9.5","note":"","hidden":true,"updated_at":1793304800000,"nickname":null,"is_dev":false}],
         "notes":[],"mine":{"id":6,"rating":"broken","route":"feeder","mfg":0,"note":"","hidden":1,"updated_at":1793304800000}}
        """);
    Check("page: every report", page.AllReports && page.Reports.Count == 2 && page.Reports[0].Id == 7 && page.Reports[1].Hidden);
    var first = page.Reports[0];
    Check("page: a report's PC", first.Cpu == "AMD Ryzen 7 7800X3D" && first.RamGb == 32 && first.Driver == "581.57" && first.Os == "Windows 11 24H2 (26100)"
        && first.Mfg && first.Api == "dx12" && first.Versions.GetValueOrDefault("renodx-dlss5") == "10.8.0", first.ToString());
    Check("page: own report", page.Mine is { Id: 6, Hidden: true });
    var older = Community.ParseSummary("steam:1", """
        {"key":"steam:1","total":1,"counts":{"works":0,"partly":0,"broken":1},
         "byRoute":[{"route":"native","mfg":1,"gpu_family":"RTX 40","works":0,"partly":0,"broken":1}],
         "notes":[{"id":3,"rating":"broken","route":"native","mfg":true,"gpu":"NVIDIA GeForce RTX 4070","gpu_family":"RTX 40","versions":{},
                   "app_version":"0.9.7","note":"Blocked by the anti-cheat","updated_at":1793404800000,"nickname":null,"is_dev":false}],"mine":null}
        """);
    Check("page: a server before 0.9.8 sends only notes", !older.AllReports && older.Reports.Count == 1 && older.Reports[0].Note == "Blocked by the anti-cheat"
        && older.Reports[0].Cpu == "" && older.Reports[0].RamGb == 0 && older.Combos[0].Mfg && older.Mine is null);
    // More reports than the server lists: a note older than the newest ones still shows, after them and before hidden ones.
    var busy = Community.ParseSummary("steam:1", """
        {"key":"steam:1","total":120,"counts":{"works":100,"partly":10,"broken":10},"byRoute":[],
         "reports":[
           {"id":9,"rating":"works","route":"native","mfg":false,"api":"dx12","gpu":"NVIDIA GeForce RTX 4080","gpu_family":"RTX 40","driver":"","cpu":"","ram_gb":0,"os":"",
            "versions":{},"app_version":"0.9.8","note":"","hidden":false,"updated_at":1793404800000,"nickname":null,"is_dev":false},
           {"id":8,"rating":"broken","route":"native","mfg":false,"api":"","gpu":"","gpu_family":"RTX 40","driver":"","cpu":"","ram_gb":0,"os":"",
            "versions":{},"app_version":"","note":"","hidden":true,"updated_at":1793504800000,"nickname":null,"is_dev":false}],
         "notes":[
           {"id":9,"rating":"works","route":"native","mfg":false,"gpu":"NVIDIA GeForce RTX 4080","gpu_family":"RTX 40","versions":{},"app_version":"0.9.8",
            "note":"","updated_at":1793404800000,"nickname":null,"is_dev":false},
           {"id":2,"rating":"partly","route":"feeder","mfg":false,"gpu":"NVIDIA GeForce RTX 3070","gpu_family":"RTX 30","versions":{},"app_version":"0.9.2",
            "note":"An older note","updated_at":1790000000000,"nickname":"Someone","is_dev":false}],
         "mine":null}
        """);
    Check("page: older notes kept", busy.Reports.Select(x => x.Id).SequenceEqual(new long[] { 9, 2, 8 }), string.Join(",", busy.Reports.Select(x => x.Id)));
}

// ---------------------------------------------------------------- add-on updates the app now includes are dropped
{
    var mfg = Updates.Sources.First(s => s.Id == "mfgunlock");
    var feeder = Updates.Sources.First(s => s.Id == "feeder");
    var state = new UpdateState();
    state.Active["mfgunlock"] = new ActiveUpdate { Version = "old", Published = mfg.BundledDate.AddDays(-3) };   // older than built-in
    state.Active["feeder"] = new ActiveUpdate { Version = "same", Published = feeder.BundledDate };          // the built-in release
    state.Active["renodx-dlss"] = new ActiveUpdate { Version = "newer", Published = DateTime.UtcNow.AddYears(5) };
    var gone = Updates.Superseded(state);
    Check("superseded: older and same dropped, newer kept", gone.Count == 2 && gone.Contains("mfgunlock") && gone.Contains("feeder") && !gone.Contains("renodx-dlss"),
          string.Join(",", gone));
    Check("tests use their own data folder", AppPaths.Root == testData);

    // Downloaded app installers: this version's and older ones go, a newer one waiting to be installed stays.
    var updates = Path.Combine(AppPaths.Root, "app-update");
    Directory.CreateDirectory(updates);
    var older = new Version(Updates.CurrentAppVersion.Major, Updates.CurrentAppVersion.Minor, Math.Max(Updates.CurrentAppVersion.Build - 1, 0));
    var names = new[] { $"DLSS5Master-Setup-{older}.exe", $"DLSS5Master-Setup-{Updates.CurrentAppVersion}.exe", $"DLSS5Master-Setup-{older}.exe.part",
                        "DLSS5Master-Setup-99.0.0.exe", "DLSS5Master-Setup-notes.txt" };
    foreach (var n in names) File.WriteAllText(Path.Combine(updates, n), "x");
    Updates.DropInstalledAppUpdates();
    var left = Directory.GetFiles(updates).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Check("app installers of this version or older are deleted", !left.Contains(names[0]) && !left.Contains(names[1]) && !left.Contains(names[2]), string.Join(",", left));
    Check("a newer app installer and other files stay", left.Contains("DLSS5Master-Setup-99.0.0.exe") && left.Contains("DLSS5Master-Setup-notes.txt"), string.Join(",", left));
}

// ---------------------------------------------------------------- overlay folder: strays, held files, ReShade.ini
{
    var tmp = Path.Combine(Path.GetTempPath(), "d5m-overlay-" + Guid.NewGuid().ToString("N")[..8]);
    var folder = Path.Combine(tmp, "overlay");
    var outside = Path.Combine(tmp, "elsewhere");
    Directory.CreateDirectory(Path.Combine(folder, "sub"));
    Directory.CreateDirectory(outside);
    string In(string rel) => Path.Combine(folder, rel);
    var own = new[] { "dlss5-overlay.exe", "dxgi.dll", "renodx-dlss5.addon64", @"sub\own.dll" };
    var strays = new[] { "d3d11.dll", "other.addon64", "loader.asi", "tool.exe", @"sub\planted.dll" };
    var data = new[] { "ReShade.ini", "dlss5-overlay.log", @"sub\notes.txt" };
    foreach (var f in own.Concat(strays).Concat(data)) File.WriteAllText(In(f), f);
    File.WriteAllText(Path.Combine(outside, "outside.dll"), "x");
    // A link inside the folder to a folder elsewhere (a junction needs no administrator rights).
    using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{In("link")}\" \"{outside}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
        mk!.WaitForExit();
    var removed = Overlay.RemoveStrays(folder, own.Select(In));
    Check("overlay strays: other program files removed", strays.All(s => !File.Exists(In(s))) && removed.Count == strays.Length + 1, string.Join(",", removed));
    Check("overlay strays: own files and data stay", own.Concat(data).All(f => File.Exists(In(f))));
    Check("overlay strays: link removed, what it points to kept", !Directory.Exists(In("link")) && File.Exists(Path.Combine(outside, "outside.dll")));
    File.WriteAllText(In("locked.dll"), "x");
    using (new FileStream(In("locked.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Throws<InvalidOperationException>("overlay strays: one that cannot be removed stops the start", () => Overlay.RemoveStrays(folder, own.Select(In)));
    File.Delete(In("locked.dll"));

    // Held files: nothing can change, replace or delete them; checked against the source when asked to.
    var src = Path.Combine(tmp, "src");
    Directory.CreateDirectory(src);
    File.WriteAllText(Path.Combine(src, "a.dll"), "alpha");
    File.WriteAllText(Path.Combine(src, "b.dll"), "bravo");
    File.WriteAllText(Path.Combine(src, "c.ini"), "charlie");
    File.WriteAllText(In("a.dll"), "alpha");
    File.WriteAllText(In("b.dll"), "bravX");   // swapped
    File.WriteAllText(In("c.ini"), "charliX");
    OverlayFile From(string name, bool hold = true) => new(In(name), () => File.OpenRead(Path.Combine(src, name)), hold);
    var held = Overlay.HoldFiles(new[] { From("a.dll"), From("b.dll") }, verify: false);
    bool Blocked(Action a) { try { a(); return false; } catch (IOException) { return true; } }
    Check("overlay held: cannot be written", Blocked(() => File.WriteAllText(In("a.dll"), "evil")));
    Check("overlay held: cannot be deleted or replaced", Blocked(() => File.Delete(In("a.dll"))) && Blocked(() => File.Move(In("a.dll"), In("moved.dll"))));
    Check("overlay held: still readable", File.ReadAllText(In("a.dll")) == "alpha");
    Check("overlay held, not checked: content as found", File.ReadAllText(In("b.dll")) == "bravX");
    foreach (var h in held) h.Dispose();
    Check("overlay released: writable again", !Blocked(() => File.WriteAllText(In("a.dll"), "alpha")));
    held = Overlay.HoldFiles(new[] { From("a.dll"), From("b.dll"), From("c.ini", hold: false) }, verify: true);
    Check("overlay checked: a swapped file is copied again", File.ReadAllText(In("b.dll")) == "bravo" && File.ReadAllText(In("a.dll")) == "alpha");
    Check("overlay checked: settings file copied again but not held", File.ReadAllText(In("c.ini")) == "charlie" && held.Count == 2 &&
          !Blocked(() => File.WriteAllText(In("c.ini"), "charlie")));
    Check("overlay checked: held afterwards", Blocked(() => File.WriteAllText(In("b.dll"), "evil")));
    foreach (var h in held) h.Dispose();
    File.Delete(Path.Combine(src, "b.dll"));
    Throws<FileNotFoundException>("overlay checked: a missing source stops the start", () => Overlay.HoldFiles(new[] { From("a.dll"), From("b.dll") }, verify: true));
    Check("overlay checked: nothing stays held after a failure", !Blocked(() => File.WriteAllText(In("a.dll"), "alpha")));

    // ReShade.ini: add-ons from the overlay folder only, no program after a screenshot, the neural pass settings.
    var planted = "[ADDON]\nAddonPath=C:\\Elsewhere\n\n[SCREENSHOT]\nPostSaveCommand=C:\\Elsewhere\\run.exe\n";
    var ini = Overlay.SettingsText(planted, new AppSettings { OverlayStyle = 1, OverlayStrength = 80, OverlayPasses = 2 }, folder);
    Check("overlay ini: add-ons from its folder only", Ini.Get(ini, "ADDON", "AddonPath") == folder, Show(ini));
    Check("overlay ini: no program after a screenshot", Ini.Get(ini, "SCREENSHOT", "PostSaveCommand") == "", Show(ini));
    Check("overlay ini: neural pass settings", Ini.Get(ini, "RenoDX.DLSS5", "NRStyle") == "1" && Ini.Get(ini, "RenoDX.DLSS5", "NRIntensity") == "0.8" &&
          Ini.Get(ini, "RenoDX.DLSS5", "NRPasses") == "2" && Ini.Get(ini, "RenoDX.DLSS5", "EnableHooks") == "2");
    Directory.Delete(tmp, true);

    // Exclusive fullscreen in the helper's log: now, earlier (until the window is drawn again), or not at all.
    Directory.CreateDirectory(Overlay.Folder);
    const string drawn = "10:00:05.000  DLSS 5 on, 60 captured fps, 60 shown fps, 1280x720, GPU 4.0 ms a frame\n";
    const string on = "10:00:06.000  exclusive fullscreen: the window holds the screen for itself, which hides every overlay\n";
    const string off = "10:00:09.000  exclusive fullscreen ended: drawing again\n";
    File.WriteAllText(Overlay.LogFile, drawn);
    Check("overlay fullscreen: none", Overlay.ExclusiveFullscreen() == Overlay.FullscreenState.None);
    File.WriteAllText(Overlay.LogFile, drawn + on);
    Check("overlay fullscreen: now", Overlay.ExclusiveFullscreen() == Overlay.FullscreenState.Now);
    File.WriteAllText(Overlay.LogFile, drawn + on + off);
    Check("overlay fullscreen: was, kept after switching away", Overlay.ExclusiveFullscreen() == Overlay.FullscreenState.Was);
    File.WriteAllText(Overlay.LogFile, drawn + on + off + drawn);
    Check("overlay fullscreen: drawn again clears it", Overlay.ExclusiveFullscreen() == Overlay.FullscreenState.None);
    // Alone in the Dark, 30 Oct: in and out of exclusive fullscreen, readings without frames in between.
    const string empty = "09:38:14.951  DLSS 5 on, 0 captured fps, 1 shown fps, 2572x1446, GPU 3.3 ms a frame + 0.5 ms per in-between frame\n";
    File.WriteAllText(Overlay.LogFile, on + off + on + off + empty + on + off);
    Check("overlay fullscreen: readings without frames do not clear it", Overlay.ExclusiveFullscreen() == Overlay.FullscreenState.Was);
}

// ====================================================================== Set up several games: the plan
{
    var exeDir = @"C:\games\Plan\bin";
    var ctx = new BulkContext(NeuralRuntime: true, DlssRuntime: true, ReShade64: true, ReShade32: true, NrCopy: null, SavedMenuKey: "0x24");
    var nr = Components.OptiBuilds[0];
    GameScan PlanScan(int bits = 64, RenderApi api = RenderApi.DX12, bool dlss = true, bool fg = false, string? antiCheat = null, Manifest? manifest = null)
    {
        var exe = new ExeInfo(Path.Combine(exeDir, "Plan.exe"), @"bin\Plan.exe", bits, api, 1 << 20, 0);
        var scan = new GameScan { Dir = @"C:\games\Plan", Primary = exe, AntiCheatName = antiCheat, Manifest = manifest };
        scan.Executables.Add(exe);
        if (dlss) scan.Upscalers.Add(new UpscalerFile(Path.Combine(exeDir, "nvngx_dlss.dll"), @"bin\nvngx_dlss.dll", "nvngx_dlss.dll", UpscalerKind.DlssSR, "310.4.0", 64));
        if (fg) scan.Upscalers.Add(new UpscalerFile(Path.Combine(exeDir, "nvngx_dlssg.dll"), @"bin\nvngx_dlssg.dll", "nvngx_dlssg.dll", UpscalerKind.DlssFG, "310.4.0", 64));
        return scan;
    }
    BulkGame PlanGame(GameScan? scan, string? api = null, string? nrAddon = null, bool nrInGame = false, string? menuKey = null,
                      bool runtimeHere = false, bool nrSetup = false, bool afterUs = false, LoaderFile? loader = null) => new()
    {
        Entry = new GameEntry { Launcher = "Steam", Name = "Plan", Dir = @"C:\games\Plan" }, Scan = scan,
        Choices = api is null ? null : new GameOverride { Api = api }, NrAddon = nrAddon, NrInGame = nrInGame,
        OptiMenuKey = menuKey, NeuralRuntimeHere = runtimeHere, NrSetup = nrSetup, NrSetupAfterUs = afterUs,
        Loaders = loader is null ? Array.Empty<LoaderFile>() : new[] { loader },
    };
    BulkRow P(BulkGame g, Route route, bool mfg = true, bool again = false, BulkContext? c = null) =>
        BulkSetup.Plan(g, new BulkOptions(route, nr, mfg, again), c ?? ctx);

    Check("several games: the routes offered include GITC Uplift and MFG unlock only",
        BulkSetup.Routes.SequenceEqual(new[] { Route.Native, Route.Multipass, Route.Feeder, Route.Uplift,
            Route.OptiScaler, Route.NrAddon, Route.MfgOnly }));
    var mfgContext = ctx with { NeuralRuntime = false, DlssRuntime = false };
    var mfgRow = P(PlanGame(PlanScan(dlss: false, fg: true), nrAddon: "independent"), Route.MfgOnly, mfg: false, c: mfgContext);
    Check("several games: MFG-only forces unlock on without neural runtime or removing independent NR",
        mfgRow.Request is { Route: Route.MfgOnly, MfgUnlock: true } && mfgRow.Skip is null, mfgRow.Skip);
    Check("several games: MFG-only has no neural runtime blocker",
        BulkSetup.Blocker(new BulkOptions(Route.MfgOnly, nr, false, false), mfgContext) is null);

    var fresh = P(PlanGame(PlanScan(fg: true)), Route.Native);
    var req = fresh.Request;
    Check("several games: Native fits a 64-bit DirectX 12 game with its own DLSS", req is not null && fresh.Skip is null, fresh.Skip);
    Check("several games: the page's defaults (dxgi.dll proxy, the saved menu key, the build picked)",
        req is { ReShadeProxy: "dxgi.dll", MenuKey: "0x24", OptiHook: "dxgi.dll", Api: RenderApi.DX12, Bitness: 64 } && req.OptiBuild == nr,
        $"{req?.ReShadeProxy} {req?.MenuKey} {req?.OptiHook}");
    Check("several games: anti-cheat is never acknowledged, so the setup still refuses it if it shows up later", req is { AntiCheatAcknowledged: false });
    Check("several games: the MFG unlock where the game has frame generation", req is { MfgUnlock: true } && fresh.Note.Contains("MFG"), fresh.Note);
    Check("several games: no MFG unlock without frame generation", P(PlanGame(PlanScan()), Route.Native).Request is { MfgUnlock: false });
    Check("several games: no MFG unlock when the batch leaves it off", P(PlanGame(PlanScan(fg: true)), Route.Native, mfg: false).Request is { MfgUnlock: false });
    var dx11 = P(PlanGame(PlanScan(fg: true), api: "DX11"), Route.Native).Request;
    Check("several games: the Rendering API chosen on the game's page wins, and MFG needs DirectX 12", dx11 is { Api: RenderApi.DX11, MfgUnlock: false });
    Check("several games: an unknown saved API name falls back to the detected one", BulkSetup.EffectiveApi(PlanScan().Primary, "Glide") == RenderApi.DX12);

    var ac = P(PlanGame(PlanScan(antiCheat: "Easy Anti-Cheat")), Route.Native);
    Check("several games: a game with anti-cheat is left as it is, named", ac is { Request: null, AntiCheat: true } && ac.Skip!.Contains("Easy Anti-Cheat"), ac.Skip);
    var other = PlanScan();
    other.OtherAppBackup = true;
    Check("several games: another app's install is left as it is", P(PlanGame(other), Route.Native).Skip?.Contains("Another app") == true);
    Check("several games: DLSS5 NR's own setup is left as it is", P(PlanGame(PlanScan(), nrSetup: true), Route.Native).Skip?.Contains("DLSS5 NR's own setup has NR") == true);
    Check("several games: DLSS5 NR's setup after DLSS 5 Master says so", P(PlanGame(PlanScan(), nrSetup: true, afterUs: true), Route.Native).Skip?.Contains("after DLSS 5 Master") == true);
    Check("several games: an unknown renderer is left for its page", P(PlanGame(PlanScan(api: RenderApi.Unknown)), Route.Feeder).Skip?.Contains("Rendering API") == true);
    Check("several games: an unknown renderer chosen by hand on its page is set up", P(PlanGame(PlanScan(api: RenderApi.Unknown), api: "DX11"), Route.Feeder).Request is { Api: RenderApi.DX11 });
    Check("several games: an exe of unknown bitness is left as it is", P(PlanGame(PlanScan(bits: 0), api: "DX11"), Route.Feeder).Skip?.Contains("32- or 64-bit") == true);
    Check("several games: no scan, no exe or a folder gone is left as it is",
        P(PlanGame(null), Route.Native).Skip is not null && P(PlanGame(new GameScan { Dir = @"C:\games\Plan" }), Route.Native).Skip?.Contains(".exe") == true
        && BulkSetup.Plan(new BulkGame { Entry = new GameEntry { Dir = @"C:\gone" }, FolderGone = true }, new BulkOptions(Route.Native, nr, true, false), ctx).Skip?.Contains("gone") == true);

    Check("several games: a route the game cannot take gives the route's own reason", P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11)), Route.Native).Skip == "Needs a 64-bit game.");
    Check("several games: the Feeder is left out where it would stand aside (DirectX 12 with its own DLSS)",
        P(PlanGame(PlanScan()), Route.Feeder).Skip == Installers.FeederStandsAside(RenderApi.DX12, true));
    Check("several games: the Feeder fits a DirectX 12 game without DLSS", P(PlanGame(PlanScan(dlss: false)), Route.Feeder).Request is not null);
    Check("several games: a 32-bit Feeder game needs the 64-bit ReShade for its helper",
        P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11, dlss: false)), Route.Feeder, c: ctx with { ReShade64 = false }).Skip?.Contains("64-bit helper") == true
        && P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11, dlss: false)), Route.Feeder).Request is { Bitness: 32 });
    Check("several games: a 32-bit game needs a 32-bit ReShade",
        P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11, dlss: false)), Route.Feeder, c: ctx with { ReShade32 = false }).Skip?.Contains("32-bit ReShade") == true);
    Check("several games: no neural runtime stops every ReShade route, said once above the list",
        P(PlanGame(PlanScan()), Route.Multipass, c: ctx with { NeuralRuntime = false }).Skip == BulkSetup.NoNeuralRuntime
        && BulkSetup.Blocker(new BulkOptions(Route.Multipass, nr, true, false), ctx with { NeuralRuntime = false }) == BulkSetup.NoNeuralRuntime
        && BulkSetup.Blocker(new BulkOptions(Route.OptiScaler, nr, true, false), ctx with { NeuralRuntime = false }) is null
        && BulkSetup.Blocker(new BulkOptions(Route.Feeder, nr, true, false), ctx with { DlssRuntime = false }) == BulkSetup.NoDlssRuntime);

    Check("several games: DLSS-NR OptiScaler builds are left out of games without DLSS", P(PlanGame(PlanScan(dlss: false)), Route.OptiScaler).Skip?.Contains("ships its own DLSS") == true);
    var vk = P(PlanGame(PlanScan(api: RenderApi.Vulkan)), Route.OptiScaler).Request;
    Check("several games: OptiScaler in a Vulkan game loads as winmm.dll", vk is { OptiHook: "winmm.dll", MfgUnlock: false }, vk?.OptiHook);
    var vkScan = PlanScan(api: RenderApi.Vulkan, dlss: false);
    var vkContext = ctx with { ReShade64 = false, ReShade32 = false, NrCopy = @"C:\copy" };
    var vkNr = P(new BulkGame { Entry = new GameEntry { Dir = vkScan.Dir }, Scan = vkScan, VulkanNrUnavailable = null },
        Route.NrAddon, c: vkContext);
    var vkNrUnavailable = P(PlanGame(vkScan), Route.NrAddon, c: vkContext);
    Check("several games: a verified Vulkan layer supports DLSS5 NR without a proxy or MFG",
        vkNr.Request is { Route: Route.NrAddon, Api: RenderApi.Vulkan, MfgUnlock: false, NrAddonSource: @"C:\copy" }
        && vkNr.Skip is null && vkNrUnavailable.Request is null && vkNrUnavailable.Skip?.Contains("Vulkan layer") == true,
        vkNr.Skip ?? vkNrUnavailable.Skip);
    var vkFeeder = P(new BulkGame { Entry = new GameEntry { Dir = vkScan.Dir }, Scan = vkScan, VulkanFeederUnavailable = null },
        Route.Feeder, c: vkContext);
    var vkFeederUnavailable = P(PlanGame(vkScan), Route.Feeder, c: vkContext);
    Check("several games: Vulkan Feeder uses a verified layer without requiring a game proxy or MFG",
        vkFeeder.Request is { Route: Route.Feeder, Api: RenderApi.Vulkan, MfgUnlock: false } && vkFeeder.Skip is null
        && vkFeederUnavailable.Request is null && vkFeederUnavailable.Skip?.Contains("Vulkan layer") == true,
        vkFeeder.Skip ?? vkFeederUnavailable.Skip);
    var vkUpliftScan = PlanScan(api: RenderApi.Vulkan, dlss: true);
    var vkUplift = P(new BulkGame { Entry = new GameEntry { Dir = vkUpliftScan.Dir }, Scan = vkUpliftScan,
        VulkanFeederUnavailable = null }, Route.Uplift, c: vkContext with { DlssRuntime = false });
    Check("several games: Vulkan Uplift can use a registered layer in games with native DLSS",
        vkUplift.Request is { Route: Route.Uplift, Api: RenderApi.Vulkan, MfgUnlock: false } &&
        vkUplift.Skip is null, vkUplift.Skip);
    Check("several games: OptiScaler.ini's menu key wins over the saved one", P(PlanGame(PlanScan(), menuKey: "0x70"), Route.OptiScaler).Request?.MenuKey == "0x70");
    Check("several games: a menu key it does not know becomes Insert", P(PlanGame(PlanScan(), menuKey: "0x99"), Route.OptiScaler).Request?.MenuKey == "0x2D");
    Check("several games: OptiScaler with the neural runtime beside the exe needs no runtime folder",
        P(PlanGame(PlanScan(), runtimeHere: true), Route.OptiScaler, c: ctx with { NeuralRuntime = false }).Request is not null
        && P(PlanGame(PlanScan()), Route.OptiScaler, c: ctx with { NeuralRuntime = false }).Skip?.Contains("neural runtime") == true);

    Check("several games: DLSS5 NR without a copy is left out", P(PlanGame(PlanScan()), Route.NrAddon).Skip?.Contains("no copy") == true);
    Check("several games: DLSS5 NR takes the copy from Settings or DLSS 5 Master's folder",
        P(PlanGame(PlanScan(), nrInGame: true), Route.NrAddon, c: ctx with { NrCopy = @"C:\copy" }).Request?.NrAddonSource == @"C:\copy");
    Check("several games: DLSS5 NR takes the game's own copy when there is no other",
        P(PlanGame(PlanScan(), nrInGame: true), Route.NrAddon).Request?.NrAddonSource == exeDir);
    var setAside = P(PlanGame(PlanScan(), nrAddon: "12.9.8"), Route.Native);
    Check("several games: DLSS5 NR's add-on in the game is never set aside unseen", setAside.Request is null && setAside.Skip!.Contains("12.9.8"), setAside.Skip);
    Check("several games: DLSS5 NR's add-on in the game goes with the NR route and with OptiScaler",
        P(PlanGame(PlanScan(), nrAddon: "", nrInGame: true), Route.NrAddon).Request is not null
        && P(PlanGame(PlanScan(), nrAddon: ""), Route.OptiScaler).Request is not null);

    var record = new Manifest { Route = "native", Exe = @"bin\Plan.exe", MfgUnlock = "1.8.2", ReShadeHook = "d3d11.dll" };
    var waits = P(PlanGame(PlanScan(fg: true, manifest: record)), Route.Native, mfg: false);
    Check("several games: a game set up already waits for \"Also set up again\"", waits is { Request: null, NeedsAgain: true, Reinstall: true }, waits.Skip);
    var again = P(PlanGame(PlanScan(fg: true, manifest: record)), Route.Native, mfg: false, again: true);
    Check("several games: set up again keeps its MFG unlock and its ReShade proxy", again.Request is { MfgUnlock: true, ReShadeProxy: "d3d11.dll" } && again.Reinstall);
    Check("several games: set up again with the same route keeps the in-game settings", again.Note.Contains("are kept"), again.Note);
    Check("several games: Native to DLSS5 NR keeps them too (one family)",
        P(PlanGame(PlanScan(manifest: record), nrInGame: true), Route.NrAddon, again: true).Note.Contains("are kept"));
    var switched = P(PlanGame(PlanScan(manifest: record)), Route.Multipass, again: true);
    Check("several games: switching routes says the in-game settings start fresh", switched.Note.StartsWith("Switches from") && switched.Note.Contains("start fresh"), switched.Note);
    var moved = P(PlanGame(PlanScan(manifest: new Manifest { Route = "native", Exe = @"old\Plan.exe" })), Route.Native, again: true);
    Check("several games: an exe in another folder starts fresh", moved.Note.Contains("another folder"), moved.Note);
    var optiRecord = new Manifest { Route = "optiscaler", Exe = @"bin\Plan.exe", OptiScalerBuild = "0.9.85-shyvortex", OptiScalerHook = "version.dll" };
    var optiAgain = P(PlanGame(PlanScan(manifest: optiRecord)), Route.OptiScaler, again: true);
    Check("several games: OptiScaler set up again keeps its DLL name, and another build starts fresh",
        optiAgain.Request?.OptiHook == "version.dll" && optiAgain.Note.Contains("another OptiScaler build"), optiAgain.Note);

    var foreign = P(PlanGame(PlanScan(), loader: new LoaderFile("dxgi.dll", false, false, false)), Route.Native);
    Check("several games: another mod's dxgi.dll is checked before the setup starts", foreign.Skip?.Contains("another mod") == true, foreign.Skip);
    Check("several games: in a DirectX 12 game the page cannot get past it either, so it is not offered",
        foreign.Skip?.Contains("page") == false, foreign.Skip);
    var foreign11 = P(PlanGame(PlanScan(api: RenderApi.DX11), loader: new LoaderFile("dxgi.dll", false, false, false)), Route.Native).Skip;
    Check("several games: in a DirectX 11 game ReShade can load as d3d11.dll instead, on the game's page",
        foreign11?.Contains("have ReShade load as d3d11.dll on the game's page") == true, foreign11);
    var optiLeft = P(PlanGame(PlanScan(api: RenderApi.DX11), loader: new LoaderFile("d3d11.dll", false, true, false)), Route.Native).Skip;
    Check("several games: OptiScaler in a ReShade slot is never something the page gets past", optiLeft?.Contains("page") == false, optiLeft);
    var swap = P(PlanGame(PlanScan(manifest: new Manifest { Route = "swap", Exe = @"bin\Plan.exe" })), Route.Native, again: true);
    Check("several games: a game with only a DLL swap says the swap is undone first", swap.Request is not null && swap.Note.Contains("swapped DLLs go back"), swap.Note);
    Check("several games: ReShade's own dxgi.dll is not in the way of a ReShade route",
        P(PlanGame(PlanScan(), loader: new LoaderFile("dxgi.dll", true, false, false)), Route.Native).Request is not null);
    Check("several games: OptiScaler under any of ReShade's names is in the way of a ReShade route",
        P(PlanGame(PlanScan(), loader: new LoaderFile("d3d12.dll", false, true, false)), Route.Native).Skip?.Contains("another mod") == true);
    Check("several games: ReShade under OptiScaler's DLL name is in the way of OptiScaler",
        P(PlanGame(PlanScan(), loader: new LoaderFile("dxgi.dll", true, false, false)), Route.OptiScaler).Skip?.Contains("is ReShade") == true
        && P(PlanGame(PlanScan(), loader: new LoaderFile("d3d11.dll", true, false, false)), Route.OptiScaler).Request is not null);
    Check("several games: Windows' own dbghelp.dll is not in OptiScaler's way, another one is",
        P(PlanGame(PlanScan(), loader: new LoaderFile("dbghelp.dll", false, false, true)), Route.OptiScaler).Request is not null
        && P(PlanGame(PlanScan(), loader: new LoaderFile("dbghelp.dll", false, false, false)), Route.OptiScaler).Skip?.Contains("loader") == true);
    var asi = PlanScan(dlss: false);
    asi.ReShade = new ReShadeState(true, @"scripts\ReShade.asi", "6.5.1", false, true);
    Check("several games: an ASI ReShade without add-on support is in the way", P(PlanGame(asi), Route.Multipass).Skip?.Contains("ASI") == true);
    var asiAddon = PlanScan(dlss: false);
    asiAddon.ReShade = new ReShadeState(true, @"scripts\ReShade.asi", "6.5.1", true, true);
    Check("several games: an add-on ASI ReShade stays for a ReShade route, not for the Feeder",
        P(PlanGame(asiAddon), Route.Multipass).Request is not null && P(PlanGame(asiAddon), Route.Feeder).Skip?.Contains("Feeder needs its own ReShade") == true);

    // Every file in the way counts before the game's page is offered as a way round.
    BulkGame WithLoaders(GameScan scan, params LoaderFile[] loaders) => new()
    {
        Entry = new GameEntry { Launcher = "Steam", Name = "Plan", Dir = @"C:\games\Plan" }, Scan = scan, Loaders = loaders,
    };
    var dxvk = P(WithLoaders(PlanScan(api: RenderApi.DX11), new LoaderFile("d3d11.dll", false, false, false), new LoaderFile("dxgi.dll", false, false, false)), Route.Multipass).Skip;
    Check("several games: with both of ReShade's DirectX 11 names taken, the page is not offered", dxvk?.Contains("another mod") == true && dxvk.Contains("page") == false, dxvk);
    var optiAndLoader = P(WithLoaders(PlanScan(), new LoaderFile("dxgi.dll", true, false, false), new LoaderFile("winmm.dll", false, false, false)), Route.OptiScaler).Skip;
    Check("several games: a loader no OptiScaler name gets past is named before ReShade's name clash",
        optiAndLoader?.Contains("winmm.dll") == true && optiAndLoader.Contains("page") == false, optiAndLoader);
    var optiInSlot = P(WithLoaders(PlanScan(api: RenderApi.DX11), new LoaderFile("dxgi.dll", false, false, false), new LoaderFile("d3d12.dll", false, true, false)), Route.Native).Skip;
    Check("several games: OptiScaler in another of ReShade's names takes the page's way round away", optiInSlot?.Contains("page") == false, optiInSlot);

    // The ReShade the setup finds once a reinstall's restore has run decides, not the one beside the exe now.
    var hiddenAsi = new BulkGame
    {
        Entry = new GameEntry { Name = "Plan", Dir = @"C:\games\Plan" }, Scan = PlanScan(dlss: false, manifest: new Manifest { Route = "native", Exe = @"bin\Plan.exe" }),
        ReShadeAfterRestore = new ReShadeState(true, "ReShade.asi", "6.5.1.0", false, true), ReShadeAfterRestoreBits = 64,
    };
    Check("several games: an ASI ReShade the restore leaves stops a reinstall before it starts", P(hiddenAsi, Route.Multipass, again: true).Skip?.Contains("ASI") == true);

    // DLSS5 NR where it would not start is left as it is: RunNrAddon only logs that.
    var noHost = ctx with { NrCopy = @"C:\copy", NrCopyHasHost = false };
    Check("several games: a nrDir copy without its host folder is left out of 32-bit games",
        P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11, dlss: false)), Route.NrAddon, c: noHost).Skip?.Contains("dlss5-nr-host") == true);
    Check("several games: ... and of Direct3D 9 games, not of 64-bit DirectX 12 ones",
        P(PlanGame(PlanScan(api: RenderApi.DX9, dlss: false)), Route.NrAddon, c: noHost).Skip?.Contains("dlss5-nr-host") == true
        && P(PlanGame(PlanScan()), Route.NrAddon, c: noHost).Request is not null);
    Check("several games: the game's own nrDir copy needs its host folder too",
        P(PlanGame(PlanScan(bits: 32, api: RenderApi.DX11, dlss: false), nrInGame: true), Route.NrAddon).Skip?.Contains("dlss5-nr-host") == true);
    var oldReShade = ctx with { NrCopy = @"C:\copy", ReShade64Version = "6.6.0.0" };
    Check("several games: DLSS5 NR with an older ReShade picked in Settings is said above the list and on each game",
        P(PlanGame(PlanScan()), Route.NrAddon, c: oldReShade).Skip?.Contains("6.6.0.0") == true
        && BulkSetup.Blocker(new BulkOptions(Route.NrAddon, nr, true, false), oldReShade)?.Contains("6.8") == true
        && BulkSetup.Blocker(new BulkOptions(Route.NrAddon, nr, true, false), ctx with { ReShade64Version = "6.8.0.2155" }) is null);
    var keepsOld = new BulkGame
    {
        Entry = new GameEntry { Name = "Plan", Dir = @"C:\games\Plan" }, Scan = PlanScan(),
        ReShadeAfterRestore = new ReShadeState(true, "dxgi.dll", "6.6.1.0", true, false), ReShadeAfterRestoreBits = 64,
    };
    Check("several games: DLSS5 NR in a game that keeps its own older ReShade is left out",
        P(keepsOld, Route.NrAddon, c: ctx with { NrCopy = @"C:\copy" }).Skip?.Contains("would keep its ReShade 6.6.1.0") == true);
    var keepsOld32 = new BulkGame
    {
        Entry = keepsOld.Entry, Scan = PlanScan(bits: 32, api: RenderApi.DX11, dlss: false),
        ReShadeAfterRestore = keepsOld.ReShadeAfterRestore, ReShadeAfterRestoreBits = 64,
    };
    Check("several games: a ReShade of the other bitness is replaced, so its version does not count",
        P(keepsOld32, Route.NrAddon, c: ctx with { NrCopy = @"C:\copy" }).Request is not null);

    var early = new BulkGame { Entry = new GameEntry { Name = "Plan", Dir = @"C:\games\Plan" }, Scan = PlanScan(), Choices = new GameOverride { LoadAddonsEarly = true } };
    Check("several games: the game's Load add-ons early choice goes with it", P(early, Route.Native).Request is { LoadAddonsEarly: true });
    Check("DLSS5 NR needs ReShade 6.8: older versions are found, newer and unreadable ones are not",
        BulkSetup.OlderThanNrNeeds("6.6.0.0") && BulkSetup.OlderThanNrNeeds("6.7.3") && !BulkSetup.OlderThanNrNeeds("6.8.0.2155")
        && !BulkSetup.OlderThanNrNeeds("7.0.0") && !BulkSetup.OlderThanNrNeeds(null) && !BulkSetup.OlderThanNrNeeds("6.8"));
}

// ---------------------------------------------------------------- Set up several games: what a folder holds, and setups end to end
{
    var root = Path.Combine(Path.GetTempPath(), "dlss5cr-bulk-" + Guid.NewGuid().ToString("N"));
    var gameA = Path.Combine(root, "A");
    var binA = Path.Combine(gameA, "bin");
    var gameB = Path.Combine(root, "B");
    var rt = Path.Combine(root, "runtime");
    var rs = Path.Combine(root, "reshade");
    var ad = Path.Combine(root, "addons");
    foreach (var d in new[] { binA, gameB, rt, rs, ad }) Directory.CreateDirectory(d);
    var pe64 = Path.Combine(Environment.SystemDirectory, "version.dll");
    // Names of their own: AssertGameClosed matches running processes by name.
    var exeA = Path.Combine(binA, "BulkGame" + Guid.NewGuid().ToString("N")[..6] + ".exe");
    var exeB = Path.Combine(gameB, "BulkGame" + Guid.NewGuid().ToString("N")[..6] + ".exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exeA);
    File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exeB);
    File.WriteAllText(Path.Combine(binA, "nvngx_dlss.dll"), "not a pe");   // the game's own DLSS
    File.WriteAllText(Path.Combine(gameB, "nvngx_dlss.dll"), "not a pe");
    Directory.CreateDirectory(Path.Combine(gameB, "_DLSS5_Backup"));
    File.WriteAllText(Path.Combine(gameB, "_DLSS5_Backup", "manifest.json"), "{}");   // another app's install
    foreach (var n in new[] { "nvngx_dlss.dll", "nvngx_dlssnr.dll" }) File.Copy(pe64, Path.Combine(rt, n));
    File.WriteAllText(Path.Combine(rs, "ReShade64.dll"), "fake ReShade: Searching for add-ons");
    File.WriteAllBytes(Path.Combine(ad, "renodx-dlss5.addon64"), RandomNumberGenerator.GetBytes(1024));
    var savedRecords = ForeignInstalls.OtherAppRecordsDir;
    ForeignInstalls.OtherAppRecordsDir = Path.Combine(root, "no-records");
    Updates.State.Active["renodx-dlss5"] = new ActiveUpdate { Version = "test", Published = DateTime.UtcNow, Path = Path.Combine(ad, "renodx-dlss5.addon64") };
    try
    {
        // What Read finds beside the exe: the menu key, DLSS5 NR's add-on, the runtime, and the loaders this app did not add.
        var probe = Path.Combine(root, "probe");
        var probeBin = Path.Combine(probe, "bin");
        Directory.CreateDirectory(probeBin);
        File.WriteAllText(Path.Combine(probeBin, "OptiScaler.ini"), "[Menu]\r\nShortcutKey=0x70\r\n");
        File.WriteAllBytes(Path.Combine(probeBin, NrAddon.Addon64), RandomNumberGenerator.GetBytes(256));
        File.Copy(pe64, Path.Combine(probeBin, "nvngx_dlssnr.dll"));
        File.Copy(pe64, Path.Combine(probeBin, "dxgi.dll"));
        File.Copy(pe64, Path.Combine(probeBin, "winmm.dll"));
        var probeScan = new GameScan
        {
            Dir = probe, Primary = new ExeInfo(Path.Combine(probeBin, "Probe.exe"), @"bin\Probe.exe", 64, RenderApi.DX12, 1 << 20, 0),
            Manifest = new Manifest { Route = "native", Exe = @"bin\Probe.exe", Added = { @"bin\winmm.dll" } },
        };
        var facts = BulkSetup.Read(new GameEntry { Name = "Probe", Dir = probe }, probeScan, null);
        Check("several games: Read finds OptiScaler.ini's menu key", facts.OptiMenuKey == "0x70", facts.OptiMenuKey);
        Check("several games: Read finds DLSS5 NR's add-on beside the exe, and that the game holds a copy", facts.NrAddon == "" && facts.NrInGame);
        Check("several games: Read finds the neural runtime beside the exe", facts.NeuralRuntimeHere);
        Check("several games: Read lists a loader DLL, but not one this app added",
            facts.Loaders.Any(l => l.Name == "dxgi.dll" && !l.ReShade && !l.OptiScaler) && !facts.Loaders.Any(l => l.Name == "winmm.dll"),
            string.Join(",", facts.Loaders.Select(l => l.Name)));
        File.WriteAllText(Path.Combine(probeBin, "OptiScaler.ini"), "[Menu]\r\nShortcutKey=auto\r\n");
        Check("several games: an \"auto\" menu key means the saved one", BulkSetup.Read(new GameEntry { Dir = probe }, probeScan, null).OptiMenuKey is null);
        Check("several games: Read says when the folder is gone", BulkSetup.Read(new GameEntry { Dir = Path.Combine(root, "gone") }, probeScan, null).FolderGone);

        // OptiScaler set up as dbghelp.dll over Windows' own: the restore puts Microsoft's file back, so it is not in the way.
        // winhttp.dll was set aside by the earlier setup: it comes back with the restore, so it counts although it is gone now.
        var record = new Manifest
        {
            Route = "optiscaler", Exe = @"bin\Probe.exe", BackupPrefix = "originals/bulk",
            Replaced = { new Replacement { Rel = @"bin\dbghelp.dll" }, new Replacement { Rel = @"bin\winhttp.dll" } },
        };
        var originals = Journal.OriginalsDir(probe, record);
        Directory.CreateDirectory(Path.Combine(originals, "bin"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "dbghelp.dll"), Path.Combine(originals, "bin", "dbghelp.dll"));
        File.WriteAllBytes(Path.Combine(originals, "bin", "winhttp.dll"), RandomNumberGenerator.GetBytes(256));
        File.WriteAllBytes(Path.Combine(probeBin, "dbghelp.dll"), RandomNumberGenerator.GetBytes(256));   // not Microsoft's: the setup's
        var replacedScan = new GameScan { Dir = probe, Primary = probeScan.Primary, Manifest = record };
        var judged = BulkSetup.Read(new GameEntry { Dir = probe }, replacedScan, null).Loaders;
        Check("several games: a file the restore puts back is judged by its backup", judged.Any(l => l.Name == "dbghelp.dll" && l.Microsoft),
            string.Join(",", judged.Select(l => $"{l.Name}:{l.Microsoft}")));
        Check("several games: a file set aside by the earlier setup counts, as the restore brings it back", judged.Any(l => l.Name == "winhttp.dll" && !l.Microsoft));

        // This app's own dxgi.dll hides an ASI ReShade beside it until the restore takes it out.
        var realReShade = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\src\DLSS5Master\payload\reshade\ReShade64.dll"));
        if (File.Exists(realReShade))
        {
            var asiGame = Path.Combine(root, "asi");
            var asiBin = Path.Combine(asiGame, "bin");
            Directory.CreateDirectory(asiBin);
            File.Copy(realReShade, Path.Combine(asiBin, "dxgi.dll"));
            File.Copy(realReShade, Path.Combine(asiBin, "ReShade.asi"));
            var asiScan = new GameScan
            {
                Dir = asiGame, Primary = new ExeInfo(Path.Combine(asiBin, "Asi.exe"), @"bin\Asi.exe", 64, RenderApi.DX11, 1 << 20, 0),
                Manifest = new Manifest { Route = "native", Exe = @"bin\Asi.exe", Added = { @"bin\dxgi.dll" } },
                ReShade = Scanner.InspectReShade(asiBin),
            };
            var asiFacts = BulkSetup.Read(new GameEntry { Name = "Asi", Dir = asiGame }, asiScan, null);
            Check("several games: the ReShade beside the exe now is this app's dxgi.dll", asiScan.ReShade is { File: "dxgi.dll", IsAsi: false });
            Check("several games: once the restore has run it is the ASI ReShade, of its own bitness",
                asiFacts.ReShadeAfterRestore is { File: "ReShade.asi", IsAsi: true, AddonSupport: true } && asiFacts.ReShadeAfterRestoreBits == 64,
                $"{asiFacts.ReShadeAfterRestore} {asiFacts.ReShadeAfterRestoreBits}");
            Check("several games: so the Feeder, which needs its own ReShade, leaves that game as it is",
                BulkSetup.Plan(asiFacts, new BulkOptions(Route.Feeder, Components.OptiBuilds[0], false, true), new BulkContext(true, true, true, true, null, "0x2D"))
                    .Skip?.Contains("Feeder needs its own ReShade") == true);
        }
        else Check("several games: payload ReShade64.dll present for the restore check", false, realReShade);

        // Two games, as the dialog runs them: read, plan, then the setup itself; one is left as it is.
        var settings = new AppSettings { RuntimeFolder = rt, ReShadeSource = rs, OptiScalerMenuKey = "0x2D" };
        var components = new Components(settings);
        var context = BulkContext.Read(settings, components);
        Check("several games: the batch finds the runtime and the 64-bit ReShade", context is { NeuralRuntime: true, DlssRuntime: true, ReShade64: true, ReShade32: false });
        var options = new BulkOptions(Route.Native, Components.OptiBuilds[0], Mfg: true, Again: false);
        var choices = new GameOverride { Api = "DX12" };
        BulkRow PlanOf(string dir, string exe, BulkOptions o) =>
            BulkSetup.Plan(BulkSetup.Read(new GameEntry { Name = Path.GetFileName(dir), Dir = dir, Exe = exe }, Scanner.Scan(dir, exe), choices), o, context);
        var planA = PlanOf(gameA, exeA, options);
        var planB = PlanOf(gameB, exeB, options);
        Check("several games end to end: the game that fits is planned", planA.Request is { Route: Route.Native, Api: RenderApi.DX12, Bitness: 64 }, planA.Skip);
        Check("several games end to end: another app's game is left as it is", planB.Request is null && planB.Skip!.Contains("Another app"), planB.Skip);
        var logsA = new List<string>();
        await Installers.InstallAsync(planA.Request!, components, logsA.Add, null, CancellationToken.None);
        Check("several games end to end: the planned setup installs", Journal.ReadManifest(gameA)?.Route == "native");
        var againA = PlanOf(gameA, exeA, options);
        Check("several games end to end: once set up, it waits for \"Also set up again\"", againA is { NeedsAgain: true, Request: null }, againA.Skip);
        var redo = PlanOf(gameA, exeA, options with { Again = true });
        Check("several games end to end: the files it added are not in its own way when set up again", redo.Request is not null, redo.Skip);
        await Installers.InstallAsync(redo.Request!, components, logsA.Add, null, CancellationToken.None);
        var activity = File.ReadAllLines(AppPaths.LogFile);
        Check("several games end to end: the lines a setup sends only to its page reach the activity log too",
            activity.Count(l => l.EndsWith("[A] Restoring the previous install by DLSS 5 Master first…")) == 1);
        Check("several games end to end: the install record's own lines are in the activity log once each",
            activity.Count(l => l.Contains("[A] Done: ReShade · Native DLSS-NR installed.")) == 2
            && activity.Count(l => l.Contains("[A] Install record closed")) == 1,
            string.Join(" | ", activity.Where(l => l.Contains("[A] ")).Select(l => l[21..])));
        await Installers.RestoreAsync(gameA, exeA, logsA.Add);
        Check("several games end to end: restore originals takes it out again", Journal.ReadManifest(gameA) is null);
    }
    catch (Exception e) { Check("several games end to end: read, plan and set up run", false, e.GetType().Name + ": " + e.Message); }
    finally
    {
        // Process-wide: the later checks must not see them.
        Updates.State.Active.Remove("renodx-dlss5");
        ForeignInstalls.OtherAppRecordsDir = savedRecords;
        try { Directory.Delete(root, true); } catch { }
    }
}

// ====================================================================== Room on the game's drive before a setup changes anything
{
    var dir = Path.Combine(Path.GetTempPath(), "dlss5cr-room-" + Guid.NewGuid().ToString("N"));
    var sub = Path.Combine(dir, "tree", "deeper");
    Directory.CreateDirectory(sub);
    File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1000]);
    File.WriteAllBytes(Path.Combine(dir, "tree", "b.bin"), new byte[200]);
    File.WriteAllBytes(Path.Combine(sub, "c.bin"), new byte[30]);
    try
    {
        var need = Installers.SpaceNeeded(new[] { Path.Combine(dir, "a.bin"), Path.Combine(dir, "a.bin"), null, Path.Combine(dir, "missing.bin") },
                                          new[] { Path.Combine(dir, "tree"), null, Path.Combine(dir, "no-such-folder") });
        Check("room: every file once, folders whole, missing ones nothing", need == 1230, need.ToString());
        Check("room: a file that is also in a folder counted counts once",
            Installers.SpaceNeeded(new[] { Path.Combine(sub, "c.bin") }, new[] { Path.Combine(dir, "tree") }) == 230);
        Throws<InstallException>("room: a setup bigger than the free space is refused before anything changes",
            () => Installers.AssertRoom(dir, dir, null, long.MaxValue / 4));
        try { Installers.AssertRoom(dir, dir, null, 0); Check("room: a small setup goes ahead", true); }
        catch (Exception e) { Check("room: a small setup goes ahead", false, e.Message); }
        try { Installers.AssertRoom(dir, dir, null, long.MaxValue / 4); }
        catch (InstallException e)
        {
            Check("room: the refusal names the drive and says the game was not changed",
                e.Message.Contains(Path.GetPathRoot(dir)!.TrimEnd('\\')) && e.Message.Contains("Nothing in the game was changed"), e.Message);
        }
    }
    finally { Directory.Delete(dir, true); }
}

// ====================================================================== The activity log takes lines from several threads at once
{
    var tag = "log-burst-" + Guid.NewGuid().ToString("N")[..8];
    Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, n => AppPaths.Log($"{tag} {n}"));
    var got = File.ReadAllLines(AppPaths.LogFile).Count(l => l.Contains(tag));
    Check("log: 200 lines from 8 threads at once, none lost", got == 200, got.ToString());
}

try { Directory.Delete(testData, true); } catch { }
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
