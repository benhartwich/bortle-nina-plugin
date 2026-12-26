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
        for (var steps = 1; steps < 6000; steps++)
        {
            var wait = await u.StepAsync(CancellationToken.None);
            if (_now > until) return steps; // the steps themselves took the time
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
        await Run(u, TimeSpan.FromHours(12));
        Assert.Equal(2, u.Waiting);
        await Run(u, TimeSpan.FromHours(15));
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
        Assert.Null(holds.Holding(a, _now)); // still at the head
        Assert.Null(holds.FileFailed(a, "locked", _now));
        Assert.NotNull(holds.Holding(a, _now));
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
        _server.TimesOut = p => p.Contains("/frames/bad");
        await Run(u, TimeSpan.FromMinutes(1));
        Assert.Equal(2, u.Waiting);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_server_failure_still_stops_the_whole_queue(HttpStatusCode status)
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("1.fits"), null);
        u.FrameSaved(Frame("2.fits"), null);
        u.SequenceFinished();
        await u.StepAsync(CancellationToken.None);
        for (var i = 0; i < 8; i++) _server.Script.Enqueue(status);
        // one request per pause, 10 s doubling up to 5 min, whichever frame it is
        await Run(u, TimeSpan.FromMinutes(20));
        Assert.InRange(_server.Calls.Count, 7, 9);
        Assert.DoesNotContain(_server.Wire, c => c.EndsWith("/end"));
        await Run(u, TimeSpan.FromHours(1));
        Assert.Equal(0, u.Waiting);
        Assert.EndsWith("/end", _server.Wire[^1]);
        Assert.Equal(1 + 8 + 2 + 1, _server.Calls.Count); // start, failures, frames, end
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

    // --- from the independent review before the merge --------------------------------

    /// <summary>An upload that runs into the limit costs its 15 minutes.</summary>
    private void Stall(Func<string, bool> which) => _server.TimesOut = p =>
    {
        if (!which(p)) return false;
        _now += TimeSpan.FromMinutes(15);
        return true;
    };

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    public async Task Many_uploads_that_never_finish_do_not_starve_a_new_frame(int stuck)
    {
        var u = Make();
        for (var i = 0; i < stuck; i++) u.FrameSaved(Frame($"big{i}.fits"), null);
        Stall(p => p.Contains("/big"));
        await Run(u, TimeSpan.FromDays(1));
        // now their retries are in full swing: a new frame waits for one of them at most
        for (var i = 0; i < 10; i++)
        {
            var from = _now;
            u.FrameSaved(Frame($"new{i}.fits"), null);
            for (var steps = 0; Sent($"new{i}.fits") == 0; steps++)
            {
                Assert.True(steps < 20, $"new frame {i} not sent, {_now - from} later: {u.Status}");
                var wait = await u.StepAsync(CancellationToken.None);
                _now += wait ?? TimeSpan.Zero; // after the step: it moves the clock itself
            }
            Assert.True(_now - from <= TimeSpan.FromMinutes(21), $"new frame {i} waited {_now - from}");
        }
    }

    [Fact]
    public async Task A_clock_that_keeps_jumping_back_does_not_starve_a_new_frame()
    {
        var u = Make();
        for (var i = 0; i < 5; i++) u.FrameSaved(Frame($"big{i}.fits"), null);
        Stall(p => p.Contains("/big"));
        await Run(u, TimeSpan.FromHours(6));
        u.FrameSaved(Frame("new.fits"), null);
        for (var i = 0; i < 3 && Sent("new.fits") == 0; i++)
        {
            await u.StepAsync(CancellationToken.None);
            _now -= TimeSpan.FromHours(1);
        }
        Assert.Equal(1, Sent("new.fits"));
    }

    [Fact]
    public async Task Many_dead_folders_that_answer_slowly_do_not_starve_local_frames()
    {
        var u = Make();
        u.FolderReachable = folder =>
        {
            if (Directory.Exists(folder)) return true;
            _now += TimeSpan.FromSeconds(45);
            return false;
        };
        for (var i = 0; i < 14; i++)
        {
            u.FrameSaved(Frame("n.fits", $"nas{i}"), null);
            Offline($"nas{i}");
        }
        for (var i = 0; i < 50; i++) u.FrameSaved(Frame($"local{i}.fits"), null);
        await Run(u, TimeSpan.FromMinutes(30));
        Assert.Equal(50, Sent("local"));
    }

    [Fact]
    public async Task One_bad_upload_does_not_take_the_night()
    {
        var u = Make();
        u.FrameSaved(Frame("bad.fits"), null);
        Stall(p => p.Contains("/frames/bad"));
        var next = _now;
        var end = _now + TimeSpan.FromHours(10);
        var saved = 0;
        while (_now < end)
        {
            for (; next <= _now; next += TimeSpan.FromMinutes(5)) u.FrameSaved(Frame($"good{saved++}.fits"), null);
            if (await u.StepAsync(CancellationToken.None) is { } w) _now = _now + w < next ? _now + w : next;
        }
        Assert.InRange(Sent("bad.fits"), 2, 8);
        Assert.InRange(Sent("good"), saved - 4, saved);
    }

    [Fact]
    public async Task After_a_line_outage_the_end_still_follows_its_frames()
    {
        var u = Make();
        u.SequenceStarted("seq");
        await u.StepAsync(CancellationToken.None);
        for (var i = 0; i < 6; i++) u.FrameSaved(Frame($"{i}.fits"), null);
        u.SequenceFinished();
        Stall(_ => true);
        await Run(u, TimeSpan.FromHours(4));
        Assert.DoesNotContain(_server.Wire, c => c.EndsWith("/end"));
        _server.TimesOut = _ => false;
        await Run(u, TimeSpan.FromMinutes(20));
        Assert.Equal(0, u.Waiting);
        Assert.EndsWith("/end", _server.Wire[^1]);
    }

    [Fact]
    public async Task Two_bad_uploads_do_not_hold_back_the_end_for_long()
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("bad1.fits"), null);
        u.FrameSaved(Frame("bad2.fits"), null);
        u.FrameSaved(Frame("good.fits"), null);
        u.SequenceFinished();
        Stall(p => p.Contains("/frames/bad"));
        await Run(u, TimeSpan.FromHours(3));
        Assert.Contains(_server.Wire, c => c.EndsWith("/end"));
        Assert.Equal(2, u.Waiting);
    }

    [Fact]
    public async Task An_end_waits_for_a_dead_line_no_longer_than_the_server_does()
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("bad1.fits"), null);
        u.FrameSaved(Frame("bad2.fits"), null);
        u.SequenceFinished();
        Stall(p => p.Contains("/frames/bad"));
        await Run(u, Holds.MaxLineHold + TimeSpan.FromHours(2));
        Assert.Contains(_server.Wire, c => c.EndsWith("/end"));
    }

    [Fact]
    public async Task An_old_frame_is_not_given_up_at_the_first_look_after_a_long_pause()
    {
        var first = Make();
        first.FrameSaved(Frame("1.fits", "nas"), null);
        first.Dispose();
        _now += TimeSpan.FromDays(8); // the PC was off, and the NAS starts slower than N.I.N.A.
        Offline("nas");
        var again = Make();
        await Run(again, TimeSpan.FromHours(10));
        Assert.Equal(1, again.Waiting);
        Online("nas");
        await Run(again, TimeSpan.FromMinutes(10));
        Assert.Equal(1, Sent("1.fits"));
    }

    [Fact]
    public async Task A_file_that_breaks_off_while_it_is_read_lets_the_others_pass()
    {
        if (!OperatingSystem.IsLinux()) return; // the one file at hand whose reading fails
        var u = Make();
        u.FrameSaved("/proc/self/mem", null);
        u.FrameSaved(Frame("next.fits"), null);
        await Run(u, TimeSpan.FromMinutes(5));
        Assert.Equal(1, Sent("next.fits"));
        Assert.Equal(1, u.Waiting);
    }

    [Fact]
    public async Task Uploads_switched_on_mid_sequence_open_it_before_a_stuck_first_frame()
    {
        var u = Make();
        u.SequenceStarted("seq", queue: false);
        u.FrameSaved(Frame("1.fits", "nas"), null);
        u.FrameSaved(Frame("2.fits", "nas"), null);
        Offline("nas");
        u.SequenceFinished();
        await Run(u, TimeSpan.FromMinutes(5));
        Assert.Equal(new[] { "POST /capture/sequences/q1/start", "POST /capture/sequences/q1/end" }, _server.Wire);
    }

    [Fact]
    public async Task A_frame_without_a_folder_does_not_spin()
    {
        var u = Make();
        u.FrameSaved("", null);
        await Run(u, TimeSpan.FromHours(1)); // fails when it spins
        Assert.Equal(1, u.Waiting);
    }

    [Fact]
    public async Task Finishing_is_not_reported_as_done_when_the_key_is_refused_meanwhile()
    {
        var u = Make();
        u.SequenceStarted("seq");
        u.FrameSaved(Frame("1.fits"), null);
        _server.Script.Enqueue(HttpStatusCode.Unauthorized);
        var finish = u.FinishSessionAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        await u.StepAsync(CancellationToken.None);
        Assert.False(await finish);
        Assert.Equal(3, u.Waiting);
    }

    [Fact]
    public async Task An_entry_that_cannot_be_read_lets_frames_pass_but_no_end()
    {
        if (!OperatingSystem.IsLinux()) return;
        var u = Make();
        u.FrameSaved(Frame("1.fits"), null);
        u.SequenceFinished();
        var queue = Directory.GetDirectories(Path.Combine(_dir, "queues"), "d-*").Single();
        File.CreateSymbolicLink(Path.Combine(queue, "queue", "0000000000000000001-x.json"), "/proc/self/mem");
        await Run(u, TimeSpan.FromMinutes(5));
        Assert.Equal(1, Sent("1.fits"));
        Assert.Equal(2, u.Waiting);
        Assert.Equal(UploaderState.Retrying, u.Status.State);
    }
}
