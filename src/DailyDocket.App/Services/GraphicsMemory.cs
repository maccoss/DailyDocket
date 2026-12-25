using Microsoft.Win32;

namespace DailyDocket.App.Services;

/// <summary>How much memory of its own the largest graphics card has.</summary>
public static class GraphicsMemory
{
    private const string DisplayAdapters = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>
    /// The dedicated memory in bytes, or 0 when no card reports any. Read from the display drivers'
    /// registry keys: WMI's AdapterRAM stops at 4 GB, and asking a graphics API counts the memory
    /// integrated graphics borrows from the computer (48 GB on skiddaw, December 2026).
    /// </summary>
    public static long DedicatedBytes()
    {
        long most = 0;
        try
        {
            using var adapters = Registry.LocalMachine.OpenSubKey(DisplayAdapters);
            foreach (var name in adapters?.GetSubKeyNames() ?? [])
            {
                // Beside the adapters (0000, 0001...) are keys such as Properties, closed to users.
                if (!int.TryParse(name, out _))
                {
                    continue;
                }

                using var adapter = adapters!.OpenSubKey(name);
                most = Math.Max(most, adapter?.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long bytes => bytes,
                    byte[] { Length: 8 } bytes => BitConverter.ToInt64(bytes),
                    _ => 0,
                });
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Unknown counts as none: the CPU always works.
        }

        return most;
    }
}
