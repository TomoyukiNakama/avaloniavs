using System;
using System.Diagnostics;
using System.IO;

namespace AvaloniaVs.PreviewHost
{
    /// <summary>
    /// Avalonia.Headless implements Avalonia's private platform interfaces, which change between minor versions: only the
    /// exact version of the app's Avalonia works (12.0's copy fails on 12.2 with a TypeLoadException). It is not part of a
    /// normal app, so when the NuGet cache doesn't have that version yet, it is restored once with "dotnet restore" of a
    /// throw-away project (same feeds and credentials as the user's own builds).
    /// </summary>
    internal static class HeadlessProvisioner
    {
        public static bool Ensure(HostOptions options)
        {
            if (AssemblyResolver.FindHeadless() != null) return true;
            var version = AssemblyResolver.AvaloniaVersion();
            if (version == null)
            {
                Console.Error.WriteLine("[avaloniavs] Avalonia.Base.dll was not found next to the application: is it an Avalonia app?");
                return false;
            }

            Console.WriteLine($"[avaloniavs] Restoring Avalonia.Headless {version} (first preview with this Avalonia version)...");
            var dir = Path.Combine(Path.GetTempPath(), "avaloniavs-headless-restore", version);
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "restore.csproj"),
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                    "  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>\n" +
                    $"  <ItemGroup><PackageReference Include=\"Avalonia.Headless\" Version=\"[{version}]\" /></ItemGroup>\n" +
                    "</Project>\n");
                // dotnet.exe: the process running this host.
#if NETFRAMEWORK
                const string dotnet = "dotnet"; // the SDK on PATH
#else
                var dotnet = Environment.ProcessPath ?? "dotnet";
#endif
                var psi = new ProcessStartInfo(dotnet, "restore restore.csproj --nologo -v q")
                {
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(psi)!;
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(180_000))
                {
                    try { process.Kill(); } catch { /* ignore */ }
                    Console.Error.WriteLine("[avaloniavs] Restoring Avalonia.Headless timed out.");
                    return false;
                }
                if (process.ExitCode != 0)
                {
                    Console.Error.WriteLine($"[avaloniavs] Restoring Avalonia.Headless {version} failed (exit {process.ExitCode}):");
                    Console.Error.WriteLine(output.Result + error.Result);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[avaloniavs] Restoring Avalonia.Headless {version} failed: {ex.Message}");
            }

            if (AssemblyResolver.FindHeadless() != null) return true;
            Console.Error.WriteLine($"[avaloniavs] Avalonia.Headless {version} is needed for the preview. Add a PackageReference to " +
                                    $"Avalonia.Headless {version} to the application, or make the package available in the NuGet cache.");
            return false;
        }
    }
}
