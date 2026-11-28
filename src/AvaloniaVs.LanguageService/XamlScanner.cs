using System;
using System.Collections.Generic;

namespace AvaloniaVs.LanguageService
{
    public enum XamlContextKind
    {
        /// <summary>Comment, processing instruction, or somewhere nothing can be completed.</summary>
        None,
        /// <summary>Between tags.</summary>
        Text,
        /// <summary>After '&lt;': an element (or property element) name.</summary>
        ElementName,
        /// <summary>After "&lt;/".</summary>
        ClosingElementName,
        AttributeName,
        AttributeValue,
    }

    public sealed class XamlAttribute
    {
        public string Name = "";
        public string Value = "";
        public int NameStart;
        public int NameEnd;
        public bool HasValue;

        /// <summary>Offset of the first value character (after the opening quote).</summary>
        public int ValueStart;

        /// <summary>Offset of the closing quote (or where the unterminated value ends).</summary>
        public int ValueEnd;
    }

    public sealed class XamlElement
    {
        /// <summary>Offset of the '&lt;'.</summary>
        public int Start;
        public string Name = "";
        public int NameEnd;
        public List<XamlAttribute> Attributes = new List<XamlAttribute>();

        /// <summary>Offset of the '&gt;' (or of the '/' of "/&gt;"); -1 while the tag is not closed.</summary>
        public int CloseIndex = -1;
        public bool SelfClosing;

        /// <summary>Offset after the tag (after '&gt;', or where parsing stopped).</summary>
        public int End;

        public XamlAttribute? FindAttribute(string name)
        {
            foreach (var a in Attributes)
            {
                if (a.Name == name) return a;
            }
            return null;
        }

        public string? GetValue(string name) => FindAttribute(name)?.Value;
    }

    /// <summary>Where a text offset is inside a XAML document, and what surrounds it.</summary>
    public sealed class XamlContext
    {
        public XamlContextKind Kind;

        /// <summary>Open elements around the offset, outermost first. Doesn't include <see cref="Element"/>.</summary>
        public List<XamlElement> Ancestors = new List<XamlElement>();

        /// <summary>The start tag the offset is in (with all its attributes, also those after the offset).</summary>
        public XamlElement? Element;

        /// <summary>The attribute whose name or value the offset is in.</summary>
        public XamlAttribute? Attribute;

        /// <summary>Start of the name being typed, or of the attribute value.</summary>
        public int TokenStart;

        /// <summary>Text between <see cref="TokenStart"/> and the offset.</summary>
        public string Prefix = "";

        /// <summary>XML namespace prefix → URI in scope ("" is the default namespace).</summary>
        public Dictionary<string, string> Namespaces = new Dictionary<string, string>(StringComparer.Ordinal);

        public XamlElement? Parent => Ancestors.Count > 0 ? Ancestors[Ancestors.Count - 1] : null;

        /// <summary>The document's root element (possibly the current one).</summary>
        public XamlElement? Root => Ancestors.Count > 0 ? Ancestors[0] : Element;
    }

