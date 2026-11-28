using System;
using System.Collections.Generic;
using System.Linq;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    /// <summary>
    /// Completion, quick info and go-to-definition for Avalonia XAML. Stateless apart from the metadata: every call
    /// takes the document text and an offset, so any editor (or a language server) can drive it.
    /// </summary>
    public sealed partial class XamlLanguageService
    {
        private static readonly string[] Directives = { "Name", "Key", "Class", "DataType", "CompileBindings", "ClassModifier", "FieldModifier", "TypeArguments", "Shared" };
        private static readonly string[] IntrinsicTypes = { "String", "Double", "Int32", "Int64", "Single", "Decimal", "Boolean", "Byte", "Char", "Object", "TimeSpan", "Uri", "Array" };
        private static readonly string[] XamlExtensions = { "Static", "Type", "Null", "True", "False" };
        private static readonly string[] KnownExtensions = { "Binding", "CompiledBinding", "ReflectionBinding", "TemplateBinding", "StaticResource", "DynamicResource" };
        private static readonly string[] SelectorFunctions = { "is(", "not(", "nth-child(", "nth-last-child(" };
        private static readonly string[] BindingParameters =
        {
            "Path", "Mode", "Converter", "ConverterParameter", "StringFormat", "FallbackValue", "TargetNullValue",
            "ElementName", "RelativeSource", "Source", "UpdateSourceTrigger", "Priority",
        };

        private readonly XamlMetadata _metadata;
        private readonly XamlAnalyzer _analyzer;

        public XamlLanguageService(XamlMetadata metadata)
        {
            _metadata = metadata;
            _analyzer = new XamlAnalyzer(metadata);
        }

        public XamlMetadata Metadata => _metadata;

        /// <summary>True when a value prefix ends inside an unclosed <c>{...</c> markup extension.</summary>
        public static bool IsInsideMarkupExtension(string valuePrefix) => XamlAnalyzer.FindOpenBrace(valuePrefix) >= 0;

        /// <summary>True when typing <paramref name="c"/> should open the completion list.</summary>
        public static bool IsTriggerCharacter(char c) =>
            c == '<' || c == ' ' || c == '.' || c == ':' || c == '{' || c == '"' || c == '\'' || c == '=' || c == '/' || c == '#' || c == '|' || c == '^' || c == ',';

        // ------------------------------------------------------------------ completion

        public CompletionResult? GetCompletions(string text, int offset)
        {
            Site site;
            lock (_analyzer) site = _analyzer.Classify(text, offset);
            if (site.Kind == SiteKind.None)
            {
                // Right after an attribute value's opening: `Foo=` typed, offer nothing; in text: nothing.
                return null;
            }

            var result = new CompletionResult { ReplaceStart = site.Start };
            // Replace the rest of the identifier under the caret too.
            var end = offset;
            while (end < text.Length && IsIdentifierChar(text[end])) end++;
            result.ReplaceLength = end - site.Start;
            var items = result.Items;
            var context = site.Context;

            switch (site.Kind)
            {
                case SiteKind.ElementType:
                    AddElementTypes(site, items, text);
                    break;
                case SiteKind.PropertyElement:
                    foreach (var p in _metadata.GetProperties(site.Owner).Where(p => p.IsXamlSettable)) items.Add(PropertyItem(p, p.Name));
                    foreach (var p in _metadata.GetAttachedProperties(site.Owner)) items.Add(PropertyItem(p, p.Name));
                    break;
                case SiteKind.ClosingElement:
                    if (context.Parent != null)
                    {
                        var closeAfter = end < text.Length && text[end] == '>' ? "" : ">";
                        items.Add(new CompletionItem { DisplayText = context.Parent.Name, InsertText = context.Parent.Name + closeAfter, Kind = CompletionKind.Class, Priority = 0 });
                    }
                    break;
                case SiteKind.AttributeProperty:
                    AddAttributeNames(site, items, text, end);
                    break;
                case SiteKind.AttachedProperty:
                    foreach (var p in _metadata.GetAttachedProperties(site.Owner)) items.Add(AttributeItem(PropertyItem(p, p.Name), text, end));
                    break;
                case SiteKind.Directive:
                    foreach (var d in Directives)
                    {
                        if (d == "Class" && context.Ancestors.Count > 0) continue;
                        items.Add(AttributeItem(new CompletionItem { DisplayText = d, InsertText = d, Kind = CompletionKind.Keyword, Detail = "XAML directive" }, text, end));
                    }
                    break;
                case SiteKind.DesignProperty:
                    foreach (var d in new[] { "DesignWidth", "DesignHeight", "DataContext" })
                        items.Add(AttributeItem(new CompletionItem { DisplayText = d, InsertText = d, Kind = CompletionKind.Keyword, Detail = "design-time", Priority = 1 }, text, end));
                    foreach (var p in _metadata.GetProperties(site.Owner).Where(p => p.IsXamlSettable))
                        items.Add(AttributeItem(PropertyItem(p, p.Name), text, end));
                    break;
                case SiteKind.XmlnsDeclaration:
                    AddXmlnsDeclarations(site, items, text, end);
                    break;
                case SiteKind.XmlnsValue:
                    AddXmlnsValues(site, result, text);
                    break;
                case SiteKind.TypeName:
                case SiteKind.SelectorType:
                    AddTypeNames(site, items, site.Kind == SiteKind.SelectorType ? '|' : ':', controlsOnly: site.Kind == SiteKind.SelectorType);
                    break;
                case SiteKind.ClassName:
                    AddClassNames(site, result, text);
                    break;
                case SiteKind.ExtensionName:
                    AddExtensionNames(site, items);
                    break;
                case SiteKind.ExtensionParam:
                    AddExtensionParameters(site, items);
                    break;
                case SiteKind.BindingPath:
                    foreach (var p in _metadata.GetProperties(site.Owner).Where(p => !p.IsStatic))
                        items.Add(PropertyItem(p, p.Name, priority: 2));
                    if (site.AlsoParameters) AddExtensionParameters(site, items);
                    break;
                case SiteKind.ResourceKey:
                    foreach (var key in _analyzer.Document.Keys.Keys)
                        items.Add(new CompletionItem { DisplayText = key, InsertText = key, Kind = CompletionKind.Resource, Detail = "resource" });
                    break;
                case SiteKind.StaticMember:
                    if (site.Owner != null)
                    {
                        foreach (var v in site.Owner.EnumValues) items.Add(new CompletionItem { DisplayText = v, InsertText = v, Kind = CompletionKind.EnumValue });
                        foreach (var p in site.Owner.Properties.Where(p => p.IsStatic)) items.Add(PropertyItem(p, p.Name));
                    }
                    break;
                case SiteKind.PropertyValue:
                    AddValues(site, result, text);
                    break;
                case SiteKind.SelectorClass:
                case SiteKind.StyleClass:
                    foreach (var c in _analyzer.Document.Classes)
                        items.Add(new CompletionItem { DisplayText = c, InsertText = c, Kind = CompletionKind.Name, Detail = "style class" });
                    break;
                case SiteKind.SelectorPseudo:
                    foreach (var pseudo in _metadata.GetPseudoClasses(site.Owner))
                        items.Add(new CompletionItem { DisplayText = pseudo, InsertText = pseudo.TrimStart(':'), Kind = CompletionKind.Keyword, Detail = "pseudo-class", Priority = 2 });
                    foreach (var f in SelectorFunctions)
                        items.Add(new CompletionItem { DisplayText = ":" + f + ")", InsertText = f, Kind = CompletionKind.Keyword, Detail = "selector function" });
                    break;
                case SiteKind.SelectorName:
                case SiteKind.ElementNameRef:
                    foreach (var name in _analyzer.Document.Names)
                        items.Add(new CompletionItem { DisplayText = name.Key, InsertText = name.Key, Kind = CompletionKind.Name, Detail = name.Value.Name });
                    break;
                case SiteKind.SelectorTemplate:
                    items.Add(new CompletionItem { DisplayText = "template", InsertText = "template/", Kind = CompletionKind.Keyword });
                    break;
                case SiteKind.PropertyName:
                    if (site.NsPrefix == "")
                    {
                        foreach (var p in _metadata.GetAttachedProperties(site.Owner)) items.Add(PropertyItem(p, p.Name));
                    }
                    else
                    {
                        foreach (var p in _metadata.GetProperties(site.Owner).Where(p => !p.IsStatic)) items.Add(PropertyItem(p, p.Name));
                    }
                    break;
                case SiteKind.EventHandler:
                    AddEventHandlers(site, result, text);
                    break;
            }

            return items.Count == 0 ? null : result;
        }

        private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static string ShortTypeName(string typeName)
        {
            var generic = typeName.IndexOf('<');
            if (generic < 0) return typeName.Substring(typeName.LastIndexOf('.') + 1);
            var head = typeName.Substring(0, generic);
            var arguments = typeName.Substring(generic + 1, typeName.Length - generic - 2).Split(',').Select(a => ShortTypeName(a.Trim()));
            if (head == "System.Nullable") return string.Join(", ", arguments) + "?";
            return head.Substring(head.LastIndexOf('.') + 1) + "<" + string.Join(", ", arguments) + ">";
        }

        private static CompletionItem TypeItem(XamlType type, string insertText, int priority = 5) => new CompletionItem
        {
            DisplayText = insertText,
            InsertText = insertText,
            Kind = CompletionKind.Class,
            Detail = type.Namespace,
            Description = (type.IsEnum ? "enum " : "class ") + type.FullName,
            DocumentationId = "T:" + type.FullName,
            Priority = priority,
        };

        private static CompletionItem PropertyItem(XamlProperty property, string insertText, int priority = 3) => new CompletionItem
        {
            DisplayText = insertText,
            InsertText = insertText,
            Kind = property.IsAttached ? CompletionKind.AttachedProperty : CompletionKind.Property,
            Detail = ShortTypeName(property.TypeName),
            Description = ShortTypeName(property.TypeName) + " " + ShortTypeName(property.DeclaringType) + "." + property.Name,
            DocumentationId = (property.IsAttached ? "F:" + property.DeclaringType + "." + property.Name + "Property" : "P:" + property.DeclaringType + "." + property.Name),
            Priority = priority,
        };

        /// <summary>Makes an attribute name item insert <c>Name=""</c> with the caret between the quotes.</summary>
        private static CompletionItem AttributeItem(CompletionItem item, string text, int tokenEnd)
        {
            var i = tokenEnd;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
            if (i < text.Length && text[i] == '=') return item; // already has a value
            item.InsertText += "=\"\"";
            item.CaretBackOffset = 1;
            item.Retrigger = true;
            return item;
        }

        private bool IsInstantiable(XamlType type)
        {
            if (type.IsAbstract || type.IsStatic || type.IsInterface || type.IsEnum || type.IsValueType || !type.HasDefaultConstructor) return false;
            // Exceptions, event args, attributes and other framework plumbing aren't written as elements.
            foreach (var t in _metadata.GetHierarchy(type))
            {
                var b = t.BaseTypeName;
                if (b != null && b.StartsWith("System.", StringComparison.Ordinal) && b != "System.Object") return false;
            }
            return true;
        }

        private static bool IsUserAssembly(XamlType type) => !type.AssemblyName.StartsWith("Avalonia", StringComparison.Ordinal);

        private void AddElementTypes(Site site, List<CompletionItem> items, string text)
        {
            var context = site.Context;
            if (site.NsPrefix != null)
            {
                var ns = _analyzer.GetNamespace(context, site.NsPrefix);
                if (ns == XamlMetadata.XamlNamespace)
                {
                    foreach (var t in IntrinsicTypes) items.Add(new CompletionItem { DisplayText = t, InsertText = t, Kind = CompletionKind.Class, Detail = "XAML type" });
                    return;
                }
                if (ns == null) return;
                foreach (var type in _metadata.GetTypes(ns).Where(IsInstantiable)) items.Add(TypeItem(type, type.Name));
                return;
            }

            var defaultNs = _analyzer.GetNamespace(context, "");
            if (defaultNs != null)
            {
                foreach (var type in _metadata.GetTypes(defaultNs).Where(IsInstantiable)) items.Add(TypeItem(type, type.Name));
            }

            // Property elements of the parent: <Grid.RowDefinitions>.
            var parent = context.Parent;
            if (parent != null && !XamlAnalyzer.IsPropertyElement(parent))
            {
                var parentType = _analyzer.ResolveElementType(context, parent);
                foreach (var p in _metadata.GetProperties(parentType).Where(p => p.IsXamlSettable && IsComplex(p.TypeName)))
                    items.Add(PropertyItem(p, parent.Name + "." + p.Name, priority: 6));
            }

            // Types behind the other declared prefixes.
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in context.Namespaces)
            {
                foreach (var clr in _metadata.GetClrNamespaces(pair.Value)) covered.Add(clr);
                if (pair.Key.Length == 0 || pair.Value == XamlMetadata.XamlNamespace || pair.Value == XamlMetadata.DesignNamespace
                    || pair.Value == XamlMetadata.MarkupCompatibilityNamespace)
                    continue;
                foreach (var type in _metadata.GetTypes(pair.Value).Where(IsInstantiable))
                    items.Add(TypeItem(type, pair.Key + ":" + type.Name, priority: 4));
            }

            AddSnippets(site, items, text);

            // Types of the user's own assemblies whose namespace isn't declared yet: committing adds the xmlns.
            var root = context.Root;
            if (root == null || ReferenceEquals(root, context.Element)) return;
            var insertAt = root.Attributes.Count > 0 ? AttributeEnd(root.Attributes[root.Attributes.Count - 1]) : root.NameEnd;
            var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var type in _metadata.Types.Where(t => IsUserAssembly(t) && IsInstantiable(t) && t.Namespace.Length > 0 && !covered.Contains(t.Namespace)))
            {
                if (!_metadata.IsAssignableTo(type, "Avalonia.AvaloniaObject")) continue;
                if (!prefixes.TryGetValue(type.Namespace, out var prefix))
                    prefixes[type.Namespace] = prefix = MakePrefix(type.Namespace, context.Namespaces.Keys.Concat(prefixes.Values));
                var item = TypeItem(type, prefix + ":" + type.Name, priority: 7);
                item.DisplayText = type.Name;
                item.Detail = type.Namespace + " (adds xmlns:" + prefix + ")";
                item.AdditionalEdits.Add(new TextEdit { Offset = insertAt, Length = 0, Text = NewLineIndent(text, root) + "xmlns:" + prefix + "=\"using:" + type.Namespace + "\"" });
                items.Add(item);
            }
        }

        private static int AttributeEnd(XamlAttribute attribute) => attribute.HasValue ? attribute.ValueEnd + 1 : attribute.NameEnd;

        /// <summary>A line break plus the indentation the root's attributes use (or a single space on one-line roots).</summary>
        private static string NewLineIndent(string text, XamlElement root)
        {
            if (root.Attributes.Count < 2) return " ";
            var last = root.Attributes[root.Attributes.Count - 1];
            var lineStart = text.LastIndexOf('\n', Math.Max(0, last.NameStart - 1)) + 1;
            if (lineStart <= root.Start) return " ";
            var indent = text.Substring(lineStart, last.NameStart - lineStart);
            if (indent.Trim().Length != 0) return " ";
            var newline = lineStart >= 2 && text[lineStart - 2] == '\r' ? "\r\n" : "\n";
            return newline + indent;
        }

        internal static string MakePrefix(string clrNamespace, IEnumerable<string> taken)
        {
            var last = clrNamespace.Substring(clrNamespace.LastIndexOf('.') + 1).ToLowerInvariant();
            if (last == "viewmodels") last = "vm";
            var used = new HashSet<string>(taken, StringComparer.Ordinal);
            var candidate = last;
            for (var i = 2; used.Contains(candidate); i++) candidate = last + i;
            return candidate;
        }

        private bool IsComplex(string typeName)
        {
            typeName = XamlAnalyzer.UnwrapNullable(typeName);
            if (typeName.StartsWith("System.", StringComparison.Ordinal) && typeName.IndexOf('<') < 0) return typeName == "System.Object";
            var type = _metadata.FindType(typeName);
            return type == null || !type.IsEnum;
        }

        private void AddAttributeNames(Site site, List<CompletionItem> items, string text, int tokenEnd)
        {
            var context = site.Context;
            var element = context.Element!;
            if (site.NsPrefix != null)
            {
                // "local:" → owners of attached properties in that namespace.
                var ns = _analyzer.GetNamespace(context, site.NsPrefix);
                if (ns == null) return;
                foreach (var type in _metadata.GetTypes(ns).Where(t => t.AttachedProperties.Count > 0))
                    items.Add(new CompletionItem { DisplayText = type.Name, InsertText = type.Name + ".", Kind = CompletionKind.Class, Retrigger = true, Detail = "attached properties" });
                return;
            }

            var present = new HashSet<string>(element.Attributes.Where(a => !ReferenceEquals(a, context.Attribute)).Select(a => a.Name), StringComparer.Ordinal);
            foreach (var p in _metadata.GetProperties(site.Owner).Where(p => p.IsXamlSettable && !present.Contains(p.Name)))
                items.Add(AttributeItem(PropertyItem(p, p.Name), text, tokenEnd));
            foreach (var e in _metadata.GetEvents(site.Owner).Where(e => !present.Contains(e.Name)))
            {
                items.Add(AttributeItem(new CompletionItem
                {
                    DisplayText = e.Name,
                    InsertText = e.Name,
                    Kind = CompletionKind.Event,
                    Detail = ShortTypeName(e.ArgsTypeName),
                    Description = "event " + ShortTypeName(e.DeclaringType) + "." + e.Name + " (" + ShortTypeName(e.ArgsTypeName) + ")",
                    DocumentationId = "E:" + e.DeclaringType + "." + e.Name,
                    Priority = 6,
                }, text, tokenEnd));
            }

            // Attached properties of the enclosing elements (Grid.Row inside a Grid, DockPanel.Dock, ...).
            var owners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ancestor in XamlAnalyzer.Enclosing(context, includeCurrent: false))
            {
                if (XamlAnalyzer.IsPropertyElement(ancestor) || !owners.Add(ancestor.Name)) continue;
                var type = _analyzer.ResolveElementType(context, ancestor);
                foreach (var hierarchyType in _metadata.GetHierarchy(type))
                {
                    foreach (var p in hierarchyType.AttachedProperties)
                    {
                        var name = hierarchyType.Name + "." + p.Name;
                        var prefix = XamlAnalyzer.SplitName(ancestor.Name).Prefix;
                        if (prefix != null) name = prefix + ":" + name;
                        if (!present.Contains(name) && owners.Add(name)) items.Add(AttributeItem(PropertyItem(p, name, priority: 4), text, tokenEnd));
                    }
                }
            }

            // Directives, through whatever prefix the XAML namespace has.
            var xPrefix = context.Namespaces.FirstOrDefault(p => p.Value == XamlMetadata.XamlNamespace).Key;
            if (xPrefix != null && !XamlAnalyzer.IsPropertyElement(element))
            {
                foreach (var d in new[] { "Name", "Key", "DataType" })
                {
                    var name = xPrefix + ":" + d;
                    if (!present.Contains(name))
                        items.Add(AttributeItem(new CompletionItem { DisplayText = name, InsertText = name, Kind = CompletionKind.Keyword, Detail = "XAML directive", Priority = 7 }, text, tokenEnd));
                }
                if (context.Ancestors.Count == 0 && !present.Contains(xPrefix + ":Class"))
                    items.Add(AttributeItem(new CompletionItem { DisplayText = xPrefix + ":Class", InsertText = xPrefix + ":Class", Kind = CompletionKind.Keyword, Detail = "XAML directive", Priority = 7 }, text, tokenEnd));
            }
        }

        private void AddXmlnsDeclarations(Site site, List<CompletionItem> items, string text, int tokenEnd)
        {
            var context = site.Context;
            var declared = new HashSet<string>(context.Namespaces.Values, StringComparer.Ordinal);
            void Add(string prefix, string uri, int priority)
            {
                if (declared.Contains(uri) || context.Namespaces.ContainsKey(prefix)) return;
                items.Add(new CompletionItem
                {
                    DisplayText = "xmlns:" + prefix,
                    InsertText = "xmlns:" + prefix + "=\"" + uri + "\"",
                    Kind = CompletionKind.Namespace,
                    Detail = uri,
                    Priority = priority,
                });
            }
            Add("x", XamlMetadata.XamlNamespace, 1);
            Add("d", XamlMetadata.DesignNamespace, 2);
            Add("mc", XamlMetadata.MarkupCompatibilityNamespace, 2);
            var taken = new List<string>(context.Namespaces.Keys);
            foreach (var ns in UserNamespaces())
            {
                var prefix = MakePrefix(ns, taken);
                taken.Add(prefix);
                Add(prefix, "using:" + ns, 5);
            }
        }

        private IEnumerable<string> UserNamespaces() =>
            _metadata.Types.Where(t => IsUserAssembly(t) && t.Namespace.Length > 0).Select(t => t.Namespace).Distinct().OrderBy(n => n, StringComparer.Ordinal);

        private void AddXmlnsValues(Site site, CompletionResult result, string text)
        {
            WholeValue(site, result);
            foreach (var uri in _metadata.XmlNamespaces.Concat(new[] { XamlMetadata.XamlNamespace, XamlMetadata.DesignNamespace, XamlMetadata.MarkupCompatibilityNamespace }).Distinct())
                result.Items.Add(new CompletionItem { DisplayText = uri, InsertText = uri, Kind = CompletionKind.Namespace, Priority = 3 });
            foreach (var ns in UserNamespaces())
                result.Items.Add(new CompletionItem { DisplayText = "using:" + ns, InsertText = "using:" + ns, Kind = CompletionKind.Namespace });
        }

        /// <summary>Makes a committed item replace the whole attribute value.</summary>
        private static void WholeValue(Site site, CompletionResult result)
        {
            var attribute = site.Context.Attribute!;
            result.ReplaceStart = attribute.ValueStart;
            result.ReplaceLength = attribute.ValueEnd - attribute.ValueStart;
        }

        private void AddTypeNames(Site site, List<CompletionItem> items, char separator, bool controlsOnly)
        {
            var context = site.Context;
            bool Wanted(XamlType t) => !t.IsStatic && (!controlsOnly || _metadata.IsAssignableTo(t, "Avalonia.StyledElement"));
            if (site.NsPrefix != null)
            {
                var ns = _analyzer.GetNamespace(context, site.NsPrefix);
                if (ns == null) return;
                foreach (var type in _metadata.GetTypes(ns).Where(Wanted)) items.Add(TypeItem(type, type.Name));
                return;
            }
            foreach (var pair in context.Namespaces)
            {
                if (pair.Value == XamlMetadata.XamlNamespace || pair.Value == XamlMetadata.DesignNamespace || pair.Value == XamlMetadata.MarkupCompatibilityNamespace)
                    continue;
                foreach (var type in _metadata.GetTypes(pair.Value).Where(Wanted))
                    items.Add(TypeItem(type, pair.Key.Length == 0 ? type.Name : pair.Key + separator + type.Name, pair.Key.Length == 0 ? 5 : 3));
            }
        }

        private void AddClassNames(Site site, CompletionResult result, string text)
        {
            WholeValue(site, result);
            var rootType = _analyzer.ResolveElementType(site.Context, site.Context.Root);
            foreach (var type in _metadata.Types.Where(IsUserAssembly))
            {
                if (rootType != null && !_metadata.IsAssignableTo(type, rootType.FullName)) continue;
                result.Items.Add(new CompletionItem { DisplayText = type.FullName, InsertText = type.FullName, Kind = CompletionKind.Class, DocumentationId = "T:" + type.FullName });
            }
        }

        private void AddExtensionNames(Site site, List<CompletionItem> items)
        {
            var context = site.Context;
            var (prefix, _) = XamlAnalyzer.SplitName(site.Token);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string name, XamlType? type, int priority)
            {
                if (!seen.Add(name)) return;
                items.Add(new CompletionItem
                {
                    DisplayText = name,
                    InsertText = name,
                    Kind = CompletionKind.MarkupExtension,
                    Detail = "markup extension",
                    DocumentationId = type == null ? null : "T:" + type.FullName,
                    Priority = priority,
                });
            }

            foreach (var name in KnownExtensions) Add(name, _analyzer.FindExtensionType(context, name), 1);
            foreach (var pair in context.Namespaces)
            {
                if (pair.Value == XamlMetadata.XamlNamespace)
                {
                    foreach (var name in XamlExtensions) Add(pair.Key + ":" + name, null, 3);
                    continue;
                }
                foreach (var type in _metadata.GetTypes(pair.Value))
                {
                    if (type.IsAbstract || !type.Name.EndsWith("Extension", StringComparison.Ordinal) || type.Name.Length <= "Extension".Length) continue;
                    var name = type.Name.Substring(0, type.Name.Length - "Extension".Length);
                    Add(pair.Key.Length == 0 ? name : pair.Key + ":" + name, type, 4);
                }
            }
            _ = prefix;
        }

        private void AddExtensionParameters(Site site, List<CompletionItem> items)
        {
            var type = site.ExtensionType;
            var names = _metadata.GetProperties(type).Where(p => p.HasSetter && !p.IsStatic).ToList();
            if (names.Count == 0 && type != null && type.FullName.IndexOf("Binding", StringComparison.Ordinal) < 0) return;
            if (names.Count > 0)
            {
                foreach (var p in names)
                {
                    var item = PropertyItem(p, p.Name, priority: 6);
                    item.InsertText = p.Name + "=";
                    item.Retrigger = true;
                    items.Add(item);
                }
                return;
            }
            foreach (var name in BindingParameters)
                items.Add(new CompletionItem { DisplayText = name, InsertText = name + "=", Kind = CompletionKind.Property, Retrigger = true, Priority = 6 });
        }

        private void AddValues(Site site, CompletionResult result, string text)
        {
            var typeName = XamlAnalyzer.UnwrapNullable(site.ValueTypeName ?? "");
            var items = result.Items;
            var inExtension = site.Context.Prefix.IndexOf('{') >= 0;

            if (typeName == "System.Boolean")
            {
                items.Add(new CompletionItem { DisplayText = "True", InsertText = "True", Kind = CompletionKind.Keyword });
                items.Add(new CompletionItem { DisplayText = "False", InsertText = "False", Kind = CompletionKind.Keyword });
            }
            var type = _metadata.FindType(typeName);
            if (type != null && type.IsEnum)
            {
                foreach (var v in type.EnumValues)
                    items.Add(new CompletionItem { DisplayText = v, InsertText = v, Kind = CompletionKind.EnumValue, Detail = type.Name, DocumentationId = "F:" + type.FullName + "." + v });
            }
            else if (type != null)
            {
                // Types with named instances of themselves (e.g. FontWeight-like structs, Cursor is handled below).
                foreach (var p in type.Properties.Where(p => p.IsStatic && p.TypeName == type.FullName))
                    items.Add(new CompletionItem { DisplayText = p.Name, InsertText = p.Name, Kind = CompletionKind.EnumValue, Detail = type.Name });
            }

            if (IsBrushOrColor(typeName))
            {
                var colors = _metadata.FindType("Avalonia.Media.Colors");
                if (colors != null)
                {
                    foreach (var p in colors.Properties.Where(p => p.IsStatic))
                        items.Add(new CompletionItem { DisplayText = p.Name, InsertText = p.Name, Kind = CompletionKind.Color, Detail = "color" });
                }
            }
            else if (typeName == "Avalonia.Input.Cursor")
            {
                var cursors = _metadata.FindType("Avalonia.Input.StandardCursorType");
                if (cursors != null)
                {
                    foreach (var v in cursors.EnumValues) items.Add(new CompletionItem { DisplayText = v, InsertText = v, Kind = CompletionKind.EnumValue, Detail = "cursor" });
                }
            }
            else if (typeName == "Avalonia.Controls.GridLength")
            {
                items.Add(new CompletionItem { DisplayText = "Auto", InsertText = "Auto", Kind = CompletionKind.Keyword });
                items.Add(new CompletionItem { DisplayText = "*", InsertText = "*", Kind = CompletionKind.Keyword });
            }

            if (!inExtension)
            {
                WholeValue(site, result);
                if (site.Context.Prefix.Length == 0)
                {
                    // An empty value can also start a markup extension.
                    foreach (var name in new[] { "Binding", "StaticResource", "DynamicResource" })
                    {
                        result.Items.Add(new CompletionItem
                        {
                            DisplayText = "{" + name + "}",
                            InsertText = "{" + name + " }",
                            CaretBackOffset = 1,
                            Retrigger = true,
                            Kind = CompletionKind.MarkupExtension,
                            Detail = "markup extension",
                            Priority = 8,
                        });
                    }
                }
            }
        }

        private static bool IsBrushOrColor(string typeName) =>
            typeName == "Avalonia.Media.IBrush" || typeName == "Avalonia.Media.Brush" || typeName == "Avalonia.Media.Color"
            || typeName == "Avalonia.Media.ISolidColorBrush" || typeName == "Avalonia.Media.IImmutableBrush"
            || typeName == "Avalonia.Media.SolidColorBrush" || typeName == "Avalonia.Media.IPen";

        private XamlType? GetCodeBehindType(XamlContext context)
        {
            var root = context.Root;
            if (root == null) return null;
            foreach (var attribute in root.Attributes)
            {
                var (prefix, local) = XamlAnalyzer.SplitName(attribute.Name);
                if (local == "Class" && prefix != null && _analyzer.GetNamespace(context, prefix) == XamlMetadata.XamlNamespace)
                    return _metadata.FindType(attribute.Value.Trim()) ?? new XamlType
                    {
                        // Not built yet: enough to generate a handler into.
                        Name = attribute.Value.Substring(attribute.Value.LastIndexOf('.') + 1),
                        Namespace = attribute.Value.LastIndexOf('.') < 0 ? "" : attribute.Value.Substring(0, attribute.Value.LastIndexOf('.')),
                    };
            }
            return null;
        }

        private void AddEventHandlers(Site site, CompletionResult result, string text)
        {
            WholeValue(site, result);
            var context = site.Context;
            var codeBehind = GetCodeBehindType(context);
            if (codeBehind == null || site.Event == null) return;

            var existing = new HashSet<string>(codeBehind.Methods.Select(m => m.Name), StringComparer.Ordinal);
            var element = context.Element!;
            var elementName = element.Attributes.FirstOrDefault(a => a.Name == "Name" || a.Name.EndsWith(":Name", StringComparison.Ordinal))?.Value;
            var stem = (string.IsNullOrEmpty(elementName) ? XamlAnalyzer.LocalName(element) : elementName) + "_" + site.Event.Name;
            var name = stem;
            for (var i = 1; existing.Contains(name); i++) name = stem + "_" + i;
            result.Items.Add(new CompletionItem
            {
                DisplayText = "<New Event Handler>",
                InsertText = name,
                Kind = CompletionKind.Event,
                Detail = name,
                Description = "Creates " + name + "(object? sender, " + ShortTypeName(site.Event.ArgsTypeName) + " e) in " + codeBehind.Name,
                Priority = 0,
                NewHandler = new NewEventHandler { ClassName = codeBehind.FullName, MethodName = name, ArgsTypeName = site.Event.ArgsTypeName },
            });

            foreach (var method in codeBehind.Methods.Where(m => m.ParameterTypes.Count == 2 && IsArgsCompatible(m.ParameterTypes[1], site.Event.ArgsTypeName)))
            {
                if (result.Items.Any(i => i.DisplayText == method.Name)) continue;
                result.Items.Add(new CompletionItem { DisplayText = method.Name, InsertText = method.Name, Kind = CompletionKind.Method, Detail = codeBehind.Name });
            }
        }

        private bool IsArgsCompatible(string parameterType, string argsType)
        {
            if (parameterType == argsType || parameterType == "System.EventArgs" || parameterType == "System.Object") return true;
            return _metadata.IsAssignableTo(_metadata.FindType(argsType), parameterType);
        }
    }
}
