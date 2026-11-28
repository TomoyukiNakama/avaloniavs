using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvaloniaVs.LanguageService;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Task = System.Threading.Tasks.Task;

namespace AvaloniaVs.Language
{
    /// <summary>What the language service computed for one text snapshot, shared by the taggers of a buffer.</summary>
    internal sealed class XamlSnapshotData
    {
        private readonly XamlDocumentLanguage _language;
        private ITextSnapshot? _tokenSnapshot;
        private List<XamlToken> _tokens = new List<XamlToken>();
        private ITextSnapshot? _allTokenSnapshot;
        private XamlLanguageService? _allTokenService;
        private List<XamlToken> _allTokens = new List<XamlToken>();
        private ITextSnapshot? _colorSnapshot;
        private XamlLanguageService? _colorService;
        private List<XamlColor> _colors = new List<XamlColor>();

        private XamlSnapshotData(XamlDocumentLanguage language) => _language = language;

        public static XamlSnapshotData Get(ITextBuffer buffer, XamlDocumentLanguage language) =>
            buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlSnapshotData), () => new XamlSnapshotData(language));

        public XamlDocumentLanguage Language => _language;

        public List<XamlToken> GetTokens(ITextSnapshot snapshot)
        {
            lock (this)
            {
                if (!ReferenceEquals(_tokenSnapshot, snapshot))
                {
                    _tokens = XamlLanguageService.GetMarkupExtensionTokens(snapshot.GetText());
                    _tokenSnapshot = snapshot;
                }
                return _tokens;
            }
        }

        /// <summary>Every token of the document (for a colour scheme): needs the metadata to tell events from properties.</summary>
        public List<XamlToken> GetAllTokens(ITextSnapshot snapshot)
        {
            var service = _language.CurrentService;
            lock (this)
            {
                if (!ReferenceEquals(_allTokenSnapshot, snapshot) || !ReferenceEquals(_allTokenService, service))
                {
                    _allTokens = service.GetTokens(snapshot.GetText());
                    _allTokenSnapshot = snapshot;
                    _allTokenService = service;
                }
                return _allTokens;
            }
        }

        public List<XamlColor> GetColors(ITextSnapshot snapshot)
        {
            var service = _language.CurrentService;
            lock (this)
            {
                // Named colours need the metadata (is this property a brush?): recompute once it has loaded.
                if (!ReferenceEquals(_colorSnapshot, snapshot) || !ReferenceEquals(_colorService, service))
                {
                    _colors = service.GetColors(snapshot.GetText());
                    _colorSnapshot = snapshot;
                    _colorService = service;
                }
                return _colors;
            }
        }
    }

    // ---------------------------------------------------------------------- markup extension colouring

    /// <summary>
    /// Colours the inside of markup extensions (<c>{Binding Path, Mode=TwoWay}</c>), which the XML editor shows as
    /// one plain attribute value.
    /// </summary>
    [Export(typeof(ITaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(ClassificationTag))]
    internal sealed class XamlMarkupClassifierProvider : ITaggerProvider
    {
        [Import]
        internal IClassificationTypeRegistryService Registry { get; set; } = null!;

        [Import]
        internal IClassificationFormatMapService Formats { get; set; } = null!;

        public ITagger<T>? CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            var language = XamlDocumentLanguage.TryGet(buffer);
            if (language == null) return null;
            try
            {
                XamlColorSchemeHost.Attach(Formats, Registry);
            }
            catch (Exception ex)
            {
                Services.OutputLog.Write("Colour scheme: " + ex.Message);
            }
            return buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlMarkupClassifier),
                () => new XamlMarkupClassifier(buffer, XamlSnapshotData.Get(buffer, language), Registry)) as ITagger<T>;
        }
    }

    internal sealed class XamlMarkupClassifier : ITagger<ClassificationTag>
    {
        private readonly XamlSnapshotData _data;
        private readonly Dictionary<XamlTokenKind, ClassificationTag> _tags = new Dictionary<XamlTokenKind, ClassificationTag>();
        private readonly Dictionary<XamlTokenKind, ClassificationTag> _schemeTags = new Dictionary<XamlTokenKind, ClassificationTag>();
        private readonly ITextBuffer _buffer;
        private readonly Action _schemeChanged;

        public XamlMarkupClassifier(ITextBuffer buffer, XamlSnapshotData data, IClassificationTypeRegistryService registry)
        {
            _data = data;
            _buffer = buffer;
            // With a colour scheme every token gets one of the scheme's own classification types.
            foreach (var pair in XamlSchemeClassifications.Names)
            {
                var schemeType = registry.GetClassificationType(pair.Value);
                if (schemeType != null) _schemeTags[pair.Key] = new ClassificationTag(schemeType);
            }
            _schemeChanged = () =>
            {
                var snapshot = _buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            };
            XamlColorSchemeHost.Subscribe(_schemeChanged);
            // Visual Studio's own XAML colours when the XAML tooling is installed (they follow the theme and the
            // user's Fonts and Colors settings); otherwise ours, which are defined below.
            void Map(XamlTokenKind kind, string preferred, string fallback)
            {
                var type = registry.GetClassificationType(preferred) ?? registry.GetClassificationType(fallback);
                if (type != null) _tags[kind] = new ClassificationTag(type);
            }
            Map(XamlTokenKind.ExtensionName, "XAML Markup Extension Class", XamlClassifications.ExtensionName);
            Map(XamlTokenKind.ParameterName, "XAML Markup Extension Parameter Name", XamlClassifications.ParameterName);
            Map(XamlTokenKind.ParameterValue, "XAML Markup Extension Parameter Value", XamlClassifications.ParameterValue);
            Map(XamlTokenKind.Brace, "XAML Delimiter", XamlClassifications.Delimiter);
            Map(XamlTokenKind.Operator, "XAML Delimiter", XamlClassifications.Delimiter);
        }

        // Tags change with the text (the editor re-queries edited lines itself) and with the colour scheme.
        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        public IEnumerable<ITagSpan<ClassificationTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            // Without a scheme only the inside of markup extensions is coloured (the rest is the XML editor's).
            var scheme = XamlColorSchemeHost.Scheme != XamlColorScheme.Editor;
            var tokens = scheme ? _data.GetAllTokens(snapshot) : _data.GetTokens(snapshot);
            var tags = scheme ? _schemeTags : _tags;
            if (tokens.Count == 0) yield break;
            foreach (var span in spans)
            {
                // Tokens are in document order: binary search for the first one that can intersect.
                int low = 0, high = tokens.Count;
                while (low < high)
                {
                    var mid = (low + high) / 2;
                    if (tokens[mid].Start + tokens[mid].Length <= span.Start) low = mid + 1;
                    else high = mid;
                }
                for (var i = low; i < tokens.Count && tokens[i].Start < span.End; i++)
                {
                    var token = tokens[i];
                    if (token.Start + token.Length > snapshot.Length) yield break;
                    if (tags.TryGetValue(token.Kind, out var tag))
                        yield return new TagSpan<ClassificationTag>(new SnapshotSpan(snapshot, token.Start, token.Length), tag);
                }
            }
        }
    }

    /// <summary>Classification types used when Visual Studio's XAML ones aren't available.</summary>
    internal static class XamlClassifications
    {
        public const string ExtensionName = "avaloniavs.xaml.extension";
        public const string ParameterName = "avaloniavs.xaml.parameter";
        public const string ParameterValue = "avaloniavs.xaml.value";
        public const string Delimiter = "avaloniavs.xaml.delimiter";

#pragma warning disable CS0649, CS0169 // MEF reads these through reflection
        [Export(typeof(ClassificationTypeDefinition))] [Name(ExtensionName)] [BaseDefinition("class name")]
        internal static ClassificationTypeDefinition? ExtensionNameType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(ParameterName)] [BaseDefinition("xml attribute")]
        internal static ClassificationTypeDefinition? ParameterNameType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(ParameterValue)] [BaseDefinition("xml attribute value")]
        internal static ClassificationTypeDefinition? ParameterValueType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Delimiter)] [BaseDefinition("xml delimiter")]
        internal static ClassificationTypeDefinition? DelimiterType;
