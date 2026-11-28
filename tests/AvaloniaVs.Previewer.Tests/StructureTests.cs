using AvaloniaVs.LanguageService;
using AvaloniaVs.LanguageService.Metadata;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>Outline, breadcrumb, toolbox and style matches against samples/SampleApp.</summary>
public class StructureTests
{
    private static readonly Lazy<(XamlMetadata Metadata, string DemoView)> Sample = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var sample = Path.Combine(dir!.FullName, "samples", "SampleApp");
        var bin = Path.Combine(sample, "bin", "Debug", "net8.0");
        return (File.Exists(Path.Combine(bin, "SampleApp.dll")) ? MetadataLoader.Load(bin) : XamlMetadata.Empty,
            File.ReadAllText(Path.Combine(sample, "Views", "DemoView.axaml")).Replace("\r\n", "\n"));
    });

    private readonly ITestOutputHelper _out;
    public StructureTests(ITestOutputHelper output) => _out = output;

    private static bool Available => Sample.Value.Metadata.FindType("Avalonia.Controls.Button") != null;
    private static string Xaml => Sample.Value.DemoView;

    [Fact]
    public void Outline_MirrorsTheElementTree()
    {
        var root = XamlLanguageService.GetOutline(Xaml)!;
        Assert.Equal("UserControl", root.Name);
        Assert.Equal(new[] { "Design.DataContext", "UserControl.Resources", "UserControl.Styles", "Grid" }, root.Children.Select(c => c.Name));
        Assert.True(root.Children[0].IsPropertyElement);
        Assert.Equal("SolidColorBrush  [AccentBrush]", root.Children[1].Children.Single().Label);
        Assert.Equal(new[] { "Style  TextBlock.title", "Style  Button:pointerover" }, root.Children[2].Children.Select(c => c.Label));
        Assert.Equal("Setter  FontSize", root.Children[2].Children[0].Children[0].Label);

        var panel = root.Children[3].Children[1];
        Assert.Equal(new[] { "TextBlock", "controls:Badge", "Button  \"OkButton\"" }, panel.Children.Select(c => c.Label));
        var button = panel.Children[2];
        Assert.Equal("<Button x:Name=\"OkButton\"", Xaml.Substring(button.Start, 25));
        Assert.Equal("Button", Xaml.Substring(button.NameStart, 6));
        Assert.EndsWith("/>", Xaml.Substring(button.Start, button.End - button.Start));

        Assert.Null(XamlLanguageService.GetOutline(""));
        Assert.NotNull(XamlLanguageService.GetOutline("<a><b"));
    }

    [Fact]
    public void Breadcrumb_ListsTheEnclosingElements()
    {
        var offset = Xaml.IndexOf("Text=\"{Binding Name}\"", StringComparison.Ordinal);
        Assert.Equal(new[] { "UserControl", "Grid", "ListBox", "ListBox.ItemTemplate", "DataTemplate  vm:PersonViewModel", "TextBlock" },
            XamlLanguageService.GetBreadcrumb(Xaml, offset).Select(n => n.Label));
        Assert.Equal(new[] { "UserControl" }, XamlLanguageService.GetBreadcrumb(Xaml, 3).Select(n => n.Label));
    }

    [Fact]
    public void Toolbox_ListsControls_AndInsertsThem()
    {
        if (!Available) { _out.WriteLine("SKIPPED: build samples/SampleApp first."); return; }
        var service = new XamlLanguageService(Sample.Value.Metadata);
        var items = service.GetToolboxItems();
        _out.WriteLine($"{items.Count} toolbox items");
        Assert.Equal(("Badge", "Project"), (items[0].Name, items[0].Category));
        Assert.Contains(items, i => i.Name == "Button" && i.Category == "Avalonia.Controls");
        Assert.DoesNotContain(items, i => i.Name == "Window" || i.Name == "SolidColorBrush" || i.Name == "MainViewModel");

        string Insert(string xaml, string type, out int caret)
        {
            var at = xaml.IndexOf('|');
            var text = xaml.Remove(at, 1);
            var action = service.CreateElementInsertion(text, at, type, out caret)!;
            Assert.NotNull(action);
            foreach (var edit in action.Edits.OrderByDescending(e => e.Offset)) text = text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
            return text.Insert(caret, "|");
        }

        const string head = "<UserControl xmlns=\"https://github.com/avaloniaui\"\n             xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n";
        Assert.Equal(head + "  <Button| />\n</UserControl>", Insert(head + "  |\n</UserControl>", "Avalonia.Controls.Button", out _));
        // The user's control needs its namespace declared.
        Assert.Equal(head.Replace("xaml\">", "xaml\"\n             xmlns:controls=\"using:SampleApp.Controls\">") + "  <controls:Badge| />\n</UserControl>",
            Insert(head + "  |\n</UserControl>", "SampleApp.Controls.Badge", out _));
        // Not inside a tag.
        Assert.Null(service.CreateElementInsertion(head + "  <Button \n</UserControl>", head.Length + 10, "Avalonia.Controls.Button", out _));
    }

    [Fact]
    public void StyleMatches()
    {
        if (!Available) return;
        var service = new XamlLanguageService(Sample.Value.Metadata);
        var matches = service.GetStyleMatches(Xaml)
            .Select(m => Xaml.Substring(m.ElementStart, m.NameEnd - m.ElementStart) + " ← " + string.Join(" | ", m.Styles.Select(s => s.Selector))).ToArray();
        foreach (var m in matches) _out.WriteLine(m);
        // Only the TextBlock with Classes="title", and the Button (the pseudo-class is a state).
        Assert.Equal(new[] { "<TextBlock ← TextBlock.title", "<Button ← Button:pointerover" }, matches);
        Assert.Equal(new[] { "FontSize = 22", "Foreground = {StaticResource AccentBrush}" }, service.GetStyleMatches(Xaml)[0].Styles[0].Setters);

        const string xaml =
            "<StackPanel xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n" +
            "  <StackPanel.Styles>\n" +
            "    <Style Selector=\":is(Button)\" />\n" +
            "    <Style Selector=\"StackPanel > TextBlock#Title, .hint\" />\n" +
            "    <Style Selector=\"Button /template/ ContentPresenter\" />\n" +
            "  </StackPanel.Styles>\n" +
            "  <ToggleButton />\n  <TextBlock x:Name=\"Title\" />\n  <TextBlock />\n  <Border Classes=\"a hint\" />\n" +
            "</StackPanel>";
        Assert.Equal(new[] { "<ToggleButton", "<TextBlock", "<Border" },
            service.GetStyleMatches(xaml).Select(m => xaml.Substring(m.ElementStart, m.NameEnd - m.ElementStart)));
    }
}
