using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TetzModManager;

/// <summary>A release of the manager itself on GitHub.</summary>
public sealed record ManagerRelease(Version Version, string Tag, string ZipUrl, string? Sha256, string Page, string Notes);

/// <summary>Updates of the manager itself: the newest GitHub release, downloaded and swapped in once the manager has closed.</summary>
public static class ManagerUpdate
{
	public const string Repo = "Tetz95/TetzModManager";
	private const string ExeName = "TetzModManager.exe";

	/// <summary>The running version (major.minor.build).</summary>
	public static Version Current => Trim(typeof(ManagerUpdate).Assembly.GetName().Version ?? new Version(0, 0, 0));

	private static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

	public static Version? Parse(string tag) =>
		Version.TryParse(tag.Trim().TrimStart('v', 'V'), out Version? v) ? Trim(v) : null;

	private static HttpClient Http(TimeSpan timeout)
	{
		HttpClient http = new() { Timeout = timeout };
		http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TetzModManager", Current.ToString()));
		return http;
	}

	/// <summary>The newest published release with a zip, or null when it has none.</summary>
	public static async Task<ManagerRelease?> Latest(CancellationToken ct = default)
	{
		using HttpClient http = Http(TimeSpan.FromSeconds(30));
		http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		using JsonDocument doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct));
		JsonElement r = doc.RootElement;
		string tag = r.GetProperty("tag_name").GetString() ?? "";
		if (Parse(tag) is not Version version)
		{
			return null;
		}
		// Only the release's own zip, from this repository's download address.
		JsonElement zip = r.GetProperty("assets").EnumerateArray().FirstOrDefault(a => (a.GetProperty("name").GetString() ?? "") == $"TetzModManager-{version}.zip"
			&& (a.GetProperty("browser_download_url").GetString() ?? "").StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase));
		if (zip.ValueKind != JsonValueKind.Object)
		{
			return null;
		}
		string? digest = zip.TryGetProperty("digest", out JsonElement d) ? d.GetString() : null;
		return new ManagerRelease(version, tag, zip.GetProperty("browser_download_url").GetString()!,
			digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null, r.GetProperty("html_url").GetString() ?? "",
			r.TryGetProperty("body", out JsonElement b) ? b.GetString() ?? "" : "");
	}

	/// <summary>Downloads and extracts a release; returns the folder holding its exe.</summary>
	public static async Task<string> Download(ManagerRelease release, IProgress<double>? progress, CancellationToken ct = default)
	{
		string dir = Path.Combine(Settings.WorkDir, "manager-update");
		Files.TryDeleteDirectory(dir);
		Directory.CreateDirectory(dir);
		string zip = Path.Combine(dir, $"TetzModManager-{release.Version}.zip");
		using (HttpClient http = Http(TimeSpan.FromMinutes(10)))
		using (HttpResponseMessage resp = await http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
		{
			resp.EnsureSuccessStatusCode();
			long? total = resp.Content.Headers.ContentLength;
			await using Stream src = await resp.Content.ReadAsStreamAsync(ct);
			await using FileStream dst = File.Create(zip);
			byte[] buf = new byte[81920];
			long done = 0;
			int n;
			while ((n = await src.ReadAsync(buf, ct)) > 0)
			{
				await dst.WriteAsync(buf.AsMemory(0, n), ct);
				done += n;
				if (total > 0)
				{
					progress?.Report((double)done / total.Value);
				}
			}
		}
		// GitHub's own checksum of the file (a damaged or cut-off download; it can't tell a release someone else put there).
		if (release.Sha256 != null)
		{
			await using FileStream f = File.OpenRead(zip);
			if (!Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(f, ct)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException("The download doesn't match the checksum on GitHub: not installed. Try again.");
			}
		}
		string extract = Path.Combine(dir, "files");
		ZipFile.ExtractToDirectory(zip, extract);
		string? exe = Directory.EnumerateFiles(extract, ExeName, SearchOption.AllDirectories).FirstOrDefault();
		return exe != null ? Path.GetDirectoryName(exe)! : throw new InvalidDataException($"The release zip has no {ExeName}.");
	}

	/// <summary>
	/// Starts a hidden script that waits for this process to exit, copies the new files over the install folder and
	/// starts the manager again. The caller then closes the manager.
	/// </summary>
	public static void ReplaceAfterExit(string newDir, string installDir)
	{
		int pid = Environment.ProcessId;
		string dir = Path.Combine(Settings.WorkDir, "manager-update");
		string script = Path.Combine(dir, "apply.cmd");
		string log = Path.Combine(dir, "apply.log");
		string exe = Path.Combine(installDir, ExeName);
		StringBuilder s = new();
		// The script is UTF-8, and cmd reads it in the system's old code page unless told: a user name with an accent in the
		// path made the copy fail without a word. A % in a path is doubled, or cmd takes it for a variable.
		static string Q(string path) => "\"" + path.TrimEnd('\\').Replace("%", "%%") + "\"";
		// Windows' own tools by their full paths: another "find" (Git's, for one) can come first in PATH.
		string sys = Environment.SystemDirectory + "\\";
		s.AppendLine("@echo off");
		s.AppendLine("chcp 65001 >nul");
		s.AppendLine(":wait");
		s.AppendLine($"{sys}tasklist.exe /FI \"PID eq {pid}\" /NH | {sys}find.exe \" {pid} \" >nul");
		s.AppendLine($"if not errorlevel 1 ({sys}ping.exe -n 2 127.0.0.1 >nul & goto wait)");
		s.AppendLine($"{sys}robocopy.exe {Q(newDir)} {Q(installDir)} /E /R:10 /W:1 /NP /UNILOG:{Q(log)} >nul");
		s.AppendLine($"if errorlevel 8 echo failed>{Q(FailedMark)}");
		s.AppendLine($"start \"\" {Q(exe)}");
		File.Delete(FailedMark);
		File.WriteAllText(script, s.ToString(), new UTF8Encoding(false));
		Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{script}\"\"") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = dir });
	}

	private static string FailedMark => Path.Combine(Settings.WorkDir, "manager-update", "failed.txt");

	/// <summary>Whether the last update couldn't replace the files (said once, on the next start).</summary>
	public static string? TakeFailure()
	{
		if (!File.Exists(FailedMark))
		{
			return null;
		}
		File.Delete(FailedMark);
		return $"The manager's update couldn't replace its files, so this is still {Current}. Details: {Path.Combine(Settings.WorkDir, "manager-update", "apply.log")}. You can also download the release and unzip it over the manager's folder.";
	}

	/// <summary>The folder the running manager was started from, when it's an installed copy that can be replaced.</summary>
	public static string? InstallDir()
	{
		string dir = AppContext.BaseDirectory.TrimEnd('\\');
		return File.Exists(Path.Combine(dir, ExeName)) ? dir : null;
	}
}
