namespace Bortle.Capture;

/// <summary>
/// The frames that stepped aside, so that one that cannot be sent does not
/// hold up every other (issue #8). Only for trouble of the frame's own: its
/// folder is not reachable, its file cannot be read, its upload never
/// finishes. A server or network failure is everyone's and stops the queue.
///
/// Kept in memory: after a restart every frame simply gets its tries again.
/// Used by the upload loop only, so it needs no lock.
/// </summary>
internal sealed class Holds
{
    /// <summary>Tries at the head of the queue before a frame steps aside: a scanner lets go in seconds.</summary>
    internal const int Tries = 3;

    /// <summary>
    /// How long a frame whose upload ran into the time limit lets the others
    /// go first, doubling up to <see cref="MaxStallHold"/>: each further try
    /// may cost the full limit again.
    /// </summary>
    internal static readonly TimeSpan StallHold = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxStallHold = TimeSpan.FromHours(4);

    private sealed class Hold
    {
        public int Failures;
        public bool Aside;
        public string? Folder;
        public string Reason = "";
        public DateTimeOffset Since;
        /// <summary>How long to wait while other entries can go.</summary>
        public TimeSpan Wait;
        /// <summary>How long to wait when nothing else is left to send.</summary>
        public TimeSpan IdleWait;

        // From the time that passed, not a fixed end: a clock set back must
        // not hold a frame for hours.
        public TimeSpan Left(DateTimeOffset now, bool idle)
        {
            var passed = now - Since;
            var wait = idle ? IdleWait : Wait;
            return !Aside || passed < TimeSpan.Zero || passed >= wait ? TimeSpan.Zero : wait - passed;
        }
    }

    private readonly Dictionary<string, Hold> _frames = new();
    private readonly Dictionary<string, Hold> _folders = new();
    private string? _lastStalled;

    /// <summary>What still keeps this entry aside, or null when it may be tried.</summary>
    public (TimeSpan Left, string Reason)? Holding(QueueEntry entry, DateTimeOffset now, bool idle)
    {
        // Starts and ends never step aside: an end must not overtake its start.
        if (entry.Kind != EntryKind.Frame) return null;
        (TimeSpan Left, string Reason)? found = null;
        if (_frames.TryGetValue(entry.Id, out var frame) && frame.Left(now, idle) is var a && a > TimeSpan.Zero)
        {
            found = (a, frame.Reason);
        }
        if (FolderOf(entry) is { } folder
            && _folders.TryGetValue(folder, out var hold)
            && hold.Left(now, idle) is var b && b > TimeSpan.Zero
            && (found is null || b > found.Value.Left))
        {
            found = (b, hold.Reason);
        }
        return found;
    }

    /// <summary>
    /// The folder is not reachable. Counted for the folder, not the frame: a
    /// share that dropped out takes all its frames, and they must not use up
    /// their tries one after the other. Returns how long to wait at the head,
    /// or null when its frames stepped aside.
    /// </summary>
    public TimeSpan? FolderFailed(QueueEntry entry, string? reason, DateTimeOffset now) =>
        Failed(_folders, FolderOf(entry) ?? "", FolderOf(entry), reason, now, Tries);

    /// <summary>
    /// The file cannot be read. Once one file of a folder has stepped aside,
    /// the next ones there do so at their first failure.
    /// </summary>
    public TimeSpan? FileFailed(QueueEntry entry, string? reason, DateTimeOffset now)
    {
        var folder = FolderOf(entry);
        if (folder is not null) _folders.Remove(folder); // it answered
        var known = _frames.Any(f => f.Key != entry.Id && f.Value.Aside && f.Value.Folder == folder);
        return Failed(_frames, entry.Id, folder, reason, now, known ? 1 : Tries);
    }

    /// <summary>
    /// The upload ran into the time limit: another frame goes next. True when
    /// a different frame did so just before, with none getting through in
    /// between: then it is the line, not the frame, and the queue pauses.
    /// </summary>
    public bool Stalled(QueueEntry entry, string? reason, DateTimeOffset now)
    {
        if (!_frames.TryGetValue(entry.Id, out var hold)) _frames[entry.Id] = hold = new Hold();
        hold.Failures++;
        hold.Aside = true;
        hold.Reason = reason ?? "";
        hold.Since = now;
        hold.Wait = Doubled(StallHold, hold.Failures, MaxStallHold);
        hold.IdleWait = Doubled(Uploader.FirstRetry, hold.Failures, Uploader.MaxRetry);
        var line = _lastStalled is not null && _lastStalled != entry.Id;
        _lastStalled = entry.Id;
        return line;
    }

    /// <summary>The frame arrived: its folder answers and the line carries frames.</summary>
    public void Sent(QueueEntry entry)
    {
        if (entry.Kind != EntryKind.Frame) return;
        Forget(entry);
        if (FolderOf(entry) is { } folder) _folders.Remove(folder);
        _lastStalled = null;
    }

    /// <summary>The entry left the queue.</summary>
    public void Forget(QueueEntry entry) => _frames.Remove(entry.Id);

    /// <summary>Everything may be tried again now.</summary>
    public void Clear()
    {
        _frames.Clear();
        _folders.Clear();
        _lastStalled = null;
    }

    private static TimeSpan? Failed(
        Dictionary<string, Hold> holds, string key, string? folder, string? reason, DateTimeOffset now, int tries)
    {
        if (!holds.TryGetValue(key, out var hold)) holds[key] = hold = new Hold { Folder = folder };
        hold.Failures++;
        hold.Reason = reason ?? "";
        hold.Since = now;
        hold.Wait = hold.IdleWait = Doubled(Uploader.FirstRetry, hold.Failures, Uploader.MaxRetry);
        hold.Aside = hold.Aside || hold.Failures >= tries;
        return hold.Aside ? null : hold.Wait;
    }

    private static TimeSpan Doubled(TimeSpan first, int times, TimeSpan max) =>
        TimeSpan.FromTicks(Math.Min(first.Ticks << Math.Min(times - 1, 10), max.Ticks));

    private static string? FolderOf(QueueEntry entry) => System.IO.Path.GetDirectoryName(entry.Path);
}
