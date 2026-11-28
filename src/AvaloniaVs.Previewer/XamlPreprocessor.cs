using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AvaloniaVs.Previewer
{
    /// <summary>A design-time size forced onto the previewed root (form factor presets).</summary>
    public readonly struct DesignSize
    {
        public DesignSize(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public int Width { get; }
        public int Height { get; }
        public DesignSize Rotated => new DesignSize(Height, Width);
        public override string ToString() => $"{Width}×{Height}";
    }

    /// <summary>Everything done to the document text before it is sent to the designer.</summary>
    public static class XamlPreprocessor
    {
        public const string AvaloniaNamespace = "https://github.com/avaloniaui";

        public static XamlSourceMap Prepare(string xaml, ThemeInjectionSettings theme, DesignSize? designSize)
        {
            var builder = new XamlSourceMap.Builder(xaml);
            if (designSize != null) ApplyDesignSize(builder, designSize.Value);
            ThemeInjection.Apply(builder, theme);
            return builder.Build();
        }

        /// <summary>
        /// Overrides the root's design size: existing d:DesignWidth/d:DesignHeight/Design.Width/Design.Height
        /// attributes are blanked out and Design.Width/Design.Height are added to the root start tag.
        /// </summary>
        internal static bool ApplyDesignSize(XamlSourceMap.Builder builder, DesignSize size)
        {
            var root = RootTag.Parse(builder.Original);
            if (root == null) return false;

            // Design is in the Avalonia namespace: use whatever prefix the document binds it to.
            var avalonia = root.Attributes.FirstOrDefault(a =>
                (a.Name == "xmlns" || a.Name.StartsWith("xmlns:", StringComparison.Ordinal)) && a.Value == AvaloniaNamespace);
            if (avalonia == null) return false;
            var prefix = avalonia.Name == "xmlns" ? "" : avalonia.Name.Substring("xmlns:".Length) + ":";

            foreach (var attribute in root.Attributes)
            {
                var local = attribute.Name.Substring(attribute.Name.IndexOf(':') + 1);
                if (local == "DesignWidth" || local == "DesignHeight" || local == "Design.Width" || local == "Design.Height")
                    builder.Blank(attribute.Start, attribute.End - attribute.Start);
            }
            builder.Insert(root.AttributesEnd, string.Format(CultureInfo.InvariantCulture,
                " {0}Design.Width=\"{1}\" {0}Design.Height=\"{2}\"", prefix, size.Width, size.Height));
            return true;
        }
    }

    /// <summary>A minimal reader for the document's root start tag.</summary>
    internal sealed class RootTag
    {
        public sealed class Attribute
        {
            public string Name = "";
            public string Value = "";
            public int Start;
            public int End; // after the closing quote
        }

        public int TagStart;
        public string Name = "";
        public List<Attribute> Attributes = new List<Attribute>();

        /// <summary>Offset of the '/' of "/&gt;" or of the '&gt;': where new attributes go.</summary>
        public int AttributesEnd;

        public bool SelfClosing;

        /// <summary>Offset right after the closing '&gt;'.</summary>
        public int TagEnd;

        public static RootTag? Parse(string xaml)
        {
            ThemeInjection.TryFindRootStartTag(xaml, out _, out var tagStart, out _);
            if (tagStart < 0) return null;
            var tag = new RootTag { TagStart = tagStart };
            var i = tagStart + 1;
            var nameStart = i;
            while (i < xaml.Length && !char.IsWhiteSpace(xaml[i]) && xaml[i] != '>' && xaml[i] != '/') i++;
            tag.Name = xaml.Substring(nameStart, i - nameStart);

            while (i < xaml.Length)
            {
                while (i < xaml.Length && char.IsWhiteSpace(xaml[i])) i++;
                if (i >= xaml.Length) return null;
                if (xaml[i] == '>')
                {
                    tag.AttributesEnd = i;
                    tag.TagEnd = i + 1;
                    return tag;
                }
                if (xaml[i] == '/' && i + 1 < xaml.Length && xaml[i + 1] == '>')
                {
                    tag.AttributesEnd = i;
                    tag.SelfClosing = true;
                    tag.TagEnd = i + 2;
                    return tag;
                }

                var attribute = new Attribute { Start = i };
                while (i < xaml.Length && xaml[i] != '=' && !char.IsWhiteSpace(xaml[i]) && xaml[i] != '>' && xaml[i] != '/') i++;
                attribute.Name = xaml.Substring(attribute.Start, i - attribute.Start);
                while (i < xaml.Length && char.IsWhiteSpace(xaml[i])) i++;
                if (i >= xaml.Length || xaml[i] != '=') return null;
                i++;
                while (i < xaml.Length && char.IsWhiteSpace(xaml[i])) i++;
                if (i >= xaml.Length || (xaml[i] != '"' && xaml[i] != '\'')) return null;
                var quote = xaml[i];
                var valueStart = i + 1;
                var valueEnd = xaml.IndexOf(quote, valueStart);
                if (valueEnd < 0) return null;
                attribute.Value = xaml.Substring(valueStart, valueEnd - valueStart);
                attribute.End = valueEnd + 1;
                tag.Attributes.Add(attribute);
                i = valueEnd + 1;
            }
            return null;
        }
    }
}
