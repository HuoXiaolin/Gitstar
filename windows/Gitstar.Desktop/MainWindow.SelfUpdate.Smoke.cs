using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task SelfUpdateSmoke(string path)
    {
        var narrow=Environment.GetCommandLineArgs().Contains("--narrow");
        var location=SelfUpdateLocation.Choose(@"C:\Tools\Gitstar.exe",[],@"C:\Users\Example\AppData\Local\Programs\Gitstar\Gitstar.exe");
        var sample=new Release(1,AppInfo.Repository,"v9.8.7","Gitstar","示例更新说明",false,DateTimeOffset.UtcNow,"",[
            new(11,"Gitstar.exe",10,"",null),new(12,"Gitstar-setup.exe",20,"",null)]);
        var response=new TaskCompletionSource<Release>(TaskCreationOptions.RunContinuationsAsynchronously);
        var form=new Form(this,"设置",narrow?670:940,730);
        form.Section("外观");form.Label("主题");RenderAbout(form,readLatest:_=>response.Task,location:location);
        form.Action("关闭",()=>{form.Close();return Task.CompletedTask;});
        form.SectionNavigation("关于");form.Show();form.UpdateLayout();
        IEnumerable<FrameworkElement> Children(DependencyObject parent){
            if(parent is FrameworkElement item)yield return item;
            for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)foreach(var child in Children(VisualTreeHelper.GetChild(parent,i)))yield return child;
        }
        var elements=Children(form).ToArray();
        var check=elements.OfType<Button>().Single(b=>b.Name=="SelfUpdateCheck");
        var apply=elements.OfType<Button>().Single(b=>b.Name=="SelfUpdateApply");
        var status=elements.OfType<TextBlock>().Single(e=>e.Name=="SelfUpdateStatus");
        var choice=elements.OfType<ComboBox>().Single(e=>e.Name=="SelfUpdateChoice");
        var target=elements.OfType<TextBlock>().Single(e=>e.Name=="SelfUpdateTarget");
        var pending=((Func<Task>)check.Tag)();
        await Dispatcher.Yield(DispatcherPriority.Background);
        var checking=status.Text.Contains("正在检查")&&!apply.IsVisible;
        response.SetResult(sample);await pending;form.UpdateLayout();
        var portable=choice.SelectedValue is SelfUpdateMode.Portable&&target.Text.Contains(location.Current)&&apply.IsVisible;
        choice.SelectedValue=SelfUpdateMode.Installer;
        await Dispatcher.Yield(DispatcherPriority.Background);form.UpdateLayout();
        var installer=target.Text.Contains(location.Installed)&&apply.IsEnabled&&choice.Items.Count==2
            &&Children(choice).OfType<TextBlock>().Any(text=>text.Text=="安装版 · Gitstar-setup.exe");
        Capture(form,path);
        response=new(TaskCreationOptions.RunContinuationsAsynchronously);response.SetResult(sample with{Tag=AppInfo.Version});
        await ((Func<Task>)check.Tag)();
        var latest=!apply.IsVisible&&!choice.IsVisible&&status.Text.Contains("已是最新");
        response=new(TaskCreationOptions.RunContinuationsAsynchronously);response.SetResult(sample with{Assets=[sample.Assets[1]]});
        await ((Func<Task>)check.Tag)();
        var one=choice.Items.Count==1&&choice.SelectedValue is SelfUpdateMode.Installer&&apply.IsVisible;
        form.Close();
        var passed=checking&&portable&&installer&&latest&&one;
        File.WriteAllText(Path.ChangeExtension(path,".self-update.json"),JsonSerializer.Serialize(new{Passed=passed,Checking=checking,PortableDefault=portable,InstallerSwitch=installer,CurrentVersion=latest,SingleEdition=one}));
        if(!passed)throw new IOException("检查更新页的状态或更新方式与预期不符。");
    }
}
