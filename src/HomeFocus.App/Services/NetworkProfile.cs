using System.Runtime.InteropServices;

namespace HomeFocus.App.Services;

/// <summary>Whether Windows treats a connected network as public: the firewall rule for phone sync then doesn't apply.</summary>
public static class NetworkProfile
{
    private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    /// <summary>Names of connected networks whose category is Public; empty when none (or when it can't be read).</summary>
    public static List<string> PublicNetworks()
    {
        var result = new List<string>();
        try
        {
            if (Type.GetTypeFromCLSID(NetworkListManager) is not { } t) return result;
            dynamic nlm = Activator.CreateInstance(t)!;
            foreach (dynamic net in nlm.GetNetworks(1)) // NLM_ENUM_NETWORK_CONNECTED
                if ((int)net.GetCategory() == 0) // NLM_NETWORK_CATEGORY_PUBLIC
                    result.Add((string)net.GetName());
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
        }
        return result;
    }
}
