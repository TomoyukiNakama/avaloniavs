using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace AvaloniaVs.Previewer.Tests;

public class DotNetHostLocatorTests
{
    /// <summary>Builds one tiny class library for every PlatformTarget once per test run.</summary>
    private static readonly Lazy<Dictionary<string, string>> Libraries = new(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "avaloniavs-pe", Guid.NewGuid().ToString("N"));
        var result = new Dictionary<string, string>();
        foreach (var (name, properties) in new[]
                 {
                     ("AnyCPU", "<PlatformTarget>AnyCPU</PlatformTarget>"),
                     ("x86", "<PlatformTarget>x86</PlatformTarget>"),
                     ("x64", "<PlatformTarget>x64</PlatformTarget>"),
                     ("arm64", "<PlatformTarget>arm64</PlatformTarget>"),
                 })
        {
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Lib.csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework>{properties}</PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(dir, "C.cs"), "public class C { }");
            var psi = new ProcessStartInfo("dotnet", $"build \"{dir}\" -nologo -v q -o \"{Path.Combine(dir, "out")}\"")
            { UseShellExecute = false, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            result[name] = Path.Combine(dir, "out", "Lib.dll");
        }
        return result;
    });

    [Theory]
    [InlineData("AnyCPU", AssemblyPlatform.AnyCpu)]
    [InlineData("x86", AssemblyPlatform.X86)]
    [InlineData("x64", AssemblyPlatform.X64)]
    [InlineData("arm64", AssemblyPlatform.Arm64)]
    public void ReadsPlatformOfRealAssemblies(string build, AssemblyPlatform expected)
    {
        var path = Libraries.Value[build];
        Assert.True(File.Exists(path), "build failed: " + path);
        Assert.Equal(expected, DotNetHostLocator.ReadPlatform(path));
    }

    [Fact]
    public void NonAssemblies_AreUnknown()
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, "not a PE file");
        Assert.Equal(AssemblyPlatform.Unknown, DotNetHostLocator.ReadPlatform(file));
        Assert.Equal(AssemblyPlatform.Unknown, DotNetHostLocator.ReadPlatform(Path.Combine(Path.GetTempPath(), "missing.dll")));
        // A native (unmanaged) PE has no CLI header.
        Assert.Equal(AssemblyPlatform.Unknown, DotNetHostLocator.ReadPlatform(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
    }

    [Fact]
    public void X86App_OnX64Windows_UsesTheX86Host()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows install layout
        var x86Host = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)")!, "dotnet", "dotnet.exe");
        var result = DotNetHostLocator.Select(AssemblyPlatform.X86, Architecture.X64, p => p == x86Host);
        Assert.Null(result.Error);
        Assert.Equal(x86Host, result.HostPath);
    }

    [Fact]
    public void MissingNonNativeHost_IsReported()
    {
        var result = DotNetHostLocator.Select(AssemblyPlatform.X86, Architecture.X64, _ => false);
        Assert.Null(result.HostPath);
        Assert.Contains("x86", result.Error);
        Assert.NotNull(DotNetHostLocator.Select(AssemblyPlatform.Arm64, Architecture.X64, _ => true).Error); // no emulation that way
    }

    [Theory]
    [InlineData(AssemblyPlatform.AnyCpu)]
    [InlineData(AssemblyPlatform.AnyCpuPrefer32Bit)]
    [InlineData(AssemblyPlatform.Unknown)]
    public void PortableAssemblies_UseTheNativeHost(AssemblyPlatform platform)
    {
        var result = DotNetHostLocator.Select(platform, Architecture.X64, _ => false);
        Assert.Null(result.Error);
        Assert.Equal(PreviewerProcess.FindDotNetHost(), result.HostPath);
    }

    [Fact]
    public void X64App_OnArm64_UsesTheEmulatedX64Host()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows install layout
        var result = DotNetHostLocator.Select(AssemblyPlatform.X64, Architecture.Arm64, p => p.EndsWith(@"dotnet\x64\dotnet.exe"));
        Assert.EndsWith(@"dotnet\x64\dotnet.exe", result.HostPath);
    }
}
