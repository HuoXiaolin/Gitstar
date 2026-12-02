using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Gitstar.Core;
using Gitstar.Desktop;

static class SelfUpdateInstallChecks
{
    public static async Task Run(Action<bool,string> check,string scratch)
    {
        var root=Path.Combine(scratch,"self-update");Directory.CreateDirectory(root);
        var live=Path.Combine(scratch,"portable","Renamed Gitstar.exe");
        var installed=Path.Combine(scratch,"installation space","Gitstar.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(live)!);Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        var product=Path.Combine(AppContext.BaseDirectory,"Gitstar.exe");
        File.Copy(product,live);
        var payload=File.ReadAllBytes(product);
        var version=FileVersionInfo.GetVersionInfo(product).ProductVersion!;
        var hash=Convert.ToHexString(SHA256.HashData(payload));
        var portable=new Asset(41,"Gitstar.exe",payload.Length,"","sha256:"+hash);
        var setup=new Asset(42,"Gitstar-setup.exe",100,"",null);
        var release=new Release(1,AppInfo.Repository,"v"+version,"Gitstar","",false,DateTimeOffset.UtcNow,"",[setup,portable]);
        var location=SelfUpdateLocation.Choose(live,[installed],installed);
        check(location.DefaultMode==SelfUpdateMode.Portable&&location.Target(SelfUpdateMode.Portable)==live&&location.Target(SelfUpdateMode.Installer)==installed,"portable selection preserves the running filename and exposes the distinct installer destination");
        check(SelfUpdateLocation.Choose(installed,[live,installed],live).DefaultMode==SelfUpdateMode.Installer,"matching registered running copy defaults to installer");
        check(SelfUpdateLocation.Choose(live,[],installed).Installed==installed,"first installation resolves to the normal per-user program location");
        check(SelfUpdatePackage.Select(release,SelfUpdateMode.Portable)==portable&&SelfUpdatePackage.Select(release,SelfUpdateMode.Installer)==setup,"both canonical editions in an official stable release are selectable");
        check(SelfUpdatePackage.Select(release with{Assets=[setup]},SelfUpdateMode.Portable)==null&&SelfUpdatePackage.Select(release with{Assets=[portable,portable]},SelfUpdateMode.Portable)==null,"missing and ambiguous editions are excluded individually");
        check(SelfUpdatePackage.Select(release with{Prerelease=true},SelfUpdateMode.Portable)==null&&SelfUpdatePackage.Select(release with{Repository="example/Gitstar"},SelfUpdateMode.Installer)==null,"foreign and prerelease assets cannot become application updates");
        var manifest=Encoding.UTF8.GetBytes(hash+"  Gitstar.exe\r\n");
        var manifestAsset=new Asset(43,"SHA256SUMS.txt",manifest.Length,"",null);
        var requests=new List<long>();
        using var api=new GitHubClient(new(),new FakeHttp((request,ct)=>{
            var id=long.Parse(request.RequestUri!.Segments.Last());requests.Add(id);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(id==43?manifest:payload)});
        }));
        var progress=0L;
        Task<SelfUpdatePackage> Download(Release candidate,string current="0.1")=>SelfUpdatePackage.Download(api,candidate,SelfUpdateMode.Portable,current,root,(done,total)=>progress=done,()=>{},default);
        async Task<bool> Rejected(Func<Task> action){try{await action();return false;}catch(IOException){return true;}}
        check(await Rejected(()=>Download(release,version))&&requests.Count==0,"equal-version check does not retrieve or run a package");
        check(await Rejected(()=>Download(release with{Assets=[portable with{Digest=null}]}))&&requests.Count==0,"lacking a digest and release manifest prevents download");
        var fromManifest=await Download(release with{Assets=[portable with{Digest=null},manifestAsset]});
        var file=fromManifest.FileIn(root);
        check(progress==payload.Length&&requests.SequenceEqual(new long[]{43,41})&&SelfUpdateFiles.HashFile(file.Path)==hash,"release manifest fallback verifies bytes and reports actual download progress");
        var spec=await Download(release);
        check(spec==fromManifest&&requests.Count==2,"identical validated download is reused on retry");
        var personal=Path.Combine(file.Root,"keep.txt");File.WriteAllText(personal,"keep");
        // Change the old bytes, retaining a valid EXE and the expected file-version information.
        using(var old=new FileStream(live,FileMode.Append,FileAccess.Write)){old.WriteByte(12);}
        await SelfUpdateFiles.Apply(root,spec,location,default);
        check(SelfUpdateFiles.HashFile(live)==hash&&!File.Exists(file.Path)&&File.Exists(personal),"portable application replaces a renamed EXE and deletes only its downloaded package");
        check(SelfUpdateFiles.LastResult(root).Contains("更新包已删除")&&!File.Exists(Path.Combine(file.Root,"installed.json")),"successful application persists cleanup confirmation");
        spec=await Download(release);
        var receipt=new SelfUpdateCleanup(spec,live,live);
        SelfUpdateFiles.Write(Path.Combine(file.Root,"installed.json"),receipt);
        using(var hold=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read)){
            check(!await SelfUpdateFiles.CleanInstalled(root,receipt,default)&&File.Exists(file.Path),"temporarily locked download remains eligible for cleanup");
        }
        await SelfUpdateFiles.RetryCleanup(root,default);
        check(!File.Exists(file.Path)&&File.Exists(live)&&File.Exists(personal),"next startup cleans a released package and preserves the installed file");
        await Download(release);
        var attempt=Path.Combine(file.Root,"installing.json");
        SelfUpdateFiles.Write(attempt,receipt with{Target=installed});
        await SelfUpdateFiles.RetryCleanup(root,default);
        check(File.Exists(file.Path)&&File.Exists(attempt),"interrupted operation with no confirmed target retains the download");
        SelfUpdateFiles.Write(attempt,receipt);await SelfUpdateFiles.RetryCleanup(root,default);
        check(!File.Exists(file.Path)&&!File.Exists(attempt)&&File.Exists(live),"interrupted cleanup recovers only after confirming the exact installed portable EXE");
        check(await Rejected(()=>Download(release with{Assets=[portable with{Digest="sha256:"+new string('0',64)}]})),"bad SHA-256 cannot promote an update package");
        check(await Rejected(()=>Download(release with{Tag="v99.1.1"})),"branded executable with the wrong version cannot update the app");
        var source=Path.Combine(scratch,"SetupFixture.cs");var fakeSetup=Path.Combine(scratch,"setup-fixture.exe");
        File.WriteAllText(source,"using System.Reflection; [assembly:AssemblyProduct(\"Gitstar\")] [assembly:AssemblyTitle(\"Gitstar Setup\")] [assembly:AssemblyInformationalVersion(\""+version+"\")] class Fixture { static void Main(){} }");
        var csc=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"Microsoft.NET","Framework64","v4.0.30319","csc.exe");
        var compile=new ProcessStartInfo(csc){UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in new[]{"/nologo","/target:winexe","/platform:x64","/out:"+fakeSetup,source})compile.ArgumentList.Add(arg);
        using(var compiler=Process.Start(compile)!){await compiler.WaitForExitAsync();if(compiler.ExitCode!=0)throw new IOException("Could not create isolated setup fixture");}
        var setupSpec=new SelfUpdatePackage(SelfUpdateMode.Installer,"v"+version,new FileInfo(fakeSetup).Length,SelfUpdateFiles.HashFile(fakeSetup));
        var staged=setupSpec.FileIn(root);Directory.CreateDirectory(staged.Root);File.Copy(fakeSetup,staged.Path);
        check(await Rejected(()=>SelfUpdateFiles.Apply(root,setupSpec,location,default,_=>Task.FromResult(2)))&&File.Exists(staged.Path),"cancelled installer retains its verified download for retry");
        check(await Rejected(()=>SelfUpdateFiles.Apply(root,setupSpec,location,default,_=>Task.FromResult(0)))&&File.Exists(staged.Path),"successful installer exit alone cannot confirm installation or delete the package");
        await SelfUpdateFiles.Apply(root,setupSpec,location,default,start=>{
            check(start.FileName==staged.Path&&start.ArgumentList.Contains("/DIR="+Path.GetDirectoryName(installed))&&start.ArgumentList.Contains("/NORESTART"),"installer receives the selected directory as one argument and suppresses computer restart");
            File.Copy(product,installed);return Task.FromResult(0);
        });
        check(File.Exists(installed)&&File.Exists(live)&&!File.Exists(staged.Path),"installer validates the new program at its own path before removing its download");
        check(await Rejected(()=>{SelfUpdateFiles.CheckTarget(location,setupSpec with{Version="0.0.1"},root);return Task.CompletedTask;}),"switching editions cannot downgrade an existing newer installation");
    }
}
