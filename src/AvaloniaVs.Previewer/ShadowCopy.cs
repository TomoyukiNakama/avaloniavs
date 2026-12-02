using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Port of AvaloniaRider's shadow copy option: run the previewer from a copy of the output directory so that it
    /// never locks the files the build wants to overwrite. The working directory is intentionally left unchanged so
    /// that relative paths used by the app keep working.
    /// <para>
    /// The copies are kept and reused (a few "slots" per output directory, each locked by the session using it): a restart
    /// only copies the files that changed, and the host loads files the OS and the antivirus have already seen. A fresh
    /// copy of a typical Avalonia app (hundreds of MB of native libraries for every platform) cost about as much as
    /// starting the host itself. Files that can't be used on this OS (other platforms' native libraries, native symbol
    /// files) are not copied at all.
    /// </para>
    /// </summary>
    public static class ShadowCopy
    {
        private const string LockFileName = ".avaloniavs-lock";
        private const int MaxSlots = 8;
        private static readonly TimeSpan UnusedSlotLifetime = TimeSpan.FromDays(14);

        /// <summary>The lock of every slot in use by this process, by slot directory.</summary>
        private static readonly ConcurrentDictionary<string, FileStream> Locks =
            new ConcurrentDictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);

        private static int _pruned;

        public static PreviewerParameters Create(PreviewerParameters p, out string shadowDir)
        {
            var root = ResolveRoot(p.ShadowCopyRoot);
            var originalDir = Path.GetFullPath(p.TargetDir).TrimEnd('\\', '/');
            Directory.CreateDirectory(root);
            PruneOnce(root);

            shadowDir = null!;
            var key = SlotKey(originalDir, p.TargetName);
            for (var slot = 0; slot < MaxSlots && shadowDir == null; slot++)
            {
                var dir = Path.Combine(root, $"{key}-{slot}");
                if (!TryLock(dir)) continue; // another preview of the same app uses it
                if (Sync(originalDir, dir)) shadowDir = dir;
                else Release(dir); // a file in it is still held (a host that hasn't exited yet): try another slot
            }
            if (shadowDir == null)
            {
                // Every slot is busy: a throw-away copy, as before.
                shadowDir = Path.Combine(root, Guid.NewGuid().ToString("N"));
                Sync(originalDir, shadowDir);
            }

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

        /// <summary>
        /// The session that used <paramref name="shadowDir"/> has ended (its host has exited): a reusable copy is kept for
        /// the next start, a throw-away one is deleted.
        /// </summary>
        public static void Release(string? shadowDir)
        {
            if (string.IsNullOrEmpty(shadowDir)) return;
            if (Locks.TryRemove(shadowDir!, out var stream)) stream.Dispose();
            else TryDelete(shadowDir);
        }

        /// <summary>Deletes a copy (reusable or not).</summary>
        public static void TryDelete(string? shadowDir)
        {
            if (string.IsNullOrEmpty(shadowDir)) return;
            if (Locks.TryRemove(shadowDir!, out var stream)) stream.Dispose();
            try
            {
                Directory.Delete(shadowDir!, recursive: true);
            }
            catch (Exception)
            {
                // A crashed previewer may still hold files for a moment; leftovers live in %TEMP%.
            }
        }

        /// <summary>
        /// Whether the copy needs <paramref name="relativePath"/> (relative to the output directory): native libraries
        /// for other operating systems and native symbol files under <c>runtimes/</c> can never be used here.
        /// </summary>
        public static bool IsNeeded(string relativePath)
        {
            var parts = relativePath.Replace('\\', '/').Split('/');
            if (parts.Length < 3 || !parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase)) return true;
            if (relativePath.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) return false;
            var os = parts[1].Split('-')[0].ToLowerInvariant();
            if (os.StartsWith("win", StringComparison.Ordinal)) os = "win";
            if (!ForeignOsCandidates.Contains(os)) return true; // unknown: keep
            return os == CurrentOs || (os == "unix" && CurrentOs != "win");
        }

        private static readonly HashSet<string> ForeignOsCandidates = new HashSet<string>
        {
            "win", "linux", "osx", "unix", "android", "ios", "iossimulator", "tvos", "tvossimulator", "maccatalyst",
            "browser", "wasi", "freebsd", "illumos", "solaris",
        };

        private static string CurrentOs =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
            : "freebsd";

        private static string SlotKey(string originalDir, string? targetName)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(originalDir.ToLowerInvariant()));
            var name = new StringBuilder();
            foreach (var c in string.IsNullOrEmpty(targetName) ? "app" : targetName!)
                name.Append(char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '_');
            if (name.Length > 40) name.Length = 40;
            return name + "-" + BitConverter.ToString(hash, 0, 5).Replace("-", "").ToLowerInvariant();
        }

        private static bool TryLock(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var stream = new FileStream(Path.Combine(dir, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // Writing it makes its time say when the slot was last used (for pruning).
                stream.SetLength(0);
                stream.WriteByte((byte)'1');
                stream.Flush();
                if (Locks.TryAdd(dir, stream)) return true;
                stream.Dispose();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            return false;
        }

        /// <summary>
        /// Makes <paramref name="destination"/> a copy of the needed files of <paramref name="source"/>: copies what is
        /// missing or differs (size or time), deletes what the output no longer has. False when a file couldn't be
        /// replaced (still held open), which would leave a stale assembly behind.
        /// </summary>
        private static bool Sync(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LockFileName };
            var ok = true;
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = file.Substring(source.Length + 1);
                if (!IsNeeded(relative)) continue;
                wanted.Add(relative);
                var target = Path.Combine(destination, relative);
                try
                {
                    var from = new FileInfo(file);
                    var to = new FileInfo(target);
                    if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: true);
                    File.SetLastWriteTimeUtc(target, from.LastWriteTimeUtc);
                }
                catch (IOException)
                {
                    // Locked by someone else: the build writing it right now (skip, the watcher restarts us afterwards)
                    // or, in a reused copy, a host still holding the old file (don't use this copy).
                    if (File.Exists(target) && IsLockedDestination(target)) ok = false;
                }
                catch (UnauthorizedAccessException)
                {
                    ok = false;
                }
            }

            foreach (var file in Directory.GetFiles(destination, "*", SearchOption.AllDirectories))
            {
                if (wanted.Contains(file.Substring(destination.Length + 1))) continue;
                try
                {
                    File.Delete(file);
                }
                catch (Exception)
                {
                    // An extra file doesn't hurt.
                }
            }
            return ok;
        }

        private static bool IsLockedDestination(string path)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        /// <summary>Once per process, in the background: removes copies unused for two weeks and old throw-away copies.</summary>
        private static void PruneOnce(string root)
        {
            if (System.Threading.Interlocked.Exchange(ref _pruned, 1) != 0) return;
            Task.Run(() =>
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(root))
                    {
                        // Only folders this class made (the folder may be one the user configured, shared with other things).
                        var name = Path.GetFileName(dir);
                        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^([0-9a-f]{32}|.+-[0-9a-f]{10}-[0-9])$")) continue;
                        var lockFile = Path.Combine(dir, LockFileName);
                        var lastUsed = File.Exists(lockFile) ? File.GetLastWriteTimeUtc(lockFile) : Directory.GetLastWriteTimeUtc(dir);
                        var lifetime = File.Exists(lockFile) ? UnusedSlotLifetime : TimeSpan.FromDays(1);
                        if (DateTime.UtcNow - lastUsed < lifetime || Locks.ContainsKey(dir)) continue;
                        if (File.Exists(lockFile))
                        {
                            try
                            {
                                // In use by another process (another IDE instance): leave it.
                                using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                            }
                            catch (IOException)
                            {
                                continue;
                            }
                        }
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (Exception)
                {
                }
            });
        }

        private static string Relocate(string path, string originalDir, string shadowDir)
        {
            if (IsUnder(path, originalDir))
                return Path.Combine(shadowDir, Path.GetFullPath(path).Substring(originalDir.Length).TrimStart('\\', '/'));

            // Not under the output dir (e.g. a library's own bin folder): copy it next to the app, like Rider does.
            var target = Path.Combine(shadowDir, Path.GetFileName(path));
            try
            {
                var from = new FileInfo(path);
                var to = new FileInfo(target);
                if (from.Exists && (!to.Exists || to.Length != from.Length || to.LastWriteTimeUtc != from.LastWriteTimeUtc))
                {
                    File.Copy(path, target, overwrite: true);
                    File.SetLastWriteTimeUtc(target, from.LastWriteTimeUtc);
                }
            }
            catch (IOException)
            {
                // In use: the copy already there is the one the output directory had.
            }
            return target;
        }

        private static bool IsUnder(string path, string dir) =>
            !string.IsNullOrEmpty(path) &&
            Path.GetFullPath(path).StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
