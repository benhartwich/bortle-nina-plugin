namespace Bortle.Capture;

/// <summary>
/// The frames that stepped aside, so that one that cannot be sent does not
/// hold up every other (issue #8). Only for trouble of the frame's own: its
/// folder is not reachable, its file cannot be read, its upload never
/// finishes, or the server fails on it while it takes others (issue #15). A
/// server or network failure is everyone's as long as nothing gets through.
///
/// Kept in memory: after a restart every frame simply gets its tries again.
/// Used by the upload loop only, so it needs no lock.
/// </summary>
internal sealed class Holds
{
    /// <summary>Tries at the head of the queue before a frame steps aside: a scanner lets go in seconds.</summary>
    internal const int Tries = 3;

    /// <summary>
    /// Looks at an unreachable folder before its old frames are given up: the
    /// age of a frame alone says nothing when the PC was off for a week and
    /// the NAS is still off. At one look every 5 min about a day in one run;
    /// counted, so a jumping clock changes nothing.
    /// </summary>
    internal const int GiveUpTries = 288;

    /// <summary>
    /// How long a frame whose upload ran into the time limit lets the others
    /// go first, doubling up to <see cref="MaxStallHold"/>: each further try
    /// may cost the full limit again.
    /// </summary>
    internal static readonly TimeSpan StallHold = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxStallHold = TimeSpan.FromHours(4);

    /// <summary>
    /// How long starts and ends wait for the frames of a line that carried
    /// none: as long as the server keeps a silent night open.
    /// </summary>
    internal static readonly TimeSpan MaxLineHold = TimeSpan.FromHours(6);

    private sealed class Hold
    {
        public int Failures;
        public bool Aside;
        public string Folder = "";
        public string Reason = "";
        public DateTimeOffset Since;
        /// <summary>How long to wait while other entries can go.</summary>
        public TimeSpan Wait;
        /// <summary>How long to wait when nothing else is left to send.</summary>
        public TimeSpan IdleWait;
        /// <summary>The upload failed (time limit or server), not the file.</summary>
        public bool Stall;
        /// <summary>Another frame got through since this one failed.</summary>
        public bool OthersPassed;
        /// <summary>How often it failed although others got through.</summary>
        public int Alone;
        /// <summary>How often the server failed on it since it was found to be bad.</summary>
        public int BadTries;
        /// <summary>It is this frame, not the line or the server.</summary>
        public bool Bad;

        // From the time that passed, not a fixed end: a clock set back must
        // not hold a frame for hours.
        public TimeSpan Left(DateTimeOffset now, bool idle)
        {
            var passed = now - Since;
            var wait = idle ? IdleWait : Wait;
            return passed < TimeSpan.Zero || passed >= wait ? TimeSpan.Zero : wait - passed;
        }
    }

    /// <summary>Why an entry is aside, since when, and how long still.</summary>
    internal sealed record Held(string Reason, DateTimeOffset Since, TimeSpan Left, TimeSpan IdleLeft);

    private readonly Dictionary<string, Hold> _frames = new();
    private readonly Dictionary<string, Hold> _folders = new();

    // The line: the frame that timed out last, since when no frame gets
    // through, and, once one does again, the frames still owed a try before
    // starts and ends go on.
    private string? _lastStalled;
    private DateTimeOffset? _lineSince;
    private bool _lineOpen;
    private readonly HashSet<string> _owed = new();

    // The frame at the head the server failed on, and how often in a row.
    private (string? Id, int Times) _refused;

    // Retries that failed cost the others time: the next one waits three
    // times as long as the last one took, and, whatever the clock does, never
    // follows another one while something else is waiting.
    private bool _retriedLast;
    private DateTimeOffset _retriedAt;
    private TimeSpan _retryPause;

    public bool Any => _frames.Count > 0 || _folders.Count > 0 || _refused.Times >= Tries - 1;

    /// <summary>The last failure put its frame (or folder) aside for the first time.</summary>
    public bool JustAside { get; private set; }

    /// <summary>What keeps this entry aside, or null when it takes its turn in order.</summary>
    public Held? Holding(QueueEntry entry, DateTimeOffset now)
    {
        // Starts and ends never step aside: an end must not overtake its start.
        if (entry.Kind != EntryKind.Frame) return null;
        _frames.TryGetValue(entry.Id, out var frame);
        _folders.TryGetValue(FolderOf(entry), out var folder);
        Held? held = null;
        foreach (var hold in new[] { frame, folder })
        {
            if (hold is not { Aside: true }) continue;
            var next = new Held(hold.Reason, hold.Since, hold.Left(now, false), hold.Left(now, true));
            // The longer of each: a frame may go again soon while its folder
            // may not, and the other way round.
            held = held is null ? next : (next.Left > held.Left ? next : held) with
            {
                IdleLeft = next.IdleLeft > held.IdleLeft ? next.IdleLeft : held.IdleLeft,
            };
        }
        return held;
    }

