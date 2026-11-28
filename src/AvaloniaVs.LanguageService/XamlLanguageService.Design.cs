using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    /// <summary>How an element is moved, which depends on what it is in.</summary>
    public enum MoveKind
    {
        /// <summary>It cannot be moved (see the message).</summary>
        None,

        /// <summary>In a Canvas: Canvas.Left / Canvas.Top (or Right / Bottom when those are what it uses).</summary>
        Canvas,

        /// <summary>In a panel that lays its children out one after the other: it changes place among its siblings.</summary>
        Reorder,

        /// <summary>Anywhere else (a Grid, a Border...): its Margin.</summary>
        Margin,
    }

    public sealed partial class XamlLanguageService
    {
        /// <summary>Panels whose children follow each other: moving a child means giving it another place in the order.</summary>
        private static readonly string[] OrderPanels =
        {
            "Avalonia.Controls.StackPanel", "Avalonia.Controls.WrapPanel", "Avalonia.Controls.DockPanel", "Avalonia.Controls.Primitives.UniformGrid",
        };

        private static string Number(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

        private static bool TryNumber(string? text, out double value)
        {
            value = 0;
            return !string.IsNullOrWhiteSpace(text) && double.TryParse(text!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>Sets an attribute of an element (replacing its value, or adding it after the last attribute).</summary>
        private static TextEdit SetAttributeEdit(string text, XamlElement element, string name, string value)
        {
            var existing = element.FindAttribute(name);
            return existing != null && existing.HasValue
                ? new TextEdit { Offset = existing.ValueStart, Length = existing.ValueEnd - existing.ValueStart, Text = value }
                : new TextEdit { Offset = AttributesEnd(text, element), Length = 0, Text = " " + name + "=\"" + value + "\"" };
        }

        private XamlNode? FindDesignNode(XamlDocument document, int elementStart) =>
            document.Nodes.FirstOrDefault(n => n.Start == elementStart && !n.IsPropertyElement);

        /// <summary>
        /// For an element in a panel that orders its children: do they follow each other from left to right (true)
        /// or from top to bottom? Decides on which half of a sibling a drop means "after".
        /// </summary>
        public bool IsHorizontalOrder(string text, int elementStart)
        {
            var document = XamlDocument.Parse(text);
            var parent = FindDesignNode(document, elementStart)?.ParentElement;
            if (parent == null) return false;
            var orientation = parent.Element.GetValue("Orientation");
            if (orientation != null) return orientation.Trim().Equals("Horizontal", StringComparison.OrdinalIgnoreCase);
            lock (_analyzer) return Is(parent, "Avalonia.Controls.WrapPanel"); // a WrapPanel is horizontal unless told otherwise
        }

        /// <summary>How the element that starts at <paramref name="elementStart"/> would be moved.</summary>
        public MoveKind GetMoveKind(string text, int elementStart)
        {
            var document = XamlDocument.Parse(text);
            var node = FindDesignNode(document, elementStart);
            var parent = node?.ParentElement;
            if (node == null || parent == null) return MoveKind.None;
            lock (_analyzer)
            {
                if (Is(parent, "Avalonia.Controls.Canvas")) return MoveKind.Canvas;
                if (OrderPanels.Any(p => Is(parent, p))) return MoveKind.Reorder;
            }
            return MoveKind.Margin;
        }

        /// <summary>
        /// Resizes an element: Width and/or Height become the given values (null: left alone), rounded to whole units.
        /// </summary>
        public ElementPlacement CreateResize(string text, int elementStart, double? width, double? height)
        {
            var result = new ElementPlacement();
            var document = XamlDocument.Parse(text);
            var node = FindDesignNode(document, elementStart);
            if (node == null || !document.IsWellFormed)
            {
                result.Message = "The element was not found in the document.";
                return result;
            }
            if (ReferenceEquals(node, document.Root))
            {
                result.Message = "The root element takes the size of what shows it: set d:DesignWidth / d:DesignHeight instead.";
                return result;
            }
            var action = new CodeAction { Title = "Resize " + node.Name };
            var parts = new List<string>();
            foreach (var (name, value) in new[] { ("Width", width), ("Height", height) })
            {
                if (value == null) continue;
                var existing = node.Element.FindAttribute(name);
                if (existing != null && existing.HasValue && existing.Value.TrimStart().StartsWith("{", StringComparison.Ordinal))
                {
                    result.Message = $"{name} of {node.Name} is bound ({existing.Value}): it is not overwritten.";
                    return result;
                }
                var rounded = Math.Max(0, Math.Round(value.Value));
                action.Edits.Add(SetAttributeEdit(text, node.Element, name, Number(rounded)));
                parts.Add(name + " " + Number(rounded));
            }
            if (action.Edits.Count == 0)
            {
                result.Message = "Nothing to change.";
                return result;
            }
            result.Action = action;
            result.NewElementOffset = elementStart; // attributes of the element itself: it stays where it is
            result.Message = $"{node.Name}: {string.Join(", ", parts)}";
            return result;
        }

        /// <summary>
        /// Moves an element by (<paramref name="dx"/>, <paramref name="dy"/>). In a Canvas that is Canvas.Left/Top; in a
        /// panel that orders its children it is put before or after <paramref name="targetStart"/> (the sibling, or an
        /// element inside a sibling, that it was dropped on); anywhere else its Margin is shifted.
        /// </summary>
        public ElementPlacement CreateMove(string text, int elementStart, double dx, double dy, int? targetStart = null, bool afterTarget = true)
        {
            var result = new ElementPlacement();
            var document = XamlDocument.Parse(text);
            var node = FindDesignNode(document, elementStart);
            var parent = node?.ParentElement;
            if (node == null || !document.IsWellFormed)
            {
                result.Message = "The element was not found in the document.";
                return result;
            }
            if (parent == null)
            {
                result.Message = "The root element cannot be moved.";
                return result;
            }
            dx = Math.Round(dx);
            dy = Math.Round(dy);
            MoveKind kind;
            lock (_analyzer)
            {
                kind = Is(parent, "Avalonia.Controls.Canvas") ? MoveKind.Canvas : OrderPanels.Any(p => Is(parent, p)) ? MoveKind.Reorder : MoveKind.Margin;
            }
            var action = new CodeAction { Title = "Move " + node.Name };
            result.NewElementOffset = elementStart;

            if (kind == MoveKind.Reorder)
            {
                // The sibling that was dropped on: the target itself or the child of the panel that contains it.
                XamlNode? sibling = null;
                if (targetStart != null)
                {
                    for (var n = document.Nodes.FirstOrDefault(x => x.Start == targetStart.Value) ?? document.FindNode(targetStart.Value); n != null; n = n.Parent)
                    {
                        if (ReferenceEquals(n.ParentElement, parent) && !n.IsPropertyElement && ReferenceEquals(n.Parent, node.Parent))
                        {
                            sibling = n;
                            break;
                        }
                    }
                }
                if (sibling == null || ReferenceEquals(sibling, node))
                {
                    result.Message = $"{parent.Name} lays its children out in order: drop {node.Name} onto another child of it to change its place.";
                    result.NewElementOffset = -1;
                    return result;
                }
                var siblings = node.Parent!.Children.Where(c => !c.IsPropertyElement).ToList();
                var from = siblings.IndexOf(node);
                var to = siblings.IndexOf(sibling);
                if ((afterTarget && from == to + 1) || (!afterTarget && from == to - 1))
                {
                    result.Message = $"{node.Name} is already there.";
                    result.NewElementOffset = -1;
                    return result;
                }
                var markup = text.Substring(node.Start, node.End - node.Start);
                var newline = NewLine(text);
                var indent = IndentOf(text, sibling.Start);
                var remove = RemoveNodeEdit(text, node);
                var insert = afterTarget
                    ? new TextEdit { Offset = sibling.End, Length = 0, Text = newline + indent + markup }
                    : new TextEdit { Offset = sibling.Start, Length = 0, Text = markup + newline + indent };
                action.Edits.Add(remove);
                action.Edits.Add(insert);
                var lead = afterTarget ? newline.Length + indent.Length : 0;
                result.NewElementOffset = insert.Offset + lead - (remove.Offset < insert.Offset ? remove.Length : 0);
                result.Action = action;
                result.Message = $"{node.Name} moved {(afterTarget ? "after" : "before")} {sibling.Name}";
                return result;
            }

            if (dx == 0 && dy == 0)
            {
                result.Message = "Not moved.";
                result.NewElementOffset = -1;
                return result;
            }

            if (kind == MoveKind.Canvas)
            {
                // Left/Top unless the element is positioned from the other side.
                var parts = new List<string>();
                foreach (var (near, far, delta) in new[] { ("Canvas.Left", "Canvas.Right", dx), ("Canvas.Top", "Canvas.Bottom", dy) })
                {
                    if (delta == 0) continue;
                    var nearAttribute = node.Element.FindAttribute(near);
                    var farAttribute = node.Element.FindAttribute(far);
                    var useFar = nearAttribute == null && farAttribute != null;
                    var attribute = useFar ? farAttribute : nearAttribute;
                    double current = 0;
                    if (attribute != null && !TryNumber(attribute.Value, out current))
                    {
                        result.Message = $"{attribute.Name} of {node.Name} is not a number ({attribute.Value}): it is not overwritten.";
                        result.NewElementOffset = -1;
                        return result;
                    }
                    var value = useFar ? current - delta : current + delta;
                    action.Edits.Add(SetAttributeEdit(text, node.Element, useFar ? far : near, Number(value)));
                    parts.Add((useFar ? far : near) + " " + Number(value));
                }
                result.Action = action;
                result.Message = $"{node.Name}: {string.Join(", ", parts)}";
                return result;
            }

            // Margin: left/top grow and right/bottom shrink by the same amount, which shifts the element whatever
            // its alignment (stretched, centred or at one side) without changing the space it is given.
            var margin = node.Element.FindAttribute("Margin");
            double l = 0, t = 0, r = 0, b = 0;
            if (margin != null && margin.HasValue)
            {
                var values = margin.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var numbers = new double[values.Length];
                var ok = values.Length == 1 || values.Length == 2 || values.Length == 4;
                for (var i = 0; ok && i < values.Length; i++) ok = TryNumber(values[i], out numbers[i]);
                if (!ok)
                {
                    result.Message = $"Margin of {node.Name} is not a plain value ({margin.Value}): it is not overwritten.";
                    result.NewElementOffset = -1;
                    return result;
                }
                if (numbers.Length == 1) l = t = r = b = numbers[0];
                else if (numbers.Length == 2) { l = r = numbers[0]; t = b = numbers[1]; }
                else { l = numbers[0]; t = numbers[1]; r = numbers[2]; b = numbers[3]; }
            }
            l += dx; r -= dx; t += dy; b -= dy;
            var written = l == t && t == r && r == b ? Number(l) : l == r && t == b ? Number(l) + "," + Number(t) : string.Join(",", new[] { l, t, r, b }.Select(Number));
            if (l == 0 && t == 0 && r == 0 && b == 0 && margin != null) action.Edits.Add(RemoveAttributeEdit(margin, text));
            else action.Edits.Add(SetAttributeEdit(text, node.Element, "Margin", written));
            result.Action = action;
            result.Message = $"{node.Name}: Margin {written}";
            return result;
        }
    }
}
