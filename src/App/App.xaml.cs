using System.IO;
using System.IO.Pipes;
using System.Windows;

namespace TetzModManager.App;

/// <summary>
/// One window at a time: a second start (an nxm link clicked on the website) hands its arguments to the running window
/// over a named pipe and exits.
/// </summary>
public partial class App : Application
{
	private static string PipeName => $"TetzModManager.Links{Settings.Scope}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";   // (each signed-in user's window has its own)
	private Mutex? _single;
	private Mutex? _usesLock;

	protected override void OnStartup(StartupEventArgs e)
	{
		base.OnStartup(e);
		// Anything not caught where it happened: said, logged, and the window stays (it may be in the middle of an install).
		DispatcherUnhandledException += (_, x) =>
		{
			x.Handled = true;
			if (MainWindow is MainWindow { IsLoaded: true } w)
			{
				w.ShowError(x.Exception);
				return;
			}
			MessageBox.Show(x.Exception.ToString(), "Tetz's Mod Manager couldn't start");
			Shutdown(1);
		};
		if (Environment.GetEnvironmentVariable("TETZMM_SNAPSHOT") != null)
		{
			MainWindow = new MainWindow(); // a test render, beside a running manager
			MainWindow.Show();
			return;
		}
		_single = new Mutex(true, WorkLock.SingleMutex, out bool first);
		if (!first)
		{
			try
			{
				using NamedPipeClientStream client = new(".", PipeName, PipeDirection.Out);
				client.Connect(5000);
				using StreamWriter w = new(client);
				foreach (string arg in e.Args)
				{
					w.WriteLine(arg);
				}
			}
			catch (Exception ex) when (ex is IOException or TimeoutException)
			{
				MessageBox.Show("Tetz's Mod Manager is already open but didn't answer: " + ex.Message, "Tetz's Mod Manager");
			}
			Shutdown();
			return;
		}
		_usesLock = new Mutex(false, WorkLock.WindowMutex);
		MainWindow window = new();
		MainWindow = window;
		window.Show();
		Task.Run(() => Listen(window));
		foreach (string arg in e.Args)
		{
			window.HandleArgument(arg);
		}
	}

	private static async Task Listen(MainWindow window)
	{
		while (true)
		{
			try
			{
				await using NamedPipeServerStream server = new(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
				await server.WaitForConnectionAsync();
				using StreamReader r = new(server);
				string? line;
				while ((line = await r.ReadLineAsync()) != null)
				{
					string arg = line;
					window.Dispatcher.Invoke(() =>
					{
						window.Activate();
						window.HandleArgument(arg);
					});
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				await Task.Delay(1000);   // (it was tried again at once, for as long as it failed)
			}
		}
	}

	protected override void OnExit(ExitEventArgs e)
	{
		_usesLock?.Dispose();
		_single?.Dispose();
		base.OnExit(e);
	}
}
