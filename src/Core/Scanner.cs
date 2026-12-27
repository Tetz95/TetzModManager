using System.Diagnostics;

namespace TetzModManager;

/// <summary>One installed mod folder.</summary>
public sealed class InstalledMod
{
	public required ModManifest Manifest { get; init; }
	public required string Folder { get; init; }
	public string FolderName => Path.GetFileName(Folder);
	public string Key => Manifest.Key;
	/// <summary>Deployed by Vortex (it leaves a __folder_managed_by_vortex marker).</summary>
	public bool VortexManaged { get; init; }
	public bool HasManifest { get; init; } = true;
	public bool InPreferences { get; set; }
	/// <summary>The game will load it (see <see cref="LoadRules"/>).</summary>
	public bool Loads { get; set; }
	/// <summary>The loaded mods that require it, by name.</summary>
	public List<string> RequiredBy { get; } = [];
	/// <summary>A loaded mod requires it: the game loads it whatever Preferences.json says, and keeps no entry for it.</summary>
	public bool LoadedAsDependency => Loads && RequiredBy.Count > 0;
	/// <summary>Why the game won't load it, when it won't.</summary>
	public string? NotLoaded { get; set; }
	/// <summary>It's only switched off: the reason is shown, but isn't a warning.</summary>
	public bool OffByChoice { get; set; }
	/// <summary>Enabling it isn't enough: something it needs is missing, or it conflicts with a loaded mod.</summary>
	public bool CannotLoad { get; set; }
	public bool? Enabled { get; set; }
	public string? PreferencesVersion { get; set; }
	public List<string> Notes { get; } = [];
	/// <summary>The folder of the user's own edits to this mod (Settings.LocalEditsDir), when there is one.</summary>
	public string? LocalEdit { get; set; }
}

/// <summary>A package as installed: its record (null for a mod no package claims) and its mods in Mods.</summary>
public sealed class InstalledPackage
{
	public PackageRecord? Record { get; init; }
	public List<InstalledMod> Members { get; } = [];
	/// <summary>Members the record lists that aren't in Mods.</summary>
	public List<string> Missing { get; } = [];
	/// <summary>Members another installed package carries too (a bundled library).</summary>
	public HashSet<string> Shared { get; } = new(StringComparer.OrdinalIgnoreCase);
	public InstalledMod? Primary { get; set; }
	public List<string> Notes { get; } = [];

	public string Id => Record?.Id ?? "mod:" + Members[0].Key;
	public string Name => Record?.Name ?? Primary?.Manifest.Name ?? Record?.NexusFileName ?? "(empty package)";
	public string Version => Primary?.Manifest.Version ?? "";
	public string Author => Primary?.Manifest.Author ?? "";

	/// <summary>The installed version as Nexus numbers it.</summary>
	public string InstalledVersion => Record?.InstalledNexusVersion ?? Version;

	public bool UpdateAvailable =>
		Record?.LatestVersion is string latest
		&& !Record.NewerThanNexus
		&& !(Record.LatestFileId != null && Record.LatestFileId == Record.NexusFileId)
		&& (Record.LatestIsNewer ?? Versions.Compare(latest, InstalledVersion) > 0);

	/// <summary>The newest file time (UTC) in the package's own mod folders (all members when it has none of its own).</summary>
	public DateTime? NewestFile()
	{
		DateTime? newest = null;
		foreach (InstalledMod m in Own.Any() ? Own : Members)
		{
			if (!Directory.Exists(m.Folder))
			{
				continue;
			}
			foreach (string f in Directory.EnumerateFiles(m.Folder, "*", SearchOption.AllDirectories))
			{
				if (Path.GetFileNameWithoutExtension(f).EndsWith(')') && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(f), @" ?\(\d+\)$"))
				{
					continue; // a restore's or sync's duplicate ("Info(1).json"), not part of the build
				}
				DateTime t = File.GetLastWriteTimeUtc(f);
				if (newest == null || t > newest)
				{
					newest = t;
				}
			}
		}
		return newest;
	}

	/// <summary>Members the package controls on its own (not bundled libraries others share).</summary>
	public IEnumerable<InstalledMod> Own => Members.Where(m => !Shared.Contains(m.Key));
}

