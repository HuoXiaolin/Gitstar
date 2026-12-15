using System.Runtime.InteropServices;
using System.Text;
namespace Gitstar.Desktop;
public static partial class WindowsServices
{
    private enum MsiInstallState
    {
        MoreData = -3, Unknown = -1, Advertised = 1, Absent = 2, Local = 3, Installed = 5
    }

    private delegate int MsiTextReader(StringBuilder value, ref uint length);

    public static string MsiPlatform(string path)
    {
        var error=MsiGetSummaryInformation(0,Path.GetFullPath(path),0,out var handle);
        if(error!=0)throw new IOException($"无法读取 MSI 架构信息（{error}），安装包已保存，未打开安装器。");
        try{
            var buffer=new StringBuilder(256);uint count=(uint)buffer.Capacity;
            error=MsiSummaryInfoGetProperty(handle,7,out var type,out _,IntPtr.Zero,buffer,ref count);
            if(error==234 && count<4096){buffer=new StringBuilder((int)count+1);count=(uint)buffer.Capacity;error=MsiSummaryInfoGetProperty(handle,7,out type,out _,IntPtr.Zero,buffer,ref count);}
            if(error!=0 || type!=30)throw new IOException("MSI 未提供可识别的架构信息，安装包已保存，未打开安装器。");
            return buffer.ToString();
        }finally{MsiCloseHandle(handle);}
    }
    [DllImport("msi.dll",EntryPoint="MsiGetSummaryInformationW",CharSet=CharSet.Unicode)] private static extern uint MsiGetSummaryInformation(uint database,string path,uint count,out uint summary);
    [DllImport("msi.dll",EntryPoint="MsiSummaryInfoGetPropertyW",CharSet=CharSet.Unicode)] private static extern uint MsiSummaryInfoGetProperty(uint summary,uint property,out uint type,out int value,IntPtr time,StringBuilder text,ref uint count);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);

    private static string ReadMsiText(MsiTextReader read, int success = 0, int moreData = 234)
    {
        var text = new StringBuilder(512);
        var length = (uint)text.Capacity;
        var result = read(text, ref length);
        if (result == moreData && length < 32768)
        {
            text = new StringBuilder((int)length + 1);
            length = (uint)text.Capacity;
            result = read(text, ref length);
        }
        return result == success ? text.ToString() : "";
    }

    internal static bool MachineMsi(string path) => MsiProperty(path, "ALLUSERS") == "1";
    internal static string MsiProductVersion(string path) => MsiProperty(path, "ProductVersion");

    private static string MsiProperty(string path, string name)
    {
        if (MsiOpenDatabase(Path.GetFullPath(path), IntPtr.Zero, out var database) != 0) return "";
        try
        {
            if (MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property`='{name}'", out var view) != 0)
                return "";
            try
            {
                if (MsiViewExecute(view, 0) != 0 || MsiViewFetch(view, out var record) != 0) return "";
                try { return ReadMsiText((StringBuilder value, ref uint size) => (int)MsiRecordGetString(record, 1, value, ref size)); }
                finally { MsiCloseHandle(record); }
            }
            finally { MsiCloseHandle(view); }
        }
        finally { MsiCloseHandle(database); }
    }

    private static List<string> MsiInstalledExecutables(string product, CancellationToken ct)
    {
        var paths = new List<string>();
        var package = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiGetProductInfo(product, "LocalPackage", text, ref length));
        if (!Path.IsPathFullyQualified(package) || package.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(package)) return paths;
        if (MsiOpenDatabase(package, IntPtr.Zero, out var database) != 0) return paths;
        try
        {
            // All files in an MSI component share its installed directory.
            const string query = "SELECT `Component`.`ComponentId`, `File`.`FileName`, `Component`.`KeyPath`, `File`.`File` FROM `Component`, `File` WHERE `Component`.`Component` = `File`.`Component_`";
            if (MsiDatabaseOpenView(database, query, out var view) != 0) return paths;
            try
            {
                if (MsiViewExecute(view, 0) != 0) return paths;
                var componentPaths = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                while (MsiViewFetch(view, out var record) == 0)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var name = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiRecordGetString(record, 2, text, ref length));
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        var component = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiRecordGetString(record, 1, text, ref length));
                        if (!Guid.TryParse(component, out _)) continue;
                        if (!componentPaths.TryGetValue(component, out var componentPath))
                        {
                            componentPath = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiGetComponentPath(product, component, text, ref length),
                                (int)MsiInstallState.Local, (int)MsiInstallState.MoreData);
                            componentPaths[component] = componentPath;
                        }
                        if (componentPath.Length == 0) continue;
                        var key = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiRecordGetString(record, 3, text, ref length));
                        var file = ReadMsiText((StringBuilder text, ref uint length) => (int)MsiRecordGetString(record, 4, text, ref length));
                        var path = MsiComponentExecutable(componentPath, name, file == key);
                        if (path.Length > 0) paths.Add(path);
                    }
                    finally { MsiCloseHandle(record); }
                }
            }
            finally { MsiCloseHandle(view); }
        }
        finally { MsiCloseHandle(database); }
        return paths;
    }

    internal static string MsiComponentExecutable(string componentPath, string fileName, bool isKeyFile)
    {
        if (!Path.IsPathFullyQualified(componentPath) || componentPath.StartsWith(@"\\", StringComparison.Ordinal)) return "";
        var keyFileExists = File.Exists(componentPath);
        if (isKeyFile && keyFileExists && componentPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return componentPath;

        var folder = keyFileExists ? Path.GetDirectoryName(componentPath) : Directory.Exists(componentPath) ? componentPath : null;
        if (folder == null) return "";
        foreach (var name in fileName.Split('|').Reverse())
        {
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) return path;
        }
        return "";
    }

    [DllImport("msi.dll", EntryPoint = "MsiQueryProductStateW", CharSet = CharSet.Unicode)]
    private static extern MsiInstallState MsiQueryProductState(string product);
    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoW", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfo(string product, string property, StringBuilder value, ref uint length);
    [DllImport("msi.dll", EntryPoint = "MsiGetComponentPathW", CharSet = CharSet.Unicode)]
    private static extern MsiInstallState MsiGetComponentPath(string product, string component, StringBuilder path, ref uint length);
    [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", EntryPoint = "MsiRecordGetStringW", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
}
