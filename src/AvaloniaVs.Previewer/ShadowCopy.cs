using System;
using System.IO;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Port of AvaloniaRider's shadow copy option: run the previewer from a copy of the output directory so that it
    /// never locks the files the build wants to overwrite. The working directory is intentionally left unchanged so
    /// that relative paths used by the app keep working.
    /// </summary>
    public static class ShadowCopy
    {
        public static PreviewerParameters Create(PreviewerParameters p, out string shadowDir)
        {
            shadowDir = Path.Combine(ResolveRoot(p.ShadowCopyRoot), Guid.NewGuid().ToString("N"));
            var originalDir = Path.GetFullPath(p.TargetDir).TrimEnd('\\', '/');
            CopyDirectory(originalDir, shadowDir);

            var result = p.Clone();
            result.TargetDir = shadowDir + Path.DirectorySeparatorChar;
            result.TargetPath = Relocate(p.TargetPath, originalDir, shadowDir);
            result.XamlAssemblyPath = Relocate(p.XamlAssemblyPath, originalDir, shadowDir);
            if (IsUnder(p.PreviewerPath, originalDir))
                result.PreviewerPath = Relocate(p.PreviewerPath, originalDir, shadowDir);
            return result;
        }

        /// <summary>The default parent folder of the copies.</summary>
        public static string DefaultRoot => Path.Combine(Path.GetTempPath(), "avaloniavs-previewer-shadow");

        /// <summary>The folder the copies go to: <paramref name="configured"/> with environment variables expanded, or <see cref="DefaultRoot"/>.</summary>
        public static string ResolveRoot(string? configured)
        {
            if (string.IsNullOrWhiteSpace(configured)) return DefaultRoot;
            var expanded = Environment.ExpandEnvironmentVariables(configured!.Trim().Trim('"'));
            if (!Path.IsPathRooted(expanded))
                throw new ArgumentException($"The shadow copy folder must be an absolute path: {configured}");
            return Path.GetFullPath(expanded);
        }

        public static void TryDelete(string? shadowDir)
        {
            if (string.IsNullOrEmpty(shadowDir)) return;
            try
            {
                Directory.Delete(shadowDir, recursive: true);
            }
            catch (Exception)
            {
                // A crashed previewer may still hold files for a moment; leftovers live in %TEMP%.
            }
        }

        private static string Relocate(string path, string originalDir, string shadowDir)
        {
            if (IsUnder(path, originalDir))
                return Path.Combine(shadowDir, Path.GetFullPath(path).Substring(originalDir.Length).TrimStart('\\', '/'));

            // Not under the output dir (e.g. a library's own bin folder): copy it next to the app, like Rider does.
            var target = Path.Combine(shadowDir, Path.GetFileName(path));
            if (!File.Exists(target) && File.Exists(path)) File.Copy(path, target);
            return target;
        }

        private static bool IsUnder(string path, string dir) =>
            !string.IsNullOrEmpty(path) &&
            Path.GetFullPath(path).StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, dir.Substring(source.Length + 1)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.Copy(file, Path.Combine(destination, file.Substring(source.Length + 1)), overwrite: true);
                }
                catch (IOException)
                {
                    // Skip files that are locked by someone else.
                }
            }
        }
    }
}
