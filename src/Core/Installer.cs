using System.Diagnostics;
using System.IO.Compression;

namespace TetzModManager;

public enum PlanAction
{
	/// <summary>Not installed yet.</summary>
	Install,
	/// <summary>Newer than the installed copy.</summary>
	Update,
	/// <summary>The same version as installed (copied again, except for a shared library).</summary>
	Reinstall,
	/// <summary>Older than the installed copy (asked first).</summary>
	Downgrade,
	/// <summary>A library another installed package carries too, already at this version or newer: left as it is.</summary>
	KeepInstalled,
	/// <summary>Another mod already uses the folder.</summary>
	Blocked,
}

/// <summary>One mod found in an archive, and what installing it does.</summary>
public sealed class PlannedMod
{
	public required ModManifest Manifest { get; init; }
	/// <summary>The mod's folder inside the extracted archive.</summary>
	public required string Source { get; init; }
	/// <summary>The folder in Mods it goes to: the installed copy's folder when the mod is already installed.</summary>
	public required string Target { get; init; }
	public InstalledMod? Existing { get; init; }
	public required PlanAction Action { get; set; }
	/// <summary>Carried by another installed package too (a bundled library such as GP38Scripts).</summary>
	public bool Shared { get; init; }
	public string? Reason { get; set; }
	public bool Copies => Action is PlanAction.Install or PlanAction.Update or PlanAction.Reinstall or PlanAction.Downgrade;
	public bool ReplacesVortexFolder => Copies && (Existing?.VortexManaged == true || File.Exists(Path.Combine(Target, Scanner.VortexMarker)));
}

/// <summary>Add-on files for an installed mod's folder (an archive without an Info.json whose top folder is that mod's folder).</summary>
public sealed class PlannedOverlay
{
	public required InstalledMod Target { get; init; }
	public required string Source { get; init; }
	public required List<string> Files { get; init; }
}

public sealed class InstallPlan : IDisposable
{
	/// <summary>The archive, or the folder dropped on the window.</summary>
	public required string SourcePath { get; init; }
	public bool IsFolder { get; init; }
	public required string ExtractDir { get; init; }
	public bool OwnsExtractDir { get; init; }
	public List<PlannedMod> Mods { get; } = [];
	public List<PlannedOverlay> Overlays { get; } = [];
	/// <summary>The installed package this one updates (the one carrying the same mods), or null for a new package.</summary>
	public PackageRecord? Package { get; set; }
	public string Name { get; set; } = "";
	/// <summary>Several mods, none named like the archive ("Freeman Test"): the package keeps the archive's name.</summary>
	public bool NamedAfterArchive { get; set; }
	/// <summary>The archive's name without its version or Nexus download suffix; the Nexus page name for downloads.</summary>
	public string ArchiveName { get; set; } = "";
	/// <summary>The mod is the archive's top itself (its folder here is a temporary one): its folder is named after the mod.</summary>
	public bool NameFromManifest { get; init; }
	/// <summary>
	/// Other installed packages this Nexus file replaces: the update check found it as their newer file, and it carries
	/// one of their mods (RTM Asset Pack 6.7, one mod, replacing 6.5's 56). Removed once it's installed.
	/// </summary>
	public List<PackageRecord> Replaces { get; } = [];
	/// <summary>
	/// Mods of the package this one updates, or of those it replaces, that the new file no longer carries (and no other
	/// package does): uninstalled with the install, or kept as a package of their own (Apply's removeLeftovers).
	/// </summary>
	public List<InstalledMod> Leftovers { get; } = [];
	/// <summary>
	/// The file carries only some of its package's mods (a per-pack zip made from a multi-pack download, e.g. Freeman's
	/// GP60 out of his test pack): they're updated inside that package, which keeps its other mods and its archive (the
	/// zip is filed beside it). Never for a Nexus file: one with fewer mods than its package is a new version of it.
	/// </summary>
	public bool UpdatesPart { get; set; }

	public void Dispose()
	{
		if (OwnsExtractDir)
		{
			Files.TryDeleteDirectory(ExtractDir);
		}
	}
}

/// <summary>Where an install came from, kept with the package.</summary>
public sealed record NexusSource(int ModId, int FileId, string FileName, string? FileVersion, string? DisplayName = null);

public static class Installer
{
	/// <summary>Extracts the archive (or takes the folder) and works out every mod in it and what installing does.</summary>
	public static InstallPlan Plan(Settings settings, string source, ScanResult installed, StateStore state, int? nexusModId = null, string? displayName = null,
		int? nexusFileId = null)
	{
		bool isFolder = Directory.Exists(source);
		if (isFolder)
		{
			// "C:\x\MyMod\" (as tab completion writes it) has no file name: the mod's folder came out as Mods itself.
			source = Path.TrimEndingDirectorySeparator(source);
		}
		string extract = isFolder ? source : Path.Combine(Settings.WorkDir, Guid.NewGuid().ToString("N")[..12]);
		InstallPlan plan = new() { SourcePath = source, IsFolder = isFolder, ExtractDir = extract, OwnsExtractDir = !isFolder };
		string archiveName = displayName ?? CleanName(isFolder ? Path.GetFileName(source) : Path.GetFileNameWithoutExtension(source));
		plan.ArchiveName = archiveName;
		try
		{
			if (!isFolder)
			{
				Directory.CreateDirectory(extract);
				Files.Extract(source, extract);
			}
			List<(string Root, ModManifest Manifest)> found = Files.FindRoots(extract)
				.Select(r => (r, ModManifest.ReadFolder(r, r == extract && !isFolder ? archiveName : null)))
				.Where(x => x.Item2 != null)
				.Select(x => (x.r, x.Item2!))
				.ToList();
			plan.Package = state.Match(found.Select(f => f.Manifest).ToList(),
				k => installed.Mods.FirstOrDefault(m => string.Equals(m.Key, k, StringComparison.OrdinalIgnoreCase))?.Manifest, nexusModId);
			foreach ((string root, ModManifest m) in found)
			{
				plan.Mods.Add(PlanMod(settings, plan, root, m, installed, state));
			}
			if (found.Count == 0)
			{
				PlanOverlays(plan, installed);
			}
			if (nexusFileId == null)
			{
				FindWholePackage(plan, found.Select(f => f.Manifest.Key).ToList(), state);
			}
			FindLeftovers(plan, installed, state, nexusModId, nexusFileId);
			plan.NamedAfterArchive = plan.Mods.Count(p => p.Action != PlanAction.Blocked) > 1
				&& !plan.Mods.Any(p => Scanner.Normalize(p.Manifest.Name) is { Length: >= 3 } mod && Scanner.Normalize(archiveName) is { Length: >= 3 } arc
					&& (mod.Contains(arc) || arc.Contains(mod)));
			plan.Name = plan.Package?.Name
				?? (plan.NamedAfterArchive ? archiveName : null)
				?? plan.Mods.Where(p => !p.Shared).Select(p => p.Manifest.Name).FirstOrDefault()
				?? plan.Mods.Select(p => p.Manifest.Name).FirstOrDefault()
				?? archiveName;
		}
		catch
		{
			plan.Dispose();
			throw;
		}
		if (plan.Mods.Count == 0 && plan.Overlays.Count == 0)
		{
			plan.Dispose();
			throw new InvalidDataException($"Nothing to install in {Path.GetFileName(source)}: no folder with an Info.json, and no top folder named like an installed mod's folder.");
		}
		return plan;
	}