#pragma warning restore CS0649, CS0169
    }

    // ---------------------------------------------------------------------- inline colour swatches

    /// <summary>Shows a small swatch in front of colour values (<c>Background="SteelBlue"</c>, <c>#80FF0000</c>).</summary>
    [Export(typeof(IViewTaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(IntraTextAdornmentTag))]
    internal sealed class XamlColorSwatchTaggerProvider : IViewTaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextView textView, ITextBuffer buffer) where T : ITag
        {
            if (!ReferenceEquals(textView.TextBuffer, buffer) || !(textView is IWpfTextView)) return null;
            var language = XamlDocumentLanguage.TryGet(buffer);
            if (language == null || !AvaloniaVsPackage.Options.ShowColorSwatches) return null;
            return textView.Properties.GetOrCreateSingletonProperty(typeof(XamlColorSwatchTagger),
                () => new XamlColorSwatchTagger(buffer, XamlSnapshotData.Get(buffer, language))) as ITagger<T>;
        }
    }

    internal sealed class XamlColorSwatchTagger : ITagger<IntraTextAdornmentTag>
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlSnapshotData _data;
        private bool _waitingForMetadata;

        public XamlColorSwatchTagger(ITextBuffer buffer, XamlSnapshotData data)
        {
            _buffer = buffer;
            _data = data;
            _buffer.Changed += OnBufferChanged;
        }

        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        private void OnBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            // A swatch appears or disappears with the value being typed: refresh the edited lines.
            foreach (var change in e.Changes)
            {
                var start = e.After.GetLineFromPosition(change.NewPosition).Start;
                var end = e.After.GetLineFromPosition(change.NewEnd).End;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(start, end)));
            }
        }

        public IEnumerable<ITagSpan<IntraTextAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            if (!_data.Language.IsLoaded) RefreshWhenLoaded();
            var colors = _data.GetColors(snapshot);
            foreach (var span in spans)
            {
                foreach (var color in colors)
                {
                    if (color.Start > span.End) break;
                    if (color.Start < span.Start || color.Start > snapshot.Length) continue;
                    var swatch = new Border
                    {
                        Width = 10,
                        Height = 10,
                        Margin = new Thickness(0, 0, 3, 0),
                        BorderThickness = new Thickness(1),
                        BorderBrush = Brushes.Gray,
                        // Translucent colours over a checkerboard would be nicer; a plain fill reads well enough.
                        Background = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B)),
                        VerticalAlignment = VerticalAlignment.Center,
                        SnapsToDevicePixels = true,
                        ToolTip = $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}",
                    };
                    yield return new TagSpan<IntraTextAdornmentTag>(new SnapshotSpan(snapshot, color.Start, 0),
                        new IntraTextAdornmentTag(swatch, null, PositionAffinity.Successor));
                }
            }
        }

        /// <summary>Colour names are only recognised with metadata: draw again once it is there.</summary>
        private void RefreshWhenLoaded()
        {
            if (_waitingForMetadata) return;
            _waitingForMetadata = true;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await _data.Language.GetServiceAsync(CancellationToken.None);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _waitingForMetadata = false;
                if (!_data.Language.IsLoaded) return;
                var snapshot = _buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            }).FileAndForget("avaloniavs/language/colors");
        }
    }
}
