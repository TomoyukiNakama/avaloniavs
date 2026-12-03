using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif

namespace XamlPane.PreviewHost
{
    /// <summary>
    /// Command line:
    /// <code>
    /// dotnet exec --runtimeconfig app.runtimeconfig.json --depsfile app.deps.json XamlPane.PreviewHost.dll
    ///     --app App.dll --xaml-compiler Avalonia.Designer.HostApp.dll [--probe dir]...
    ///     (--pipe name | --render file.axaml --out file.png [--xaml-assembly Lib.dll] [--project-path /Views/X.axaml] [--scale 1.5])
    /// </code>
    /// (.NET Framework: <c>XamlPane.PreviewHost.V11.exe</c> with the same arguments, see <see cref="NetFrameworkDomain"/>.)
    /// Nothing here may touch an Avalonia type: the assembly resolver has to be registered before the JIT compiles any
    /// method that does (see <see cref="Run"/>).
    /// </summary>
    internal static class Program
    {
        public static int Main(string[] args)
        {
            HostOptions options;
            try
            {
                options = HostOptions.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine("Usage: --app <app.dll> --xaml-compiler <Avalonia.Designer.HostApp.dll> [--probe <dir>]... "
                                        + "(--pipe <name> | --render <file.axaml> --out <file.png>)");
                return 2;
            }
#if NETFRAMEWORK
            // Re-run Main inside an AppDomain based in the app's folder (once).
            if (!NetFrameworkDomain.IsAppDomain) return NetFrameworkDomain.Run(options, args);
#endif
            AssemblyResolver.Install(options);
            if (!HeadlessProvisioner.Ensure(options)) return 6;
            if (options.WaitForDebuggerSeconds > 0)
            {
                // "Debug previewer": hold before any of the app's code runs, so its breakpoints are hit.
                Console.WriteLine($"[xamlpane] Waiting up to {options.WaitForDebuggerSeconds} s for a debugger (pid {System.Diagnostics.Process.GetCurrentProcess().Id})");
                var deadline = DateTime.UtcNow.AddSeconds(options.WaitForDebuggerSeconds);
                while (!System.Diagnostics.Debugger.IsAttached && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(50);
            }
            return Run(options);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run(HostOptions options) => HostMain.Run(options);
    }

#if NETFRAMEWORK
    /// <summary>
    /// .NET Framework: the app, its Avalonia and its binding redirects only line up when everything is loaded by name from
    /// the app's folder. So the host runs in a second AppDomain whose ApplicationBase is the app's output folder and whose
    /// configuration file is the app's <c>.exe.config</c>; Avalonia and the app are then loaded once, in the Load context.
    /// </summary>
    internal static class NetFrameworkDomain
    {
        private const string Marker = "xamlpane.previewhost";

        public static bool IsAppDomain => AppDomain.CurrentDomain.GetData(Marker) is bool b && b;

        public static int Run(HostOptions options, string[] args)
        {
            var appDir = Path.GetDirectoryName(options.AppPath)!;
            var setup = new AppDomainSetup
            {
                ApplicationBase = appDir,
                ApplicationName = Path.GetFileNameWithoutExtension(options.AppPath),
            };
            var config = options.AppPath + ".config";
            if (File.Exists(config)) setup.ConfigurationFile = config;
            var domain = AppDomain.CreateDomain("xamlpane preview", null, setup);
            domain.SetData(Marker, true);
            return domain.ExecuteAssembly(typeof(Program).Assembly.Location, args);
        }

        /// <summary>Loads an assembly of the app's folder by name (Load context), anything else from its path.</summary>
        public static Assembly Load(string path)
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full)!.TrimEnd('\\', '/');
            var appBase = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            return string.Equals(dir, appBase, StringComparison.OrdinalIgnoreCase)
                ? Assembly.Load(AssemblyName.GetAssemblyName(full))
                : Assembly.LoadFrom(full);
        }
    }
#endif

    internal static class AssemblyLoading
    {
        /// <summary>Loads an assembly of the previewed app (the app itself, a library containing the XAML).</summary>
        public static Assembly Load(string path)
        {
#if NETFRAMEWORK
            return NetFrameworkDomain.Load(path);
#else
            return Assembly.LoadFrom(Path.GetFullPath(path));
#endif
        }
    }

    internal sealed class HostOptions
    {
        public string AppPath = "";
        public string XamlCompilerPath = "";
        public readonly List<string> ProbeDirectories = new List<string>();
        public string? PipeName;
        public string? RenderFile;
        public string? OutFile;
        public string? XamlAssemblyPath;
        public string? ProjectPath;
        public double Scale = 1;
        public int WaitForDebuggerSeconds;

