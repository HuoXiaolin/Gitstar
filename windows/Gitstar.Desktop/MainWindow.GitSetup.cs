using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private const string GitExecutableKey = "git/executable";

    private async Task<bool> EnsureSourceGit(Window owner)
    {
        try
        {
            await new GitWorkspace("").CheckVersion(scanLifetime.Token);
            return true;
        }
        catch (GitUnavailableException ex)
        {
            return GitSetupDialog(owner, ex.Message);
        }
    }

    private bool GitSetupDialog(Window owner, string message, string? previewPath = null)
    {
        var form = new Form(owner, "检测 Git", 700, 365);
        var status = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        form.Fields.Children.Add(status);
        form.Label("初始化、克隆和同步源码需要 Git for Windows。安装最新版后点击“重新检测并继续”，也可选择便携版的 git.exe。");
        var ready = false;
        var checking = false;

        async Task Detect(string? selected = null)
        {
            if (checking) return;
            checking = true;
            status.Text = "正在检测 Git…";
            try
            {
                var git = selected == null ? new GitWorkspace("") : new GitWorkspace("", () => selected);
                await git.CheckVersion(scanLifetime.Token);
                if (!form.IsVisible) return;
                if (selected != null)
                {
                    store.Set(GitExecutableKey, selected);
                    GitInstallation.PreferredPath = selected;
                }
                ready = true;
                form.Close();
            }
            catch (GitUnavailableException ex) { status.Text = ex.Message; }
            finally { checking = false; }
        }

        form.Action("打开 Git 官方下载页", () => { WindowsServices.Open(GitInstallation.DownloadPage); return Task.CompletedTask; });
        form.Action("选择 git.exe", async () =>
        {
            var choice = new OpenFileDialog { Title = "选择 Git for Windows 的 git.exe", Filter = "Git 可执行文件 (git.exe)|git.exe", FileName = "git.exe" };
            if (choice.ShowDialog(form) == true && Path.GetFileName(choice.FileName).Equals("git.exe", StringComparison.OrdinalIgnoreCase))
                await Detect(choice.FileName);
        });
        form.Action("取消", () => { form.Close(); return Task.CompletedTask; }).IsCancel = true;
        form.Action("重新检测并继续", () => Detect(), true);
        if (previewPath != null) form.RenderPreview(previewPath);
        form.ShowDialog();
        return ready;
    }
}
