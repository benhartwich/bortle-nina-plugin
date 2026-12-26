using System.Net;
using Xunit;
using static Bortle.Capture.Tests.Keys;

namespace Bortle.Capture.Tests;

/// <summary>
/// Second round of the independent review of #14: troubles that follow one
/// another, and random nights full of them.
/// </summary>
public sealed class StuckFrameNightsTests : IDisposable
{
    /// <summary>Answers per request; null runs into the time limit.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Wire = new();
        public Func<string, HttpStatusCode?> Answer = _ => HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            var answer = Answer(path);
            Wire.Add($"{(answer is { } a ? (int)a : 0)} {path}");
            if (answer is null) throw new TaskCanceledException("time limit", new TimeoutException());
            var body = answer == HttpStatusCode.OK ? "{\"id\":\"n\",\"session\":\"n\"}" : "{\"detail\":\"no\"}";
            return Task.FromResult(new HttpResponseMessage(answer.Value) { Content = new StringContent(body) });
        }

        public int Stored(string name) => Wire.Count(w => w.StartsWith("200") && w.Contains(name));
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bortle-test-" + Guid.NewGuid().ToString("N"));
    private readonly Server _server = new();
    private readonly ClientSettings _settings = new("https://a.example/", K1);
    private readonly List<Uploader> _made = new();
    private DateTimeOffset _now = new(2026, 12, 26, 20, 0, 0, TimeSpan.Zero);
    private Action? _onClock;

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

    private Uploader Make(string root = "")
    {
        var u = new Uploader(
            new QueueStore(Path.Combine(_dir, root, "queues")),
            new BortleClient(new HttpClient(_server), () => _settings),
            () => new CaptureContext("p1", _settings),
            new NullLog(),
            () =>
            {
                _onClock?.Invoke();
                return _now;
            });
        _made.Add(u);
        return u;
    }

    private string Frame(string name, string folder = "local")
    {
        var dir = Path.Combine(_dir, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[10]);
        return path;
    }

    private void Offline(string folder) =>
        Directory.Move(Path.Combine(_dir, folder), Path.Combine(_dir, folder + "-off"));

    private void Online(string folder) =>
        Directory.Move(Path.Combine(_dir, folder + "-off"), Path.Combine(_dir, folder));

    private HttpStatusCode? Stall()
    {
        _now += TimeSpan.FromMinutes(15);
        return null;
    }

    private async Task Run(Uploader u, TimeSpan time, Func<bool>? done = null)
    {
        var until = _now + time;
        for (var i = 0; i < 20000 && _now < until && done?.Invoke() != true; i++)
        {
            var wait = await u.StepAsync(CancellationToken.None);
            if (wait is null && u.Waiting == 0) return;
            _now += wait ?? TimeSpan.Zero;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)] // old enough to be given up, but only after many looks
    public async Task A_share_that_drops_out_after_a_timeout_neither_spins_nor_loses_the_frame(int daysOld)
    {
        var u = Make();
        u.FrameSaved(Frame("1.fits", "nas"), null);
        _now += TimeSpan.FromDays(daysOld);
        _server.Answer = _ => Stall();
        await u.StepAsync(CancellationToken.None);
        Offline("nas");
        _now += TimeSpan.FromSeconds(15);
        var atOnce = 0;
        for (var i = 0; i < 200; i++)
        {
            if (await u.StepAsync(CancellationToken.None) is { } wait) _now += wait;
            else atOnce++;
        }
        Assert.True(atOnce < 50, $"{atOnce} of 200 steps without a wait");
        Assert.Equal(1, u.Waiting);
    }

    [Fact]
    public async Task What_another_instance_queues_does_not_wait_for_a_bad_frame()
    {
        var u = Make();
        u.FrameSaved(Frame("bad.fits"), null);
        _server.Answer = p => p.Contains("/frames/bad") ? Stall() : HttpStatusCode.OK;
        for (var i = 0; i < 6; i++)
        {
            u.FrameSaved(Frame($"good{i}.fits"), null);
            await Run(u, TimeSpan.FromHours(2));
        }
        TimeSpan? wait = null;
        for (var i = 0; i < 20 && wait is null; i++) wait = await u.StepAsync(CancellationToken.None);
        Assert.True(wait <= TimeSpan.FromMinutes(1), $"sleeps {wait}");
    }

    [Fact]
    public async Task An_end_from_another_thread_never_gets_before_a_late_start()
    {
        var u = Make();
        u.SequenceStarted(null, queue: false);
        var frame = Frame("1.fits");
        var calls = 0;
        Task? finish = null;
        _onClock = () =>
        {
            // the sequence finishes just as its start is being queued
            if (++calls != 2) return;
            _onClock = null;
            finish = Task.Run(() => u.SequenceFinished());
            finish.Wait(TimeSpan.FromMilliseconds(200));
        };
        u.FrameSaved(frame, null, _now);
        _onClock = null;
        Assert.NotNull(finish);
        await finish;
        await Run(u, TimeSpan.FromHours(1));
        var wire = _server.Wire;
        Assert.True(wire.FindIndex(w => w.EndsWith("/start")) < wire.FindIndex(w => w.EndsWith("/end")));
    }

    [Fact]
    public async Task A_frame_the_server_keeps_failing_on_does_not_keep_the_others_aside()
    {
        var u = Make();
        u.FrameSaved(Frame("bad.fits"), null);
        var stall = true;
        _server.Answer = p => !p.Contains("/frames/bad") ? HttpStatusCode.OK : stall ? Stall() : HttpStatusCode.GatewayTimeout;
        await u.StepAsync(CancellationToken.None);
        stall = false;
        _now += TimeSpan.FromHours(1);
        for (var i = 0; i < 5; i++) u.FrameSaved(Frame($"nas{i}.fits", "nas"), null);
        Offline("nas");
        await Run(u, TimeSpan.FromMinutes(10));
        Online("nas");
        await Run(u, TimeSpan.FromMinutes(30));
        Assert.Equal(5, _server.Stored("/nas"));
        for (var i = 0; i < 200; i++) u.FrameSaved(Frame($"good{i}.fits"), null);
        await Run(u, TimeSpan.FromMinutes(10), () => _server.Stored("/good") == 200);
        Assert.Equal(200, _server.Stored("/good"));
    }

    [Fact]
    public async Task An_upload_the_proxy_gives_up_on_lets_the_others_pass()
    {
        var u = Make();
        u.SequenceStarted(null);
        u.FrameSaved(Frame("bad.fits"), null);
        for (var i = 0; i < 5; i++) u.FrameSaved(Frame($"good{i}.fits"), null);
        u.SequenceFinished();
        _server.Answer = p => p.Contains("/frames/bad") ? HttpStatusCode.RequestTimeout : HttpStatusCode.OK;
        await Run(u, TimeSpan.FromMinutes(5));
        Assert.Equal(5, _server.Stored("/good"));
        Assert.Equal(1, _server.Stored("/end"));
        Assert.Equal(1, u.Waiting);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task Frames_the_server_always_fails_on_do_not_block_the_night(int bad)
    {
        // issue #15: a 504 from a proxy for these frames, everything else is taken
        var u = Make();
        u.SequenceStarted(null);
        for (var i = 0; i < bad; i++) u.FrameSaved(Frame($"bad{i}.fits"), null);
        for (var i = 0; i < 50; i++) u.FrameSaved(Frame($"good{i}.fits"), null);
        u.SequenceFinished();
        _server.Answer = p => p.Contains("/frames/bad") ? HttpStatusCode.GatewayTimeout : HttpStatusCode.OK;
        await Run(u, TimeSpan.FromHours(1), () => u.Waiting == bad);
        Assert.Equal(50, _server.Stored("/good"));
        Assert.Equal(1, _server.Stored("/end"));
        // and they do not cost much while the next night comes in
        var before = _server.Wire.Count;
        for (var i = 0; i < 120; i++)
        {
            u.FrameSaved(Frame($"next{i}.fits"), null);
            await Run(u, TimeSpan.FromMinutes(5));
        }
        Assert.Equal(120, _server.Stored("/next"));
        var tries = _server.Wire.Skip(before).Count(w => w.Contains("/frames/bad"));
        Assert.True(tries <= 14 * bad, $"{tries} tries in 10 h");
        _server.Answer = _ => HttpStatusCode.OK;
        await Run(u, TimeSpan.FromHours(5));
        Assert.Equal(0, u.Waiting);
    }

    [Fact]
    public async Task A_bad_frame_alone_goes_aside_when_the_next_one_is_taken()
    {
        var u = Make();
        u.FrameSaved(Frame("bad.fits"), null);
        _server.Answer = p => p.Contains("/frames/bad") ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
        await Run(u, TimeSpan.FromHours(1));
        Assert.InRange(_server.Wire.Count, 12, 20); // as before: at least every 5 min
        u.FrameSaved(Frame("good.fits"), null);
        await Run(u, TimeSpan.FromMinutes(11), () => _server.Stored("/good") == 1);
        Assert.Equal(1, _server.Stored("/good"));
    }

    [Fact]
    public async Task After_a_server_outage_the_night_arrives_whole_before_its_end()
    {
        var u = Make();
        u.SequenceStarted(null);
        await u.StepAsync(CancellationToken.None);
        for (var i = 0; i < 20; i++) u.FrameSaved(Frame($"f{i}_.fits"), null);
        u.SequenceFinished();
        _server.Answer = _ => HttpStatusCode.ServiceUnavailable;
        await Run(u, TimeSpan.FromHours(5));
        Assert.True(_server.Wire.Count < 80, $"{_server.Wire.Count} requests in 5 h");
        _server.Answer = _ => HttpStatusCode.OK;
        var back = _now;
        await Run(u, TimeSpan.FromHours(1), () => u.Waiting == 0);
        Assert.True(_now - back <= Uploader.MaxRetry, $"took {_now - back} to notice");
        Assert.Equal(20, _server.Stored("/frames/f"));
        Assert.EndsWith("/end", _server.Wire[^1]);
    }

    [Fact]
    public async Task A_shaky_server_does_not_make_good_frames_wait_for_hours()
    {
        var slowest = TimeSpan.Zero;
        for (var seed = 0; seed < 8; seed++)
        {
            var random = new Random(seed);
            _server.Answer = p => random.Next(2) == 0 ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
            var u = Make("shaky" + seed);
            var saved = new Dictionary<string, DateTimeOffset>();
            var end = _now + TimeSpan.FromHours(8);
            var next = _now;
            while (_now < end || (u.Waiting > 0 && _now < end + TimeSpan.FromDays(2)))
            {
                for (; next <= _now && next < end; next += TimeSpan.FromMinutes(5))
                {
                    var name = $"s{seed}_{saved.Count}_.fits";
                    saved[name] = _now;
                    u.FrameSaved(Frame(name), null, _now);
                }
                var seen = _server.Wire.Count;
                var wait = await u.StepAsync(CancellationToken.None);
                foreach (var w in _server.Wire.Skip(seen).Where(w => w.StartsWith("200") && w.Contains("/frames/")))
                {
                    var took = _now - saved[w[(w.LastIndexOf('/') + 1)..]];
                    if (took > slowest) slowest = took;
                }
                if (wait is { } pause) _now = next < end && _now + pause > next ? next : _now + pause;
            }
            Assert.Equal(0, u.Waiting);
        }
        Assert.True(slowest < TimeSpan.FromHours(2), $"slowest frame {slowest}");
    }

    [Theory]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task New_frames_that_all_fail_do_not_hold_back_the_good_ones_of_an_outage(HttpStatusCode answer)
    {
        var u = Make();
        for (var i = 0; i < 10; i++) u.FrameSaved(Frame($"old{i}.fits"), null);
        _server.Answer = _ => HttpStatusCode.ServiceUnavailable;
        await Run(u, TimeSpan.FromHours(2));
        // the server is back, but every new frame is too much for the proxy
        _server.Answer = p => p.Contains("/frames/new") ? answer : HttpStatusCode.OK;
        for (var i = 0; i < 160; i++)
        {
            u.FrameSaved(Frame($"new{i}.fits"), null);
            await Run(u, TimeSpan.FromMinutes(3));
        }
        Assert.Equal(10, _server.Stored("/frames/old"));
    }

    [Fact]
    public async Task An_end_does_not_wait_for_timed_out_frames_whose_share_is_gone()
    {
        var u = Make();
        u.SequenceStarted(null);
        await u.StepAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++) u.FrameSaved(Frame($"{i}.fits", "nas"), null);
        u.FrameSaved(Frame("local.fits"), null);
        u.SequenceFinished();
        _server.Answer = _ => Stall();
        await Run(u, TimeSpan.FromMinutes(62));
        Offline("nas");
        _server.Answer = _ => HttpStatusCode.OK;
        await Run(u, TimeSpan.FromHours(1), () => _server.Stored("/end") > 0);
        Assert.Equal(1, _server.Stored("/end"));
    }

    /// <summary>
    /// Shares that come and go, a server that fails or hangs, uploads that
    /// never finish, a clock set back: nothing lost, nothing twice, no end
    /// before its start, no "all sent" with frames waiting, no spinning.
    /// </summary>
    [Fact]
    public async Task Random_nights_lose_nothing()
    {
        var wrong = new List<string>();
        for (var seed = 0; seed < 60; seed++) await RandomNight(seed, wrong);
        Assert.Empty(wrong);
    }

    private async Task RandomNight(int seed, List<string> wrong)
    {
        var random = new Random(seed);
        var root = "night" + seed;
        string[] shares = { "a", "b", "c" };
        var gone = new HashSet<string>();
        var endless = new HashSet<string>();
        var refused = new HashSet<string>();
        var trouble = 0; // 1: the server fails, 2: nothing finishes
        foreach (var share in shares) Directory.CreateDirectory(Path.Combine(_dir, root, share));

        string Save(string name, string share)
        {
            var dir = Path.Combine(_dir, root, share);
            File.WriteAllBytes(Path.Combine(gone.Contains(share) ? dir + "-off" : dir, name), new byte[3]);
            return Path.Combine(dir, name);
        }

        void Flip(string share)
        {
            if (gone.Remove(share))
            {
                Online(Path.Combine(root, share));
                return;
            }
            Offline(Path.Combine(root, share));
            gone.Add(share);
        }

        _server.Wire.Clear();
        _server.Answer = p => trouble == 1 ? HttpStatusCode.BadGateway
            : trouble == 2 || endless.Any(p.Contains) ? Stall()
            : refused.Any(p.Contains) ? HttpStatusCode.GatewayTimeout
            : HttpStatusCode.OK;
        var u = Make(root);
        var frames = 0;
        var running = false;
        var idleSteps = 0;
        for (var i = 0; i < 150; i++)
        {
            switch (random.Next(9))
            {
                case 0 when !running:
                    u.SequenceStarted(null, queue: random.Next(3) > 0);
                    running = true;
                    break;
                case 1 when running && random.Next(3) == 0:
                    u.SequenceFinished();
                    running = false;
                    break;
                case 2 when random.Next(3) == 0:
                    trouble = random.Next(3);
                    break;
                case 3 when random.Next(3) == 0:
                    Flip(shares[random.Next(3)]);
                    break;
                case >= 4:
                    if (random.Next(16) == 0) endless.Add($"f{frames}_");
                    if (random.Next(16) == 0) refused.Add($"f{frames}_");
                    u.FrameSaved(Save($"f{frames++}_.fits", shares[random.Next(3)]), null, _now);
                    break;
            }
            for (var steps = random.Next(4); steps > 0; steps--)
            {
                var asked = _server.Wire.Count;
                var wait = await u.StepAsync(CancellationToken.None);
                if (wait <= TimeSpan.Zero) wrong.Add($"{seed}: a wait of nothing");
                idleSteps = wait is null && _server.Wire.Count == asked ? idleSteps + 1 : 0;
                if (idleSteps > 12) wrong.Add($"{seed}: spins, {u.Status}");
                if (wait is { } w) _now += random.Next(2) == 0 ? w : w / 2;
                if (u.Status.State == UploaderState.Idle && u.Waiting > 0) wrong.Add($"{seed}: idle with {u.Waiting}");
            }
            if (random.Next(60) == 0) _now -= TimeSpan.FromHours(3);
        }

        // everything heals: everything must arrive
        if (running) u.SequenceFinished();
        trouble = 0;
        endless.Clear();
        refused.Clear();
        foreach (var share in gone.ToList()) Flip(share);
        await Run(u, TimeSpan.FromDays(2), () => u.Waiting == 0);
        if (u.Waiting > 0) wrong.Add($"{seed}: {u.Waiting} never sent");
        for (var i = 0; i < frames; i++)
        {
            if (_server.Stored($"f{i}_") != 1) wrong.Add($"{seed}: frame {i} stored {_server.Stored($"f{i}_")} times");
        }
        var stored = _server.Wire.Where(w => w.StartsWith("200")).ToList();
        foreach (var end in stored.Where(w => w.EndsWith("/end")))
        {
            if (stored.IndexOf(end.Replace("/end", "/start")) > stored.IndexOf(end)) wrong.Add($"{seed}: end before start");
        }
    }
}