	// A file whose mods are all members of one bigger package updates them in it. The smallest such package wins; one the
	// match already chose must be it (a package of exactly these mods is matched as before).
	private static void FindWholePackage(InstallPlan plan, List<string> keys, StateStore state)
	{
		if (keys.Count == 0)
		{
			return;
		}
		PackageRecord? whole = state.Packages
			.Where(p => p.Members.Count > keys.Count && keys.All(k => p.Members.Contains(k, StringComparer.OrdinalIgnoreCase)))
			.OrderBy(p => p.Members.Count)
			.FirstOrDefault();
		if (whole != null && (plan.Package == null || plan.Package == whole))
		{
			plan.Package = whole;
			plan.UpdatesPart = true;
		}
	}

	private static void FindLeftovers(InstallPlan plan, ScanResult installed, StateStore state, int? nexusModId, int? nexusFileId)
	{
		if (plan.UpdatesPart)
		{
			return;   // the package keeps the mods this file doesn't carry
		}
		HashSet<string> incoming = new(plan.Mods.Select(m => m.Manifest.Key), StringComparer.OrdinalIgnoreCase);
		if (incoming.Count == 0)
		{
			return;
		}
		if (nexusModId != null && nexusFileId != null)
		{
			plan.Replaces.AddRange(state.Packages.Where(p => p != plan.Package && !p.IsAddOn && p.NexusModId == nexusModId
				&& p.NexusFileId != nexusFileId && p.LatestFileId == nexusFileId && p.LatestIsNewer == true && p.Members.Any(incoming.Contains)));
		}
		List<PackageRecord> old = [.. plan.Replaces];
		if (plan.Package != null)
		{
			old.Add(plan.Package);
		}
		foreach (string key in old.SelectMany(p => p.Members).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (incoming.Contains(key) || state.WithMember(key).Any(p => !old.Contains(p)))
			{
				continue;
			}
			if (installed.Mods.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)) is InstalledMod mod)
			{
				plan.Leftovers.Add(mod);
			}
		}
	}

	/// <summary>
	/// One plan per mod of an extracted archive, for archives that are only a bundle of separate mods (Freeman's test
	/// zips): each becomes its own package, archived as a zip of its folder. Mods with nothing to copy (blocked, or
	/// shared and already installed) are left out. The plans use the archive's extracted folders: dispose the parent
	/// plan only after applying them.
	/// </summary>
	public static List<InstallPlan> Split(Settings settings, InstallPlan plan, ScanResult installed, StateStore state, out List<PlannedMod> skipped)
	{
		List<InstallPlan> plans = [];
		skipped = plan.Mods.Where(m => m.Action == PlanAction.Blocked).ToList();
		foreach (PlannedMod m in plan.Mods.Where(m => m.Action != PlanAction.Blocked))
		{
			// Planned again as its own package: in the bundle's plan its own installed package made it look shared.
			InstallPlan sub = new() { SourcePath = m.Source, IsFolder = true, ExtractDir = m.Source, OwnsExtractDir = false,
				ArchiveName = plan.ArchiveName, NameFromManifest = m.Source == plan.ExtractDir && !plan.IsFolder };
			sub.Package = state.Match([m.Manifest],
				k => installed.Mods.FirstOrDefault(i => string.Equals(i.Key, k, StringComparison.OrdinalIgnoreCase))?.Manifest);
			sub.Mods.Add(PlanMod(settings, sub, m.Source, m.Manifest, installed, state));
			sub.Name = m.Manifest.Name;
			PlannedMod pm = sub.Mods[0];
			// A bundle doesn't copy what's already there or put an older copy over a newer one.
			if (pm.Action is PlanAction.Reinstall or PlanAction.Downgrade)
			{
				pm.Reason = pm.Action == PlanAction.Reinstall ? "already installed at this version" : $"the installed {pm.Existing!.Manifest.Version} is newer";
				pm.Action = PlanAction.KeepInstalled;
			}
			if (pm.Copies)
			{
				plans.Add(sub);
			}
			else
			{
				skipped.Add(pm);
				sub.Dispose();
			}
		}
		return plans;
	}

	private static PlannedMod PlanMod(Settings settings, InstallPlan plan, string root, ModManifest m, ScanResult installed, StateStore state)
	{
		InstalledMod? existing = installed.Mods.FirstOrDefault(i => string.Equals(i.Key, m.Key, StringComparison.OrdinalIgnoreCase));
		// A mod at the top of its archive has no folder of its own: it's named after the mod. Whatever the name, it's one
		// folder directly in Mods, never Mods itself or one outside it.
		bool noFolder = root == plan.ExtractDir && (!plan.IsFolder || plan.NameFromManifest);
		string folderName = Files.SafeName(noFolder ? m.Name : Path.GetFileName(root), Files.SafeName(plan.ArchiveName, Files.SafeName(m.Key, "mod")));
		string target = existing?.Folder ?? Files.Child(settings.ModsDir, folderName);
		if (existing == null)
		{
			InstalledMod? occupant = installed.Mods.FirstOrDefault(i => string.Equals(i.Folder, target, StringComparison.OrdinalIgnoreCase));
			if (occupant != null)
			{
				return new PlannedMod
				{
					Manifest = m, Source = root, Target = target, Action = PlanAction.Blocked,
					Reason = $"the folder \"{folderName}\" already holds {occupant.Manifest.Name} ({occupant.Key})",
				};
			}
			return new PlannedMod { Manifest = m, Source = root, Target = target, Action = PlanAction.Install };
		}
		// Shared: some other installed package carries it too.
		bool shared = state.WithMember(m.Key).Any(p => p != plan.Package
			&& installed.Packages.Any(ip => ip.Record == p && ip.Members.Count > 0));
		int c = Versions.Compare(m.Version, existing.Manifest.Version);
		if (c == 0 && NewerBuild(root, existing.Folder) is DateTime built)
		{
			// Test builds often keep their version (Freeman's 1.0.0 packs): newer files under the same version are an update.
			return new PlannedMod
			{
				Manifest = m, Source = root, Target = target, Existing = existing, Shared = shared, Action = PlanAction.Update,
				Reason = $"same version, newer build ({built:yyyy-MM-dd HH:mm})",
			};
		}
		if (c == 0 && OlderBuild(root, existing.Folder) is DateTime installedBuild)
		{
			// The same version number with older files (a Nexus file over a newer test build): ask first.
			return new PlannedMod
			{
				Manifest = m, Source = root, Target = target, Existing = existing, Shared = shared,
				Action = shared ? PlanAction.KeepInstalled : PlanAction.Downgrade,
				Reason = $"same version, but the installed files are newer ({installedBuild:yyyy-MM-dd HH:mm})",
			};
		}
		if (shared && c <= 0)
		{
			return new PlannedMod
			{
				Manifest = m, Source = root, Target = target, Existing = existing, Shared = true, Action = PlanAction.KeepInstalled,
				Reason = c == 0 ? "already installed at this version" : $"the installed {existing.Manifest.Version} is newer",
			};
		}
		return new PlannedMod
		{
			Manifest = m, Source = root, Target = target, Existing = existing, Shared = shared,
			Action = c > 0 ? PlanAction.Update : c < 0 ? PlanAction.Downgrade : PlanAction.Reinstall,
		};
	}

	/// <summary>
	/// When the source holds files that differ from (or are missing in) the installed folder and the newest of them is
	/// newer than the installed copies they would replace, that file's time; otherwise null.
	/// </summary>
	public static DateTime? NewerBuild(string source, string installed)
	{
		DateTime newestSource = DateTime.MinValue, newestInstalled = DateTime.MinValue;
		bool differs = false;
		foreach (string f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
		{
			FileInfo s = new(f), t = new(Path.Combine(installed, Path.GetRelativePath(source, f)));
			if (t.Exists && t.Length == s.Length)
			{
				continue;
			}
			differs = true;
			newestSource = s.LastWriteTime > newestSource ? s.LastWriteTime : newestSource;
			if (t.Exists && t.LastWriteTime > newestInstalled)
			{
				newestInstalled = t.LastWriteTime;
			}
		}
		return differs && newestSource > newestInstalled ? newestSource : null;
	}

	/// <summary>
	/// When the files that differ are newer in the installed folder than in the source (by more than a day: zip times carry
	/// no time zone), the installed folder's newest such file time; otherwise null.
	/// </summary>
	public static DateTime? OlderBuild(string source, string installed)
	{
		DateTime newestSource = DateTime.MinValue, newestInstalled = DateTime.MinValue;
		foreach (string f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
		{
			FileInfo s = new(f), t = new(Path.Combine(installed, Path.GetRelativePath(source, f)));
			if (!t.Exists || t.Length == s.Length)
			{
				continue;
			}
			newestSource = s.LastWriteTime > newestSource ? s.LastWriteTime : newestSource;
			newestInstalled = t.LastWriteTime > newestInstalled ? t.LastWriteTime : newestInstalled;
		}
		// Archives saved without times (1980-01-01, the zip epoch) say nothing.
		return newestSource.Year > 1980 && newestInstalled > newestSource + TimeSpan.FromDays(1) ? newestInstalled : null;
	}

	/// <summary>An archive without mods: top folders named like installed mods' folders (through wrapper folders) are add-ons.</summary>
	private static void PlanOverlays(InstallPlan plan, ScanResult installed)
	{
		string dir = plan.ExtractDir;
		for (int depth = 0; depth < 3; depth++)
		{
			foreach (string sub in Directory.EnumerateDirectories(dir))
			{
				InstalledMod? target = installed.Mods.FirstOrDefault(m => string.Equals(m.FolderName, Path.GetFileName(sub), StringComparison.OrdinalIgnoreCase));
				if (target != null)
				{
					plan.Overlays.Add(new PlannedOverlay
					{
						Target = target,
						Source = sub,
						Files = Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(sub, f)).ToList(),
					});
				}
			}
			string[] subs = Directory.GetDirectories(dir);
			if (plan.Overlays.Count > 0 || subs.Length != 1 || Directory.EnumerateFiles(dir).Any())
			{
				return;
			}
			dir = subs[0];
		}
	}

	/// <summary>
	/// Installs a plan: each copied mod's current folder is kept for rollback and the new files copied in (plain copies);
	/// Preferences.json gets the version (or a new enabled entry); add-on files go into their mods' folders; other
	/// packages' add-ons for a replaced mod are put back; the package is recorded and its archive filed. A test build
	/// isn't archived (the release's archive stays), and is never kept for rollback over the release it replaced.
	/// </summary>
	public static PackageRecord Apply(Settings settings, StateStore state, InstallPlan plan, NexusSource? nexus, Action<string> log, bool removeLeftovers = false,
		bool test = false)
	{
		Changes changes = new();
		try
		{
			PackageRecord rec = Apply(settings, state, plan, nexus, log, removeLeftovers, test, changes);
			changes.Commit(log);
			return rec;
		}
		catch (Exception e)
		{
			log($"  ! Not installed: {e.Message}");
			changes.Undo(log);
			throw;
		}
	}

	private static PackageRecord Apply(Settings settings, StateStore state, InstallPlan plan, NexusSource? nexus, Action<string> log, bool removeLeftovers,
		bool test, Changes changes)
	{
		Game.EnsureClosed(settings);
		Preferences prefs = Preferences.Load(settings.PreferencesPath);
		ScanResult before = Scanner.Scan(settings, prefs, state);
		List<string> replaced = [];
		foreach (PlannedMod p in plan.Mods)
		{
			if (!p.Copies)
			{
				log($"  {p.Manifest.Name} {p.Manifest.Version}: {(p.Action == PlanAction.Blocked ? "skipped" : "left as it is")}, {p.Reason}");
				continue;
			}
			if (p.Existing == null)
			{
				Files.Child(settings.ModsDir, Path.GetFileName(p.Target));   // (planned so already; a last look before folders move)
			}
			bool kept = false;
			string? replacedTest = null;
			if (Directory.Exists(p.Target))
			{
				if (HasPrevious(p.Manifest.Key) && plan.Package?.TestMods.Contains(p.Manifest.Key, StringComparer.OrdinalIgnoreCase) == true)
				{
					replacedTest = changes.SetAside(p.Target);
				}
				else
				{
					KeepPrevious(p.Target, p.Manifest.Key, changes);
					kept = true;
				}
				replaced.Add(p.Manifest.Key);
			}
			changes.CopyNew(p.Source, p.Target);
			List<string> carried = kept || replacedTest != null ? CarryOverSettings(replacedTest ?? PreviousPath(p.Manifest.Key), p.Target) : [];
			string what = p.Existing == null ? $"Installed {p.Manifest.Name} {p.Manifest.Version}" : $"{p.Action} {p.Manifest.Name} {p.Existing.Manifest.Version} -> {p.Manifest.Version}";
			log($"  {what} in \"{Path.GetFileName(p.Target)}\"" + (kept ? " (previous kept for rollback)" : replacedTest != null ? " (replaces a test build; the copy from before it stays for rollback)" : ""));
			foreach (string f in carried)
			{
				log($"    kept your {f}");
			}
			if (p.Manifest.Identifier is string id && SetEntry(prefs, before, p.Manifest, id))
			{
				log($"    added {id} to Preferences.json, enabled");
			}
		}
		foreach (PlannedOverlay o in plan.Overlays)
		{
			CopyFiles(o.Source, o.Target.Folder, o.Files, changes);
			log($"  Added {o.Files.Count} files to {o.Target.Manifest.Name} (\"{o.Target.FolderName}\")");
		}

		List<InstalledMod> gone = Leftovers(state, plan, prefs, removeLeftovers, log, changes);

		PackageRecord rec = plan.Package ?? new PackageRecord();
		if (plan.Package == null)
		{
			state.Packages.Add(rec);
		}
		// A test build over a release keeps where the release came from, for roll back; one over a test build keeps the
		// release's still; any other install leaves nothing to put back.
		SourceFields replacedSource = SourceFields.Of(rec);
		bool overTest = rec.TestMods.Count > 0;
		List<string> inFile = plan.Mods.Where(p => p.Action != PlanAction.Blocked).Select(p => p.Manifest.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		rec.Members = plan.UpdatesPart ? rec.Members.Union(inFile, StringComparer.OrdinalIgnoreCase).ToList() : inFile;
		rec.Overlays = plan.Overlays.ToDictionary(o => o.Target.Key, o => o.Files, StringComparer.OrdinalIgnoreCase);
		rec.Name = rec.IsAddOn || plan.NamedAfterArchive ? plan.Name : null;
		rec.Source = nexus != null ? "nxm" : plan.IsFolder ? "folder" : "zip";
		rec.SourceName = nexus?.FileName ?? Path.GetFileName(plan.SourcePath.TrimEnd('\\', '/'));
		rec.InstalledAt = DateTime.Now;
		List<string> copied = plan.Mods.Where(p => p.Copies).Select(p => p.Manifest.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		rec.TestMods = rec.TestMods.Except(copied, StringComparer.OrdinalIgnoreCase).Where(k => rec.Members.Contains(k, StringComparer.OrdinalIgnoreCase)).Concat(test ? copied : []).ToList();
		rec.UndoneTestMods = rec.UndoneTestMods.Except(copied, StringComparer.OrdinalIgnoreCase).ToList();
		rec.LatestIsNewer = null;
		rec.NewerThanNexus = false;
		rec.Swapped = !test ? null : overTest ? rec.Swapped : plan.Package != null ? replacedSource : null;
		if (nexus != null)
		{
			rec.NexusModId = nexus.ModId;
			rec.NexusFileId = nexus.FileId;
			rec.NexusFileName = nexus.FileName;
			rec.InstalledNexusVersion = nexus.FileVersion;
			rec.LinkSource = "nxm";
			if (rec.LatestFileId == nexus.FileId || (rec.LatestVersion != null && Versions.Compare(rec.LatestVersion, nexus.FileVersion) <= 0))
			{
				rec.LatestVersion = nexus.FileVersion;
				rec.LatestFileId = nexus.FileId;
			}
			// Other packages whose mods this file also carried (a pack installed earlier as separate packages) are now
			// at this file too, or they'd offer the same download again.
			foreach (PackageRecord other in state.Packages.Where(p => p != rec && p.NexusModId == nexus.ModId && p.Members.Count > 0
				&& p.Members.All(k => rec.Members.Contains(k, StringComparer.OrdinalIgnoreCase))))
			{
				other.NexusFileId = nexus.FileId;
				other.InstalledNexusVersion = nexus.FileVersion;
				other.LatestIsNewer = null;
				other.NewerThanNexus = false;
				if (other.LatestFileId == nexus.FileId || other.LatestVersion == null)
				{
					other.LatestFileId = nexus.FileId;
					other.LatestVersion = nexus.FileVersion;
				}
			}
		}
		else
		{
			// A local archive: the Nexus page stays linked, but which file it is isn't known, and an earlier check's newest
			// file may be older than it: no update is offered until the next check has looked again.
			rec.NexusFileId = null;
			rec.InstalledNexusVersion = null;
			rec.LatestVersion = null;
			rec.LatestFileId = null;
		}

		ReapplyAddOns(state, rec, replaced, plan, log, changes);
		KeepRequired(settings, state, prefs, before, gone, log);
		// Before Preferences.json and the package list: an archive folder on a drive that isn't there stops the install.
		if (test)
		{
			log("  a test build: not archived" + (rec.Archive != null ? $"; the release's archive stays: {rec.Archive}" : ""));
		}
		else
		{
			string archived = plan.UpdatesPart ? ModArchive.StoreBeside(settings, state, rec, plan, changes) : ModArchive.Store(settings, state, rec, plan, nexus?.FileName, changes);
			log($"  archive: {archived}");
		}
		changes.Remember(settings.PreferencesPath);
		prefs.Save();
		state.Save();
		return rec;
	}

	// The mods the new file no longer carries: uninstalled (no rollback copy when their package's archive is in the mod
	// archive, as Uninstall), or kept as a package of their own, unlinked from Nexus so no update is offered for it. The
	// packages the file replaces go either way.
	private static List<InstalledMod> Leftovers(StateStore state, InstallPlan plan, Preferences prefs, bool remove, Action<string> log, Changes changes)
	{
		List<InstalledMod> gone = [];
		List<PackageRecord> old = [.. plan.Replaces];
		if (plan.Package != null)
		{
			old.Add(plan.Package);
		}
		HashSet<string> written = new(plan.Mods.Where(m => m.Copies).Select(m => Path.GetFullPath(m.Target)), StringComparer.OrdinalIgnoreCase);
		List<InstalledMod> left = plan.Leftovers.Where(m => Directory.Exists(m.Folder) && !written.Contains(Path.GetFullPath(m.Folder))).ToList();
		if (left.Count > 0 && remove)
		{
			foreach (InstalledMod mod in left)
			{
				bool archived = old.Any(p => p.Members.Contains(mod.Key, StringComparer.OrdinalIgnoreCase) && p.Archive is string a && File.Exists(a));
				TakeOut(mod, !archived, changes);
				if (mod.Manifest.Identifier is string id)
				{
					prefs.Remove(id);
				}
				log($"  Uninstalled {mod.Manifest.Name} {mod.Manifest.Version} (\"{mod.FolderName}\"): not in the new file" + (archived ? "" : ", a copy kept (no archive of it)"));
				gone.Add(mod);
			}
		}
		else if (left.Count > 0)
		{
			PackageRecord from = old[0];
			state.Packages.Add(new PackageRecord
			{
				Members = left.Select(m => m.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
				Source = "kept",
				SourceName = from.SourceName,
				InstalledAt = from.InstalledAt,
			});
			log($"  Kept {left.Count} mods the new file doesn't carry, as a package of their own");
		}
		foreach (PackageRecord r in plan.Replaces)
		{
			state.Packages.Remove(r);
			log($"  Replaces the package installed from {r.SourceName ?? r.NexusFileName ?? "an earlier file"}");
		}
		return gone;
	}

	/// <summary>Other packages' add-on files for mods that were just replaced, copied in again from their archives.</summary>
	private static void ReapplyAddOns(StateStore state, PackageRecord current, List<string> replaced, InstallPlan plan, Action<string> log, Changes changes)
	{
		foreach (PackageRecord addOn in state.Packages.Where(p => p != current && p.Overlays.Keys.Any(k => replaced.Contains(k, StringComparer.OrdinalIgnoreCase))))
		{
			if (addOn.Archive == null || !File.Exists(addOn.Archive))
			{
				log($"  ! {addOn.Name ?? addOn.Id}'s files for a replaced mod can't be put back: its archive is missing");
				continue;
			}
			string tmp = Path.Combine(Settings.WorkDir, Guid.NewGuid().ToString("N")[..12]);
			try
			{
				Files.Extract(addOn.Archive, tmp);
				foreach ((string key, List<string> files) in addOn.Overlays.Where(kv => replaced.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)))
				{
					PlannedMod target = plan.Mods.First(m => string.Equals(m.Manifest.Key, key, StringComparison.OrdinalIgnoreCase));
					string folderName = Path.GetFileName(target.Target);
					string? src = Directory.EnumerateDirectories(tmp, "*", SearchOption.AllDirectories)
						.Where(d => string.Equals(Path.GetFileName(d), folderName, StringComparison.OrdinalIgnoreCase))
						.OrderBy(d => d.Length).FirstOrDefault();
					if (src == null)
					{
						log($"  ! {addOn.Name}: no \"{folderName}\" folder in its archive");
						continue;
					}
					CopyFiles(src, target.Target, files.Where(f => File.Exists(Path.Combine(src, f))).ToList(), changes);
					log($"  Put back {addOn.Name}'s {files.Count} files in \"{folderName}\"");
				}
			}
			catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
			{
				// Its archive is damaged, or 7-Zip has gone: the mod itself still updates.
				log($"  ! {addOn.Name ?? addOn.Id}'s files for a replaced mod couldn't be put back ({e.Message}): install it again");
			}
			finally
			{
				Files.TryDeleteDirectory(tmp);
			}
		}
	}

	/// <summary>Puts back each mod's previous copy (the current one is kept instead, so it can be undone the same way).</summary>
	public static void RollBack(Settings settings, StateStore state, InstalledPackage package, Action<string> log)
	{
		Game.EnsureClosed(settings);
		// After a test build only the mods it replaced go back: the package's others may keep a copy from long before.
		List<string> only = package.Record is not PackageRecord r ? [] : r.TestMods.Count > 0 ? r.TestMods : r.UndoneTestMods;
		List<InstalledMod> mods = package.Members.Where(m => HasPrevious(m.Key) && (only.Count == 0 || only.Contains(m.Key, StringComparer.OrdinalIgnoreCase))).ToList();
		if (mods.Count == 0)
		{
			throw new InvalidOperationException($"No earlier version of {package.Name} is kept.");
		}
		Changes changes = new();
		try
		{
			RollBack(settings, state, package, mods, only, log, changes);
			changes.Commit(log);
		}
		catch (Exception e)
		{
			log($"  ! Not rolled back: {e.Message}");
			changes.Undo(log);
			throw;
		}
	}

	private static void RollBack(Settings settings, StateStore state, InstalledPackage package, List<InstalledMod> mods, List<string> only, Action<string> log, Changes changes)
	{
		Preferences prefs = Preferences.Load(settings.PreferencesPath);
		ScanResult before = Scanner.Scan(settings, prefs, state);
		foreach (InstalledMod mod in mods)
		{
			string kept = PreviousPath(mod.Key);
			ModManifest back = ModManifest.ReadFolder(kept) ?? throw new InvalidDataException($"The kept copy of {mod.Manifest.Name} has no readable Info.json.");
			string swap = changes.SetAside(mod.Folder);
			changes.Move(kept, mod.Folder);
			changes.Move(swap, kept);
			if (back.Identifier is string id)
			{
				SetEntry(prefs, before, back, id);
			}
			log($"Rolled back {mod.Manifest.Name}: {mod.Manifest.Version} -> {back.Version}");
		}
		KeepRequired(settings, state, prefs, before, [], log);
		changes.Remember(settings.PreferencesPath);
		prefs.Save();
		if (package.Record is PackageRecord rec)
		{
			if (only.Count > 0 && rec.Swapped is SourceFields back)
			{
				// Rolling a test build back (or putting it back): the other copy's Nexus file and version come with it.
				SourceFields now = SourceFields.Of(rec);
				back.PutInto(rec);
				rec.Swapped = now;
			}
			else
			{
				// The kept copy came from an earlier file than the one recorded; which one isn't known.
				rec.NexusFileId = null;
				rec.InstalledNexusVersion = null;
				rec.Swapped = null;
			}
			(rec.TestMods, rec.UndoneTestMods) = (rec.UndoneTestMods, rec.TestMods);
			state.Save();
		}
	}

	public static bool HasPrevious(string key) => Directory.Exists(PreviousPath(key));

	/// <summary>
	/// Whether uninstalling keeps a copy of a mod: when the mod archive doesn't have what's installed, because there's no
	/// archive of the package or because it's a test build (the archive is the release's).
	/// </summary>
	public static bool KeepsCopy(InstalledPackage package, InstalledMod mod) =>
		package.Record?.Archive is not string archive || !File.Exists(archive)
		|| package.Record.TestMods.Contains(mod.Key, StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Uninstalls a package: its own mods leave Mods (deleted when the mod archive has them, else a copy is kept:
	/// KeepsCopy) and Preferences.json, along with any older copy kept for rollback; libraries
	/// another installed package carries stay; its add-on files are deleted. The archive stays.
	/// </summary>
	public static void Uninstall(Settings settings, StateStore state, InstalledPackage package, Action<string> log)
	{
		Changes changes = new();
		try
		{
			Uninstall(settings, state, package, log, changes);
			changes.Commit(log);
		}
		catch (Exception e)
		{
			log($"  ! Not uninstalled: {e.Message}");
			changes.Undo(log);
			throw;
		}
	}

	private static void Uninstall(Settings settings, StateStore state, InstalledPackage package, Action<string> log, Changes changes)
	{
		Game.EnsureClosed(settings);
		Preferences prefs = Preferences.Load(settings.PreferencesPath);
		ScanResult before = Scanner.Scan(settings, prefs, state);
		// Roll back works only on an installed package, so a copy kept at uninstall was never used, and with the package's
		// archive in the mod archive it was a second copy of it (an uninstalled RTM Asset Pack left 6 GB of them). Without
		// an archive (installed before the mod archive), the copy is all there is: it's kept.
		bool archived = package.Record?.Archive is string archive && File.Exists(archive);
		foreach (InstalledMod mod in package.Own)
		{
			bool copy = KeepsCopy(package, mod);
			TakeOut(mod, copy, changes);
			if (mod.Manifest.Identifier is string id)
			{
				prefs.Remove(id);
			}
			log($"Uninstalled {mod.Manifest.Name} {mod.Manifest.Version} (\"{mod.FolderName}\")" + (copy ? $", a copy kept in {PreviousPath(mod.Key)} ({(archived ? "a test build" : "no archive of it")})" : ""));
		}
		if (archived)
		{
			log($"  its archive stays: {package.Record!.Archive}");
		}
		foreach (InstalledMod mod in package.Members.Where(m => package.Shared.Contains(m.Key)))
		{
			log($"Kept {mod.Manifest.Name}: another installed package uses it");
		}
		if (package.Record != null)
		{
			ScanResult now = Scanner.Scan(settings, null, state);
			foreach ((string key, List<string> files) in package.Record.Overlays)
			{
				InstalledMod? target = now.Mods.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase));
				if (target == null)
				{
					continue;
				}
				foreach (string f in files.Where(Files.IsInside))
				{
					changes.DeleteFile(Path.Combine(target.Folder, f));
				}
				log($"Removed {files.Count} add-on files from \"{target.FolderName}\"");
			}
			state.Packages.Remove(package.Record);
		}
		KeepRequired(settings, state, prefs, before, package.Own.ToList(), log);
		changes.Remember(settings.PreferencesPath);
		prefs.Save();
		state.Save();
	}

	/// <summary>
	/// Enables or disables mods in Preferences.json. Enabling gives a mod without an entry one, unless another of the mods
	/// requires it (the game loads it then). Disabling keeps mods enabled that only the disabled ones made the game load.
	/// </summary>
	public static void SetEnabled(Settings settings, StateStore state, IReadOnlyCollection<InstalledMod> mods, bool on, Action<string> log)
	{
		Game.EnsureClosed(settings);
		Preferences prefs = Preferences.Load(settings.PreferencesPath);
		ScanResult before = Scanner.Scan(settings, prefs, state);
		foreach (InstalledMod m in mods)
		{
			if (m.Manifest.Identifier is not string id)
			{
				continue;
			}
			if (prefs.Find(id) != null)
			{
				prefs.SetEnabled(id, on);
			}
			else if (on && !m.LoadedAsDependency && !mods.Any(o => o != m && Requires(o.Manifest, id)))
			{
				prefs.SetVersionOrAdd(id, m.Manifest.Version, m.Manifest.Scope);
			}
		}
		if (!on)
		{
			KeepRequired(settings, state, prefs, before, mods, log);
		}
		prefs.Save();
	}

	/// <summary>Gives every entry in Preferences.json its installed mod's version: the game stops on its mod-change window otherwise.</summary>
	public static int SyncVersions(Settings settings, Action<string> log)
	{
		Game.EnsureClosed(settings);
		Preferences prefs = Preferences.Load(settings.PreferencesPath);
		int n = 0;
		// Two folders with one identifier: which one the game takes isn't this command's to say.
		foreach (InstalledMod m in Scanner.ScanMods(settings, prefs).GroupBy(m => m.Key).Where(g => g.Count() == 1).Select(g => g.First())
			.Where(m => m.InPreferences && m.PreferencesVersion != m.Manifest.Version))
		{
			prefs.SetVersionOrAdd(m.Manifest.Identifier!, m.Manifest.Version, m.Manifest.Scope);
			log($"{m.Manifest.Name}: Preferences.json {m.PreferencesVersion} -> {m.Manifest.Version}");
			n++;
		}
		if (n > 0)
		{
			prefs.Save();
		}
		return n;
	}

	private static bool Requires(ModManifest m, string identifier) => m.Required.Any(d => ModManifest.SplitDependency(d).Id == identifier);

	/// <summary>The entry's version, or a new enabled entry: but none for a mod the game was loading because another requires it.</summary>
	private static bool SetEntry(Preferences prefs, ScanResult before, ModManifest manifest, string id) =>
		(prefs.Find(id) != null || !before.Mods.Any(m => m.Manifest.Identifier == id && m.LoadedAsDependency))
		&& prefs.SetVersionOrAdd(id, manifest.Version, manifest.Scope);

	/// <summary>
	/// The game keeps no entry for a mod that another loaded mod requires, so it would stop loading with the last mod that
	/// required it. It's given an enabled entry then, unless it came as part of a package whose other mods require it (a library).
	/// </summary>
	private static void KeepRequired(Settings settings, StateStore state, Preferences prefs, ScanResult before, IReadOnlyCollection<InstalledMod> leaveOut, Action<string> log)
	{
		ScanResult after = Scanner.Scan(settings, prefs, state);
		List<(InstalledMod Was, InstalledMod Now)> lost = [];
		foreach (InstalledMod was in before.Mods.Where(m => m.LoadedAsDependency && !leaveOut.Any(x => x.Key == m.Key)))
		{
			InstalledMod? now = after.Mods.FirstOrDefault(m => m.Key == was.Key);
			if (now is { Loads: false, InPreferences: false, CannotLoad: false } 
				&& after.Packages.Any(p => p.Own.Contains(now) && !p.Members.Any(o => o != now && Requires(o.Manifest, now.Manifest.Identifier!))))
			{
				lost.Add((was, now));
			}
		}
		// One that another of them requires loads with that one.
		foreach ((InstalledMod was, InstalledMod now) in lost.Where(x => !lost.Any(o => o.Now != x.Now && Requires(o.Now.Manifest, x.Now.Manifest.Identifier!))).ToList())
		{
			prefs.SetVersionOrAdd(now.Manifest.Identifier!, now.Manifest.Version, now.Manifest.Scope);
			log($"  Kept {now.Manifest.Name} enabled: it was loaded only because {LoadRules.Names(was.RequiredBy)} required it");
		}
	}

	// (An identifier of "." or ".." made this the folder of all the copies, or the one above, and the next line deleted it.)
	private static string PreviousPath(string key) =>
		Files.Child(Settings.PreviousDir, Files.SafeName(key, "_" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key))));

	private static void KeepPrevious(string folder, string key, Changes changes)
	{
		string dest = PreviousPath(key);
		if (Directory.Exists(dest))
		{
			changes.SetAside(dest);
		}
		changes.Move(folder, dest);
	}

	// Out of Mods: into the kept copies, or gone along with any older kept copy.
	private static void TakeOut(InstalledMod mod, bool keep, Changes changes)
	{
		if (keep)
		{
			KeepPrevious(mod.Folder, mod.Key, changes);
			return;
		}
		changes.SetAside(mod.Folder);
		if (HasPrevious(mod.Key))
		{
			changes.SetAside(PreviousPath(mod.Key));
		}
	}

	// Files a mod writes for itself (its settings) aren't in its archive, so an update that replaces the folder left them
	// in the rollback copy and the mod started over with its defaults (Locomotive Traction lost "delivered_sand": no sand
	// stocks or dealers). Settings-like files the new version doesn't ship are carried over from the previous copy.
	private static readonly System.Text.RegularExpressions.Regex SettingsFile = new(
		@"(^|[-_. ])(settings|config|configuration|options|preferences)([-_. ][^\/]*)?\.(json|xml|ini|cfg|txt)$|\.cfg$",
		System.Text.RegularExpressions.RegexOptions.IgnoreCase);

	private static List<string> CarryOverSettings(string previous, string target)
	{
		List<string> kept = [];
		if (!Directory.Exists(previous))
		{
			return kept;
		}
		foreach (string f in Directory.EnumerateFiles(previous, "*", SearchOption.AllDirectories))
		{
			string rel = Path.GetRelativePath(previous, f);
			string dest = Path.Combine(target, rel);
			if (!SettingsFile.IsMatch(Path.GetFileName(f)) || File.Exists(dest))
			{
				continue;
			}
			Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
			File.Copy(f, dest);
			kept.Add(rel);
		}
		return kept;
	}

	private static void CopyFiles(string from, string to, List<string> files, Changes changes)
	{
		foreach (string f in files.Where(Files.IsInside))
		{
			changes.CopyFile(Path.Combine(from, f), Path.Combine(to, f));
		}
	}

	/// <summary>An archive name without its version and without the suffix Nexus adds to downloaded files
	/// ("Name 504 1 2026-11-19T08-41Z UR6lEFE0n", "Name-504-1-0-1700000000").</summary>
	public static string CleanName(string archiveName)
	{
		string s = System.Text.RegularExpressions.Regex.Replace(archiveName, @"\s+\d+\s+\S+\s+\d{4}-\d\d-\d\dT\d\d-\d\dZ\s+\w+$", "");
		s = System.Text.RegularExpressions.Regex.Replace(s, @"-\d+(-[\w.]+)*-\d{10}$", "");
		s = System.Text.RegularExpressions.Regex.Replace(s, @"[\s_-]+v?\d+(\.\d+)*[a-z]?(\s*\(.*\))?$", "").Trim();
		return s.Length > 0 ? s : archiveName.Trim();
	}
}

