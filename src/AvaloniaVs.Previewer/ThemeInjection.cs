using System;
using System.Collections.Generic;
using System.Linq;

namespace AvaloniaVs.Previewer
{
    public enum PreviewerTheme
    {
        None,
        Light,
        Dark,
    }

    public sealed class ThemeInjectionSettings
    {
        public PreviewerTheme Theme { get; set; } = PreviewerTheme.None;
        public IReadOnlyCollection<string> ApplicableTags { get; set; } = new[] { "Window", "UserControl" };
        public string LightThemeStyle { get; set; } = DefaultLightThemeStyle;
        public string DarkThemeStyle { get; set; } = DefaultDarkThemeStyle;

        public const string DefaultLightThemeStyle =
            "<Design.DesignStyle>\n    <Style Selector=\"Window\">\n        <Setter Property=\"RequestedThemeVariant\" Value=\"Light\" />\n    </Style>\n</Design.DesignStyle>";

        public const string DefaultDarkThemeStyle =
            "<Design.DesignStyle>\n    <Style Selector=\"Window\">\n        <Setter Property=\"RequestedThemeVariant\" Value=\"Dark\" />\n    </Style>\n</Design.DesignStyle>";
    }

    /// <summary>
    /// Port of AvaloniaRider's ThemeInjection.kt: inserts a design-time style right after the root element's
    /// start tag, so the previewer renders the document using the requested theme variant.
    /// </summary>
    public static class ThemeInjection
    {
        public static string InjectIfNeeded(string xaml, ThemeInjectionSettings settings) =>
            InjectIfNeeded(xaml, settings, out _);

        /// <summary>Like <see cref="InjectIfNeeded(string, ThemeInjectionSettings)"/>; also returns how positions map back.</summary>
        public static string InjectIfNeeded(string xaml, ThemeInjectionSettings settings, out XamlSourceMap map)
        {
            var builder = new XamlSourceMap.Builder(xaml);
            Apply(builder, settings);
            map = builder.Build();
            return map.SentText;
        }

        /// <summary>Adds the theme style to <paramref name="builder"/> when the settings ask for one.</summary>
        internal static bool Apply(XamlSourceMap.Builder builder, ThemeInjectionSettings settings)
        {
            var xaml = builder.Original;
            var style = settings.Theme switch
            {
                PreviewerTheme.Light => settings.LightThemeStyle,
                PreviewerTheme.Dark => settings.DarkThemeStyle,
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(style)) return false;

            if (!TryFindRootStartTag(xaml, out var localName, out var insertionOffset)) return false;
            var tags = settings.ApplicableTags.Select(t => t.Trim()).Where(t => t.Length > 0);
            if (!tags.Contains(localName, StringComparer.Ordinal)) return false;

            builder.Insert(insertionOffset, "\n" + style + "\n");
            return true;
        }

        /// <summary>
        /// Finds the root element's local name and the offset right after its start tag's closing '&gt;'.
        /// Returns false for self-closing roots or malformed input.
        /// </summary>
        internal static bool TryFindRootStartTag(string xaml, out string localName, out int insertionOffset) =>
            TryFindRootStartTag(xaml, out localName, out _, out insertionOffset);

        /// <summary>Also returns the offset of the root element's '&lt;' (even for self-closing roots).</summary>
        internal static bool TryFindRootStartTag(string xaml, out string localName, out int tagStart, out int insertionOffset)
        {
            localName = "";
            tagStart = -1;
            insertionOffset = -1;
            var i = 0;
            while (true)
            {
                i = xaml.IndexOf('<', i);
                if (i < 0 || i + 1 >= xaml.Length) return false;

                if (string.CompareOrdinal(xaml, i, "<!--", 0, 4) == 0)
                {
                    var end = xaml.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (end < 0) return false;
                    i = end + 3;
                    continue;
                }
                if (xaml[i + 1] == '?' || xaml[i + 1] == '!')
                {
                    var end = xaml.IndexOf('>', i);
                    if (end < 0) return false;
                    i = end + 1;
                    continue;
                }
                break;
            }

            tagStart = i;
            var nameStart = i + 1;
            var nameEnd = nameStart;
            while (nameEnd < xaml.Length && !char.IsWhiteSpace(xaml[nameEnd]) && xaml[nameEnd] != '>' && xaml[nameEnd] != '/')
                nameEnd++;
            if (nameEnd == nameStart) return false;
            var qualifiedName = xaml.Substring(nameStart, nameEnd - nameStart);
            var colon = qualifiedName.IndexOf(':');
            localName = colon >= 0 ? qualifiedName.Substring(colon + 1) : qualifiedName;

            char? quote = null;
            for (var j = nameEnd; j < xaml.Length; j++)
            {
                var c = xaml[j];
                if (quote != null)
                {
                    if (c == quote) quote = null;
                }
                else if (c == '"' || c == '\'')
                {
                    quote = c;
                }
                else if (c == '>')
                {
                    if (xaml[j - 1] == '/') return false; // <Root ... /> — nothing to inject into
                    insertionOffset = j + 1;
                    return true;
                }
            }
            return false;
        }
    }
}