    /// <summary>
    /// A frame failed, then another: the line or the server is down. Starts and
    /// ends wait until the frames had a try on a line that works again, so
    /// the end of a night does not overtake the night.
    /// </summary>
    public bool LineHoldsOrder(DateTimeOffset now) =>
        _lineSince is { } since && now >= since && now - since < MaxLineHold
        && _frames.Any(f => f.Value is { Stall: true, Bad: false }
            && (_lineOpen || _owed.Contains(f.Key))
            // not for a frame whose share is gone as well: that is its own trouble
            && !(_folders.TryGetValue(f.Value.Folder, out var folder) && folder.Aside));

    /// <summary>
    /// Nothing gets through just now: a frame not tried yet tells more than
    /// another try of one that failed.
    /// </summary>
    public bool LineOpen => _lineOpen;

    /// <summary>Whether a frame that stepped aside may be tried although others are waiting.</summary>
    public bool MayRetry(DateTimeOffset now)
    {
        if (_retriedLast) return false;
        var passed = now - _retriedAt;
        return passed < TimeSpan.Zero || passed >= _retryPause;
    }

    /// <summary>An entry in its normal turn is being sent.</summary>
    public void TurnTaken() => _retriedLast = false;

    /// <summary>A frame that had stepped aside failed again, after this long.</summary>
    public void RetryFailed(DateTimeOffset now, TimeSpan took)
    {
        _retriedLast = true;
        _retriedAt = now;
        _retryPause = took > TimeSpan.Zero ? took * 3 : TimeSpan.Zero;
    }

    /// <summary>
    /// The server or the network failed on this frame. That is everyone's
    /// trouble, until another frame gets through: after three failures in a
    /// row the others are tried in its place, one after the other, with the
    /// queue's usual pauses. When one arrives, the frames that failed get
    /// another try at once; one that fails again and again while others
    /// arrive is the trouble itself.
    /// </summary>
    /// <param name="retry">It had stepped aside before.</param>
    /// <param name="others">There is another frame to try.</param>
    public void Refused(QueueEntry entry, string? reason, DateTimeOffset now, bool retry, bool others)
    {
        JustAside = false;
        if (entry.Kind != EntryKind.Frame) return;
        _folders.Remove(FolderOf(entry)); // the file could be opened
        if (!retry)
        {
            _refused = (entry.Id, _refused.Id == entry.Id ? _refused.Times + 1 : 1);
            if (!_lineOpen && (_refused.Times < Tries || !others)) return;
            _refused = default;
            _lineSince ??= now;
            _lineOpen = true;
        }
        SetAside(entry, reason, now, timedOut: false);
    }

    /// <summary>The folder answered.</summary>
    public void FolderAnswered(QueueEntry entry) => _folders.Remove(FolderOf(entry));

    /// <summary>Only these folders still have frames waiting.</summary>
    public void KeepFolders(HashSet<string> waiting)
    {
        foreach (var folder in _folders.Keys.Where(f => !waiting.Contains(f)).ToList()) _folders.Remove(folder);
    }

    /// <summary>
    /// The folder is not reachable. Counted for the folder, not the frame: a
    /// share that dropped out takes all its frames, and they must not use up
    /// their tries one after the other. Nor must its other folders: once one
    /// is aside, the next goes at its first failure. Returns how long to wait
    /// at the head, or null when its frames stepped aside.
    /// </summary>
    public TimeSpan? FolderFailed(QueueEntry entry, string? reason, DateTimeOffset now)
    {
        var folder = FolderOf(entry);
        var known = _folders.Any(f => f.Key != folder && f.Value.Aside);
        return Failed(_folders, folder, folder, reason, now, known ? 1 : Tries);
    }

    /// <summary>The folder was looked at often enough to believe it stays away.</summary>
    public bool FolderGivenUp(QueueEntry entry) =>
        _folders.TryGetValue(FolderOf(entry), out var hold) && hold.Failures >= GiveUpTries;

    /// <summary>
    /// The file cannot be read. Once one file of a folder has stepped aside,
    /// the next ones there do so at their first failure.
    /// </summary>
    public TimeSpan? FileFailed(QueueEntry entry, string? reason, DateTimeOffset now)
    {
        var folder = FolderOf(entry);
        _folders.Remove(folder); // it answered
        var known = _frames.Any(f => f.Key != entry.Id && f.Value.Aside && !f.Value.Stall && f.Value.Folder == folder);
        return Failed(_frames, entry.Id, folder, reason, now, known ? 1 : Tries);
    }

