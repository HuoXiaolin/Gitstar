using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed record SelfUpdateEdition(SelfUpdateMode Mode,string Label)
    {
        public override string ToString()=>Label;
    }
    private Release? selfUpdateNotice;
    private string SelfUpdateRoot=>Path.Combine(store.Root,"self-update");
    private void RenderAbout(Form form,Release? notice=null,Func<CancellationToken,Task<Release>>? readLatest=null,SelfUpdateLocation? location=null)
    {
        form.Section("关于");
        var current=AppInfo.Version;
        location??=SelfUpdateLocation.Detect(Environment.ProcessPath!);
        var hero=new StackPanel();
        var title=new TextBlock{Text="Gitstar",FontSize=26,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,6)};
        title.SetResourceReference(TextBlock.ForegroundProperty,"Ink");hero.Children.Add(title);
        hero.Children.Add(ProjectText("版本 "+current+"   ·   作者 "+AppInfo.Author,13,true));
        hero.Children.Add(ProjectText(AppInfo.Description,13,true));
        var card=new Border{Child=hero,Padding=new Thickness(16),CornerRadius=new CornerRadius(12),Margin=new Thickness(0,0,0,12)};
        card.SetResourceReference(Border.BackgroundProperty,"AccentSoft");form.Fields.Children.Add(card);

        var pane=new StackPanel();form.Fields.Children.Add(pane);
        pane.Children.Add(ProjectText("应用更新",15,false));
        var previous=SelfUpdateFiles.LastResult(SelfUpdateRoot);
        var status=ProjectText(previous.Length>0?previous:"检查 GitHub 上的最新正式版。",13,true);status.Name="SelfUpdateStatus";pane.Children.Add(status);
        var options=new StackPanel{Visibility=Visibility.Collapsed,Margin=new Thickness(0,8,0,0)};
        pane.Children.Add(options);options.Children.Add(ProjectText("更新方式",13,false));
        var edition=new ComboBox{Name="SelfUpdateChoice",MinHeight=36,Margin=new Thickness(0,4,0,6),SelectedValuePath="Mode",DisplayMemberPath="Label"};
        options.Children.Add(edition);
        var target=ProjectText("",12,true);target.Name="SelfUpdateTarget";options.Children.Add(target);
        options.Children.Add(ProjectText("更新成功后自动删除本次更新包。",12,true));
        edition.SelectionChanged+=(_,_)=>{
            if(edition.SelectedValue is SelfUpdateMode mode)target.Text=(mode==SelfUpdateMode.Installer?"安装到：":"替换主程序：")+location.Target(mode);
        };
        var progress=new ProgressBar{Minimum=0,Maximum=100,Height=5,Margin=new Thickness(0,6,0,4),Visibility=Visibility.Collapsed};
        progress.SetResourceReference(ProgressBar.ForegroundProperty,"Accent");pane.Children.Add(progress);
        var actions=new WrapPanel{Margin=new Thickness(0,6,0,8)};pane.Children.Add(actions);
        Button Inline(Panel panel,string label,Func<Task> action){
            var button=form.Action(label,action);form.Buttons.Children.Remove(button);
            button.Margin=new Thickness(0,2,8,4);panel.Children.Add(button);return button;
        }
        void Accent(Button button){button.SetResourceReference(Control.BackgroundProperty,"Accent");button.Foreground=Brushes.White;button.BorderThickness=new Thickness(0);}
        var lifetime=new CancellationTokenSource();var closed=false;var working=false;
        form.Closed+=(_,_)=>{closed=true;lifetime.Cancel();lifetime.Dispose();};
        Release? latest=null;
        Button? check=null,apply=null,log=null;
        void ShowRelease(Release release){
            latest=release;var cmp=Rules.CompareVersions(release.Tag,current);
            var modes=Enum.GetValues<SelfUpdateMode>().Where(mode=>SelfUpdatePackage.Select(release,mode)!=null).ToArray();
            status.Text=cmp switch{
                >0 when modes.Length==0=>"发现 "+release.Tag+"，此版本没有适用的 Windows 更新包。",
                >0=>"发现新版本 "+release.Tag+"，当前版本 "+current+"。",
                0=>"当前版本 "+current+" 已是最新正式版。",
                <0=>"当前版本 "+current+" 高于最新正式版 "+release.Tag+"。",
                _=>"最新正式版为 "+release.Tag+"，请到发布页核对版本号。"
            };
            var available=cmp>0&&modes.Length>0;
            edition.ItemsSource=modes.Select(m=>new SelfUpdateEdition(m,m==SelfUpdateMode.Installer?"安装版 · Gitstar-setup.exe":"便携版 · Gitstar.exe")).ToArray();
            if(available)edition.SelectedValue=modes.Contains(location.DefaultMode)?location.DefaultMode:modes[0];
            options.Visibility=apply!.Visibility=available?Visibility.Visible:Visibility.Collapsed;
            log!.Visibility=Visibility.Visible;
        }
        apply=Inline(actions,"更新并重启",async()=>{
            if(working||latest==null||edition.SelectedValue is not SelfUpdateMode mode)return;
            working=true;var release=latest;var token=lifetime.Token;
            check!.IsEnabled=edition.IsEnabled=false;progress.Visibility=Visibility.Visible;progress.IsIndeterminate=true;
            status.Text="正在准备下载 "+SelfUpdatePackage.Name(mode)+"…";
            SelfUpdateHandoff? handoff=null;
            try{
                await Execute("应用更新","下载 Gitstar "+release.Tag,async ct=>{
                    try{
                        var timer=Stopwatch.StartNew();
                        var reports=new Progress<(long Done,long Total,bool Checking)>(r=>{
                            if(closed||handoff!=null||!working)return;
                            progress.IsIndeterminate=r.Checking||r.Total<=0;
                            if(r.Checking){status.Text="正在校验更新包…";return;}
                            progress.Value=r.Total>0?100d*r.Done/r.Total:0;
                            status.Text=$"正在下载 {SelfUpdatePackage.Name(mode)} · {progress.Value:0}% · {CacheBytes(r.Done)} / {CacheBytes(r.Total)}";
                        });
                        var report=(IProgress<(long,long,bool)>)reports;
                        var spec=await Task.Run(()=>SelfUpdatePackage.Download(api,release,mode,current,SelfUpdateRoot,
                            (done,total)=>{if(done==total||timer.ElapsedMilliseconds>=120){timer.Restart();report.Report((done,total,false));}},
                            ()=>report.Report((0,0,true)),ct),ct);
                        handoff=await SelfUpdateHandoff.Start(SelfUpdateRoot,location,spec,ct);
                        ct.ThrowIfCancellationRequested();
                    }catch(OperationCanceledException){handoff?.Dispose();handoff=null;status.Text="更新已暂停，可重新点击更新。";throw;}
                    catch(Exception error){status.Text="更新未完成："+error.Message;throw;}
                },background:true,resources:["self-update"],parentToken:token);
                if(handoff!=null&&!closed&&!quitting&&!token.IsCancellationRequested){
                    status.Text="更新包已就绪，正在准备重启…";
                    if(!await TryExit(handoff.Commit))status.Text="已保留校验过的更新包，可再次点击更新并重启。";
                }
            }finally{working=false;handoff?.Dispose();if(!closed){progress.Visibility=Visibility.Collapsed;check.IsEnabled=edition.IsEnabled=true;}}
        });
        apply.Name="SelfUpdateApply";Accent(apply);apply.Visibility=Visibility.Collapsed;
        check=Inline(actions,"检查更新",async()=>{
            if(working)return;working=true;
            latest=null;options.Visibility=apply.Visibility=log!.Visibility=Visibility.Collapsed;
            progress.Visibility=Visibility.Visible;progress.IsIndeterminate=true;status.Text="正在检查 Gitstar 最新正式版…";
            try{
                await Execute("应用更新","检查 Gitstar 新版本",async ct=>{
                    try{var release=await (readLatest??api.LatestGitstarRelease)(ct);ct.ThrowIfCancellationRequested();if(!closed){ShowRelease(release);model.Status=status.Text;}}
                    catch(GitHubNotFoundException){status.Text="暂未找到正式版，可在发布页查看。";throw;}
                    catch(OperationCanceledException){status.Text="检查已暂停，可重新检查。";throw;}
                    catch(Exception error){status.Text="检查未完成："+error.Message;throw;}
                },background:true,resources:["self-update"],parentToken:lifetime.Token);
            }finally{working=false;progress.Visibility=Visibility.Collapsed;}
        });
        check.Name="SelfUpdateCheck";
        log=Inline(actions,"更新日志",()=>{if(latest!=null)Form.Notes(form,"Gitstar · "+latest.Tag,latest.Body.Length>0?latest.Body:"此版本没有提供更新日志。");return Task.CompletedTask;});
        log.Visibility=Visibility.Collapsed;
        Inline(actions,"项目主页",()=>{WindowsServices.Open(AppInfo.ProjectUrl);return Task.CompletedTask;});
        Inline(actions,"发布页",()=>{WindowsServices.Open(AppInfo.ReleasesUrl);return Task.CompletedTask;});
        pane.Children.Add(ProjectText("开源许可 · GNU GPL v3.0（GPL-3.0-only）",12,true));
        if(notice!=null)ShowRelease(notice);
    }
}
