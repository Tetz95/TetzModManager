using System.Text.Json;

namespace TetzModManager;

/// <summary>
/// The tool's own JSON files (settings, package list): written whole or not at all, with the last good one beside it
/// (.bak). One that can't be read is kept as .corrupt and the .bak is used; it used to count as empty, and the next save
/// then replaced every package, link and archive with nothing.
/// </summary>
internal static class JsonFile
{
	/// <summary>What went wrong reading a file, for the log; cleared by <see cref="TakeProblem"/>.</summary>
	private static string? _problem;

	public static string? TakeProblem() => Interlocked.Exchange(ref _problem, null);

	/// <summary>The file, else its .bak, else null (and <paramref name="unreadable"/> says whether there was one).</summary>
	public static T? Read<T>(string path, Func<T, bool> good, out bool unreadable) where T : class
	{
		unreadable = false;
		if (!File.Exists(path))
		{
			return null;
		}
		if (Parse(path, good) is T t)
		{
			return t;
		}
		string corrupt = path + ".corrupt";
		File.Copy(path, corrupt, true);
		if (File.Exists(path + ".bak") && Parse(path + ".bak", good) is T old)
		{
			_problem = $"{Path.GetFileName(path)} couldn't be read, so the copy from the save before it is used. The unreadable one is kept as {corrupt}.";
			return old;
		}
		unreadable = true;
		_problem = $"{Path.GetFileName(path)} couldn't be read and there's no earlier copy: starting empty. The unreadable one is kept as {corrupt}.";
		return null;
	}

	private static T? Parse<T>(string path, Func<T, bool> good) where T : class
	{
		try
		{
			return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Settings.Json) is T t && good(t) ? t : null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	public static void Write<T>(string path, T value, Func<T, bool> good) where T : class
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		string tmp = path + ".tmp";
		File.WriteAllText(tmp, JsonSerializer.Serialize(value, Settings.Json));
		if (File.Exists(path) && Parse(path, good) != null)
		{
			File.Copy(path, path + ".bak", true);
		}
		File.Move(tmp, path, true);
	}
}
