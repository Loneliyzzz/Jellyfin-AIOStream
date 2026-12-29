namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// The videos being converted for viewers, so there aren't more at once than the server can keep up with: past that
/// they'd all stutter. Each viewer (a page's player) counts once: their next start, after a seek, replaces the one before.
/// </summary>
public sealed class Conversions
{
    /// <summary>A conversion nobody has taken anything from for this long is paused: ffmpeg waits, so it takes no CPU.</summary>
    private static readonly TimeSpan Paused = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private readonly List<Slot> _slots = [];

    public Conversions(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>How many viewers a video is being converted for.</summary>
    public int Active
    {
        get
        {
            lock (_slots)
            {
                return Others(null);
            }
        }
    }

    /// <summary>Whether <paramref name="player"/> would have to wait (<paramref name="max"/> 0: no limit).</summary>
    public bool IsFull(string? player, int max)
    {
        lock (_slots)
        {
            return max > 0 && Others(player) >= max;
        }
    }

    /// <summary>Counts a conversion until it's disposed; null when there are too many.</summary>
    public Slot? Take(string? player, int max)
    {
        lock (_slots)
        {
            if (IsFull(player, max))
            {
                return null;
            }

            var slot = new Slot(this, player ?? Guid.NewGuid().ToString("N"));
            _slots.Add(slot);
            return slot;
        }
    }

    /// <summary>
    /// Counts the conversion of a viewer's next video, made before the one they watch ends. While that one is still being
    /// converted this is a second one for them: only if it leaves a place for somebody else.
    /// </summary>
    public Slot? TakeNext(string player, int max)
    {
        lock (_slots)
        {
            bool own = _slots.Any(s => s.Player == player && !s.IsNext && s.Quiet < Paused);
            if (max > 0 && Others(player) + (own ? 2 : 0) >= max)
            {
                return null;
            }

            var slot = new Slot(this, player) { IsNext = true };
            _slots.Add(slot);
            return slot;
        }
    }

    private int Others(string? player) =>
        _slots.Where(s => s.Player != player && s.Quiet < Paused).Select(s => (s.Player, s.IsNext)).Distinct().Count();

    public sealed class Slot : IDisposable
    {
        private readonly Conversions _owner;
        private long _used;

        internal Slot(Conversions owner, string player)
        {
            _owner = owner;
            Player = player;
            Touch();
        }

        internal string Player { get; }

        /// <summary>For what the viewer will probably watch next, beside what they're watching.</summary>
        internal bool IsNext { get; set; }

        internal TimeSpan Quiet => _owner._time.GetElapsedTime(Volatile.Read(ref _used));

        /// <summary>The viewer has taken some of it: they're watching.</summary>
        public void Touch() => Volatile.Write(ref _used, _owner._time.GetTimestamp());

        /// <summary>
        /// The viewer has got to it: it's their one conversion now. False when others have taken all the places meanwhile
        /// (one that waits for long doesn't count).
        /// </summary>
        public bool Watch(int max)
        {
            lock (_owner._slots)
            {
                if (_owner.IsFull(Player, max))
                {
                    return false;
                }

                IsNext = false;
                Touch();
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._slots)
            {
                _owner._slots.Remove(this);
            }
        }
    }
}

/// <summary>As many videos are being converted as the settings allow.</summary>
public sealed class ConversionsFullException : Exception
{
    public ConversionsFullException()
        : base("The server is busy converting for others.")
    {
    }
}
