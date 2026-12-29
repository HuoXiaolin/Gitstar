using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private void ProjectHealthDialog(ManagedProject project, string? previewPath=null)
    {
        var form=new Form(this,"项目检查与修复",780,550);
        var account=ProjectsKey;
        var client=api;
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(scanLifetime.Token);
        var ct=lifetime.Token;
        form.Closed+=(_,_)=>ApplicationExit.Cancel(lifetime);
        form.Label(project.FullName+"   ·   "+settings.Account);
        GitOwnershipException? blocked=null;
        var running=false;
        var current=project;
        bool Valid()=>!ct.IsCancellationRequested && account==ProjectsKey && client==api;
        (TextBlock Status,Button Action) Row(string title,string label,Func<Task> work)
        {
            var grid=new Grid { Margin=new Thickness(0,0,0,14) };
            grid.ColumnDefinitions.Add(new());
            grid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var area=new StackPanel {Margin=new Thickness(0,0,12,0)};
            var heading=ProjectText(title,14);
            heading.FontWeight=FontWeights.SemiBold;
            heading.Margin=new Thickness(0,0,0,4);
            area.Children.Add(heading);
            var status=ProjectText("正在检查…",12,true);
            status.LineHeight=19;
            area.Children.Add(status);
            grid.Children.Add(area);
            var action=form.Action(label,async()=>{
                if (!Valid()) { form.Close();return; }
                await work();
            });
            form.Buttons.Children.Remove(action);
            action.Margin=new Thickness(0);
            action.MinWidth=112;
            action.VerticalAlignment=VerticalAlignment.Center;
            Grid.SetColumn(action,1);
            grid.Children.Add(action);
            form.Fields.Children.Add(grid);
            return (status,action);
        }

        var online=Row("GitHub 仓库权限","重新授权",()=>{
            if (busy || batchPublishing || automaticPublishing.Count>0 || refreshing || noticeChecking)
                throw new IOException("请在使用当前授权的任务结束后重新授权。");
            form.Close();AuthorizeGitHub();return Task.CompletedTask;
        });
        Func<Task> refreshAction=null!;
        Button retry=null!;
        (TextBlock Status,Button Action)[] checks=[];
        var tools=Row("Git for Windows","设置 Git",async()=>{
            if (GitSetupDialog(form,"检测 Git 安装，或选择本机已有的 git.exe。")) await refreshAction();
        });
        var source=Row("源码目录与仓库归属","关联源码",async()=>{
            if (blocked!=null)
            {
                if (GitOwnershipDialog(form,new GitWorkspace(""),blocked,ct)) await refreshAction();
                return;
            }
            LinkProjectDialog(current,form);
            if (Valid()) await refreshAction();
        });
        var release=Row("发行目录与版本","发布配置",async()=>{
            AutomationConfigDialog(current,owner:form);
            if (Valid()) await refreshAction();
        });
        var close=form.Action("关闭",()=>{form.Close();return Task.CompletedTask;});
        close.IsCancel=true;
        checks=new[]{online,tools,source,release};
        refreshAction=Refresh;
        retry=form.Action("重新检查",refreshAction,true);
        void Report(TextBlock row,string text,bool ok)
        {
            if (!Valid()) return;
            row.Text=text;
            row.SetResourceReference(TextBlock.ForegroundProperty,ok ? "Muted" : "DangerInk");
        }
        async Task CheckOnline()
        {
            try
            {
                var next=await client.Project(project.FullName,ct);
                if (!Valid()) return;
                GitHubClient.CheckProjectIdentity(project,next);
                current=next;
                var i=myProjects.FindIndex(p=>p.FullName.Equals(project.FullName,StringComparison.OrdinalIgnoreCase));
                if (i>=0)
                {
                    GitHubClient.CheckProjectIdentity(myProjects[i],next);
                    myProjects[i]=next;
                    SaveProjects();
                    RenderProjects();
                }
                var why=client.ProjectWriteBlocker(next);
                Report(online.Status,why.Length==0 ? next.Access+" · 可提交源码和发布版本。受保护分支仍按仓库规则处理。" : why,why.Length==0);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or OperationCanceledException)
            { Report(online.Status,ex.Message,false); }
        }
        async Task CheckLocal()
        {
            var git=new GitWorkspace("");
            try { Report(tools.Status,await git.CheckVersion(ct),true); }
            catch (IOException ex)
            {
                Report(tools.Status,ex.Message,false);
                Report(source.Status,"请先设置 Git，再检查源码目录。",false);
                return;
            }
            var path=Workspace(project)?.Folder ?? projectAutomation.GetValueOrDefault(project.FullName)?.SourceFolder;
            if (string.IsNullOrEmpty(path)) { Report(source.Status,"尚未关联，可选择已有仓库或本地源码。",false);return; }
            source.Action.Content="重新关联";
            try
            {
                var diagnosis=await git.Diagnose(path,ct);
                var matches=diagnosis.IsRoot && ProjectRules.MatchesRemote(diagnosis.Remote,project.FullName);
                var message=!diagnosis.IsRoot ? "请选择独立的 Git 仓库根目录。" : !matches ? "origin 与当前项目不一致，请核对后重新关联。" : "仓库路径与 origin 一致";
                if (matches)
                {
                    var branch=await git.Run(path,ct,"branch","--show-current");
                    var expected=projectAutomation.GetValueOrDefault(project.FullName)?.Branch;
                    matches=branch.Length>0 && (string.IsNullOrEmpty(expected) || branch==expected);
                    message=branch.Length==0 ? "当前处于分离 HEAD 状态，请先切换分支。" : matches ? message+" · "+branch : $"当前分支 {branch} 与发布分支 {expected} 不符，请检查发布配置。";
                }
                Report(source.Status,message+"\n"+path,matches);
            }
            catch (GitOwnershipException ex)
            {
                blocked=ex;
                source.Action.Content="修复 Git 权限";
                Report(source.Status,"仓库由其他 Windows 账号持有，请核对后决定是否信任。\n"+ex.RepositoryRoot,false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Report(source.Status,ex.Message,false); }
        }
        async Task CheckRelease()
        {
            try
            {
                var config=SuggestedAutomation(project);
                if (!Directory.Exists(config.ReleaseFolder))
                {
                    Report(release.Status,"请选择存放已构建安装包的目录。",false);
                    return;
                }
                var plan=await Task.Run(()=>AutomationRules.Plan(config),ct);
                Report(release.Status,$"{plan.Tag} · 已选 {plan.Assets.Length} 个附件\n{plan.ReleaseFolder}",true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { Report(release.Status,ex.Message,false); }
        }
        async Task Refresh()
        {
            if (running || !Valid()) return;
            running=true;
            retry.IsEnabled=false;
            blocked=null;
            source.Action.Content="关联源码";
            foreach (var item in checks) { item.Action.IsEnabled=false;Report(item.Status,"正在检查…",true); }
            form.Footnote("正在并行检查 GitHub 与本地目录…");
            try
            {
                await Task.WhenAll(CheckOnline(),CheckLocal(),CheckRelease());
                if (Valid()) form.Footnote("检查完成。仅在你确认后才会写入目录信任记录。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) {}
            catch (Exception ex) { if (Valid()) form.Footnote(ex.Message); }
            finally
            {
                running=false;
                retry.IsEnabled=Valid();
                foreach (var item in checks) item.Action.IsEnabled=Valid();
                if (automaticPublishing.ContainsKey(project.FullName)) release.Action.IsEnabled=source.Action.IsEnabled=false;
            }
        }
        Exception? previewError=null;
        form.ContentRendered+=async(_,_)=>{
            await refreshAction();
            if (previewPath==null) return;
            try
            {
                if (blocked==null || !online.Status.Text.Contains("读取权限") || !release.Status.Text.Contains("1 个附件")
                    || !source.Action.IsEnabled || !tools.Status.Text.StartsWith("git version "))
                    throw new IOException("检查与修复结果异常。"+string.Join(" / ",checks.Select(c=>c.Status.Text)));
                form.CapturePreview(previewPath);
            }
            catch(Exception e) { previewError=e;form.Close(); }
        };
        form.ShowDialog();
        if(previewError!=null) throw previewError;
    }
}
