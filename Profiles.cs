using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexSshProxy;

internal sealed record Profile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public bool UseConfig { get; init; } = true;
    public string ConfigFile { get; init; } = DefaultConfig;
    public string Alias { get; init; } = "";
    public string Host { get; init; } = "";
    public string User { get; init; } = "";
    public int SshPort { get; init; } = 22;
    public string Identity { get; init; } = "";
    public int LocalPort { get; init; } = 7892;
    public int RemotePort { get; init; } = 17892;
    public bool ConfigureCodex { get; init; } = true;
    public string CodexDirectory { get; init; } = "";
    public bool Reconnect { get; init; } = true;

    public static string DefaultConfig => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    public override string ToString() => Name;

    public void Validate()
    {
        var destination = UseConfig ? Alias : Host;
        if (!Regex.IsMatch(destination, @"^[\p{L}\p{N}_:][\p{L}\p{N}_.:%~-]*$") ||
            destination.StartsWith("--", StringComparison.Ordinal))
            throw new InvalidOperationException("请输入有效的 SSH 别名、IP 或域名。");
        if (!UseConfig && !Regex.IsMatch(User, @"^[\p{L}\p{N}_][\p{L}\p{N}_.-]*\$?$"))
            throw new InvalidOperationException("请输入远程 SSH 用户名。");
        if (UseConfig && !File.Exists(ConfigFile))
            throw new InvalidOperationException("请选择一个存在的 SSH 配置文件。");
        if (!UseConfig && Identity.Length > 0 && !File.Exists(Identity))
            throw new InvalidOperationException("所选的 SSH 私钥文件不存在。");
        if (new[] { LocalPort, RemotePort, SshPort }.Any(p => p is < 1 or > 65535))
            throw new InvalidOperationException("端口应在 1 到 65535 之间。");
        if (CodexDirectory.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            (CodexDirectory.Length > 0 && !CodexDirectory.StartsWith('/') &&
             !CodexDirectory.StartsWith("~/", StringComparison.Ordinal)))
            throw new InvalidOperationException("远端 Codex 目录请输入 Linux 绝对路径，或使用 ~/ 开头。");
    }
}

internal static class ProfileStore
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexSshProxy");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "profiles.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static List<Profile> Load() =>
        File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(FilePath), Options) ?? [] : [];

    public static void Save(IReadOnlyList<Profile> profiles)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(profiles, Options));
            File.Move(temporary, FilePath, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

internal static partial class HostCatalog
{
    private static readonly string UserSshDirectory = Path.GetDirectoryName(Profile.DefaultConfig)!;

    [GeneratedRegex("""(?:"([^"]*)"|([^\s="]+))""")]
    private static partial Regex Tokens();

    public static IReadOnlyList<string> Read(string configFile)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(configFile, visited, aliases);
        return aliases.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void Visit(string file, HashSet<string> visited, HashSet<string> aliases)
    {
        if (!File.Exists(file) || !visited.Add(Path.GetFullPath(file)))
            return;

        foreach (var line in File.ReadLines(file))
        {
            var tokens = Tokens().Matches(line)
                .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
                .TakeWhile(t => !t.StartsWith('#')).ToArray();
            if (tokens.Length < 2)
                continue;

            if (tokens[0].Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var token in tokens.Skip(1))
                {
                    if (token.IndexOfAny(['*', '?', '!', '[']) < 0)
                        aliases.Add(token);
                }
            }
            else if (tokens[0].Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var token in tokens.Skip(1))
                foreach (var include in ExpandInclude(token))
                    Visit(include, visited, aliases);
            }
        }
    }

    private static IEnumerable<string> ExpandInclude(string token)
    {
        token = token.Replace('/', Path.DirectorySeparatorChar);
        if (token.StartsWith("~\\", StringComparison.Ordinal))
            token = Path.Combine(Path.GetDirectoryName(UserSshDirectory)!, token[2..]);
        var absolute = Path.IsPathRooted(token) ? token : Path.Combine(UserSshDirectory, token);
        var root = Path.GetPathRoot(absolute)!;
        IEnumerable<string> candidates = [root];
        foreach (var segment in absolute[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates = candidates.SelectMany(dir => ExpandSegment(dir, segment)).ToArray();
        }

        return candidates;
    }

    private static IEnumerable<string> ExpandSegment(string dir, string segment)
    {
        if (segment.IndexOfAny(['*', '?']) < 0)
            return [Path.Combine(dir, segment)];
        return Directory.Exists(dir)
            ? Directory.EnumerateFileSystemEntries(dir, segment).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            : [];
    }
}
