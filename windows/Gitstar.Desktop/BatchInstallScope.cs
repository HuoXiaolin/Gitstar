using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;

namespace Gitstar.Desktop;

internal static class BatchInstallScope
{
    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool MachineRegistration(InstalledApp app)
    {
        if (app.Portable) return false;
        if (app.Id.StartsWith("LocalMachine/", StringComparison.OrdinalIgnoreCase)) return true;
        if (app.Id.StartsWith("CurrentUser/", StringComparison.OrdinalIgnoreCase)) return false;
        var location = app.ExecutablePath.Length > 0 ? app.ExecutablePath : app.Location;
        if (string.IsNullOrEmpty(location) || !Path.IsPathFullyQualified(location)) return false;
        var full = Path.GetFullPath(location);
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Any(root => root.Length > 0
                && full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool NeedsAdministrator(InstalledApp app, SilentInstaller installer, string path)
    {
        if (app.Portable) return false;
        if (MachineRegistration(app)) return true;
        if (installer.Engine == "MSI") return WindowsServices.MachineMsi(path);
        return RequestsAdministrator(path);
    }

    // Map input as resource data only. Never run a package to determine its requested execution level.
    private static bool RequestsAdministrator(string path)
    {
        const uint loadAsResource = 0x20 | 0x40;
        var module = LoadLibraryExW(Path.GetFullPath(path), IntPtr.Zero, loadAsResource);
        if (module == IntPtr.Zero) return false;
        try
        {
            var resource = FindResourceW(module, 1, 24);
            if (resource == IntPtr.Zero) return false;
            var size = SizeofResource(module, resource);
            if (size == 0 || size > 256 * 1024) return false;
            var ptr = LockResource(LoadResource(module, resource));
            if (ptr == IntPtr.Zero) return false;
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            using var identity = WindowsIdentity.GetCurrent();
            const int tokenElevationType = 18;
            const int limited = 3;
            var splitToken = GetTokenInformation(identity.AccessToken, tokenElevationType, out var kind,
                sizeof(int), out _) && kind == limited;
            return RequiresAdministrator(bytes, splitToken);
        }
        finally { FreeLibrary(module); }
    }

    internal static bool RequiresAdministrator(byte[] manifest, bool splitToken)
    {
        try
        {
            using var input = new MemoryStream(manifest, false);
            using var xml = XmlReader.Create(input, new XmlReaderSettings
                { DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=256*1024 });
            var doc = XDocument.Load(xml);
            return doc.Descendants().Any(element => element.Name.LocalName == "requestedExecutionLevel"
                && ((string?)element.Attribute("level") == "requireAdministrator"
                    || splitToken && (string?)element.Attribute("level") == "highestAvailable"));
        }
        catch (XmlException) { return false; }
    }

    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
        int infoClass, out int value, int size, out int required);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern IntPtr FindResourceW(IntPtr module, nint name, nint type);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
}
