using System.Net;
using Xunit;
using static Bortle.Capture.Tests.Keys;

namespace Bortle.Capture.Tests;

/// <summary>Issue #8: one frame that cannot be sent must not hold up the others.</summary>
public sealed class StuckFrameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bortle-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeServer _server = new();
    private DateTimeOffset _now = new(2026, 12, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly List<Uploader> _made = new();

    public void Dispose()
    {
        foreach (var u in _made) u.Dispose();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private Uploader Make()
    {
        var settings = new ClientSettings("https://a.example/", K1);
        var u = new Uploader(
            new QueueStore(Path.Combine(_dir, "queues")),
            new BortleClient(new HttpClient(_server), () => settings),
            () => new CaptureContext("profile-1", settings),
            new NullLog(),
            () => _now);
        _made.Add(u);
        return u;
    }

    private string Frame(string name, string folder = "local")
    {
        var dir = Path.Combine(_dir, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[2880]);
        return path;
    }

    private void Offline(string folder) =>
        Directory.Move(Path.Combine(_dir, folder), Path.Combine(_dir, folder + "-offline"));

    private void Online(string folder) =>
        Directory.Move(Path.Combine(_dir, folder + "-offline"), Path.Combine(_dir, folder));

    /// <summary>Run the loop for this long, waiting as it asks to.</summary>
    private async Task<int> Run(Uploader u, TimeSpan time)
    {
        var until = _now + time;
        for (var steps = 1; steps < 2000; steps++)
        {
            var wait = await u.StepAsync(CancellationToken.None);
            if (wait is not { } w) continue;
            Assert.True(w > TimeSpan.Zero, "a wait of nothing would spin");
            if (_now + w > until)
            {
                _now = until;
                return steps;
            }
            _now += w;
        }
        throw new Xunit.Sdk.XunitException("the loop spins");
    }

    private int Sent(string name) => _server.Calls.Count(c => c.Path.Contains("/" + name));

    [Fact]
    public async Task A_share_that_dropped_out_lets_local_frames_pass_and_follows_when_it_is_back()
    {
        var u = Make();
        u.SequenceStarted("seq");
        for (var i = 0; i < 20; i++) u.FrameSaved(Frame($"nas{i}.fits", "nas"), null);
        u.FrameSaved(Frame("local.fits"), null);
        u.SequenceFinished();
        Offline("nas");
        // counted per folder: 20 frames do not use up their tries one by one
        await Run(u, TimeSpan.FromMinutes(1));
        Assert.Equal(
            new[]
            {
                "POST /capture/sequences/q1/start",
                "PUT /capture/sequences/q1/frames/local.fits",
                "POST /capture/sequences/q1/end",
            },
            _server.Wire);
        Assert.Equal(20, u.Waiting);
        await Run(u, TimeSpan.FromHours(1));
        Assert.Equal(UploaderState.Retrying, u.Status.State); // never "all sent"
        Assert.Contains("Zurückgestellt", StatusText.Describe(u.Status));
        Online("nas");
        await Run(u, Uploader.MaxRetry * 2);
        Assert.Equal(0, u.Waiting);
        Assert.Equal(UploaderState.Idle, u.Status.State);
        Assert.Null(u.Status.Aside);
        Assert.Equal(20, _server.Wire.Count(c => c.Contains("/q1/frames/nas")));
        Assert.Equal(23, _server.Calls.Count); // nothing twice
    }

    [Fact]
    public async Task A_short_dropout_keeps_the_order()
    {
        var u = Make();
        u.FrameSaved(Frame("1.fits", "nas"), null);
        u.FrameSaved(Frame("2.fits"), null);
        Offline("nas");
        Assert.NotNull(await u.StepAsync(CancellationToken.None));
        Assert.NotNull(await u.StepAsync(CancellationToken.None));
        Assert.Empty(_server.Calls);
        Online("nas");
        await Run(u, TimeSpan.FromMinutes(1));
        Assert.EndsWith("/1.fits", _server.Wire[0]);
        Assert.EndsWith("/2.fits", _server.Wire[1]);
    }

    [Fact]
    public async Task A_share_gone_for_a_week_is_given_up_without_holding_anything()
    {
        var u = Make();
        u.FrameSaved(Frame("1.fits", "nas"), null);
        u.FrameSaved(Frame("2.fits", "nas"), null);
        Offline("nas");
        await Run(u, TimeSpan.FromHours(1));
        Assert.Equal(2, u.Waiting);
        _now += Uploader.UnreachableGiveUp;
        await Run(u, TimeSpan.FromMinutes(10));
        Assert.Equal(0, u.Waiting);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task A_locked_file_lets_the_others_pass()
    {
        // only Windows, where N.I.N.A. runs, refuses to open a locked file
        if (!OperatingSystem.IsWindows()) return;
        var u = Make();
        var locked = Frame("locked.fits");
        u.FrameSaved(locked, null);
        u.FrameSaved(Frame("next.fits"), null);
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Run(u, TimeSpan.FromMinutes(5));
            Assert.Equal(1, Sent("next.fits"));
            Assert.Equal(0, Sent("locked.fits"));
        }
        await Run(u, Uploader.MaxRetry * 2);
        Assert.Equal(1, Sent("locked.fits"));
        Assert.Equal(0, u.Waiting);
    }

    [Fact]
    public void After_one_locked_file_the_next_in_its_folder_steps_aside_at_once()
    {
        var holds = new Holds();
        var a = new QueueEntry { Id = "a", Kind = EntryKind.Frame, Path = Path.Combine("x", "a.fits") };
        var b = new QueueEntry { Id = "b", Kind = EntryKind.Frame, Path = Path.Combine("x", "b.fits") };
        var c = new QueueEntry { Id = "c", Kind = EntryKind.Frame, Path = Path.Combine("y", "c.fits") };
        Assert.NotNull(holds.FileFailed(a, "locked", _now));
        Assert.NotNull(holds.FileFailed(a, "locked", _now));
        Assert.Null(holds.Holding(a, _now, idle: false)); // still at the head
        Assert.Null(holds.FileFailed(a, "locked", _now));
        Assert.NotNull(holds.Holding(a, _now, idle: false));
        Assert.Null(holds.FileFailed(b, "locked", _now));
        Assert.NotNull(holds.FileFailed(c, "locked", _now)); // another folder: its own tries
    }

    [Fact]
    public async Task An_upload_that_never_finishes_lets_the_others_pass()
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("huge.fits"), null);
        for (var i = 0; i < 10; i++) u.FrameSaved(Frame($"{i}.fits"), null);
        u.SequenceFinished();
        _server.TimesOut = p => p.Contains("huge");
        await Run(u, TimeSpan.FromSeconds(5));
        Assert.Equal(1, Sent("huge.fits")); // one time limit, not one per frame
        Assert.Equal(1, u.Waiting);
        Assert.Contains("/end", _server.Wire[^1]);
        // alone in the queue it is tried again as before, not only after half an hour
        _server.TimesOut = _ => false;
        await Run(u, TimeSpan.FromMinutes(1));
        Assert.Equal(0, u.Waiting);
    }

    [Fact]
    public async Task When_every_upload_times_out_the_queue_pauses_and_loses_nothing()
    {
        var u = Make();
        for (var i = 0; i < 5; i++) u.FrameSaved(Frame($"{i}.fits"), null);
        _server.TimesOut = _ => true;
        Assert.Null(await u.StepAsync(CancellationToken.None)); // one frame: try another
        Assert.Equal(Uploader.FirstRetry, await u.StepAsync(CancellationToken.None)); // two: the line
        Assert.Equal(Uploader.FirstRetry * 2, await u.StepAsync(CancellationToken.None));
        await Run(u, TimeSpan.FromHours(3));
        Assert.Equal(5, u.Waiting);
        _server.TimesOut = _ => false;
        await Run(u, TimeSpan.FromMinutes(20));
        Assert.Equal(0, u.Waiting);
    }

    [Fact]
    public async Task Two_uploads_that_never_finish_do_not_hold_the_rest()
    {
        var u = Make();
        u.FrameSaved(Frame("bad1.fits"), null);
        u.FrameSaved(Frame("bad2.fits"), null);
        for (var i = 0; i < 5; i++) u.FrameSaved(Frame($"{i}.fits"), null);
        _server.TimesOut = p => p.Contains("bad");
        await Run(u, TimeSpan.FromMinutes(1));
        Assert.Equal(2, u.Waiting);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_server_failure_still_stops_the_whole_queue_in_order(HttpStatusCode status)
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("1.fits"), null);
        u.FrameSaved(Frame("2.fits"), null);
        await u.StepAsync(CancellationToken.None);
        for (var i = 0; i < 8; i++) _server.Script.Enqueue(status);
        await Run(u, TimeSpan.FromHours(1));
        Assert.Equal(9, Sent("1.fits"));
        Assert.Equal(1, Sent("2.fits"));
        Assert.EndsWith("/2.fits", _server.Wire[^1]);
    }

    [Fact]
    public async Task A_start_that_times_out_is_never_overtaken()
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("1.fits"), null);
        u.SequenceFinished();
        _server.TimesOut = p => p.EndsWith("/start");
        await Run(u, TimeSpan.FromHours(1));
        Assert.All(_server.Wire, c => Assert.EndsWith("/start", c));
        _server.TimesOut = _ => false;
        await Run(u, TimeSpan.FromMinutes(10));
        Assert.EndsWith("/1.fits", _server.Wire[^2]);
        Assert.EndsWith("/end", _server.Wire[^1]);
    }

    [Fact]
    public async Task A_restart_and_a_connection_test_try_everything_again()
    {
        var first = Make();
        first.FrameSaved(Frame("1.fits", "nas"), null);
        Offline("nas");
        await Run(first, TimeSpan.FromHours(1));
        Online("nas");
        first.ConnectionConfirmed();
        Assert.Null(await first.StepAsync(CancellationToken.None));
        Assert.Equal(1, Sent("1.fits"));

        first.FrameSaved(Frame("2.fits", "nas"), null);
        Offline("nas");
        await Run(first, TimeSpan.FromHours(1));
        first.Dispose();
        Online("nas");
        var again = Make();
        Assert.Null(await again.StepAsync(CancellationToken.None));
        Assert.Equal(1, Sent("2.fits"));
        Assert.Equal(0, again.Waiting);
    }

    [Fact]
    public async Task A_clock_set_back_does_not_hold_a_frame_for_hours()
    {
        var u = Make();
        u.FrameSaved(Frame("1.fits", "nas"), null);
        Offline("nas");
        await Run(u, TimeSpan.FromHours(1));
        Online("nas");
        _now -= TimeSpan.FromHours(5);
        Assert.Null(await u.StepAsync(CancellationToken.None));
        Assert.Equal(0, u.Waiting);
    }
}
