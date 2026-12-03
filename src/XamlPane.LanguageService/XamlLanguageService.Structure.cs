using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using XamlPane.LanguageService.Metadata;

namespace XamlPane.LanguageService
{
    /// <summary>An element in the document outline (LSP: a document symbol).</summary>
    public sealed class OutlineNode
    {
        /// <summary>Element name as written, e.g. "Button" or "local:Badge".</summary>
        public string Name { get; set; } = "";

        /// <summary>What tells it apart from its siblings: x:Name, x:Key, a selector, a setter's property... or "".</summary>
        public string Detail { get; set; } = "";
        public int Start { get; set; }
        public int End { get; set; }

        /// <summary>Offset of the element name (where navigation puts the caret).</summary>
        public int NameStart { get; set; }
        public bool IsPropertyElement { get; set; }
        public List<OutlineNode> Children { get; } = new List<OutlineNode>();

        public string Label => Detail.Length == 0 ? Name : Name + "  " + Detail;
    }

    /// <summary>A control that can be inserted from the toolbox.</summary>
    public sealed class ToolboxItem
    {
        public string Name { get; set; } = "";
        public string FullName { get; set; } = "";

        /// <summary>Group shown in the toolbox: "Project" for the user's own controls, else the namespace.</summary>
        public string Category { get; set; } = "";
        public string? DocumentationId { get; set; }
    }

    /// <summary>A style of the document that selects an element.</summary>
    public sealed class StyleMatch
    {
        public string Selector { get; set; } = "";

        /// <summary>Offset of the &lt;Style&gt; element.</summary>
        public int StyleStart { get; set; }

        /// <summary>"Property = Value" of each setter.</summary>
        public List<string> Setters { get; } = new List<string>();
    }

    public sealed class ElementStyles
    {
        /// <summary>Offset of the element's '&lt;'.</summary>
        public int ElementStart { get; set; }

        /// <summary>Offset right after the element name (where an indicator can be shown).</summary>
        public int NameEnd { get; set; }
        public List<StyleMatch> Styles { get; } = new List<StyleMatch>();
    }

    public sealed partial class XamlLanguageService
    {
        // ------------------------------------------------------------------ outline and breadcrumb

        /// <summary>The element tree of the document; null when it has no root element.</summary>
        public static OutlineNode? GetOutline(string text)
        {
            var document = XamlDocument.Parse(text);
            return document.Root == null ? null : ToOutline(document.Root);
        }

        private static OutlineNode ToOutline(XamlNode node)
        {
            var element = node.Element;
            var outline = new OutlineNode
            {
                Name = element.Name,
                Detail = Describe(element),
                Start = node.Start,
                End = node.End,
                NameStart = node.Start + 1,
                IsPropertyElement = node.IsPropertyElement,
            };
            foreach (var child in node.Children)
            {
                if (child.Element.Name.Length > 0) outline.Children.Add(ToOutline(child));
            }
            return outline;
        }

        private static string Describe(XamlElement element)
        {
            string? Value(Func<XamlAttribute, bool> match) => element.Attributes.FirstOrDefault(a => a.HasValue && a.Value.Length > 0 && match(a))?.Value;

            var name = Value(a => a.Name == "Name" || a.Name.EndsWith(":Name", StringComparison.Ordinal));
            if (name != null) return "\"" + name + "\"";
            var key = Value(a => a.Name.EndsWith(":Key", StringComparison.Ordinal));
            if (key != null) return "[" + key + "]";
            var local = XamlAnalyzer.LocalName(element);
            if (local == "Style") return Value(a => a.Name == "Selector") ?? "";
            if (local == "Setter") return Value(a => a.Name == "Property") ?? "";
            if (local.EndsWith("Template", StringComparison.Ordinal) || local == "ControlTheme")
                return Value(a => a.Name == "TargetType" || a.Name.EndsWith("DataType", StringComparison.Ordinal)) ?? "";
            var text = Value(a => a.Name == "Text" || a.Name == "Content" || a.Name == "Header" || a.Name == "Title");
            if (text != null && !text.StartsWith("{", StringComparison.Ordinal)) return text.Length > 30 ? text.Substring(0, 30) + "…" : text;
            return "";
        }