/// <summary>The archive folder: one archive per package. A dropped folder is zipped into it.</summary>
public static class ModArchive
{
	public static string Store(Settings settings, StateStore state, PackageRecord rec, InstallPlan plan, string? name, Changes changes)
	{
		Directory.CreateDirectory(settings.ArchiveDir);
		string fileName = name ?? (plan.IsFolder
			? Safe($"{plan.Name} {plan.Mods.FirstOrDefault(m => !m.Shared)?.Manifest.Version ?? plan.Mods.FirstOrDefault()?.Manifest.Version}".Trim()) + ".zip"
			: Path.GetFileName(plan.SourcePath));
		string dest = FreeName(settings, state, rec, fileName);
		Write(plan, dest, changes);
		string? old = rec.Archive;
		rec.Archive = dest;
		changes.Afterwards(() => DeleteUnused(state, old, dest));
		return dest;
	}

	private static void Write(InstallPlan plan, string dest, Changes changes)
	{
		if (plan.IsFolder)
		{
			changes.MakeRoom(dest);
			ZipFile.CreateFromDirectory(plan.SourcePath, dest, CompressionLevel.Optimal, includeBaseDirectory: true);
		}
		else if (!string.Equals(Path.GetFullPath(plan.SourcePath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
		{
			changes.MakeRoom(dest);
			File.Copy(plan.SourcePath, dest, true);
		}
	}

	/// <summary>
	/// A partial update's file (InstallPlan.UpdatesPart): copied into the archive folder beside the package's own archive,
	/// which stays the package's (it holds the mods this file doesn't). Never over an archive a package uses.
	/// </summary>
	public static string StoreBeside(Settings settings, StateStore state, PackageRecord rec, InstallPlan plan, Changes changes)
	{
		Directory.CreateDirectory(settings.ArchiveDir);
		string fileName = plan.IsFolder
			? Safe($"{plan.Name} {plan.Mods.FirstOrDefault()?.Manifest.Version}".Trim()) + ".zip"
			: Path.GetFileName(plan.SourcePath);
		string dest = Path.Combine(settings.ArchiveDir, fileName);
		for (int n = 2; state.Packages.Any(p => string.Equals(p.Archive, dest, StringComparison.OrdinalIgnoreCase)); n++)
		{
			dest = Path.Combine(settings.ArchiveDir, $"{Path.GetFileNameWithoutExtension(fileName)} ({n}){Path.GetExtension(fileName)}");
		}
		Write(plan, dest, changes);
		return dest;
	}

	/// <summary>The archive path for a file name: another package's archive with the same name stays, this one gets a numbered name.</summary>
	public static string FreeName(Settings settings, StateStore state, PackageRecord rec, string fileName)
	{
		string dest = Path.Combine(settings.ArchiveDir, fileName);
		for (int n = 2; state.Packages.Any(p => p != rec && string.Equals(p.Archive, dest, StringComparison.OrdinalIgnoreCase)); n++)
		{
			dest = Path.Combine(settings.ArchiveDir, $"{Path.GetFileNameWithoutExtension(fileName)} ({n}){Path.GetExtension(fileName)}");
		}
		return dest;
	}

	/// <summary>Points the package at its new archive and deletes the old one unless another package still uses it.</summary>
	public static void Replace(StateStore state, PackageRecord rec, string dest)
	{
		string? old = rec.Archive;
		rec.Archive = dest;
		DeleteUnused(state, old, dest);
	}

	private static void DeleteUnused(StateStore state, string? old, string dest)
	{
		if (old != null && !string.Equals(old, dest, StringComparison.OrdinalIgnoreCase)
			&& !state.Packages.Any(p => string.Equals(p.Archive, old, StringComparison.OrdinalIgnoreCase))
			&& File.Exists(old))
		{
			File.Delete(old);
		}
	}

	private static string Safe(string s) => Files.SafeName(s, "mod");
}

/// <summary>File helpers: extraction (zip built in, 7z/rar through 7-Zip), mod roots, copies and moves.</summary>
public static class Files
{
	private const string SevenZip = @"C:\Program Files\7-Zip\7z.exe";

	private static readonly System.Text.RegularExpressions.Regex DeviceName = new(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

	/// <summary>
	/// A single file or folder name from text someone else wrote (a mod's name or identifier): never empty, never "." or
	/// "..", never one Windows can't use.
	/// </summary>
	public static string SafeName(string name, string fallback)
	{
		string s = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
		return s.Length == 0 ? fallback : DeviceName.IsMatch(s) ? "_" + s : s;
	}

	/// <summary>A folder's direct child; an error when the name would lead to the folder itself or out of it.</summary>
	public static string Child(string folder, string name)
	{
		string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), child = Path.GetFullPath(Path.Combine(parent, name));
		if (!string.Equals(Path.GetDirectoryName(child), parent, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidDataException($"\"{name}\" isn't a folder name that can be used in {parent}.");
		}
		return child;
	}

	/// <summary>Whether a relative path stays inside the folder it's relative to (an archive's entry may say "..\..\x" or "C:\x").</summary>
	public static bool IsInside(string relative) =>
		relative.Length > 0 && !Path.IsPathRooted(relative) && !relative.Contains(':') && !relative.Split('\\', '/').Any(p => p.Trim() is ".." or ".");

	public static void Extract(string archive, string dest)
	{
		Directory.CreateDirectory(dest);
		if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
		{
			ZipFile.ExtractToDirectory(archive, dest, true);
			RefuseLinks(archive, dest);
			return;
		}
		if (!File.Exists(SevenZip))
		{
			throw new NotSupportedException($"{Path.GetExtension(archive)} archives need 7-Zip ({SevenZip}).");
		}
		ProcessStartInfo psi = new(SevenZip) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
		psi.ArgumentList.Add("x");
		psi.ArgumentList.Add("-y");
		psi.ArgumentList.Add("-o" + dest);
		psi.ArgumentList.Add(archive);
		using Process p = Process.Start(psi)!;
		// Both read at once: with one after the other, 7-Zip stopped for good once the one not being read was full.
		Task<string> errors = p.StandardError.ReadToEndAsync();
		p.StandardOutput.ReadToEnd();
		string err = errors.GetAwaiter().GetResult();
		p.WaitForExit();
		if (p.ExitCode != 0)
		{
			throw new InvalidDataException($"7-Zip couldn't extract {Path.GetFileName(archive)}: {err.Trim()}");
		}
		RefuseLinks(archive, dest);
	}

	// A link in an archive leads out of its folder, and copying the folder would follow it.
	private static void RefuseLinks(string archive, string dir)
	{
		if (new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Any(i => i.LinkTarget != null))
		{
			throw new InvalidDataException($"{Path.GetFileName(archive)} holds links to other folders: not installed.");
		}
	}

	/// <summary>
	/// Folders holding an Info.json, at any depth (archives wrap mods in folders: LIRR GT-1's two mods sit two levels
	/// down). The game reads only Mods' top folders, so each one becomes its own folder there; nothing below a mod
	/// folder counts as another mod.
	/// </summary>
	public static List<string> FindRoots(string dir)
	{
		List<string> roots = [];
		Queue<string> queue = new([dir]);
		while (queue.Count > 0)
		{
			string d = queue.Dequeue();
			if (ModManifest.FindFile(d) != null)
			{
				roots.Add(d);
				continue;
			}
			foreach (string sub in Directory.EnumerateDirectories(d).Order(StringComparer.OrdinalIgnoreCase))
			{
				queue.Enqueue(sub);
			}
		}
		return roots;
	}

	public static void CopyDirectory(string from, string to)
	{
		Directory.CreateDirectory(to);
		foreach (string dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
		{
			Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
		}
		foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
		{
			File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
		}
	}

	public static void MoveDirectory(string from, string to)
	{
		if (string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase))
		{
			Directory.Move(from, to);
			return;
		}
		// Another drive: a copy, then the original goes. If either fails, the original is whole again and the copy gone.
		try
		{
			CopyDirectory(from, to);
			TryDeleteDirectory(from);
		}
		catch
		{
			if (Directory.Exists(to))
			{
				CopyDirectory(to, from);
				TryDeleteDirectory(to);
			}
			throw;
		}
	}

	public static void TryDeleteDirectory(string dir)
	{
		if (!Directory.Exists(dir))
		{
			return;
		}
		foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
		{
			File.SetAttributes(f, FileAttributes.Normal);
		}
		// Folders too: OneDrive (the default home is in Documents) marks them read-only, and a folder moved out of it into
		// the rollback copies keeps that, so deleting the old rollback copy failed with "Access ... denied".
		foreach (string d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).Append(dir))
		{
			DirectoryInfo info = new(d);
			if ((info.Attributes & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden)) != 0)
			{
				info.Attributes &= ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);
			}
		}
		Directory.Delete(dir, true);
	}
}
