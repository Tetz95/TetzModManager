using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TetzModManager;
using TetzModManager.Cli;

/// <summary>The command line tool in a made-up home (needs no game, no real mods, no network): dotnet run -- cli</summary>
internal static class CliTests
{
	private static int _failures;
	private static string _data = "", _home = "", _out = "";

	private static void Check(bool ok, string what)
	{
		Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
		if (!ok)
		{
			_failures++;
			Console.WriteLine("     output: " + _out.Trim().ReplaceLineEndings("\n             "));
		}
	}

	private static int Tmm(params string[] args)
	{
		StringWriter w = new();
		int code = Commands.Run(args, w, w).GetAwaiter().GetResult();
		_out = w.ToString();
		return code;
	}

	private static string Mod(string source, string id, string version, string requires = "", string? file = null)
	{
		string dir = Path.Combine(_data, "src", source, id.Replace('/', '-'));
		Directory.CreateDirectory(dir);
		File.WriteAllText(Path.Combine(dir, "Info.json"), JsonSerializer.Serialize(new
		{
			identifier = id, version, name = id, author = "t",
			dependencies = new { required = requires == "" ? Array.Empty<string>() : [requires] },
		}));
		File.WriteAllText(Path.Combine(dir, file ?? "data.txt"), version);
		return Path.Combine(_data, "src", source);
	}

	private static string? Installed(string id) => ModManifest.ReadFolder(Path.Combine(_home, "Mods", id.Replace('/', '-')))?.Version;
	private static string? Pref(string id) => Preferences.Load(Path.Combine(_home, "Preferences.json")).Version(id);
	private static (int?, string?) Link() => StateStore.Load().WithMember("t/linked").Select(r => (r.NexusFileId, r.InstalledNexusVersion)).First();
	private static string[] Archives() => [.. Directory.GetFiles(Path.Combine(_data, "archive")).Select(f => Path.GetFileName(f)).Order()];

	private static void Settings(string game) => File.WriteAllText(Path.Combine(_data, "settings.json"),
		JsonSerializer.Serialize(new { HomeDir = _home, ArchiveDir = Path.Combine(_data, "archive"), GameProcess = game, NexusKeyFile = "" }));

