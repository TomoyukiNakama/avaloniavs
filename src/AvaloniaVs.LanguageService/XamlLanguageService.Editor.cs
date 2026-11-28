using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AvaloniaVs.LanguageService.Metadata;

namespace AvaloniaVs.LanguageService
{
    public enum XamlTokenKind
    {
        /// <summary>'{' and '}' of a markup extension.</summary>
        Brace,
        /// <summary>The extension name: Binding, StaticResource, x:Static...</summary>
        ExtensionName,
        /// <summary>A named argument: Mode, Converter...</summary>
        ParameterName,
        /// <summary>An argument value: a binding path, a resource key, an enum value.</summary>
        ParameterValue,
        /// <summary>'=' and ','.</summary>
        Operator,

        // The XML structure (see XamlLanguageService.GetTokens).

        /// <summary>'&lt;', '&lt;/', '&gt;' and '/&gt;'.</summary>
        Delimiter,
        /// <summary>The type of an element; also the owner in "Grid.Row" and "Grid.RowDefinitions".</summary>
        ElementName,
        /// <summary>A namespace prefix with its colon: "controls:".</summary>
        Prefix,
        /// <summary>A property set as an attribute, or the ".Property" of a property element.</summary>
        PropertyName,
        /// <summary>The ".Row" of an attached property attribute.</summary>
        AttachedPropertyName,
        /// <summary>An event attribute.</summary>
        EventName,
        /// <summary>x:Name, d:DesignWidth, xmlns declarations, the XML declaration.</summary>
        Directive,
        /// <summary>A plain attribute value with its quotes (the quotes alone around a markup extension).</summary>
        Value,
        Comment,
    }

    /// <summary>A classified piece of the document (for syntax colouring / semantic tokens).</summary>
    public struct XamlToken
    {
        public int Start;
        public int Length;
        public XamlTokenKind Kind;
    }

    /// <summary>A colour literal in the document (for inline colour swatches).</summary>
    public struct XamlColor
    {
        public int Start;
        public int Length;
        public byte A, R, G, B;
    }

    public sealed partial class XamlLanguageService
    {
        // ------------------------------------------------------------------ markup extension tokens

        /// <summary>
        /// Tokens inside markup extensions (<c>{Binding Path, Mode=TwoWay}</c>). The XML structure itself is left to
        /// the editor's XML colouring; these are the parts XML sees as one opaque attribute value.
        /// </summary>
        public static List<XamlToken> GetMarkupExtensionTokens(string text)
        {
            var tokens = new List<XamlToken>();
            foreach (var element in XamlScanner.ParseElements(text))
            {
                foreach (var attribute in element.Attributes)
                {
                    if (!attribute.HasValue) continue;
                    var value = attribute.Value;
                    var start = 0;
                    while (start < value.Length && char.IsWhiteSpace(value[start])) start++;
                    if (start >= value.Length || value[start] != '{') continue;
                    if (start + 1 < value.Length && value[start + 1] == '}') continue; // "{}" escape: literal text
                    TokenizeExtension(value, start, attribute.ValueStart, tokens);
                }
            }
            return tokens;
        }

