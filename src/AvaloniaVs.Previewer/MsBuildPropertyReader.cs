using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Evaluates MSBuild properties with "dotnet msbuild -getProperty" (requires .NET 8 SDK or newer). This plays the
    /// role of Rider's MSBuildEvaluator and is the fallback when the IDE's project system can't provide a value.
    /// </summary>
    public static class MsBuildPropertyReader
    {
        public static async Task<IReadOnlyDictionary<string, string>> ReadAsync(
            string projectPath,
            IEnumerable<string> propertyNames,
            IReadOnlyDictionary<string, string>? globalProperties = null,
            CancellationToken ct = default)
        {
            var names = propertyNames.ToList();
            var args = new StringBuilder("msbuild ").Append(PreviewerProcess.QuoteArgument(projectPath)).Append(" -nologo");
            foreach (var name in names) args.Append(" -getProperty:").Append(name);
            if (globalProperties != null)
            {
                foreach (var pair in globalProperties.Where(p => !string.IsNullOrEmpty(p.Value)))
                    args.Append(' ').Append(PreviewerProcess.QuoteArgument($"-p:{pair.Key}={pair.Value}"));
            }

            var psi = new ProcessStartInfo(PreviewerProcess.FindDotNetHost(), args.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // When called from inside devenv.exe, these point at Visual Studio's MSBuild and confuse the SDK resolver.
            psi.EnvironmentVariables.Remove("MSBuildExtensionsPath");
            psi.EnvironmentVariables.Remove("MSBUILD_EXE_PATH");
            psi.EnvironmentVariables.Remove("MSBuildSDKsPath");
            psi.EnvironmentVariables.Remove("MSBuildLoadMicrosoftTargetsReadOnly");
            psi.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet msbuild.");
            using var registration = ct.Register(() => { try { process.Kill(); } catch { /* ignore */ } });
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await Task.Run(() => process.WaitForExit(), ct).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"dotnet msbuild failed ({process.ExitCode}): {output}{await stderr.ConfigureAwait(false)}".Trim());

            return Parse(output, names);
        }

        /// <summary>
        /// With a single property MSBuild prints the bare value; with several it prints {"Properties": {...}}.
        /// </summary>
        internal static IReadOnlyDictionary<string, string> Parse(string output, IReadOnlyList<string> names)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 1)
            {
                result[names[0]] = output.Trim();
                return result;
            }

            // Tiny JSON reader for a flat object of string values (avoids a JSON dependency inside devenv.exe).
            var section = output.IndexOf("\"Properties\"", StringComparison.Ordinal);
            if (section < 0) return result;
            var regex = new Regex("\"((?:[^\"\\\\]|\\\\.)*)\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            foreach (Match m in regex.Matches(output, section))
                result[Unescape(m.Groups[1].Value)] = Unescape(m.Groups[2].Value);
            return result;
        }

        private static string Unescape(string s) =>
            Regex.Replace(s, @"\\(u[0-9a-fA-F]{4}|.)", m =>
            {
                var e = m.Groups[1].Value;
                switch (e[0])
                {
                    case 'n': return "\n";
                    case 'r': return "\r";
                    case 't': return "\t";
                    case 'b': return "\b";
                    case 'f': return "\f";
                    case 'u': return ((char)Convert.ToInt32(e.Substring(1), 16)).ToString();
                    default: return e;
                }
            });
    }
}
