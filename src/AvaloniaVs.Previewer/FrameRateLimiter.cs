using System;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Spaces out frame presentation to at most <see cref="FramesPerSecond"/>. The designer host renders the next frame
    /// only after the previous one is acknowledged, so delaying "show + acknowledge" throttles the host itself and
    /// lowers its CPU usage (e.g. for designs with running animations). Port of AvaloniaRider's FPS limit
    /// (PreviewImageView.doWithFpsLimit).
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
