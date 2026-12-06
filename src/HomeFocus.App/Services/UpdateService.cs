using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Threading;
using HomeFocus.App.Localization;
using HomeFocus.Core.Data;
using HomeFocus.Core.Updates;

namespace HomeFocus.App.Services;

/// <summary>
/// Checks GitHub Releases for a newer version and installs it: the installer is downloaded,
/// must carry a valid signature from the same publisher as the running app, and runs silently.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(12);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) }; // first check soon after start
    private readonly SettingsStore _settings;

    public UpdateService(SettingsStore settings)
    {
        _settings = settings;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"HomeFocus/{Current}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = Every;
            if (_settings.GetBool(SettingKeys.UpdateCheck, true)) await CheckAsync();
        };
        _timer.Start();
    }

    /// <summary>The running version (set by the release build; 1.0.0 in local builds).</summary>
    public static Version Current { get; } = ReleaseInfo.ParseVersion(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion) ?? new Version(0, 0, 0);

    public ReleaseInfo? Available { get; private set; }
    public bool IsChecking { get; private set; }
    public bool IsInstalling { get; private set; }
    public string Status { get; private set; } = "";

    /// <summary>Raised on the UI thread whenever <see cref="Available"/> or <see cref="Status"/> changes.</summary>
    public event EventHandler? Changed;

    public async Task CheckAsync()
    {
        if (IsChecking || IsInstalling) return;
        IsChecking = true;
        SetStatus(Loc.T("update.checking"));
        try
        {
            var json = await _http.GetStringAsync(ReleaseInfo.LatestApi);
            var r = ReleaseInfo.Parse(json);
            Available = r is not null && r.IsNewerThan(Current) ? r : null;
            SetStatus(Available is { } a ? Loc.F("update.available", a.Version.ToString(3)) : Loc.F("update.upToDate", Current.ToString(3)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                       or KeyNotFoundException or InvalidOperationException)
        {
            SetStatus(Loc.T("update.checkFailed"));
        }
        finally
        {
            IsChecking = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Downloads, verifies and starts the installer, which closes and restarts the app.</summary>
    public async Task InstallAsync()
    {
        if (Available is not { } r || IsInstalling) return;
        IsInstalling = true;
        SetStatus(Loc.F("update.downloading", r.Version.ToString(3)));
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "HomeFocus-update");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, r.InstallerName);
            await using (var src = await _http.GetStreamAsync(r.InstallerUrl))
            await using (var dst = File.Create(file))
                await src.CopyToAsync(dst);

            if (!IsTrusted(file))
            {
                File.Delete(file);
                SetStatus(Loc.T("update.untrusted"));
                OpenPage();
                return;
            }
            SetStatus(Loc.T("update.installing"));
            // The installer stops this process itself; /RESTARTAPP=1 starts the new version afterwards.
            Process.Start(new ProcessStartInfo(file)
            {
                ArgumentList = { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RESTARTAPP=1" },
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus(Loc.F("update.failed", ex.Message));
        }
        finally
        {
            IsInstalling = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void OpenPage() =>
        Process.Start(new ProcessStartInfo(Available?.PageUrl ?? $"https://github.com/{ReleaseInfo.Repo}/releases/latest") { UseShellExecute = true });

    private void SetStatus(string text)
    {
        Status = text;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Valid Authenticode signature whose signer matches the running app's signer.
    /// An unsigned running app (local build) never installs automatically.
    /// </summary>
    private static bool IsTrusted(string file)
    {
        var own = SignerSubject(Environment.ProcessPath ?? "");
        return own is not null && VerifyTrust(file) && SignerSubject(file) == own;
    }

    private static string? SignerSubject(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057 // no replacement for reading the signer of a signed file
            using var cert = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            return cert.Subject;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    // ---- WinVerifyTrust: is the signature valid and chained to a trusted root? ----

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;           // 2 = no UI
        public uint fdwRevocationChecks;  // 0 = none
        public uint dwUnionChoice;        // 1 = file
        public IntPtr pFile;
        public uint dwStateAction;        // 0 = ignore
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);

    private static bool VerifyTrust(string file)
    {
        var info = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = file };
        var pInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(info, pInfo, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,
                dwUnionChoice = 1,
                pFile = pInfo,
            };
            var action = GenericVerifyV2;
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(pInfo);
            Marshal.FreeHGlobal(pInfo);
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _http.Dispose();
    }
}
