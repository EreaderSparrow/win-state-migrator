using System.Runtime.InteropServices;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Safe COM wrapper around Windows CoreAudio CPolicyConfigClient (mmsys.cpl internal API)
/// used to preserve the user's real Default Speaker/Headset during Virtual Mic driver installation
/// and optionally auto-switch Default Communications/Recording Mic while streaming to Discord.
/// </summary>
public static class AudioPolicyConfig
{
    public enum ERole : uint
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class CPolicyConfigClient
    {
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();

        [PreserveSig]
        int SetDefaultEndpoint(
            [In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            [In, MarshalAs(UnmanagedType.U4)] ERole role);

        [PreserveSig] int SetEndpointVisibility();
    }

    public static bool SetDefaultEndpointAllRoles(string? mmDeviceId)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId)) return false;

        object? comObj = null;
        try
        {
            comObj = new CPolicyConfigClient();
            if (comObj is not IPolicyConfig policy) return false;

            var hr1 = policy.SetDefaultEndpoint(mmDeviceId, ERole.eConsole);
            var hr2 = policy.SetDefaultEndpoint(mmDeviceId, ERole.eMultimedia);
            var hr3 = policy.SetDefaultEndpoint(mmDeviceId, ERole.eCommunications);
            return hr1 >= 0 || hr2 >= 0 || hr3 >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }
    }

    public static bool SetDefaultEndpointForRole(string? mmDeviceId, ERole role)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId)) return false;

        object? comObj = null;
        try
        {
            comObj = new CPolicyConfigClient();
            if (comObj is not IPolicyConfig policy) return false;
            return policy.SetDefaultEndpoint(mmDeviceId, role) >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }
    }
}
