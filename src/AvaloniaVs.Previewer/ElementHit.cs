namespace AvaloniaVs.Previewer
{
    /// <summary>An element found under the mouse: its start tag position in the XAML that was sent, and its bounds.</summary>
    public sealed class ElementHit
    {
        public int Line { get; set; }
        public int Column { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string TypeName { get; set; } = "";
    }

    public sealed class ElementHitResult
    {
        public ElementHit? Hit { get; set; }
        public string? Error { get; set; }
    }
}
