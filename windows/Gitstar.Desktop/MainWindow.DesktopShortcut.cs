using System.Runtime.InteropServices;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private string ShortcutFolder => smokeMode ? Path.Combine(store.Root, "Desktop")
        : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    private void CompleteDesktopShortcut(PendingInstallation item, InstalledApp app)
    {
        if (!item.CreateShortcut || !settings.CreateDesktopShortcut || app.Portable) return;
        try
        {
            var desktop = ShortcutFolder;
            if (smokeMode) Directory.CreateDirectory(desktop);
            var shared = smokeMode ? "" : Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (WindowsServices.EnsureDesktopShortcut(app, desktop, shared))
                currentOperation.Value?.Results.Add("已创建桌面快捷方式 · " + app.Name);
        }
        catch (Exception error)
        {
            currentOperation.Value?.Results.Add("软件已安装，桌面快捷方式创建失败 · " + error.Message);
        }
    }
}

public static partial class WindowsServices
{
    internal static bool EnsureDesktopShortcut(InstalledApp app, string desktop, string shared)
    {
        var program = app.ExecutablePath;
        if (!Path.IsPathFullyQualified(program) || program.StartsWith(@"\\") ||
            !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(program)) return false;
        if (!Directory.Exists(desktop)) throw new DirectoryNotFoundException("无法访问桌面目录");
        var name = string.Concat(app.Name.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        if (name.Length is 0 or > 120) name = Path.GetFileNameWithoutExtension(program);
        var file = name + ".lnk";
        foreach (var folder in new[] {desktop, shared}.Where(Directory.Exists))
        {
            if (File.Exists(Path.Combine(folder, file))) return false;
            foreach (var link in Directory.EnumerateFiles(folder, "*.lnk"))
                if (string.Equals(ShortcutProgram(link), program, StringComparison.OrdinalIgnoreCase)) return false;
        }

        var temporary = Path.Combine(desktop, Guid.NewGuid().ToString("N") + ".lnk");
        object? shell = null, shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            shortcut = ((dynamic)shell!).CreateShortcut(temporary);
            ((dynamic)shortcut).TargetPath = program;
            ((dynamic)shortcut).WorkingDirectory = Path.GetDirectoryName(program)!;
            ((dynamic)shortcut).Save();
            File.Move(temporary, Path.Combine(desktop, file));
            return true;
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
