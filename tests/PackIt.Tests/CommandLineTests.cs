using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PackIt.Cli;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>These run the commands as packit.exe does, with the answers of an imaginary user.</summary>
public sealed class CommandLineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-console-").FullName;
    private readonly StringWriter _output = new(), _problems = new();
    private readonly Queue<ConsoleKeyInfo> _keys = new();
    private bool _hasUser;
    private string _input = "";

    public CommandLineTests()
    {
        Directory.CreateDirectory(At("data/sub"));
        File.WriteAllText(At("data/one.txt"), "one");
        File.WriteAllText(At("data/two.log"), "two");
        File.WriteAllText(At("data/sub/three.txt"), "three");
    }

    public void Dispose() => Others.DeleteFolder(_root);

    private string At(string path) => Path.Combine(_root, path);

    private int Run(params string[] args)
    {
        _output.GetStringBuilder().Clear();
        _problems.GetStringBuilder().Clear();
        var terminal = new Terminal(_output, _problems)
        {
            Input = () => new MemoryStream(Encoding.UTF8.GetBytes(_input)),
            ReadKey = _hasUser ? _ => _keys.Dequeue() : null,
        };
        return new Commands(terminal, default).Run(args);
    }

    private void Type(string text)
    {
        _hasUser = true;
        foreach (var c in text) _keys.Enqueue(c == '\n' ? new('\r', ConsoleKey.Enter, false, false, false) : new(c, ConsoleKey.NoName, false, false, false));
    }

    private string[] NamesIn(string archive, string? password = null) => [.. ArchiveReader.List(At(archive), password).Items.Where(i => !i.IsDirectory).Select(i => i.Path).Order(StringComparer.Ordinal)];

    [Fact]
    public void A_whole_round()
    {
        Assert.Equal(Commands.Fine, Run("add", At("a.7z"), At("data")));
        Assert.Equal(["data/one.txt", "data/sub/three.txt", "data/two.log"], NamesIn("a.7z"));
        Assert.Equal(Commands.Fine, Run("A", At("a.7z"), At("data/one.txt"), "--into", "extra/more"));
        Assert.Equal(Commands.Fine, Run("rename", At("a.7z"), "DATA/two.log", "data/2.log"));
        Assert.Equal(Commands.Fine, Run("delete", At("a.7z"), @"data\sub"));
        Assert.Equal(["data/2.log", "data/one.txt", "extra/more/one.txt"], NamesIn("a.7z"));
        Assert.Equal(Commands.Fine, Run("test", At("a.7z")));
        Assert.Equal(Commands.Fine, Run("extract", At("a.7z"), "**/*.txt", "--to=" + At("out"), "--quiet"));
        Assert.Equal("", _output.ToString());
        Assert.Equal(["one.txt", "one.txt"], Directory.GetFiles(At("out"), "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void A_split_archive_is_not_replaced()
    {
        Assert.Equal(Commands.Fine, Run("add", At("a.zip"), At("data/one.txt"), "--split", "64KB"));
        var before = File.ReadAllBytes(At("a.zip.001"));
        Assert.Equal(Commands.Failed, Run("add", At("a.zip"), At("data/two.log"), "--split", "64KB"));
        Assert.Contains("a.zip.001", _problems.ToString());
        Assert.Equal(before, File.ReadAllBytes(At("a.zip.001")));
    }

    [Fact]
    public void The_type_follows_the_name_and_packit_is_the_default()
    {
        Assert.Equal(Commands.Fine, Run("add", At("a"), At("data/*")));
        Assert.Equal(3, NamesIn("a.packit").Length);
        Assert.Equal(Commands.Failed, Run("add", At("a.rar"), At("data")));
        Assert.False(File.Exists(At("a.rar")) || File.Exists(At("a.rar.packit")));
        Assert.Equal(Commands.Fine, Run("add", At("into.zip"), At("data/one.txt"), "--into", "x/y"));
        Assert.Equal(["x/y/one.txt"], NamesIn("into.zip"));
    }

    [Fact]
    public void Splitting_and_repairing()
    {
        File.WriteAllBytes(At("data/big.bin"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(200_000));
        Assert.Equal(Commands.Fine, Run("add", At("s.zip"), At("data"), "--split", "100 KB"));
        Assert.True(File.Exists(At("s.zip.002")) && !File.Exists(At("s.zip.003")) && !File.Exists(At("s.zip")));
        Assert.Equal(Commands.Fine, Run("test", At("s.zip.001")));
        Assert.Equal(Commands.Failed, Run("add", At("t.zip"), At("data"), "--split", "little"));

        Run("add", At("whole.zip"), At("data"));
        File.WriteAllBytes(At("cut.zip"), File.ReadAllBytes(At("whole.zip"))[..^60]);
        Assert.Equal(Commands.Fine, Run("repair", At("cut.zip"), "--to", At("saved.zip")));
        Assert.Equal(4, NamesIn("saved.zip").Length);
        Assert.Equal(Commands.Failed, Run("repair", At("cut.zip"), "--to", At("saved.zip"))); // never replaces anything
    }

    [Theory]
    [InlineData("20MB", 20L << 20), InlineData("64k", 65536L), InlineData("4.5 gb", 4831838208L), InlineData("1,5 MB", 1572864L), InlineData("70000", 70000L)]
    [InlineData("10 KB", null), InlineData("", null), InlineData("-5 MB", null), InlineData("big", null), InlineData("99999999999999 TB", null)]
    public void Sizes(string typed, long? size) => Assert.Equal(size, SplitFiles.ParseSize(typed));

    [Fact]
    public void Passwords_come_from_a_question_a_file_or_another_program()
    {
        Type("geheim ä\ngeheim b\ngeheim ä\ngeheim ä\n"); // the first time with a mistake
        Assert.Equal(Commands.Fine, Run("add", At("p.zip"), At("data"), "--password"));
        Assert.DoesNotContain("geheim", _output.ToString() + _problems);

        Type("wrong\ngeheim ä\n");
        Assert.Equal(Commands.Fine, Run("test", At("p.zip")));

        _hasUser = false;
        Assert.Equal(Commands.NeedsPassword, Run("test", At("p.zip")));
        _input = "geheim ä\r\n";
        Assert.Equal(Commands.Fine, Run("test", At("p.zip"), "--password-from", "-"));
        File.WriteAllText(At("pw.txt"), "geheim ä\r\nsecond line", Encoding.Unicode);
        Assert.Equal(Commands.Fine, Run("test", At("p.zip"), "--password-from", At("pw.txt")));
        File.WriteAllText(At("pw.txt"), "no");
        Assert.Equal(Commands.NeedsPassword, Run("test", At("p.zip"), "--password-from", At("pw.txt")));

        // New files without a password beside others that have one would be easy to overlook.
        Assert.Equal(Commands.NeedsPassword, Run("add", At("p.zip"), At("data/one.txt")));
        Assert.Equal(Commands.Fine, Run("add", At("p.zip"), At("data/one.txt"), "--encryption", "none"));
    }

    [Fact]
    public void A_password_on_the_command_line_is_refused_and_not_repeated()
    {
        Assert.Equal(Commands.Failed, Run("add", At("a.zip"), At("data"), "--password=hunter2"));
        Assert.DoesNotContain("hunter2", _problems.ToString());
        Assert.False(File.Exists(At("a.zip")));
    }

    [Fact]
    public void Files_that_are_there_already()
    {
        Run("add", At("a.zip"), At("data/one.txt"));
        Directory.CreateDirectory(At("out"));
        void Reset() { foreach (var f in Directory.GetFiles(At("out"))) File.Delete(f); File.WriteAllText(At("out/one.txt"), "mine"); }

        Reset();
        Assert.Equal(Commands.Fine, Run("extract", At("a.zip"), "--to", At("out"))); // nobody to ask, so nothing gets lost
        Assert.Equal(("mine", 2), (File.ReadAllText(At("out/one.txt")), Directory.GetFiles(At("out")).Length));
        Reset();
        Run("extract", At("a.zip"), "--to", At("out"), "--existing", "skip");
        Assert.Equal(("mine", 1), (File.ReadAllText(At("out/one.txt")), Directory.GetFiles(At("out")).Length));
        Reset();
        Type("?r");
        Run("extract", At("a.zip"), "--to", At("out"));
        Assert.Equal(("one", 1), (File.ReadAllText(At("out/one.txt")), Directory.GetFiles(At("out")).Length));
    }

    [Fact]
    public void Problems_give_a_number_and_a_message()
    {
        File.WriteAllText(At("data/one.txt"), "unmistakable");
        Run("add", At("good.zip"), At("data"), "--level", "store");
        var bytes = File.ReadAllBytes(At("good.zip"));
        bytes[bytes.AsSpan().IndexOf("unmistakable"u8)] ^= 1;
        File.WriteAllBytes(At("bad.zip"), bytes);
        Assert.Equal(Commands.Problems, Run("test", At("*.zip")));
        Assert.Contains("good.zip: No problems found", _output.ToString());
        Assert.NotEqual("", _problems.ToString());

        foreach (string[] wrong in new string[][] { ["fly"], ["add", At("x.zip")], ["list"], ["list", At("good.zip"), "--to", "x"], ["extract", At("good.zip"), "--existing", "maybe"],
            ["extract", At("good.zip"), "nothing.txt"], ["test", At("none.zip")], ["extract", At("good.zip"), "--to"] })
        {
            Assert.Equal(Commands.Failed, Run(wrong));
            Assert.NotEqual("", _problems.ToString());
        }
        Assert.Equal(Commands.Fine, Run("list", At("good.zip"), "--help"));
    }

    [Fact]
    public void The_list_is_readable_for_people_and_for_programs()
    {
        File.WriteAllText(At("data/Grüße \u202Etxt.exe"), "x"); // would show as "Grüße exe.txt"
        Run("add", At("a.zip"), At("data"));

        Assert.Equal(Commands.Fine, Run("list", At("a.zip")));
        Assert.Contains("data/Grüße _txt.exe", _output.ToString());

        Run("list", At("a.zip"), "--json", "data/**");
        using var json = JsonDocument.Parse(_output.ToString());
        Assert.Contains(json.RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("path").GetString() == "data/Grüße \u202Etxt.exe" && i.GetProperty("size").GetInt64() == 1);
    }
}

/// <summary>These use a temporary folder and registry key, never the real PATH of whoever runs them.</summary>
[SupportedOSPlatform("windows")]
public sealed class CommandLineOptionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-path-").FullName;
    private readonly string _keyName = @"Software\PackIt tests\" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _environment;

    public CommandLineOptionTests() => _environment = Registry.CurrentUser.CreateSubKey(_keyName);

    public void Dispose()
    {
        _environment.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_keyName);
        Others.DeleteFolder(_root);
    }

    private string Folder => Path.Combine(_root, "Command line");
    private string Tool => Path.Combine(Folder, "packit.exe");
    private CommandLine Option(string contents = "tool 1", string exe = @"C:\nowhere\PackIt.exe") => new(_environment, Folder, () => new MemoryStream(Encoding.UTF8.GetBytes(contents)), exe);
    private (object? Value, RegistryValueKind Kind) PathNow => (_environment.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames), _environment.GetValueKind("Path"));

    [Theory]
    [InlineData(@"%USERPROFILE%\bin;C:\Tools", RegistryValueKind.ExpandString), InlineData(@"C:\Tools;", RegistryValueKind.String)]
    public void On_and_off_leaves_the_rest_of_the_path_alone(string before, RegistryValueKind kind)
    {
        _environment.SetValue("Path", before, kind);
        var option = Option();
        Assert.False(option.IsEnabled);

        option.Enable();
        option.Enable();
        Assert.True(option.IsEnabled);
        Assert.Equal((before.TrimEnd(';') + ";" + Folder, kind), PathNow);
        Assert.Equal("tool 1", File.ReadAllText(Tool));

        option.Disable();
        Assert.False(option.IsEnabled);
        Assert.Equal((before.TrimEnd(';'), kind), PathNow);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void Works_without_a_path_and_follows_a_new_version()
    {
        Option().Enable();
        Assert.Equal((Folder, RegistryValueKind.ExpandString), PathNow);

        Option("tool 2").Refresh(); // the same PackIt.exe, but newer
        Assert.Equal("tool 2", File.ReadAllText(Tool));

        var other = Path.Combine(_root, "PackIt.exe");
        File.WriteAllText(other, "");
        Option("tool 2", other).Enable();
        Option("tool 3").Refresh(); // the one in use still exists, so a second copy leaves it alone
        Assert.Equal(("tool 2", other), (File.ReadAllText(Tool), Option().Program));
    }

    [Fact]
    public void Two_windows_that_open_after_an_update_do_not_lose_it()
    {
        for (var round = 0; round < 10; round++)
        {
            Option().Enable();
            var big = new string('x', 2_000_000) + round;
            Parallel.Invoke([.. Enumerable.Repeat(() => Option(big).Refresh(), 4)]);
            Assert.Equal(big, File.ReadAllText(Tool));
            Option(big).Disable();
        }
    }

    [Fact]
    public void A_command_that_is_still_running_is_not_in_the_way()
    {
        HashSet<string> Moved() => [.. Directory.GetFiles(Path.GetTempPath(), "PackIt-old-*.exe")];
        var before = Moved();
        Option().Enable();
        // Windows lets nobody delete a program that is running, but it can be moved.
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Tool, overwrite: true);
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Tool, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            Option("tool 2").Enable();
            Assert.Equal("tool 2", File.ReadAllText(Tool));
            Option("tool 2").Disable();
            Assert.False(Directory.Exists(Folder));
            Assert.False(running.HasExited);
            TempFolders.DeleteOldPrograms();
            Assert.NotEmpty(Moved().Except(before)); // it is still running
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
        BusyFile.Retry(() =>
        {
            TempFolders.DeleteOldPrograms();
            if (Moved().Except(before).Any()) throw new IOException("still in use", unchecked((int)0x80070020));
        });
    }
}