        public static HostOptions Parse(string[] args)
        {
            var o = new HostOptions();
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--app": o.AppPath = Path.GetFullPath(Next()); break;
                    case "--xaml-compiler": o.XamlCompilerPath = Path.GetFullPath(Next()); break;
                    case "--probe": o.ProbeDirectories.Add(Path.GetFullPath(Next())); break;
                    case "--pipe": o.PipeName = Next(); break;
                    case "--render": o.RenderFile = Path.GetFullPath(Next()); break;
                    case "--out": o.OutFile = Path.GetFullPath(Next()); break;
                    case "--xaml-assembly": o.XamlAssemblyPath = Path.GetFullPath(Next()); break;
                    case "--project-path": o.ProjectPath = Next(); break;
                    case "--wait-for-debugger": o.WaitForDebuggerSeconds = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--scale": o.Scale = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    default: throw new ArgumentException($"Unknown argument {args[i]}.");
                }
            }
            if (string.IsNullOrEmpty(o.AppPath)) throw new ArgumentException("--app is required.");
            if (string.IsNullOrEmpty(o.XamlCompilerPath)) throw new ArgumentException("--xaml-compiler is required.");
            if (o.PipeName == null && (o.RenderFile == null || o.OutFile == null))
                throw new ArgumentException("Either --pipe or --render with --out is required.");
            return o;
        }
    }

    /// <summary>
    /// Finds the assemblies that are not in the app's deps.json: the XAML compiler and Avalonia.Headless. Avalonia.Headless
    /// must be the exact version of the Avalonia framework the app uses (it implements private interfaces of the framework): the app's own output
    /// folder, then the NuGet cache copy of that version (see <see cref="HeadlessProvisioner"/>), then --probe folders.
    /// </summary>
    internal static class AssemblyResolver
    {
        private static HostOptions _options = null!;

        public static string? ResolvedHeadless { get; private set; }

        public static void Install(HostOptions options)
        {
            _options = options;
#if NETFRAMEWORK
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) => Resolve(new AssemblyName(e.Name));
#else
            AssemblyLoadContext.Default.Resolving += (context, name) => Resolve(name);
#endif
        }

        private static Assembly? Resolve(AssemblyName name)
        {
            foreach (var candidate in Candidates(name.Name ?? ""))
            {
                if (!File.Exists(candidate)) continue;
                try
                {
#if NETFRAMEWORK
                    // In the app's folder: load the version that is there by its full name (Load context, the same
                    // instance the app gets). The host is compiled against Avalonia 11.0.0, the app may have 11.3.x, and
                    // .NET Framework does not bind strong names across versions without redirects.
                    var assembly = IsInAppDirectory(candidate)
                        ? Assembly.Load(AssemblyName.GetAssemblyName(candidate))
                        : Assembly.LoadFrom(candidate);
#else
                    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
#endif
                    if (name.Name == "Avalonia.Headless") ResolvedHeadless = candidate;
                    return assembly;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[xamlpane] Could not load {candidate}: {ex.Message}");
                }
            }
            return null;
        }

#if NETFRAMEWORK
        private static bool IsInAppDirectory(string path) =>
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(path))!.TrimEnd('\\', '/'),
                Path.GetDirectoryName(_options.AppPath)!.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
#endif

        /// <summary>The Avalonia.Headless.dll that will be loaded, or null when none of the right version is available.</summary>
        public static string? FindHeadless()
        {
            foreach (var candidate in Candidates("Avalonia.Headless"))
                if (File.Exists(candidate)) return candidate;
            return null;
        }

        private static IEnumerable<string> Candidates(string simpleName)
        {
            var file = simpleName + ".dll";
            if (simpleName == "Avalonia.Designer.HostApp")
            {
                yield return _options.XamlCompilerPath;
                yield break;
            }

            var appDir = Path.GetDirectoryName(_options.AppPath)!;
            yield return Path.Combine(appDir, file);

            if (simpleName == "Avalonia.Headless")
            {
                var version = AvaloniaVersion();
                var packages = NuGetPackagesRoot();
                if (version != null && packages != null)
                {
                    var lib = Path.Combine(packages, "avalonia.headless", version, "lib");
                    foreach (var tfm in PreferredFrameworks())
                        yield return Path.Combine(lib, tfm, file);
                }
            }

            foreach (var dir in _options.ProbeDirectories)
                yield return Path.Combine(dir, file);
        }

        /// <summary>The app's Avalonia package version ("12.2.0"), from Avalonia.Base's informational version.</summary>
        internal static string? AvaloniaVersion()
        {
            var path = Path.Combine(Path.GetDirectoryName(_options.AppPath)!, "Avalonia.Base.dll");
            if (!File.Exists(path)) return null;
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "";
                var plus = info.IndexOf('+');
                return (plus >= 0 ? info.Substring(0, plus) : info).Trim();
            }
            catch
            {
                return null;
            }
        }

        private static string? NuGetPackagesRoot()
        {
            var env = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = Path.Combine(home, ".nuget", "packages");
            return Directory.Exists(path) ? path : null;
        }

        /// <summary>lib folders of the Avalonia.Headless package that this runtime can load, best first.</summary>
        private static IEnumerable<string> PreferredFrameworks()
        {
#if !NETFRAMEWORK
            var major = Environment.Version.Major;
            for (var v = major; v >= 6; v--) yield return $"net{v}.0";
#endif
            yield return "netstandard2.0";
        }
    }
}
