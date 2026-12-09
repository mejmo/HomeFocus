using System.ComponentModel;
using System.Diagnostics;
using HomeFocus.Core.Sync;

namespace HomeFocus.App.Services;

/// <summary>
/// The inbound firewall rule for phone sync: this program, TCP <see cref="PhoneSyncServer.DefaultPort"/>, private networks only.
/// HomeFocus installs per user, so adding or removing the rule asks for elevation (UAC) once.
/// </summary>
public static class SyncFirewall
{
    public const string RuleName = "HomeFocus phone sync";

    public static bool Exists() => Run(false, $"advfirewall firewall show rule name=\"{RuleName}\"") == 0;

    /// <summary>Adds the rule; false when the user declined the UAC prompt or netsh failed.</summary>
    public static Task<bool> AddAsync() => Task.Run(() =>
    {
        var exe = Environment.ProcessPath ?? "";
        // drop an old rule first (e.g. one pointing at a previous install location)
        return Run(true, $"advfirewall firewall delete rule name=\"{RuleName}\"") >= 0
               && Run(true, $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP " +
                            $"localport={PhoneSyncServer.DefaultPort} profile=private program=\"{exe}\" enable=yes") == 0;
    });

    public static Task<bool> RemoveAsync() => Task.Run(() => !Exists() || Run(true, $"advfirewall firewall delete rule name=\"{RuleName}\"") == 0);

    /// <summary>netsh's exit code, or -1 when it could not run (UAC declined).</summary>
    private static int Run(bool elevated, string args)
    {
        var psi = new ProcessStartInfo("netsh.exe", args)
        {
            UseShellExecute = elevated,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        if (elevated) psi.Verb = "runas";
        else psi.RedirectStandardOutput = true;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return -1;
            if (!elevated) p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (Win32Exception)
        {
            return -1;
        }
    }
}
