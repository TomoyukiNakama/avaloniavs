using System;
using System.Collections.Generic;
using System.Linq;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    /// <summary>Where a control dropped onto the preview goes.</summary>
    public sealed class ElementPlacement
    {
        /// <summary>The edits, or null when there is no place for it (see <see cref="Message"/>).</summary>
        public CodeAction? Action { get; set; }

        /// <summary>What was done ("Button added to StackPanel, after TextBlock") or why nothing could be done.</summary>
        public string Message { get; set; } = "";

        /// <summary>Offset of the new element in the text after the edits; -1 without an action.</summary>
        public int NewElementOffset { get; set; } = -1;
    }

    public sealed partial class XamlLanguageService
    {
        private XamlType? TypeOf(XamlNode node)
        {
            var (prefix, local) = XamlAnalyzer.SplitName(node.Name);
            if (local.IndexOf('.') >= 0) return null;
            return node.Namespaces.TryGetValue(prefix ?? "", out var ns) ? _metadata.FindType(ns, local) : null;
        }

        private bool Is(XamlNode node, string baseType)
        {
            var type = TypeOf(node);
            return type != null && _metadata.IsAssignableTo(type, baseType);
        }

        /// <summary>
        /// Places a new element of <paramref name="typeFullName"/> for a drop onto the element that starts at
        /// <paramref name="elementStart"/> (what the preview's hit test found under the mouse):
        /// into the nearest panel around it, right after the child of that panel that was hit; into the element
        /// itself when it is an empty panel or an empty content control / decorator.
        /// </summary>
        public ElementPlacement CreateElementPlacement(string text, int elementStart, string typeFullName)
        {
            var result = new ElementPlacement();
            var type = _metadata.FindType(typeFullName);
            if (type == null)
            {
                result.Message = $"The type {typeFullName} is not known (build the project).";
                return result;
            }
            var document = XamlDocument.Parse(text);
            var hit = document.Nodes.FirstOrDefault(n => n.Start == elementStart) ?? document.FindNode(elementStart);
            if (hit == null || document.Root == null || !document.IsWellFormed)
            {
                result.Message = "The document has to be well-formed to place a control.";
                return result;
            }

            XamlNode? container = null;
            XamlNode? after = null;
            var asContent = false;
            lock (_analyzer)
            {
                // The nearest panel, and which of its children the mouse was over.
                XamlNode? child = null;
                for (var n = hit; n != null; child = n, n = n.Parent)
                {
                    if (n.IsPropertyElement) continue; // <Border.Child>: keep going up, "child" becomes the property element
                    if (Is(n, "Avalonia.Controls.Panel"))
                    {
                        container = n;
                        // A property element of the panel (Grid.RowDefinitions) is not a child to put things after.
                        after = child != null && !child.IsPropertyElement ? child : null;
                        break;
                    }
                }
                if (container == null && hit.Children.Count == 0 && !hit.IsPropertyElement
                    && (Is(hit, "Avalonia.Controls.ContentControl") || Is(hit, "Avalonia.Controls.Decorator"))
                    && hit.Element.FindAttribute("Content") == null && hit.Element.FindAttribute("Child") == null
                    && (hit.EndTagStart < 0 || text.Substring(hit.Element.End, hit.EndTagStart - hit.Element.End).Trim().Length == 0))
                {
                    container = hit;
                    asContent = true;
                }
            }
            if (container == null)
            {
                result.Message = $"There is no panel around {hit.Name} to put {type.Name} in (and {hit.Name} already has content, or cannot have any).";
                return result;
            }

            var action = new CodeAction { Title = "Add " + type.Name };
            // The namespace prefix, declared on the root when it is not there yet.
            string? prefix = null;
            foreach (var pair in container.Namespaces)
            {
                if (!_metadata.GetClrNamespaces(pair.Value).Contains(type.Namespace)) continue;
                prefix = pair.Key;
                if (prefix.Length == 0) break;
            }
            var shift = 0;
            if (prefix == null)
            {
                prefix = MakePrefix(type.Namespace, container.Namespaces.Keys);
                var root = document.Root.Element;
                var insertAt = root.Attributes.Count > 0 ? AttributeEnd(root.Attributes[root.Attributes.Count - 1]) : root.NameEnd;
                var declaration = NewLineIndent(text, root) + "xmlns:" + prefix + "=\"using:" + type.Namespace + "\"";
                action.Edits.Add(new TextEdit { Offset = insertAt, Length = 0, Text = declaration });
                shift = declaration.Length;
            }
            var markup = "<" + (prefix.Length == 0 ? "" : prefix + ":") + type.Name + " />";
            var newline = NewLine(text);
            var containerIndent = IndentOf(text, container.Start);
            var childIndent = container.Children.Count > 0 ? IndentOf(text, container.Children[0].Start) : containerIndent + IndentUnit(document);

            if (after != null)
            {
                // Right after the child that was hit.
                action.Edits.Add(new TextEdit { Offset = after.End, Length = 0, Text = newline + IndentOf(text, after.Start) + markup });
                result.NewElementOffset = after.End + shift + newline.Length + IndentOf(text, after.Start).Length;
                result.Message = $"{type.Name} added to {container.Name}, after {after.Name}";
            }
            else if (container.EndTagStart < 0)
            {
                // <StackPanel /> becomes <StackPanel> ... </StackPanel>.
                var close = container.End - 2;
                while (close > container.Start && char.IsWhiteSpace(text[close - 1])) close--;
                var replacement = ">" + newline + childIndent + markup + newline + containerIndent + "</" + container.Name + ">";
                action.Edits.Add(new TextEdit { Offset = close, Length = container.End - close, Text = replacement });
                result.NewElementOffset = close + shift + 1 + newline.Length + childIndent.Length;
                result.Message = $"{type.Name} added to {container.Name}";
            }
            else
            {
                // As the last child: before the end tag, on its own line.
                var lineStart = container.EndTagStart;
                while (lineStart > 0 && (text[lineStart - 1] == ' ' || text[lineStart - 1] == '\t')) lineStart--;
                var endTagOnItsOwnLine = lineStart == 0 || text[lineStart - 1] == '\n';
                if (endTagOnItsOwnLine)
                {
                    action.Edits.Add(new TextEdit { Offset = lineStart, Length = 0, Text = childIndent + markup + newline });
                    result.NewElementOffset = lineStart + shift + childIndent.Length;
                }
                else
                {
                    // <Border></Border> on one line.
                    var contentStart = container.Element.End;
                    action.Edits.Add(new TextEdit
                    {
                        Offset = contentStart, Length = container.EndTagStart - contentStart,
                        Text = newline + childIndent + markup + newline + containerIndent,
                    });
                    result.NewElementOffset = contentStart + shift + newline.Length + childIndent.Length;
                }
                result.Message = asContent ? $"{type.Name} added as the content of {container.Name}" : $"{type.Name} added to {container.Name}";
            }
            result.Action = action;
            return result;
        }
    }
}
