using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;

namespace Gitstar.Desktop;

// Called after the package hash and Windows architecture checks, before closing any program.
internal sealed record SilentInstaller(string Engine, ProcessStartInfo Start)
{
    internal static SilentInstaller Prepare(string file, bool desktopShortcut = true)
    {
        file = Path.GetFullPath(file);
        if (file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            return Plan("MSI", Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/i", file, "/quiet", "/norestart");

        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = File.OpenRead(file);
            using var image = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = image.PEHeaders;
            if (headers.PEHeader == null || headers.SectionHeaders.IsEmpty) throw new IOException("无效的 Windows 安装程序。");
            var overlay = headers.SectionHeaders.Max(section => (long)section.PointerToRawData + section.SizeOfRawData);
            if (overlay > 0 && overlay <= stream.Length - 28)
            {
                Span<byte> header = stackalloc byte[28];
                stream.Position = overlay;
                stream.ReadExactly(header);
                // NSIS firstheader. Reject uninstallers, arbitrary strings inside another EXE and truncated payloads.
                var length = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
                if ((BinaryPrimitives.ReadUInt32LittleEndian(header) & 1) == 0
                    && BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == 0xDEADBEEF
                    && header[8..20].SequenceEqual("NullsoftInst"u8)
                    && BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) > 0
                    && length >= 28 && length <= stream.Length - overlay)
                    return Plan("NSIS", file, "/S");

                // Inno's loader table and version string are in the PE stub, ahead of the compressed data.
                if (header.StartsWith("zlb\x1a"u8))
                {
                    stream.Position = 0;
                    var stub = new byte[(int)Math.Min(overlay, 4 * 1024 * 1024)];
                    stream.ReadExactly(stub);
                    ReadOnlySpan<byte> loader = [0x72,0x44,0x6c,0x50,0x74,0x53,0xcd,0xe6,0xd7,0x7b,0x0b,0x2a];
                    if (stub.AsSpan().IndexOf(loader) >= 0 && stub.AsSpan().IndexOf("Inno Setup Setup Data ("u8) >= 0)
                    {
                        var plan = Plan("Inno Setup", file, "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                            "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS");
                        if (!desktopShortcut) plan.Start.ArgumentList.Add("/MERGETASKS=!desktopicon");
                        return plan;
                    }
                }
            }
        }
        throw new IOException("未识别出支持静默安装的格式。原软件未关闭，安装包已保留，可手动安装。");
    }

    private static SilentInstaller Plan(string engine, string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return new(engine, start);
    }

    internal async Task Run(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(Start) ?? throw new IOException("无法跟踪后台安装进程，请核对安装状态。");
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(30), ct);
        if (process.ExitCode == 0) return;
        throw new IOException(Engine == "MSI" && process.ExitCode is 3010 or 1641
            ? "安装程序要求重启电脑，重启后请重新核对版本。"
            : $"{Engine} 静默安装未完成（退出码 {process.ExitCode}），请在下载待处理中核对。");
    }
}
