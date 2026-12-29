using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed class ProjectAccessFixture(ManagedProject project) : HttpMessageHandler
    {
        public bool Write { get; set; }
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if (request.Method!=HttpMethod.Get || request.RequestUri!.AbsolutePath!="/repos/"+project.FullName)
                throw new IOException("项目检查不允许修改仓库。");
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                Content=new StringContent(JsonSerializer.Serialize(new {
                    full_name=project.FullName,@private=false,default_branch="main",id=45,
                    permissions=new {push=Write,admin=false}
                }))
            });
        }
    }

    private async Task ProjectHealthSmoke(ManagedProject project,string path)
    {
        var source=Path.Combine(store.Root,"source",project.Name);
        var release=Directory.CreateDirectory(Path.Combine(store.Root,"release",project.Name)).FullName;
        var git=new GitWorkspace("");
        await git.Initialize(source,project.FullName,"main",CancellationToken.None);
        File.WriteAllText(Path.Combine(source,"version.txt"),AppInfo.Version);
        File.WriteAllText(Path.Combine(release,"app.zip"),"fixture");
        projectWorkspaces=[new(project.FullName,source,"main")];
        var config=projectAutomation[project.FullName]=new(project.FullName,source,release,"version.txt","main");
        api.Dispose();
        var fixture=new ProjectAccessFixture(project);
        api=new GitHubClient(settings,fixture){Token="offline-fixture"};
        if(!await CheckPublishWorkspace(project,config,CancellationToken.None)) throw new IOException("有效源码与发行目录未通过检查。");
        var blocked=false;
        try { await CheckPublishWorkspace(project,config with{Branch="other"},CancellationToken.None); }
        catch(IOException e){ blocked=e.Message.Contains("当前分支"); }
        if(!blocked)throw new IOException("错误发布分支未被阻止。");
        var saved=new[]{"GIT_TEST_ASSUME_DIFFERENT_OWNER","GIT_CONFIG_NOSYSTEM","GIT_CONFIG_GLOBAL"}
            .ToDictionary(name=>name,Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM","1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL",Path.Combine(store.Root,"fixture.gitconfig"));
            Environment.SetEnvironmentVariable("GIT_TEST_ASSUME_DIFFERENT_OWNER","1");
            ProjectHealthDialog(project,path);
            if(fixture.Calls!=1 || myProjects.Single(p=>p.FullName==project.FullName).CanPush)
                throw new IOException("项目检查未读取新的只读权限。");
        }
        finally { foreach (var item in saved) Environment.SetEnvironmentVariable(item.Key,item.Value); }
        foreach(var tab in ProjectTabs.Children.OfType<Button>())
        {
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(tab.Tag?.ToString()!="current" || !ProjectDetails.Children.OfType<Border>().Any(b=>b.Visibility==Visibility.Visible))
                throw new IOException("项目页签切换失败。");
        }
        UnlinkProjectSource(project);
        var current=SuggestedAutomation(project);
        if(Workspace(project)!=null || current.IncludeInBatch || current.SourceFolder!="" || !File.Exists(Path.Combine(source,"version.txt")))
            throw new IOException("解除关联未清除自动发布来源，或改动了原文件。");
        File.WriteAllText(Path.ChangeExtension(path,".health.json"),JsonSerializer.Serialize(new{
            ReadOnlyRefresh=true,BranchMismatchBlocked=true,OwnershipDetected=true,Tabs=4,UnlinkStopsBatch=true
        }));
    }
}
