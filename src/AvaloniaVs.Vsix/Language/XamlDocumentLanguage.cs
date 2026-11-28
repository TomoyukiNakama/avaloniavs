using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaVs.Editor;
using AvaloniaVs.LanguageService;
using AvaloniaVs.LanguageService.Metadata;
using AvaloniaVs.Services;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

namespace AvaloniaVs.Language
{
    /// <summary>
    /// Language features of one Avalonia XAML document: finds the output directory of the app that hosts it, loads the
    /// metadata from there (shared between documents, reloaded after builds) and exposes the editor-independent
    /// <see cref="XamlLanguageService"/>.
    /// </summary>
    internal sealed class XamlDocumentLanguage
    {
        private static readonly XamlLanguageService EmptyService = new XamlLanguageService(XamlMetadata.Empty);
        private static readonly object CacheLock = new object();

        /// <summary>One metadata load at a time: completion, diagnostics and the taggers all ask at once when a document opens.</summary>
        private static readonly AsyncSemaphore LoadGate = new AsyncSemaphore(1);
        private static readonly Dictionary<string, CacheEntry> Cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private sealed class CacheEntry
        {
            public string Stamp = "";
            public XamlLanguageService Service = EmptyService;
            public DocumentationProvider? Documentation;
            public DateTime CheckedUtc;
        }

        private readonly string _filePath;
        private readonly AsyncSemaphore _resolveLock = new AsyncSemaphore(1);
        private string? _targetDirectory;
        private DateTime _resolvedUtc = DateTime.MinValue;
        private IReadOnlyList<string> _sourceDirectories = Array.Empty<string>();

        private XamlDocumentLanguage(string filePath)
        {
            _filePath = filePath;
            SolutionMonitor.ProjectsChanged += (_, __) => _resolvedUtc = DateTime.MinValue;
        }

        public string FilePath => _filePath;

        /// <summary>Project directories of the solution, searched for C# declarations by go-to-definition.</summary>
        public IReadOnlyList<string> SourceDirectories => _sourceDirectories;

        /// <summary>Returns the language object of an Avalonia XAML buffer, or null for any other document.</summary>
        public static XamlDocumentLanguage? TryGet(ITextBuffer buffer)
        {
            if (buffer.Properties.TryGetProperty(typeof(XamlDocumentLanguage), out XamlDocumentLanguage existing)) return existing;
            if (!buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) || document?.FilePath == null) return null;
            if (!PreviewMarginProviderBase.IsAvaloniaXaml(document.FilePath, buffer)) return null;
            var created = new XamlDocumentLanguage(document.FilePath);
            buffer.Properties[typeof(XamlDocumentLanguage)] = created;
            OutputLog.Write(LogVerbosity.Debug, $"{Path.GetFileName(document.FilePath)}: language service attached (content type {buffer.ContentType.TypeName})");
            created.BeginLoad();
            return created;
        }

        /// <summary>The service if its metadata is already loaded; otherwise one that only knows the document itself.</summary>
        public XamlLanguageService CurrentService
        {
            get
            {
                var directory = _targetDirectory;
                if (directory != null)
                {
                    lock (CacheLock)
                    {
                        if (Cache.TryGetValue(directory, out var entry)) return entry.Service;
                    }
                }
                return EmptyService;
            }
        }

        public bool IsLoaded => !ReferenceEquals(CurrentService, EmptyService);

        public DocumentationProvider? Documentation
        {
            get
            {
                var directory = _targetDirectory;
                if (directory == null) return null;
                lock (CacheLock) return Cache.TryGetValue(directory, out var entry) ? entry.Documentation : null;
            }
        }

        public void BeginLoad() =>
            ThreadHelper.JoinableTaskFactory.RunAsync(() => GetServiceAsync(CancellationToken.None)).FileAndForget("avaloniavs/language/load");

