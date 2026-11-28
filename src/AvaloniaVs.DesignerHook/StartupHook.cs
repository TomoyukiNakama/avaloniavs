using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

/// <summary>
/// .NET startup hook (DOTNET_STARTUP_HOOKS) loaded into Avalonia's designer host by AvaloniaVs.
/// <para>
/// It wraps the designer's runtime XAML loader so that every preview is loaded with
/// <c>RuntimeXamlLoaderConfiguration.CreateSourceInfo = true</c> (line/column of each element), and answers
/// "which element is at (x, y)?" requests from the IDE over a named pipe. The pipe name comes from
/// <see cref="AvaloniaVs.DesignerHook.Wire.PipeVariable"/>; without it the hook does nothing.
/// </para>
/// Must be a type named StartupHook in the global namespace with a static Initialize().
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        WaitForDebuggerIfRequested();
        var pipeName = Environment.GetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.PipeVariable);
        if (string.IsNullOrEmpty(pipeName)) return;
        // Don't leak into processes the previewed app might start.
        Environment.SetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.PipeVariable, null);
        try
        {
            AvaloniaVs.DesignerHook.Inspector.Start(pipeName!);
        }
        catch
        {
            // Never break the previewer.
        }
    }

    /// <summary>
    /// "Debug previewer": hold the host until the IDE's debugger attaches, before any of the previewed app's code runs,
    /// so breakpoints in App/Program/design-time code are hit.
    /// <para>
    /// It must NOT wait right here: a debugger attaching while startup hooks run (before Main) freezes the process.
    /// Instead it waits when the designer host loads the app's assembly — the runtime is fully started by then, and
    /// the app's code (type initializers, App, BuildAvaloniaApp) hasn't run yet.
    /// </para>
    /// </summary>
    private static void WaitForDebuggerIfRequested()
    {
        var value = Environment.GetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.WaitForDebuggerVariable);
        if (string.IsNullOrEmpty(value)) return;
        var appAssembly = Environment.GetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.WaitForDebuggerAssemblyVariable);
        Environment.SetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.WaitForDebuggerVariable, null);
        Environment.SetEnvironmentVariable(AvaloniaVs.DesignerHook.Wire.WaitForDebuggerAssemblyVariable, null);
        if (!int.TryParse(value, out var seconds) || seconds <= 0) seconds = 60;

        var waited = 0;
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
        {
            if (string.IsNullOrEmpty(appAssembly)
                || !string.Equals(e.LoadedAssembly.GetName().Name, appAssembly, StringComparison.OrdinalIgnoreCase)
                || System.Threading.Interlocked.Exchange(ref waited, 1) != 0)
                return;
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!System.Diagnostics.Debugger.IsAttached && DateTime.UtcNow < deadline)
                System.Threading.Thread.Sleep(50);
        };
    }
}

namespace AvaloniaVs.DesignerHook
{
    /// <summary>Line protocol shared with AvaloniaVs.Previewer.ElementInspector.</summary>
    public static class Wire
    {
        /// <summary>Set to a number of seconds: block startup until a debugger attaches (or the time is up).</summary>
        public const string WaitForDebuggerVariable = "AVALONIAVS_WAIT_FOR_DEBUGGER";

        /// <summary>Simple name of the app assembly whose loading triggers the wait (see WaitForDebuggerIfRequested).</summary>
        public const string WaitForDebuggerAssemblyVariable = "AVALONIAVS_WAIT_FOR_DEBUGGER_ASSEMBLY";

        public const string PipeVariable = "AVALONIAVS_INSPECTOR_PIPE";
    }

    internal static class Inspector
    {
        private static readonly object WriteLock = new object();
        private static StreamWriter? _writer;
        private static Type? _loaderInterface;
        private static object? _wrapped;

        public static void Start(string pipeName)
        {
            var thread = new Thread(() => Run(pipeName)) { IsBackground = true, Name = "AvaloniaVs inspector" };
            thread.Start();
        }

        private static void Run(string pipeName)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(10000);
            }
            catch
            {
                return;
            }
            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(pipe, utf8) { AutoFlush = true, NewLine = "\n" };
            var reader = new StreamReader(pipe, utf8);

            var watcher = new Thread(WatchLoader) { IsBackground = true, Name = "AvaloniaVs loader watcher" };
            watcher.Start();

