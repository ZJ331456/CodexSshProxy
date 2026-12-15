using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexSshProxy;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        if (Environment.GetEnvironmentVariable(SshSession.AskPassFlag) == "1" && e.Args.Length > 0)
        {
            HandleAskPass(string.Join(' ', e.Args));
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void HandleAskPass(string prompt)
    {
        string? response;
        if (Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") == "confirm" ||
            prompt.Contains("continue connecting", StringComparison.OrdinalIgnoreCase))
        {
            var result = MessageBox.Show(prompt, "OpenSSH 主机确认", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No);
            response = result == MessageBoxResult.Yes ? "yes" : null;
        }
        else
        {
            response = ReadPassword(prompt);
        }

        if (response is null)
        {
            Shutdown(1);
            return;
        }

        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        output.NewLine = "\n";
        output.WriteLine(response);
        output.Flush();
        Shutdown(0);
    }

    private static string? ReadPassword(string prompt)
    {
        var password = new PasswordBox { Margin = new Thickness(0, 12, 0, 16), MinHeight = 32, FontSize = 15 };
        var label = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确认", IsDefault = true, MinWidth = 88, Padding = new Thickness(10, 6, 10, 6) };
        var cancel = new Button
        {
            Content = "取消", IsCancel = true, MinWidth = 88,
            Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(8, 0, 0, 0)
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var content = new StackPanel { Margin = new Thickness(24) };
        content.Children.Add(label);
        content.Children.Add(password);
        content.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "OpenSSH 身份验证", Width = 515, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = content,
            ResizeMode = ResizeMode.NoResize, Topmost = true,
            Background = Brushes.White, FontFamily = new FontFamily("Segoe UI")
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => password.Focus();
        return dialog.ShowDialog() == true ? password.Password : null;
    }
}
