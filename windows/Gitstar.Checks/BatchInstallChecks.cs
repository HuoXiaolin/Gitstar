using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using Gitstar.Core;
using Gitstar.Desktop;

internal static class BatchInstallChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        var machine = new InstalledApp("LocalMachine/Registry64/Editor", "Editor", "1", "");
        var user = machine with {Id="CurrentUser/Registry64/Editor"};
        check(BatchInstallScope.MachineRegistration(machine)
            && !BatchInstallScope.MachineRegistration(user)
            && !BatchInstallScope.MachineRegistration(machine with {Portable=true}), "only machine registrations need shared system access by default");
        static byte[] Manifest(string level) => Encoding.UTF8.GetBytes($"<assembly><requestedExecutionLevel level='{level}'/></assembly>");
        check(BatchInstallScope.RequiresAdministrator(Manifest("requireAdministrator"), false)
            && !BatchInstallScope.RequiresAdministrator(Manifest("asInvoker"), true), "explicit manifest distinguishes system and user packages");
        check(BatchInstallScope.RequiresAdministrator(Manifest("highestAvailable"), true)
            && !BatchInstallScope.RequiresAdministrator(Manifest("highestAvailable"), false), "highest available only asks for elevation with split tokens");
        check(!BatchInstallScope.RequiresAdministrator("<bad>"u8.ToArray(), true), "malformed manifest is not an elevation request");

        var root = Directory.CreateTempSubdirectory("Gitstar-batch-check-");
        try
        {
            var bytes = MainWindow.SilentPackageFixture();
            var hash = BatchInstallProtocol.Digest(bytes);
            var file = new BatchInstallFile("Update-x64.exe", bytes.Length, hash, "NSIS");
            var serialized = JsonSerializer.SerializeToUtf8Bytes(new[]{file});
            var digest = BatchInstallProtocol.Digest(serialized);
            check(BatchInstallProtocol.Parse(serialized, digest).Single() == file, "batch consent binds the immutable list of installers");
            serialized[2] ^= 1;
            var refused=false;
            try { BatchInstallProtocol.Parse(serialized,digest); } catch(IOException) { refused=true; }
            check(refused, "changed manifest after consent rejected");
            check(!(file with {Name=@"..\Update.exe"}).Valid() && !(file with {Name="file.exe:alt.exe"}).Valid()
                && !(file with {Engine="MSI"}).Valid() && !(file with {Engine="cmd"}).Valid()
                && !(file with {Size=-1}).Valid(), "installer transfer rejects paths, streams, custom commands and malformed sizes");
            var path = Path.Combine(root.FullName, file.Name);
            var ct = CancellationToken.None;
            var plan = await BatchInstallWorker.ReceiveInstaller(new MemoryStream(bytes), file, root.FullName, ct);
            check(plan.Start.FileName == path && plan.Start.ArgumentList.SequenceEqual(["/S"])
                && plan.Start.WorkingDirectory == root.FullName, "worker reconstructs fixed silent parameters and uses private working directory");
            async Task<bool> Reject(BatchInstallFile entry, byte[] payload)
            {
                try { await BatchInstallWorker.ReceiveInstaller(new MemoryStream(payload),entry,root.FullName,ct); return false; }
                catch (IOException) { return true; }
            }
            check(await Reject(file with {Name="bad.exe",Sha256=new string('0',64)}, bytes), "worker independently rejects changed installer contents");
            check(await Reject(file with {Name="short.exe"}, bytes[..^1]), "worker does not accept incomplete transfers");
            check(await Reject(file with {Name="engine.exe",Engine="Inno Setup"}, bytes), "worker enforces approved installer type");
            check(await Reject(file, bytes), "worker cannot overwrite an existing destination");
            var package = new DownloadedPackage("example/app",1,"v1",false,DateTimeOffset.UtcNow,file.Name,path,root.FullName,file.Size,hash,"windows");
            var requests = 0;
            await using var session = new BatchInstallSession([new("a",package,"NSIS"),new("b",package,"NSIS")], start =>
            {
                if (start.FileName != Environment.ProcessPath || !start.UseShellExecute || start.Verb!="runas"
                    || start.ArgumentList.Count!=4 || start.ArgumentList[0]!=BatchInstallProtocol.Command)
                    throw new Exception("Incorrect batch executable or launch options");
                requests++;
                throw new Win32Exception(1223);
            });
            async Task<string> Deny(string id, DownloadedPackage value, CancellationToken cancellation=default)
            {
                try { await using var lease = await session.Stage(id,value,"NSIS",cancellation); return ""; }
                catch(IOException e) { return e.Message; }
                catch(OperationCanceledException) { return "canceled"; }
            }
            check(await Deny("a",package,new CancellationToken(true))=="canceled" && requests==0, "a canceled batch never asks for consent");
            check((await Deny("wrong",package)).Length>0 && (await Deny("a",package with {Sha256=digest})).Length>0
                && requests==0, "unselected or changed items cannot enter the elevated session");
            var one=await Deny("a",package);
            var two=await Deny("b",package);
            check(one.Contains("取消本批管理员授权") && two==one && requests==1, "declining once skips remaining system updates without asking again");
            check(await BatchInstallWorker.Run([BatchInstallProtocol.Command,"0","bad","bad"])!=0, "orphan batch helper exits without launching UI or installations");
        }
        finally { root.Delete(true); }
    }
}
