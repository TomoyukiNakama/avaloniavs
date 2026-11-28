using AvaloniaVs.LanguageService;
using AvaloniaVs.LanguageService.Metadata;
using Xunit;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>Quick info pictures: Grid cells, Thickness/CornerRadius, path data and images.</summary>
public class ValueVisualTests
{
    private static readonly Lazy<XamlMetadata> SampleMetadata = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var bin = Path.Combine(dir!.FullName, "samples", "SampleApp", "bin", "Debug", "net8.0");
        return File.Exists(Path.Combine(bin, "SampleApp.dll")) ? MetadataLoader.Load(bin) : XamlMetadata.Empty;
    });

    /// <summary>Quick info at the "|" marker (removed from the text).</summary>
    private static QuickInfo? At(string xaml, XamlMetadata? metadata = null)
    {
        var offset = xaml.IndexOf('|');
        return new XamlLanguageService(metadata ?? XamlMetadata.Empty).GetQuickInfo(xaml.Remove(offset, 1), offset);
    }

    private const string Root = "<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">";

    [Fact]
    public void GridRow_ShowsTheCell_WithInlineDefinitions()
    {
        var info = At(Root + "<Grid RowDefinitions=\"Auto,*\" ColumnDefinitions=\"100,2*,Auto\"><Button Grid.Row=\"1\" Grid.Col|umn=\"1\" Grid.ColumnSpan=\"2\"/></Grid></Window>");
        var grid = Assert.IsType<GridVisual>(info?.Visual);
        Assert.Equal(new[] { "Auto", "*" }, grid.Rows);
        Assert.Equal(new[] { "100", "2*", "Auto" }, grid.Columns);
        Assert.Equal(1, grid.Row);
        Assert.Equal(1, grid.Column);
        Assert.Equal(2, grid.ColumnSpan);
        Assert.Equal(1, grid.RowSpan);
    }

    [Fact]
    public void GridRowValue_ShowsTheCell_WithDefinitionElements()
    {
        var info = At(Root + "<Grid><Grid.RowDefinitions><RowDefinition Height=\"Auto\"/><RowDefinition/></Grid.RowDefinitions>" +
                      "<TextBlock Grid.Row=\"|1\"/></Grid></Window>");
        var grid = Assert.IsType<GridVisual>(info?.Visual);
        Assert.Equal(new[] { "Auto", "*" }, grid.Rows);
        Assert.Equal(new[] { "*" }, grid.Columns); // no ColumnDefinitions: one column
        Assert.Equal(1, grid.Row);
        Assert.Equal(0, grid.Column);
        Assert.Contains("row 1, column 0", info!.Signature + string.Join(" ", info.Notes));
    }

    [Fact]
    public void GridDefinitions_ShowTheGridItself()
    {
        var info = At(Root + "<Grid RowDefinitions=\"*,*,*\" ColumnDefinitions=\"A|uto,*\"/></Window>");
        var grid = Assert.IsType<GridVisual>(info?.Visual);
        Assert.Null(grid.Row);
        Assert.Equal("Grid: 3 rows × 2 columns", info!.Signature);
    }

    [Fact]
    public void GridRow_OutsideAGrid_HasNoPicture() =>
        Assert.Null(At(Root + "<StackPanel><Button Grid.Row=\"|1\"/></StackPanel></Window>")?.Visual);

    [Theory]
    [InlineData("4", 4, 4, 4, 4)]
    [InlineData("8,2", 8, 2, 8, 2)]          // horizontal, vertical
    [InlineData("1 2 3 4", 1, 2, 3, 4)]
    public void Margin_IsExpandedToFourSides(string value, double left, double top, double right, double bottom)
    {
        var info = At(Root + "<Button Margin=\"" + value.Insert(1, "|") + "\"/></Window>");
        var t = Assert.IsType<ThicknessVisual>(info?.Visual);
        Assert.Equal(ThicknessKind.Thickness, t.Kind);
        Assert.Equal(new[] { left, top, right, bottom }, t.Values);
    }

    [Fact]
    public void CornerRadius_TwoValues_AreTopAndBottom()
    {
        var info = At(Root + "<Border CornerRadius=\"8,|0\"/></Window>");
        var t = Assert.IsType<ThicknessVisual>(info?.Visual);
        Assert.Equal(ThicknessKind.CornerRadius, t.Kind);
        Assert.Equal(new double[] { 8, 8, 0, 0 }, t.Values);
        Assert.Equal("Top left 8, Top right 8, Bottom right 0, Bottom left 0", t.Describe());
    }

    [Fact]
    public void SetterValue_UsesThePropertyOfTheSetter()
    {
        var info = At(Root + "<Window.Styles><Style Selector=\"Button\"><Setter Property=\"Padding\" Value=\"1|2,4\"/></Style></Window.Styles></Window>");
        var t = Assert.IsType<ThicknessVisual>(info?.Visual);
        Assert.Equal(new double[] { 12, 4, 12, 4 }, t.Values);
    }

    [Theory]
    [InlineData("<Button Margin=\"{Binding |M}\"/>")]       // markup extension
    [InlineData("<Button Margin=\"a|b\"/>")]                // not a number
    [InlineData("<Button Margin=\"1,2,|3\"/>")]             // three values are invalid
    public void InvalidOrDynamicValues_HaveNoPicture(string element) =>
        Assert.Null(At(Root + element + "</Window>")?.Visual);

    [Fact]
    public void PathData_IsDrawn()
    {
        var info = At(Root + "<Path Data=\"M 0 0 L 1|0 10 Z\"/></Window>");
        Assert.Equal("M 0 0 L 10 10 Z", Assert.IsType<GeometryVisual>(info?.Visual).Data);
    }

    [Fact]
    public void StreamGeometryContent_IsDrawn()
    {
        var info = At(Root + "<Window.Resources><StreamGeometry x:Key=\"Icon\">M0,0 L1|0,0 10,10Z</StreamGeometry></Window.Resources></Window>");
        Assert.Equal("M0,0 L10,0 10,10Z", Assert.IsType<GeometryVisual>(info?.Visual).Data);
    }

    [Fact]
    public void ImageSource_IsReported()
    {
        var info = At(Root + "<Image Source=\"/Assets/lo|go.png\"/></Window>");
        Assert.Equal("/Assets/logo.png", Assert.IsType<ImageVisual>(info?.Visual).Source);
    }

    [Fact]
    public void WithMetadata_AnyGeometryOrThicknessPropertyIsRecognised()
    {
        if (SampleMetadata.Value.Types.Count() == 0) return; // samples/SampleApp not built
        // Border.BorderThickness is a Thickness, PathIcon.Data a Geometry, Button.Margin keeps working with the name rule too.
        Assert.IsType<ThicknessVisual>(At(Root + "<Border BorderThickness=\"|2\"/></Window>", SampleMetadata.Value)?.Visual);
        Assert.IsType<GeometryVisual>(At(Root + "<PathIcon Data=\"M|0,0 L4,4\"/></Window>", SampleMetadata.Value)?.Visual);
        // With metadata, the attribute's own quick info (the property signature) stays and the picture is added.
        var info = At(Root + "<Button Mar|gin=\"4\"/></Window>", SampleMetadata.Value);
        Assert.IsType<ThicknessVisual>(info?.Visual);
        Assert.Contains("Margin", info!.Signature);
    }

    [Fact]
    public void ImageSourceResolver_FindsFiles_TheWayAvaloniaDoes()
    {
        var root = Path.Combine(Path.GetTempPath(), "avaloniavs-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var app = Path.Combine(root, "MyApp");
            var lib = Path.Combine(root, "libs", "Shared");
            Directory.CreateDirectory(Path.Combine(app, "Views", "Icons"));
            Directory.CreateDirectory(Path.Combine(app, "Assets"));
            Directory.CreateDirectory(Path.Combine(lib, "Images"));
            File.WriteAllText(Path.Combine(root, "All.sln"), "");
            File.WriteAllText(Path.Combine(app, "MyApp.csproj"), "<Project><PropertyGroup><AssemblyName>My.App</AssemblyName></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(lib, "Shared.csproj"), "<Project />");
            foreach (var f in new[] { Path.Combine(app, "Assets", "logo.png"), Path.Combine(app, "Views", "Icons", "near.png"), Path.Combine(lib, "Images", "x.png") })
                File.WriteAllBytes(f, new byte[] { 1 });
            var xaml = Path.Combine(app, "Views", "MainWindow.axaml");

            Assert.Equal(Path.Combine(app, "Assets", "logo.png"), ImageSourceResolver.Resolve("/Assets/logo.png", xaml));
            Assert.Equal(Path.Combine(app, "Assets", "logo.png"), ImageSourceResolver.Resolve("avares://My.App/Assets/logo.png", xaml));
            Assert.Equal(Path.Combine(app, "Views", "Icons", "near.png"), ImageSourceResolver.Resolve("Icons/near.png", xaml));
            Assert.Equal(Path.Combine(lib, "Images", "x.png"), ImageSourceResolver.Resolve("avares://Shared/Images/x.png", xaml));
            Assert.Null(ImageSourceResolver.Resolve("avares://Unknown/Images/x.png", xaml));
            Assert.Null(ImageSourceResolver.Resolve("/Assets/missing.png", xaml));
            Assert.Null(ImageSourceResolver.Resolve("https://example.com/a.png", xaml));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
