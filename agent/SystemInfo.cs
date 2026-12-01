using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Shellbridge;

/// <summary>This PC and who runs the agent, as the window shows them and hello reports them to the relay.</summary>
sealed record SystemInfo(string Host, string User, string Os, bool Elevated, string PowerShell, string Pc)
{
    // The service's helper is SYSTEM: it reports whoever is signed in to its session, and whether PowerShell runs elevated.
    public static SystemInfo Read() => new(
        Environment.MachineName,
        UserSession.Helper ? UserSession.SignedIn() ?? "nobody signed in" : $"{Environment.UserDomainName}\\{Environment.UserName}",
        OsName(),
        UserSession.Helper ? UserSession.PowerShellElevated() : Environment.IsPrivilegedProcess,
        "",
        PcId());

    /// <summary>
    /// Tells this PC apart in the admin panel across sessions: a hash of Windows' machine id and the computer
    /// name (so cloned PCs with their own names stay apart), never the id itself.
    /// </summary>
    static string PcId()
    {
        string? machine = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machine = k?.GetValue("MachineGuid") as string;
        }
        catch
        {
            // Unreadable: the computer name alone.
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"shellbridge-pc\n{machine}\n{Environment.MachineName.ToUpperInvariant()}"));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    static string OsName()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var name = k?.GetValue("ProductName") as string ?? "Windows";
            var build = k?.GetValue("CurrentBuildNumber") as string ?? "";
            var display = k?.GetValue("DisplayVersion") as string;
            var ubr = k?.GetValue("UBR") is int u ? $".{u}" : "";
            // ProductName still says Windows 10 on Windows 11.
            if (int.TryParse(build, out var b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
            return $"{name}{(display is null ? "" : " " + display)} (build {build}{ubr})";
        }
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }
}
