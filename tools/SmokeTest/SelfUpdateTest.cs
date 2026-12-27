using System.Diagnostics;
using TetzModManager;

/// <summary>The manager's own update, into a folder whose name isn't plain ASCII: dotnet run -- selfupdate</summary>
internal static class SelfUpdateTest
{
	public static int Run(string data, string[] args)
	{
		string dir = args.Length > 1 ? data : Path.Combine(data, "Jürgen 100% ок"), from = Path.Combine(dir, "new"), to = Path.Combine(dir, "installed");
		if (args.Length > 1)
		{
			ManagerUpdate.ReplaceAfterExit(from, to);   // the child: starts the script, then exits
			return 0;
		}
		Files.TryDeleteDirectory(dir);
		Directory.CreateDirectory(from);
		Directory.CreateDirectory(to);
		// (stands in for the manager: started by the script, prints and ends)
		File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(from, "TetzModManager.exe"));
		File.WriteAllText(Path.Combine(from, "version.txt"), "new");
		File.WriteAllText(Path.Combine(to, "version.txt"), "the old one");
		ProcessStartInfo psi = new(Environment.ProcessPath!) { UseShellExecute = false };
		psi.ArgumentList.Add("selfupdate");
		psi.ArgumentList.Add("child");
		psi.Environment["TETZMM_DATA"] = dir;
		Directory.CreateDirectory(Path.Combine(dir, "work", "manager-update"));
		using (Process child = Process.Start(psi)!)
		{
			child.WaitForExit();
		}
		bool ok = false;
		for (int i = 0; i < 60 && !ok; i++)
		{
			Thread.Sleep(250);
			ok = File.ReadAllText(Path.Combine(to, "version.txt")) == "new";
		}
		Console.WriteLine((ok ? "PASS" : "FAIL") + " the update replaces the files in a folder with accents and a percent sign");
		return ok ? 0 : 1;
	}
}
