using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    /// <summary>A named set of colours for the token kinds of a XAML document (see <see cref="XamlColorSchemes"/>).</summary>
    public enum XamlColorScheme
    {
        /// <summary>No colours of our own: the editor's theme decides.</summary>
        Editor,

        /// <summary>Elements, properties, attached properties, events and directives each in their own colour.</summary>
        Avalonia,

        /// <summary>The colours of Visual Studio's XAML editor.</summary>
        Classic,
    }

    /// <summary>The colours of the schemes, shared by every editor integration.</summary>
    public static class XamlColorSchemes
    {
        private static Dictionary<XamlTokenKind, string> Make(string delimiter, string element, string prefix, string property, string attached,
            string @event, string directive, string value, string comment, string extension, string parameter, string parameterValue) =>
            new Dictionary<XamlTokenKind, string>
            {
                [XamlTokenKind.Delimiter] = delimiter,
                [XamlTokenKind.Brace] = delimiter,
                [XamlTokenKind.Operator] = delimiter,
                [XamlTokenKind.ElementName] = element,
                [XamlTokenKind.Prefix] = prefix,
                [XamlTokenKind.PropertyName] = property,
                [XamlTokenKind.AttachedPropertyName] = attached,
                [XamlTokenKind.EventName] = @event,
                [XamlTokenKind.Directive] = directive,
                [XamlTokenKind.Value] = value,
                [XamlTokenKind.Comment] = comment,
                [XamlTokenKind.ExtensionName] = extension,
                [XamlTokenKind.ParameterName] = parameter,
                [XamlTokenKind.ParameterValue] = parameterValue,
            };

        private static readonly Dictionary<XamlTokenKind, string> AvaloniaDark = Make(
            "#8A8FA3", "#B39DFF", "#8F8FC0", "#7FD4FF", "#5EEAD4", "#FFCB6B", "#F78C6C", "#C3E88D", "#6A7A8C", "#FF9CAC", "#82AAFF", "#E6E6F0");

        private static readonly Dictionary<XamlTokenKind, string> AvaloniaLight = Make(
            "#7A7F8F", "#6A3FD0", "#7A6FA8", "#0B6FB8", "#0A7F78", "#A65E00", "#B5441D", "#2E7D32", "#7A8794", "#B0245C", "#2B5FB8", "#333340");

        // As Visual Studio's WPF XAML editor shows them (measured in VS 2026 dark and VS 2022 light).
        private static readonly Dictionary<XamlTokenKind, string> ClassicDark = Make(
            "#808080", "#E6E6E6", "#E6E6E6", "#92CAF4", "#92CAF4", "#92CAF4", "#92CAF4", "#569CD6", "#57A64A", "#BBA08C", "#D7BA7D", "#B1B1B1");

        private static readonly Dictionary<XamlTokenKind, string> ClassicLight = Make(
            "#0000FF", "#A31515", "#A31515", "#FF0000", "#FF0000", "#FF0000", "#FF0000", "#0000FF", "#008000", "#A31515", "#FF0000", "#0000FF");

        /// <summary>Token kind → "#RRGGBB" for a scheme on a dark or light background; empty for <see cref="XamlColorScheme.Editor"/>.</summary>
        public static IReadOnlyDictionary<XamlTokenKind, string> Get(XamlColorScheme scheme, bool dark)
        {
            switch (scheme)
            {
                case XamlColorScheme.Avalonia: return dark ? AvaloniaDark : AvaloniaLight;
                case XamlColorScheme.Classic: return dark ? ClassicDark : ClassicLight;
                default: return new Dictionary<XamlTokenKind, string>();
            }
        }

        public static XamlColorScheme Parse(string? name) =>
            Enum.TryParse<XamlColorScheme>(name, true, out var scheme) ? scheme : XamlColorScheme.Editor;
    }

    public sealed partial class XamlLanguageService
    {
        private static readonly Regex NamespaceDeclaration = new Regex(@"\bxmlns(?::([\w.-]+))?\s*=\s*[""']([^""']*)[""']", RegexOptions.Compiled);

        private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == ':';

        /// <summary>
        /// Every token of the document, in document order: tags, element and attribute names (told apart as property,
        /// attached property, event or directive), values, comments, and the inside of markup extensions.
        /// Tolerant of text that is being typed. Tokens may span lines (values, comments).
        /// </summary>
        public List<XamlToken> GetTokens(string text)
        {
            var tokens = new List<XamlToken>();
            void Add(int start, int length, XamlTokenKind kind)
            {
                if (length > 0) tokens.Add(new XamlToken { Start = start, Length = length, Kind = kind });
            }

            // Prefixes as declared anywhere in the document (scoping does not matter for colouring).
            var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in NamespaceDeclaration.Matches(text)) namespaces[m.Groups[1].Value] = m.Groups[2].Value;
            bool IsDirectivePrefix(string prefix) => namespaces.TryGetValue(prefix, out var ns) &&
                (ns == XamlMetadata.XamlNamespace || ns == XamlMetadata.DesignNamespace || ns == XamlMetadata.MarkupCompatibilityNamespace);
            var events = new Dictionary<string, bool>(StringComparer.Ordinal);

            var n = text.Length;
            var i = 0;
            while (i < n)
            {
                var lt = text.IndexOf('<', i);
                if (lt < 0) break;
                if (string.CompareOrdinal(text, lt, "<!--", 0, 4) == 0)
                {
                    var end = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    end = end < 0 ? n : end + 3;
                    Add(lt, end - lt, XamlTokenKind.Comment);
                    i = end;
                    continue;
                }
                if (string.CompareOrdinal(text, lt, "<![CDATA[", 0, 9) == 0)
                {
                    var end = text.IndexOf("]]>", lt + 9, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                if (lt + 1 < n && (text[lt + 1] == '?' || text[lt + 1] == '!'))
                {
                    var end = text.IndexOf('>', lt + 1);
                    end = end < 0 ? n : end + 1;
                    Add(lt, end - lt, XamlTokenKind.Directive); // <?xml ... ?>
                    i = end;
                    continue;
                }

                var p = lt + 1;
                if (p < n && text[p] == '/') p++;
                Add(lt, p - lt, XamlTokenKind.Delimiter);
                var nameStart = p;
                while (p < n && IsNameChar(text[p])) p++;
                if (p == nameStart)
                {
                    i = p;
                    continue;
                }

                // Element name: [prefix:]Type[.Property]
                var name = text.Substring(nameStart, p - nameStart);
                var colon = name.IndexOf(':');
                var elementPrefix = colon < 0 ? "" : name.Substring(0, colon);
                var local = colon < 0 ? name : name.Substring(colon + 1);
                if (colon >= 0) Add(nameStart, colon + 1, XamlTokenKind.Prefix);
                var dot = local.IndexOf('.');
                var typeName = dot < 0 ? local : local.Substring(0, dot);
                var localStart = nameStart + (colon < 0 ? 0 : colon + 1);
                Add(localStart, typeName.Length, XamlTokenKind.ElementName);
                if (dot >= 0) Add(localStart + dot, local.Length - dot, XamlTokenKind.PropertyName);
                XamlType? type = null;
                var typeResolved = false;

                // Attributes
                while (p < n)
                {
                    while (p < n && char.IsWhiteSpace(text[p])) p++;
                    if (p >= n) break;
                    if (text[p] == '>')
                    {
                        Add(p, 1, XamlTokenKind.Delimiter);
                        p++;
                        break;
                    }
                    if (text[p] == '/' && p + 1 < n && text[p + 1] == '>')
                    {
                        Add(p, 2, XamlTokenKind.Delimiter);
                        p += 2;
                        break;
                    }
                    if (text[p] == '<') break; // an unfinished tag: the next one starts here
                    var attributeStart = p;
                    while (p < n && IsNameChar(text[p])) p++;
                    if (p == attributeStart)
                    {
                        p++; // a stray character
                        continue;
                    }

                    var attribute = text.Substring(attributeStart, p - attributeStart);
                    var attributeColon = attribute.IndexOf(':');
                    if (attribute == "xmlns" || attribute.StartsWith("xmlns:", StringComparison.Ordinal))
                    {
                        Add(attributeStart, attribute.Length, XamlTokenKind.Directive);
                    }
                    else
                    {
                        var attributePrefix = attributeColon < 0 ? null : attribute.Substring(0, attributeColon);
                        var attributeLocal = attributeColon < 0 ? attribute : attribute.Substring(attributeColon + 1);
                        var attributeLocalStart = attributeStart + (attributeColon < 0 ? 0 : attributeColon + 1);
                        if (attributeColon >= 0) Add(attributeStart, attributeColon + 1, XamlTokenKind.Prefix);
                        var attributeDot = attributeLocal.LastIndexOf('.');
                        if (attributePrefix != null && IsDirectivePrefix(attributePrefix))
                        {
                            Add(attributeLocalStart, attributeLocal.Length, XamlTokenKind.Directive); // x:Name, d:DesignWidth
                        }
                        else if (attributeDot >= 0)
                        {
                            Add(attributeLocalStart, attributeDot, XamlTokenKind.ElementName);       // Grid
                            Add(attributeLocalStart + attributeDot, attributeLocal.Length - attributeDot, XamlTokenKind.AttachedPropertyName); // .Row
                        }
                        else
                        {
                            if (!typeResolved)
                            {
                                typeResolved = true;
                                if (namespaces.TryGetValue(elementPrefix, out var ns))
                                {
                                    lock (_analyzer) type = _metadata.FindType(ns, typeName);
                                }
                            }
                            var isEvent = false;
                            if (type != null && attributePrefix == null)
                            {
                                var key = type.FullName + "\n" + attributeLocal;
                                if (!events.TryGetValue(key, out isEvent))
                                {
                                    lock (_analyzer) isEvent = _metadata.GetEvents(type).Any(e => e.Name == attributeLocal);
                                    events[key] = isEvent;
                                }
                            }
                            Add(attributeLocalStart, attributeLocal.Length, isEvent ? XamlTokenKind.EventName : XamlTokenKind.PropertyName);
                        }
                    }

                    while (p < n && char.IsWhiteSpace(text[p])) p++;
                    if (p >= n || text[p] != '=') continue;
                    Add(p, 1, XamlTokenKind.Operator);
                    p++;
                    while (p < n && char.IsWhiteSpace(text[p])) p++;
                    if (p >= n || (text[p] != '"' && text[p] != '\'')) continue;

                    var quote = text[p];
                    var valueStart = p + 1;
                    var valueEnd = text.IndexOf(quote, valueStart);
                    var closed = valueEnd >= 0;
                    if (!closed)
                    {
                        // Being typed: the value ends where the next tag starts.
                        valueEnd = text.IndexOf('<', valueStart);
                        if (valueEnd < 0) valueEnd = n;
                    }
                    var value = text.Substring(valueStart, valueEnd - valueStart);
                    var first = 0;
                    while (first < value.Length && char.IsWhiteSpace(value[first])) first++;
                    var isExtension = first < value.Length && value[first] == '{' && !(first + 1 < value.Length && value[first + 1] == '}');
                    if (isExtension)
                    {
                        Add(p, 1, XamlTokenKind.Value); // the quotes stay "value"
                        TokenizeExtension(value, first, valueStart, tokens);
                        if (closed) Add(valueEnd, 1, XamlTokenKind.Value);
                    }
                    else
                    {
                        Add(p, (closed ? valueEnd + 1 : valueEnd) - p, XamlTokenKind.Value);
                    }
                    p = closed ? valueEnd + 1 : valueEnd;
                }
                i = p;
            }
            return tokens;
        }
    }
}
