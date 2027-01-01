using System.Text;
using PackIt.Core;

namespace PackIt.Cli;

/// <summary>Where results and messages go, and who answers questions. The tests have one of their own.</summary>
internal sealed class Terminal(TextWriter output, TextWriter error) : IProgress<ProgressInfo>
{
    /// <summary>Gets everything that is not a result: problems, questions and progress.</summary>
    private readonly TextWriter _error = error;
    private readonly Lock _lock = new();
    private bool _hasProgress;

    public Func<Stream> Input { get; init; } = () => Stream.Null;

    /// <summary>For input that is not UTF-8.</summary>
    public Encoding InputEncoding { get; init; } = Encoding.UTF8;

    /// <summary>How many characters fit on a line, or 0 if nobody watches. Then there is no progress.</summary>
    public int Width { get; init; }

    /// <summary>Waits for a key without showing it. Null if nobody can answer.</summary>
    public Func<CancellationToken, ConsoleKeyInfo>? ReadKey { get; init; }

    public bool CanAsk => ReadKey is not null;

    /// <summary>Writes a line of a result. Until <see cref="Flush"/> it may not be visible yet.</summary>
    public void Write(string line) => output.WriteLine(Clean(line));

    public void Flush() => output.Flush();

    public void Say(string line)
    {
        ClearProgress();
        Write(line);
        Flush();
    }

    public void Complain(string line)
    {
        ClearProgress();
        Flush();
        _error.WriteLine(Clean(line));
        _error.Flush();
    }

    /// <summary>Asks for a password, which stays invisible. It may be empty.</summary>
    public string AskPassword(string question, CancellationToken token)
    {
        Ask(question);
        var typed = new StringBuilder();
        for (ConsoleKeyInfo key; (key = ReadKey!(token)).Key != ConsoleKey.Enter;)
        {
            if (key.Key == ConsoleKey.Escape) typed.Clear();
            else if (key.Key == ConsoleKey.Backspace) typed.Length -= typed.Length == 0 ? 0 : typed.Length > 1 && char.IsLowSurrogate(typed[^1]) ? 2 : 1;
            else if (key.KeyChar >= ' ') typed.Append(key.KeyChar);
        }
        EndQuestion();
        return typed.ToString();
    }

    /// <summary>Waits until one of these keys is pressed. Escape stops the program.</summary>
    public char AskKey(string question, string keys, CancellationToken token)
    {
        Ask(question);
        while (true)
        {
            var key = ReadKey!(token);
            if (key.Key == ConsoleKey.Escape) { EndQuestion(); throw new OperationCanceledException(); }
            if (keys.Contains(char.ToLowerInvariant(key.KeyChar)))
            {
                EndQuestion();
                return char.ToLowerInvariant(key.KeyChar);
            }
        }
    }

    private void Ask(string question)
    {
        ClearProgress();
        Flush();
        _error.Write(Clean(question) + " ");
        _error.Flush();
    }

    private void EndQuestion()
    {
        _error.WriteLine();
        _error.Flush();
    }

    /// <summary>Shows how far it is, on a line that the next report replaces.</summary>
    public void Report(ProgressInfo value)
    {
        if (Width < 20) return;
        var percent = value.BytesTotal > 0 ? $"{Math.Clamp(value.BytesDone * 100.0 / value.BytesTotal, 0, 100),3:0}%  " : "";
        var name = Shorten(Clean(value.CurrentFile), Width - 1 - percent.Length);
        lock (_lock)
        {
            _error.Write($"\r{new string(' ', Width - 1)}\r{percent}{name}");
            _error.Flush();
            _hasProgress = true;
        }
    }

    public void ClearProgress()
    {
        lock (_lock)
        {
            if (!_hasProgress) return;
            _error.Write($"\r{new string(' ', Width - 1)}\r");
            _error.Flush();
            _hasProgress = false;
        }
    }

    /// <summary>Keeps the end, which says most. Chinese, Japanese and Korean characters are twice as wide as others.</summary>
    private static string Shorten(string text, int width)
    {
        static int CellsOf(char c) => c < 0x1100 ? 1 : 2;
        if (text.Sum(CellsOf) <= width) return text;
        var start = text.Length;
        for (var left = width - 3; start > 0 && (left -= CellsOf(text[start - 1])) >= 0;) start--;
        if (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return "..." + text[start..];
    }

    /// <summary>
    /// A name in an archive can hold characters that give the terminal commands, or that turn the text around so that "exe.jpg" seems
    /// to be a picture.
    /// </summary>
    private static string Clean(string text) =>
        text.Any(IsTrick) ? string.Concat(text.Select(c => IsTrick(c) ? '_' : c)) : text;

    private static bool IsTrick(char c) => (char.IsControl(c) && c is not ('\n' or '\r')) || c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
