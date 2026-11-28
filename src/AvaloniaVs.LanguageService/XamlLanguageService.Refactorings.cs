using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    public sealed partial class XamlLanguageService
    {
        /// <summary>Properties that describe one particular element: sharing them through a style makes no sense.</summary>
        private static readonly HashSet<string> NotShareable = new HashSet<string>(StringComparer.Ordinal)
        {
            "Name", "Classes", "Content", "Text", "Header", "Tag", "Command", "CommandParameter", "DataContext", "ItemsSource",
            "Source", "SelectedItem", "SelectedIndex", "Value", "IsChecked", "Watermark", "ToolTip",
        };

        /// <summary>
        /// Fixes of the diagnostics that touch the range, followed by the refactorings available at its start.
        /// </summary>
        public List<CodeAction> GetCodeActions(string text, int start, int length)
        {
            var actions = new List<CodeAction>();
            foreach (var diagnostic in GetDiagnostics(text))
            {
                if (diagnostic.Start <= start + length && start <= diagnostic.Start + diagnostic.Length) actions.AddRange(diagnostic.Fixes);
            }
            if (!_metadata.Types.Any()) return actions;

            var document = XamlDocument.Parse(text);
            if (!document.IsWellFormed) return actions; // moving markup around needs balanced tags
            // Refactorings are offered on a start tag, not anywhere inside an element's content. Editors ask either
            // for the caret position or for a range (often the whole line): take the tag the position is in, else the
            // first tag that starts inside the range.
            var node = document.FindNode(start);
            if (node == null || start > node.Element.End)
                node = document.Nodes.FirstOrDefault(n => n.Start >= start && n.Start <= start + length);
            if (node == null) return actions;
            lock (_analyzer)
            {
                AddExtractStyle(document, node, actions);
                AddLiftDataTemplate(document, node, actions);
                AddMoveStyleToRoot(document, node, actions);
            }
            return actions;
        }

        private static string NewLine(string text) => text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";

        private static string IndentOf(string text, int offset) => LineIndent(text, offset);

        /// <summary>One indentation level as the document uses it (tab or spaces), guessed from a child of the root.</summary>
        private static string IndentUnit(XamlDocument document)
        {
            var root = document.Root;
            if (root != null && root.Children.Count > 0)
            {
                var parentIndent = IndentOf(document.Text, root.Start);
                var childIndent = IndentOf(document.Text, root.Children[0].Start);
                if (childIndent.Length > parentIndent.Length && childIndent.StartsWith(parentIndent, StringComparison.Ordinal))
                    return childIndent.Substring(parentIndent.Length);
            }
            return "  ";
        }

        /// <summary>Removes a whole element including its line (leading indentation and the line break before it).</summary>
        private static TextEdit RemoveNodeEdit(string text, XamlNode node)
        {
            var start = node.Start;
            while (start > 0 && (text[start - 1] == ' ' || text[start - 1] == '\t')) start--;
            if (start > 0 && text[start - 1] == '\n')
            {
                start--;
                if (start > 0 && text[start - 1] == '\r') start--;
            }
            return new TextEdit { Offset = start, Length = node.End - start, Text = "" };
        }

        /// <summary>The element's markup, re-indented so that its first line starts at <paramref name="indent"/>.</summary>
        private static string Reindent(string text, XamlNode node, string indent, string newline)
        {
            var original = IndentOf(text, node.Start);
            var lines = text.Substring(node.Start, node.End - node.Start).Replace("\r\n", "\n").Split('\n');
            var sb = new StringBuilder();
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (i > 0)
                {
                    sb.Append(newline);
                    if (line.StartsWith(original, StringComparison.Ordinal)) line = line.Substring(original.Length);
                    else line = line.TrimStart(' ', '\t');
                }
                sb.Append(indent).Append(line);
            }
            return sb.ToString();
        }

        /// <summary>
        /// The edit that puts <paramref name="content"/> (already indented for <paramref name="childIndent"/>) into the
        /// <c>Owner.Property</c> element of <paramref name="owner"/>, creating that element when it doesn't exist.
        /// </summary>
        private static TextEdit? InsertIntoPropertyElement(XamlDocument document, XamlNode owner, string property, Func<string, string> content)
        {
            var text = document.Text;
            var newline = NewLine(text);
            var unit = IndentUnit(document);
            var ownerIndent = IndentOf(text, owner.Start);
            var existing = owner.Children.FirstOrDefault(c => c.Name == owner.Name + "." + property);
            if (existing != null)
            {
                if (existing.EndTagStart < 0) return null;
                // Before the end tag's line.
                var at = existing.EndTagStart;
                while (at > 0 && (text[at - 1] == ' ' || text[at - 1] == '\t')) at--;
                var body = content(ownerIndent + unit + unit);
                return at > 0 && text[at - 1] == '\n'
                    ? new TextEdit { Offset = at, Length = 0, Text = body + newline }
                    : new TextEdit { Offset = existing.EndTagStart, Length = 0, Text = newline + body + newline + ownerIndent + unit };
            }
            if (owner.Element.SelfClosing || owner.Element.CloseIndex < 0) return null;
            var block = newline + ownerIndent + unit + "<" + owner.Name + "." + property + ">" + newline
                        + content(ownerIndent + unit + unit) + newline
                        + ownerIndent + unit + "</" + owner.Name + "." + property + ">";
            return new TextEdit { Offset = owner.Element.End, Length = 0, Text = block };
        }

        // ------------------------------------------------------------------ extract shared properties into a style

        private void AddExtractStyle(XamlDocument document, XamlNode node, List<CodeAction> actions)
        {
            if (node.IsPropertyElement) return;
            var scope = node.ParentElement;
            if (scope == null || scope.Element.SelfClosing) return;
            var type = _analyzer.ResolveElementType(node.CreateContext(), node.Element);
            if (type == null || !_metadata.IsAssignableTo(type, "Avalonia.StyledElement")) return;

            // Every element of this type below the parent: the style will reach all of them.
            var group = scope.Descendants().Where(n => n.Name == node.Name).ToList();
            if (group.Count < 2) return;
            // Elements inside templates are styled from a different scope.
            if (group.Any(n => Ancestors(n, scope).Any(a => XamlAnalyzer.LocalName(a.Element).EndsWith("Template", StringComparison.Ordinal)))) return;

            var shared = new List<XamlAttribute>();
            foreach (var attribute in node.Element.Attributes)
            {
                if (!attribute.HasValue || attribute.Name.IndexOf(':') >= 0 || attribute.Name.IndexOf('.') >= 0 || NotShareable.Contains(attribute.Name)) continue;
                var property = _metadata.FindProperty(type, attribute.Name);
                if (property == null || !property.HasSetter) continue;
                if (group.All(n => n.Element.GetValue(attribute.Name) == attribute.Value)) shared.Add(attribute);
            }
            if (shared.Count == 0) return;

            var text = document.Text;
            var newline = NewLine(text);
            var unit = IndentUnit(document);
            var selector = node.Name.Replace(':', '|');
            var action = new CodeAction
            {
                IsRefactoring = true,
                Title = $"Extract {(shared.Count == 1 ? shared[0].Name : shared.Count + " shared properties")} of {group.Count} {node.Name} elements into a style",
            };
            var insert = InsertIntoPropertyElement(document, scope, "Styles", indent =>
            {
                var sb = new StringBuilder();
                sb.Append(indent).Append("<Style Selector=\"").Append(selector).Append("\">").Append(newline);
                foreach (var attribute in shared)
                    sb.Append(indent).Append(unit).Append("<Setter Property=\"").Append(attribute.Name).Append("\" Value=\"").Append(attribute.Value).Append("\" />").Append(newline);
                sb.Append(indent).Append("</Style>");
                return sb.ToString();
            });
            if (insert == null) return;
            action.Edits.Add(insert);
            foreach (var member in group)
            {
                foreach (var attribute in shared)
                    action.Edits.Add(RemoveAttributeEdit(member.Element.FindAttribute(attribute.Name)!, text));
            }
            actions.Add(action);
        }

        private static IEnumerable<XamlNode> Ancestors(XamlNode node, XamlNode stopAt)
        {
            for (var n = node.Parent; n != null && !ReferenceEquals(n, stopAt); n = n.Parent) yield return n;
        }

        // ------------------------------------------------------------------ lift an inline data template into resources

        private void AddLiftDataTemplate(XamlDocument document, XamlNode node, List<CodeAction> actions)
        {
            var root = document.Root;
            if (root == null || !XamlAnalyzer.LocalName(node.Element).EndsWith("DataTemplate", StringComparison.Ordinal)) return;
            var holder = node.Parent; // <ListBox.ItemTemplate>
            var owner = holder?.Parent;
            if (holder == null || owner == null || !holder.IsPropertyElement || holder.Children.Count != 1 || holder.EndTagStart < 0) return;
            if (ReferenceEquals(owner, root) || owner.Element.CloseIndex < 0) return;
            var property = holder.Name.Substring(holder.Name.LastIndexOf('.') + 1);
            if (owner.Element.FindAttribute(property) != null) return;
            var xPrefix = node.Namespaces.FirstOrDefault(p => p.Value == XamlMetadata.XamlNamespace).Key;
            if (xPrefix == null || node.Element.Attributes.Any(a => a.Name == xPrefix + ":Key")) return;

            var text = document.Text;
            var newline = NewLine(text);
            var keys = new HashSet<string>(document.Nodes.SelectMany(n => n.Element.Attributes).Where(a => a.Name.EndsWith(":Key", StringComparison.Ordinal)).Select(a => a.Value));
            var stem = XamlAnalyzer.LocalName(owner.Element) + property;
            var key = stem;
            for (var i = 2; keys.Contains(key); i++) key = stem + i;

            var action = new CodeAction { IsRefactoring = true, Title = $"Move the {property} to the resources as '{key}'" };
            var insert = InsertIntoPropertyElement(document, root, "Resources", indent =>
            {
                var template = Reindent(text, node, indent, newline);
                // x:Key right after the element name.
                var nameEnd = indent.Length + 1 + node.Name.Length;
                return template.Insert(nameEnd, " " + xPrefix + ":Key=\"" + key + "\"");
            });
            if (insert == null) return;
            action.Edits.Add(insert);
            action.Edits.Add(RemoveNodeEdit(text, holder));
            action.Edits.Add(new TextEdit { Offset = AttributesEnd(text, owner.Element), Length = 0, Text = " " + property + "=\"{StaticResource " + key + "}\"" });
            actions.Add(action);
        }

        /// <summary>Where a new attribute goes: after the last one (or the name), before "&gt;" / "/&gt;".</summary>
        private static int AttributesEnd(string text, XamlElement element) =>
            element.Attributes.Count > 0 ? AttributeEnd(element.Attributes[element.Attributes.Count - 1]) : element.NameEnd;

        // ------------------------------------------------------------------ move a style to the root

        private void AddMoveStyleToRoot(XamlDocument document, XamlNode node, List<CodeAction> actions)
        {
            var root = document.Root;
            if (root == null || XamlAnalyzer.LocalName(node.Element) != "Style") return;
            var holder = node.Parent; // <StackPanel.Styles>
            var owner = holder?.Parent;
            if (holder == null || owner == null || !holder.Name.EndsWith(".Styles", StringComparison.Ordinal) || ReferenceEquals(owner, root)) return;
            // A style nested in another style ("^" selectors) only makes sense where it is.
            if ((node.Element.GetValue("Selector") ?? "").IndexOf('^') >= 0) return;

            var text = document.Text;
            var newline = NewLine(text);
            var action = new CodeAction { IsRefactoring = true, Title = $"Move the style to {root.Name}.Styles (it then applies to the whole document)" };
            var insert = InsertIntoPropertyElement(document, root, "Styles", indent => Reindent(text, node, indent, newline));
            if (insert == null) return;
            action.Edits.Add(insert);
            action.Edits.Add(RemoveNodeEdit(text, holder.Children.Count == 1 ? holder : node));
            actions.Add(action);
        }
    }
}