    /// <summary>
    /// The upload ran into the time limit: another frame goes next. True when
    /// a different frame did so just before, with none getting through in
    /// between: then it is the line, not the frame, and the queue pauses.
    /// </summary>
    public bool Stalled(QueueEntry entry, string? reason, DateTimeOffset now) =>
        SetAside(entry, reason, now, timedOut: true);

    /// <summary>True when the line, or the server, is the trouble and not this frame.</summary>
    private bool SetAside(QueueEntry entry, string? reason, DateTimeOffset now, bool timedOut)
    {
        if (!_frames.TryGetValue(entry.Id, out var hold))
        {
            _frames[entry.Id] = hold = new Hold { Folder = FolderOf(entry) };
        }
        var (wasAside, wasBad) = (hold.Aside, hold.Bad);
        if (!hold.Stall) hold.Failures = 0; // it was locked before, a different trouble
        hold.Failures++;
        hold.Aside = true;
        hold.Stall = true;
        if (hold.OthersPassed) hold.Alone++;
        // a server that comes and goes can fail one frame by chance
        hold.Bad |= hold.Alone >= (timedOut ? 1 : Tries);
        hold.OthersPassed = false;
        hold.Reason = reason ?? "";
        hold.Since = now;
        hold.Wait = timedOut || hold.Bad ? Doubled(StallHold, hold.Failures, MaxStallHold) : Uploader.MaxRetry;
        // With nothing else to send, soon again: the line may be back. Not
        // for a frame known to be the trouble; it would take the whole night.
        hold.IdleWait = hold.Bad
            ? Doubled(Uploader.MaxRetry, hold.Failures, MaxStallHold)
            : Doubled(Uploader.FirstRetry, hold.Failures, Uploader.MaxRetry);
        if (hold.Bad && !timedOut)
        {
            // From when it was found to be bad, not from every outage before:
            // it may still be a good one, and a refusal costs little.
            hold.Wait = hold.IdleWait = Doubled(Uploader.MaxRetry, ++hold.BadTries, MaxStallHold);
        }
        // an outage sets every frame aside: only the bad ones are worth a line
        JustAside = timedOut ? !wasAside : hold.Bad && !wasBad;
        Settle(entry.Id);
        if (hold.Bad) return false;
        var line = _lastStalled is not null && _lastStalled != entry.Id;
        _lastStalled = entry.Id;
        if (line)
        {
            _lineSince ??= now;
            _lineOpen = true;
        }
        return line;
    }

    /// <summary>The frame arrived: its folder answers and the line carries frames.</summary>
    public void Sent(QueueEntry entry)
    {
        if (entry.Kind != EntryKind.Frame) return;
        Forget(entry);
        _folders.Remove(FolderOf(entry));
        _lastStalled = null;
        _refused = default;
        foreach (var (id, hold) in _frames)
        {
            if (!hold.Stall) continue;
            hold.OthersPassed = true;
            if (!_lineOpen || hold.Bad) continue;
            // the line was to blame: due now, in the order of the queue
            hold.Since = DateTimeOffset.MinValue;
            _owed.Add(id);
        }
        _lineOpen = false;
        if (_owed.Count == 0) _lineSince = null;
    }

    /// <summary>The entry left the queue.</summary>
    public void Forget(QueueEntry entry)
    {
        _frames.Remove(entry.Id);
        Settle(entry.Id);
    }

    /// <summary>Everything may be tried again now.</summary>
    public void Clear()
    {
        _frames.Clear();
        _folders.Clear();
        _owed.Clear();
        _lastStalled = null;
        _lineSince = null;
        _lineOpen = false;
        _refused = default;
        _retryPause = TimeSpan.Zero;
        _retriedLast = false;
    }

    private void Settle(string id)
    {
        if (_owed.Remove(id) && _owed.Count == 0 && !_lineOpen) _lineSince = null;
    }

    private TimeSpan? Failed(
        Dictionary<string, Hold> holds, string key, string folder, string? reason, DateTimeOffset now, int tries)
    {
        if (!holds.TryGetValue(key, out var hold)) holds[key] = hold = new Hold { Folder = folder };
        hold.Failures++;
        hold.Stall = false;
        hold.Reason = reason ?? "";
        hold.Since = now;
        hold.Wait = hold.IdleWait = Doubled(Uploader.FirstRetry, hold.Failures, Uploader.MaxRetry);
        var aside = hold.Aside || hold.Failures >= tries;
        JustAside = aside && !hold.Aside;
        hold.Aside = aside;
        Settle(key);
        return aside ? null : hold.Wait;
    }

    private static TimeSpan Doubled(TimeSpan first, int times, TimeSpan max) =>
        TimeSpan.FromTicks(Math.Min(first.Ticks << Math.Min(times - 1, 16), max.Ticks));

    internal static string FolderOf(QueueEntry entry) => System.IO.Path.GetDirectoryName(entry.Path) ?? "";
}
