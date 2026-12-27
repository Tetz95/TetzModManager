using System.Text.Encodings.Web;
using System.Text.Json;

namespace TetzModManager.Cli;

/// <summary>
/// The command line tool (tmm.exe): the window's jobs without the window, for scripts. It never answers a question by
/// itself: what the window would ask about is printed, and the exit code is <see cref="Question"/> until the option
/// that answers it is given. Changes take the lock the window uses too (WorkLock).
/// </summary>
public sealed class Commands
{
	public const int Ok = 0, Failed = 1, Usage = 2, Question = 3, GameRunning = 4, Busy = 5;

	private const string Help = """
		tmm: Tetz's Mod Manager on the command line

		  tmm status                     home folder, game, counts, and what needs a look
		  tmm list [text]                installed packages (--updates, --notes, --off, --test)
		  tmm info <mod>                 one package in full
		  tmm check                      ask Nexus for updates
		  tmm install <source>...        an archive, a folder or an nxm:// link
		        --test                   a test build: not archived; roll back returns to the release
		        --separate               each mod of a bundle as its own package
		        --leftovers keep|remove  the installed mods the new file no longer carries
		        --dry-run                only say what it would do
		  tmm update <mod>... | --all    download and install updates from Nexus (--dry-run)
		  tmm rollback <mod>             put back the copy from before the last install
		  tmm enable|disable <mod>...    a package, or one mod by its identifier
		  tmm uninstall <mod>            lists what goes; --yes does it
		  tmm sync                       give Preferences.json the installed versions

		  --json   status, list, info and check as JSON
		  --yes    go ahead where the window would ask
		  --wait N seconds to wait for another job to finish (30)

		<mod> is an identifier, a package or folder name, or any part of one that fits only one package.
		Exit codes: 0 done, 1 failed, 2 wrong command or mod, 3 needs an answer (nothing done for that one),
		4 Railroader is running, 5 another job has the lock.
		""";

	private static readonly Dictionary<string, string[]> Options = new()
	{
		["status"] = ["--json"],
		["list"] = ["--json", "--updates", "--notes", "--off", "--test"],
		["info"] = ["--json"],
		["check"] = ["--json", "--wait"],
		["install"] = ["--test", "--separate", "--leftovers", "--dry-run", "--yes", "--wait"],
		["update"] = ["--all", "--leftovers", "--dry-run", "--yes", "--wait"],
		["rollback"] = ["--wait"],
		["enable"] = ["--wait"],
		["disable"] = ["--wait"],
		["uninstall"] = ["--yes", "--wait"],
		["sync"] = ["--wait"],
	};

	private static readonly JsonSerializerOptions Json = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	private sealed class Stop(int code, string message) : Exception(message)
	{
		public int Code => code;
	}

	private readonly TextWriter _out;
	private readonly TextWriter _err;
	private readonly Settings _settings = Settings.Load();
	private readonly HashSet<string> _flags = [];
	private readonly List<string> _names = [];
	private string? _leftovers;
	private int _wait = 30;
	private StateStore _state = new();
	private bool _json;

	private Commands(TextWriter output, TextWriter error)
	{
		_out = output;
		_err = error;
	}

