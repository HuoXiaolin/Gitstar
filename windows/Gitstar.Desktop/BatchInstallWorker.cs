using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using static Gitstar.Desktop.BatchInstallProtocol;

namespace Gitstar.Desktop;

internal static class BatchInstallWorker
{
    internal static async Task<int> Run(string[] args)
    {
        try
        {
            if (args is not [Command, var id, var key, var hash] || !int.TryParse(id, out var pid)
                || pid <= 0 || !Guid.TryParseExact(key, "N", out var nonce) || hash.Length != 64 || !hash.All(Uri.IsHexDigit)
                || !BatchInstallScope.IsAdministrator()) return 2;
            using var parent = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (parent.HasExited || parent.SessionId != self.SessionId || parent.Id == self.Id
                || !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 2;
            using var connection = new NamedPipeClientStream(".", PipeName(nonce), PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromHours(2));
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(20));
            await connection.ConnectAsync(handshake.Token);
            VerifyPeer(connection, parent.Id);
            if (parent.HasExited) return 2;
            var files = Parse(await Receive(connection, MaxManifest, handshake.Token), hash);
            // No service or saved credential. Parent exit, disconnect or an idle timeout ends this session.
            var watch = WatchParent(parent, lifetime);
            try
            {
                await Send(connection, [], handshake.Token);
                var used = new HashSet<int>();
                while (used.Count < files.Length)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    idle.CancelAfter(TimeSpan.FromMinutes(3));
                    var index = await Number(connection, idle.Token);
                    if (index < 0 || index >= files.Length || !used.Add(index)) return 2;
                    await InstallOne(connection, files[index], lifetime.Token);
                }
            }
            finally { lifetime.Cancel(); await watch; }
            return 0;
        }
        catch (EndOfStreamException) { return 0; }
        catch { return 1; } // This entry point must not enter the main UI, including on invalid input.
    }

    private static async Task WatchParent(Process parent, CancellationTokenSource lifetime)
    {
        try { await parent.WaitForExitAsync(lifetime.Token); lifetime.Cancel(); }
        catch (OperationCanceledException) { }
    }

    private static string CreatePrivateDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(root)) throw new IOException("无法确定临时安装位置。");
        var folder = new DirectoryInfo(Path.Combine(root, "Gitstar.Install-" + Guid.NewGuid().ToString("N")));
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] {WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid})
            access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.Create(access);
        return folder.FullName;
    }

    internal static async Task<SilentInstaller> ReceiveInstaller(Stream input, BatchInstallFile file, string folder, CancellationToken ct)
    {
        if (!file.Valid()) throw new IOException("无效的安装包。");
        var path = Path.Combine(folder, file.Name);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            var buffer = new byte[131072];
            for (long left = file.Size; left > 0;)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                if (count == 0) throw new EndOfStreamException();
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
                left -= count;
            }
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("安装包与授权清单不符。");
        var plan = SilentInstaller.Prepare(path, file.DesktopShortcut);
        if (plan.Engine != file.Engine || (plan.Engine == "MSI"
            ? !Rules.IsCompatibleMsiTemplate(WindowsServices.MsiPlatform(path), Environment.Is64BitOperatingSystem)
            : !InstallerCompatibility.InspectExe(path, Environment.Is64BitOperatingSystem).Compatible))
            throw new IOException("安装包格式或架构不符。");
        plan.Start.WorkingDirectory = folder;
        return plan;
    }

    private static async Task InstallOne(Stream connection, BatchInstallFile file, CancellationToken ct)
    {
        var folder = CreatePrivateDirectory();
        var path = Path.Combine(folder, file.Name);
        string message = "";
        try
        {
            using var prepare = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prepare.CancelAfter(TimeSpan.FromMinutes(5));
            var plan = await ReceiveInstaller(connection, file, folder, prepare.Token);
            await Send(connection, [], prepare.Token);
            var decision = await Number(connection, prepare.Token);
            if (decision == 1)
            {
                try { await plan.Run(ct); }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
                { message = ex.Message; }
            }
            else if (decision != 0) throw new IOException("无效的安装指令。");
        }
        finally
        {
            // Only delete the single staged package. Never recursively remove installer-created files.
            try { File.Delete(path); Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { message += " 临时安装目录尚未清理：" + folder; }
        }
        await Send(connection, Encoding.UTF8.GetBytes(message), ct);
    }
}