public sealed record ScanResult(List<InstalledMod> Mods, List<InstalledPackage> Packages);

public static class Game
{
	public static bool IsRunning(Settings s)
	{
		// (Asked every 3 seconds: undisposed, each answer left a process handle open.)
		Process[] found = Process.GetProcessesByName(s.GameProcess);
		foreach (Process p in found)
		{
			p.Dispose();
		}
		return found.Length > 0;
	}

	public static void EnsureClosed(Settings s)
	{
		if (IsRunning(s))
		{
			throw new InvalidOperationException("Railroader is running: close it first (mods and Preferences.json can't be changed while it runs).");
		}
	}
}

public static class Scanner
{
	public const string VortexMarker = "__folder_managed_by_vortex";

	public static List<InstalledMod> ScanMods(Settings settings, Preferences? prefs)
	{
		List<InstalledMod> mods = [];
		if (!Directory.Exists(settings.ModsDir))
		{
			return mods;
		}
		foreach (string dir in Directory.EnumerateDirectories(settings.ModsDir).Order(StringComparer.OrdinalIgnoreCase))
		{
			ModManifest? m = ModManifest.ReadFolder(dir);
			bool vortex = File.Exists(Path.Combine(dir, VortexMarker));
			InstalledMod mod = m != null
				? new InstalledMod { Manifest = m, Folder = dir, VortexManaged = vortex }
				: new InstalledMod
				{
					Manifest = new ModManifest("folder:" + Path.GetFileName(dir), null, Path.GetFileName(dir), "", "", "", null, false, [], [], []),
					Folder = dir,
					VortexManaged = vortex,
					HasManifest = false,
				};
			if (!mod.HasManifest)
			{
				mod.Notes.Add(ModManifest.FindFile(dir) != null ? "Info.json can't be read" : "No Info.json");
			}
			if (prefs != null && m?.Identifier is string id)
			{
				mod.InPreferences = prefs.Find(id) != null;
				mod.Enabled = prefs.Enabled(id);
				mod.PreferencesVersion = prefs.Version(id);
			}
			if (!string.IsNullOrWhiteSpace(settings.LocalEditsDir) && Path.GetFullPath(Path.Combine(settings.LocalEditsDir, mod.FolderName)) is string edit && Directory.Exists(edit))
			{
				mod.LocalEdit = edit;
				mod.Notes.Add($"your local edit in {edit}: an update replaces it");
			}
			mods.Add(mod);
		}
		if (prefs != null)
		{
			LoadRules.Apply(mods, prefs, Path.Combine(Path.GetDirectoryName(settings.ModsDir) ?? "", "ModDev"), Steam.GameVersion());
		}
		AddModNotes(mods);
		return mods;
	}

	public static ScanResult Scan(Settings settings, Preferences? prefs, StateStore state)
	{
		List<InstalledMod> mods = ScanMods(settings, prefs);
		return new ScanResult(mods, BuildPackages(mods, state));
	}

	public static List<InstalledPackage> BuildPackages(List<InstalledMod> mods, StateStore state)
	{
		Dictionary<string, InstalledMod> byKey = mods.GroupBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
		List<InstalledPackage> packages = [];
		HashSet<string> claimed = new(StringComparer.OrdinalIgnoreCase);
		foreach (PackageRecord r in state.Packages)
		{
			InstalledPackage p = new() { Record = r };
			foreach (string key in r.Members)
			{
				if (byKey.TryGetValue(key, out InstalledMod? m))
				{
					p.Members.Add(m);
					claimed.Add(key);
				}
				else
				{
					p.Missing.Add(key);
				}
			}
			packages.Add(p);
		}
		// Shared: a member another package with installed members carries too.
		foreach (InstalledPackage p in packages)
		{
			foreach (InstalledMod m in p.Members)
			{
				if (packages.Any(o => o != p && o.Members.Contains(m)))
				{
					p.Shared.Add(m.Key);
				}
			}
		}
		foreach (InstalledMod m in mods.Where(m => !claimed.Contains(m.Key)))
		{
			InstalledPackage p = new();
			p.Members.Add(m);
			packages.Add(p);
		}
		foreach (InstalledPackage p in packages)
		{
			p.Primary = ChoosePrimary(p);
			AddPackageNotes(p, byKey);
		}
		return packages;
	}

