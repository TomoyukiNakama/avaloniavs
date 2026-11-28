using System;
using System.Collections.Generic;
using System.Linq;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    internal enum SiteKind
    {
        None,
        ElementType,
        PropertyElement,
        ClosingElement,
        /// <summary>A property, event or attached property owner of <see cref="Site.Owner"/> as an attribute name.</summary>
        AttributeProperty,
        AttachedProperty,
        Directive,
        DesignProperty,
        XmlnsDeclaration,
        XmlnsValue,
        TypeName,
        ClassName,
        ExtensionName,
        ExtensionParam,
        BindingPath,
        ResourceKey,
        StaticMember,
        PropertyValue,
        SelectorType,
        SelectorClass,
        SelectorPseudo,
        SelectorName,
        SelectorTemplate,
        /// <summary>A property name of <see cref="Site.Owner"/> as a value (Setter.Property, TemplateBinding, selector [Prop=]).</summary>
        PropertyName,
        EventHandler,
        ElementNameRef,
        StyleClass,
    }

    /// <summary>What kind of symbol is at a position, and everything needed to list or look up candidates for it.</summary>
    internal sealed class Site
    {
        public SiteKind Kind;
        public XamlContext Context = null!;

        /// <summary>Document offset where the token starts.</summary>
        public int Start;

        /// <summary>The token text up to the analysed offset.</summary>
        public string Token = "";

        /// <summary>The type whose members are candidates.</summary>
        public XamlType? Owner;

        /// <summary>XML namespace prefix typed in front of a type name ("" = default, null = none typed).</summary>
        public string? NsPrefix;

        /// <summary>PropertyValue: type of the value.</summary>
        public string? ValueTypeName;

        public XamlEvent? Event;

        /// <summary>BindingPath / ExtensionParam: the markup extension type, to also offer its parameters.</summary>
        public XamlType? ExtensionType;

        /// <summary>True when the binding path is the extension's first positional argument and has no dots yet.</summary>
        public bool AlsoParameters;
    }

    /// <summary>Turns a position in a XAML document into a <see cref="Site"/>, resolving names against the metadata.</summary>
    internal sealed class XamlAnalyzer
    {
        private static readonly char[] SelectorSeparators = { ' ', '\t', '\r', '\n', '>', ',', '(', '~', '+' };
        private static readonly string[] BindingExtensions = { "Binding", "CompiledBinding", "ReflectionBinding" };

        private readonly XamlMetadata _metadata;

        private DocumentIndex _document = new DocumentIndex("");

        public XamlAnalyzer(XamlMetadata metadata) => _metadata = metadata;

        /// <summary>Names, keys and classes of the document last passed to <see cref="Classify"/>.</summary>
        public DocumentIndex Document => _document;

        // ------------------------------------------------------------------ name resolution

        public static (string? Prefix, string Local) SplitName(string name)
        {
            var colon = name.IndexOf(':');
            return colon < 0 ? ((string?)null, name) : (name.Substring(0, colon), name.Substring(colon + 1));
        }

        public string? GetNamespace(XamlContext context, string? prefix) =>
            context.Namespaces.TryGetValue(prefix ?? "", out var uri) ? uri : null;

        /// <summary>Resolves "Button", "local:MyControl" or "{x:Type local:MyControl}".</summary>
        public XamlType? ResolveType(XamlContext context, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name!.Trim();
            if (name.StartsWith("{", StringComparison.Ordinal))
            {
                var inner = name.Trim('{', '}').Trim();
                var space = inner.IndexOfAny(new[] { ' ', '\t' });
                if (space < 0) return null;
                name = inner.Substring(space + 1).Trim();
                if (name.StartsWith("TypeName=", StringComparison.Ordinal)) name = name.Substring(9).Trim();
            }
            var (prefix, local) = SplitName(name);
            var ns = GetNamespace(context, prefix);
            return ns == null ? null : _metadata.FindType(ns, local);
        }

        /// <summary>The type of an element; for a property element ("Grid.RowDefinitions") the owner type.</summary>
        public XamlType? ResolveElementType(XamlContext context, XamlElement? element)
        {
            if (element == null) return null;
            var (prefix, local) = SplitName(element.Name);
            var dot = local.IndexOf('.');
            if (dot >= 0) local = local.Substring(0, dot);
            var ns = GetNamespace(context, prefix);
            return ns == null ? null : _metadata.FindType(ns, local);
        }

        public static bool IsPropertyElement(XamlElement element) => SplitName(element.Name).Local.IndexOf('.') >= 0;

        public static string LocalName(XamlElement element) => SplitName(element.Name).Local;

        /// <summary>The nearest real (non property-element) element around the position, innermost first.</summary>
        public static IEnumerable<XamlElement> Enclosing(XamlContext context, bool includeCurrent)
        {
            if (includeCurrent && context.Element != null) yield return context.Element;
            for (var i = context.Ancestors.Count - 1; i >= 0; i--) yield return context.Ancestors[i];
        }

        public static string UnwrapNullable(string typeName)
        {
            const string nullable = "System.Nullable<";
            return typeName.StartsWith(nullable, StringComparison.Ordinal) && typeName.EndsWith(">", StringComparison.Ordinal)
                ? typeName.Substring(nullable.Length, typeName.Length - nullable.Length - 1)
                : typeName;
        }

        /// <summary>x:DataType in scope; null when unknown (e.g. inside a data template without a type).</summary>
        public XamlType? GetDataType(XamlContext context)
        {
            foreach (var element in Enclosing(context, includeCurrent: true))
            {
                foreach (var attribute in element.Attributes)
                {
                    var (prefix, local) = SplitName(attribute.Name);
                    if (local != "DataType") continue;
                    if (prefix != null && GetNamespace(context, prefix) != XamlMetadata.XamlNamespace) continue;
                    return ResolveType(context, attribute.Value);
                }
                if (LocalName(element).EndsWith("DataTemplate", StringComparison.Ordinal)) return null;
            }
            return null;
        }

        /// <summary>The control type the setters of the enclosing Style / ControlTheme apply to.</summary>
        public XamlType? GetStyleTargetType(XamlContext context, bool includeCurrent)
        {
            foreach (var element in Enclosing(context, includeCurrent))
            {
                var name = LocalName(element);
                if (name == "ControlTheme" || name == "ControlTemplate")
                {
                    var target = element.GetValue("TargetType");
                    if (target != null) return ResolveType(context, target);
                    if (name == "ControlTheme") return null;
                }
                else if (name == "Style")
                {
                    var typeName = GetSelectorTargetName(element.GetValue("Selector"));
                    if (typeName != null) return ResolveSelectorType(context, typeName);
                    // "^:pointerover" and the like: the target is the parent style's.
                }
            }
            return null;
        }

        /// <summary>The type name ("Button", "local|MyControl") the last part of a selector matches; null if it has none.</summary>
        public static string? GetSelectorTargetName(string? selector)
        {
            if (string.IsNullOrWhiteSpace(selector)) return null;
            var s = selector!.Trim();
            var template = s.LastIndexOf("/template/", StringComparison.Ordinal);
            if (template >= 0) s = s.Substring(template + "/template/".Length).Trim();
            var separator = s.LastIndexOfAny(new[] { ' ', '\t', '>', ',' });
            if (separator >= 0) s = s.Substring(separator + 1);
            if (s.StartsWith(":is(", StringComparison.Ordinal)) s = s.Substring(4);
            var end = 0;
            while (end < s.Length && (char.IsLetterOrDigit(s[end]) || s[end] == '_' || s[end] == '|')) end++;
            return end == 0 ? null : s.Substring(0, end);
        }

        public XamlType? ResolveSelectorType(XamlContext context, string name)
        {
            var bar = name.IndexOf('|');
            return bar < 0 ? ResolveType(context, name) : ResolveType(context, name.Substring(0, bar) + ":" + name.Substring(bar + 1));
        }

        public XamlType? FindExtensionType(XamlContext context, string name)
        {
            var (prefix, local) = SplitName(name);
            if (prefix == null)
            {
                if (local == "Binding") return _metadata.FindType("Avalonia.Data.Binding") ?? ResolveType(context, name);
                if (local == "CompiledBinding") return _metadata.FindType("Avalonia.Markup.Xaml.MarkupExtensions.CompiledBindingExtension") ?? ResolveType(context, name);
                if (local == "ReflectionBinding") return _metadata.FindType("Avalonia.Markup.Xaml.MarkupExtensions.ReflectionBindingExtension") ?? ResolveType(context, name);
            }
            return ResolveType(context, name);
        }

        // ------------------------------------------------------------------ classification

        public Site Classify(string text, int offset)
        {
            if (!ReferenceEquals(_document.Text, text)) _document = new DocumentIndex(text);
            var context = XamlScanner.GetContext(text, offset);
            var site = new Site { Context = context, Start = context.TokenStart, Token = context.Prefix };
            switch (context.Kind)
            {
                case XamlContextKind.ElementName:
                    ClassifyElementName(site);
                    break;
                case XamlContextKind.ClosingElementName:
                    site.Kind = SiteKind.ClosingElement;
                    break;
                case XamlContextKind.AttributeName:
                    ClassifyAttributeName(site);
                    break;
                case XamlContextKind.AttributeValue:
                    ClassifyAttributeValue(site);
                    break;
            }
            return site;
        }

        private void ClassifyElementName(Site site)
        {
            var context = site.Context;
            var (prefix, local) = SplitName(context.Prefix);
            var localStart = context.TokenStart + (prefix == null ? 0 : prefix.Length + 1);
            var dot = local.LastIndexOf('.');
            if (dot >= 0)
            {
                site.Kind = SiteKind.PropertyElement;
                var ns = GetNamespace(context, prefix);
                site.Owner = ns == null ? null : _metadata.FindType(ns, local.Substring(0, dot));
                site.Token = local.Substring(dot + 1);
                site.Start = localStart + dot + 1;
                return;
            }
            site.Kind = SiteKind.ElementType;
            site.NsPrefix = prefix;
            site.Token = local;
            site.Start = localStart;
        }

        private void ClassifyAttributeName(Site site)
        {
            var context = site.Context;
            var element = context.Element!;
            var name = context.Prefix;
            if (name.StartsWith("xmlns", StringComparison.Ordinal))
            {
                site.Kind = SiteKind.XmlnsDeclaration;
                return;
            }

            var (prefix, local) = SplitName(name);
            var localStart = context.TokenStart + (prefix == null ? 0 : prefix.Length + 1);
            if (prefix != null)
            {
                var ns = GetNamespace(context, prefix);
                if (ns == XamlMetadata.XamlNamespace)
                {
                    site.Kind = SiteKind.Directive;
                    site.Token = local;
                    site.Start = localStart;
                    return;
                }
                if (ns == XamlMetadata.DesignNamespace)
                {
                    site.Kind = SiteKind.DesignProperty;
                    site.Owner = ResolveElementType(context, element);
                    site.Token = local;
                    site.Start = localStart;
                    return;
                }
            }

            var dot = local.LastIndexOf('.');
            if (dot >= 0)
            {
                site.Kind = SiteKind.AttachedProperty;
                var ns = GetNamespace(context, prefix);
                site.Owner = ns == null ? null : _metadata.FindType(ns, local.Substring(0, dot));
                site.Token = local.Substring(dot + 1);
                site.Start = localStart + dot + 1;
                return;
            }
            if (prefix != null)
            {
                // "local:" — an attached property owner from that namespace follows.
                site.Kind = SiteKind.AttributeProperty;
                site.NsPrefix = prefix;
                site.Token = local;
                site.Start = localStart;
                return;
            }
            site.Kind = SiteKind.AttributeProperty;
            site.Owner = IsPropertyElement(element) ? null : ResolveElementType(context, element);
        }

        /// <summary>The property (plain, attached or design-time) an attribute of <paramref name="element"/> sets.</summary>
        public XamlProperty? FindAttributeProperty(XamlContext context, XamlElement element, string attributeName)
        {
            var (prefix, local) = SplitName(attributeName);
            var ns = GetNamespace(context, prefix);
            if (prefix != null && ns == XamlMetadata.XamlNamespace) return null;
            var dot = local.LastIndexOf('.');
            if (dot >= 0)
            {
                var owner = ns == null || ns == XamlMetadata.DesignNamespace
                    ? ResolveType(context, local.Substring(0, dot))
                    : _metadata.FindType(ns, local.Substring(0, dot));
                var member = local.Substring(dot + 1);
                return _metadata.FindAttachedProperty(owner, member) ?? _metadata.FindProperty(owner, member);
            }
            if (IsPropertyElement(element)) return null;
            return _metadata.FindProperty(ResolveElementType(context, element), local);
        }

        private void ClassifyAttributeValue(Site site)
        {
            var context = site.Context;
            var element = context.Element!;
            var attribute = context.Attribute!;
            var value = context.Prefix;
            var valueStart = context.TokenStart;
            var (prefix, local) = SplitName(attribute.Name);
            var elementName = LocalName(element);
            var isDirective = prefix != null && GetNamespace(context, prefix) == XamlMetadata.XamlNamespace;

            if (attribute.Name == "xmlns" || prefix == "xmlns")
            {
                site.Kind = SiteKind.XmlnsValue;
                return;
            }

            var brace = FindOpenBrace(value);
            if (brace >= 0 && !value.TrimStart().StartsWith("{}", StringComparison.Ordinal))
            {
                ClassifyMarkupExtension(site, value, brace, valueStart);
                return;
            }

            if (isDirective && local == "Class")
            {
                site.Kind = SiteKind.ClassName;
                return;
            }
            if ((isDirective && (local == "DataType" || local == "TypeArguments")) || (prefix == null && (local == "DataType" || local == "TargetType")))
            {
                SetTypeName(site, value, valueStart);
                return;
            }
            if (isDirective) return;

            if (elementName == "Style" && attribute.Name == "Selector")
            {
                ClassifySelector(site, value, valueStart);
                return;
            }
            if (elementName == "Setter" && attribute.Name == "Property")
            {
                SetPropertyName(site, value, valueStart, GetStyleTargetType(context, includeCurrent: false));
                return;
            }
            if (elementName == "Setter" && attribute.Name == "Value")
            {
                var target = GetStyleTargetType(context, includeCurrent: false);
                var property = FindPropertyByName(context, target, element.GetValue("Property"));
                if (property == null) return;
                site.Kind = SiteKind.PropertyValue;
                site.ValueTypeName = property.TypeName;
                return;
            }
            if (attribute.Name == "Classes")
            {
                site.Kind = SiteKind.StyleClass;
                var space = value.LastIndexOf(' ');
                site.Token = value.Substring(space + 1);
                site.Start = valueStart + space + 1;
                return;
            }

            var elementType = IsPropertyElement(element) ? null : ResolveElementType(context, element);
            if (prefix == null && local.IndexOf('.') < 0)
            {
                var e = _metadata.GetEvents(elementType).FirstOrDefault(x => x.Name == local);
                if (e != null && _metadata.FindProperty(elementType, local) == null)
                {
                    site.Kind = SiteKind.EventHandler;
                    site.Event = e;
                    site.Owner = elementType;
                    return;
                }
            }

            var attributeProperty = FindAttributeProperty(context, element, attribute.Name);
            if (attributeProperty == null) return;
            site.Kind = SiteKind.PropertyValue;
            site.ValueTypeName = attributeProperty.TypeName;
        }

        /// <summary>A property named "Prop" or "Owner.Prop" as written in Setter.Property.</summary>
        public XamlProperty? FindPropertyByName(XamlContext context, XamlType? target, string? name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var dot = name!.LastIndexOf('.');
            if (dot < 0) return _metadata.FindProperty(target, name);
            var owner = ResolveType(context, name.Substring(0, dot).Trim('(', ')'));
            var member = name.Substring(dot + 1).Trim('(', ')');
            return _metadata.FindAttachedProperty(owner, member) ?? _metadata.FindProperty(owner, member);
        }

        private void SetTypeName(Site site, string value, int valueStart)
        {
            var (prefix, local) = SplitName(value);
            site.Kind = SiteKind.TypeName;
            site.NsPrefix = prefix;
            site.Token = local;
            site.Start = valueStart + (prefix == null ? 0 : prefix.Length + 1);
        }

        private void SetPropertyName(Site site, string value, int valueStart, XamlType? owner)
        {
            site.Kind = SiteKind.PropertyName;
            var dot = value.LastIndexOf('.');
            if (dot >= 0)
            {
                site.Owner = ResolveType(site.Context, value.Substring(0, dot).TrimStart('('));
                site.Token = value.Substring(dot + 1);
                site.Start = valueStart + dot + 1;
                site.NsPrefix = ""; // marks "attached form": only the owner's own (attached) properties
                return;
            }
            site.Owner = owner;
            site.Token = value;
            site.Start = valueStart;
        }

        /// <summary>Index of the innermost '{' that isn't closed before the end of <paramref name="value"/>; -1 if none.</summary>
        internal static int FindOpenBrace(string value)
        {
            var stack = new Stack<int>();
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '{') stack.Push(i);
                else if (value[i] == '}' && stack.Count > 0) stack.Pop();
            }
            return stack.Count > 0 ? stack.Peek() : -1;
        }

        private void ClassifyMarkupExtension(Site site, string value, int brace, int valueStart)
        {
            var context = site.Context;
            var inner = value.Substring(brace + 1);
            var innerStart = valueStart + brace + 1;
            var nameEnd = inner.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            if (nameEnd < 0)
            {
                site.Kind = SiteKind.ExtensionName;
                site.Token = inner;
                site.Start = innerStart;
                return;
            }

            var extensionName = inner.Substring(0, nameEnd);
            var (extensionPrefix, extensionLocal) = SplitName(extensionName);
            var isXaml = extensionPrefix != null && GetNamespace(context, extensionPrefix) == XamlMetadata.XamlNamespace;
            var extensionType = isXaml ? null : FindExtensionType(context, extensionName);
            var isBinding = extensionPrefix == null && BindingExtensions.Contains(extensionLocal);
            var isResource = extensionPrefix == null && (extensionLocal == "StaticResource" || extensionLocal == "DynamicResource");

            // The argument being typed: after the last top-level comma.
            var depth = 0;
            var segmentStart = nameEnd;
            var first = true;
            for (var i = nameEnd; i < inner.Length; i++)
            {
                if (inner[i] == '{') depth++;
                else if (inner[i] == '}') depth--;
                else if (inner[i] == ',' && depth == 0)
                {
                    segmentStart = i + 1;
                    first = false;
                }
            }
            while (segmentStart < inner.Length && char.IsWhiteSpace(inner[segmentStart])) segmentStart++;
            var segment = inner.Substring(segmentStart);
            string? parameter = null;
            var argument = segment;
            var argumentStart = innerStart + segmentStart;
            var equals = segment.IndexOf('=');
            if (equals >= 0)
            {
                parameter = segment.Substring(0, equals).Trim();
                var skip = equals + 1;
                while (skip < segment.Length && char.IsWhiteSpace(segment[skip])) skip++;
                argument = segment.Substring(skip);
                argumentStart += skip;
            }
            site.Token = argument;
            site.Start = argumentStart;
            site.ExtensionType = extensionType;

            if (parameter == null)
            {
                if (isBinding && first)
                {
                    SetBindingPath(site, argument, argumentStart, inner);
                    site.AlsoParameters = argument.IndexOf('.') < 0;
                }
                else if (isResource && first) site.Kind = SiteKind.ResourceKey;
                else if (isXaml && extensionLocal == "Static" && first) SetStaticMember(site, argument, argumentStart);
                else if (isXaml && extensionLocal == "Type" && first) SetTypeName(site, argument, argumentStart);
                else if (extensionPrefix == null && extensionLocal == "TemplateBinding" && first)
                    SetPropertyName(site, argument, argumentStart, GetStyleTargetType(context, includeCurrent: true));
                else
                {
                    site.Kind = SiteKind.ExtensionParam;
                    site.Owner = extensionType;
                }
                return;
            }

            if (isBinding && parameter == "Path") SetBindingPath(site, argument, argumentStart, inner);
            else if (parameter == "ElementName") site.Kind = SiteKind.ElementNameRef;
            else if (isResource && parameter == "ResourceKey") site.Kind = SiteKind.ResourceKey;
            else if (isXaml && extensionLocal == "Static" && parameter == "Member") SetStaticMember(site, argument, argumentStart);
            else if (isXaml && extensionLocal == "Type") SetTypeName(site, argument, argumentStart);
            else
            {
                var property = _metadata.FindProperty(extensionType, parameter);
                if (property == null) return;
                site.Kind = SiteKind.PropertyValue;
                site.ValueTypeName = property.TypeName;
            }
        }

        private void SetStaticMember(Site site, string argument, int argumentStart)
        {
            var dot = argument.LastIndexOf('.');
            if (dot < 0)
            {
                SetTypeName(site, argument, argumentStart);
                return;
            }
            site.Kind = SiteKind.StaticMember;
            site.Owner = ResolveType(site.Context, argument.Substring(0, dot));
            site.Token = argument.Substring(dot + 1);
            site.Start = argumentStart + dot + 1;
        }

        private void SetBindingPath(Site site, string path, int pathStart, string extensionText)
        {
            site.Kind = SiteKind.BindingPath;
            // Skip the negation operator.
            var skip = 0;
            while (skip < path.Length && path[skip] == '!') skip++;
            path = path.Substring(skip);
            pathStart += skip;

            // Last '.' outside brackets separates the owner path from the member being typed.
            var depth = 0;
            var dot = -1;
            for (var i = 0; i < path.Length; i++)
            {
                if (path[i] == '[' || path[i] == '(') depth++;
                else if (path[i] == ']' || path[i] == ')') depth--;
                else if (path[i] == '.' && depth == 0) dot = i;
            }
            site.Token = path.Substring(dot + 1);
            site.Start = pathStart + dot + 1;

            // A binding with an explicit source isn't relative to the data context.
            var hasSource = extensionText.IndexOf("ElementName=", StringComparison.Ordinal) >= 0
                            || extensionText.IndexOf("RelativeSource=", StringComparison.Ordinal) >= 0
                            || extensionText.IndexOf("Source=", StringComparison.Ordinal) >= 0;
            site.Owner = ResolveBindingOwner(site.Context, dot < 0 ? "" : path.Substring(0, dot), hasSource);
        }

        private XamlType? ResolveBindingOwner(XamlContext context, string ownerPath, bool hasSource)
        {
            XamlType? type;
            var segments = ownerPath.Length == 0 ? new List<string>() : SplitPath(ownerPath);
            var index = 0;
            var root = segments.Count > 0 ? segments[0] : "";
            if (root.StartsWith("#", StringComparison.Ordinal))
            {
                type = _document.Names.TryGetValue(root.Substring(1), out var named) ? ResolveElementType(context, named) : null;
                index = 1;
            }
            else if (root == "$self")
            {
                type = context.Element != null && !IsPropertyElement(context.Element) ? ResolveElementType(context, context.Element) : null;
                index = 1;
            }
            else if (root.StartsWith("$parent", StringComparison.Ordinal))
            {
                var open = root.IndexOf('[');
                if (open >= 0)
                {
                    var end = root.IndexOfAny(new[] { ']', ';', ',' }, open);
                    type = ResolveType(context, end < 0 ? root.Substring(open + 1) : root.Substring(open + 1, end - open - 1));
                }
                else
                {
                    type = Enclosing(context, includeCurrent: false).Where(e => !IsPropertyElement(e)).Select(e => ResolveElementType(context, e)).FirstOrDefault();
                }
                index = 1;
            }
            else
            {
                if (hasSource) return null;
                type = GetDataType(context);
            }

            for (; index < segments.Count && type != null; index++)
            {
                var segment = segments[index];
                if (segment.IndexOf('[') >= 0 || segment.EndsWith("^", StringComparison.Ordinal)) return null; // indexer / stream
                var property = _metadata.FindProperty(type, segment);
                type = property == null ? null : _metadata.FindType(UnwrapNullable(property.TypeName));
            }
            return type;
        }

        private static List<string> SplitPath(string path)
        {
            var result = new List<string>();
            var depth = 0;
            var start = 0;
            for (var i = 0; i < path.Length; i++)
            {
                if (path[i] == '[' || path[i] == '(') depth++;
                else if (path[i] == ']' || path[i] == ')') depth--;
                else if (path[i] == '.' && depth == 0)
                {
                    result.Add(path.Substring(start, i - start));
                    start = i + 1;
                }
            }
            result.Add(path.Substring(start));
            return result;
        }

        private void ClassifySelector(Site site, string value, int valueStart)
        {
            var context = site.Context;
            var chunkStart = value.LastIndexOfAny(SelectorSeparators) + 1;
            var chunk = value.Substring(chunkStart);
            var tailStart = chunkStart;
            var slash = chunk.LastIndexOf('/');
            if (slash >= 0)
            {
                if (chunk.Count(c => c == '/') % 2 == 1)
                {
                    site.Kind = SiteKind.SelectorTemplate;
                    site.Token = chunk.Substring(slash + 1);
                    site.Start = valueStart + chunkStart + slash + 1;
                    return;
                }
                tailStart = chunkStart + slash + 1;
            }
            var tail = value.Substring(tailStart);
            var special = tail.LastIndexOfAny(new[] { '.', ':', '#', '[' });

            XamlType? TailType()
            {
                if (tail.StartsWith("^", StringComparison.Ordinal)) return GetStyleTargetType(context, includeCurrent: false);
                var end = 0;
                while (end < tail.Length && (char.IsLetterOrDigit(tail[end]) || tail[end] == '_' || tail[end] == '|')) end++;
                return end == 0 ? null : ResolveSelectorType(context, tail.Substring(0, end));
            }

            if (special < 0)
            {
                var name = tail.TrimStart('^');
                var bar = name.IndexOf('|');
                site.Kind = SiteKind.SelectorType;
                site.NsPrefix = bar < 0 ? null : name.Substring(0, bar);
                site.Token = name.Substring(bar + 1);
                site.Start = valueStart + tailStart + (tail.Length - name.Length) + bar + 1;
                return;
            }
            site.Token = tail.Substring(special + 1);
            site.Start = valueStart + tailStart + special + 1;
            site.Owner = TailType();
            switch (tail[special])
            {
                case '.': site.Kind = SiteKind.SelectorClass; break;
                case ':': site.Kind = SiteKind.SelectorPseudo; break;
                case '#': site.Kind = SiteKind.SelectorName; break;
                default: site.Kind = site.Token.IndexOf('=') < 0 ? SiteKind.PropertyName : SiteKind.None; break;
            }
        }
    }
}

