using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Gitstar.Desktop;

// Only the selected files' names, sizes, hashes known installer engines and the shortcut flag cross the privilege boundary.
// The worker never accepts a command line, executable path, target directory or process to close.
internal sealed record BatchInstallFile(string Name, long Size, string Sha256, string Engine)
{
    public bool DesktopShortcut {get;init;} = true;
    internal static BatchInstallFile From(DownloadedPackage package, string engine) =>
        new(package.AssetName, package.Size, package.Sha256.ToUpperInvariant(), engine);

    internal bool Valid()
    {
        if (string.IsNullOrEmpty(Name) || Name.Length > 240 || Size <= 0 || Size > 8L * 1024 * 1024 * 1024
            || Sha256 is not {Length:64} || !Sha256.All(Uri.IsHexDigit)) return false;
        try { if (PackageRules.OriginalFileName(Name) != Name || Path.GetFileName(Name) != Name) return false; }
        catch (ArgumentException) { return false; }
        return Engine switch
        {
            "MSI" => Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase),
            "NSIS" or "Inno Setup" => Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }
}

internal static class BatchInstallProtocol
{
    internal const string Command = "--install-confirmed-batch";
    internal const int MaxManifest = 512 * 1024;
    internal static string PipeName(Guid id) => "Gitstar-Install-" + id.ToString("N");
    internal static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    internal static BatchInstallFile[] Parse(byte[] data, string digest)
    {
        if (data.Length > MaxManifest || Digest(data) != digest) throw new IOException("本批安装清单校验失败。");
        var files = JsonSerializer.Deserialize<BatchInstallFile[]>(data);
        if (files == null || files.Length is < 1 or > 512 || files.Any(file => file == null || !file.Valid()))
            throw new IOException("本批安装清单无效。");
        return files;
    }

    internal static async Task Send(Stream stream, byte[] data, CancellationToken ct)
    {
        await stream.WriteAsync(BitConverter.GetBytes(data.Length), ct);
        if (data.Length > 0) await stream.WriteAsync(data, ct);
    }

    internal static async Task<byte[]> Receive(Stream stream, int maximum, CancellationToken ct)
    {
        var length = await Number(stream, ct);
        if (length < 0 || length > maximum) throw new IOException("安装进程响应大小异常。");
        var data = new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(data, ct);
        return data;
    }

    internal static async Task<int> Number(Stream stream, CancellationToken ct)
    {
        var number = new byte[4];
        await stream.ReadExactlyAsync(number, ct);
        return BitConverter.ToInt32(number);
    }

    internal static void VerifyPeer(PipeStream stream, int expected)
    {
        uint actual;
        var valid = stream is NamedPipeClientStream
            ? GetNamedPipeServerProcessId(stream.SafePipeHandle, out actual)
            : GetNamedPipeClientProcessId(stream.SafePipeHandle, out actual);
        if (!valid || actual != expected) throw new IOException("无法核对本次更新进程的身份。");
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
