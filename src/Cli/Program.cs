using System.Text;
using TetzModManager.Cli;

Console.OutputEncoding = new UTF8Encoding(false);
return await Commands.Run(args, Console.Out, Console.Error);
