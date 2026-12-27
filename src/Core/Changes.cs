namespace TetzModManager;

/// <summary>
/// The file changes of one install, roll back or uninstall, so a failure part-way (a locked file, a full disk, an archive
/// drive that isn't there) puts everything back as it was: every change is noted with its undo before the next one, and
/// what it replaced is only set aside until <see cref="Commit"/>. Without it a failed install left some mods new, some
/// half-copied, and Preferences.json and the package list out of step with the folders.
/// </summary>
public sealed class Changes
{
	private readonly Stack<Action> _undo = new();
	private readonly List<string> _aside = [];
	private readonly List<Action> _after = [];

	/// <summary>Moves a folder.</summary>
	public void Move(string from, string to)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(to)!);
		Files.MoveDirectory(from, to);
		_undo.Push(() => Files.MoveDirectory(to, from));
	}

	/// <summary>Takes a folder away: deleted when all is done, back in its place if something fails. Returns where it is until then.</summary>
	public string SetAside(string folder)
	{
		string to = Temporary();
		Move(folder, to);
		return to;
	}

	/// <summary>Copies a folder to where nothing is yet.</summary>
	public void CopyNew(string from, string to)
	{
		_undo.Push(() => Files.TryDeleteDirectory(to));
		Files.CopyDirectory(from, to);
	}

	/// <summary>Copies a file, over an existing one too.</summary>
	public void CopyFile(string from, string to)
	{
		Remember(to);
		Directory.CreateDirectory(Path.GetDirectoryName(to)!);
		File.Copy(from, to, true);
	}

	/// <summary>
	/// Makes room for a file about to be written: one already there is renamed (".old", so nothing is copied: archives can
	/// be gigabytes) until everything has worked.
	/// </summary>
	public void MakeRoom(string path)
	{
		if (!File.Exists(path))
		{
			_undo.Push(() => File.Delete(path));
			return;
		}
		string old = path + ".old";
		File.Move(path, old, true);
		_undo.Push(() => File.Move(old, path, true));
		_after.Add(() => File.Delete(old));
	}

	public void DeleteFile(string path)
	{
		if (File.Exists(path))
		{
			Remember(path);
			File.Delete(path);
		}
	}

	/// <summary>A file about to be written (or deleted) by someone else, Preferences.json for example: put back on failure.</summary>
	public void Remember(string path)
	{
		if (!File.Exists(path))
		{
			_undo.Push(() => File.Delete(path));
			return;
		}
		string kept = Temporary();
		File.Copy(path, kept);
		_undo.Push(() => File.Copy(kept, path, true));
	}

	/// <summary>Something to do only once everything has worked (deleting the archive the new one replaces).</summary>
	public void Afterwards(Action what) => _after.Add(what);

	/// <summary>Everything worked: what was set aside goes. A leftover that can't be deleted isn't worth failing for.</summary>
	public void Commit(Action<string> log)
	{
		_undo.Clear();
		foreach (Action a in _after)
		{
			Try(a, "Tidying up", log);
		}
		Discard(log);
	}

	/// <summary>Puts everything back, newest change first. What can't be put back is named, with where its copy is.</summary>
	public void Undo(Action<string> log)
	{
		bool all = true;
		while (_undo.TryPop(out Action? undo))
		{
			all &= Try(undo, "Putting things back", log);
		}
		if (all)
		{
			Discard(log);
			log("  Everything was put back as it was before.");
		}
		else
		{
			log($"  ! Not everything could be put back. The replaced files are still in {Settings.WorkDir}: "
				+ string.Join(", ", _aside.Where(p => Directory.Exists(p) || File.Exists(p)).Select(Path.GetFileName)));
		}
	}

	private string Temporary()
	{
		Directory.CreateDirectory(Settings.WorkDir);
		string path = Path.Combine(Settings.WorkDir, Guid.NewGuid().ToString("N")[..12]);
		_aside.Add(path);
		return path;
	}

	private void Discard(Action<string> log)
	{
		foreach (string p in _aside)
		{
			Try(() =>
			{
				Files.TryDeleteDirectory(p);
				File.Delete(p);
			}, "Tidying up", log);
		}
		_aside.Clear();
	}

	private static bool Try(Action a, string what, Action<string> log)
	{
		try
		{
			a();
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			log($"  ! {what}: {e.Message}");
			return false;
		}
	}
}
