# Codex SSH Proxy

Windows x64 托盘 App，通过 OpenSSH 把 Windows 上已有的 HTTP 或混合代理转发给 Linux 服务器。

## 使用

1. 运行 dist\CodexSshProxy.exe，启动 Windows 上的 HTTP 或混合代理。
2. 选择「从 SSH 配置选择」，从下拉框选择一个 Host 别名。自定义的 config 可以用「浏览」选取。也可以选择「手动填写」，输入服务器 IP 或域名、SSH 登录端口和远端用户名。需要指定私钥时，可以选本地文件。
3. 填写 Windows 本地代理端口和 Linux 远端监听端口。例如本地 7892、远端 17892。SSH 登录端口单独设置。点「保存」可以复用整套参数。
4. 如果要为远端 Codex 配置代理，勾选「仅为远程 Codex 配置代理」，再点「连接」。默认使用远端 CODEX_HOME 或 ~/.codex。如果 VS Code 扩展另设了目录，在 App 里填写该目录。SSH 用户应与运行 Codex 扩展的用户一致。
5. 隧道建立后，在 VS Code 的远程窗口执行 Developer: Reload Window，再打开 Codex 检查账户和对话。App 的 HTTPS 测试通过代表代理链路可用。最终登录和对话需要在 Codex 中验证。

关闭窗口会继续在托盘运行。可以从托盘断开连接或退出。异常断开后可自动重连，手动断开会结束重连。

## 恢复 Codex 设置

连接时可以点「恢复 Codex 配置」，或者先断开，再取消勾选「仅为远程 Codex 配置代理」并连接。操作只删除 App 写入的管理块。原文件的其他设置和曾经自行配置的代理项仍会生效。首次添加管理块前会备份已有 .env，备份留在同目录下。恢复后重载远程 VS Code。

手动断开或退出时，远端 .env 保留，以便下次连接继续使用。断开期间远端代理入口不可用。远端监听限于服务器回环接口，同机其他程序仍可主动使用该端口。Codex 启动的子进程可通过 Codex 的 shell_environment_policy 配置排除代理变量。

## 运行依赖

- Windows 的 OpenSSH Client。
- Linux 远端允许 SSH 远程端口转发和执行命令，并提供 sh、ss、awk、flock 等工具。远端 curl 用于 HTTPS 检测。
- 本地代理提供 HTTP CONNECT。SSH 转发传递 TCP 字节流，直接填写 SOCKS-only 端口会导致 HTTPS 检测失败。
- 首次连接可按 OpenSSH 的提示核对服务器指纹。连接使用本地私钥、ssh-agent 或 OpenSSH 提供的凭据提示。App 不保存密码。
- 已保存的本地连接位于 %LOCALAPPDATA%\CodexSshProxy\profiles.json。

## 构建

安装 .NET 10 SDK 后，在项目目录运行 .\Build.ps1。也可以传入 -Dotnet 指向已有的 dotnet.exe。发布文件输出到 dist，其中的 runtime 目录包含 .NET 运行时。移动或分发 App 时请保留整个 dist 目录。