	public static int Run(string data)
	{
		_data = Path.Combine(data, "cli-test");
		_home = Path.Combine(_data, "home");
		Environment.SetEnvironmentVariable("TETZMM_DATA", _data);
		Files.TryDeleteDirectory(_data);
		Directory.CreateDirectory(Path.Combine(_home, "Mods"));
		File.WriteAllText(Path.Combine(_home, "Preferences.json"), "{\r\n  \"mods\": [],\r\n  \"clientMods\": [],\r\n  \"settings\": {\r\n    \"mods.allow-dll\": true\r\n  }\r\n}");
		Settings("NoSuchProcess-TetzMM");

		// Wrong commands change nothing and say so.
		Check(Tmm() == Commands.Usage && Tmm("frob") == Commands.Usage && Tmm("list", "--frob") == Commands.Usage && Tmm("install") == Commands.Usage
			&& Tmm("install", "no such file") == Commands.Usage && Tmm("update") == Commands.Usage && Tmm("info", "nothing") == Commands.Usage, "wrong commands: exit 2");
		Check(Tmm("help") == Commands.Ok && _out.Contains("tmm install"), "help");

		// Release, test builds, roll back.
		string rel = Mod("rel", "t/engine", "1.0.0");
		Check(Tmm("install", rel, "--dry-run") == 0 && Installed("t/engine") == null, "a dry run installs nothing");
		Check(Tmm("install", rel) == 0 && Installed("t/engine") == "1.0.0" && Pref("t/engine") == "1.0.0" && _out.Contains("1.0.0, enabled"), "install: files, Preferences entry, reported enabled");
		string[] releaseArchive = Archives();
		File.WriteAllText(Path.Combine(_home, "Mods", "t-engine", "settings.json"), "{}");
		Check(Tmm("install", "--test", Mod("t1", "t/engine", "1.1.0")) == 0 && Installed("t/engine") == "1.1.0" && Pref("t/engine") == "1.1.0", "a test build installs with Preferences in step");
		Check(Archives().SequenceEqual(releaseArchive), "a test build isn't archived; the release's archive stays");
		Check(Tmm("install", "--test", Mod("t2", "t/engine", "1.2.0")) == 0 && Installed("t/engine") == "1.2.0" && File.Exists(Path.Combine(_home, "Mods", "t-engine", "settings.json")), "a second test build; the mod's settings file is carried over");
		Check(Tmm("list", "--test") == 0 && _out.Contains("t/engine") && Tmm("status") == 0 && _out.Contains("Test build: t/engine"), "list --test and status name it");
		Check(Tmm("rollback", "t/engine") == 0 && Installed("t/engine") == "1.0.0" && Pref("t/engine") == "1.0.0", "roll back after two test builds returns to the release");
		Check(Tmm("list", "--test") == 0 && _out.Contains("0 packages"), "and it's no longer a test build");
		Check(Tmm("rollback", "engine") == 0 && Installed("t/engine") == "1.2.0" && Tmm("list", "--test") == 0 && _out.Contains("1 packages"), "rolling back again puts the test build back");
		Check(Tmm("install", Mod("rel2", "t/engine", "2.0.0")) == 0 && Installed("t/engine") == "2.0.0" && Tmm("rollback", "t/engine") == 0 && Installed("t/engine") == "1.0.0", "a release over a test build rolls back to the last release");
		Check(Archives().Length == 1, "one archive");
		Tmm("rollback", "t/engine");

		// Questions.
		Check(Tmm("install", rel) == Commands.Question && Installed("t/engine") == "2.0.0" && _out.Contains("OLDER"), "an older version: exit 3, nothing done");
		Check(Tmm("install", rel, "--yes") == 0 && Installed("t/engine") == "1.0.0", "--yes goes ahead");
		string p1 = Mod("p1", "t/pack-a", "1.0.0");
		Mod("p1", "t/pack-b", "1.0.0");
		Mod("p1", "t/pack-c", "1.0.0");
		string p2 = Mod("p2", "t/pack-a", "2.0.0");
		Mod("p2", "t/pack-b", "2.0.0");
		Mod("p2", "t/pack-d", "2.0.0");
		Check(Tmm("install", p1) == 0 && Tmm("install", p2, "--yes") == Commands.Question && Installed("t/pack-a") == "1.0.0" && _out.Contains("--leftovers"), "leftovers: exit 3 even with --yes");
		Check(Tmm("install", p2, "--leftovers", "keep") == 0 && Installed("t/pack-c") == "1.0.0" && Installed("t/pack-d") == "2.0.0", "--leftovers keep");
		Check(Tmm("info", "pack") == Commands.Usage && _out.Contains("fits 2 packages"), "a name that fits several packages: exit 2, with the list");

		// A test build of one mod of a pack: roll back leaves the others alone.
		Check(Tmm("install", "--test", Mod("tb", "t/pack-b", "2.1.0")) == 0 && Installed("t/pack-b") == "2.1.0" && Tmm("rollback", "t/pack-b") == 0
			&& Installed("t/pack-b") == "2.0.0" && Installed("t/pack-a") == "2.0.0", "a test build of one mod of a pack rolls back alone");

		// A test build over a release from Nexus: roll back brings back the release's Nexus file, so updates match again.
		Check(Tmm("install", Mod("lk1", "t/linked", "1.0.0")) == 0, "a release to link");
		StateStore s = StateStore.Load();
		PackageRecord linked = s.WithMember("t/linked").First();
		(linked.NexusModId, linked.NexusFileId, linked.InstalledNexusVersion, linked.Source, linked.LatestFileId, linked.LatestVersion) = (7, 70, "1.0.0", "nxm", 70, "1.0.0");
		s.Save();
		Check(Tmm("install", "--test", Mod("lk2", "t/linked", "1.1.0")) == 0 && Link() == (null, null), "a test build isn't a Nexus file");
		Check(Tmm("install", "--test", Mod("lk3", "t/linked", "1.2.0")) == 0 && Link() == (null, null), "nor is a second one");
		Check(Tmm("rollback", "t/linked") == 0 && Installed("t/linked") == "1.0.0" && Link() == (70, "1.0.0") && Tmm("info", "t/linked") == 0 && _out.Contains("file 70"),
			"roll back after test builds: the release's Nexus file and version come back");
		Check(Tmm("rollback", "t/linked") == 0 && Installed("t/linked") == "1.2.0" && Link() == (null, null), "rolling back again: the test build, no Nexus file");
		Check(Tmm("rollback", "t/linked") == 0 && Installed("t/linked") == "1.0.0" && Link() == (70, "1.0.0"), "and back to the release with its file");
		Check(Tmm("install", Mod("lk4", "t/linked", "2.0.0")) == 0 && Tmm("rollback", "t/linked") == 0 && Installed("t/linked") == "1.0.0" && Link() == (null, null),
			"a local release, rolled back: the kept copy's file isn't known");

		// Enabling, and required mods.
		Check(Tmm("disable", "t/pack-a") == 0 && Preferences.Load(Path.Combine(_home, "Preferences.json")).Enabled("t/pack-a") == false
			&& Preferences.Load(Path.Combine(_home, "Preferences.json")).Enabled("t/pack-b") == true, "disable by identifier: that mod only");
		Check(Tmm("enable", "t/pack-a") == 0 && _out.Contains("t/pack-a on"), "enable");
		Tmm("install", Mod("addon", "t/addon", "1.0.0", "t/engine"));
		Check(Tmm("disable", "t/engine") == Commands.Failed && _out.Contains("still loaded because"), "disabling a mod another requires says it still loads, exit 1");
		Check(Tmm("enable", "t/engine") == 0, "enabled again");

		// Version mismatch.
		string info = Path.Combine(_home, "Mods", "t-engine", "Info.json");
		File.WriteAllText(info, File.ReadAllText(info).Replace("1.0.0", "1.0.5"));
		Check(Tmm("status") == 0 && _out.Contains("Version mismatch: t/engine"), "status finds a version mismatch");
		Check(Tmm("sync") == 0 && Pref("t/engine") == "1.0.5" && File.ReadAllText(Path.Combine(_home, "Preferences.json")).Contains("\r\n"), "sync fixes it (line endings kept)");

		// JSON.
		Check(Tmm("list", "--json") == 0 && JsonNode.Parse(_out)!.AsArray().Any(n => (string?)n!["name"] == "t/engine") && Tmm("status", "--json") == 0
			&& JsonNode.Parse(_out)!["gameRunning"]!.GetValue<bool>() == false && Tmm("info", "t/engine", "--json") == 0 && JsonNode.Parse(_out)!["mods"]!.AsArray().Count == 1, "--json parses");

		// Uninstall.
		Check(Tmm("uninstall", "t/engine") == Commands.Question && Installed("t/engine") != null && _out.Contains("required by"), "uninstall without --yes only lists, and names what requires it");
		Check(Tmm("uninstall", "t/addon", "--yes") == 0 && Installed("t/addon") == null && Pref("t/addon") == null, "uninstall --yes");
		Tmm("install", "--test", Mod("fresh", "t/fresh", "0.1.0"));
		Check(Installed("t/fresh") == "0.1.0" && !Archives().Any(a => a.Contains("fresh")) && Tmm("rollback", "t/fresh") == Commands.Failed && Installed("t/fresh") == "0.1.0", "a test build of a new mod has nothing to roll back to");

		// The lock and the game.
		using (WorkLock.TryTake("a test"))
		{
			Check(Tmm("disable", "t/pack-a", "--wait", "0") == Commands.Busy && _out.Contains("a test is changing mods") && Tmm("list") == 0, "locked: exit 5 with the holder's name; reading still works");
			Check(Tmm("install", rel, "--dry-run", "--wait", "0") == Commands.Busy, "locked: a dry run waits too");
		}
		Check(WorkLock.Holder() == null && Tmm("disable", "t/pack-a") == 0, "unlocked again");
		string before = File.ReadAllText(Path.Combine(_home, "Preferences.json"));
		Settings(Process.GetCurrentProcess().ProcessName);
		Check(new[] { Tmm("install", rel, "--yes"), Tmm("enable", "t/pack-a"), Tmm("sync"), Tmm("rollback", "t/engine"), Tmm("uninstall", "t/engine", "--yes"), Tmm("update", "--all") }
			.All(c => c == Commands.GameRunning) && File.ReadAllText(Path.Combine(_home, "Preferences.json")) == before, "the game running: exit 4 for every change, nothing written");
		Check(Tmm("status") == 0 && _out.Contains("RUNNING"), "status still works");
		Settings("NoSuchProcess-TetzMM");

		Check(File.ReadAllText(Path.Combine(_data, "log.txt")).Contains("[tmm]"), "logged in log.txt");
		Check(!Directory.Exists(Path.Combine(_data, "work")) || Directory.GetFileSystemEntries(Path.Combine(_data, "work")).Length == 0, "the work folder is left empty");
		Files.TryDeleteDirectory(_data);
		Console.WriteLine(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
		return _failures;
	}
}