        /// <summary>The elements around <paramref name="offset"/>, outermost first (without their children).</summary>
        public static List<OutlineNode> GetBreadcrumb(string text, int offset)
        {
            var document = XamlDocument.Parse(text);
            var path = new List<OutlineNode>();
            for (var node = document.FindNode(offset); node != null; node = node.Parent)
            {
                if (node.Element.Name.Length == 0) continue;
                path.Insert(0, new OutlineNode
                {
                    Name = node.Element.Name,
                    Detail = Describe(node.Element),
                    Start = node.Start,
                    End = node.End,
                    NameStart = node.Start + 1,
                    IsPropertyElement = node.IsPropertyElement,
                });
            }
            return path;
        }

        // ------------------------------------------------------------------ toolbox

        /// <summary>Every control the project can put into markup: those of the Avalonia framework and the user's own.</summary>
        public List<ToolboxItem> GetToolboxItems()
        {
            var items = new List<ToolboxItem>();
            foreach (var type in _metadata.Types)
            {
                if (!IsInstantiable(type) || !_metadata.IsAssignableTo(type, "Avalonia.Controls.Control")) continue;
                if (_metadata.IsAssignableTo(type, "Avalonia.Controls.TopLevel")) continue; // windows aren't child elements
                items.Add(new ToolboxItem
                {
                    Name = type.Name,
                    FullName = type.FullName,
                    Category = IsUserAssembly(type) ? "Project" : type.Namespace,
                    DocumentationId = "T:" + type.FullName,
                });
            }
            return items.OrderBy(i => i.Category == "Project" ? 0 : 1).ThenBy(i => i.Category, StringComparer.Ordinal).ThenBy(i => i.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// The edits that insert an element of <paramref name="typeFullName"/> at <paramref name="offset"/> (declaring
        /// its namespace when needed); null when the position is inside a tag or the type is unknown.
        /// <paramref name="caretOffset"/> is where the caret belongs afterwards, in the new text.
        /// </summary>
        public CodeAction? CreateElementInsertion(string text, int offset, string typeFullName, out int caretOffset)
        {
            caretOffset = offset;
            var type = _metadata.FindType(typeFullName);
            var context = XamlScanner.GetContext(text, offset);
            if (type == null || context.Kind != XamlContextKind.Text || context.Root == null) return null;

            var action = new CodeAction { Title = "Insert " + type.Name };
            string? prefix = null;
            foreach (var pair in context.Namespaces)
            {
                if (!_metadata.GetClrNamespaces(pair.Value).Contains(type.Namespace)) continue;
                prefix = pair.Key;
                if (prefix.Length == 0) break; // the default namespace is the nicest way to write it
            }
            var shift = 0;
            if (prefix == null)
            {
                prefix = MakePrefix(type.Namespace, context.Namespaces.Keys);
                var root = context.Root;
                var insertAt = root.Attributes.Count > 0 ? AttributeEnd(root.Attributes[root.Attributes.Count - 1]) : root.NameEnd;
                var declaration = NewLineIndent(text, root) + "xmlns:" + prefix + "=\"using:" + type.Namespace + "\"";
                action.Edits.Add(new TextEdit { Offset = insertAt, Length = 0, Text = declaration });
                if (insertAt <= offset) shift = declaration.Length;
            }
            var markup = "<" + (prefix.Length == 0 ? "" : prefix + ":") + type.Name + " />";
            action.Edits.Add(new TextEdit { Offset = offset, Length = 0, Text = markup });
            caretOffset = offset + shift + markup.Length - 3; // before " />": ready for attributes
            return action;
        }

        // ------------------------------------------------------------------ styles that select an element

        private static readonly Regex CompoundPattern = new Regex(
            @"^(?::is\((?<is>[\w|]+)\)|(?<type>[A-Za-z_][\w|]*))?(?<rest>(?:[.#:][\w-]+(?:\([^)]*\))?)*)$", RegexOptions.Compiled);

        /// <summary>
        /// For each element, the styles of this document whose selector can select it. Pseudo-classes (:pointerover)
        /// describe a state, so such a style counts; styles for template parts (/template/) don't.
        /// </summary>
        public List<ElementStyles> GetStyleMatches(string text)
        {
            var result = new Dictionary<int, ElementStyles>();
            var document = XamlDocument.Parse(text);
            lock (_analyzer)
            {
                foreach (var style in document.Nodes)
                {
                    if (XamlAnalyzer.LocalName(style.Element) != "Style" || style.Parent == null) continue;
                    var holder = style.Parent;
                    if (!holder.Name.EndsWith(".Styles", StringComparison.Ordinal) || holder.Parent == null) continue;
                    var selector = style.Element.GetValue("Selector");
                    if (string.IsNullOrWhiteSpace(selector) || selector!.IndexOf("/template/", StringComparison.Ordinal) >= 0 || selector.IndexOf('^') >= 0) continue;

                    var compounds = selector.Split(',').Select(s => ParseCompound(style, s)).Where(c => c != null).Select(c => c!).ToList();
                    if (compounds.Count == 0) continue;
                    var match = new StyleMatch { Selector = selector.Trim(), StyleStart = style.Start };
                    foreach (var setter in style.Children.Where(c => XamlAnalyzer.LocalName(c.Element) == "Setter"))
                    {
                        var property = setter.Element.GetValue("Property");
                        if (property != null) match.Setters.Add(property + " = " + (setter.Element.GetValue("Value") ?? "…"));
                    }

                    var scope = holder.Parent;
                    foreach (var node in new[] { scope }.Concat(scope.Descendants()))
                    {
                        if (node.IsPropertyElement || (node.Start >= holder.Start && node.End <= holder.End)) continue;
                        if (!compounds.Any(c => Selects(c, node))) continue;
                        if (!result.TryGetValue(node.Start, out var entry))
                            result[node.Start] = entry = new ElementStyles { ElementStart = node.Start, NameEnd = node.Element.NameEnd };
                        entry.Styles.Add(match);
                    }
                }
            }
            return result.Values.OrderBy(e => e.ElementStart).ToList();
        }

        private sealed class Compound
        {
            public string? TypeName;      // as written: "Button", "local|Badge"
            public XamlType? Type;
            public bool IncludeDerived;   // :is(Type)
            public List<string> Classes = new List<string>();
            public string? Name;
        }

        /// <summary>The last compound of a selector ("StackPanel > Button.big:pressed" → Button.big:pressed).</summary>
        private Compound? ParseCompound(XamlNode style, string selector)
        {
            var s = selector.Trim();
            var separator = s.LastIndexOfAny(new[] { ' ', '>' });
            if (separator >= 0) s = s.Substring(separator + 1);
            var match = CompoundPattern.Match(s);
            if (!match.Success || s.Length == 0) return null;

            var compound = new Compound();
            if (match.Groups["is"].Success)
            {
                compound.TypeName = match.Groups["is"].Value;
                compound.IncludeDerived = true;
            }
            else if (match.Groups["type"].Success) compound.TypeName = match.Groups["type"].Value;
            if (compound.TypeName != null) compound.Type = _analyzer.ResolveSelectorType(style.CreateContext(), compound.TypeName);

            foreach (Match part in Regex.Matches(match.Groups["rest"].Value, @"([.#:])([\w-]+)(\([^)]*\))?"))
            {
                var value = part.Groups[2].Value;
                if (part.Groups[1].Value == ".") compound.Classes.Add(value);
                else if (part.Groups[1].Value == "#") compound.Name = value;
                else if (value == "not" || value.StartsWith("nth", StringComparison.Ordinal)) return null; // can't tell statically
            }
            return compound.TypeName == null && compound.Classes.Count == 0 && compound.Name == null ? null : compound;
        }

        private bool Selects(Compound compound, XamlNode node)
        {
            var element = node.Element;
            if (compound.TypeName != null)
            {
                var written = compound.TypeName.Replace('|', ':');
                if (element.Name != written)
                {
                    if (!compound.IncludeDerived || compound.Type == null) return false;
                    var type = _analyzer.ResolveElementType(node.CreateContext(), element);
                    if (!_metadata.IsAssignableTo(type, compound.Type.FullName)) return false;
                }
            }
            if (compound.Classes.Count > 0)
            {
                var classes = (element.GetValue("Classes") ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (compound.Classes.Any(c => !classes.Contains(c))) return false;
            }
            if (compound.Name != null)
            {
                var name = element.Attributes.FirstOrDefault(a => a.Name == "Name" || a.Name.EndsWith(":Name", StringComparison.Ordinal))?.Value;
                if (name != compound.Name) return false;
            }
            return true;
        }
    }
}