	/// <summary>
	/// The mod a package is named after: one of its own mods (not a bundled library), the one most of its other mods
	/// require (SCOLD's scold), else the one whose name is closest to the archive's.
	/// </summary>
	private static InstalledMod? ChoosePrimary(InstalledPackage p)
	{
		List<InstalledMod> own = p.Own.ToList();
		List<InstalledMod> pool = own.Count > 0 ? own : p.Members;
		if (pool.Count <= 1)
		{
			return pool.FirstOrDefault();
		}
		string hint = Normalize(p.Record?.SourceName ?? p.Record?.NexusFileName ?? Path.GetFileNameWithoutExtension(p.Record?.Archive ?? ""));
		return pool
			.OrderByDescending(m => Math.Max(Similarity(Normalize(m.Manifest.Name), hint), Similarity(Normalize(m.FolderName), hint)))
			.ThenByDescending(m => pool.Count(o => o != m && o.Manifest.Required.Any(d => string.Equals(ModManifest.SplitDependency(d).Id, m.Manifest.Identifier, StringComparison.OrdinalIgnoreCase))))
			.ThenBy(m => m.Manifest.Name.Length)
			.First();
	}

	internal static string Normalize(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

	/// <summary>How well a mod's name matches the archive's: "GP40" in "Experimental Only GP40", "SCOLD LOAD ID" vs "SCOLD 1.0.8".</summary>
	internal static int Similarity(string name, string hint)
	{
		if (name.Length == 0 || hint.Length == 0)
		{
			return 0;
		}
		if (hint.Contains(name))
		{
			return name.Length;
		}
		if (name.Contains(hint))
		{
			return hint.Length;
		}
		return CommonPrefix(name, hint);
	}

	private static int CommonPrefix(string a, string b)
	{
		int n = 0;
		while (n < a.Length && n < b.Length && a[n] == b[n])
		{
			n++;
		}
		return n;
	}

	private static void AddPackageNotes(InstalledPackage p, Dictionary<string, InstalledMod> byKey)
	{
		bool many = p.Members.Count > 1;
		foreach (InstalledMod m in p.Members)
		{
			foreach (string n in m.Notes)
			{
				p.Notes.Add(many ? $"{m.Manifest.Name}: {n}" : n);
			}
		}
		foreach (string key in p.Missing)
		{
			p.Notes.Add($"{key} is part of this package but not in Mods");
		}
		if (p.Record != null)
		{
			if (p.Record.TestMods.Count > 0)
			{
				p.Notes.Add("A test build" + (p.Record.TestMods.Any(Installer.HasPrevious) ? ": Roll back puts the copy from before it back" : ""));
			}
			foreach (string key in p.Record.Overlays.Keys.Where(k => !byKey.ContainsKey(k)))
			{
				p.Notes.Add($"Add-on for {key}, which isn't installed");
			}
		}
	}

	private static void AddModNotes(List<InstalledMod> mods)
	{
		// The same mod twice, under different folder names.
		foreach (IGrouping<string, InstalledMod> g in mods.Where(m => m.HasManifest).GroupBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
		{
			foreach (InstalledMod mod in g)
			{
				string others = string.Join(", ", g.Where(o => o != mod).Select(o => $"\"{o.FolderName}\" ({o.Manifest.Version})"));
				mod.Notes.Add($"Duplicate: same mod also in {others}");
			}
		}

		foreach (InstalledMod mod in mods)
		{
			if (mod.NotLoaded != null && !mod.OffByChoice)
			{
				mod.Notes.Insert(0, mod.NotLoaded);
			}
			if (mod.InPreferences && mod.PreferencesVersion != null && mod.PreferencesVersion != mod.Manifest.Version)
			{
				mod.Notes.Add($"Preferences.json says {mod.PreferencesVersion}");
			}
			foreach (string dep in mod.Manifest.Required)
			{
				(string depId, string constraint) = ModManifest.SplitDependency(dep);
				if (depId == "rr/game" && constraint.StartsWith("==", StringComparison.Ordinal))
				{
					mod.Notes.Add($"Pinned to game {constraint[2..].Trim()}");
				}
			}
		}
	}
}
