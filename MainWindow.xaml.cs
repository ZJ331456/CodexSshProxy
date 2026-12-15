using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexSshProxy;

public partial class MainWindow : Window
{
    private readonly List<Profile> profiles = [];
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon? appIcon;
    private readonly Forms.ToolStripMenuItem trayConnect;
    private readonly Forms.ToolStripMenuItem trayDisconnect;
    private Guid profileId;
    private bool loading;
    private bool exiting;
    private bool configureCurrent;
    private bool operationInProgress;
    private CancellationTokenSource? lifetime;
    private Task? connectionTask;
    private SshSession? active;

    public MainWindow()
    {
        InitializeComponent();
        appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray = new Forms.NotifyIcon
        {
            Icon = appIcon ?? System.Drawing.SystemIcons.Application,
            Text = "Codex SSH Proxy",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add("打开窗口", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        trayConnect = new Forms.ToolStripMenuItem("连接", null, (_, _) => Dispatcher.Invoke(StartConnection));
        trayDisconnect = new Forms.ToolStripMenuItem("断开", null, async (_, _) => await StopConnectionAsync())
        {
            Enabled = false
        };
        tray.ContextMenuStrip.Items.Add(trayConnect);
        tray.ContextMenuStrip.Items.Add(trayDisconnect);
        tray.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        tray.ContextMenuStrip.Items.Add("退出", null, async (_, _) => await ExitAsync());
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        try
        {
            profiles.AddRange(ProfileStore.Load());
        }
        catch (Exception ex)
        {
            Log("无法加载已保存的连接。 " + ex.Message);
        }
        var initial = profiles.FirstOrDefault() ?? new Profile();
        DisplayProfile(initial);
        UpdateProfiles(initial.Id);
    }

    private void DisplayProfile(Profile profile)
    {
        profileId = profile.Id;
        NameInput.Text = profile.Name;
        ConfigMode.IsChecked = profile.UseConfig;
        ManualMode.IsChecked = !profile.UseConfig;
        ShowEndpointFields();
        ConfigInput.Text = profile.ConfigFile;
        RefreshAliases(profile.Alias);
        HostInput.Text = profile.Host;
        UserInput.Text = profile.User;
        SshPortInput.Text = profile.SshPort.ToString();
        KeyInput.Text = profile.Identity;
        LocalPortInput.Text = profile.LocalPort.ToString();
        RemotePortInput.Text = profile.RemotePort.ToString();
        CodexOnlyInput.IsChecked = profile.ConfigureCodex;
        CodexDirectoryInput.Text = profile.CodexDirectory;
        ReconnectInput.IsChecked = profile.Reconnect;
    }

    private Profile ReadProfile()
    {
        var useConfig = ConfigMode.IsChecked == true;
        var name = NameInput.Text.Trim();
        if (name.Length == 0)
            name = useConfig ? AliasInput.Text.Trim() : HostInput.Text.Trim();
        return new Profile
        {
            Id = profileId,
            Name = name,
            UseConfig = useConfig,
            ConfigFile = ConfigInput.Text.Trim(),
            Alias = AliasInput.Text.Trim(),
            Host = HostInput.Text.Trim(),
            User = UserInput.Text.Trim(),
            SshPort = useConfig ? 22 : ReadPort(SshPortInput, "SSH 登录端口"),
            Identity = KeyInput.Text.Trim(),
            LocalPort = ReadPort(LocalPortInput, "Windows 本地代理端口"),
            RemotePort = ReadPort(RemotePortInput, "Linux 远端监听端口"),
            ConfigureCodex = CodexOnlyInput.IsChecked == true,
            CodexDirectory = CodexDirectoryInput.Text.Trim(),
            Reconnect = ReconnectInput.IsChecked == true
        };
    }

    private static int ReadPort(TextBox field, string label)
    {
        if (!int.TryParse(field.Text, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException(label + "应在 1 到 65535 之间。");
        return port;
    }

    private void UpdateProfiles(Guid id)
    {
        loading = true;
        SavedProfiles.ItemsSource = profiles.ToArray();
        SavedProfiles.SelectedItem = profiles.Find(profile => profile.Id == id);
        loading = false;
    }

    private void SavedProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loading && SavedProfiles.SelectedItem is Profile profile)
            DisplayProfile(profile);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var profile = new Profile();
        DisplayProfile(profile);
        UpdateProfiles(profile.Id);
        NameInput.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var profile = ReadProfile();
            profile.Validate();
            var updated = profiles.Where(item => item.Id != profile.Id).Append(profile)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            ProfileStore.Save(updated);
            profiles.Clear();
            profiles.AddRange(updated);
            NameInput.Text = profile.Name;
            UpdateProfiles(profile.Id);
            Log($"已保存连接 {profile.Name}。");
        }
        catch (Exception ex)
        {
            ShowProblem(ex.Message);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SavedProfiles.SelectedItem is not Profile selected)
            return;
        if (MessageBox.Show(this, $"删除已保存的连接“{selected.Name}”？", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            var updated = profiles.Where(profile => profile.Id != selected.Id).ToList();
            ProfileStore.Save(updated);
            profiles.Clear();
            profiles.AddRange(updated);
            var next = profiles.FirstOrDefault() ?? new Profile();
            DisplayProfile(next);
            UpdateProfiles(next.Id);
        }
        catch (Exception ex)
        {
            ShowProblem(ex.Message);
        }
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (ConfigFields is not null && ManualFields is not null)
            ShowEndpointFields();
    }

    private void ShowEndpointFields()
    {
        ConfigFields.Visibility = ConfigMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ManualFields.Visibility = ConfigMode.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshAliases(string? selected = null)
    {
        var current = selected ?? AliasInput.Text;
        try
        {
            AliasInput.ItemsSource = HostCatalog.Read(ConfigInput.Text.Trim());
        }
        catch (Exception ex)
        {
            AliasInput.ItemsSource = null;
            Log("无法读取 SSH 别名。 " + ex.Message);
        }
        AliasInput.Text = current;
    }

    private void Config_LostFocus(object sender, RoutedEventArgs e) => RefreshAliases();
    private void RefreshAliases_Click(object sender, RoutedEventArgs e) => RefreshAliases();

    private void BrowseConfig_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 OpenSSH 配置文件",
            InitialDirectory = Path.GetDirectoryName(Profile.DefaultConfig),
            Filter = "所有文件|*.*"
        };
        if (dialog.ShowDialog(this) == true)
        {
            ConfigInput.Text = dialog.FileName;
            RefreshAliases("");
        }
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 OpenSSH 私钥",
            InitialDirectory = Path.GetDirectoryName(Profile.DefaultConfig),
            Filter = "所有文件|*.*"
        };
        if (dialog.ShowDialog(this) == true)
            KeyInput.Text = dialog.FileName;
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        PreviewButton.IsEnabled = false;
        try
        {
            var preview = await SshSession.PreviewAsync(ReadProfile(), CancellationToken.None);
            MessageBox.Show(this, preview, "生效的 SSH 参数", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowProblem(ex.Message);
        }
        finally
        {
            PreviewButton.IsEnabled = true;
        }
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => StartConnection();

    private void StartConnection()
    {
        if (lifetime is not null || exiting)
            return;
        Profile profile;
        try
        {
            profile = ReadProfile();
            profile.Validate();
        }
        catch (Exception ex)
        {
            ShowWindow();
            ShowProblem(ex.Message);
            return;
        }

        configureCurrent = profile.ConfigureCodex;
        lifetime = new CancellationTokenSource();
        SetRunning(true);
        connectionTask = RunConnectionAsync(profile, lifetime);
    }

    private async Task RunConnectionAsync(Profile profile, CancellationTokenSource source)
    {
        var token = source.Token;
        var retries = 0;
        var connectedBefore = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                SshSession? session = null;
                var allowRetry = true;
                try
                {
                    SetStatus("正在连接", $"检查本地端口 {profile.LocalPort} 并建立 SSH 转发。");
                    await SshSession.CheckLocalProxyAsync(profile.LocalPort, token);
                    session = await SshSession.ConnectAsync(profile, Log, token);
                    var check = await session.SendAsync("CHECK", token);
                    if (check.Status is "unsafe" or "error")
                    {
                        allowRetry = false;
                        throw new InvalidOperationException(check.Message);
                    }
                    Log(check.Message);

                    var configuration = await session.SendAsync(configureCurrent ? "APPLY" : "RESTORE", token);
                    ReportConfiguration(configuration);
                    active = session;
                    connectedBefore = true;
                    retries = 0;
                    ShowConnectionStatus(check);
                    SetOperationButtons();
                    await session.Completion.WaitAsync(token);
                    Log("SSH 连接已结束。");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus("连接失败", ex is TimeoutException ? "连接或远端操作超时。请查看日志。" : ex.Message);
                    Log(ex.Message);
                }
                finally
                {
                    active = null;
                    SetOperationButtons();
                    if (session is not null)
                    {
                        try
                        {
                            await session.DisposeAsync();
                        }
                        catch (Exception ex)
                        {
                            Log("结束 SSH 时出错。 " + ex.Message);
                        }
                    }
                }

                if (!allowRetry || !connectedBefore || !profile.Reconnect || token.IsCancellationRequested)
                    break;
                var seconds = Math.Min(30, 2 << Math.Min(retries++, 4));
                SetStatus("等待重连", $"{seconds} 秒后重试。");
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A user disconnect can also cancel the retry delay.
        }
        finally
        {
            if (token.IsCancellationRequested)
                SetStatus("已断开", "远程 Codex 配置保留在服务器。需要撤销时，可取消勾选后重新连接。");
            else if (StatusLabel.Text != "连接失败")
                SetStatus("已断开", "SSH 连接已结束。");
            lifetime = null;
            source.Dispose();
            SetRunning(false);
        }
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await StopConnectionAsync();

    private async Task StopConnectionAsync()
    {
        lifetime?.Cancel();
        if (connectionTask is not null)
            await connectionTask;
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        await WithActiveSessionAsync(async (session, cancellation) =>
        {
            var check = await session.SendAsync("CHECK", cancellation);
            Log(check.Message);
            ShowConnectionStatus(check);
            if (check.Status == "unsafe")
            {
                Log("监听地址检测失败，关闭隧道。");
                lifetime?.Cancel();
            }
        });
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        await WithActiveSessionAsync(async (session, cancellation) =>
        {
            var reply = await session.SendAsync("RESTORE", cancellation);
            ReportConfiguration(reply);
            if (reply.Status != "error")
            {
                configureCurrent = false;
                CodexOnlyInput.IsChecked = false;
            }
        });
    }

    private async Task WithActiveSessionAsync(Func<SshSession, CancellationToken, Task> operation)
    {
        if (active is not { } session || lifetime is not { } source || operationInProgress)
            return;
        operationInProgress = true;
        SetOperationButtons();
        try
        {
            await operation(session, source.Token);
        }
        catch (OperationCanceledException)
        {
            // Connection stopped during the operation.
        }
        catch (Exception ex)
        {
            ShowProblem(ex.Message);
        }
        finally
        {
            operationInProgress = false;
            SetOperationButtons();
        }
    }

    private void ReportConfiguration(RemoteReply reply)
    {
        var message = reply.Status switch
        {
            "changed" => $"已更新 {reply.Message}。请在远程 VS Code 执行 Developer: Reload Window。",
            "error" => "Codex 配置操作失败。 " + reply.Message,
            _ => reply.Message
        };
        Log(message);
        if (reply.Status == "error")
            ShowProblem(message);
    }

    private void ShowConnectionStatus(RemoteReply check)
    {
        SetStatus(check.Status == "ok" ? "隧道已建立 · HTTPS 测试通过" : "隧道已建立 · HTTPS 待验证", check.Message);
    }

    private void SetStatus(string title, string detail)
    {
        StatusLabel.Text = title;
        StatusDetail.Text = detail;
    }

    private void SetRunning(bool running)
    {
        SettingsPanel.IsEnabled = !running;
        ProfileBar.IsEnabled = !running;
        ConnectButton.IsEnabled = !running;
        DisconnectButton.IsEnabled = running;
        trayConnect.Enabled = !running;
        trayDisconnect.Enabled = running;
        SetOperationButtons();
    }

    private void SetOperationButtons()
    {
        CheckButton.IsEnabled = RestoreButton.IsEnabled = active is not null && !operationInProgress;
    }

    private void Log(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Log(text));
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (LogView.Text.Length > 28000)
            LogView.Text = LogView.Text[^16000..];
        LogView.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
        LogView.ScrollToEnd();
    }

    private void ShowProblem(string message)
    {
        Log(message);
        MessageBox.Show(IsVisible ? this : null, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting)
            return;
        e.Cancel = true;
        Hide();
    }

    private async Task ExitAsync()
    {
        if (exiting)
            return;
        exiting = true;
        await StopConnectionAsync();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        appIcon?.Dispose();
        Application.Current.Shutdown();
    }
}
