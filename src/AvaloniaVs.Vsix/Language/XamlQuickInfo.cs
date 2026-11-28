using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Utilities;

namespace AvaloniaVs.Language
{
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [Name("Avalonia XAML quick info")]
    [ContentType("text")]
    [Order(Before = "Default Quick Info Presenter")]
    internal sealed class XamlQuickInfoSourceProvider : IAsyncQuickInfoSourceProvider
    {
        public IAsyncQuickInfoSource? TryCreateQuickInfoSource(ITextBuffer textBuffer)
        {
            var language = XamlDocumentLanguage.TryGet(textBuffer);
            return language == null ? null : new XamlQuickInfoSource(textBuffer, language);
        }
    }

    internal sealed class XamlQuickInfoSource : IAsyncQuickInfoSource
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlDocumentLanguage _language;

        public XamlQuickInfoSource(ITextBuffer buffer, XamlDocumentLanguage language)
        {
            _buffer = buffer;
            _language = language;
        }

        public async Task<QuickInfoItem?> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
        {
            var snapshot = _buffer.CurrentSnapshot;
            var point = session.GetTriggerPoint(snapshot);
            if (point == null) return null;

            var service = await _language.GetServiceAsync(cancellationToken).ConfigureAwait(false);
            var info = service.GetQuickInfo(snapshot.GetText(), point.Value.Position);
            if (info == null || info.Start + info.Length > snapshot.Length) return null;

            var summary = _language.Documentation?.GetSummary(info.DocumentationId);
            var span = snapshot.CreateTrackingSpan(info.Start, info.Length, SpanTrackingMode.EdgeInclusive);
            if (info.Visual == null) return new QuickInfoItem(span, CreateContent(info.Signature, summary, info.Notes));

            // Grid cell, Thickness, path data or image: WPF elements, so build them on the UI thread.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var content = (ContainerElement)CreateContent(info.Signature, summary, info.Notes);
            var picture = XamlValueVisuals.Create(info.Visual, _language.FilePath);
            if (picture == null) return new QuickInfoItem(span, content);
            return new QuickInfoItem(span, new ContainerElement(ContainerElementStyle.Stacked, content.Elements.Concat(new object[] { picture })));
        }

        /// <summary>Signature, documentation summary and notes stacked the way C# tooltips are.</summary>
        public static object CreateContent(string signature, string? summary, IEnumerable<string> notes)
        {
            var elements = new List<object>
            {
                new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.Identifier, signature)),
            };
            if (!string.IsNullOrEmpty(summary))
                elements.Add(new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.NaturalLanguage, summary!)));
            foreach (var note in notes)
            {
                if (note.Length > 0)
                    elements.Add(new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.Comment, note)));
            }
            return new ContainerElement(ContainerElementStyle.Stacked, elements);
        }

        public void Dispose()
        {
        }
    }
}
