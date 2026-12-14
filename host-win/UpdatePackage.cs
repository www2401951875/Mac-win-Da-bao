using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record UpdateOffer(string From, string FromFingerprint, string Version, string Fingerprint,
    string Summary, string[] Details, long Size, string Sha256);
internal sealed record UpdateFile(string Path, string? Before, string? After);

internal sealed class UpdatePackage(string root, HostConfig config)
{
    private readonly string appRoot = Path.GetDirectoryName(root)!;
    private readonly string pending = Path.Combine(root, ".update-pending");
    private readonly string retired = Path.Combine(root, ".update-retired");
    private readonly HashSet<string> hostFiles = new(config.HostFiles, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> allowedDirs = new(config.AllowedDirs, StringComparer.Ordinal);
    private readonly HashSet<string> allowedFiles = new(config.AllowedFiles, StringComparer.Ordinal);
    private string Journal => Path.Combine(pending, "changes.json");
    public bool InProgress => File.Exists(Journal);

    public bool IsHostPath(string path, out string fileName)
    {
        if (path.StartsWith("host/", StringComparison.Ordinal))
        {
            var candidate = path.Substring(5);
            if (!candidate.Contains('/') && !candidate.Contains('\\') && hostFiles.Contains(candidate))
            {
                fileName = candidate;
                return true;
            }
        }
        fileName = "";
        return false;
    }

    public UpdateFile[] HostChanges(UpdateFile[] files) =>
        files.Where(file => IsHostPath(file.Path, out _)).ToArray();

    public UpdateOffer Verify(byte[] envelope, string version, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(config.PublicKeyPem))
            throw new InvalidOperationException("未配置更新公钥。");
        using var json = JsonDocument.Parse(envelope);
        var body = json.RootElement.GetProperty("body").GetBytesFromBase64();
        var signature = json.RootElement.GetProperty("signature").GetBytesFromBase64();
        using var key = ECDsa.Create();
        key.ImportFromPem(config.PublicKeyPem);
        if (!key.VerifyData(body, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("更新签名无效。");
        var offer = JsonSerializer.Deserialize<UpdateOffer>(body)!;
        if (offer.From != version || offer.FromFingerprint != fingerprint ||
            Version.Parse(offer.Version) <= Version.Parse(version) || offer.Size <= 0)
            throw new InvalidDataException("更新与本机版本不匹配。");
        return offer;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private string Target(string path)
    {
        if (IsHostPath(path, out var hostName))
        {
            var hostTarget = Path.Combine(appRoot, hostName);
            if ((File.Exists(hostTarget) || Directory.Exists(hostTarget)) &&
                File.GetAttributes(hostTarget).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("无法更新链接文件。");
            return hostTarget;
        }
        var parts = path.Split('/');
        if (parts.Any(p => p is "" or "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
            p.Contains(':') || p.Contains('\\') || p.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) ||
            !(allowedDirs.Contains(parts[0]) || allowedFiles.Contains(path) ||
              path.StartsWith("output/reports/releases/", StringComparison.Ordinal)) ||
            config.ExcludedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("更新包含非程序路径。");
        var target = root;
        foreach (var part in parts)
        {
            target = Path.Combine(target, part);
            if ((File.Exists(target) || Directory.Exists(target)) &&
                File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("无法更新链接文件。");
        }
        return target;
    }

    public UpdateFile[] Prepare(string zip, UpdateOffer offer)
    {
        if (new FileInfo(zip).Length != offer.Size || Hash(zip) != offer.Sha256)
            throw new InvalidDataException("下载文件校验失败，请重新下载。");
        if (InProgress) throw new InvalidOperationException("请重启以恢复上次更新。");
        if (Directory.Exists(pending)) Directory.Delete(pending, true);
        Directory.CreateDirectory(pending);
        using var archive = ZipFile.OpenRead(zip);
        using var index = archive.GetEntry("changes.json")!.Open();
        var files = JsonSerializer.Deserialize<UpdateFile[]>(index)!;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var target = Target(file.Path);
            if (!names.Add(file.Path) || (File.Exists(target) ? Hash(target) : null) != file.Before)
                throw new InvalidDataException($"本机文件已改变，已取消更新：{file.Path}");
            if (file.After is null) continue;
            var next = IsHostPath(file.Path, out var hostName)
                ? Path.Combine(pending, "host-new", hostName)
                : Path.Combine(pending, "new", file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(next)!);
            archive.GetEntry("files/" + file.Path)!.ExtractToFile(next);
            if (Hash(next) != file.After) throw new InvalidDataException("更新内容校验失败。");
        }
        foreach (var name in new[] { config.VersionFile, "dist/" + config.VersionFile })
        {
            var checkPath = Path.Combine(pending, "new", name);
            if (!File.Exists(checkPath)) continue;
            using var info = JsonDocument.Parse(File.ReadAllBytes(checkPath));
            if (info.RootElement.GetProperty("fingerprint").GetString() != offer.Fingerprint ||
                info.RootElement.GetProperty("version").GetString() != offer.Version)
                throw new InvalidDataException("安装包版本有误。");
        }
        return files;
    }

    public void Apply(UpdateFile[] files)
    {
        if (Directory.Exists(retired)) Directory.Delete(retired, true);
        foreach (var file in files)
        {
            var target = Target(file.Path);
            if ((File.Exists(target) ? Hash(target) : null) != file.Before)
                throw new IOException("下载期间本机文件已改变，请重新检查。");
        }
        File.WriteAllBytes(Journal + ".tmp", JsonSerializer.SerializeToUtf8Bytes(files));
        File.Move(Journal + ".tmp", Journal);
        foreach (var file in files)
        {
            if (IsHostPath(file.Path, out _)) continue;
            var target = Target(file.Path);
            var backup = Path.Combine(pending, "old", file.Path);
            if (file.Before != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(target, backup);
            }
            if (file.After == null) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(Path.Combine(pending, "new", file.Path), target);
        }
    }

    public UpdateFile[] Rollback()
    {
        if (!InProgress) return Array.Empty<UpdateFile>();
        var files = JsonSerializer.Deserialize<UpdateFile[]>(File.ReadAllBytes(Journal))!;
        foreach (var file in files.Reverse())
        {
            if (IsHostPath(file.Path, out _)) continue;
            var target = Target(file.Path);
            var backup = Path.Combine(pending, "old", file.Path);
            if (File.Exists(backup)) File.Move(backup, target, true);
            else if (file.Before == null && File.Exists(target) && Hash(target) == file.After)
                File.Delete(target);
        }
        var hostChanges = HostChanges(files);
        if (hostChanges.Length > 0) return hostChanges;
        Commit();
        return Array.Empty<UpdateFile>();
    }

    public void WriteHostSwapScript(string scriptPath, int pid, string exePath, UpdateFile[] hostChanges, bool rollback)
    {
        static string Ps(string value) => "'" + value.Replace("'", "''") + "'";
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"try {{ Wait-Process -Id {pid} -Timeout 25 -ErrorAction SilentlyContinue }} catch {{}}");
        sb.AppendLine("Start-Sleep -Milliseconds 300");
        sb.AppendLine("function Move-WithRetry([string]$src, [string]$dst) {");
        sb.AppendLine("  $dir = Split-Path -Parent $dst");
        sb.AppendLine("  if ($dir -and !(Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }");
        sb.AppendLine("  for ($i = 0; $i -lt 15; $i++) {");
        sb.AppendLine("    try { Move-Item -LiteralPath $src -Destination $dst -Force; return }");
        sb.AppendLine("    catch { if ($i -eq 14) { throw }; Start-Sleep -Milliseconds 250 }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        var oldDir = Path.Combine(pending, "host-old");
        var newDir = Path.Combine(pending, "host-new");
        if (!rollback)
        {
            foreach (var file in hostChanges)
            {
                if (!IsHostPath(file.Path, out var name)) continue;
                var target = Path.Combine(appRoot, name);
                var oldPath = Path.Combine(oldDir, name);
                var newPath = Path.Combine(newDir, name);
                if (file.Before != null)
                    sb.AppendLine($"if (Test-Path -LiteralPath {Ps(target)}) {{ Move-WithRetry {Ps(target)} {Ps(oldPath)} }}");
                if (file.After != null)
                    sb.AppendLine($"if (Test-Path -LiteralPath {Ps(newPath)}) {{ Move-WithRetry {Ps(newPath)} {Ps(target)} }}");
            }
            sb.AppendLine($"Start-Process -FilePath {Ps(exePath)} -ArgumentList '--trial'");
        }
        else
        {
            foreach (var file in hostChanges.Reverse())
            {
                if (!IsHostPath(file.Path, out var name)) continue;
                var target = Path.Combine(appRoot, name);
                var oldPath = Path.Combine(oldDir, name);
                sb.AppendLine($"if (Test-Path -LiteralPath {Ps(oldPath)}) {{ Move-WithRetry {Ps(oldPath)} {Ps(target)} }}");
                if (file.Before == null)
                    sb.AppendLine($"elseif (Test-Path -LiteralPath {Ps(target)}) {{ Remove-Item -LiteralPath {Ps(target)} -Force }}");
            }
            sb.AppendLine($"if (Test-Path -LiteralPath {Ps(pending)}) {{ Remove-Item -LiteralPath {Ps(pending)} -Recurse -Force -ErrorAction SilentlyContinue }}");
            sb.AppendLine($"Start-Process -FilePath {Ps(exePath)}");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public void Commit()
    {
        Directory.Move(pending, retired);
        try { Directory.Delete(retired, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
