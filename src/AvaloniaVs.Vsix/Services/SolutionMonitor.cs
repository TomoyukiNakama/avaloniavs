using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace AvaloniaVs.Services
{
    /// <summary>
    /// Notifies previewers when projects appear in the solution, so a document opened before its solution finished
    /// loading recovers on its own (Rider gets this from riderSolutionLifecycle.isProjectModelReady).
    /// </summary>
    internal sealed class SolutionMonitor : IVsSolutionEvents, IVsSolutionLoadEvents
    {
        private static SolutionMonitor? _instance;
        private uint _cookie;

        /// <summary>Raised (on the UI thread) whenever a project or solution was opened/loaded.</summary>
        public static event EventHandler? ProjectsChanged;

        /// <summary>When the last project was added; CPS projects keep evaluating for a while after that.</summary>
        public static DateTime LastChangeUtc { get; private set; } = DateTime.MinValue;

        public static bool IsAdvised => _instance != null;

        public static void Initialize(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_instance != null) return;
            if (services.GetService(typeof(SVsSolution)) is IVsSolution solution)
            {
                _instance = new SolutionMonitor();
                solution.AdviseSolutionEvents(_instance, out _instance._cookie);
            }
        }

        private static int Changed()
        {
            LastChangeUtc = DateTime.UtcNow;
            ProjectsChanged?.Invoke(null, EventArgs.Empty);
            return VSConstants.S_OK;
        }

        public int OnAfterOpenProject(IVsHierarchy pHierarchy, int fAdded) => Changed();
        public int OnAfterLoadProject(IVsHierarchy pStubHierarchy, IVsHierarchy pRealHierarchy) => Changed();
        public int OnAfterOpenSolution(object pUnkReserved, int fNewSolution) => Changed();
        public int OnAfterBackgroundSolutionLoadComplete() => Changed();

        public int OnQueryCloseProject(IVsHierarchy pHierarchy, int fRemoving, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeCloseProject(IVsHierarchy pHierarchy, int fRemoved) => VSConstants.S_OK;
        public int OnQueryUnloadProject(IVsHierarchy pRealHierarchy, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeUnloadProject(IVsHierarchy pRealHierarchy, IVsHierarchy pStubHierarchy) => VSConstants.S_OK;
        public int OnQueryCloseSolution(object pUnkReserved, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeCloseSolution(object pUnkReserved) => VSConstants.S_OK;
        public int OnAfterCloseSolution(object pUnkReserved) => VSConstants.S_OK;
        public int OnBeforeOpenSolution(string pszSolutionFilename) => VSConstants.S_OK;
        public int OnBeforeBackgroundSolutionLoadBegins() => VSConstants.S_OK;
        public int OnQueryBackgroundLoadProjectBatch(out bool pfShouldDelayLoadToNextIdle)
        {
            pfShouldDelayLoadToNextIdle = false;
            return VSConstants.S_OK;
        }
        public int OnBeforeLoadProjectBatch(bool fIsBackgroundIdleBatch) => VSConstants.S_OK;
        public int OnAfterLoadProjectBatch(bool fIsBackgroundIdleBatch) => Changed();
    }
}
