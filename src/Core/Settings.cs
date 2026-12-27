using System.Text.Json;

namespace TetzModManager;

/// <summary>User settings, kept in %APPDATA%\TetzModManager\settings.json.</summary>
public sealed class Settings
{
	/// <summary>
	/// The game's home folder (Mods, Preferences.json) when set here; blank follows the game: Steam's -homedir launch
	/// option, else Documents\Railroader.
	/// </summary>
	public string HomeDir { get; set; } = "";

	/// <summary>The home folder in use: <see cref="HomeDir"/> when set, else detected (read once per run).</summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public string GameHome => string.IsNullOrWhiteSpace(HomeDir) ? (_detected ??= Steam.DetectHome().Path) : HomeDir;

	private string? _detected;

	/// <summary>Where downloaded and installed zips are kept, at most one per mod.</summary>
	public string ArchiveDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Railroader Mod Archive");

	/// <summary>A text file holding the Nexus Mods API key (never shown or logged).</summary>
	public string NexusKeyFile { get; set; } = "";

	/// <summary>Vortex's download folder for Railroader, read once to link installed mods to Nexus.</summary>
	public string VortexDownloadsDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vortex", "downloads", "railroader");

	/// <summary>The nxm handler command that was registered before ours (Vortex's), for links of other games.</summary>
	public string PreviousNxmCommand { get; set; } = "";

	/// <summary>The game's process name, checked before anything in Mods or Preferences.json is changed.</summary>
	public string GameProcess { get; set; } = "Railroader";

	/// <summary>Check Nexus for mod updates when the manager opens, and every <see cref="CheckUpdatesEveryHours"/> while it's open.</summary>
	public bool AutoCheckUpdates { get; set; } = true;

	public int CheckUpdatesEveryHours { get; set; } = 6;

	/// <summary>When Nexus was last asked for updates (automatic checks wait at least an hour after any check).</summary>
	public DateTime? LastUpdateCheck { get; set; }

	/// <summary>Look for a newer release of the manager itself on GitHub when it opens.</summary>
	public bool CheckManagerUpdates { get; set; } = true;

	public DateTime? LastManagerCheck { get; set; }

	/// <summary>A manager release the user chose to skip: not offered again on opening.</summary>
	public string SkippedManagerVersion { get; set; } = "";

	/// <summary>
	/// A folder of your own edits to other authors' mods, one folder per mod named like its folder in Mods. Mods with one
	/// get a note, and updating them asks first: an update replaces the edited files.
	/// </summary>
	public string LocalEditsDir { get; set; } = "";

	public string ModsDir => Path.Combine(GameHome, "Mods");
	public string PreferencesPath => Path.Combine(GameHome, "Preferences.json");

	// TETZMM_DATA moves all of the tool's own files (settings, state, rollback copies) elsewhere: tests.
	private static string? Override => Environment.GetEnvironmentVariable("TETZMM_DATA");
	/// <summary>Added to the names of mutexes and pipes: a test's window and command line tool don't meet the real ones.</summary>
	public static string Scope => Override is string o ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(o).ToLowerInvariant())))[..12] : "";
	public static string DataDir => Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TetzModManager");
	public static string PreviousDir => Path.Combine(Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TetzModManager"), "previous");
	public static string WorkDir => Path.Combine(Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TetzModManager"), "work");
	private static string FilePath => Path.Combine(DataDir, "settings.json");

	internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

	public static Settings Load()
	{
		Settings? s = JsonFile.Read<Settings>(FilePath, _ => true, out bool unreadable);
		return s ?? new Settings { Unreadable = unreadable };
	}

	/// <summary>There were settings, but neither they nor the copy before them could be read: these are the defaults, maybe with the wrong home folder.</summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public bool Unreadable { get; private init; }

	/// <summary>What went wrong reading the tool's own files since the last call, for the log; null when nothing did.</summary>
	public static string? TakeProblem() => JsonFile.TakeProblem();

	public void Save()
	{
		JsonFile.Write(FilePath, this, _ => true);
	}

	public string? ReadNexusKey()
	{
		if (string.IsNullOrWhiteSpace(NexusKeyFile) || !File.Exists(NexusKeyFile))
		{
			return null;
		}
		string key = File.ReadAllText(NexusKeyFile).Trim();
		return key.Length > 0 ? key : null;
	}
}