namespace AvaloniaVs.LanguageService
{
    /// <summary>Document-wide lookups: named elements, resource keys and style classes.</summary>
    internal sealed class DocumentIndex
    {
        private Dictionary<string, XamlElement>? _names;
        private Dictionary<string, XamlAttribute>? _keys;
        private List<string>? _classes;
        private List<XamlElement>? _elements;

        public DocumentIndex(string text) => Text = text;

        public string Text { get; }

        public List<XamlElement> Elements => _elements ??= XamlScanner.ParseElements(Text);

        /// <summary>x:Name / Name → element.</summary>
        public Dictionary<string, XamlElement> Names
        {
            get
            {
                if (_names != null) return _names;
                _names = new Dictionary<string, XamlElement>(StringComparer.Ordinal);
                foreach (var element in Elements)
                {
                    foreach (var attribute in element.Attributes)
                    {
                        if ((attribute.Name == "Name" || attribute.Name.EndsWith(":Name", StringComparison.Ordinal)) && attribute.Value.Length > 0
                            && !_names.ContainsKey(attribute.Value))
                            _names[attribute.Value] = element;
                    }
                }
                return _names;
            }
        }

        /// <summary>x:Key → the attribute declaring it.</summary>
        public Dictionary<string, XamlAttribute> Keys
        {
            get
            {
                if (_keys != null) return _keys;
                _keys = new Dictionary<string, XamlAttribute>(StringComparer.Ordinal);
                foreach (var element in Elements)
                {
                    foreach (var attribute in element.Attributes)
                    {
                        if (attribute.Name.EndsWith(":Key", StringComparison.Ordinal) && attribute.Value.Length > 0 && !_keys.ContainsKey(attribute.Value))
                            _keys[attribute.Value] = attribute;
                    }
                }
                return _keys;
            }
        }

        public XamlAttribute? FindNameAttribute(string name)
        {
            if (!Names.TryGetValue(name, out var element)) return null;
            return element.Attributes.FirstOrDefault(a => (a.Name == "Name" || a.Name.EndsWith(":Name", StringComparison.Ordinal)) && a.Value == name);
        }

        /// <summary>Style classes used in Classes="..." attributes and in selectors.</summary>
        public List<string> Classes
        {
            get
            {
                if (_classes != null) return _classes;
                var set = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var element in Elements)
                {
                    foreach (var attribute in element.Attributes)
                    {
                        if (attribute.Name == "Classes")
                        {
                            foreach (var c in attribute.Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) set.Add(c);
                        }
                        else if (attribute.Name == "Selector")
                        {
                            var v = attribute.Value;
                            for (var i = 0; i < v.Length; i++)
                            {
                                if (v[i] != '.') continue;
                                var end = i + 1;
                                while (end < v.Length && (char.IsLetterOrDigit(v[end]) || v[end] == '_' || v[end] == '-')) end++;
                                if (end > i + 1) set.Add(v.Substring(i + 1, end - i - 1));
                            }
                        }
                    }
                }
                return _classes = set.ToList();
            }
        }
    }
}
