using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace AvaloniaVs.Services
{
    /// <summary>
    /// Raises events around solution builds. Like AvaloniaRider's BuildHost.building, previewers use it to release
    /// the output assemblies while MSBuild needs them and to restart with fresh binaries afterwards.
    /// </summary>
    internal sealed class BuildMonitor : IVsUpdateSolutionEvents2
    {
        private static BuildMonitor? _instance;
        private uint _cookie;

        public static event EventHandler? BuildStarted;
        public static event EventHandler<bool>? BuildFinished; // arg: succeeded

        public static bool IsBuilding { get; private set; }

        public static bool IsAdvised => _instance != null;

        public static void Initialize(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_instance != null) return;
            if (services.GetService(typeof(SVsSolutionBuildManager)) is IVsSolutionBuildManager2 manager)
            {
                _instance = new BuildMonitor();
                manager.AdviseUpdateSolutionEvents(_instance, out _instance._cookie);
            }
        }

        public int UpdateSolution_Begin(ref int pfCancelUpdate)
        {
            IsBuilding = true;
            OutputLog.Write($"Build started ({BuildStarted?.GetInvocationList().Length ?? 0} previews listening)");
            BuildStarted?.Invoke(this, EventArgs.Empty);
            return VSConstants.S_OK;
        }

        public int UpdateSolution_Done(int fSucceeded, int fModified, int fCancelCommand)
        {
            IsBuilding = false;
            OutputLog.Write($"Build finished (succeeded: {fSucceeded != 0}, {BuildFinished?.GetInvocationList().Length ?? 0} previews listening)");
            BuildFinished?.Invoke(this, fSucceeded != 0);
            return VSConstants.S_OK;
        }

        public int UpdateSolution_Cancel()
        {
            IsBuilding = false;
            BuildFinished?.Invoke(this, false);
            return VSConstants.S_OK;
        }

        public int UpdateSolution_StartUpdate(ref int pfCancelUpdate) => VSConstants.S_OK;
        public int OnActiveProjectCfgChange(IVsHierarchy pIVsHierarchy) => VSConstants.S_OK;
        public int UpdateProjectCfg_Begin(IVsHierarchy pHierProj, IVsCfg pCfgProj, IVsCfg pCfgSln, uint dwAction, ref int pfCancel) => VSConstants.S_OK;
        public int UpdateProjectCfg_Done(IVsHierarchy pHierProj, IVsCfg pCfgProj, IVsCfg pCfgSln, uint dwAction, int fSuccess, int fCancel) => VSConstants.S_OK;
    }
}