        /// <summary>Loads (or refreshes after a build) the metadata and returns the service.</summary>
        public async Task<XamlLanguageService> GetServiceAsync(CancellationToken cancellationToken)
        {
            try
            {
                using (await _resolveLock.EnterAsync(cancellationToken))
                {
                    if (_targetDirectory == null || DateTime.UtcNow - _resolvedUtc > TimeSpan.FromSeconds(30))
                    {
                        await ResolveAsync(cancellationToken);
                        _resolvedUtc = DateTime.UtcNow;
                    }
                }
                var directory = _targetDirectory;
                if (directory == null) return EmptyService;

                await TaskScheduler.Default;
                CacheEntry entry;
                lock (CacheLock)
                {
                    if (!Cache.TryGetValue(directory, out entry)) Cache[directory] = entry = new CacheEntry();
                    // Looking at the files on every keystroke would be wasteful.
                    if (!ReferenceEquals(entry.Service, EmptyService) && DateTime.UtcNow - entry.CheckedUtc < TimeSpan.FromSeconds(3)) return entry.Service;
                }
                using var gate = await LoadGate.EnterAsync(cancellationToken);
                lock (CacheLock)
                {
                    // Someone else may have loaded it while we were waiting.
                    if (!ReferenceEquals(entry.Service, EmptyService) && DateTime.UtcNow - entry.CheckedUtc < TimeSpan.FromSeconds(3)) return entry.Service;
                }
                var stamp = MetadataLoader.GetStamp(directory);
                lock (CacheLock)
                {
                    entry.CheckedUtc = DateTime.UtcNow;
                    if (stamp == entry.Stamp && !ReferenceEquals(entry.Service, EmptyService)) return entry.Service;
                }
                if (BuildMonitor.IsBuilding && !ReferenceEquals(entry.Service, EmptyService)) return entry.Service; // files are in flux

                var watch = System.Diagnostics.Stopwatch.StartNew();
                var metadata = MetadataLoader.Load(directory);
                var count = metadata.Types.Count();
                if (count == 0)
                {
                    OutputLog.Write(LogVerbosity.Debug, $"{Path.GetFileName(_filePath)}: no assemblies in {directory} yet (build the project for XAML completion)");
                    return entry.Service;
                }
                var service = new XamlLanguageService(metadata) { StyledElsewhere = ProjectStyleScanner.ForDocument(_filePath).Get };
                lock (CacheLock)
                {
                    entry.Service = service;
                    entry.Documentation = DocumentationProvider.For(metadata);
                    entry.Stamp = stamp;
                }
                OutputLog.Write($"{Path.GetFileName(_filePath)}: XAML metadata loaded from {directory} ({count} types, {watch.ElapsedMilliseconds} ms)");
                return service;
            }
            catch (OperationCanceledException)
            {
                return CurrentService;
            }
            catch (Exception ex)
            {
                OutputLog.Write($"{Path.GetFileName(_filePath)}: loading XAML metadata failed: {ex.Message}");
                return CurrentService;
            }
        }

        /// <summary>Finds the output directory of the executable that hosts this document (the previewer's choice).</summary>
        private async Task ResolveAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var xamlProject = ProjectResolver.FindProjectOfFile(_filePath);
            if (xamlProject == null) return;
            _sourceDirectories = ProjectResolver.GetAllProjects().Select(p => p.Directory).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var candidates = ProjectResolver.GetRunnableCandidates(xamlProject);
            var preferred = PreviewController.GetPreferredHost(xamlProject.FilePath);
            var host = candidates.FirstOrDefault(p => string.Equals(p.FilePath, preferred, StringComparison.OrdinalIgnoreCase))
                       ?? candidates.FirstOrDefault() ?? xamlProject;
            string? directory = null;
            try
            {
                var parameters = await ProjectResolver.CreateParametersAsync(host, xamlProject, AvaloniaVsPackage.Options, cancellationToken);
                directory = parameters.TargetDir;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                directory = host.GetProperty("TargetDir");
            }
            if (!string.IsNullOrEmpty(directory)) _targetDirectory = Path.GetFullPath(directory);
        }
    }
}
