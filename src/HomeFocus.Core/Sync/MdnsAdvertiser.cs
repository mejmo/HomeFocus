using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace HomeFocus.Core.Sync;

/// <summary>
/// Announces the sync endpoint on the local network as "_homefocus._tcp" through Windows' own mDNS
/// responder (DnsServiceRegister, Windows 10+), so the phone finds the PC even when its address changes.
/// Failure is harmless: the QR code also carries the addresses.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_homefocus._tcp.local";

    private IntPtr _instance;
    private IntPtr _registerRequest;
    private DnsServiceRegisterComplete? _callback; // kept alive while registered
    private bool _registered;

    /// <param name="pcId">Stable id of this PC; only a short hash of it is published (TXT "id").</param>
    public bool Start(int port, string pcId)
    {
        try
        {
            var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pcId)))[..8].ToLowerInvariant();
            var host = Environment.MachineName.ToLowerInvariant() + ".local";
            string[] keys = ["v", "id"];
            string[] values = ["1", tag];
            _instance = DnsServiceConstructInstance($"HomeFocus-{tag}.{ServiceType}", host, IntPtr.Zero, IntPtr.Zero,
                (ushort)port, 0, 0, (uint)keys.Length, keys, values);
            if (_instance == IntPtr.Zero) return false;

            _callback = (_, _, inst) => { if (inst != IntPtr.Zero) DnsServiceFreeInstance(inst); };
            var req = new DnsServiceRegisterRequest
            {
                Version = 1, // DNS_QUERY_REQUEST_VERSION1
                InterfaceIndex = 0,
                pServiceInstance = _instance,
                pRegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(_callback),
            };
            _registerRequest = Marshal.AllocHGlobal(Marshal.SizeOf<DnsServiceRegisterRequest>());
            Marshal.StructureToPtr(req, _registerRequest, false);
            var rc = DnsServiceRegister(_registerRequest, IntPtr.Zero);
            _registered = rc == DnsRequestPending;
            return _registered;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_registered)
        {
            // Deregistration is asynchronous and still reads the request and the instance: both stay allocated
            // (a few bytes, once per app run) rather than risk a use-after-free.
            try { DnsServiceDeRegister(_registerRequest, IntPtr.Zero); } catch (EntryPointNotFoundException) { }
            _registered = false;
        }
        else if (_instance != IntPtr.Zero)
        {
            DnsServiceFreeInstance(_instance);
            _instance = IntPtr.Zero;
        }
    }

    private const uint DnsRequestPending = 9506;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DnsServiceRegisterComplete(uint status, IntPtr context, IntPtr instance);

    [StructLayout(LayoutKind.Sequential)]
    private struct DnsServiceRegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr pServiceInstance;
        public IntPtr pRegisterCompletionCallback;
        public IntPtr pQueryContext;
        public IntPtr hCredentials;
        public int unicastEnabled;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DnsServiceConstructInstance(string serviceName, string hostName, IntPtr ip4, IntPtr ip6, ushort port,
        ushort priority, ushort weight, uint propertiesCount, string[] keys, string[] values);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);
}
