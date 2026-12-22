using System.Text;

namespace TetzModManager;

/// <summary>
/// One change at a time: whoever changes mods, Preferences.json or the package list (the window, the command line tool)
/// holds %APPDATA%\TetzModManager\lock open meanwhile, and loads the package list after taking it. A file and not a
/// mutex: a job runs on several threads, and Windows lets go of it when a process ends. The holder's name is in the file.
/// </summary>
public sealed class WorkLock : IDisposable
{
	/// <summary>Held by a window that uses the lock (0.4.0 on), for the command line tool: older ones don't.</summary>
	public static string WindowMutex => @"Local\TetzModManager.UsesLock" + Settings.Scope;

	/// <summary>Held by any open window.</summary>
	public static string SingleMutex => @"Local\TetzModManager.Single" + Settings.Scope;

	private readonly FileStream _file;

	private WorkLock(FileStream file) => _file = file;

	private static string FilePath => Path.Combine(Settings.DataDir, "lock");

	public static WorkLock? TryTake(string who)
	{
		Directory.CreateDirectory(Settings.DataDir);
		FileStream f;
		try
		{
			f = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
		f.SetLength(0);
		f.Write(Encoding.UTF8.GetBytes(who));
		f.Flush();
		return new WorkLock(f);
	}

	/// <summary>Waits for the lock; null when it's still held after the wait.</summary>
	public static async Task<WorkLock?> Take(string who, TimeSpan wait, Action<string>? waiting = null)
	{
		DateTime until = DateTime.UtcNow + wait;
		bool said = false;
		while (true)
		{
			if (TryTake(who) is WorkLock got)
			{
				return got;
			}
			if (DateTime.UtcNow >= until)
			{
				return null;
			}
			if (!said)
			{
				said = true;
				waiting?.Invoke(Holder() ?? "another job");
			}
			await Task.Delay(250);
		}
	}

	/// <summary>Who holds the lock now, or null.</summary>
	public static string? Holder()
	{
		if (!File.Exists(FilePath))
		{
			return null;
		}
		try
		{
			using (new FileStream(FilePath, FileMode.Open, FileAccess.Write, FileShare.Read))
			{
				return null;
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
		try
		{
			using FileStream f = new(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using StreamReader r = new(f);
			return r.ReadToEnd() is { Length: > 0 } who ? who : "another job";
		}
		catch (IOException)
		{
			return "another job";
		}
	}

	public void Dispose()
	{
		try
		{
			_file.SetLength(0);
		}
		catch (IOException)
		{
		}
		_file.Dispose();
	}
}
