using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PackIt;

/// <summary>
/// Finds out whether there is a newer PackIt. It only asks GitHub for the newest version number, at most once a day by itself, and
/// sends nothing about the user, the files or this PC.
/// </summary>
/// <param name="settings">The registry key in which it remembers the user's choice and what it found.</param>
/// <param name="network">Answers the question to GitHub.</param>
[SupportedOSPlatform("windows")]
internal sealed class UpdateCheck(string settings, Version current, HttpMessageHandler network, Func<DateTime> now)
{
    /// <summary>Always leads to the newest release.</summary>
    public const string DownloadPage = "https://github.com/malanleroux/PackIt/releases/latest";

    /// <summary>The PackIt for ARM PCs has files of its own. Another one would take away the right-click menu there.</summary>
    public static string HowToUpdate(bool isInstalled, Architecture processor)
    {
        var text = isInstalled ? T("Download PackIt-Setup.exe, close PackIt, and run the file.") : T("Download PackIt.exe, close PackIt, and replace the file you use now.");
        return processor != Architecture.Arm64 ? text : text.Replace("PackIt-Setup.exe", "PackIt-Setup-arm64.exe").Replace("PackIt.exe", "PackIt-arm64.exe");
    }

    private const string EnabledValue = "CheckForUpdates", LastValue = "LastUpdateCheck", NewestValue = "NewestVersion", SkippedValue = "SkippedVersion";

    public static UpdateCheck ForThisUser() => new(@"HKEY_CURRENT_USER\Software\PackIt", typeof(UpdateCheck).Assembly.GetName().Version!,
        // The answer is a redirect to the page of the newest version. Its address is all there is to know.
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10) }, () => DateTime.UtcNow);

    public Version Current { get; } = Short(current);

    public bool IsEnabled
    {
        get => Registry.GetValue(settings, EnabledValue, 1) is not 0;
        set => Registry.SetValue(settings, EnabledValue, value ? 1 : 0);
    }

    /// <summary>The newer version to tell the user about, as far as known from the last check.</summary>
    public Version? Newer => IsEnabled && Read(NewestValue) is { } newest && newest > Current && newest != Read(SkippedValue) ? newest : null;

    /// <summary>Whether it is time to check again.</summary>
    public bool IsDue
    {
        get
        {
            if (!IsEnabled) return false;
            if (Registry.GetValue(settings, LastValue, null) is not long last) return true;
            var passed = now().Ticks - last;
            return passed is < 0 or >= TimeSpan.TicksPerDay; // less than nothing if the clock was wrong before
        }
    }

    public void Skip(Version version) => Registry.SetValue(settings, SkippedValue, version.ToString());

    /// <summary>Asks for the newest version. Returns it if it is newer than this one, even if the user skipped it.</summary>
    /// <exception cref="HttpRequestException">There is no connection, or no usable answer.</exception>
    public async Task<Version?> CheckAsync()
    {
        using var client = new HttpClient(network, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using var question = new HttpRequestMessage(HttpMethod.Head, DownloadPage);
        question.Headers.UserAgent.ParseAdd("PackIt");
        HttpResponseMessage answer;
        try { answer = await client.SendAsync(question); }
        catch (OperationCanceledException ex) { throw new HttpRequestException(T("GitHub did not answer in time."), ex); }
        using (answer)
        {
            if (answer.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently) || VersionIn(answer.Headers.Location) is not { } newest)
                throw new HttpRequestException(T("GitHub did not tell the newest version."));
            Registry.SetValue(settings, NewestValue, newest.ToString());
            Registry.SetValue(settings, LastValue, now().Ticks, RegistryValueKind.QWord);
            return newest > Current ? newest : null;
        }
    }

    /// <summary>The version in an address that ends with "/releases/tag/v1.2.3".</summary>
    private static Version? VersionIn(Uri? page)
    {
        const string before = "/releases/tag/v";
        var address = page?.OriginalString ?? "";
        var start = address.LastIndexOf(before, StringComparison.Ordinal);
        return start >= 0 && Version.TryParse(address[(start + before.Length)..], out var version) ? Short(version) : null;
    }

    private Version? Read(string name) => Version.TryParse(Registry.GetValue(settings, name, null) as string, out var version) ? version : null;

    // Without this, "1.2" and "1.2.0" would be different versions.
    private static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
