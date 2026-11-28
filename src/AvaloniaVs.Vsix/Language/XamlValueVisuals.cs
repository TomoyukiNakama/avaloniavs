using System;
using System.Globalization;

using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using AvaloniaVs.LanguageService;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace AvaloniaVs.Language
{
    /// <summary>WPF drawings of <see cref="ValueVisual"/>s for the quick info tooltip. Must run on the UI thread.</summary>
    internal static class XamlValueVisuals
    {
        private const double MaxSize = 160;

        public static FrameworkElement? Create(ValueVisual visual, string xamlFilePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            FrameworkElement? element = visual switch
            {
                GridVisual grid => CreateGrid(grid),
                ThicknessVisual thickness => thickness.Kind == ThicknessKind.Thickness ? CreateThickness(thickness) : CreateCornerRadius(thickness),
                GeometryVisual geometry => CreateGeometry(geometry),
                ImageVisual image => CreateImage(image, xamlFilePath),
                _ => null,
            };
            if (element != null) element.Margin = new Thickness(0, 4, 0, 2);
            return element;
        }

        private static TextBlock Text(string text, double size = 11, bool dim = false)
        {
            var block = new TextBlock { Text = text, FontSize = size, Opacity = dim ? 0.75 : 1 };
            block.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
            return block;
        }

        private static Brush Accent => new SolidColorBrush(Color.FromArgb(0x70, 0x3C, 0x8C, 0xE6));
        private static Brush Line => new SolidColorBrush(Color.FromArgb(0xA0, 0x80, 0x80, 0x80));

        // ------------------------------------------------------------------ Grid

        /// <summary>Relative sizes for the drawing: Auto = 1 unit, n* = n units (max 4), pixels scaled down.</summary>
        private static double Weight(string definition)
        {
            var d = definition.Trim();
            if (d.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return 0.8;
            if (d.EndsWith("*", StringComparison.Ordinal))
            {
                var n = d.Length == 1 ? 1 : double.TryParse(d.TrimEnd('*'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 1;
                return Math.Max(0.5, Math.Min(4, n));
            }
            return double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) ? Math.Max(0.6, Math.Min(3, px / 40)) : 1;
        }

        private static FrameworkElement CreateGrid(GridVisual visual)
        {
            const double unit = 34;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // row headers
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });      // column headers
            // Auto + minimum: proportional to the definition, but never narrower than its header.
            foreach (var c in visual.Columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = Math.Round(Weight(c) * unit) });
            foreach (var r in visual.Rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = Math.Round(Weight(r) * unit * 0.7) });

            for (var c = 0; c < visual.Columns.Count; c++)
            {
                var header = Text(c + ": " + visual.Columns[c], 10, dim: true);
                header.HorizontalAlignment = HorizontalAlignment.Center;
                header.Margin = new Thickness(2, 0, 2, 2);
                Grid.SetColumn(header, c + 1);
                grid.Children.Add(header);
            }
            for (var r = 0; r < visual.Rows.Count; r++)
            {
                var header = Text(r + ": " + visual.Rows[r], 10, dim: true);
                header.VerticalAlignment = VerticalAlignment.Center;
                header.Margin = new Thickness(0, 0, 4, 0);
                Grid.SetRow(header, r + 1);
                grid.Children.Add(header);
            }
            for (var r = 0; r < visual.Rows.Count; r++)
            {
                for (var c = 0; c < visual.Columns.Count; c++)
                {
                    var cell = new Border { BorderBrush = Line, BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1) };
                    Grid.SetRow(cell, r + 1);
                    Grid.SetColumn(cell, c + 1);
                    grid.Children.Add(cell);
                }
            }
            if (visual.Row is int row && visual.Column is int column)
            {
                var inRange = row < visual.Rows.Count && column < visual.Columns.Count;
                var highlight = new Border
                {
                    Background = inRange ? Accent : new SolidColorBrush(Color.FromArgb(0x70, 0xE6, 0x3C, 0x3C)),
                    BorderBrush = Brushes.DodgerBlue,
                    BorderThickness = new Thickness(1.5),
                    Margin = new Thickness(1),
                };
                Grid.SetRow(highlight, Math.Min(row, visual.Rows.Count - 1) + 1);
                Grid.SetColumn(highlight, Math.Min(column, visual.Columns.Count - 1) + 1);
                Grid.SetRowSpan(highlight, Math.Max(1, Math.Min(visual.RowSpan, visual.Rows.Count - Math.Min(row, visual.Rows.Count - 1))));
                Grid.SetColumnSpan(highlight, Math.Max(1, Math.Min(visual.ColumnSpan, visual.Columns.Count - Math.Min(column, visual.Columns.Count - 1))));
                grid.Children.Add(highlight);
                if (!inRange)
                {
                    var panel = new StackPanel();
                    panel.Children.Add(grid);
                    panel.Children.Add(Text($"Row {row}, column {column} is outside the {visual.Rows.Count}×{visual.Columns.Count} grid.", 10));
                    return panel;
                }
            }
            return grid;
        }

        // ------------------------------------------------------------------ Thickness / CornerRadius

        private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        private static FrameworkElement CreateThickness(ThicknessVisual visual)
        {
            // Outer box = the slot; inner box = the content; the numbers sit in the gaps.
            var v = visual.Values;
            var grid = new Grid { Width = 150, Height = 96 };
            var outer = new Border { BorderBrush = Line, BorderThickness = new Thickness(1), Background = Accent };
            grid.Children.Add(outer);
            var inner = new Border
            {
                Margin = new Thickness(Gap(v[0]), Gap(v[1]) * 0.75, Gap(v[2]), Gap(v[3]) * 0.75),
                BorderBrush = Line,
                BorderThickness = new Thickness(1),
            };
            inner.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolTipBrushKey);
            grid.Children.Add(inner);
            Add(grid, N(v[0]), HorizontalAlignment.Left, VerticalAlignment.Center, new Thickness(3, 0, 0, 0));
            Add(grid, N(v[1]), HorizontalAlignment.Center, VerticalAlignment.Top, new Thickness(0, 1, 0, 0));
            Add(grid, N(v[2]), HorizontalAlignment.Right, VerticalAlignment.Center, new Thickness(0, 0, 3, 0));
            Add(grid, N(v[3]), HorizontalAlignment.Center, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 1));
            return WithCaption(grid, visual.Describe());
        }

        private static double Gap(double value) => value <= 0 ? 0 : Math.Min(40, 16 + Math.Log(1 + value) * 4);

        private static FrameworkElement CreateCornerRadius(ThicknessVisual visual)
        {
            var v = visual.Values;
            var scale = Math.Min(1, 40 / Math.Max(1, v.Max()));
            var grid = new Grid { Width = 150, Height = 96 };
            var box = new Border
            {
                Margin = new Thickness(14),
                BorderBrush = Brushes.DodgerBlue,
                BorderThickness = new Thickness(1.5),
                Background = Accent,
                CornerRadius = new CornerRadius(v[0] * scale, v[1] * scale, v[2] * scale, v[3] * scale),
            };
            grid.Children.Add(box);
            Add(grid, N(v[0]), HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(0));
            Add(grid, N(v[1]), HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0));
            Add(grid, N(v[2]), HorizontalAlignment.Right, VerticalAlignment.Bottom, new Thickness(0));
            Add(grid, N(v[3]), HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(0));
            return WithCaption(grid, visual.Describe());
        }

        private static void Add(Grid grid, string text, HorizontalAlignment h, VerticalAlignment v, Thickness margin)
        {
            var block = Text(text, 10);
            block.HorizontalAlignment = h;
            block.VerticalAlignment = v;
            block.Margin = margin;
            grid.Children.Add(block);
        }

        private static FrameworkElement WithCaption(FrameworkElement drawing, string caption)
        {
            var panel = new StackPanel();
            drawing.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(drawing);
            var text = Text(caption, 10, dim: true);
            text.Margin = new Thickness(0, 3, 0, 0);
            panel.Children.Add(text);
            return panel;
        }

        // ------------------------------------------------------------------ path data

        private static FrameworkElement CreateGeometry(GeometryVisual visual)
        {
            Geometry geometry;
            try
            {
                // Avalonia's path markup is WPF's mini-language (F0/F1, M, L, H, V, C, Q, S, T, A, Z).
                geometry = Geometry.Parse(visual.Data);
            }
            catch (Exception e) when (e is FormatException || e is InvalidOperationException || e is ArgumentException)
            {
                return Text("The path data could not be drawn: " + e.Message, 10);
            }
            var bounds = geometry.Bounds;
            if (bounds.IsEmpty || double.IsInfinity(bounds.Width)) return Text("The path data is empty.", 10);

            var host = new Border { Background = new SolidColorBrush(Color.FromArgb(0x18, 0x80, 0x80, 0x80)), Padding = new Thickness(6) };
            var path = new System.Windows.Shapes.Path { Data = geometry, Stretch = Stretch.Uniform, StrokeThickness = 1, Width = Size(bounds.Width, bounds.Height).Width, Height = Size(bounds.Width, bounds.Height).Height };
            path.SetResourceReference(Shape.FillProperty, EnvironmentColors.ToolTipTextBrushKey);
            host.Child = path;
            return WithCaption(host, $"Bounds: {N(bounds.X)},{N(bounds.Y)}  {N(bounds.Width)} × {N(bounds.Height)}");
        }

        private static Size Size(double width, double height)
        {
            var scale = Math.Min(MaxSize / Math.Max(width, 0.001), MaxSize / Math.Max(height, 0.001));
            scale = Math.Min(scale, 8); // tiny icons: enlarge, but not into a blur of a single pixel
            return new Size(Math.Max(8, width * scale), Math.Max(8, height * scale));
        }

        // ------------------------------------------------------------------ images

        private static FrameworkElement? CreateImage(ImageVisual visual, string xamlFilePath)
        {
            // Visual Studio previews absolute image paths in tooltips itself; only add ours for XAML-style references.
            if (System.IO.Path.IsPathRooted(visual.Source) && !visual.Source.StartsWith("/", StringComparison.Ordinal)) return null;
            var file = ImageSourceResolver.Resolve(visual.Source, xamlFilePath);
            if (file == null) return Text("Image file not found for \"" + visual.Source + "\".", 10);
            if (file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return Text(file, 10, dim: true);
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.UriSource = new Uri(file);
                bitmap.EndInit();
                bitmap.Freeze();
                var size = Size(bitmap.PixelWidth, bitmap.PixelHeight);
                var image = new Image
                {
                    Source = bitmap,
                    Width = Math.Min(size.Width, Math.Max(bitmap.PixelWidth, 16)),
                    Height = Math.Min(size.Height, Math.Max(bitmap.PixelHeight, 16)),
                    Stretch = Stretch.Uniform,
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                var host = new Border { Background = new SolidColorBrush(Color.FromArgb(0x18, 0x80, 0x80, 0x80)), Padding = new Thickness(4), Child = image };
                return WithCaption(host, $"{bitmap.PixelWidth} × {bitmap.PixelHeight} px  {System.IO.Path.GetFileName(file)}");
            }
            catch (Exception e) when (e is System.IO.IOException || e is NotSupportedException || e is UnauthorizedAccessException || e is ArgumentException || e is System.IO.FileFormatException)
            {
                return Text("The image could not be loaded: " + e.Message, 10);
            }
        }
    }
}
