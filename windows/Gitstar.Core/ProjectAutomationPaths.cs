namespace Gitstar.Core;

public static class ProjectAutomationPaths
{
    public static string SourceDirectory(string path)
    {
        var full = FullPath(path);
        return File.Exists(full) ? Path.GetDirectoryName(full)! : full;
    }

    public static string FullPath(string path)
    {
        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path)) throw new IOException("请填写完整路径，或使用“选择目录”。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static ProjectAutomation WithSource(ProjectAutomation config, string source, string projectName, string? releaseChoice = null)
    {
        var currentSource = SourceDirectory(source);
        if (releaseChoice != null)
        {
            var automatic = string.IsNullOrWhiteSpace(releaseChoice);
            var chosen = automatic ? SuggestReleaseDirectory(currentSource, projectName) : FullPath(releaseChoice);
            return Relocate(config, currentSource, chosen, automatic);
        }
        var moved = !SamePath(currentSource, config.SourceFolder);
        var follow = config.FollowSourceRelease ?? LegacyFollowsSource(config, projectName);
        if (moved && !Directory.Exists(config.ReleaseFolder)) follow = true;
        var release = follow ? SuggestReleaseDirectory(currentSource, projectName) : config.ReleaseFolder;
        return Relocate(config, currentSource, release, follow);
    }

    public static ProjectAutomation WithRelease(ProjectAutomation config, string release, string projectName)
    {
        if (string.IsNullOrWhiteSpace(release))
            return Relocate(config, config.SourceFolder, SuggestReleaseDirectory(config.SourceFolder, projectName), true);
        return Relocate(config, config.SourceFolder, FullPath(release), false);
    }

    public static string SuggestReleaseDirectory(string source, string projectName)
    {
        if (!Path.IsPathFullyQualified(source)) return "";
        var suggested = "";
        for (var directory = new DirectoryInfo(source); directory?.Parent != null; directory = directory.Parent)
        {
            if (!IsNamed(directory.Name, "Github_Source") && !IsNamed(directory.Name, "Github-Source")) continue;
            var relative = RelativeChild(directory.FullName, source) ?? Rules.SafeSegment(projectName);
            suggested = Path.Combine(directory.Parent.FullName, "Github_Releases", relative);
            if (Directory.Exists(suggested)) return suggested;
            var alternate = Path.Combine(directory.Parent.FullName, "Github-Releases", relative);
            if (Directory.Exists(alternate)) return alternate;
            break;
        }
        foreach (var folder in new[] { "release", "releases", "dist" })
        {
            var path = Path.Combine(source, folder);
            if (Directory.Exists(path)) return path;
        }
        return suggested;
    }

    private static bool LegacyFollowsSource(ProjectAutomation config, string projectName)
    {
        if (string.IsNullOrWhiteSpace(config.ReleaseFolder)) return true;
        if (SamePath(config.ReleaseFolder, SuggestReleaseDirectory(config.SourceFolder, projectName))) return true;

        // Older versions generated Github_Releases/<project> even when the source was elsewhere.
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(config.ReleaseFolder));
        return IsNamed(parent == null ? "" : Path.GetFileName(parent), "Github_Releases") &&
               IsNamed(Path.GetFileName(Path.TrimEndingDirectorySeparator(config.ReleaseFolder)), Rules.SafeSegment(projectName));
    }

    private static ProjectAutomation Relocate(ProjectAutomation config, string source, string release, bool follow)
    {
        var moved = !SamePath(config.SourceFolder, source) || !SamePath(config.ReleaseFolder, release);
        return config with
        {
            SourceFolder = source,
            ReleaseFolder = release,
            FollowSourceRelease = follow,
            VersionFile = moved ? RelocateFile(config.VersionFile, config, source, release) : config.VersionFile,
            NotesFile = moved ? RelocateFile(config.NotesFile, config, source, release) : config.NotesFile
        };
    }

    private static string RelocateFile(string value, ProjectAutomation old, string source, string release)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var relative = !Path.IsPathRooted(value);
        var previous = relative && Path.IsPathFullyQualified(old.SourceFolder)
            ? AutomationRules.ResolveFile(old.SourceFolder, value) : value;

        if (RelativeChild(old.ReleaseFolder, previous) is string releaseRelative)
        {
            if (release.Length == 0) return "";
            var target = Path.Combine(release, releaseRelative);
            return File.Exists(target) ? SamePath(old.ReleaseFolder, release) && !relative ? value : target : "";
        }
        if (RelativeChild(old.SourceFolder, previous) is string sourceRelative)
            return File.Exists(Path.Combine(source, sourceRelative)) ? sourceRelative : "";
        if (relative)
            return Path.IsPathFullyQualified(source) && File.Exists(AutomationRules.ResolveFile(source, value)) ? value : "";
        return File.Exists(previous) ? value : "";
    }

    private static string? RelativeChild(string root, string path)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path)) return null;
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || Path.IsPathRooted(relative) || relative == ".." ||
               relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? null : relative;
    }

    public static bool SamePath(string left, string right)
    {
        left=Path.TrimEndingDirectorySeparator(left);
        right=Path.TrimEndingDirectorySeparator(right);
        if (IsNamed(left,right)) return true;
        // Git for Windows returns long names even when the picker supplied an 8.3 path.
        return (left.Contains('~') || right.Contains('~')) && IsNamed(ExpandShortPath(left),ExpandShortPath(right));
    }

    public static string ExpandShortPath(string path)
    {
        if (!OperatingSystem.IsWindows() || !path.Contains('~') || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl)) return path;
        // A parent can be traversable without granting enumeration of its descendants.
        // Only ask Windows to expand the prefix that actually uses a short name.
        var end=path.IndexOfAny(['\\','/'],path.LastIndexOf('~'));
        var prefix=end<0 ? path : path[..end];
        var size=GetLongPathName(prefix,null,0);
        if (size is 0 or > 32768) return path;
        var buffer=new System.Text.StringBuilder((int)size);
        var length=GetLongPathName(prefix,buffer,size);
        return length>0 && length<size ? buffer.ToString()+path[prefix.Length..] : path;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="GetLongPathNameW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling=true)]
    private static extern uint GetLongPathName(string path, System.Text.StringBuilder? buffer, uint length);

    private static bool IsNamed(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
