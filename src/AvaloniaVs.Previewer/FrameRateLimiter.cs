using System;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Spaces out frame presentation to at most <see cref="FramesPerSecond"/> on the IDE side. The preview host applies
    /// the same limit itself (<see cref="PreviewerSession.FrameRateLimit"/>), which is what saves CPU; this only smooths
    /// frames that still arrive early (e.g. right after the limit was changed).
    /// </summary>
    public sealed class FrameRateLimiter
    {
        private DateTime _lastPresented = DateTime.MinValue;

        /// <summary>0 or less: unlimited.</summary>
        public int FramesPerSecond { get; set; }

        /// <summary>How long to wait before presenting a frame that arrived at <paramref name="now"/>.</summary>
        public TimeSpan GetDelay(DateTime now)
        {
            if (FramesPerSecond <= 0 || _lastPresented == DateTime.MinValue) return TimeSpan.Zero;
            var interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / FramesPerSecond);
            var due = _lastPresented + interval;
            return due > now ? due - now : TimeSpan.Zero;
        }

        public void MarkPresented(DateTime now) => _lastPresented = now;

        public void Reset() => _lastPresented = DateTime.MinValue;
    }
}