        /// <summary>Tokenizes the extension starting at value[index] == '{'; returns the index after its '}'.</summary>
        private static int TokenizeExtension(string value, int index, int baseOffset, List<XamlToken> tokens)
        {
            void Add(int start, int length, XamlTokenKind kind)
            {
                if (length > 0) tokens.Add(new XamlToken { Start = baseOffset + start, Length = length, Kind = kind });
            }

            Add(index, 1, XamlTokenKind.Brace);
            var i = index + 1;
            while (i < value.Length && char.IsWhiteSpace(value[i])) i++;
            var nameStart = i;
            while (i < value.Length && !char.IsWhiteSpace(value[i]) && value[i] != '}' && value[i] != ',') i++;
            Add(nameStart, i - nameStart, XamlTokenKind.ExtensionName);

            while (i < value.Length)
            {
                while (i < value.Length && char.IsWhiteSpace(value[i])) i++;
                if (i >= value.Length) break;
                var c = value[i];
                if (c == '}')
                {
                    Add(i, 1, XamlTokenKind.Brace);
                    return i + 1;
                }
                if (c == ',')
                {
                    Add(i, 1, XamlTokenKind.Operator);
                    i++;
                    continue;
                }
                if (c == '{')
                {
                    i = TokenizeExtension(value, i, baseOffset, tokens);
                    continue;
                }

                // An argument: "Name=Value", or a positional value. Quoted text may contain separators.
                var argumentStart = i;
                var equals = -1;
                var quote = '\0';
                var brackets = 0;
                while (i < value.Length)
                {
                    c = value[i];
                    if (quote != '\0')
                    {
                        if (c == quote) quote = '\0';
                    }
                    else if (c == '\'') quote = c;
                    else if (c == '[' || c == '(') brackets++;
                    else if (c == ']' || c == ')') brackets--;
                    else if (brackets <= 0 && (c == ',' || c == '}' || c == '{')) break;
                    else if (c == '=' && equals < 0 && brackets <= 0) equals = i;
                    i++;
                }
                if (equals >= 0)
                {
                    Add(argumentStart, TrimEnd(value, argumentStart, equals) - argumentStart, XamlTokenKind.ParameterName);
                    Add(equals, 1, XamlTokenKind.Operator);
                    var valueStart = equals + 1;
                    while (valueStart < i && char.IsWhiteSpace(value[valueStart])) valueStart++;
                    Add(valueStart, TrimEnd(value, valueStart, i) - valueStart, XamlTokenKind.ParameterValue);
                }
                else
                {
                    Add(argumentStart, TrimEnd(value, argumentStart, i) - argumentStart, XamlTokenKind.ParameterValue);
                }
            }
            return i;
        }

        private static int TrimEnd(string value, int start, int end)
        {
            while (end > start && char.IsWhiteSpace(value[end - 1])) end--;
            return end;
        }

        // ------------------------------------------------------------------ colours

        /// <summary>
        /// Colour literals in attribute values: <c>#RGB</c>-style values anywhere, colour names only where the
        /// property is a brush or a colour (so that <c>Text="Red"</c> gets no swatch).
        /// </summary>
        public List<XamlColor> GetColors(string text)
        {
            var colors = new List<XamlColor>();
            var elements = XamlScanner.ParseElements(text);
            if (elements.Count == 0) return colors;

            // Namespace prefixes are almost always declared on the root: good enough to resolve property types.
            var context = new XamlContext();
            foreach (var attribute in elements[0].Attributes)
            {
                if (attribute.Name == "xmlns") context.Namespaces[""] = attribute.Value;
                else if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal)) context.Namespaces[attribute.Name.Substring(6)] = attribute.Value;
            }

