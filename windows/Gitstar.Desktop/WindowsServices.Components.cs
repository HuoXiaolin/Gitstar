namespace Gitstar.Desktop;

public static partial class WindowsServices
{
    // Some suites register only their uninstaller. A product-specific directory and
    // matching component folder/EXE names give us exact launch paths without guessing a main app.
    internal static InstalledApp DetectRegisteredComponents(InstalledApp app, string uninstall, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(uninstall) || uninstall.StartsWith(@"\\")
            || !Path.GetFileName(uninstall).StartsWith("unins", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(uninstall) || InstalledVersion.NormalizeVersion(app.RegisteredVersion).Length == 0) return app;
        var root = Path.GetDirectoryName(Path.GetFullPath(uninstall));
        if (root == null || IdentityName(Path.GetFileName(root)) != IdentityName(app.Name)
            || IdentityName(app.Name).Length < 3 || Directory.GetParent(root)?.Parent == null
            || (app.Location.Length > 0 && !Path.TrimEndingDirectorySeparator(app.Location.Trim('"')).Equals(root, StringComparison.OrdinalIgnoreCase)))
            return app;
        try
        {
            if (!IsLocalProgramFile(root) || !IsLocalProgramFile(uninstall)) return app;
            var entries = new List<string>();
            foreach (var folder in Directory.EnumerateDirectories(root).Take(64).Prepend(root))
            {
                ct.ThrowIfCancellationRequested();
                if (!IsLocalProgramFile(folder)) continue;
                var component = IdentityName(Path.GetFileName(folder));
                if (component.Length < 3 || component is "bin" or "tools" or "resources" or "runtime" or "service" or "worker") continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.exe").Take(48))
                {
                    if (!IsLocalProgramFile(file) || PortableHelper(file)
                        || IdentityName(Path.GetFileNameWithoutExtension(file)) != component) continue;
                    entries.Add(file);
                }
            }
            if (entries.Count == 0) return app;
            entries.Sort(StringComparer.OrdinalIgnoreCase);
            return app with
            {
                Location = root, ComponentPaths = entries.ToArray(),
                VersionSource = "安装登记版本（已核对组件路径）",
                VersionDetails = string.Join("\n", entries)
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return app; }
    }

    private static bool IsLocalProgramFile(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal static HashSet<string> UpdatePrograms(InstalledApp app, string primary)
        => new(primary.Length > 0 ? [primary] : app.ComponentPaths, StringComparer.OrdinalIgnoreCase);

    // Close helper processes only at verified sibling paths, but never restart a helper directly.
    internal static HashSet<string> UpdateProcessPaths(InstalledApp app, HashSet<string> entries)
    {
        var paths = new HashSet<string>(entries, StringComparer.OrdinalIgnoreCase);
        foreach (var program in app.ComponentPaths.Where(entries.Contains))
        {
            var folder = Path.GetDirectoryName(program)!;
            if (!Directory.Exists(folder) || !IsLocalProgramFile(folder)) continue;
            var name = Path.GetFileNameWithoutExtension(program);
            var prefix = name.Split('-', '_')[0];
            if (prefix.Length < 3) continue;
            foreach (var helper in Directory.EnumerateFiles(folder, "*.exe").Take(48))
            {
                var stem = Path.GetFileNameWithoutExtension(helper);
                if ((stem.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) || stem.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))
                    && (stem.EndsWith("-worker", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("_worker", StringComparison.OrdinalIgnoreCase))
                    && IsLocalProgramFile(helper)) paths.Add(helper);
            }
        }
        return paths;
    }
}
