using Xunit;

namespace AvaloniaVs.Previewer.Tests;

public class HostProjectSelectorTests
{
    private static ProjectDescriptor P(string name, bool exe = false, bool avalonia = false, bool test = false, params string[] refs) => new()
    {
        FilePath = $@"C:\repo\{name}\{name}.csproj",
        Name = name,
        IsExecutable = exe,
        UsesAvalonia = avalonia,
        IsTestProject = test,
        ProjectReferences = refs.Select(r => $@"C:\repo\{r}\{r}.csproj").ToList(),
    };

    private static string Path(string name) => $@"C:\repo\{name}\{name}.csproj";

    [Fact]
    public void MultiHeadSolution_PicksTheDesktopApp()
    {
        // Same shape as a typical Avalonia "cross-platform" template: shared UI library + per-platform heads.
        var projects = new[]
        {
            P("MyApp.Contracts"),
            P("MyApp.App.Tests", exe: true, avalonia: true, test: true, "MyApp.App"), // Avalonia.Headless tests
            P("MyApp.App", avalonia: false, refs: new[] { "MyApp.Client" }),
            P("MyApp.Client", refs: new[] { "MyApp.Contracts" }),
            P("MyApp.App.Wpf", exe: true),
            P("MyApp.App.Desktop", exe: true, avalonia: true, test: false, "MyApp.App"),
        };

        var ranked = HostProjectSelector.Rank(projects, Path("MyApp.App"), startupProjectPath: Path("MyApp.Contracts"));

        Assert.Equal(new[] { "MyApp.App.Desktop", "MyApp.App.Tests" }, ranked.Select(p => p.Name));
    }

    [Fact]
    public void XamlInsideTheAppItself_PrefersThatApp()
    {
        var projects = new[]
        {
            P("Other", exe: true, avalonia: true),
            P("App", exe: true, avalonia: true),
        };
        Assert.Equal("App", HostProjectSelector.Rank(projects, Path("App"), Path("Other")).First().Name);
    }

    [Fact]
    public void TransitiveReferences_Count_AndStartupBreaksTies()
    {
        var projects = new[]
        {
            P("Controls"),
            P("Views", refs: new[] { "Controls" }),
            P("Unrelated", exe: true, avalonia: true),
            P("Head1", exe: true, avalonia: true, test: false, "Views"),
            P("Head2", exe: true, avalonia: true, test: false, "Views"),
        };

        var ranked = HostProjectSelector.Rank(projects, Path("Controls"), Path("Head2")).Select(p => p.Name).ToList();

        Assert.Equal(new[] { "Head2", "Head1", "Unrelated" }, ranked);
    }

    [Fact]
    public void ReferenceCycles_DoNotHang()
    {
        var projects = new[]
        {
            P("A", refs: new[] { "B" }),
            P("B", refs: new[] { "A" }),
            P("Head", exe: true, avalonia: true, test: false, "A"),
        };
        Assert.Single(HostProjectSelector.Rank(projects, Path("Lib"), null));
    }

    [Fact]
    public void ReadsProjectReferencesFromTheProjectFile()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avaloniavs-tests", Guid.NewGuid().ToString("N"), "Head");
        Directory.CreateDirectory(dir);
        var project = System.IO.Path.Combine(dir, "Head.csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\Lib\Lib.csproj" />
                <ProjectReference Include="$(RepoRoot)\Skipped.csproj" />
                <ProjectReference
                    Include="..\Other\Other.csproj">
                  <Private>false</Private>
                </ProjectReference>
              </ItemGroup>
            </Project>
            """);

        var refs = HostProjectSelector.ReadProjectReferences(project);

        var parent = Directory.GetParent(dir)!.FullName;
        Assert.Equal(new[]
        {
            System.IO.Path.Combine(parent, "Lib", "Lib.csproj"),
            System.IO.Path.Combine(parent, "Other", "Other.csproj"),
        }, refs);
    }
}