            foreach (var element in elements)
            {
                foreach (var attribute in element.Attributes)
                {
                    if (!attribute.HasValue || attribute.Value.Length == 0 || attribute.Value.Length > 32) continue;
                    var value = attribute.Value;
                    if (value[0] == '#')
                    {
                        if (ColorTable.TryParseHex(value, out var hex)) colors.Add(Create(attribute, hex));
                        continue;
                    }
                    if (!char.IsLetter(value[0]) || !ColorTable.TryGetNamed(value, out var named)) continue;
                    if (IsColorAttribute(context, element, attribute)) colors.Add(Create(attribute, named));
                }
            }
            return colors;
        }

        private static XamlColor Create(XamlAttribute attribute, uint argb) => new XamlColor
        {
            Start = attribute.ValueStart,
            Length = attribute.ValueEnd - attribute.ValueStart,
            A = (byte)(argb >> 24),
            R = (byte)(argb >> 16),
            G = (byte)(argb >> 8),
            B = (byte)argb,
        };

        private bool IsColorAttribute(XamlContext context, XamlElement element, XamlAttribute attribute)
        {
            string? typeName;
            lock (_analyzer)
            {
                if (XamlAnalyzer.LocalName(element) == "Setter" && attribute.Name == "Value")
                {
                    // The target type needs the enclosing style: judge by the property name instead.
                    var property = element.GetValue("Property") ?? "";
                    return property.EndsWith("Brush", StringComparison.Ordinal) || property.EndsWith("Color", StringComparison.Ordinal)
                           || property == "Background" || property == "Foreground" || property == "Fill" || property == "Stroke";
                }
                typeName = _analyzer.FindAttributeProperty(context, element, attribute.Name)?.TypeName;
            }
            return typeName != null && IsBrushOrColor(XamlAnalyzer.UnwrapNullable(typeName));
        }

        // ------------------------------------------------------------------ snippets

        /// <summary>Multi-line constructs offered in the element list, depending on what encloses the position.</summary>
        private void AddSnippets(Site site, List<CompletionItem> items, string text)
        {
            var context = site.Context;
            var parent = context.Parent;
            if (parent == null || site.NsPrefix != null) return;
            var parentName = XamlAnalyzer.LocalName(parent);
            var indent = LineIndent(text, context.TokenStart);
            var newline = text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            var xPrefix = context.Namespaces.FirstOrDefault(p => p.Value == XamlMetadata.XamlNamespace).Key ?? "x";

            void Add(string display, string body, string description)
            {
                // '|' marks the caret; the leading '<' is already typed.
                var expanded = body.Replace("\n", newline + indent);
                var caret = expanded.IndexOf('|');
                expanded = expanded.Remove(caret, 1);
                items.Add(new CompletionItem
                {
                    DisplayText = display,
                    InsertText = expanded,
                    CaretBackOffset = expanded.Length - caret,
                    Kind = CompletionKind.Snippet,
                    Detail = "snippet",
                    Description = description,
                    Retrigger = caret > 0 && expanded[caret - 1] == '"',
                    Priority = 6,
                });
            }

            var parentType = XamlAnalyzer.IsPropertyElement(parent) ? null : _analyzer.ResolveElementType(context, parent);
            if (_metadata.IsAssignableTo(parentType, "Avalonia.Controls.Grid"))
            {
                Add("Grid.RowDefinitions (rows)", parent.Name + ".RowDefinitions>\n  <RowDefinition Height=\"|Auto\" />\n  <RowDefinition Height=\"*\" />\n</" + parent.Name + ".RowDefinitions>",
                    "Row definitions with an Auto and a star row");
                Add("Grid.ColumnDefinitions (columns)", parent.Name + ".ColumnDefinitions>\n  <ColumnDefinition Width=\"|Auto\" />\n  <ColumnDefinition Width=\"*\" />\n</" + parent.Name + ".ColumnDefinitions>",
                    "Column definitions with an Auto and a star column");
            }
            if (parentName == "Style" || parentName == "ControlTheme")
            {
                Add("Setter (Property, Value)", "Setter Property=\"|\" Value=\"\" />", "A property setter");
            }
            if (parentName == "Styles" || parentName.EndsWith(".Styles", StringComparison.Ordinal) || parentName == "Style")
            {
                Add("Style (Selector, Setter)", "Style Selector=\"|\">\n  <Setter Property=\"\" Value=\"\" />\n</Style>", "A style with one setter");
            }
            if (parentName.EndsWith("Template", StringComparison.Ordinal) || parentName.EndsWith(".DataTemplates", StringComparison.Ordinal))
            {
                Add("DataTemplate (x:DataType)", "DataTemplate " + xPrefix + ":DataType=\"|\">\n  \n</DataTemplate>", "A typed data template");
            }
        }

        private static string LineIndent(string text, int offset)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(offset, text.Length) - 1)) + 1;
            var end = lineStart;
            while (end < text.Length && (text[end] == ' ' || text[end] == '\t')) end++;
            return text.Substring(lineStart, end - lineStart);
        }
    }

    /// <summary>The named colours of Avalonia.Media.Colors (the CSS colour names) and hex colour parsing.</summary>
    public static class ColorTable
    {
        private static readonly Dictionary<string, uint> Named = Build();

        public static bool TryGetNamed(string name, out uint argb) => Named.TryGetValue(name, out argb);

        /// <summary>#RGB, #ARGB, #RRGGBB or #AARRGGBB.</summary>
        public static bool TryParseHex(string text, out uint argb)
        {
            argb = 0;
            if (text.Length < 4 || text[0] != '#') return false;
            var hex = text.Substring(1);
            if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return false;
            switch (hex.Length)
            {
                case 3:
                    argb = 0xFF000000 | Expand(value >> 8) << 16 | Expand(value >> 4) << 8 | Expand(value);
                    return true;
                case 4:
                    argb = Expand(value >> 12) << 24 | Expand(value >> 8) << 16 | Expand(value >> 4) << 8 | Expand(value);
                    return true;
                case 6:
                    argb = 0xFF000000 | value;
                    return true;
                case 8:
                    argb = value;
                    return true;
                default:
                    return false;
            }
        }

        private static uint Expand(uint nibble) => (nibble & 0xF) * 0x11;

        private static Dictionary<string, uint> Build()
        {
            const string data =
                "AliceBlue=F0F8FF AntiqueWhite=FAEBD7 Aqua=00FFFF Aquamarine=7FFFD4 Azure=F0FFFF Beige=F5F5DC Bisque=FFE4C4 Black=000000 " +
                "BlanchedAlmond=FFEBCD Blue=0000FF BlueViolet=8A2BE2 Brown=A52A2A BurlyWood=DEB887 CadetBlue=5F9EA0 Chartreuse=7FFF00 " +
                "Chocolate=D2691E Coral=FF7F50 CornflowerBlue=6495ED Cornsilk=FFF8DC Crimson=DC143C Cyan=00FFFF DarkBlue=00008B " +
                "DarkCyan=008B8B DarkGoldenrod=B8860B DarkGray=A9A9A9 DarkGreen=006400 DarkKhaki=BDB76B DarkMagenta=8B008B " +
                "DarkOliveGreen=556B2F DarkOrange=FF8C00 DarkOrchid=9932CC DarkRed=8B0000 DarkSalmon=E9967A DarkSeaGreen=8FBC8F " +
                "DarkSlateBlue=483D8B DarkSlateGray=2F4F4F DarkTurquoise=00CED1 DarkViolet=9400D3 DeepPink=FF1493 DeepSkyBlue=00BFFF " +
                "DimGray=696969 DodgerBlue=1E90FF Firebrick=B22222 FloralWhite=FFFAF0 ForestGreen=228B22 Fuchsia=FF00FF Gainsboro=DCDCDC " +
                "GhostWhite=F8F8FF Gold=FFD700 Goldenrod=DAA520 Gray=808080 Green=008000 GreenYellow=ADFF2F Honeydew=F0FFF0 HotPink=FF69B4 " +
                "IndianRed=CD5C5C Indigo=4B0082 Ivory=FFFFF0 Khaki=F0E68C Lavender=E6E6FA LavenderBlush=FFF0F5 LawnGreen=7CFC00 " +
                "LemonChiffon=FFFACD LightBlue=ADD8E6 LightCoral=F08080 LightCyan=E0FFFF LightGoldenrodYellow=FAFAD2 LightGray=D3D3D3 " +
                "LightGreen=90EE90 LightPink=FFB6C1 LightSalmon=FFA07A LightSeaGreen=20B2AA LightSkyBlue=87CEFA LightSlateGray=778899 " +
                "LightSteelBlue=B0C4DE LightYellow=FFFFE0 Lime=00FF00 LimeGreen=32CD32 Linen=FAF0E6 Magenta=FF00FF Maroon=800000 " +
                "MediumAquamarine=66CDAA MediumBlue=0000CD MediumOrchid=BA55D3 MediumPurple=9370DB MediumSeaGreen=3CB371 " +
                "MediumSlateBlue=7B68EE MediumSpringGreen=00FA9A MediumTurquoise=48D1CC MediumVioletRed=C71585 MidnightBlue=191970 " +
                "MintCream=F5FFFA MistyRose=FFE4E1 Moccasin=FFE4B5 NavajoWhite=FFDEAD Navy=000080 OldLace=FDF5E6 Olive=808000 " +
                "OliveDrab=6B8E23 Orange=FFA500 OrangeRed=FF4500 Orchid=DA70D6 PaleGoldenrod=EEE8AA PaleGreen=98FB98 PaleTurquoise=AFEEEE " +
                "PaleVioletRed=DB7093 PapayaWhip=FFEFD5 PeachPuff=FFDAB9 Peru=CD853F Pink=FFC0CB Plum=DDA0DD PowderBlue=B0E0E6 " +
                "Purple=800080 Red=FF0000 RosyBrown=BC8F8F RoyalBlue=4169E1 SaddleBrown=8B4513 Salmon=FA8072 SandyBrown=F4A460 " +
                "SeaGreen=2E8B57 SeaShell=FFF5EE Sienna=A0522D Silver=C0C0C0 SkyBlue=87CEEB SlateBlue=6A5ACD SlateGray=708090 Snow=FFFAFA " +
                "SpringGreen=00FF7F SteelBlue=4682B4 Tan=D2B48C Teal=008080 Thistle=D8BFD8 Tomato=FF6347 Turquoise=40E0D0 Violet=EE82EE " +
                "Wheat=F5DEB3 White=FFFFFF WhiteSmoke=F5F5F5 Yellow=FFFF00 YellowGreen=9ACD32";
            var table = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in data.Split(' '))
            {
                var parts = entry.Split('=');
                table[parts[0]] = 0xFF000000 | uint.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            table["Transparent"] = 0x00FFFFFF;
            return table;
        }
    }
}
