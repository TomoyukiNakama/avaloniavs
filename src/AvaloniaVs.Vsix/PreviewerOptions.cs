using System;
using System.ComponentModel;
using System.Linq;
using AvaloniaVs.Previewer;
using Microsoft.VisualStudio.Shell;

namespace AvaloniaVs
{
    /// <summary>What a XAML document shows: the official extension's Design / Split / Source views.</summary>
    public enum DocumentView
    {
        Split,
        Design,
        Source,
    }

    /// <summary>Horizontal: preview beside the text. Vertical: preview below (or above) the text.</summary>
    public enum SplitOrientation
    {
        Horizontal,
        Vertical,
    }

    public enum ZoomPreset
    {
        /// <summary>Shrinks the design to fit the pane, never enlarges it.</summary>
        Fit,
        FitWidth,
        FitAll,
        Zoom50,
        Zoom75,
        Zoom100,
        Zoom125,
        Zoom150,
        Zoom200,
    }

    public enum LogVerbosity
    {
        Debug,
        Information,
        Warning,
        None,
    }

    /// <summary>Tools → Options → Avalonia → Previewer. Mirrors AvaloniaRider's project settings page.</summary>
    public sealed class PreviewerOptions : DialogPage
    {
        public static readonly PreviewerOptions Defaults = new PreviewerOptions();

        [Category("General")]
        [DisplayName("Enable previewer")]
        [Description("Show the Avalonia previewer next to .axaml files.")]
        [DefaultValue(true)]
        public bool Enabled { get; set; } = true;

        [Category("Layout")]
        [DisplayName("Default document view")]
        [Description("Split: text and preview. Design: preview only. Source: text only (the preview can be shown again from the strip at the edge).")]
        [DefaultValue(DocumentView.Split)]
        public DocumentView DefaultView { get; set; } = DocumentView.Split;

        [Category("Layout")]
        [DisplayName("Split orientation")]
        [Description("Horizontal: preview beside the text. Vertical: preview below the text.")]
        [DefaultValue(SplitOrientation.Horizontal)]
        public SplitOrientation Orientation { get; set; } = SplitOrientation.Horizontal;

        [Category("Layout")]
        [DisplayName("Swapped")]
        [Description("Put the preview before the text (left of it, or above it) instead of after it.")]
        [DefaultValue(false)]
        public bool Swapped { get; set; }

        [Category("Layout")]
        [DisplayName("Preview size (%)")]
        [Description("Share of the editor taken by the preview pane in split view, 10-90. Updated when you drag the splitter.")]
        [DefaultValue(45)]
        public int PaneSizePercent { get; set; } = 45;

        [Category("Layout")]
        [DisplayName("Default zoom")]
        [Description("Fit: shrink the design to fit the pane. FitWidth: scale it to the pane width. FitAll: scale it to fill the pane.")]
        [DefaultValue(ZoomPreset.Fit)]
        public ZoomPreset DefaultZoom { get; set; } = ZoomPreset.Fit;

