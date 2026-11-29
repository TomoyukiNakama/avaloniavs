using System;
using System.ComponentModel;
using System.Text.RegularExpressions;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Recognises preview host failures caused by machine policy (AppLocker / Software Restriction Policies, Windows
    /// Defender Application Control, antivirus) and explains what can be changed. Matching uses the language-neutral
    /// error codes, so it also works on localised Windows.
    /// </summary>
    public static class PolicyBlockDiagnostics
    {
        // 0x800704EC / 1260  ERROR_ACCESS_DISABLED_BY_POLICY        (AppLocker, SRP: "blocked by group policy")
        // 0x800711C7 / 4551  ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (WDAC: "An Application Control policy has blocked this file")
        // 0x800700E1 / 225   ERROR_VIRUS_INFECTED                   (antivirus)
        // 0x800700E2 / 226   ERROR_VIRUS_DELETED
        private static readonly Regex Pattern = new Regex(
            @"0x800704EC|0x800711C7|0x800700E1|0x800700E2|blocked by group policy|Application Control policy",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly int[] PolicyErrors = { 1260, 4551, 225, 226 };

        /// <summary>True when <paramref name="ex"/> (e.g. from Process.Start) is a policy/antivirus block.</summary>
        public static bool IsPolicyBlock(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is Win32Exception w && Array.IndexOf(PolicyErrors, w.NativeErrorCode) >= 0) return true;
                if (Pattern.IsMatch(e.Message)) return true;
            }
            return false;
        }

        /// <summary>True when the host's output shows that a policy/antivirus blocked a file.</summary>
        public static bool IsPolicyBlock(string? output) => !string.IsNullOrEmpty(output) && Pattern.IsMatch(output);

        /// <summary>Advice for a blocked host, tailored to the files that appear in <paramref name="output"/>.</summary>
        public static string Explain(PreviewerParameters parameters, string? output)
        {
            var text = output ?? "";
            var hint = "It looks like a security policy (AppLocker / Application Control / antivirus) blocked the previewer.";
            var host = parameters.PreviewHostPath;
            if (!string.IsNullOrEmpty(host) && text.IndexOf(System.IO.Path.GetFileNameWithoutExtension(host), StringComparison.OrdinalIgnoreCase) >= 0)
                hint += "\n- avaloniavs' preview host (" + host + ") was blocked: ask your administrator to allow it (it is part of the extension).";
            hint += "\n- If running code from %TEMP% is not allowed: set \"Shadow copy folder\" to an allowed folder, or turn off \"Use shadow copy\" to run from the build output.";
            hint += "\n- Otherwise ask your administrator to allow dotnet.exe, AvaloniaVs.PreviewHost.dll, Avalonia.Designer.HostApp.dll and your app's build output (see docs/ENTERPRISE.md).";
            return hint;
        }
    }
}
