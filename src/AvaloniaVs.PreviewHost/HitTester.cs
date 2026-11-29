using System;
using System.Linq;
using Avalonia;
using Avalonia.VisualTree;
using AvaloniaVs.Previewer.Wire;

namespace AvaloniaVs.PreviewHost
{
    /// <summary>
    /// "Which element of the document is at (x, y)?" — in-process, on the live visual tree (the TCP previewer needed a
    /// startup hook for this). Coordinates are logical, relative to the preview window's client area.
    /// </summary>
    internal static class HitTester
    {
        public static WireWriter Run(PreviewEngine engine, double x, double y, int id)
        {
            var reply = new WireWriter(HostMessageKind.HitResult).Int(id);
            var window = engine.Window;
            var root = engine.Root;
            if (window == null || root == null) return reply.Bool(false).String("The preview has not been loaded yet.");

            var hit = HitTest(window, window, new Point(x, y));
            if (hit == null) return reply.Bool(false).String("Nothing at this point.");

            if (!SourceInfo.Supported) return reply.Bool(false).String("Going to elements needs Avalonia 11.1 or later.");
            var documentUri = SourceInfo.Get(root)?.Uri ?? FirstSourceUri(root as Visual);
            var trace = Environment.GetEnvironmentVariable("AVALONIAVS_TRACE_HIT") == "1";
            if (trace) Console.WriteLine($"[avaloniavs] hit ({x}, {y}) document {documentUri}");
            for (var v = hit; v != null; v = v.GetVisualParent())
            {
                if (trace)
                {
                    var i = SourceInfo.Get(v);
                    Console.WriteLine($"[avaloniavs]   {v.GetType().Name} {v.Bounds} source {i?.Uri} {i?.Line}:{i?.Column}");
                }
                if (ReferenceEquals(v, root))
                {
                    // The root object is created by the loader and only populated from the XAML: it has no source info of
                    // its own. "Line 0" stands for the root element.
                    return Hit(reply, 0, 0, window, v);
                }
                var info = SourceInfo.Get(v);
                if (info == null || info.Value.Line <= 0) continue;
                // Controls compiled from other files carry their own source info: only accept this document.
                if (!Equals(info.Value.Uri, documentUri)) continue;
                return Hit(reply, info.Value.Line, info.Value.Column, window, v);
            }
            return reply.Bool(false).String($"{hit.GetType().Name} is not part of this document.");
        }

        private static WireWriter Hit(WireWriter reply, int line, int column, Visual topLevel, Visual v)
        {
            var origin = v.TranslatePoint(new Point(0, 0), topLevel) ?? new Point(0, 0);
            return reply.Bool(true).Int(line).Int(column)
                .Double(origin.X).Double(origin.Y).Double(v.Bounds.Width).Double(v.Bounds.Height)
                .String(v.GetType().Name);
        }

        private static string? FirstSourceUri(Visual? root)
        {
            if (root == null) return null;
            foreach (var v in root.GetVisualDescendants().Take(10000))
            {
                var uri = SourceInfo.Get(v)?.Uri;
                if (uri != null) return uri;
            }
            return null;
        }

        private static bool IsLayer(Visual visual)
        {
            var name = visual.GetType().Name;
            return name.EndsWith("OverlayLayer", StringComparison.Ordinal) || name == "AdornerLayer";
        }

        /// <summary>
        /// Geometric hit test: unlike input hit testing it also finds elements without a background (panels, text) and
        /// ignores IsHitTestVisible, which is what a designer wants. Topmost first: higher ZIndex, then later siblings.
        /// </summary>
        private static Visual? HitTest(Visual topLevel, Visual visual, Point point)
        {
            if (!visual.IsVisible) return null;
            var local = topLevel.TranslatePoint(point, visual);
            var size = visual.Bounds.Size;
            var inside = local is Point p && p.X >= 0 && p.Y >= 0 && p.X < size.Width && p.Y < size.Height;
            if (!inside && visual.ClipToBounds) return null;
            var children = visual.GetVisualChildren().Select((c, i) => (c, i))
                .OrderByDescending(t => t.c.ZIndex).ThenByDescending(t => t.i);
            foreach (var (child, _) in children)
            {
                var hit = HitTest(topLevel, child, point);
                // An empty overlay/adorner layer of the window (Avalonia 11 has a ChromeOverlayLayer over everything)
                // is not something the designer points at: look underneath.
                if (hit != null && !(ReferenceEquals(hit, child) && IsLayer(child))) return hit;
            }
            return inside ? visual : null;
        }
    }

    /// <summary>Avalonia.Markup.Xaml.Diagnostics.XamlSourceInfo, through reflection: it only exists since Avalonia 11.1.</summary>
    internal static class SourceInfo
    {
        private static readonly System.Reflection.MethodInfo? GetMethod = typeof(Avalonia.Markup.Xaml.AvaloniaXamlLoader).Assembly
            .GetType("Avalonia.Markup.Xaml.Diagnostics.XamlSourceInfo")
            ?.GetMethod("GetXamlSourceInfo", new[] { typeof(object) });

        public static bool Supported => GetMethod != null;

        public static (string? Uri, int Line, int Column)? Get(object o)
        {
            var info = GetMethod?.Invoke(null, new[] { o });
            if (info == null) return null;
            var t = info.GetType();
            return (t.GetProperty("SourceUri")?.GetValue(info)?.ToString(),
                t.GetProperty("LineNumber")?.GetValue(info) is int line ? line : 0,
                t.GetProperty("LinePosition")?.GetValue(info) is int column ? column : 0);
        }
    }
}
