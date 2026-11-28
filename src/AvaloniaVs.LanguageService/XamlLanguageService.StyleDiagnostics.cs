using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    public sealed partial class XamlLanguageService
    {
        public const string UnknownSetterProperty = "AVS011";
        public const string DuplicateKey = "AVS013";
        public const string DuplicateAttribute = "AVS014";
        public const string UnknownSelectorType = "AVS015";

        // A type name in a selector stands at its start, after a combinator (space, '>'), after ',' or '/template/',
        // or inside :is( / :not(. What follows '.', '#' and ':' is a class, a name or a pseudo-class.
        private static readonly Regex SelectorTypeName = new Regex(@"(?:^|[\s>,(/^])(?<name>(?:[A-Za-z_][\w]*\|)?[A-Za-z_]\w*)", RegexOptions.Compiled);
        private static readonly Regex SelectorNoise = new Regex(@"\[[^\]]*\]|:nth-(?:last-)?child\([^)]*\)|/template/", RegexOptions.Compiled);
        private static readonly Regex TargetTypeValue = new Regex(@"^\{\s*x:Type\s+(?<name>[\w:]+)\s*\}$|^(?<name>[\w:]+)$", RegexOptions.Compiled);

        /// <summary>
        /// Checks that need more than one element at a time: types named in selectors, properties named in setters,
        /// resource keys and attributes given twice.
        /// </summary>
        private void AddStyleAndResourceDiagnostics(XamlDocument document, List<XamlDiagnostic> result)
        {
            var text = document.Text;
            foreach (var node in document.Nodes)
            {
                var element = node.Element;
                if (element.Name.Length == 0) continue;

                // The same attribute twice: the XAML compiler refuses the document.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var attribute in element.Attributes)
                {
                    if (attribute.Name.Length == 0 || seen.Add(attribute.Name)) continue;
                    var diagnostic = Report(result, attribute.NameStart, attribute.Name.Length, DiagnosticSeverity.Error, DuplicateAttribute,
                        $"The attribute '{attribute.Name}' is set more than once.");
                    diagnostic.Fixes.Add(RemoveAttribute(element, attribute, $"Remove this {attribute.Name}", text));
                }

                // The same x:Key twice among the resources of one dictionary.
                var xPrefix = node.Namespaces.FirstOrDefault(p => p.Value == XamlMetadata.XamlNamespace).Key;
                if (xPrefix != null && node.Children.Count > 1)
                {
                    var keys = new Dictionary<string, XamlNode>(StringComparer.Ordinal);
                    foreach (var child in node.Children)
                    {
                        var key = child.Element.FindAttribute(xPrefix + ":Key");
                        if (key == null || !key.HasValue || key.Value.Length == 0 || key.Value[0] == '{') continue;
                        if (keys.TryGetValue(key.Value, out var first))
                        {
                            Report(result, key.ValueStart, key.Value.Length, DiagnosticSeverity.Error, DuplicateKey,
                                $"The key '{key.Value}' is already used by the {first.Name} on line {LineOf(text, first.Start)}.");
                        }
                        else keys[key.Value] = child;
                    }
                }

                var local = XamlAnalyzer.LocalName(element);
                if (local == "Style") CheckStyle(node, result);
                else if (local == "ControlTheme") CheckSetters(node, ResolveSelectorType(node, TargetTypeName(element.GetValue("TargetType"))), element.GetValue("TargetType") ?? "", result);
            }
        }

        private static string? TargetTypeName(string? value)
        {
            if (value == null) return null;
            var match = TargetTypeValue.Match(value.Trim());
            return match.Success ? match.Groups["name"].Value.Replace(':', '|') : null;
        }

        /// <summary>The type a selector name ("Button", "controls|Badge") stands for; null when it can't be judged.</summary>
        private XamlType? ResolveSelectorType(XamlNode node, string? name) => ResolveSelectorType(node, name, out _, out _);

        private XamlType? ResolveSelectorType(XamlNode node, string? name, out bool known, out string ns)
        {
            known = false;
            ns = "";
            if (string.IsNullOrEmpty(name)) return null;
            var bar = name!.IndexOf('|');
            var prefix = bar < 0 ? "" : name.Substring(0, bar);
            var local = bar < 0 ? name : name.Substring(bar + 1);
            if (!node.Namespaces.TryGetValue(prefix, out ns!)) return null;
            known = IsKnownNamespace(ns);
            return known ? _metadata.FindType(ns, local) : null;
        }

        private void CheckStyle(XamlNode style, List<XamlDiagnostic> result)
        {
            var selector = style.Element.FindAttribute("Selector");
            if (selector == null || !selector.HasValue || selector.Value.Trim().Length == 0 || selector.Value.TrimStart().StartsWith("{", StringComparison.Ordinal)) return;

            // Blank out what cannot contain type names (keeping the positions).
            var cleaned = SelectorNoise.Replace(selector.Value, m => new string(' ', m.Length));
            XamlType? last = null;
            var names = 0;
            var allResolved = true;
            foreach (Match m in SelectorTypeName.Matches(cleaned))
            {
                var group = m.Groups["name"];
                var name = group.Value;
                names++;
                var type = ResolveSelectorType(style, name, out var known, out var ns);
                if (type != null)
                {
                    last = type;
                    continue;
                }
                allResolved = false;
                if (!known) continue; // an assembly we have not read: can't be judged
                var local = name.Substring(name.IndexOf('|') + 1);
                var diagnostic = Report(result, selector.ValueStart + group.Index + (name.Length - local.Length), local.Length, DiagnosticSeverity.Warning,
                    UnknownSelectorType, $"The selector names the type '{local}', which was not found in '{ns}'.");
                foreach (var candidate in Closest(local, _metadata.GetTypes(ns).Select(t => t.Name)))
                    diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", diagnostic.Start, diagnostic.Length, candidate));
            }

            // The setters apply to what the last compound selects. Only judged for selectors without nesting ("^"),
            // template parts or alternatives: there the target is not simply the last type.
            if (names == 0 || !allResolved || last == null) return;
            if (selector.Value.IndexOf('^') >= 0 || selector.Value.IndexOf(',') >= 0 || selector.Value.IndexOf("/template/", StringComparison.Ordinal) >= 0) return;
            CheckSetters(style, last, selector.Value.Trim(), result);
        }

        private void CheckSetters(XamlNode owner, XamlType? target, string description, List<XamlDiagnostic> result)
        {
            if (target == null) return;
            foreach (var setter in owner.Children)
            {
                if (XamlAnalyzer.LocalName(setter.Element) != "Setter") continue;
                var property = setter.Element.FindAttribute("Property");
                // "Owner.Property" (attached) and "(Owner.Property)" are checked where they are written, not here.
                if (property == null || !property.HasValue || property.Value.Length == 0 || property.Value.IndexOfAny(new[] { '.', '(', '{', ':' }) >= 0) continue;
                if (_metadata.FindProperty(target, property.Value) != null) continue;
                var diagnostic = Report(result, property.ValueStart, property.Value.Length, DiagnosticSeverity.Warning, UnknownSetterProperty,
                    $"'{target.Name}' (selected by '{description}') has no property '{property.Value}'.");
                foreach (var candidate in Closest(property.Value, _metadata.GetProperties(target).Select(p => p.Name)))
                    diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", property.ValueStart, property.Value.Length, candidate));
            }
        }
    }
}
