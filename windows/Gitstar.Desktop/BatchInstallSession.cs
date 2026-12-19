using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using static Gitstar.Desktop.BatchInstallProtocol;

namespace Gitstar.Desktop;

internal sealed record BatchInstallTarget(string PendingId, DownloadedPackage Package, string Engine, bool DesktopShortcut = true);

// One short-lived session per confirmation. A denial, broken pipe or timeout is final for this batch.
internal sealed class BatchInstallSession : IAsyncDisposable
{
    private readonly BatchInstallTarget[] targets;
    private readonly Func<ProcessStartInfo, Process?> launch;
    private readonly HashSet<int> started = [];
    private NamedPipeServerStream? pipe;
    private Process? worker;
    private string? unavailable;
    private bool staged;
    private bool disposed;

    internal BatchInstallSession(IEnumerable<BatchInstallTarget> approved, Func<ProcessStartInfo, Process?>? start = null)
    {
        targets = approved.ToArray();
        launch = start ?? Process.Start;
    }

    private static NamedPipeServerStream CreatePipe(Guid id)
    {
        using var user = WindowsIdentity.GetCurrent();
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(true, false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536, access);
    }

    private async Task Connect(CancellationToken ct)
    {
        if (pipe != null) return;
        var id = Guid.NewGuid();
        var files = targets.Select(item => BatchInstallFile.From(item.Package, item.Engine) with { DesktopShortcut = item.DesktopShortcut }).ToArray();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(files);
        var hash = Digest(manifest);
        Parse(manifest, hash);
        pipe = CreatePipe(id);
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("找不到 Gitstar 程序。"))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory
        };
        start.ArgumentList.Add(Command);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(id.ToString("N"));
        start.ArgumentList.Add(hash);
        ct.ThrowIfCancellationRequested();
        // ShellExecute waits for Windows consent. Keep the UI responsive while the prompt is open.
        worker = await Task.Run(() => launch(start), ct) ?? throw new IOException("无法启动本批安装进程。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var connected = pipe.WaitForConnectionAsync(deadline.Token);
        if (await Task.WhenAny(connected, worker.WaitForExitAsync(deadline.Token)) != connected)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("本批安装进程未能连接。");
        }
        await connected;
        VerifyPeer(pipe, worker.Id);
        await Send(pipe, manifest, deadline.Token);
        await ExpectSuccess(deadline.Token);
    }

    internal async Task<Lease> Stage(string pendingId, DownloadedPackage package, string engine, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();
        if (unavailable != null) throw new IOException(unavailable);
        var index = Array.FindIndex(targets, target => target.PendingId == pendingId);
        if (staged || index < 0 || targets[index].Package != package || targets[index].Engine != engine || !started.Add(index))
            throw new IOException("安装包已变化、重复或不在本次授权清单中。");
        await using var input = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (!PackageFiles.ExpectedPath(package) || input.Length != package.Size)
            throw new IOException("安装包位置或大小已变化。");
        try
        {
            await Connect(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            await pipe!.WriteAsync(BitConverter.GetBytes(index), deadline.Token);
            await input.CopyToAsync(pipe, 131072, deadline.Token);
            await ExpectSuccess(deadline.Token);
            staged = true;
            return new Lease(this);
        }
        catch (Exception error)
        {
            Abort(error, ct);
            throw;
        }
    }

    private async Task ExpectSuccess(CancellationToken ct)
    {
        var response = await Receive(pipe!, 8192, ct);
        if (response.Length != 0) throw new InstallerError(Encoding.UTF8.GetString(response));
    }

    private sealed class InstallerError(string message) : IOException(message);

    private void Abort(Exception error, CancellationToken ct)
    {
        unavailable = error switch
        {
            Win32Exception {NativeErrorCode:1223} => "已取消本批管理员授权，安装包保留在下载待处理。",
            OperationCanceledException => "本批管理员安装已停止或超时，请检查安装状态。",
            _ => "本批管理员安装进程不可用，请在下载待处理中重试。" + error.Message
        };
        pipe?.Dispose();
        ct.ThrowIfCancellationRequested();
        throw new IOException(unavailable, error);
    }

    private async Task Complete(bool install, CancellationToken ct)
    {
        staged = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(install ? TimeSpan.FromMinutes(31) : TimeSpan.FromSeconds(5));
        try
        {
            await pipe!.WriteAsync(BitConverter.GetBytes(install ? 1 : 0), deadline.Token);
            await ExpectSuccess(deadline.Token);
        }
        catch (InstallerError) { throw; } // The worker completed this item and can accept the next.
        catch (Exception error) { Abort(error, ct); }
    }

    internal sealed class Lease(BatchInstallSession session) : IAsyncDisposable
    {
        private bool done;
        internal Task Run(CancellationToken ct)
        {
            if (done) throw new InvalidOperationException("本次安装已经处理。");
            done = true;
            return session.Complete(true, ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (done) return;
            done = true;
            // Closing the target or revalidating the binding failed. Discard the staged copy.
            try { await session.Complete(false, CancellationToken.None); }
            catch (IOException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        pipe?.Dispose();
        if (worker == null) return;
        using (worker)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await worker.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException) { } // Never terminate a running system installer.
        }
    }
}
