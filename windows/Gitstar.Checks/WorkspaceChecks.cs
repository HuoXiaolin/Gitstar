using System.IO;
using Gitstar.Core;
using Gitstar.Desktop;

static class WorkspaceChecks
{
    public static async Task Run(Action<bool,string> check,string root)
    {
        var ct=CancellationToken.None;
        var missingGit=new GitWorkspace("",()=>null);
        var newSource=Path.Combine(root,"new-pc","selected-root");
        var noGit=false;try{await missingGit.CheckVersion(ct);}catch(GitUnavailableException){noGit=true;}
        check(noGit&&GitInstallation.DownloadPage=="https://git-scm.com/install/windows","missing Git maps to the official current Windows Git download");
        noGit=false;try{await missingGit.Initialize(newSource,"owner/new-project","main",ct);}catch(GitUnavailableException){noGit=true;}
        check(noGit&&!Directory.Exists(newSource),"missing Git leaves planned source folder untouched and can be retried");

        var git=new GitWorkspace("");var repository=Path.Combine(root,"repair-origin");Directory.CreateDirectory(repository);await git.Initialize(repository,"upstream/original","main",CancellationToken.None);
        check(Path.IsPathFullyQualified(git.CreateStartInfo(repository,"--version").FileName)&&
            (await git.CheckVersion(ct)).StartsWith("git version ",StringComparison.OrdinalIgnoreCase),"Git commands start the detected absolute executable and report a usable version");
        var portable=Path.Combine(root,"Portable Git");var cmd=Directory.CreateDirectory(Path.Combine(portable,"cmd")).FullName;var portableGit=Path.Combine(cmd,"git.exe");
        File.WriteAllText(portableGit,"invalid fixture executable");
        check(GitInstallation.FindOnPath("relative"+Path.PathSeparator+"\""+cmd+"\"")==portableGit&&
            GitInstallation.FindInInstallations([portable])==portableGit,"Git discovery accepts quoted paths and install roots outside PATH");
        var invalidGit=false;try{await new GitWorkspace("",()=>portableGit).CheckVersion(ct);}catch(GitUnavailableException){invalidGit=true;}
        check(invalidGit,"a file named git.exe that cannot start is reported as an unusable installation");

        var planned=await git.Diagnose(newSource,ct,allowMissing:true);
        check(!planned.HasRepository&&!Directory.Exists(planned.Folder),"diagnosis accepts a new absolute source folder with a missing parent without creating it");
        await git.Initialize(newSource,"owner/new-project","main",ct);
        var created=await git.Inspect(newSource,ct);
        check(created.Folder==newSource&&created.Branch=="main"&&created.Remote=="https://github.com/owner/new-project.git","creating the missing source tree initializes the chosen target with its branch and origin");
        var pendingChild=Path.Combine(repository,"missing","inner-root");
        check((await git.Diagnose(pendingChild,ct,allowMissing:true)).Root==repository,"uncreated folder inside a Git repository is diagnosed against the existing Git root");
        var nestedRejected=false;try{await git.Initialize(pendingChild,"owner/new-project","main",ct);}catch(IOException){nestedRejected=true;}
        check(nestedRejected&&!Directory.Exists(pendingChild),"new folder nested inside an existing repository is left untouched");

        var source=Path.Combine(repository,"nested-source");Directory.CreateDirectory(source);await File.WriteAllTextAsync(Path.Combine(source,"中文源码.cs"),"// source kept intact");Directory.CreateDirectory(Path.Combine(source,"bin"));await File.WriteAllTextAsync(Path.Combine(source,"bin","generated.dll"),"fixture");
        var nested=await git.Diagnose(source,CancellationToken.None);var own=await git.Diagnose(repository,CancellationToken.None);
        check(nested.HasRepository&&!nested.IsRoot&&nested.Root.Equals(repository,StringComparison.OrdinalIgnoreCase)&&nested.Remote=="https://github.com/upstream/original.git","directory diagnosis identifies parent repository root and origin");
        check(own.IsRoot,"existing repository root is recognized without reinitializing history");
        var plain=Path.Combine(root,"plain-source");Directory.CreateDirectory(plain);check(!(await git.Diagnose(plain,CancellationToken.None)).HasRepository,"ordinary source directory can be initialized independently");
        await git.Run(repository,CancellationToken.None,"remote","add","upstream","https://github.com/someone/other.git");await git.Run(repository,CancellationToken.None,"remote","set-url","--add","--push","origin","https://github.com/upstream/original.git");
        var backup=await git.RepairOrigin(repository,"owner/fork",own.Remote,true,CancellationToken.None);
        check(backup=="upstream-2"&&await git.Run(repository,CancellationToken.None,"remote","get-url",backup)==own.Remote,"origin repair preserves original address without overwriting existing upstream");
        check(await git.Run(repository,CancellationToken.None,"remote","get-url","origin")=="https://github.com/owner/fork.git"&&await git.Run(repository,CancellationToken.None,"remote","get-url","--push","origin")=="https://github.com/owner/fork.git","origin repair directs both fetch and push to selected project");
        var rejected=false;try{await git.RepairOrigin(repository,"owner/another",own.Remote,false,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected,"stale remote diagnosis cannot overwrite a newer origin setting");
        var destination=Path.Combine(root,"independent-source");var copied=await SourceRootCopy.CopyAndInitialize(source,destination,"owner/fork","main",true,null,CancellationToken.None);
        check(copied.Folder.Equals(destination,StringComparison.OrdinalIgnoreCase)&&copied.Remote=="https://github.com/owner/fork.git"&&File.ReadAllText(Path.Combine(destination,"中文源码.cs"))=="// source kept intact","nested source can be copied into an independent new Git root");
        check(!Directory.Exists(Path.Combine(destination,"bin"))&&File.Exists(Path.Combine(source,"bin","generated.dll"))&&File.Exists(Path.Combine(repository,".git","config")),"generated files excluded while original source and Git metadata remain intact");
        var occupied=Path.Combine(root,"occupied-root");Directory.CreateDirectory(occupied);File.WriteAllText(Path.Combine(occupied,"keep.txt"),"keep");rejected=false;try{await SourceRootCopy.CopyAndInitialize(source,occupied,"owner/fork","main",true,null,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected&&File.ReadAllText(Path.Combine(occupied,"keep.txt"))=="keep","copy refuses to overwrite an occupied destination");
        rejected=false;try{await SourceRootCopy.CopyAndInitialize(source,Path.Combine(repository,"another-root"),"owner/fork","main",true,null,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected&&!Directory.Exists(Path.Combine(repository,"another-root")),"new root inside another Git repository is rejected before copying");
        rejected=false;try{await SourceRootCopy.CopyAndInitialize(source,Path.Combine(source,"child"),"owner/fork","main",true,null,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected,"source and destination cannot overlap");
        var cancelled=Path.Combine(root,"cancelled-copy");using(var cancel=new CancellationTokenSource()){rejected=false;try{await SourceRootCopy.CopyAndInitialize(source,cancelled,"owner/fork","main",true,_=>cancel.Cancel(),cancel.Token);}catch(OperationCanceledException){rejected=true;}}
        check(rejected&&!Directory.Exists(cancelled)&&!Directory.GetDirectories(root,".gitstar-copy-*").Any(),"cancelled copy removes owned staging directory without replacing destination");
        var remote=Path.Combine(root,"local-remote-history");Directory.CreateDirectory(remote);await git.Initialize(remote,"owner/fork","main",CancellationToken.None);await git.Run(remote,CancellationToken.None,"config","user.name","Fixture");await git.Run(remote,CancellationToken.None,"config","user.email","fixture@example.invalid");File.WriteAllText(Path.Combine(remote,"中文源码.cs"),"old");File.WriteAllText(Path.Combine(remote,"keep-remote.txt"),"remote extra");await git.Run(remote,CancellationToken.None,"add",".");await git.Run(remote,CancellationToken.None,"commit","-m","remote baseline");var oldCommit=(await git.Inspect(remote,CancellationToken.None)).Commit;
        var preserved=await SourceRootCopy.CopyAndInitialize(source,Path.Combine(root,"preserved-history"),"owner/fork","main",true,null,CancellationToken.None,async(stage,ct)=>{await git.Run(root,ct,"clone","--",remote,stage);await git.Run(stage,ct,"remote","set-url","origin","https://github.com/owner/fork.git");});
        check(preserved.Commit==oldCommit&&File.ReadAllText(Path.Combine(preserved.Folder,"中文源码.cs"))=="// source kept intact"&&File.ReadAllText(Path.Combine(preserved.Folder,"keep-remote.txt"))=="remote extra","new root can preserve remote history while overlaying selected source files");
        var allFiles=await SourceRootCopy.CopyAndInitialize(source,Path.Combine(root,"all-source-files"),"owner/fork","main",false,null,CancellationToken.None);check(File.Exists(Path.Combine(allFiles.Folder,"bin","generated.dll")),"generated-folder exclusions can be disabled explicitly");
        await CheckOwnershipRepair(check,root);
    }

    private static async Task CheckOwnershipRepair(Action<bool,string> check,string root)
    {
        var fixture=Directory.CreateDirectory(Path.Combine(root,"git-ownership")).FullName;
        var repository=Path.Combine(fixture,"源码 Project's files");
        var separate=Path.Combine(fixture,"unrelated");
        var previousTrust=Path.Combine(fixture,"already-trusted").Replace('\\','/');
        var globalConfig=Path.Combine(fixture,"git-config");
        string[] variables=["GIT_CONFIG_GLOBAL","GIT_CONFIG_NOSYSTEM","GIT_TEST_ASSUME_DIFFERENT_OWNER"];
        var saved=variables.ToDictionary(name=>name,name=>Environment.GetEnvironmentVariable(name));
        try
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL",globalConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM","1");
            Environment.SetEnvironmentVariable("GIT_TEST_ASSUME_DIFFERENT_OWNER",null);
            var git=new GitWorkspace("");
            var ct=CancellationToken.None;
            await git.Initialize(repository,"owner/selected","main",ct);
            await git.Initialize(separate,"owner/other","main",ct);
            await git.Run(fixture,ct,"config","--global","--add","safe.directory",previousTrust);
            var repoConfig=Path.Combine(repository,".git","config");
            var originalRepositoryConfig=File.ReadAllBytes(repoConfig);
            var child=Directory.CreateDirectory(Path.Combine(repository,"src")).FullName;

            Environment.SetEnvironmentVariable("GIT_TEST_ASSUME_DIFFERENT_OWNER","1");
            async Task<GitOwnershipException?> OwnershipError(string folder)
            {
                try { await git.Diagnose(folder,ct);return null; }
                catch(GitOwnershipException error) { return error; }
            }
            var blocked=await OwnershipError(child);
            check(blocked?.RepositoryRoot==repository,"a real Git ownership rejection identifies the selected worktree root from a child path");
            if(blocked==null)throw new IOException("Git fixture did not report a repository ownership error.");
            var before=await git.Run(fixture,ct,"config","--global","--get-all","safe.directory");
            check(before==previousTrust,"detecting an ownership problem does not grant trust without approval");

            var unrelatedError="fatal: detected dubious ownership in repository at '"+separate.Replace('\\','/')+"'";
            var wildcardError="fatal: detected dubious ownership in repository at '"+fixture.Replace('\\','/')+"/*'";
            check(GitWorkspace.IdentifyOwnershipError(child,unrelatedError)==null&&
                GitWorkspace.IdentifyOwnershipError(child,wildcardError)==null&&
                GitWorkspace.IdentifyOwnershipError(child,"fatal: permission denied")==null,
                "unrelated paths, wildcard values and ordinary permission errors do not offer trust repair");

            await Task.WhenAll(git.TrustRepository(blocked,ct),git.TrustRepository(blocked,ct));
            var after=await git.Run(fixture,ct,"config","--global","--get-all","safe.directory");
            check(after.Split('\n').Select(value=>value.TrimEnd('\r')).SequenceEqual([previousTrust,repository.Replace('\\','/')]),
                "confirmed repair writes one exact user-level safe.directory value and preserves existing trust");
            var repaired=await git.Diagnose(child,ct);
            check(repaired.Root==repository&&repaired.Remote=="https://github.com/owner/selected.git"&&
                File.ReadAllBytes(repoConfig).SequenceEqual(originalRepositoryConfig),
                "retry reads the same project and leaves its repository configuration unchanged");
            check((await OwnershipError(separate))?.RepositoryRoot==separate,"another repository remains subject to Git ownership checks");
        }
        finally
        {
            foreach(var variable in saved)Environment.SetEnvironmentVariable(variable.Key,variable.Value);
        }
    }
}
