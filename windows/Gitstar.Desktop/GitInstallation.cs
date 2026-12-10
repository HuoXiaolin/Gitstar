using Microsoft.Win32;
using System.Security;

namespace Gitstar.Desktop;

internal static class GitInstallation
{
    internal const string DownloadPage = "https://git-scm.com/install/windows";
    internal const string MissingMessage = "未检测到可用的 Git for Windows。";
    internal static string PreferredPath { get; set; } = "";

    internal static string? Locate()
    {
        if (IsExecutable(PreferredPath)) return PreferredPath;

        var candidate = FindOnPath(Environment.GetEnvironmentVariable("PATH"));
        if (candidate != null) return candidate;

        foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            try
            {
                candidate = FindOnPath(Environment.GetEnvironmentVariable("PATH", scope));
                if (candidate != null) return candidate;
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { }
        }

        return FindInInstallations(RegisteredLocations().Concat(new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git"),
            Path.Combine(AppContext.BaseDirectory, "PortableGit")
        }));
    }

    internal static string? FindOnPath(string? path)
    {
        foreach (var entry in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(folder)) continue;
            var executable = Path.Combine(folder, "git.exe");
            if (IsExecutable(executable)) return executable;
        }
        return null;
    }

    internal static string? FindInInstallations(IEnumerable<string> roots)
    {
        foreach (var root in roots.Where(Path.IsPathFullyQualified))
        {
            foreach (var folder in new[] { "cmd", "bin" })
            {
                var executable = Path.Combine(root, folder, "git.exe");
                if (IsExecutable(executable)) return executable;
            }
        }
        return null;
    }

    private static bool IsExecutable(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetFileName(path).Equals("git.exe", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    private static IEnumerable<string> RegisteredLocations()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            string? path;
            try
            {
                using var local = RegistryKey.OpenBaseKey(hive, view);
                using var git = local.OpenSubKey(@"SOFTWARE\GitForWindows");
                path = git?.GetValue("InstallPath") as string;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { continue; }
            if (!string.IsNullOrWhiteSpace(path)) yield return path;
        }
    }
}

internal sealed class GitUnavailableException(string message, Exception? inner = null) : IOException(message, inner);