    /// <summary>
    /// A forgiving XAML reader: it has to make sense of documents that are being typed, so it never throws and
    /// recovers at the next '&lt;'.
    /// </summary>
    public static class XamlScanner
    {
        public static XamlContext GetContext(string text, int offset)
        {
            offset = Math.Max(0, Math.Min(offset, text.Length));
            var context = new XamlContext { Kind = XamlContextKind.Text, TokenStart = offset };
            var stack = context.Ancestors;
            var i = 0;
            while (i < offset)
            {
                var lt = text.IndexOf('<', i);
                if (lt < 0 || lt >= offset) break;

                if (StartsWith(text, lt, "<!--"))
                {
                    var end = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    if (end < 0 || end + 3 > offset) return Finish(context, XamlContextKind.None);
                    i = end + 3;
                    continue;
                }
                if (StartsWith(text, lt, "<![CDATA["))
                {
                    var end = text.IndexOf("]]>", lt + 9, StringComparison.Ordinal);
                    if (end < 0 || end + 3 > offset) return Finish(context, XamlContextKind.None);
                    i = end + 3;
                    continue;
                }
                if (StartsWith(text, lt, "<?") || StartsWith(text, lt, "<!"))
                {
                    var end = text.IndexOf('>', lt);
                    if (end < 0 || end + 1 > offset) return Finish(context, XamlContextKind.None);
                    i = end + 1;
                    continue;
                }
                if (StartsWith(text, lt, "</"))
                {
                    var nameStart = lt + 2;
                    var nameEnd = nameStart;
                    while (nameEnd < text.Length && IsNameChar(text[nameEnd])) nameEnd++;
                    if (offset < nameStart) return Finish(context, XamlContextKind.None); // between '<' and '/'
                    if (offset <= nameEnd)
                    {
                        context.Kind = XamlContextKind.ClosingElementName;
                        context.TokenStart = nameStart;
                        context.Prefix = text.Substring(nameStart, offset - nameStart);
                        return Finish(context, context.Kind);
                    }
                    var gt = text.IndexOf('>', nameEnd);
                    var nextLt = text.IndexOf('<', nameEnd);
                    if (gt < 0 || (nextLt >= 0 && nextLt < gt)) gt = -1;
                    if (gt < 0 || gt >= offset)
                    {
                        if (gt < 0 && nextLt >= 0 && nextLt < offset)
                        {
                            Pop(stack, text.Substring(nameStart, nameEnd - nameStart));
                            i = nextLt;
                            continue;
                        }
                        return Finish(context, XamlContextKind.None);
                    }
                    Pop(stack, text.Substring(nameStart, nameEnd - nameStart));
                    i = gt + 1;
                    continue;
                }

                var element = ParseTag(text, lt);
                var inside = element.CloseIndex < 0 ? offset <= element.End : offset <= element.CloseIndex;
                if (inside)
                {
                    context.Element = element;
                    Locate(context, element, text, offset);
                    return Finish(context, context.Kind);
                }
                if (!element.SelfClosing) stack.Add(element);
                i = Math.Max(element.End, lt + 1);
            }
            return Finish(context, XamlContextKind.Text);
        }

        /// <summary>Parses every start tag of the document (for document-wide lookups such as names and keys).</summary>
        public static List<XamlElement> ParseElements(string text)
        {
            var result = new List<XamlElement>();
            var i = 0;
            while (i < text.Length)
            {
                var lt = text.IndexOf('<', i);
                if (lt < 0) break;
                if (StartsWith(text, lt, "<!--"))
                {
                    var end = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    if (end < 0) break;
                    i = end + 3;
                    continue;
                }
                if (lt + 1 >= text.Length || !IsNameStart(text[lt + 1]))
                {
                    i = lt + 1;
                    continue;
                }
                var element = ParseTag(text, lt);
                result.Add(element);
                i = Math.Max(element.End, lt + 1);
            }
            return result;
        }

        private static XamlContext Finish(XamlContext context, XamlContextKind kind)
        {
            context.Kind = kind;
            foreach (var element in context.Ancestors) AddNamespaces(context.Namespaces, element);
            if (context.Element != null) AddNamespaces(context.Namespaces, context.Element);
            return context;
        }