        [Category("Editor")]
        [DisplayName("Show XAML diagnostics")]
        [Description("Underline unknown types, properties and values, bad Grid positions and similar problems in XAML, list them in the Error List and offer fixes and refactorings in the light bulb.")]
        [DefaultValue(true)]
        public bool ShowDiagnostics { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Show breadcrumb bar")]
        [Description("Show the elements around the caret (and the Outline / Toolbox links) above the XAML editor. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowBreadcrumb { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Show style indicators")]
        [Description("Show an \"S\" after elements that a style of the same document selects; its tooltip lists the styles. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowStyleIndicators { get; set; } = true;

        [Category("Editor")]
        [DisplayName("XAML colour scheme")]
        [Description("Colours of XAML documents. Editor: Visual Studio's XML colours. Avalonia: elements, properties, attached properties, " +
                     "events and directives each in their own colour. Classic: the colours of Visual Studio's XAML editor.")]
        [DefaultValue(AvaloniaVs.LanguageService.XamlColorScheme.Editor)]
        public AvaloniaVs.LanguageService.XamlColorScheme ColorScheme
        {
            get => _colorScheme;
            set
            {
                if (_colorScheme == value) return;
                _colorScheme = value;
                // Open editors switch right away (whether set in Tools > Options or through automation).
                if (!ReferenceEquals(this, Defaults)) AvaloniaVs.Language.XamlColorSchemeHost.OnOptionsChanged();
            }
        }

        private AvaloniaVs.LanguageService.XamlColorScheme _colorScheme = AvaloniaVs.LanguageService.XamlColorScheme.Editor;

        [Category("Editor")]
        [DisplayName("Show colour swatches")]
        [Description("Show a small colour swatch in front of colour values in XAML. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowColorSwatches { get; set; } = true;

        [Category("General")]
        [DisplayName("Minimum log verbosity")]
        [Description("What is written to the \"Avalonia Previewer\" output pane. Debug includes the designer host's own output. " +
                     "The log file in %TEMP%\\avaloniavs always gets everything.")]
        [DefaultValue(LogVerbosity.Information)]
        public LogVerbosity LogVerbosity { get; set; } = LogVerbosity.Information;

        [Category("Process")]
        [DisplayName("Previewer method")]
        [Description("AvaloniaRemote: the preview is drawn next to the editor. Html: the previewer serves the preview as a " +
                     "web page, opened in your browser. Takes effect when the previewer restarts.")]
        [DefaultValue(PreviewerMethod.AvaloniaRemote)]
        public PreviewerMethod Method { get; set; } = PreviewerMethod.AvaloniaRemote;

        [Category("Process")]
        [DisplayName("Developer mode")]
        [Description("Show a \"Debug\" button that restarts the previewer and attaches the Visual Studio debugger to it, " +
                     "so breakpoints in the previewed app (App, design-time data, converters, controls) are hit.")]
        [DefaultValue(false)]
        public bool DeveloperMode { get; set; }

        [Category("Process")]
        [DisplayName("FPS limit")]
        [Description("Maximum preview frames per second; 0 = unlimited. Lower it to reduce the previewer's CPU usage, " +
                     "e.g. for designs with running animations.")]
        [DefaultValue(0)]
        public int FpsLimit { get; set; }

        [Category("Process")]
        [DisplayName("Use shadow copy")]
        [Description("Run the previewer from a copy of the output directory so it never locks your build output. " +
                     "When disabled, the previewer is stopped for the duration of each build.")]
        [DefaultValue(true)]
        public bool UseShadowCopy { get; set; } = true;

        [Category("Process")]
        [DisplayName("Shadow copy folder")]
        [Description("Where the shadow copies are created (environment variables such as %LOCALAPPDATA% are expanded). " +
                     "Empty: %TEMP%\avaloniavs-previewer-shadow. Change it when a security policy forbids running code from %TEMP%.")]
        [DefaultValue("")]
        public string ShadowCopyFolder { get; set; } = "";

        [Category("Process")]
        [DisplayName("Ctrl+Click helper (startup hook)")]
        [Description("Load AvaloniaVs.DesignerHook.dll into the previewer through DOTNET_STARTUP_HOOKS so that Ctrl+Click in the " +
                     "preview moves the caret to the element. Turn it off if a security policy blocks the dll or flags startup hooks; " +
                     "the preview keeps working without Ctrl+Click. The Debug button still uses it for that one session.")]
        [DefaultValue(true)]
        public bool EnableDesignerHook { get; set; } = true;

        [Category("Process")]
        [DisplayName("Working directory")]
        [Description("OutputDirectory: the runnable project's $(TargetDir). SolutionDirectory: the folder of the .sln.")]
        [DefaultValue(WorkingDirectoryKind.OutputDirectory)]
        public WorkingDirectoryKind WorkingDirectory { get; set; } = WorkingDirectoryKind.OutputDirectory;

        [Category("Theme")]
        [DisplayName("Default theme")]
        [Description("Theme variant injected into previewed documents by default.")]
        [DefaultValue(PreviewerTheme.None)]
        public PreviewerTheme DefaultTheme { get; set; } = PreviewerTheme.None;

        [Category("Theme")]
        [DisplayName("Applicable root elements")]
        [Description("Comma-separated root element names the theme is injected into.")]
        [DefaultValue("Window,UserControl")]
        public string ThemeApplicableTags { get; set; } = "Window,UserControl";

        [Category("Theme")]
        [DisplayName("Light theme style")]
        public string LightThemeStyle { get; set; } = ThemeInjectionSettings.DefaultLightThemeStyle;

        [Category("Theme")]
        [DisplayName("Dark theme style")]
        public string DarkThemeStyle { get; set; } = ThemeInjectionSettings.DefaultDarkThemeStyle;

        public ThemeInjectionSettings CreateThemeSettings(PreviewerTheme theme) => new ThemeInjectionSettings
        {
            Theme = theme,
            ApplicableTags = (ThemeApplicableTags ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray(),
            LightThemeStyle = LightThemeStyle,
            DarkThemeStyle = DarkThemeStyle,
        };
    }

    public enum WorkingDirectoryKind
    {
        OutputDirectory,
        SolutionDirectory,
    }
}
