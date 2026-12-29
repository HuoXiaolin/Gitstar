using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace Gitstar.Desktop;

public partial class MainWindow
{
    private Dictionary<string,ProjectAutomation> projectAutomation=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,TransferState> automaticPublishing=new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim automationSlots=new(4);
    private bool batchPublishing;
    private void RememberReleaseFileSelection(ManagedProject project,string folder,IEnumerable<string> names)
    {
        var current=SuggestedAutomation(project);
        var target=ProjectAutomationPaths.FullPath(folder);
        var selected=names.Select(PackageRules.OriginalFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if(!ProjectAutomationPaths.SamePath(current.ReleaseFolder,target))current=ProjectAutomationPaths.WithRelease(current,target,project.Name);
        projectAutomation[project.FullName]=current with{SelectedAssets=selected};SaveProjects();
    }
    private void RenderProjectAutomation(ManagedProject project,ProjectAutomation? config)
    {
        var section=ProjectSection("同步与发布");
        if(section.Parent is Border surface){surface.SetResourceReference(BackgroundProperty,"Background");surface.BorderThickness=new Thickness(0);}
        section.Children.Add(ProjectText(config==null?"配置源码目录、发行目录和版本号来源后，一键提交全部源码变更并发布最新安装包。":"源码："+config.SourceFolder+"\n发行："+config.ReleaseFolder,12,true));
        if(config!=null){section.Children.Add(ProjectText("版本来源："+(config.VersionFile.Length>0?config.VersionFile:"自动读取")+"   ·   "+(config.IncludeInBatch?"参与全部发布":"仅单独发布"),11,true));if(config.SelectedAssets!=null)section.Children.Add(ProjectText("自动上传：按已保存的勾选结果，共 "+config.SelectedAssets.Count+" 个文件；可在“发布版本”中调整。",11,true));}
        var actions=new WrapPanel();
        section.Children.Add(actions);
        var running=automaticPublishing.TryGetValue(project.FullName,out var state);
        var configured=config!=null && Directory.Exists(config.SourceFolder) && Directory.Exists(config.ReleaseFolder);
        var button=ProjectAction(actions,"同步并发布最新",()=>AutoPublishProject(project),true,ProjectWritable(project)&&!running);
        button.ToolTip="按配置提交全部源码变更并同步版本、日志和附件。";
        if (!button.IsEnabled) button.ToolTip=running?"当前项目正在同步发布。":api.ProjectWriteBlocker(project);
        if (!configured && !running && config!=null)
        {
            button.Content="配置并发布";
            button.ToolTip=ProjectWritable(project)?"检查目录和发布配置，保存后可直接发布。":api.ProjectWriteBlocker(project);
        }
        if(running){
            button.Opacity=1;button.SetBinding(ContentControl.ContentProperty,new System.Windows.Data.Binding(nameof(TransferState.Label)){Source=state});
            var progress=new ProgressBar{Minimum=0,Maximum=100,Height=7,Margin=new Thickness(0,12,0,6)};progress.SetResourceReference(ForegroundProperty,"Accent");progress.SetBinding(ProgressBar.ValueProperty,new System.Windows.Data.Binding(nameof(TransferState.Percentage)){Source=state});progress.SetBinding(ProgressBar.IsIndeterminateProperty,new System.Windows.Data.Binding(nameof(TransferState.Indeterminate)){Source=state});section.Children.Add(progress);
            var detail=ProjectText("",12,true);detail.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding(nameof(TransferState.Detail)){Source=state});section.Children.Add(detail);
        }
        ProjectAction(actions,"自动发布配置",()=>ProjectDialog(()=>AutomationConfigDialog(project)),enabled:!running);
        ProjectAction(actions,"检查变更",()=>InspectProject(project),enabled:Workspace(project)!=null&&!running);
        ProjectAction(actions,"同步版本",()=>SyncProjectVersions(project),enabled:api.Token.Length>0&&!running);
        var summary=ProjectText("按 .gitignore 提交全部变更。同版本按配置处理附件与日志，保留原标签。",12,true);
        summary.Margin=new Thickness(0,5,0,0);
        section.Children.Add(summary);
    }
    private ProjectAutomation SuggestedAutomation(ManagedProject project)
    {
        var linked=Workspace(project);
        var config=projectAutomation.GetValueOrDefault(project.FullName)
            ??new ProjectAutomation(project.FullName,"","",Branch:linked?.Branch??project.DefaultBranch);
        if(linked!=null&&Path.IsPathFullyQualified(linked.Folder))return ProjectAutomationPaths.WithSource(config,linked.Folder,project.Name);
        return Directory.Exists(config.SourceFolder)?ProjectAutomationPaths.WithSource(config,config.SourceFolder,project.Name):config;
    }
    private void LinkReleaseDirectoryDialog(ManagedProject project,string? previewPath=null)
    {
        var config=SuggestedAutomation(project);var key=ProjectsKey;var f=new Form(this,"切换 / 关联发行目录",720,470);f.Label("项目："+project.FullName);
        var folder=f.Text("本地发行目录",config.ReleaseFolder);f.Label("选择存放安装包的文件夹。保存后，“同步并发布最新”和手动选择安装包都使用此目录；不移动或删除原目录中的文件。");
        f.Action("选择目录",()=>{var d=new OpenFolderDialog{Title="选择安装包所在的发行目录"};if(Directory.Exists(folder.Text))d.InitialDirectory=folder.Text;if(d.ShowDialog(f)==true)folder.Text=d.FolderName;return Task.CompletedTask;});
        f.Action("保存关联",()=>{
            if(string.IsNullOrWhiteSpace(folder.Text))throw new IOException("请选择发行目录。");var path=ProjectAutomationPaths.FullPath(folder.Text);if(!Directory.Exists(path))throw new IOException("发行目录不存在，请重新选择。");
            if(ProjectsKey!=key)throw new IOException("登录账号已改变，请重新打开目录关联。");if(automaticPublishing.ContainsKey(project.FullName))throw new IOException("本项目正在同步发布，请完成后再切换目录。");
            var current=SuggestedAutomation(project);
            projectAutomation[project.FullName]=ProjectAutomationPaths.WithRelease(current,path,project.Name);releaseDirectoryStates.Remove(project.FullName);
            SaveProjects();RenderProjectDetails(project);model.Status="已关联发行目录："+path;f.Close();return Task.CompletedTask;
        },true);f.Action("取消",()=>{f.Close();return Task.CompletedTask;});if(previewPath!=null)f.RenderPreview(previewPath);f.ShowDialog();
    }
    private async Task<bool> CheckPublishWorkspace(ManagedProject project, ProjectAutomation config, CancellationToken ct)
    {
        var git = new GitWorkspace("");
        var repo = await ReadWithOwnershipRepair(this,git,()=>git.Diagnose(config.SourceFolder,ct),ct);
        if (repo == null) { MarkProjectPending(project,"尚未确认 Git 仓库信任，请在项目中检查与修复。"); return false; }
        if (!repo.IsRoot || !ProjectRules.MatchesRemote(repo.Remote,project.FullName))
            throw new IOException("源码根目录或 origin 与当前项目不符，请在「源码与变更」重新关联。");
        if (!Directory.Exists(config.ReleaseFolder)) throw new IOException("发行目录不可用，请重新选择发行目录。");
        var branch = await git.Run(repo.Root,ct,"branch","--show-current");
        if (branch.Length==0) throw new IOException("本地处于分离 HEAD 状态，请先切换到发布分支。");
        if (config.Branch.Length>0 && config.Branch!=branch)
            throw new IOException($"当前分支为 {branch}，配置的发布分支为 {config.Branch}。请切换分支或修改自动发布配置。");
        return true;
    }
    private void AutomationConfigDialog(ManagedProject project,string? previewPath=null,Window? owner=null)
    {
        var config=SuggestedAutomation(project);var draft=config;var key=ProjectsKey;
        var f=new Form(owner??this,"自动发布配置",780,740);f.HeaderActions.Children.Add(ProjectText(project.FullName,13,true));
        if(config.ManualNotes!=null)f.Label(string.IsNullOrWhiteSpace(config.ManualNotes)?"当前使用默认简要说明，无需选择日志文件。可在“更新发布版本”中修改说明来源。":"当前使用已保存的手动更新说明。可在“更新发布版本”中修改或切换为文件；在此更改日志文件路径也会切换为文件模式。");
        if(config.SelectedAssets!=null)f.Label("当前按“更新发布版本”中保存的 "+config.SelectedAssets.Count+" 个文件选择上传，优先于附件匹配规则；修改其他配置会保留该选择。");
        var source=f.Text("源码目录",config.SourceFolder);
        var release=f.Text("发行目录",config.ReleaseFolder);
        f.Label("发行目录可随源码目录自动调整，也可手动选择。清空发行目录可恢复自动识别。");
        var version=f.Text("版本号来源文件",config.VersionFile);
        f.Label("留空时自动读取版本文件。也可选择 props、csproj、package.json、版本文本、EXE 或 DLL，支持相对源码目录的路径。");
        foreach(var field in new[]{source,release,version})field.SetBinding(ToolTipProperty,new System.Windows.Data.Binding(nameof(TextBox.Text)){Source=field});
        var participate=f.Check("参与“全部同步并发布最新”",config.IncludeInBatch);var advanced=f.Advanced("发布规则与更新日志");TextBox branch=null!,prefix=null!,patterns=null!,notes=null!;CheckBox replace=null!;ComboBox channel=null!;
        f.Into(advanced,()=>{branch=f.Text("提交分支（留空使用当前分支）",config.Branch);prefix=f.Text("版本标签前缀（可留空，例如 v）",config.TagPrefix);patterns=f.Text("附件匹配规则（用分号分隔）",config.AssetPatterns);notes=f.Text("更新日志文件（可选，留空自动读取）",config.NotesFile);replace=f.Check("同版本自动更新附件与日志，保留版本标签",config.ReplaceSameVersion);channel=f.Select("版本类型",["根据版本号自动判断","正式版","测试版"],config.Prerelease==null?0:config.Prerelease==false?1:2);});

        void AdaptPaths(string sourcePath,bool pinRelease=false)
        {
            var field=notes.Text.Trim();
            var edited=draft with
            {
                VersionFile=version.Text.Trim(),
                NotesFile=field,
                ManualNotes=field==draft.NotesFile?draft.ManualNotes:null
            };
            var choice=release.Text.Trim();
            draft=ProjectAutomationPaths.WithSource(edited,sourcePath,project.Name,
                pinRelease||!ProjectAutomationPaths.SamePath(choice,draft.ReleaseFolder)?choice:null);
            release.Text=draft.ReleaseFolder;
            version.Text=draft.VersionFile;
            notes.Text=draft.NotesFile;
        }
        source.LostKeyboardFocus+=(_,_)=>{
            if(string.IsNullOrWhiteSpace(source.Text))return;
            try{if(!File.Exists(ProjectAutomationPaths.FullPath(source.Text)))AdaptPaths(source.Text);}
            catch(Exception ex)when(ex is IOException or ArgumentException or NotSupportedException){/* 保存时显示路径错误。 */}
        };
        void ChooseFolder(TextBox field,string title,Action? changed=null)
        {
            var d=new OpenFolderDialog{Title=title};
            if(Directory.Exists(field.Text))d.InitialDirectory=field.Text;
            if(d.ShowDialog(f)==true){field.Text=d.FolderName;changed?.Invoke();}
        }
        f.FieldAction(source,f.Action("选择源码目录",()=>{ChooseFolder(source,"选择源码根目录",()=>AdaptPaths(source.Text));return Task.CompletedTask;}));
        f.FieldAction(release,f.Action("选择发行目录",()=>{ChooseFolder(release,"选择构建后的发行目录",()=>{if(!string.IsNullOrWhiteSpace(source.Text))AdaptPaths(source.Text,true);});return Task.CompletedTask;}));
        f.FieldAction(version,f.Action("选择版本文件",()=>{var d=new OpenFileDialog{Filter="版本来源|*.props;*.csproj;*.json;*.txt;*.exe;*.dll|所有文件|*.*"};if(Directory.Exists(draft.SourceFolder))d.InitialDirectory=draft.SourceFolder;if(d.ShowDialog(f)==true)version.Text=d.FileName;return Task.CompletedTask;}));

        async Task SaveConfig(bool publish){
            if(ProjectsKey!=key||automaticPublishing.ContainsKey(project.FullName))throw new IOException("项目状态已改变，请重新打开自动发布配置。");
            if(string.IsNullOrWhiteSpace(source.Text))throw new IOException("请选择源码目录。");
            var state=await ResolveWorkspaceRoot(f,project,source.Text,project.DefaultBranch.Length>0?project.DefaultBranch:"main");
            if(state==null)return;
            if(ProjectsKey!=key||automaticPublishing.ContainsKey(project.FullName))throw new IOException("项目状态已改变，请重新打开自动发布配置。");
            AdaptPaths(state.Folder);source.Text=state.Folder;
            if(publish&&!Directory.Exists(draft.ReleaseFolder))throw new IOException("请选择本机存放已构建安装包的发行目录。");
            projectAutomation[project.FullName]=draft with
            {
                Branch=branch.Text.Trim(),TagPrefix=prefix.Text.Trim(),AssetPatterns=patterns.Text.Trim(),
                IncludeInBatch=participate.IsChecked==true,ReplaceSameVersion=replace.IsChecked==true,
                Prerelease=channel.SelectedIndex==0?null:channel.SelectedIndex==2
            };
            releaseDirectoryStates.Remove(project.FullName);
            RememberWorkspace(project,state);
            f.Close();
            if(publish)await AutoPublishProject(project);
            else model.Status=Directory.Exists(draft.ReleaseFolder)?"自动发布配置已保存。":"配置已保存，发布前请选择或创建发行目录。";
        }
        f.Action("取消",()=>{f.Close();return Task.CompletedTask;}).IsCancel=true;
        f.Action("保存配置",()=>SaveConfig(false));
        var publish=f.Action("保存并同步发布",()=>SaveConfig(true),true);
        publish.IsEnabled=ProjectWritable(project);
        if (!publish.IsEnabled) { publish.ToolTip=api.ProjectWriteBlocker(project);ToolTipService.SetShowOnDisabled(publish,true); }
        if(previewPath!=null)
        {
            if(Environment.GetCommandLineArgs().Contains("--automation-relocation"))
            {
                var fixture=Path.Combine(store.Root,"changed-pc");
                var selected=Directory.CreateDirectory(Path.Combine(fixture,"Github_Source",project.Name)).FullName;
                var expected=Directory.CreateDirectory(Path.Combine(fixture,"Github_Releases",project.Name)).FullName;
                source.Text=selected;
                AdaptPaths(source.Text);
                if(release.Text!=expected||draft.SourceFolder!=selected||draft.FollowSourceRelease!=true)
                    throw new IOException("Selecting a new source directory did not relocate the automatic release path.");
            }
            f.RenderPreview(previewPath);
        }
        f.ShowDialog();
    }
    private async Task<bool> AutoPublishProject(ManagedProject project,bool configuredOnly=false)
    {
        var key=ProjectsKey;
        if (automaticPublishing.ContainsKey(project.FullName)) return false;
        if (!ProjectWritable(project))
        {
            model.Status=api.ProjectWriteBlocker(project);
            return false;
        }
        if (!configuredOnly && !await EnsureSourceGit(this)) return false;
        if (ProjectsKey!=key || automaticPublishing.ContainsKey(project.FullName)) return false;
        var config=SuggestedAutomation(project);
        if (configuredOnly && !config.IncludeInBatch) return false;
        if (!configuredOnly && (!Directory.Exists(config.SourceFolder) || !Directory.Exists(config.ReleaseFolder)
            || config.VersionFile.Length==0 && !projectAutomation.ContainsKey(project.FullName)
            && AutomationRules.VersionFile(config.SourceFolder,config.ReleaseFolder,project.Name).Length==0))
        {
            AutomationConfigDialog(project);
            return false;
        }
        var transfer=new TransferState();transfer.Stage("等待同步发布");automaticPublishing[project.FullName]=transfer;if(selectedProject==project.FullName)RenderProjectDetails(project);var completed=false;
        try{
            await Execute("自动发布",project.FullName,async ct=>{
                var op=currentOperation.Value!;op.Repository=project.FullName;transfer.Stage("排队等待发布");await automationSlots.WaitAsync(ct);
                try{
                    void Progress(string text,long? id){transfer.Stage(text);transfer.Detail="";model.Status=project.Name+" · "+text;if(id!=null&&op.RemoteId!=id){op.RemoteId=id;SaveOperations();}}
                    void UploadProgress(ReleaseUploadProgress info){void Apply(){if(exit)return;transfer.Stage(info.Label,info.AwaitingResponse);transfer.Percentage=info.Percentage;transfer.Detail=info.Detail;model.Status=project.Name+" · "+info.Label+" · "+info.Detail;}if(Dispatcher.CheckAccess())Apply();else Dispatcher.BeginInvoke(Apply);}
                    Progress("核对源码目录与分支",null);
                    try
                    {
                        if (!await CheckPublishWorkspace(project,config,ct)) return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        MarkProjectPending(project,ex.Message);
                        return;
                    }
                    if (ProjectsKey!=key || config!=SuggestedAutomation(project))
                        throw new IOException("账号或发布配置已改变，请核对后重新发布。");
                    await api.EnsureFreshToken(ct);var git=new GitWorkspace(api.Token);
                    var result=await ProjectAutomationService.Run(config,api,Path.Combine(store.Root,"automation-staging"),async token=>{
                        await api.EnsureFreshToken(token);git=new GitWorkspace(api.Token);var before=await git.Inspect(config.SourceFolder,token);if(!ProjectRules.MatchesRemote(before.Remote,project.FullName))throw new IOException("源码目录 origin 与项目不一致，请重新关联。");await git.EnsureIdentity(config.SourceFolder,api.CommitIdentity,token);var state=await git.AutoUpload(config.SourceFolder,project.FullName,config.Branch,token);state=await VerifySourceRemote(state,project.FullName,token);RememberWorkspace(project,state);op.Results.Add("成功：源码已同步 · "+state.Commit[..Math.Min(10,state.Commit.Length)]);SaveOperations();return state;
                    },Progress,ct,token=>git.Run(config.SourceFolder,token,"log","-5","--pretty=format:- %s (%h)"),UploadProgress,project);
                    if (ProjectsKey==key && !projectAutomation.ContainsKey(project.FullName)) { projectAutomation[project.FullName]=config; SaveProjects(); }
                    op.Tag=result.Tag;op.RemoteId=result.ReleaseId;op.Results.Add(result.Skipped?"成功：按配置保留同版本附件":"成功："+result.Tag+" · 上传 "+result.Uploaded+" 个，复用 "+result.Unchanged+" 个附件");
                    if(result.Release is {} verified)RememberProjectVersion(project.FullName,result.Skipped?verified:verified with{LastUploadedAt=DateTimeOffset.UtcNow,LastUploadedCount=result.Uploaded,LastReusedCount=result.Unchanged,LastAction="同步并发布"});await RefreshReleaseDirectoryStatus(project.FullName,ct);transfer.Stage("同步发布完成");completed=true;
                }finally{automationSlots.Release();}
            },background:true,resources:["repo:"+project.FullName,"git:"+Path.GetFullPath(config.SourceFolder),"release:"+Path.GetFullPath(config.ReleaseFolder)],transfer:transfer);
        }finally{automaticPublishing.Remove(project.FullName);if(projectsPage&&selectedProject==project.FullName)RenderProjectDetails(project);}
        return completed;
    }
    private async void AllAutoPublish_Click(object sender,RoutedEventArgs e)
    {
        if(batchPublishing)return;if(api.Token.Length==0){Login_Click(this,new());return;}batchPublishing=true;AllAutoPublishButton.IsEnabled=false;AllAutoPublishButton.Content="批量同步发布中…";
        try{
            if(!await EnsureSourceGit(this))return;
            var key=ProjectsKey;
            var projects = new List<ManagedProject>();
            var skipped = new List<string>();
            foreach (var project in myProjects.ToArray())
            {
                if (!projectAutomation.ContainsKey(project.FullName) && Workspace(project)==null) continue;
                try
                {
                    var config=SuggestedAutomation(project);
                    if (!config.IncludeInBatch) continue;
                    var reason=api.ProjectWriteBlocker(project);
                    if (reason.Length==0 && automaticPublishing.ContainsKey(project.FullName)) reason="已在发布中";
                    if (reason.Length==0 && !Directory.Exists(config.SourceFolder)) reason="请关联可访问的源码目录";
                    if (reason.Length==0 && !Directory.Exists(config.ReleaseFolder)) reason="请选择发行目录";
                    if (reason.Length>0) skipped.Add(project.Name+" · "+reason);
                    else projects.Add(project);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                { skipped.Add(project.Name+" · "+ex.Message); }
            }
            if (ProjectsKey!=key || quitting) return;
            if (projects.Count==0 && skipped.Count==0)
            {
                model.Status="请在「自动发布配置」中选择参与批量发布的项目。";
                return;
            }
            var results=await Task.WhenAll(projects.Select(project=>AutoPublishProject(project,true)));
            var complete=results.Count(value=>value);
            model.Status=$"同步发布结束，完成 {complete} 个，未完成 {results.Length-complete} 个，跳过 {skipped.Count} 个。失败原因见任务记录。"
                + (skipped.Count>0 ? "\n"+string.Join("\n",skipped) : "");
        }
        catch (OperationCanceledException) { model.Status="已停止批量发布。"; }
        catch (Exception ex) { model.Status="批量发布未完成。"+ex.Message; }
        finally{batchPublishing=false;AllAutoPublishButton.Content="全部同步并发布最新";AllAutoPublishButton.IsEnabled=true;}
    }
}