        private static void AddNamespaces(Dictionary<string, string> namespaces, XamlElement element)
        {
            foreach (var attribute in element.Attributes)
            {
                if (attribute.Name == "xmlns") namespaces[""] = attribute.Value;
                else if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal)) namespaces[attribute.Name.Substring(6)] = attribute.Value;
            }
        }

        private static void Pop(List<XamlElement> stack, string name)
        {
            // Close the nearest matching element; a stray end tag closes nothing.
            for (var i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i].Name != name) continue;
                stack.RemoveRange(i, stack.Count - i);
                return;
            }
        }

        private static void Locate(XamlContext context, XamlElement element, string text, int offset)
        {
            if (offset <= element.NameEnd)
            {
                context.Kind = XamlContextKind.ElementName;
                context.TokenStart = element.Start + 1;
                context.Prefix = text.Substring(context.TokenStart, offset - context.TokenStart);
                return;
            }
            foreach (var attribute in element.Attributes)
            {
                if (offset >= attribute.NameStart && offset <= attribute.NameEnd)
                {
                    context.Kind = XamlContextKind.AttributeName;
                    context.Attribute = attribute;
                    context.TokenStart = attribute.NameStart;
                    context.Prefix = text.Substring(attribute.NameStart, offset - attribute.NameStart);
                    return;
                }
                if (attribute.HasValue && offset >= attribute.ValueStart && offset <= attribute.ValueEnd)
                {
                    context.Kind = XamlContextKind.AttributeValue;
                    context.Attribute = attribute;
                    context.TokenStart = attribute.ValueStart;
                    context.Prefix = text.Substring(attribute.ValueStart, offset - attribute.ValueStart);
                    return;
                }
                if (offset > attribute.NameEnd && offset < (attribute.HasValue ? attribute.ValueStart : attribute.NameEnd))
                {
                    context.Kind = XamlContextKind.None; // around the '='
                    return;
                }
            }
            // Whitespace between attributes: a new attribute name starts here.
            if (offset > 0 && !char.IsWhiteSpace(text[offset - 1]) && text[offset - 1] != '"' && text[offset - 1] != '\'')
            {
                context.Kind = XamlContextKind.None;
                return;
            }
            context.Kind = XamlContextKind.AttributeName;
            context.TokenStart = offset;
            context.Prefix = "";
        }

        internal static XamlElement ParseTag(string text, int lt)
        {
            var element = new XamlElement { Start = lt };
            var i = lt + 1;
            while (i < text.Length && IsNameChar(text[i])) i++;
            element.Name = text.Substring(lt + 1, i - lt - 1);
            element.NameEnd = i;

            while (true)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i >= text.Length || text[i] == '<')
                {
                    element.End = i;
                    return element;
                }
                if (text[i] == '>')
                {
                    element.CloseIndex = i;
                    element.End = i + 1;
                    return element;
                }
                if (text[i] == '/')
                {
                    if (i + 1 < text.Length && text[i + 1] == '>')
                    {
                        element.CloseIndex = i;
                        element.SelfClosing = true;
                        element.End = i + 2;
                        return element;
                    }
                    i++;
                    continue;
                }
                if (!IsNameChar(text[i]))
                {
                    i++; // stray character
                    continue;
                }

                var attribute = new XamlAttribute { NameStart = i };
                while (i < text.Length && IsNameChar(text[i])) i++;
                attribute.NameEnd = i;
                attribute.Name = text.Substring(attribute.NameStart, i - attribute.NameStart);
                element.Attributes.Add(attribute);

                var j = i;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j >= text.Length || text[j] != '=') continue;
                j++;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j >= text.Length || (text[j] != '"' && text[j] != '\''))
                {
                    i = j;
                    continue;
                }
                var quote = text[j];
                attribute.HasValue = true;
                attribute.ValueStart = j + 1;
                var end = j + 1;
                while (end < text.Length && text[end] != quote && text[end] != '<') end++;
                if (end < text.Length && text[end] == quote)
                {
                    attribute.ValueEnd = end;
                    attribute.Value = text.Substring(attribute.ValueStart, end - attribute.ValueStart);
                    i = end + 1;
                    continue;
                }
                // Unterminated value (being typed): it ends with its line, and so does the tag.
                var lineEnd = text.IndexOfAny(new[] { '\r', '\n' }, attribute.ValueStart);
                if (lineEnd < 0 || lineEnd > end) lineEnd = end;
                attribute.ValueEnd = lineEnd;
                attribute.Value = text.Substring(attribute.ValueStart, lineEnd - attribute.ValueStart);
                element.End = lineEnd;
                return element;
            }
        }

        private static bool StartsWith(string text, int index, string value) =>
            string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

        internal static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';

        internal static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == ':' || c == '.' || c == '-';
    }
}
