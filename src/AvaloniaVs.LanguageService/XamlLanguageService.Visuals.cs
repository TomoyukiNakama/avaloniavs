using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AvaloniaVs.LanguageService
{
    /// <summary>A picture of the value under the mouse, drawn by the editor in the quick info tooltip.</summary>
    public abstract class ValueVisual
    {
    }

    /// <summary>The Grid an element is placed into (Grid.Row/Column), or a Grid's own definitions.</summary>
    public sealed class GridVisual : ValueVisual
    {
        /// <summary>Row heights as written ("Auto", "*", "2*", "100"); one "*" when the Grid defines none.</summary>
        public List<string> Rows { get; } = new List<string>();
        public List<string> Columns { get; } = new List<string>();

        /// <summary>The highlighted cell; null when the tooltip shows the Grid itself.</summary>
        public int? Row { get; set; }
        public int? Column { get; set; }
        public int RowSpan { get; set; } = 1;
        public int ColumnSpan { get; set; } = 1;
    }

    public enum ThicknessKind
    {
        /// <summary>Avalonia.Thickness: Left, Top, Right, Bottom.</summary>
        Thickness,
        /// <summary>Avalonia.CornerRadius: TopLeft, TopRight, BottomRight, BottomLeft.</summary>
        CornerRadius,
    }

    /// <summary>A Thickness (Margin, Padding, BorderThickness) or CornerRadius, expanded to its four parts.</summary>
    public sealed class ThicknessVisual : ValueVisual
    {
        public ThicknessKind Kind { get; set; }

        /// <summary>Thickness: left, top, right, bottom. CornerRadius: top-left, top-right, bottom-right, bottom-left.</summary>
        public double[] Values { get; set; } = new double[4];

        public string[] Labels => Kind == ThicknessKind.Thickness
            ? new[] { "Left", "Top", "Right", "Bottom" }
            : new[] { "Top left", "Top right", "Bottom right", "Bottom left" };

        public string Describe() =>
            string.Join(", ", Labels.Select((l, i) => l + " " + Values[i].ToString("0.##", CultureInfo.InvariantCulture)));
    }

    /// <summary>Path markup ("M 0 0 L 10 10 Z"), drawn as a shape.</summary>
    public sealed class GeometryVisual : ValueVisual
    {
        public string Data { get; set; } = "";
    }

    /// <summary>An image reference (Image.Source, ImageBrush.Source, Window.Icon, ...); see <see cref="ImageSourceResolver"/>.</summary>
    public sealed class ImageVisual : ValueVisual
    {
        public string Source { get; set; } = "";
    }

    public sealed partial class XamlLanguageService
    {
        private static readonly HashSet<string> ThicknessNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Margin", "Padding", "BorderThickness",
        };

        private static readonly HashSet<string> ImageTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Avalonia.Media.IImage", "Avalonia.Media.Imaging.Bitmap", "Avalonia.Media.Imaging.IBitmap", "Avalonia.Controls.WindowIcon",
            "Avalonia.Media.IImageBrushSource",
        };

        /// <summary>
        /// The picture for the attribute (or StreamGeometry content) at <paramref name="offset"/>: a Grid placement,
        /// a Thickness/CornerRadius breakdown, path data or an image. Works without metadata for the common property
        /// names; with metadata, any property of a matching type.
        /// </summary>
        public ValueVisual? GetValueVisual(string text, int offset, out int start, out int length, out string title)
        {
            start = length = 0;
            title = "";
            var document = XamlDocument.Parse(text);
            var node = document.FindNode(offset);
            if (node == null) return null;

            // <StreamGeometry x:Key="Icon">M 0 0 L ...</StreamGeometry>
            var (_, elementLocal) = XamlAnalyzer.SplitName(node.Name);
            if ((elementLocal == "StreamGeometry" || elementLocal == "PathGeometry") && node.EndTagStart > node.Element.End
                && offset >= node.Element.End && offset <= node.EndTagStart)
            {
                var content = text.Substring(node.Element.End, node.EndTagStart - node.Element.End);
                if (content.Trim().Length == 0 || content.IndexOf('<') >= 0) return null;
                start = node.Element.End;
                length = content.Length;
                title = elementLocal;
                return new GeometryVisual { Data = content.Trim() };
            }

            var attribute = node.Element.Attributes.FirstOrDefault(a =>
                offset >= a.NameStart && offset <= (a.HasValue ? a.ValueEnd : a.NameEnd));
            if (attribute == null || attribute.Name.StartsWith("xmlns", StringComparison.Ordinal)) return null;
            start = attribute.HasValue ? attribute.ValueStart : attribute.NameStart;
            length = attribute.HasValue ? attribute.ValueEnd - attribute.ValueStart : attribute.NameEnd - attribute.NameStart;

            var (_, name) = XamlAnalyzer.SplitName(attribute.Name);
            var value = attribute.Value.Trim();

            // Grid placement.
            if (name == "Grid.Row" || name == "Grid.Column" || name == "Grid.RowSpan" || name == "Grid.ColumnSpan")
            {
                var grid = node.ParentElement;
                if (grid == null || XamlAnalyzer.SplitName(grid.Name).Local != "Grid") return null;
                var visual = CreateGridVisual(grid);
                if (visual == null) return null;
                visual.Row = ReadIndex(node.Element.GetValue(PrefixOf(attribute.Name) + "Grid.Row"));
                visual.Column = ReadIndex(node.Element.GetValue(PrefixOf(attribute.Name) + "Grid.Column"));
                visual.RowSpan = Math.Max(1, ReadIndex(node.Element.GetValue(PrefixOf(attribute.Name) + "Grid.RowSpan"), 1));
                visual.ColumnSpan = Math.Max(1, ReadIndex(node.Element.GetValue(PrefixOf(attribute.Name) + "Grid.ColumnSpan"), 1));
                title = "Grid cell: row " + visual.Row + ", column " + visual.Column
                        + (visual.RowSpan > 1 ? ", " + visual.RowSpan + " rows" : "")
                        + (visual.ColumnSpan > 1 ? ", " + visual.ColumnSpan + " columns" : "");
                return visual;
            }
            if ((name == "RowDefinitions" || name == "ColumnDefinitions") && elementLocal == "Grid")
            {
                var visual = CreateGridVisual(node);
                if (visual == null) return null;
                title = "Grid: " + Plural(visual.Rows.Count, "row") + " × " + Plural(visual.Columns.Count, "column");
                return visual;
            }

            if (!attribute.HasValue || value.Length == 0 || value.StartsWith("{", StringComparison.Ordinal)) return null;

            // <Setter Property="Margin" Value="4" />: the property comes from the sibling attribute.
            var propertyName = name;
            if (elementLocal == "Setter" && name == "Value")
            {
                var target = node.Element.GetValue("Property");
                if (string.IsNullOrEmpty(target)) return null;
                var dot = target!.LastIndexOf('.');
                propertyName = dot >= 0 ? target.Substring(dot + 1) : target;
            }
            var typeName = FindPropertyTypeName(node, elementLocal == "Setter" ? null : attribute.Name);

            if (typeName == "Avalonia.Thickness" || (typeName == null && ThicknessNames.Contains(propertyName)))
            {
                var values = ParseNumbers(value);
                if (values == null) return null;
                var t = Expand(values, ThicknessKind.Thickness);
                if (t == null) return null;
                title = propertyName + " (Thickness)";
                return new ThicknessVisual { Kind = ThicknessKind.Thickness, Values = t };
            }
            if (typeName == "Avalonia.CornerRadius" || (typeName == null && propertyName == "CornerRadius"))
            {
                var values = ParseNumbers(value);
                if (values == null) return null;
                var r = Expand(values, ThicknessKind.CornerRadius);
                if (r == null) return null;
                title = propertyName + " (CornerRadius)";
                return new ThicknessVisual { Kind = ThicknessKind.CornerRadius, Values = r };
            }
            if ((typeName != null && typeName.EndsWith("Geometry", StringComparison.Ordinal))
                || (typeName == null && propertyName == "Data" && (elementLocal == "Path" || elementLocal == "PathIcon" || elementLocal == "Setter")))
            {
                title = propertyName + " (path data)";
                return new GeometryVisual { Data = value };
            }
            if ((typeName != null && ImageTypeNames.Contains(typeName))
                || (typeName == null && (propertyName == "Source" && (elementLocal == "Image" || elementLocal == "ImageBrush") || propertyName == "Icon")))
            {
                title = propertyName + " (image)";
                return new ImageVisual { Source = value };
            }
            return null;
        }

        /// <summary>The CLR type of the attribute's property (null when the metadata doesn't know it).</summary>
        private string? FindPropertyTypeName(XamlNode node, string? attributeName)
        {
            if (attributeName == null || _metadata.Types.Count() == 0) return null;
            var (_, local) = XamlAnalyzer.SplitName(attributeName);
            var dot = local.IndexOf('.');
            if (dot >= 0)
            {
                var ownerName = local.Substring(0, dot);
                var owner = _metadata.FindType("Avalonia.Controls." + ownerName) ?? _metadata.FindType("Avalonia.Controls.Primitives." + ownerName);
                return owner == null ? null : _metadata.FindAttachedProperty(owner, local.Substring(dot + 1))?.TypeName;
            }
            var type = _analyzer.ResolveElementType(node.CreateContext(), node.Element);
            var propertyType = type == null ? null : _metadata.FindProperty(type, local)?.TypeName;
            return string.IsNullOrEmpty(propertyType) ? null : XamlAnalyzer.UnwrapNullable(propertyType!);
        }

        private static string PrefixOf(string attributeName)
        {
            var colon = attributeName.IndexOf(':');
            return colon < 0 ? "" : attributeName.Substring(0, colon + 1);
        }

        private static string Plural(int count, string word) => count + " " + word + (count == 1 ? "" : "s");

        private static int ReadIndex(string? text, int fallback = 0) =>
            int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

        /// <summary>The Grid's definitions: inline ("Auto,*,2*") or as RowDefinition/ColumnDefinition children.</summary>
        internal static GridVisual? CreateGridVisual(XamlNode grid)
        {
            var visual = new GridVisual();
            if (!ReadDefinitions(grid, "RowDefinitions", "Height", visual.Rows)) return null;
            if (!ReadDefinitions(grid, "ColumnDefinitions", "Width", visual.Columns)) return null;
            return visual;
        }

        private static bool ReadDefinitions(XamlNode grid, string property, string sizeAttribute, List<string> into)
        {
            var inline = grid.Element.GetValue(property);
            if (inline != null)
            {
                if (inline.TrimStart().StartsWith("{", StringComparison.Ordinal)) return false;
                into.AddRange(inline.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            }
            else
            {
                var element = grid.Children.FirstOrDefault(c => c.Name.EndsWith("." + property, StringComparison.Ordinal));
                if (element != null)
                    into.AddRange(element.Children.Select(d => (d.Element.GetValue(sizeAttribute) ?? "*").Trim()));
            }
            if (into.Count == 0) into.Add("*");
            return true;
        }

        private static double[]? ParseNumbers(string value)
        {
            var parts = value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new double[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i])) return null;
            }
            return result;
        }

        /// <summary>Avalonia's parsing rules: 1 value = all four; 2 values = Thickness (horizontal, vertical) or CornerRadius (top, bottom).</summary>
        private static double[]? Expand(double[] v, ThicknessKind kind) => v.Length switch
        {
            1 => new[] { v[0], v[0], v[0], v[0] },
            2 => kind == ThicknessKind.Thickness ? new[] { v[0], v[1], v[0], v[1] } : new[] { v[0], v[0], v[1], v[1] },
            4 => v,
            _ => null,
        };
    }
}
