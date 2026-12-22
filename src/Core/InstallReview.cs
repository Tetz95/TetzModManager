namespace TetzModManager;

/// <summary>What installing a plan does, line by line, and what needs a yes first. The window and the command line ask the same.</summary>
public sealed class InstallReview
{
	public string Header { get; private init; } = "";
	public List<string> Lines { get; } = [];
	/// <summary>Something needs a look (an older version, a local edit, a blocked folder, add-on files, ...).</summary>
	public bool Ask { get; private set; }
	/// <summary>The installed mods the new file no longer carries, listed (empty: none).</summary>
	public List<string> Leftovers { get; } = [];

	public static InstallReview Of(InstallPlan plan, ScanResult installed)
	{
		string PackageName(PackageRecord r) => installed.Packages.FirstOrDefault(p => p.Record == r)?.Name ?? r.SourceName ?? "?";
		InstallReview v = new()
		{
			Header = plan.Package != null ? $"Updates {(plan.UpdatesPart ? "part of " : "")}the installed package \"{installed.Packages.FirstOrDefault(p => p.Record == plan.Package)?.Name ?? plan.Name}\""
				: plan.Replaces.Count > 0 ? $"Replaces the installed package {string.Join(", ", plan.Replaces.Select(r => $"\"{PackageName(r)}\""))}"
				: $"New package \"{plan.Name}\"",
			Ask = plan.Overlays.Count > 0,
		};
		if (plan.Mods.Count > 0 && plan.Mods.All(m => m.Manifest.Umm))
		{
			// Legacy (Unity Mod Manager) mods, e.g. an author's Legacy update on a page linked to a 0.6 conversion. The
			// game loads none of them; data-only ones (no assembly) work only where a 0.6 mod reads them.
			v.Lines.Add(plan.Mods.Any(m => !string.IsNullOrEmpty(m.Manifest.UmmAssembly))
				? "Only Legacy (Unity Mod Manager) mods, with DLLs: Railroader 0.6 doesn't load them."
				: "Only Legacy (Unity Mod Manager) mods without DLLs: Railroader 0.6 doesn't load them itself; they work only if "
					+ "another mod reads them (Rex's Tool Box reads Reaper's sound packs, for example).");
			v.Ask = true;
		}
		foreach (PlannedMod p in plan.Mods)
		{
			v.Lines.Add(Describe(p));
			v.Ask |= p.Action is PlanAction.Downgrade or PlanAction.Blocked;
			if (p.Existing?.LocalEdit is string edit && p.Copies)
			{
				v.Lines.Add($"    your local edit in {edit} is replaced: if the update fixes what it was for, it can go");
				v.Ask = true;
			}
			if (p.ReplacesVortexFolder)
			{
				v.Lines.Add("    deployed by Vortex now: Vortex will report it as changed until Railroader is removed from Vortex");
				v.Ask = true;
			}
		}
		foreach (PlannedOverlay o in plan.Overlays)
		{
			v.Lines.Add($"• {o.Files.Count} add-on files into {o.Target.Manifest.Name} (\"{o.Target.FolderName}\"), put back whenever that mod is reinstalled");
		}
		v.Leftovers.AddRange(plan.Leftovers.Take(12).Select(m => $"    {m.Manifest.Name} {m.Manifest.Version} (\"{m.FolderName}\")"));
		if (plan.Leftovers.Count > 12)
		{
			v.Leftovers.Add($"    and {plan.Leftovers.Count - 12} more");
		}
		return v;
	}

	public static string Describe(PlannedMod p)
	{
		string folder = Path.GetFileName(p.Target);
		string version = p.Existing != null && p.Existing.Manifest.Version != p.Manifest.Version ? $"{p.Existing.Manifest.Version} → {p.Manifest.Version}" : p.Manifest.Version;
		string what = p.Action switch
		{
			PlanAction.Install => $"new, folder \"{folder}\"",
			PlanAction.Update => p.Reason ?? "update",
			PlanAction.Reinstall => "same version, copied again",
			PlanAction.Downgrade => "OLDER than the installed one",
			PlanAction.KeepInstalled => $"{(p.Shared ? "shared, " : "")}left as it is: {p.Reason}",
			_ => $"skipped: {p.Reason}",
		};
		return $"{(p.Copies ? "•" : "–")} {p.Manifest.Name} {version} ({what})";
	}
}
