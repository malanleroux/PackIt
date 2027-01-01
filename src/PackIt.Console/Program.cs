using System.Text;
using PackIt.Core;

// A file that unpacks itself is often in the folder for downloads, where anything may be. So use only the libraries of Windows itself.
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace PackIt.Cli;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (SelfExtracting.Is(Environment.ProcessPath!)) return ExtractorWindow.Run(Environment.ProcessPath!);
        // Scripts read what it says, so that is the same everywhere.
        Texts.Use("en");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first time, clean up first. Whoever presses it again does not want to wait.
            e.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        };
        // A file or another program gets UTF-8. In a window, every character has to be shown, also of other languages.
        var old = Console.OutputEncoding;
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            return new Commands(ForConsole(), stop.Token).Run(args);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 109 or 232) { return Commands.Stopped; } // the program that reads the results has closed
        finally { Console.OutputEncoding = old; }
    }

    private static Terminal ForConsole() => new(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 16 * 1024), Console.Error)
    {
        Input = Console.OpenStandardInput,
        InputEncoding = Console.InputEncoding,
        Width = Console.IsErrorRedirected ? 0 : Console.WindowWidth,
        ReadKey = Console.IsInputRedirected || Console.IsErrorRedirected ? null : ReadKey,
    };

    private static ConsoleKeyInfo ReadKey(CancellationToken token)
    {
        // Waiting for a key cannot be stopped, so look now and then whether there is one.
        while (!Console.KeyAvailable)
            if (token.WaitHandle.WaitOne(30)) throw new OperationCanceledException(token);
        return Console.ReadKey(intercept: true);
    }
}