	public static async Task<int> Run(string[] args, TextWriter output, TextWriter error)
	{
		if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "/?")
		{
			output.WriteLine(Help);
			return args.Length == 0 ? Usage : Ok;
		}
		if (args[0] is "--version" or "version")
		{
			output.WriteLine(ManagerUpdate.Current);
			return Ok;
		}
		Commands c = new(output, error);
		try
		{
			return await c.Go(args[0], args[1..]);
		}
		catch (Stop s)
		{
			error.WriteLine(s.Message);
			return s.Code;
		}
		catch (Exception e)
		{
			c.Log("Failed: " + e.Message, error);
			return Failed;
		}
	}

	private async Task<int> Go(string command, string[] args)
	{
		if (!Options.TryGetValue(command, out string[]? options))
		{
			throw new Stop(Usage, $"No command \"{command}\". \"tmm help\" lists them.");
		}
		Read(command, args, options);
		SayProblem();
		if (_settings.Unreadable)
		{
			// With the defaults it would work on Documents\Railroader, whatever the home folder was set to.
			throw new Stop(Failed, "The manager's settings can't be read, so which home folder to work on isn't known. Open the manager's Settings and save them.");
		}
		switch (command)
		{
			case "status":
				Load();
				return Status();
			case "list":
				Load();
				return List();
			case "info":
				Load();
				return Info(Find(One("info")));
		}
		// Everything below changes something. Checked before the lock (the usual reason to refuse) and again by Core.
		bool dry = _flags.Contains("--dry-run");
		if (command != "check" && !dry && Game.IsRunning(_settings))
		{
			throw new Stop(GameRunning, "Railroader is running: close it first (mods and Preferences.json aren't changed while it runs).");
		}
		OldWindow();
		using WorkLock held = await WorkLock.Take($"the command line (tmm {command})", TimeSpan.FromSeconds(_wait), who => _err.WriteLine($"Waiting for {who}..."))
			?? throw new Stop(Busy, $"{WorkLock.Holder() ?? "Another job"} is changing mods (or asking something). Nothing done.");
		Load();
		return command switch
		{
			"check" => await Check(),
			"install" => await Install(),
			"update" => await Update(),
			"rollback" => RollBack(),
			"enable" => Enable(true),
			"disable" => Enable(false),
			"uninstall" => Uninstall(),
			_ => Sync(),
		};
	}

	private void Read(string command, string[] args, string[] options)
	{
		for (int i = 0; i < args.Length; i++)
		{
			string a = args[i];
			if (!a.StartsWith("--", StringComparison.Ordinal))
			{
				_names.Add(a);
				continue;
			}
			if (!options.Contains(a))
			{
				throw new Stop(Usage, $"\"tmm {command}\" has no option {a}.");
			}
			if (a is "--wait" or "--leftovers")
			{
				string value = ++i < args.Length ? args[i] : "";
				if (a == "--wait" ? !int.TryParse(value, out _wait) || _wait < 0 : value is not ("keep" or "remove"))
				{
					throw new Stop(Usage, a == "--wait" ? "--wait needs a number of seconds." : "--leftovers needs keep or remove.");
				}
				_leftovers = a == "--leftovers" ? value : _leftovers;
			}
			_flags.Add(a);
		}
		_json = _flags.Contains("--json");
	}

	/// <summary>A window from before 0.4.0 doesn't use the lock and would write its own package list over ours.</summary>
	private static void OldWindow()
	{
		if (!OperatingSystem.IsWindows() || !Mutex.TryOpenExisting(WorkLock.SingleMutex, out Mutex? window))
		{
			return;
		}
		window.Dispose();
		if (Mutex.TryOpenExisting(WorkLock.WindowMutex, out Mutex? uses))
		{
			uses.Dispose();
			return;
		}
		throw new Stop(Busy, "An older version of the manager's window is open. Close it first: it doesn't know about changes made here.");
	}

	private void Load()
	{
		_state = StateStore.Load();
		SayProblem();
	}

	private void SayProblem()
	{
		if (Settings.TakeProblem() is string problem)
		{
			Log("! " + problem, _err);
		}
	}

	private ScanResult Scan() => Scanner.Scan(_settings, Preferences.Load(_settings.PreferencesPath), _state);

	/// <summary>Printed, and added to the window's log file.</summary>
	private void Log(string line) => Log(line, _json ? _err : _out);

	private void Log(string line, TextWriter to)
	{
		to.WriteLine(line);
		try
		{
			Directory.CreateDirectory(Settings.DataDir);
			File.AppendAllText(Path.Combine(Settings.DataDir, "log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [tmm] {line}{Environment.NewLine}");
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
	}

	// ---- finding packages ----

	private string One(string command) =>
		_names.Count == 1 ? _names[0] : throw new Stop(Usage, $"\"tmm {command}\" takes one mod.");

	private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

	private static bool Shown(InstalledPackage p) => p.Members.Count > 0 || p.Record?.IsAddOn == true || p.Missing.Count > 0;

	/// <summary>The package a name means: an exact identifier, name or folder first, then a part of one, if only one package fits.</summary>
	private InstalledPackage Find(string name)
	{
		List<InstalledPackage> all = Scan().Packages.Where(Shown).ToList();
		Func<InstalledPackage, bool>[] tries =
		[
			p => Same(p.Id, name) || Same(p.Name, name) || p.Own.Any(m => Same(m.Key, name) || Same(m.FolderName, name)),
			p => p.Members.Any(m => Same(m.Key, name) || Same(m.FolderName, name) || Same(m.Manifest.Name, name)),
			p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || p.Own.Any(m => m.Key.Contains(name, StringComparison.OrdinalIgnoreCase)
				|| m.FolderName.Contains(name, StringComparison.OrdinalIgnoreCase) || m.Manifest.Name.Contains(name, StringComparison.OrdinalIgnoreCase)),
		];
		foreach (Func<InstalledPackage, bool> fits in tries)
		{
			List<InstalledPackage> found = all.Where(fits).ToList();
			if (found.Count == 1)
			{
				return found[0];
			}
			if (found.Count > 1)
			{
				throw new Stop(Usage, $"\"{name}\" fits {found.Count} packages:\n" + string.Join("\n", found.Take(15).Select(p => $"  {p.Name} ({p.Members.FirstOrDefault()?.Key ?? p.Id})")));
			}
		}
		throw new Stop(Usage, $"No installed package fits \"{name}\".");
	}

	// ---- reading ----

	private static string On(InstalledPackage p) => p.Members.Count == 0 ? "" : p.Members.All(m => m.Loads) ? "on" : p.Members.Any(m => m.Loads) ? "part" : "off";

	private static object Data(InstalledPackage p) => new
	{
		p.Id,
		p.Name,
		Version = p.InstalledVersion,
		p.Author,
		State = On(p),
		Update = p.UpdateAvailable ? p.Record!.LatestVersion : null,
		TestBuild = p.Record?.TestMods.Count > 0,
		NexusModId = p.Record?.NexusModId,
		NexusFileId = p.Record?.NexusFileId,
		LatestFileId = p.Record?.LatestFileId,
		Archive = p.Record?.Archive,
		p.Record?.InstalledAt,
		CanRollBack = p.Members.Any(m => Installer.HasPrevious(m.Key)),
		p.Notes,
		Mods = p.Members.Select(m => new
		{
			Identifier = m.Key,
			m.Manifest.Name,
			m.Manifest.Version,
			m.Folder,
			m.Loads,
			m.Enabled,
			m.PreferencesVersion,
			Shared = p.Shared.Contains(m.Key),
			m.RequiredBy,
			m.NotLoaded,
		}),
	};

	private void Print(object data) => _out.WriteLine(JsonSerializer.Serialize(data, Json));

	private static List<InstalledMod> Mismatched(ScanResult scan) => scan.Mods.Where(m => m.InPreferences && m.PreferencesVersion != m.Manifest.Version).ToList();

	private int Status()
	{
		ScanResult scan = Scan();
		List<InstalledPackage> shown = scan.Packages.Where(Shown).ToList();
		List<InstalledPackage> updates = shown.Where(p => p.UpdateAvailable).ToList(), tests = shown.Where(p => p.Record?.TestMods.Count > 0).ToList();
		List<InstalledMod> wrong = Mismatched(scan);
		bool running = Game.IsRunning(_settings);
		string? holder = WorkLock.Holder();
		if (_json)
		{
			Print(new
			{
				Manager = ManagerUpdate.Current.ToString(),
				Home = _settings.GameHome,
				GameRunning = running,
				LockedBy = holder,
				Packages = shown.Count,
				Mods = scan.Mods.Count,
				Loading = scan.Mods.Count(m => m.Loads),
				_settings.LastUpdateCheck,
				Updates = updates.Select(p => new { p.Name, Installed = p.InstalledVersion, Latest = p.Record!.LatestVersion }),
				TestBuilds = tests.Select(p => new { p.Name, p.Version }),
				VersionMismatches = wrong.Select(m => new { Identifier = m.Key, Installed = m.Manifest.Version, Preferences = m.PreferencesVersion }),
			});
			return Ok;
		}
		_out.WriteLine($"Home:     {_settings.GameHome}");
		_out.WriteLine($"Game:     {(running ? "RUNNING (nothing can be changed)" : "closed")}");
		if (holder != null)
		{
			_out.WriteLine($"Busy:     {holder}");
		}
		_out.WriteLine($"Mods:     {shown.Count} packages, {scan.Mods.Count} mod folders, {scan.Mods.Count(m => m.Loads)} enabled");
		_out.WriteLine($"Updates:  {updates.Count} (checked {(_settings.LastUpdateCheck is DateTime t ? t.ToString("yyyy-MM-dd HH:mm") : "never")})");
		foreach (InstalledPackage p in updates)
		{
			_out.WriteLine($"  {p.Name}  {p.InstalledVersion} -> {p.Record!.LatestVersion}");
		}
		foreach (InstalledPackage p in tests)
		{
			_out.WriteLine($"Test build: {p.Name} {p.Version}");
		}
		foreach (InstalledMod m in wrong)
		{
			_out.WriteLine($"Version mismatch: {m.Key} is {m.Manifest.Version}, Preferences.json says {m.PreferencesVersion} (\"tmm sync\" fixes it)");
		}
		return Ok;
	}

	private int List()
	{
		string? text = _names.Count > 1 ? throw new Stop(Usage, "\"tmm list\" takes one text to look for (in quotes when it has spaces).") : _names.FirstOrDefault();
		List<InstalledPackage> rows = Scan().Packages.Where(Shown)
			.Where(p => text == null || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || p.Author.Contains(text, StringComparison.OrdinalIgnoreCase)
				|| p.Members.Any(m => m.Key.Contains(text, StringComparison.OrdinalIgnoreCase) || m.FolderName.Contains(text, StringComparison.OrdinalIgnoreCase)
					|| m.Manifest.Name.Contains(text, StringComparison.OrdinalIgnoreCase)))
			.Where(p => !_flags.Contains("--updates") || p.UpdateAvailable)
			.Where(p => !_flags.Contains("--notes") || p.Notes.Count > 0)
			.Where(p => !_flags.Contains("--off") || On(p) is "off" or "part")
			.Where(p => !_flags.Contains("--test") || p.Record?.TestMods.Count > 0)
			.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
		if (_json)
		{
			Print(rows.Select(Data));
			return Ok;
		}
		foreach (InstalledPackage p in rows)
		{
			_out.WriteLine($"{On(p),-4} {p.Name}  {p.InstalledVersion}{(p.UpdateAvailable ? $" -> {p.Record!.LatestVersion}" : "")}  [{p.Primary?.Key ?? p.Members.FirstOrDefault()?.Key ?? "add-on"}]"
				+ (p.Members.Count > 1 ? $" {p.Members.Count} mods" : ""));
			if (_flags.Contains("--notes"))
			{
				p.Notes.ForEach(n => _out.WriteLine($"       {n}"));
			}
		}
		_out.WriteLine($"{rows.Count} packages");
		return Ok;
	}

	private int Info(InstalledPackage p)
	{
		if (_json)
		{
			Print(Data(p));
			return Ok;
		}
		_out.WriteLine($"{p.Name} {p.InstalledVersion}{(p.Author.Length > 0 ? $" by {p.Author}" : "")}");
		if (p.Record is PackageRecord r)
		{
			if (r.NexusModId != null)
			{
				_out.WriteLine($"  Nexus:   https://www.nexusmods.com/{NexusClient.GameDomain}/mods/{r.NexusModId} file {r.NexusFileId?.ToString() ?? "unknown"}, newest {r.LatestVersion ?? "not checked"}");
			}
			_out.WriteLine($"  Archive: {r.Archive ?? "none"}");
		}
		foreach (InstalledMod m in p.Members)
		{
			_out.WriteLine($"  {(m.Loads ? "on " : "off")} {m.Key} {m.Manifest.Version}  \"{m.FolderName}\"{(p.Shared.Contains(m.Key) ? " (shared)" : "")}{(Installer.HasPrevious(m.Key) ? " (can roll back)" : "")}");
		}
		p.Notes.ForEach(n => _out.WriteLine($"  ! {n}"));
		return Ok;
	}

	// ---- changing ----

	private async Task<int> Check()
	{
		if (_names.Count > 0)
		{
			throw new Stop(Usage, "\"tmm check\" checks everything.");
		}
		ScanResult scan = Scan();
		int n = await Ask(scan.Packages);
		_settings.LastUpdateCheck = DateTime.Now;
		_settings.Save();
		if (_json)
		{
			Print(scan.Packages.Where(p => p.UpdateAvailable).Select(Data));
		}
		else
		{
			Log(n == 0 ? "Everything is up to date." : $"{n} updates.");
		}
		return Ok;
	}

	private async Task<int> Ask(IReadOnlyList<InstalledPackage> packages)
	{
		using NexusPublicClient nexus = new();
		return await Updates.Check(nexus, _state, packages, l => Log(l));
	}

	private NexusClient Nexus() => new(_settings.ReadNexusKey()
		?? throw new Stop(Failed, "Downloading from Nexus needs your API key (set its file in the manager's Settings)."));

	private async Task<int> Install()
	{
		if (_names.Count == 0)
		{
			throw new Stop(Usage, "\"tmm install\" needs an archive, a folder or an nxm:// link.");
		}
		// All sources are looked at first: a typo in the second must not leave the first half done.
		foreach (string s in _names)
		{
			if (s.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase)
				? NxmLink.Parse(s) is not NxmLink link || link.Game != NexusClient.GameDomain
				: !File.Exists(s) && !Directory.Exists(s))
			{
				throw new Stop(Usage, $"Not an archive, a folder or a Railroader nxm link: {s}");
			}
		}
		int result = Ok;
		foreach (string s in _names)
		{
			if (NxmLink.Parse(s) is NxmLink link)
			{
				using NexusClient nexus = Nexus();
				result = Math.Max(result, await Download(nexus, link.ModId, link.FileId, link.Key, link.Expires));
			}
			else
			{
				result = Math.Max(result, InstallFile(Path.GetFullPath(s), null));
			}
		}
		return result;
	}

	private async Task<int> Download(NexusClient nexus, int mod, int file, string? key, string? expires)
	{
		(string path, NexusSource source) = await nexus.Fetch(mod, file, key, expires, l => Log(l));
		try
		{
			return InstallFile(path, source);
		}
		finally
		{
			File.Delete(path);
		}
	}

	private int InstallFile(string path, NexusSource? nexus)
	{
		ScanResult installed = Scan();
		using InstallPlan plan = Installer.Plan(_settings, path, installed, _state, nexus?.ModId, nexus?.DisplayName, nexus?.FileId);
		string file = Path.GetFileName(path.TrimEnd('\\', '/'));
		if (_flags.Contains("--separate"))
		{
			return Separately(file, plan, installed);
		}
		InstallReview review = InstallReview.Of(plan, installed);
		Log($"{file}: {review.Header}");
		review.Lines.ForEach(l => _out.WriteLine("  " + l));
		if (review.Leftovers.Count > 0)
		{
			_out.WriteLine($"  The new file no longer carries {plan.Leftovers.Count} of the installed mods:");
			review.Leftovers.ForEach(l => _out.WriteLine("  " + l));
		}
		if (_flags.Contains("--dry-run"))
		{
			_out.WriteLine(review.Leftovers.Count > 0 ? "Would need --leftovers keep or --leftovers remove." : review.Ask ? "Would need --yes." : "Nothing to ask about.");
			return Ok;
		}
		// The window's question about leftovers covers the rest too.
		if (review.Leftovers.Count > 0 && _leftovers == null)
		{
			return NeedsAnswer(file, "--leftovers remove uninstalls them, --leftovers keep keeps them as a package of their own");
		}
		if (review.Ask && !_flags.Contains("--yes"))
		{
			return NeedsAnswer(file, "--yes goes ahead");
		}
		Installer.Apply(_settings, _state, plan, nexus, l => Log(l), _leftovers == "remove", _flags.Contains("--test"));
		return Result(plan.Mods.Where(m => m.Action != PlanAction.Blocked).Select(m => m.Manifest.Key));
	}

	private int Separately(string file, InstallPlan plan, ScanResult installed)
	{
		if (_flags.Contains("--test"))
		{
			throw new Stop(Usage, "--separate and --test don't go together.");
		}
		List<InstallPlan> plans = Installer.Split(_settings, plan, installed, _state, out List<PlannedMod> skipped);
		try
		{
			_out.WriteLine($"{file}: each mod as its own package");
			plans.ForEach(s => _out.WriteLine("  " + InstallReview.Describe(s.Mods[0]) + (s.Package != null ? "  [its own package]" : "  [new package]")));
			skipped.ForEach(s => _out.WriteLine("  " + InstallReview.Describe(s)));
			if (plans.Count == 0)
			{
				_out.WriteLine("Nothing to install.");
				return Ok;
			}
			if (_flags.Contains("--dry-run"))
			{
				_out.WriteLine("Would need --yes.");
				return Ok;
			}
			if (!_flags.Contains("--yes"))
			{
				return NeedsAnswer(file, "--yes goes ahead");
			}
			Log($"{file}: {plans.Count} mods as separate packages");
			plans.ForEach(s => Installer.Apply(_settings, _state, s, null, l => Log(l)));
			return Result(plans.Select(s => s.Mods[0].Manifest.Key));
		}
		finally
		{
			plans.ForEach(s => s.Dispose());
		}
	}

	private int NeedsAnswer(string what, string how)
	{
		Log($"Not installed: {what}. It needs an answer: {how}.");
		return Question;
	}

	/// <summary>What the game will do with these mods now.</summary>
	private int Result(IEnumerable<string> keys)
	{
		ScanResult now = Scan();
		foreach (string key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (now.Mods.FirstOrDefault(m => Same(m.Key, key)) is not InstalledMod m)
			{
				Log($"{key} isn't in Mods after the install.");
				return Failed;
			}
			Log($"Now: {m.Manifest.Name} {m.Manifest.Version}, {(m.Loads ? "enabled" : $"not enabled{(m.NotLoaded != null ? $": {m.NotLoaded}" : "")}")}");
		}
		foreach (InstalledMod m in Mismatched(now))
		{
			Log($"Version mismatch: {m.Key} is {m.Manifest.Version}, Preferences.json says {m.PreferencesVersion}");
		}
		return Ok;
	}

	private async Task<int> Update()
	{
		bool all = _flags.Contains("--all");
		if (all == _names.Count > 0)
		{
			throw new Stop(Usage, "\"tmm update\" needs either mods or --all.");
		}
		HashSet<string> ids = all ? [] : [.. _names.Select(n => Find(n).Id)];
		List<InstalledPackage> asked = Scan().Packages.Where(p => all ? Shown(p) : ids.Contains(p.Id)).ToList();
		foreach (InstalledPackage p in asked.Where(p => !all && p.Record?.NexusModId == null))
		{
			Log($"{p.Name} isn't linked to a Nexus page.");
		}
		// Nexus limits how often it answers: not asked again about packages checked in the last quarter of an hour.
		List<InstalledPackage> old = asked.Where(p => p.Record is { NexusModId: not null } r && !(r.CheckedAt > DateTime.Now.AddMinutes(-15))).ToList();
		if (old.Count > 0)
		{
			await Ask(old);
			if (all)
			{
				_settings.LastUpdateCheck = DateTime.Now;
				_settings.Save();
			}
		}
		List<InstalledPackage> due = asked.Where(p => p.UpdateAvailable && p.Record?.LatestFileId != null).ToList();
		if (due.Count == 0)
		{
			_out.WriteLine("Nothing to update.");
			return Ok;
		}
		if (_flags.Contains("--dry-run"))
		{
			due.ForEach(p => _out.WriteLine($"{p.Name}  {p.InstalledVersion} -> {p.Record!.LatestVersion}{(p.Members.Any(m => m.LocalEdit != null) ? "  (has a local edit: needs --yes)" : "")}"));
			return Ok;
		}
		int result = Ok;
		using NexusClient nexus = Nexus();
		// Packages updated by the same Nexus file (one pack installed as separate packages): download it once.
		foreach (IGrouping<(int, int), InstalledPackage> g in due.GroupBy(p => (p.Record!.NexusModId!.Value, p.Record.LatestFileId!.Value)).ToList())
		{
			// Known before downloading: an update replaces the user's own edits.
			if (!_flags.Contains("--yes") && g.SelectMany(p => p.Members).FirstOrDefault(m => m.LocalEdit != null) is InstalledMod edited)
			{
				result = Math.Max(result, NeedsAnswer(g.First().Name, $"you have a local edit of {edited.Manifest.Name} ({edited.LocalEdit}), which the update replaces; --yes goes ahead"));
				continue;
			}
			try
			{
				result = Math.Max(result, await Download(nexus, g.Key.Item1, g.Key.Item2, null, null));
			}
			catch (Exception e) when (all && e is HttpRequestException or IOException or InvalidDataException && e is not NexusLimitException)
			{
				Log($"{g.First().Name} not updated: {e.Message}", _err);
				result = result == Question ? Question : Failed;
			}
		}
		return result;
	}

	private int RollBack()
	{
		InstalledPackage p = Find(One("rollback"));
		if (p.Record == null && !p.Members.Any(m => Installer.HasPrevious(m.Key)))
		{
			throw new Stop(Failed, $"No earlier version of {p.Name} is kept.");
		}
		Installer.RollBack(_settings, _state, p, l => Log(l));
		return Result(p.Own.Select(m => m.Key));
	}

	private int Enable(bool on)
	{
		if (_names.Count == 0)
		{
			throw new Stop(Usage, $"\"tmm {(on ? "enable" : "disable")}\" needs a mod.");
		}
		List<InstalledMod> mods = [];
		foreach (string n in _names)
		{
			InstalledPackage p = Find(n);
			// One mod of a pack by its identifier; anything else means the package.
			mods.AddRange(p.Members.Where(m => Same(m.Key, n)) is var one && one.Any() ? one : p.Own);
		}
		Log($"{(on ? "Enable" : "Disable")} {string.Join(", ", mods.Select(m => m.Manifest.Name))}");
		Installer.SetEnabled(_settings, _state, mods, on, l => Log(l));
		HashSet<string> keys = new(mods.Select(m => m.Key), StringComparer.OrdinalIgnoreCase);
		int result = Ok;
		foreach (InstalledMod m in Scan().Mods.Where(m => keys.Contains(m.Key)))
		{
			Log($"Now: {m.Manifest.Name} {(m.Loads ? "on" : "off")}"
				+ (m.Loads && !on && m.RequiredBy.Count > 0 ? $", still loaded because {string.Join(", ", m.RequiredBy)} requires it" : "")
				+ (!m.Loads && on && m.NotLoaded != null ? $": {m.NotLoaded}" : ""));
			result = m.Loads == on ? result : Failed;
		}
		return result;
	}

	private int Uninstall()
	{
		InstalledPackage p = Find(One("uninstall"));
		bool archived = p.Record?.Archive is string a && File.Exists(a);
		_out.WriteLine($"Uninstall {p.Name}:");
		foreach (InstalledMod m in p.Members)
		{
			_out.WriteLine(p.Shared.Contains(m.Key) ? $"  – {m.Manifest.Name} stays: another package uses it" : $"  • {m.Manifest.Name} (\"{m.FolderName}\")");
		}
		foreach ((string key, List<string> files) in p.Record?.Overlays ?? [])
		{
			_out.WriteLine($"  • its {files.Count} files in {key}");
		}
		foreach (InstalledMod m in p.Own.Where(m => m.RequiredBy.Count > 0))
		{
			_out.WriteLine($"  ! {m.Manifest.Name} is required by {string.Join(", ", m.RequiredBy)}, which then won't load");
		}
		_out.WriteLine(archived ? $"  Its archive stays: {p.Record!.Archive}" : "  It has no archive: a copy is kept.");
		if (archived && p.Own.Where(m => Installer.KeepsCopy(p, m)).Select(m => m.Manifest.Name).ToList() is { Count: > 0 } tests)
		{
			_out.WriteLine($"  A copy of the test build is kept: {string.Join(", ", tests)}");
		}
		if (!_flags.Contains("--yes"))
		{
			_out.WriteLine("Not done: --yes uninstalls it.");
			return Question;
		}
		Installer.Uninstall(_settings, _state, p, l => Log(l));
		return Ok;
	}

	private int Sync()
	{
		int n = Installer.SyncVersions(_settings, l => Log(l));
		if (n == 0)
		{
			_out.WriteLine("Preferences.json already has the installed versions.");
		}
		return Ok;
	}
}
