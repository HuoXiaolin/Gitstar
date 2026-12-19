using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task PortableReplacementSmoke(string path)
    {
        var unverified=Environment.GetCommandLineArgs().Contains("--unverified");var expectedVersion=typeof(MainWindow).Assembly.GetName().Version!.ToString(3);var zip=Environment.GetCommandLineArgs().Contains("--zip");var retain=Environment.GetCommandLineArgs().Contains("--backup");var root=Path.Combine(store.Root,"portable-app");var downloads=Path.Combine(store.Root,"downloads");Directory.CreateDirectory(root);Directory.CreateDirectory(downloads);
        var automatic=Environment.GetCommandLineArgs().Contains("--auto-locked");
        // The isolated automatic-button fixture starts Windows' short-lived file locator with no arguments.
        var fixture=automatic?Path.Combine(Environment.SystemDirectory,"where.exe"):Environment.ProcessPath!;
        var program=Path.Combine(root,"Editor.exe");var bytes=File.ReadAllBytes(fixture);File.WriteAllBytes(program,bytes.Concat(new byte[]{1}).ToArray());var expected=automatic?bytes:bytes.Concat(new byte[]{2}).ToArray();File.WriteAllText(Path.Combine(root,"settings.json"),"personal-settings");
        var package=Path.Combine(downloads,zip?"Editor.zip":"Editor-2.0.0.exe");string? extracted=null;
        if(zip){File.WriteAllText(package,"already extracted ZIP fixture");extracted=Path.Combine(downloads,"extracted");var payload=Path.Combine(extracted,"Editor-portable");Directory.CreateDirectory(payload);File.WriteAllBytes(Path.Combine(payload,"Editor.exe"),expected);File.WriteAllText(Path.Combine(payload,"settings.json"),"factory-settings");File.WriteAllText(Path.Combine(payload,"library.dll"),"new-library");}else File.WriteAllBytes(package,expected);
        var library=Path.Combine(root,"library.dll");
        if(automatic){if(!zip)throw new IOException("Automatic lock fixture requires a ZIP");File.WriteAllText(library,"old-library");File.WriteAllText(Path.Combine(root,"version.json"),JsonSerializer.Serialize(new{version=expectedVersion}));}
        using var held=automatic?new FileStream(library,FileMode.Open,FileAccess.Read,FileShare.None):null;
        var app=new InstalledApp("portable/fixture-editor","示例编辑器","1.0.0",root,true,ExecutablePath:program);var release=new Release(1,"example/editor",unverified?"99.0.0":expectedVersion,"","",false,DateTimeOffset.UtcNow,"",[]);var binding=new Binding{AppId=app.Id,Repository=release.Repository,ExecutablePath=program};settings.PortableApps=[app];settings.Bindings=[binding];SetInstalled([app]);var card=new Card{Release=release,Update=new(app,binding,release,null)};
        var asset = new Asset(1,Path.GetFileName(package),new FileInfo(package).Length,"",null);
        await RecordPackage(release,asset,package,downloads,CancellationToken.None);
        var pending = AddPendingInstallation(card,release,package);
        await PortableUpdateDialog(card,package,extracted,pending:pending,inspect:async(form,backup,replace)=>{
            var closed=false;form.Closed+=(_,_)=>closed=true;
            form.UpdateLayout();var visual=(FrameworkElement)form.Content;var bitmap=new RenderTargetBitmap((int)visual.ActualWidth,(int)visual.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(visual);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using(var output=File.Create(path))encoder.Save(output);
            var defaultNoBackup=backup.IsChecked==false;backup.IsChecked=retain;
            var action=automatic?form.Buttons.Children.OfType<Button>().Single(button=>Equals(button.Content,"自动替换并恢复运行状态")):replace;
            var applying=((Func<Task>)action.Tag)();
            var waitingShown=false;
            if(automatic){
                for(var attempt=0;attempt<100&&!applying.IsCompleted;attempt++){if(card.Transfer.Label.Contains("library.dll")){waitingShown=true;break;}await Task.Delay(50);}
                held!.Dispose();
            }
            await applying;await form.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var replaced=File.ReadAllBytes(program).SequenceEqual(expected);var preserved=File.ReadAllText(Path.Combine(root,"settings.json"))=="personal-settings";var backupRoot=Path.Combine(root,".gitstar-backups");var backupCorrect=retain?Directory.Exists(backupRoot)&&Directory.GetFiles(backupRoot,"Editor.exe",SearchOption.AllDirectories).Any(file=>File.ReadAllBytes(file).SequenceEqual(bytes.Concat(new byte[]{1}))):!Directory.Exists(backupRoot);var verified=InstalledVersion.Find(installed,app.Id)?.Version==expectedVersion;var cleaned=!Directory.GetDirectories(root,".gitstar-update-*").Any();
            var links = Directory.Exists(ShortcutFolder) ? Directory.GetFiles(ShortcutFolder,"*.lnk") : [];
            var shortcutCorrect = automatic && !unverified
                ? links.Length == 1 && WindowsServices.SoftwareInputPath(links.Single()) == program
                : links.Length == 0;
            if(automatic&&(!waitingShown||File.ReadAllText(library)!="new-library"))throw new IOException("The automatic button did not wait for and update the locked companion file");
            File.WriteAllText(Path.ChangeExtension(path,".portable-apply.json"),JsonSerializer.Serialize(new{Format=zip?"ZIP":"EXE",Automatic=automatic,ShortcutCorrect=shortcutCorrect,LockedFileShown=waitingShown,ButtonAppliedFiles=replaced,ConfigurationPreserved=preserved,BackupDefaultOff=defaultNoBackup,BackupChoiceHonored=backupCorrect,VersionVerified=verified,TemporaryFilesRemoved=cleaned,RepeatButtonDisabled=!replace.IsEnabled,ClosedAfterVerifiedUpdate=!unverified&&closed,UnverifiedWindowRetained=unverified&&!closed,CloseBehaviorCorrect=closed!=unverified}));
            if(!shortcutCorrect||!replaced||!preserved||!defaultNoBackup||!backupCorrect||!verified||!cleaned||replace.IsEnabled||closed==unverified)throw new IOException("Portable replacement UI integration failed");if(!closed)form.Close();

        });
    }
}