            try
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    var parts = line.Split(' ');
                    if (parts.Length == 4 && parts[0] == "HIT")
                        HandleHit(parts[1], Parse(parts[2]), Parse(parts[3]));
                }
            }
            catch
            {
                // Pipe closed: the IDE went away.
            }
        }

        private static double Parse(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

        internal static void Send(string line)
        {
            var writer = _writer;
            if (writer == null) return;
            lock (WriteLock)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch
                {
                    // ignore
                }
            }
        }

        // ---------------------------------------------------------------- loader wrapping

        /// <summary>
        /// Waits until the designer registered its IRuntimeXamlLoader in the AvaloniaLocator, then replaces it with a
        /// proxy. Keeps watching in case it is registered again.
        /// </summary>
        private static void WatchLoader()
        {
            var started = DateTime.UtcNow;
            var reported = false;
            while (true)
            {
                try
                {
                    var state = TryWrap(out var error);
                    if (state == WrapState.Unsupported)
                    {
                        Send("UNSUPPORTED " + error);
                        return;
                    }
                    if (state == WrapState.Wrapped)
                    {
                        // The IDE re-sends the XAML so that the visible tree carries source info.
                        Send("READY");
                        reported = true;
                    }
                }
                catch (Exception ex)
                {
                    Send("UNSUPPORTED " + OneLine(ex.Message));
                    return;
                }
                if (!reported && DateTime.UtcNow - started > TimeSpan.FromMinutes(2))
                {
                    Send("UNSUPPORTED The designer's XAML loader was not found.");
                    return;
                }
                Thread.Sleep(reported ? 1000 : 50);
            }
        }

        private enum WrapState { NotYet, Wrapped, AlreadyWrapped, Unsupported }

        private static WrapState TryWrap(out string error)
        {
            error = "";
            var xamlAssembly = FindLoadedAssembly("Avalonia.Markup.Xaml");
            var baseAssembly = FindLoadedAssembly("Avalonia.Base");
            if (xamlAssembly == null || baseAssembly == null) return WrapState.NotYet;

            if (_loaderInterface == null)
            {
                var config = xamlAssembly.GetType("Avalonia.Markup.Xaml.RuntimeXamlLoaderConfiguration");
                if (config?.GetProperty("CreateSourceInfo") == null)
                {
                    error = "This Avalonia version can't record XAML source positions (Avalonia 11.1 or later is required).";
                    return WrapState.Unsupported;
                }
                _loaderInterface = xamlAssembly.GetType("Avalonia.Markup.Xaml.AvaloniaXamlLoader+IRuntimeXamlLoader");
                if (_loaderInterface == null)
                {
                    error = "AvaloniaXamlLoader.IRuntimeXamlLoader not found.";
                    return WrapState.Unsupported;
                }
            }

            var locatorType = baseAssembly.GetType("Avalonia.AvaloniaLocator");
            var current = locatorType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (current == null) return WrapState.NotYet;
            var getService = current.GetType().GetMethod("GetService", new[] { typeof(Type) });
            var loader = getService?.Invoke(current, new object[] { _loaderInterface });
            if (loader == null) return WrapState.NotYet;
            if (ReferenceEquals(loader, _wrapped)) return WrapState.AlreadyWrapped;

            var proxy = LoaderProxy.Create(_loaderInterface, loader);
            var mutable = locatorType!.GetProperty("CurrentMutable", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
            var bind = mutable.GetType().GetMethods().First(m => m.Name == "Bind" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                .MakeGenericMethod(_loaderInterface);
            var helper = bind.Invoke(mutable, null);
            var toConstant = helper.GetType().GetMethods().First(m => m.Name == "ToConstant" && m.GetParameters().Length == 1);
            if (toConstant.IsGenericMethodDefinition) toConstant = toConstant.MakeGenericMethod(_loaderInterface);
            toConstant.Invoke(helper, new[] { proxy });
            _wrapped = proxy;
            return WrapState.Wrapped;
        }

        internal static Assembly? FindLoadedAssembly(string name) =>
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);

        // ---------------------------------------------------------------- hit testing

        internal static WeakReference? LastRoot;
        internal static SynchronizationContext? UiContext;

        private static void HandleHit(string id, double x, double y)
        {
            var context = UiContext;
            if (context == null || LastRoot?.Target == null)
            {
                Send($"MISS {id} The preview has not been loaded with source information yet.");
                return;
            }
            context.Post(_ =>
            {
                string reply;
                try
                {
                    reply = HitTester.Run(LastRoot?.Target, x, y, id);
                }
                catch (Exception ex)
                {
                    reply = $"MISS {id} {OneLine(ex.Message)}";
                }
                Send(reply);
            }, null);
        }

        internal static string OneLine(string? s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>Forwards every call to the designer's loader, forcing CreateSourceInfo and remembering the result.</summary>
    public class LoaderProxy : DispatchProxy
    {
        private object _target = null!;

        internal static object Create(Type loaderInterface, object target)
        {
            var create = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2)
                .MakeGenericMethod(loaderInterface, typeof(LoaderProxy));
            var proxy = create.Invoke(null, null);
            ((LoaderProxy)proxy)._target = target;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            if (targetMethod.Name == "Load" && args != null)
            {
                foreach (var arg in args)
                {
                    var property = arg?.GetType().GetProperty("CreateSourceInfo");
                    if (property != null && property.CanWrite) property.SetValue(arg, true);
                }
            }

            object? result;
            try
            {
                result = targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                // Keep the original exception: the designer turns it into the error (with line info) shown in the IDE.
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            if (targetMethod.Name == "Load" && result != null)
            {
                Inspector.LastRoot = new WeakReference(result);
                Inspector.UiContext = SynchronizationContext.Current ?? Inspector.UiContext;
            }
            return result;
        }
    }

    /// <summary>Finds the deepest visible visual under a point and the nearest ancestor that came from the document.</summary>
    internal static class HitTester
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static string Run(object? root, double x, double y, string id)
        {
            if (root == null) return $"MISS {id} The preview is gone.";
            var avaloniaBase = Inspector.FindLoadedAssembly("Avalonia.Base")!;
            var controls = Inspector.FindLoadedAssembly("Avalonia.Controls")!;
            var xaml = Inspector.FindLoadedAssembly("Avalonia.Markup.Xaml")!;
            var visualType = avaloniaBase.GetType("Avalonia.Visual")!;
            if (!visualType.IsInstanceOfType(root)) return $"MISS {id} The previewed document has no visual tree.";

            var getTopLevel = controls.GetType("Avalonia.Controls.TopLevel")!.GetMethod("GetTopLevel", BindingFlags.Public | BindingFlags.Static);
            var topLevel = getTopLevel?.Invoke(null, new[] { root }) ?? root;

            var sourceInfoType = xaml.GetType("Avalonia.Markup.Xaml.Diagnostics.XamlSourceInfo")!;
            var getSourceInfo = sourceInfoType.GetMethod("GetXamlSourceInfo", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null)!;

            var ctx = new Context(visualType, avaloniaBase, topLevel);
            var hit = ctx.HitTest(topLevel, x, y);
            if (hit == null) return $"MISS {id} Nothing at this point.";

            var documentUri = SourceUri(getSourceInfo.Invoke(null, new[] { root })) ?? ctx.FirstSourceUri(root, o => SourceUri(getSourceInfo.Invoke(null, new[] { o })));
            for (var v = hit; v != null; v = ctx.Parent(v))
            {
                if (ReferenceEquals(v, root))
                {
                    // The root object is created by the designer and only populated from the XAML, so it has no
                    // source info of its own: "line 0" stands for the root element.
                    var (rx, ry, rw, rh) = ctx.BoundsInTopLevel(v);
                    return string.Join(" ", "HIT", id, 0, 0, F(rx), F(ry), F(rw), F(rh), v.GetType().Name);
                }
                var info = getSourceInfo.Invoke(null, new[] { v });
                if (info == null) continue;
                // Controls compiled from other files may carry their own source info: only accept this document.
                if (!Equals(SourceUri(info), documentUri)) continue;
                var line = (int)sourceInfoType.GetProperty("LineNumber")!.GetValue(info);
                var column = (int)sourceInfoType.GetProperty("LinePosition")!.GetValue(info);
                if (line <= 0) continue;
                var (bx, by, bw, bh) = ctx.BoundsInTopLevel(v);
                return string.Join(" ", "HIT", id, line, column, F(bx), F(by), F(bw), F(bh), v.GetType().Name);
            }
            return $"MISS {id} {hit.GetType().Name} is not part of this document.";
        }

        private static string? SourceUri(object? info) => info?.GetType().GetProperty("SourceUri")?.GetValue(info)?.ToString();

        private static string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);

        private sealed class Context
        {
            private readonly PropertyInfo _isVisible;
            private readonly PropertyInfo _bounds;
            private readonly PropertyInfo _clipToBounds;
            private readonly PropertyInfo _children;
            private readonly PropertyInfo _parent;
            private readonly PropertyInfo? _zIndex;
            private readonly MethodInfo _translatePoint;
            private readonly ConstructorInfo _pointCtor;
            private readonly object _topLevel;

            public Context(Type visualType, Assembly avaloniaBase, object topLevel)
            {
                _topLevel = topLevel;
                _isVisible = visualType.GetProperty("IsVisible")!;
                _bounds = visualType.GetProperty("Bounds")!;
                _clipToBounds = visualType.GetProperty("ClipToBounds")!;
                _children = visualType.GetProperty("VisualChildren", Instance)!;
                _parent = visualType.GetProperty("VisualParent", Instance)!;
                _zIndex = visualType.GetProperty("ZIndex");
                var pointType = avaloniaBase.GetType("Avalonia.Point")!;
                _pointCtor = pointType.GetConstructor(new[] { typeof(double), typeof(double) })!;
                var candidates = avaloniaBase.GetType("Avalonia.VisualExtensions") is Type known
                    ? new[] { known }
                    : avaloniaBase.GetExportedTypes().Where(t => t.IsSealed && t.IsAbstract).ToArray();
                _translatePoint = candidates
                    .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    .First(m => m.Name == "TranslatePoint" && m.GetParameters().Length == 3 && m.GetParameters()[0].ParameterType == visualType);
            }

            public object? Parent(object visual) => _parent.GetValue(visual);

            /// <summary>Breadth-first search for the first descendant with a source URI.</summary>
            public string? FirstSourceUri(object root, Func<object, object?> uriOf)
            {
                var queue = new Queue<object>();
                queue.Enqueue(root);
                var visited = 0;
                while (queue.Count > 0 && visited++ < 10000)
                {
                    var v = queue.Dequeue();
                    if (!ReferenceEquals(v, root) && uriOf(v) is string uri) return uri;
                    if (_children.GetValue(v) is IEnumerable children)
                        foreach (var c in children) queue.Enqueue(c);
                }
                return null;
            }

            private (double W, double H) Size(object visual)
            {
                var rect = _bounds.GetValue(visual);
                var t = rect.GetType();
                return ((double)t.GetProperty("Width")!.GetValue(rect), (double)t.GetProperty("Height")!.GetValue(rect));
            }

            /// <summary>Point in the top level's coordinates → point in <paramref name="visual"/>'s coordinates.</summary>
            private (double X, double Y)? ToLocal(object visual, double x, double y)
            {
                var point = _pointCtor.Invoke(new object[] { x, y });
                var result = _translatePoint.Invoke(null, new[] { _topLevel, point, visual });
                if (result == null) return null;
                var t = result.GetType();
                return ((double)t.GetProperty("X")!.GetValue(result), (double)t.GetProperty("Y")!.GetValue(result));
            }

            public (double X, double Y, double W, double H) BoundsInTopLevel(object visual)
            {
                var point = _pointCtor.Invoke(new object[] { 0d, 0d });
                var origin = _translatePoint.Invoke(null, new[] { visual, point, _topLevel });
                var (w, h) = Size(visual);
                if (origin == null) return (0, 0, w, h);
                var t = origin.GetType();
                return ((double)t.GetProperty("X")!.GetValue(origin), (double)t.GetProperty("Y")!.GetValue(origin), w, h);
            }

            /// <summary>
            /// Geometric hit test: unlike input hit testing it also finds elements without a background (panels,
            /// text) and ignores IsHitTestVisible, which is what a designer wants.
            /// </summary>
            public object? HitTest(object visual, double x, double y)
            {
                if (!(bool)_isVisible.GetValue(visual)) return null;
                var local = ToLocal(visual, x, y);
                var (w, h) = Size(visual);
                var inside = local != null && local.Value.X >= 0 && local.Value.Y >= 0 && local.Value.X < w && local.Value.Y < h;
                if (!inside && (bool)_clipToBounds.GetValue(visual)) return null;

                if (_children.GetValue(visual) is IEnumerable children)
                {
                    var list = children.Cast<object>().Select((c, i) => (c, i)).ToList();
                    // Topmost first: higher ZIndex, then later siblings.
                    foreach (var (child, _) in list.OrderByDescending(p => ZIndex(p.c)).ThenByDescending(p => p.i))
                    {
                        var hit = HitTest(child, x, y);
                        if (hit != null) return hit;
                    }
                }
                return inside ? visual : null;
            }

            private int ZIndex(object visual) => _zIndex?.GetValue(visual) is int z ? z : 0;
        }
    }
}
