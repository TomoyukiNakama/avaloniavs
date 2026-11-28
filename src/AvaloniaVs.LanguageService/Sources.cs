using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace AvaloniaVs.LanguageService
{
    public sealed class SourceLocation
    {
        public string FilePath { get; set; } = "";

        /// <summary>0-based offset in the file.</summary>
        public int Offset { get; set; }

        /// <summary>1-based.</summary>
        public int Line { get; set; }

        /// <summary>1-based.</summary>
        public int Column { get; set; }
    }

    /// <summary>
    /// Finds where a type or member is declared by searching the C# sources of the given project directories.
    /// Deliberately text based: it needs no compiler, works before the first build and on every platform.
    /// </summary>
    public static class SourceLocator
    {
        private static readonly string[] SkippedDirectories = { "bin", "obj", ".git", ".vs", "node_modules" };

        public static IEnumerable<string> EnumerateSources(IEnumerable<string> projectDirectories)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in projectDirectories.Where(Directory.Exists))
            {
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    var directory = pending.Pop();
                    string[] files, children;
                    try
                    {
                        files = Directory.GetFiles(directory, "*.cs");
                        children = Directory.GetDirectories(directory);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        continue;
                    }
                    foreach (var file in files)
                    {
                        if (seen.Add(file)) yield return file;
                    }
                    foreach (var child in children)
                    {
                        var name = Path.GetFileName(child);
                        if (!SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)) pending.Push(child);
                    }
                }
            }
        }

        /// <summary>Finds the declaration of <paramref name="typeFullName"/>, or of its member when <paramref name="memberName"/> is given.</summary>
        public static SourceLocation? Find(IEnumerable<string> projectDirectories, string typeFullName, string? memberName)
        {
            var typeName = typeFullName.Substring(typeFullName.LastIndexOf('.') + 1);
            var typePattern = new Regex(@"\b(?:class|struct|record|interface|enum)\s+(?:class\s+|struct\s+)?" + Regex.Escape(typeName) + @"\b(?!\s*\.)");
            SourceLocation? typeOnly = null;
            foreach (var file in EnumerateSources(projectDirectories))
            {
                string source;
                try
                {
                    source = File.ReadAllText(file);
                }
                catch (IOException)
                {
                    continue;
                }
                if (source.IndexOf(typeName, StringComparison.Ordinal) < 0) continue;
                var match = typePattern.Match(source);
                if (!match.Success) continue;
                var nameOffset = source.IndexOf(typeName, match.Index, StringComparison.Ordinal);
                if (memberName == null) return Create(file, source, nameOffset);

                var member = FindMember(source, match.Index, memberName);
                if (member >= 0) return Create(file, source, member);
                typeOnly ??= Create(file, source, nameOffset); // partial class: the member may be in another file
            }
            return typeOnly;
        }

        /// <summary>Offset of a member declaration after <paramref name="from"/>; also finds the field behind a generated property.</summary>
        internal static int FindMember(string source, int from, string memberName)
        {
            // "Type Name {", "Type Name =>", "Type Name(", "Type Name;", "Type Name =", "Name," (enum member)
            var declaration = new Regex(@"(?<=[\w>\]\?]\s+|^\s*|,\s*|\{\s*)" + Regex.Escape(memberName) + @"(?=\s*(?:\{|=>|\(|;|=[^=]|,|\}|$))", RegexOptions.Multiline);
            foreach (Match m in declaration.Matches(source, from))
            {
                if (!IsInCommentOrString(source, m.Index)) return m.Index;
            }
            // [ObservableProperty] private string _title; / title; → Title
            var camel = char.ToLowerInvariant(memberName[0]) + memberName.Substring(1);
            foreach (var field in new[] { "_" + camel, camel, "m_" + camel })
            {
                var fieldPattern = new Regex(@"(?<=[\w>\]\?]\s+)" + Regex.Escape(field) + @"(?=\s*[;=])");
                var m = fieldPattern.Match(source, from);
                if (m.Success && !IsInCommentOrString(source, m.Index)) return m.Index;
            }
            return -1;
        }

        private static bool IsInCommentOrString(string source, int offset)
        {
            var lineStart = source.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1;
            var before = source.Substring(lineStart, offset - lineStart);
            if (before.IndexOf("//", StringComparison.Ordinal) >= 0) return true;
            return before.Count(c => c == '"') % 2 == 1;
        }

        private static SourceLocation Create(string file, string source, int offset)
        {
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < offset; i++)
            {
                if (source[i] != '\n') continue;
                line++;
                lineStart = i + 1;
            }
            return new SourceLocation { FilePath = file, Offset = offset, Line = line, Column = offset - lineStart + 1 };
        }
    }

    /// <summary>Adds event handler methods to a code-behind file.</summary>
    public static class CodeBehindEditor
    {
        /// <summary>
        /// Returns the edit that adds <c>private void Name(object? sender, Args e)</c> to the class, or null when the
        /// class isn't found in <paramref name="source"/>. <paramref name="caretOffset"/> is where the caret belongs
        /// (inside the new method body) after applying the edit.
        /// </summary>
        public static TextEdit? CreateHandler(string source, NewEventHandler handler, out int caretOffset)
        {
            caretOffset = -1;
            var className = handler.ClassName.Substring(handler.ClassName.LastIndexOf('.') + 1);
            var match = Regex.Match(source, @"\bclass\s+" + Regex.Escape(className) + @"\b");
            if (!match.Success) return null;
            var open = source.IndexOf('{', match.Index);
            if (open < 0) return null;
            var close = FindMatchingBrace(source, open);
            if (close < 0) return null;

            var newline = source.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            // Indentation of the class's closing brace + one level.
            var lineStart = source.LastIndexOf('\n', close) + 1;
            var classIndent = source.Substring(lineStart, close - lineStart);
            if (classIndent.Trim().Length != 0) classIndent = "";
            var indent = classIndent + "    ";

            var argsType = SimplifyArgsType(source, handler.ArgsTypeName);
            var nullable = source.IndexOf("object? ", StringComparison.Ordinal) >= 0 || source.IndexOf("#nullable disable", StringComparison.Ordinal) < 0 ? "?" : "";
            var sb = new StringBuilder();
            // Keep a blank line between the previous member and the new one.
            var previous = close - 1;
            while (previous > open && char.IsWhiteSpace(source[previous])) previous--;
            var insertAt = lineStart > open ? lineStart : close;
            if (source[previous] != '{') sb.Append(newline);
            sb.Append(indent).Append("private void ").Append(handler.MethodName).Append("(object").Append(nullable).Append(" sender, ").Append(argsType).Append(" e)").Append(newline);
            sb.Append(indent).Append('{').Append(newline);
            sb.Append(indent).Append("    ");
            var caretInText = sb.Length;
            sb.Append(newline);
            sb.Append(indent).Append('}').Append(newline);
            if (insertAt == close) sb.Append(classIndent);

            caretOffset = insertAt + caretInText;
            return new TextEdit { Offset = insertAt, Length = 0, Text = sb.ToString() };
        }

        /// <summary>Short name when the namespace is imported, full name otherwise.</summary>
        private static string SimplifyArgsType(string source, string fullName)
        {
            var dot = fullName.LastIndexOf('.');
            if (dot < 0) return fullName;
            var ns = fullName.Substring(0, dot);
            return Regex.IsMatch(source, @"\busing\s+" + Regex.Escape(ns) + @"\s*;") ? fullName.Substring(dot + 1) : fullName;
        }

        private static int FindMatchingBrace(string source, int open)
        {
            var depth = 0;
            for (var i = open; i < source.Length; i++)
            {
                var c = source[i];
                if (c == '"')
                {
                    i = source.IndexOf('"', i + 1);
                    if (i < 0) return -1;
                    continue;
                }
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    i = source.IndexOf('\n', i);
                    if (i < 0) return -1;
                    continue;
                }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return i;
            }
            return -1;
        }
    }

    /// <summary>Reads XML documentation files (next to the assemblies, or in the NuGet package they came from).</summary>
    public sealed class DocumentationProvider
    {
        private readonly Dictionary<string, Dictionary<string, string>?> _byAssembly = new Dictionary<string, Dictionary<string, string>?>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, string?> _assemblyPath;
        private readonly Func<string, string?> _assemblyOfType;
        private List<string>? _packageRoots;

        /// <param name="assemblyPath">Assembly name → file path.</param>
        /// <param name="assemblyOfType">Type full name → assembly name.</param>
        public DocumentationProvider(Func<string, string?> assemblyPath, Func<string, string?> assemblyOfType)
        {
            _assemblyPath = assemblyPath;
            _assemblyOfType = assemblyOfType;
        }

        public static DocumentationProvider For(Metadata.XamlMetadata metadata) => new DocumentationProvider(
            name => metadata.AssemblyPaths.TryGetValue(name, out var path) ? path : null,
            type => metadata.FindType(type)?.AssemblyName);

        /// <summary>Summary text for a member id such as "P:Avalonia.Controls.Button.Command"; null if undocumented.</summary>
        public string? GetSummary(string? memberId)
        {
            if (string.IsNullOrEmpty(memberId) || memberId!.Length < 3) return null;
            var name = memberId.Substring(2);
            // Members: the declaring type is everything before the last dot.
            var typeName = memberId[0] == 'T' ? name : name.Substring(0, Math.Max(0, name.LastIndexOf('.')));
            var assembly = _assemblyOfType(typeName);
            if (assembly == null) return null;
            Dictionary<string, string>? docs;
            lock (_byAssembly)
            {
                if (!_byAssembly.TryGetValue(assembly, out docs)) _byAssembly[assembly] = docs = Load(assembly);
            }
            return docs != null && docs.TryGetValue(memberId, out var summary) ? summary : null;
        }

        private Dictionary<string, string>? Load(string assemblyName)
        {
            var file = FindDocumentationFile(assemblyName);
            if (file == null) return null;
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
                while (reader.ReadToFollowing("member"))
                {
                    var id = reader.GetAttribute("name");
                    if (id == null) continue;
                    using var member = reader.ReadSubtree();
                    if (!member.ReadToFollowing("summary")) continue;
                    var summary = Normalize(member.ReadInnerXml());
                    if (summary.Length > 0) result[id] = summary;
                }
            }
            catch (Exception ex) when (ex is XmlException || ex is IOException)
            {
                // Use what was read so far.
            }
            return result;
        }

        /// <summary>Turns the inner XML of a summary into plain text: &lt;see cref="T:X.Y"/&gt; → Y.</summary>
        internal static string Normalize(string innerXml)
        {
            var text = Regex.Replace(innerXml, @"<(?:see|seealso)\s+(?:cref|langword|href)=""(?:\w:)?([^""]+)""\s*/>", m =>
            {
                var target = m.Groups[1].Value;
                var paren = target.IndexOf('(');
                if (paren >= 0) target = target.Substring(0, paren);
                return target.Substring(target.LastIndexOf('.') + 1);
            });
            text = Regex.Replace(text, @"<(?:paramref|typeparamref)\s+name=""([^""]+)""\s*/>", "$1");
            text = Regex.Replace(text, @"<[^>]+>", "");
            text = System.Net.WebUtility.HtmlDecode(text);
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        private string? FindDocumentationFile(string assemblyName)
        {
            var path = _assemblyPath(assemblyName);
            if (path == null) return null;
            var beside = Path.ChangeExtension(path, ".xml");
            if (File.Exists(beside)) return beside;

            // NuGet packages keep the .xml in the package folder, not in the build output.
            var directory = Path.GetDirectoryName(path);
            if (directory == null) return null;
            _packageRoots ??= GetPackageRoots();
            foreach (var depsFile in SafeGetFiles(directory, "*.deps.json"))
            {
                foreach (var relative in FindPackageAssets(depsFile, Path.GetFileName(path)))
                {
                    foreach (var root in _packageRoots)
                    {
                        var candidate = Path.ChangeExtension(Path.Combine(root, relative), ".xml");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            return null;
        }

        private static string[] SafeGetFiles(string directory, string pattern)
        {
            try
            {
                return Directory.GetFiles(directory, pattern);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        private static List<string> GetPackageRoots()
        {
            var roots = new List<string>();
            var custom = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (!string.IsNullOrEmpty(custom)) roots.Add(custom!);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) roots.Add(Path.Combine(home, ".nuget", "packages"));
            return roots;
        }

        /// <summary>
        /// Package-relative paths ("avalonia/12.2.0/lib/net8.0/Avalonia.Base.dll") of an assembly, read from a
        /// .deps.json without a JSON parser: "Package/Version": { ... "runtime": { "lib/tfm/File.dll": ... } }.
        /// </summary>
        internal static IEnumerable<string> FindPackageAssets(string depsFile, string assemblyFileName)
        {
            string json;
            try
            {
                json = File.ReadAllText(depsFile);
            }
            catch (IOException)
            {
                yield break;
            }
            var asset = new Regex(@"""((?:lib|ref|runtimes)/[^""]*/" + Regex.Escape(assemblyFileName) + @")""", RegexOptions.IgnoreCase);
            var library = new Regex(@"""([A-Za-z0-9_.\-]+)/([0-9][^""]*)""\s*:\s*\{");
            foreach (Match m in asset.Matches(json))
            {
                // The nearest preceding "Name/Version": { is the package this asset belongs to.
                Match? owner = null;
                foreach (Match l in library.Matches(json))
                {
                    if (l.Index > m.Index) break;
                    owner = l;
                }
                if (owner == null) continue;
                yield return Path.Combine(owner.Groups[1].Value.ToLowerInvariant(), owner.Groups[2].Value.ToLowerInvariant(), m.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar));
            }
        }
    }
}
