using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;
using AvaloniaVs.Previewer.Protocol;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// Checks the item templates and snippets shipped in the VSIX (ports of AvaloniaRider's file and live templates)
/// without Visual Studio: templates are expanded the way VS does and compiled inside a copy of the sample app.
/// </summary>
public class TemplateTests
{
    private static readonly XNamespace Vst = "http://schemas.microsoft.com/developer/vstemplate/2005";
    private static readonly XNamespace Snip = "http://schemas.microsoft.com/VisualStudio/2005/CodeSnippet";
    private readonly ITestOutputHelper _out;

    public TemplateTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }

    private static string TemplatesDir => Path.Combine(RepoRoot, "src", "AvaloniaVs.Vsix", "Templates");

    public static IEnumerable<object[]> ItemTemplates() =>
        Directory.GetDirectories(Path.Combine(TemplatesDir, "ItemTemplates")).Select(d => new object[] { Path.GetFileName(d) });

    /// <summary>Expands a template like "Add New Item" would; returns (target file name, content).</summary>
    private static List<(string File, string Content)> Expand(string templateFolder, string inputName, string rootNamespace)
    {
        var dir = Path.Combine(TemplatesDir, "ItemTemplates", templateFolder);
        var vstemplate = XDocument.Load(Directory.GetFiles(dir, "*.vstemplate").Single());
        var parameters = new Dictionary<string, string>
        {
            ["$fileinputname$"] = inputName,
            ["$safeitemrootname$"] = inputName,
            ["$safeitemname$"] = inputName,
            ["$rootnamespace$"] = rootNamespace,
        };
        var result = new List<(string, string)>();
        foreach (var item in vstemplate.Descendants(Vst + "ProjectItem"))
        {
            var content = File.ReadAllText(Path.Combine(dir, item.Value));
            var target = item.Attribute("TargetFileName")!.Value;
            foreach (var p in parameters)
            {
                content = content.Replace(p.Key, p.Value);
                target = target.Replace(p.Key, p.Value);
            }
            Assert.DoesNotMatch(@"\$[a-z]+\$", content); // every parameter is one VS knows
            result.Add((target, content));
        }
        return result;
    }

    [Theory]
    [MemberData(nameof(ItemTemplates))]
    public void ItemTemplate_IsWellFormed(string folder)
    {
        var dir = Path.Combine(TemplatesDir, "ItemTemplates", folder);
        var doc = XDocument.Load(Directory.GetFiles(dir, "*.vstemplate").Single());
        var data = doc.Root!.Element(Vst + "TemplateData")!;
        Assert.StartsWith("Avalonia ", data.Element(Vst + "Name")!.Value);
        Assert.Equal("CSharp", data.Element(Vst + "ProjectType")!.Value);
        Assert.True(File.Exists(Path.Combine(dir, data.Element(Vst + "Icon")!.Value)));
        var items = doc.Descendants(Vst + "ProjectItem").ToList();
        Assert.NotEmpty(items);
        foreach (var item in items) Assert.True(File.Exists(Path.Combine(dir, item.Value)), item.Value);

        foreach (var (file, content) in Expand(folder, "Sample1", "My.App.Views"))
            if (file.EndsWith(".axaml")) XDocument.Parse(content); // valid XML
    }

    [Fact]
    public void Snippets_DeclareEveryPlaceholder()
    {
        var files = Directory.GetFiles(Path.Combine(TemplatesDir, "Snippets", "CSharp"), "*.snippet");
        Assert.Equal(
            new[] { "attachedAvaloniaProperty", "avaloniaRoutedEvent", "directProperty", "styledProperty" },
            files.Select(Path.GetFileNameWithoutExtension).OrderBy(n => n));
        foreach (var file in files)
        {
            var doc = XDocument.Load(file);
            Assert.Equal(Path.GetFileNameWithoutExtension(file), doc.Descendants(Snip + "Shortcut").Single().Value);
            var declared = doc.Descendants(Snip + "ID").Select(e => e.Value).ToHashSet();
            var code = doc.Descendants(Snip + "Code").Single().Value;
            var used = Regex.Matches(code, @"\$(\w+)\$").Select(m => m.Groups[1].Value).Where(n => n != "end" && n != "selected").ToHashSet();
            Assert.True(used.SetEquals(declared), $"{Path.GetFileName(file)}: used {string.Join(",", used)} declared {string.Join(",", declared)}");
        }
    }

    /// <summary>
    /// Expands every item template and every snippet (with default values) into a copy of samples/SampleApp, builds it,
    /// and renders the generated UserControl through the real designer host.
    /// </summary>
    [Fact]
    public async Task TemplatesAndSnippets_CompileAndPreview()
    {
        var work = Path.Combine(Path.GetTempPath(), "avaloniavs-template-test", Guid.NewGuid().ToString("N"));
        CopyDirectory(Path.Combine(RepoRoot, "samples", "SampleApp"), work);
        try
        {
            var generated = Path.Combine(work, "Generated");
            Directory.CreateDirectory(generated);
            foreach (var folder in ItemTemplates().Select(o => (string)o[0]))
            {
                var name = folder.Replace("Avalonia", "Gen");
                foreach (var (file, content) in Expand(folder, name, "SampleApp.Generated"))
                    File.WriteAllText(Path.Combine(generated, file), content);
            }
            File.WriteAllText(Path.Combine(generated, "SnippetHost.cs"), BuildSnippetHost());

            var (exit, output) = Run("dotnet", $"build \"{Path.Combine(work, "SampleApp.csproj")}\" -nologo -v q -p:TreatWarningsAsErrors=false");
            _out.WriteLine(output);
            Assert.True(exit == 0, "generated code doesn't compile:\n" + output);

            // Preview the generated UserControl.
            var bin = Directory.GetDirectories(Path.Combine(work, "bin", "Debug")).Single();
            var parameters = new PreviewerParameters
            {
                Runtime = PreviewerRuntime.NetCore,
                PreviewerPath = Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia"),
                        "Avalonia.Designer.HostApp.dll", SearchOption.AllDirectories)
                    .Where(p => p.Contains(Path.Combine("12.2.0", "tools", "net8.0"))).Single(),
                TargetDir = bin + Path.DirectorySeparatorChar,
                TargetName = "SampleApp",
                TargetPath = Path.Combine(bin, "SampleApp.dll"),
                XamlAssemblyPath = Path.Combine(bin, "SampleApp.dll"),
                WorkingDirectory = bin,
            };
            using var session = new PreviewerSession(parameters);
            var result = new TaskCompletionSource<UpdateXamlResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new TaskCompletionSource<Protocol.FrameMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var xaml = File.ReadAllText(Path.Combine(generated, "GenUserControl.axaml"));
            session.SessionStarted += started => _ = session.UpdateXamlAsync(xaml, "/Generated/GenUserControl.axaml");
            session.XamlResultReceived += r => result.TrySetResult(r);
            session.FrameReceived += f =>
            {
                _ = session.AcknowledgeFrameAsync(f);
                if (f.Width > 0) frame.TrySetResult(f);
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var run = session.RunAsync(cts.Token);
            var r = await result.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Null(r.Error);
            var f = await frame.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal((800, 450), (f.Width, f.Height)); // d:DesignWidth / d:DesignHeight from the template
            cts.Cancel();
            await run;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* best effort */ }
        }
    }

    /// <summary>A control class whose body is every snippet expanded with its default values.</summary>
    private static string BuildSnippetHost()
    {
        var usings = new SortedSet<string> { "System", "Avalonia", "Avalonia.Controls", "Avalonia.Interactivity" };
        var members = new List<string>();
        var i = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(TemplatesDir, "Snippets", "CSharp"), "*.snippet").OrderBy(f => f))
        {
            var doc = XDocument.Load(file);
            foreach (var ns in doc.Descendants(Snip + "Namespace")) usings.Add(ns.Value);
            var code = doc.Descendants(Snip + "Code").Single().Value.Replace("$end$", "").Replace("$selected$", "");
            i++;
            foreach (var literal in doc.Descendants(Snip + "Literal"))
            {
                var id = literal.Element(Snip + "ID")!.Value;
                var value = literal.Element(Snip + "Function")?.Value == "ClassName()"
                    ? "SnippetHost"
                    : literal.Element(Snip + "Default")!.Value;
                // Make names unique so all snippets can live in one class.
                if (id is "propertyName" or "eventName" or "fieldName") value += i;
                code = code.Replace("$" + id + "$", value);
            }
            members.Add(code);
        }
        return string.Join("\n", usings.Select(u => $"using {u};")) +
               "\n\nnamespace SampleApp.Generated;\n\npublic class SnippetHost : Control\n{\n" + string.Join("\n\n", members) + "\n}\n";
    }

    private static (int ExitCode, string Output) Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result + stderr);
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            if (rel.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj" or ".vs") continue;
            Directory.CreateDirectory(Path.Combine(destination, rel));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            if (rel.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj" or ".vs") continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(destination, rel))!);
            File.Copy(file, Path.Combine(destination, rel));
        }
    }
}
