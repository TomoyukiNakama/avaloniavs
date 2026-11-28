using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AvaloniaVs.LanguageService
{
    /// <summary>
    /// Draws a <see cref="ValueVisual"/> as a small SVG picture, for editors whose tooltips are Markdown (the language
    /// server embeds it as a data URI). The colours are readable on dark and on light backgrounds.
    /// </summary>
    public static class ValueVisualSvg
    {
        private const string Line = "#8A8F98";
        private const string Text = "#8A8F98";
        private const string Accent = "#3C8CE6";
        private const double Max = 160;

        private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

        private static string Svg(double width, double height, string body) =>
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{N(width)}\" height=\"{N(height)}\" viewBox=\"0 0 {N(width)} {N(height)}\" " +
            $"font-family=\"sans-serif\" font-size=\"10\">{body}</svg>";

        /// <summary>The picture, or null for a visual that is not drawn (an image reference: the file itself is shown).</summary>
        public static string? Render(ValueVisual visual)
        {
            switch (visual)
            {
                case GridVisual grid: return RenderGrid(grid);
                case ThicknessVisual thickness: return thickness.Kind == ThicknessKind.Thickness ? RenderThickness(thickness) : RenderCornerRadius(thickness);
                case GeometryVisual geometry: return RenderGeometry(geometry);
                default: return null;
            }
        }

        /// <summary>The picture as a data URI for a Markdown image.</summary>
        public static string? RenderDataUri(ValueVisual visual)
        {
            var svg = Render(visual);
            return svg == null ? null : "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
        }

        // ------------------------------------------------------------------ grid

        /// <summary>Relative size of a row or column: "*" shares the space, "Auto" is small, pixels are scaled.</summary>
        private static double Weight(string definition)
        {
            var d = definition.Trim();
            if (d.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return 0.6;
            if (d.EndsWith("*", StringComparison.Ordinal))
            {
                var factor = d.Substring(0, d.Length - 1).Trim();
                return factor.Length == 0 ? 1 : (double.TryParse(factor, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f > 0 ? Math.Min(4, f) : 1);
            }
            return double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels) && pixels > 0 ? Math.Max(0.4, Math.Min(2, pixels / 100)) : 1;
        }

        private static double[] Offsets(IReadOnlyList<string> definitions, double total)
        {
            var weights = definitions.Select(Weight).ToArray();
            var sum = weights.Sum();
            var offsets = new double[weights.Length + 1];
            for (var i = 0; i < weights.Length; i++) offsets[i + 1] = offsets[i] + total * weights[i] / sum;
            return offsets;
        }

        private static string RenderGrid(GridVisual visual)
        {
            const double left = 34, top = 14, width = Max, height = 100;
            var x = Offsets(visual.Columns, width);
            var y = Offsets(visual.Rows, height);
            var sb = new StringBuilder();
            if (visual.Row is int row && visual.Column is int column && row < visual.Rows.Count && column < visual.Columns.Count)
            {
                var rowEnd = Math.Min(visual.Rows.Count, row + visual.RowSpan);
                var columnEnd = Math.Min(visual.Columns.Count, column + visual.ColumnSpan);
                sb.Append($"<rect x=\"{N(left + x[column])}\" y=\"{N(top + y[row])}\" width=\"{N(x[columnEnd] - x[column])}\" height=\"{N(y[rowEnd] - y[row])}\" fill=\"{Accent}\" fill-opacity=\"0.45\"/>");
            }
            sb.Append($"<rect x=\"{N(left)}\" y=\"{N(top)}\" width=\"{N(width)}\" height=\"{N(height)}\" fill=\"none\" stroke=\"{Line}\"/>");
            for (var i = 1; i < visual.Columns.Count; i++)
                sb.Append($"<line x1=\"{N(left + x[i])}\" y1=\"{N(top)}\" x2=\"{N(left + x[i])}\" y2=\"{N(top + height)}\" stroke=\"{Line}\"/>");
            for (var i = 1; i < visual.Rows.Count; i++)
                sb.Append($"<line x1=\"{N(left)}\" y1=\"{N(top + y[i])}\" x2=\"{N(left + width)}\" y2=\"{N(top + y[i])}\" stroke=\"{Line}\"/>");
            // The definitions along the top and the left edge.
            for (var i = 0; i < visual.Columns.Count; i++)
                sb.Append($"<text x=\"{N(left + (x[i] + x[i + 1]) / 2)}\" y=\"10\" text-anchor=\"middle\" fill=\"{Text}\">{Escape(visual.Columns[i])}</text>");
            for (var i = 0; i < visual.Rows.Count; i++)
                sb.Append($"<text x=\"{N(left - 4)}\" y=\"{N(top + (y[i] + y[i + 1]) / 2 + 3)}\" text-anchor=\"end\" fill=\"{Text}\">{Escape(visual.Rows[i])}</text>");
            return Svg(left + width + 2, top + height + 2, sb.ToString());
        }

        // ------------------------------------------------------------------ thickness, corner radius

        private static double Gap(double value) => value <= 0 ? 0 : Math.Min(40, 16 + Math.Log(1 + value) * 4);

        private static string RenderThickness(ThicknessVisual visual)
        {
            double l = Gap(visual.Values[0]), t = Gap(visual.Values[1]), r = Gap(visual.Values[2]), b = Gap(visual.Values[3]);
            const double innerWidth = 70, innerHeight = 36;
            double width = l + innerWidth + r, height = t + innerHeight + b;
            var sb = new StringBuilder();
            sb.Append($"<rect x=\"0.5\" y=\"0.5\" width=\"{N(width - 1)}\" height=\"{N(height - 1)}\" fill=\"{Accent}\" fill-opacity=\"0.25\" stroke=\"{Line}\" stroke-dasharray=\"3 2\"/>");
            sb.Append($"<rect x=\"{N(l)}\" y=\"{N(t)}\" width=\"{N(innerWidth)}\" height=\"{N(innerHeight)}\" fill=\"{Accent}\" fill-opacity=\"0.55\" stroke=\"{Line}\"/>");
            void Label(double x, double y, double value, string anchor)
            {
                if (value != 0) sb.Append($"<text x=\"{N(x)}\" y=\"{N(y)}\" text-anchor=\"{anchor}\" fill=\"{Text}\">{N(value)}</text>");
            }
            Label(l / 2, t + innerHeight / 2 + 3, visual.Values[0], "middle");
            Label(l + innerWidth / 2, t / 2 + 3, visual.Values[1], "middle");
            Label(l + innerWidth + r / 2, t + innerHeight / 2 + 3, visual.Values[2], "middle");
            Label(l + innerWidth / 2, t + innerHeight + b / 2 + 3, visual.Values[3], "middle");
            return Svg(width, height, sb.ToString());
        }

        private static string RenderCornerRadius(ThicknessVisual visual)
        {
            const double width = 120, height = 64, pad = 14;
            // Radii are drawn to scale up to half the shorter side.
            var max = Math.Max(1, visual.Values.Max());
            var scale = Math.Min(1, (height / 2 - 2) / max);
            double tl = visual.Values[0] * scale, tr = visual.Values[1] * scale, br = visual.Values[2] * scale, bl = visual.Values[3] * scale;
            double x0 = pad, y0 = pad, x1 = pad + width, y1 = pad + height;
            var d = $"M {N(x0 + tl)} {N(y0)} L {N(x1 - tr)} {N(y0)} A {N(tr)} {N(tr)} 0 0 1 {N(x1)} {N(y0 + tr)} L {N(x1)} {N(y1 - br)} " +
                    $"A {N(br)} {N(br)} 0 0 1 {N(x1 - br)} {N(y1)} L {N(x0 + bl)} {N(y1)} A {N(bl)} {N(bl)} 0 0 1 {N(x0)} {N(y1 - bl)} " +
                    $"L {N(x0)} {N(y0 + tl)} A {N(tl)} {N(tl)} 0 0 1 {N(x0 + tl)} {N(y0)} Z";
            var sb = new StringBuilder();
            sb.Append($"<path d=\"{d}\" fill=\"{Accent}\" fill-opacity=\"0.45\" stroke=\"{Line}\"/>");
            sb.Append($"<text x=\"{N(x0)}\" y=\"10\" fill=\"{Text}\">{N(visual.Values[0])}</text>");
            sb.Append($"<text x=\"{N(x1)}\" y=\"10\" text-anchor=\"end\" fill=\"{Text}\">{N(visual.Values[1])}</text>");
            sb.Append($"<text x=\"{N(x1)}\" y=\"{N(y1 + 12)}\" text-anchor=\"end\" fill=\"{Text}\">{N(visual.Values[2])}</text>");
            sb.Append($"<text x=\"{N(x0)}\" y=\"{N(y1 + 12)}\" fill=\"{Text}\">{N(visual.Values[3])}</text>");
            return Svg(width + pad * 2, height + pad * 2, sb.ToString());
        }

        // ------------------------------------------------------------------ path data

        /// <summary>
        /// The bounds of path markup (control points included, arcs by their end points): good enough to frame it.
        /// Null when the text is not path data.
        /// </summary>
        internal static (double X, double Y, double Width, double Height)? Bounds(string data)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            double cx = 0, cy = 0, startX = 0, startY = 0;
            void Touch(double x, double y)
            {
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }

            var i = 0;
            var n = data.Length;
            var command = '\0';
            bool TryNumber(out double value)
            {
                value = 0;
                while (i < n && (char.IsWhiteSpace(data[i]) || data[i] == ',')) i++;
                var start = i;
                if (i < n && (data[i] == '-' || data[i] == '+')) i++;
                var digits = false;
                while (i < n && char.IsDigit(data[i])) { i++; digits = true; }
                if (i < n && data[i] == '.')
                {
                    i++;
                    while (i < n && char.IsDigit(data[i])) { i++; digits = true; }
                }
                if (digits && i < n && (data[i] == 'e' || data[i] == 'E'))
                {
                    var save = i;
                    i++;
                    if (i < n && (data[i] == '-' || data[i] == '+')) i++;
                    if (i < n && char.IsDigit(data[i])) { while (i < n && char.IsDigit(data[i])) i++; }
                    else i = save;
                }
                if (!digits)
                {
                    i = start;
                    return false;
                }
                return double.TryParse(data.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            }

            while (i < n)
            {
                while (i < n && (char.IsWhiteSpace(data[i]) || data[i] == ',')) i++;
                if (i >= n) break;
                var c = data[i];
                if (char.IsLetter(c))
                {
                    i++;
                    if (c == 'F' || c == 'f')
                    {
                        TryNumber(out _); // fill rule: F0 / F1
                        continue;
                    }
                    command = c;
                    if (c == 'Z' || c == 'z')
                    {
                        cx = startX;
                        cy = startY;
                    }
                    continue;
                }
                if (command == '\0') return null;
                var relative = char.IsLower(command);
                var count = char.ToUpperInvariant(command) switch { 'M' => 2, 'L' => 2, 'T' => 2, 'H' => 1, 'V' => 1, 'C' => 6, 'S' => 4, 'Q' => 4, 'A' => 7, _ => 0 };
                if (count == 0) return null;
                var values = new double[count];
                for (var k = 0; k < count; k++)
                {
                    if (!TryNumber(out values[k])) return null;
                }
                switch (char.ToUpperInvariant(command))
                {
                    case 'H':
                        cx = relative ? cx + values[0] : values[0];
                        break;
                    case 'V':
                        cy = relative ? cy + values[0] : values[0];
                        break;
                    case 'A':
                        cx = relative ? cx + values[5] : values[5];
                        cy = relative ? cy + values[6] : values[6];
                        break;
                    default:
                        for (var k = 0; k + 1 < count; k += 2)
                        {
                            var px = relative ? cx + values[k] : values[k];
                            var py = relative ? cy + values[k + 1] : values[k + 1];
                            Touch(px, py);
                            if (k + 2 >= count)
                            {
                                cx = px;
                                cy = py;
                            }
                        }
                        break;
                }
                Touch(cx, cy);
                if (command == 'M' || command == 'm')
                {
                    startX = cx;
                    startY = cy;
                    command = relative ? 'l' : 'L'; // further pairs are line-tos
                }
            }
            if (minX > maxX) return null;
            return (minX, minY, Math.Max(maxX - minX, 0.01), Math.Max(maxY - minY, 0.01));
        }

        private static string? RenderGeometry(GeometryVisual visual)
        {
            var data = visual.Data.Trim();
            var bounds = Bounds(data);
            if (bounds == null) return null;
            var (x, y, w, h) = bounds.Value;
            // The fill rule prefix (F1) is Avalonia/WPF syntax, not SVG.
            var d = data;
            var evenOdd = true;
            if (d.Length > 1 && (d[0] == 'F' || d[0] == 'f') && (d[1] == '0' || d[1] == '1'))
            {
                evenOdd = d[1] == '0';
                d = d.Substring(2);
            }
            var scale = Math.Min(Max / w, Max / h);
            double width = Math.Max(16, w * scale), height = Math.Max(16, h * scale);
            var margin = Math.Max(w, h) * 0.04;
            return $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{N(width + 8)}\" height=\"{N(height + 8)}\" " +
                   $"viewBox=\"{N(x - margin)} {N(y - margin)} {N(w + margin * 2)} {N(h + margin * 2)}\">" +
                   $"<path d=\"{Escape(d)}\" fill=\"{Accent}\" fill-opacity=\"0.6\" fill-rule=\"{(evenOdd ? "evenodd" : "nonzero")}\" stroke=\"{Line}\" " +
                   $"stroke-width=\"{N(Math.Max(w, h) / 120)}\"/></svg>";
        }
    }
}
