using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexSshProxy;

internal sealed record RemoteReply(string Status, string Message);

internal sealed class SshSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly string tag;
    private readonly Action<string> log;
    private readonly Task readOutput;
    private readonly Task readError;
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> forwarded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object responseLock = new();
    private TaskCompletionSource<RemoteReply>? response;
    private string? awaitingCommand;
    private string lastError = "";

    private static readonly string SshPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
    private static readonly string RemoteHelper = ReadHelper();
    public const string AskPassFlag = "CODEX_SSH_PROXY_ASKPASS";

    private SshSession(Process process, string tag, Action<string> log)
    {
        this.process = process;
        this.tag = tag;
        this.log = log;
        readOutput = ReadOutputAsync();
        readError = ReadErrorAsync();
        Completion = WaitForExitAsync();
    }

    public Task<int> Completion { get; }

    public static async Task<string> PreviewAsync(Profile profile, CancellationToken cancellation)
    {
        var config = await ReadEffectiveAsync(profile, cancellation);
        var interesting = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "hostname", "port", "user", "proxyjump", "proxycommand", "identityfile", "remoteforward"
        };
        return string.Join(Environment.NewLine, config.Where(line => interesting.Contains(Keyword(line))));
    }

    public static async Task<SshSession> ConnectAsync(Profile profile, Action<string> log, CancellationToken cancellation)
    {
        var config = await ReadEffectiveAsync(profile, cancellation);
        var bind = $"127.0.0.1:{profile.RemotePort}";
        var target = $"127.0.0.1:{profile.LocalPort}";
        var effectiveBind = $"[127.0.0.1]:{profile.RemotePort}";
        var effectiveTarget = $"[127.0.0.1]:{profile.LocalPort}";
        var hasForward = false;
        foreach (var line in config.Where(line => Keyword(line) == "remoteforward"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            var listen = parts[1];
            if (!listen.EndsWith(":" + profile.RemotePort, StringComparison.Ordinal) &&
                listen != profile.RemotePort.ToString())
                continue;
            if ((listen == bind || listen == effectiveBind) && parts.Length == 3 &&
                (parts[2] == target || parts[2] == effectiveTarget))
            {
                hasForward = true;
                continue;
            }

            throw new InvalidOperationException("SSH 配置已有同端口的 RemoteForward。请换一个远端监听端口，或统一转发配置。");
        }

        var commonOptions = SessionOptions();
        var tag = "CSP-" + Guid.NewGuid().ToString("N");
        var command = "sh -c " + ShellQuote(RemoteHelper) + " sh " + ShellQuote(tag) + " " +
                      profile.RemotePort + " " + ShellQuote(profile.CodexDirectory);
        var args = new List<string>(commonOptions) { "-v" };
        if (!hasForward)
            args.AddRange(["-R", bind + ":" + target]);
        args.AddRange(EndpointArgs(profile));
        args.Add(command);
        log($"转发：远端 {bind} → 本地 {target}");

        var startInfo = StartInfo(args);
        startInfo.Environment[AskPassFlag] = "1";
        startInfo.Environment["SSH_ASKPASS"] = Environment.ProcessPath!;
        startInfo.Environment["SSH_ASKPASS_REQUIRE"] = "force";
        var ssh = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 OpenSSH。");
        ssh.StandardInput.NewLine = "\n"; ssh.StandardInput.AutoFlush = true;
        var session = new SshSession(ssh, tag, log);
        try
        {
            await session.FinishConnectingAsync(cancellation);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public static async Task CheckLocalProxyAsync(int port, CancellationToken cancellation)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await client.ConnectAsync("127.0.0.1", port, timeout.Token);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException($"Windows 本地端口 127.0.0.1:{port} 无法连接。请检查代理是否已启动。");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException($"连接 Windows 本地代理 127.0.0.1:{port} 超时。");
        }
    }

    private async Task FinishConnectingAsync(CancellationToken cancellation)
    {
        var handshake = Task.WhenAll(ready.Task, forwarded.Task);
        var winner = await Task.WhenAny(handshake, Completion).WaitAsync(TimeSpan.FromMinutes(3), cancellation);
        if (winner == Completion)
        {
            var detail = lastError.Length > 0 ? lastError : $"退出代码 {await Completion}";
            throw new InvalidOperationException("SSH 转发未建立。 " + detail);
        }
        await handshake;
    }

    public async Task<RemoteReply> SendAsync(string command, CancellationToken cancellation)
    {
        var pending = new TaskCompletionSource<RemoteReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (responseLock)
        {
            if (response is not null)
                throw new InvalidOperationException("已有远程操作正在进行。");
            awaitingCommand = command;
            response = pending;
        }

        try
        {
            if (Completion.IsCompleted)
                throw new InvalidOperationException("SSH 连接已断开。");
            await process.StandardInput.WriteLineAsync(command.AsMemory(), cancellation);
            var winner = await Task.WhenAny(pending.Task, Completion).WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            if (winner == Completion)
                throw new InvalidOperationException("远程操作期间 SSH 已断开。 " + lastError);
            return await pending.Task;
        }
        finally
        {
            lock (responseLock)
            {
                awaitingCommand = null;
                response = null;
            }
        }
    }

    private async Task ReadOutputAsync()
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            var parts = line.Split('\t', 4);
            if (parts.Length != 4 || parts[0] != tag)
            {
                log(line);
                continue;
            }

            if (parts[1] == "READY")
            {
                ready.TrySetResult(true);
                continue;
            }

            lock (responseLock)
            {
                if (parts[1] == awaitingCommand)
                    response?.TrySetResult(new RemoteReply(parts[2], parts[3]));
            }
        }
    }

    private async Task ReadErrorAsync()
    {
        var readingCommand = false;
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            if (line.Contains("remote forward success for:", StringComparison.OrdinalIgnoreCase))
                forwarded.TrySetResult(true);

            var isDebug = line.StartsWith("debug", StringComparison.Ordinal);
            if (isDebug)
                readingCommand = line.StartsWith("debug1: Sending command:", StringComparison.Ordinal);
            if (readingCommand)
                continue;

            if (!isDebug || line.Contains("remote forward", StringComparison.OrdinalIgnoreCase))
            {
                lastError = line;
                log(line);
            }
        }
    }

    private async Task<int> WaitForExitAsync()
    {
        await process.WaitForExitAsync();
        await Task.WhenAll(readOutput, readError);
        return process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited)
        {
            try
            {
                process.StandardInput.Close();
                await Completion.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
        try
        {
            await Completion;
        }
        finally
        {
            process.Dispose();
        }
    }

    private static async Task<string[]> ReadEffectiveAsync(Profile profile, CancellationToken cancellation)
    {
        profile.Validate();
        var args = new List<string>(SessionOptions()) { "-G" };
        args.AddRange(EndpointArgs(profile));
        using var ssh = Process.Start(StartInfo(args)) ?? throw new InvalidOperationException("无法启动 OpenSSH。");
        var output = ssh.StandardOutput.ReadToEndAsync(cancellation);
        var errors = ssh.StandardError.ReadToEndAsync(cancellation);
        try
        {
            await ssh.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            if (ssh.ExitCode != 0)
                throw new InvalidOperationException((await errors).Trim());
            return (await output).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        }
        finally
        {
            if (!ssh.HasExited)
                ssh.Kill(entireProcessTree: true);
        }
    }

    private static string Keyword(string line) => line.Split(' ', 2)[0];

    private static List<string> SessionOptions() => [
        "-T", "-o", "ExitOnForwardFailure=yes",
        "-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=3",
        "-o", "ConnectTimeout=15", "-o", "ConnectionAttempts=1",
        "-o", "ForkAfterAuthentication=no", "-o", "ControlMaster=no",
        "-o", "ControlPath=none", "-o", "ClearAllForwardings=no",
        "-o", "RemoteCommand=none", "-o", "SessionType=default",
        "-o", "BatchMode=no"
    ];

    private static IEnumerable<string> EndpointArgs(Profile profile)
    {
        if (profile.UseConfig)
        {
            return profile.ConfigFile.Equals(Profile.DefaultConfig, StringComparison.OrdinalIgnoreCase)
                ? [profile.Alias]
                : ["-F", profile.ConfigFile, profile.Alias];
        }

        var args = new List<string> { "-F", "none", "-p", profile.SshPort.ToString(), "-l", profile.User };
        if (profile.Identity.Length > 0)
            args.AddRange(["-i", profile.Identity]);
        args.Add(profile.Host);
        return args;
    }

    private static ProcessStartInfo StartInfo(IEnumerable<string> args)
    {
        if (!File.Exists(SshPath))
            throw new InvalidOperationException("找不到 Windows OpenSSH 客户端。请在 Windows 可选功能中启用它。");
        var options = new ProcessStartInfo(SshPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            options.ArgumentList.Add(arg);
        return options;
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\"'\"'") + "'";

    private static string ReadHelper()
    {
        using var resource = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("CodexSshProxy.remote-helper.sh")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }
}
