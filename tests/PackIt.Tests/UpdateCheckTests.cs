using System.Net;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PackIt.Tests;

[SupportedOSPlatform("windows")]
public sealed class UpdateCheckTests : IDisposable
{
    private sealed class Network(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Questions { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Questions.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private readonly string _name = $@"Software\PackIt-test-{Guid.NewGuid():N}";
    private DateTime _now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_name, throwOnMissingSubKey: false);

    private static HttpResponseMessage Release(string tag) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://github.com/malanleroux/PackIt/releases/tag/" + tag) } };

    private UpdateCheck Make(HttpMessageHandler network, string current = "1.1.0.0") => new($@"HKEY_CURRENT_USER\{_name}", new Version(current), network, () => _now);

    [Theory]
    [InlineData("v1.2.0", "1.2.0")]
    [InlineData("v1.2", "1.2.0")]
    [InlineData("v1.10.0", "1.10.0")]
    [InlineData("v1.1.0", null)]
    [InlineData("v1.1", null)]
    [InlineData("v1.0.9", null)]
    public async Task Only_a_newer_version_is_reported(string tag, string? expected)
    {
        var check = Make(new Network(_ => Release(tag)));
        Assert.Equal(expected, (await check.CheckAsync())?.ToString());
        Assert.Equal(expected, check.Newer?.ToString()); // also remembered
    }

    [Fact]
    public async Task Nothing_about_the_user_is_sent()
    {
        var network = new Network(_ => Release("v1.2.0"));
        await Make(network).CheckAsync();
        var question = Assert.Single(network.Questions);
        Assert.Equal(UpdateCheck.DownloadPage, question.RequestUri!.ToString());
        Assert.Null(question.Content);
        Assert.Equal("User-Agent: PackIt", question.Headers.ToString().Trim());
    }

    [Fact]
    public async Task It_checks_once_a_day_and_not_at_all_when_switched_off()
    {
        var check = Make(new Network(_ => Release("v1.2.0")));
        Assert.True(check.IsEnabled);
        Assert.True(check.IsDue);
        await check.CheckAsync();
        Assert.False(check.IsDue);
        _now = _now.AddHours(23);
        Assert.False(check.IsDue);
        _now = _now.AddHours(1);
        Assert.True(check.IsDue);
        _now = _now.AddYears(-1); // the clock was wrong
        Assert.True(check.IsDue);
        check.IsEnabled = false;
        Assert.False(check.IsDue);
        Assert.Null(check.Newer);
    }

    [Fact]
    public async Task A_skipped_version_stays_away_but_a_later_one_does_not()
    {
        var tag = "v1.2.0";
        var check = Make(new Network(_ => Release(tag)));
        check.Skip((await check.CheckAsync())!);
        Assert.Null(check.Newer);
        Assert.NotNull(await check.CheckAsync()); // whoever asks gets an answer
        tag = "v1.3.0";
        await check.CheckAsync();
        Assert.Equal("1.3.0", check.Newer?.ToString());
    }

    [Fact]
    public async Task After_updating_there_is_nothing_left_to_tell()
    {
        await Make(new Network(_ => Release("v1.2.0"))).CheckAsync();
        Assert.Null(Make(new Network(_ => Release("v1.2.0")), "1.2.0.0").Newer);
    }

    [Fact]
    public async Task Unusable_answers_are_failures_and_are_tried_again()
    {
        HttpResponseMessage[] answers =
        [
            new(HttpStatusCode.OK), new(HttpStatusCode.NotFound), new(HttpStatusCode.Found), Release("nightly"), Release("v1.2.0-beta"),
            new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://login.example/") } }, // a hotel's sign-in page
        ];
        foreach (var answer in answers)
        {
            var check = Make(new Network(_ => answer));
            await Assert.ThrowsAsync<HttpRequestException>(check.CheckAsync);
            Assert.True(check.IsDue);
            Assert.Null(check.Newer);
        }
        await Assert.ThrowsAsync<HttpRequestException>(Make(new Network(_ => throw new TaskCanceledException())).CheckAsync);
    }

    [Fact]
    public void Everyone_is_told_to_download_the_right_file()
    {
        Assert.Contains("PackIt-Setup-arm64.exe", UpdateCheck.HowToUpdate(true, System.Runtime.InteropServices.Architecture.Arm64));
        Assert.Contains("PackIt-arm64.exe", UpdateCheck.HowToUpdate(false, System.Runtime.InteropServices.Architecture.Arm64));
        Assert.Contains("PackIt-Setup.exe", UpdateCheck.HowToUpdate(true, System.Runtime.InteropServices.Architecture.X64));
    }
}
