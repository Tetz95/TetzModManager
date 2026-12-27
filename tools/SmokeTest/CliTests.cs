using System.Diagnostics;
using System.IO.Compression;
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

	private static string RootZip(string name, string info)
	{
		string zip = Path.Combine(_data, "src", name + ".zip");
		Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
		File.Delete(zip);
		using ZipArchive z = ZipFile.Open(zip, ZipArchiveMode.Create);
		foreach ((string file, string text) in new[] { ("Info.json", info), ("data.txt", "x") })
		{
			using StreamWriter w = new(z.CreateEntry(file).Open());
			w.Write(text);
		}
		return zip;
	}

	// Every file under Mods, the kept copies and Preferences.json, with its content: the same before and after a failure.
	private static string Everything() => string.Join("\n", new[] { Path.Combine(_home, "Mods"), Path.Combine(_data, "previous"), Path.Combine(_data, "archive") }
		.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)).Append(Path.Combine(_home, "Preferences.json")).Append(StateStore.FilePath)
		.Order(StringComparer.Ordinal).Select(f => f + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))));

	private static int WhileInUse(string file, params string[] args)
	{
		using FileStream f = new(file, FileMode.Open, FileAccess.Read, FileShare.None);
		return Tmm(args);
	}

	private static int WorkLeft() => Directory.Exists(Path.Combine(_data, "work")) ? Directory.GetFileSystemEntries(Path.Combine(_data, "work")).Length : 0;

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

		// Names and identifiers that aren't folder names: never the Mods folder itself, never the folder of kept copies.
		string mods = Path.Combine(_home, "Mods");
		int folders = Directory.GetDirectories(mods).Length;
		string slash = Path.Combine(Mod("slash", "t/slash", "1.0.0"), "t-slash") + Path.DirectorySeparatorChar;
		Check(Tmm("install", slash) == 0 && Installed("t/slash") == "1.0.0" && Directory.GetDirectories(mods).Length == folders + 1 && Tmm("install", slash, "--yes") == 0
			&& Installed("t/pack-a") != null, "a mod folder given with a trailing backslash goes into a folder of its own, twice");
		foreach ((string name, string id) in new[] { ("", "t/no-name"), (".", "t/dot"), ("..", "t/dots"), (" ", "t/space"), ("CON", "t/device"), ("..\\\\..\\\\x", "t/path") })
		{
			folders = Directory.GetDirectories(mods).Length;
			int files = Directory.GetFiles(mods).Length;
			Check(Tmm("install", RootZip("Odd name", $$"""{"identifier":"{{id}}","version":"1.0.0","name":"{{name}}"}""")) == 0 && Directory.GetDirectories(mods).Length == folders + 1
				&& Directory.GetFiles(mods).Length == files && Directory.GetDirectories(_home).Length == 1 && Installed("t/pack-a") != null, $"a mod named \"{name}\" goes into a folder of its own");
			Tmm("uninstall", id, "--yes");
		}
		string kept = string.Join(",", Directory.GetDirectories(Path.Combine(_data, "previous")).Order());
		foreach (string id in new[] { ".", ".." })
		{
			string zip = RootZip("Bad id", $$"""{"identifier":"{{id}}","version":"1.0.0","name":"Bad id"}""");
			Check(Tmm("install", zip) == 0 && Tmm("install", zip, "--yes") == 0 && Tmm("uninstall", "Bad id", "--yes") == 0 && string.Join(",", Directory.GetDirectories(Path.Combine(_data, "previous")).Order()) == kept
				&& File.Exists(StateStore.FilePath), $"an identifier of \"{id}\" leaves the other kept copies alone");
		}

		// A failure part-way: everything as it was.
		Tmm("enable", "t/pack-a");
		string all = Everything();
		string p3 = Mod("p3", "t/pack-a", "3.0.0");
		Mod("p3", "t/pack-b", "3.0.0");
		Mod("p3", "t/pack-d", "3.0.0");
		string inUse = Path.Combine(mods, "t-pack-d", "data.txt");
		Check(WhileInUse(inUse, "install", p3) == Commands.Failed && _out.Contains("put back"), "a file in use in the third mod of a pack: the install fails and says so");
		Check(Everything() == all && WorkLeft() == 0, "and every mod, kept copy, archive and setting is as before");
		Check(WhileInUse(Path.Combine(_data, "src", "p3", "t-pack-d", "data.txt"), "install", p3) == Commands.Failed && Everything() == all && WorkLeft() == 0, "a new file that can't be read: the same");
		string settings = File.ReadAllText(Path.Combine(_data, "settings.json"));
		File.WriteAllText(Path.Combine(_data, "settings.json"), settings.Replace("archive", "log.txt"));
		Check(Tmm("install", p3) == Commands.Failed && Everything() == all && WorkLeft() == 0, "an archive folder that can't be used: the same");
		File.WriteAllText(Path.Combine(_data, "settings.json"), settings);
		Check(WhileInUse(inUse, "uninstall", "t/pack-a", "--yes") == Commands.Failed && Everything() == all, "an uninstall that fails: the same");
		Check(Tmm("install", p3) == 0 && Installed("t/pack-d") == "3.0.0" && Installed("t/pack-a") == "3.0.0", "and with nothing in the way it installs");
		all = Everything();
		Check(WhileInUse(inUse, "rollback", "t/pack-a") == Commands.Failed && Everything() == all, "a roll back that fails: the same");
		Check(Tmm("rollback", "t/pack-a") == 0 && Installed("t/pack-d") == "2.0.0", "and then it rolls back");

		// Uninstalling a test build keeps a copy: the archive is the release's.
		Tmm("install", Mod("ut1", "t/tested", "1.0.0"));
		Tmm("install", "--test", Mod("ut2", "t/tested", "1.1.0"));
		Check(Tmm("uninstall", "t/tested") == Commands.Question && _out.Contains("test build is kept") && Tmm("uninstall", "t/tested", "--yes") == 0
			&& ModManifest.ReadFolder(Path.Combine(_data, "previous", "t_tested"))?.Version == "1.1.0", "uninstalling a test build keeps a copy of it");

		// Links, versions and paths from outside.
		Check(NxmLink.Parse("nxm://railroader/mods/99999999999/files/1") == null && NxmLink.Parse("nxm://railroader/mods/1/files/2 --x") == null && NxmLink.Parse("nxm://railroader/mods/1/files/2?key=a\"b") == null
			&& NxmLink.Parse("nxm://railroader/mods/1862/files/11514?key=ab_c-1&expires=1700000000&user_id=5") is { ModId: 1862, FileId: 11514, Key: "ab_c-1", Expires: "1700000000" }
			&& NxmLink.Parse("nxm://railroader/mods/1862/files/11514") is { Key: null }, "odd nxm links are refused, real ones read");
		Check(Versions.Compare(new string('9', 60), "1.0") > 0 && Versions.Compare("1.0", "1.0.0") == 0 && Versions.Compare("0.10", "0.9") > 0 && Versions.Compare("1.٣", "1") == 0, "versions with very long or foreign digits compare");
		Check(Files.IsInside(@"a\b.txt") && !Files.IsInside(@"..\x") && !Files.IsInside(@"a\..\..\x") && !Files.IsInside(@"C:\x") && !Files.IsInside(@"\x") && !Files.IsInside("C:x"), "add-on paths outside the mod folder are refused");

		// The tool's own files, damaged.
		string state = StateStore.FilePath, good = File.ReadAllText(state);
		int count = StateStore.Load().Packages.Count;
		StateStore.Load().Save();
		File.WriteAllText(state, good[..(good.Length / 2)]);
		Check(Tmm("list") == 0 && _out.Contains("couldn't be read") && StateStore.Load().Packages.Count == count && File.Exists(state + ".corrupt"), "a damaged package list: the copy before it is used, and it says so");
		File.WriteAllText(state, good);
		File.WriteAllText(Path.Combine(_data, "settings.json"), "{ \"HomeDir\": ");
		Check(Tmm("status") == Commands.Failed && _out.Contains("settings can't be read"), "damaged settings: nothing is done in a home folder nobody chose");
		File.WriteAllText(Path.Combine(_data, "settings.json"), settings);
		Tmm("status");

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
