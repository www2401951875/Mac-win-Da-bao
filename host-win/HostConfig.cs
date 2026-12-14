using System.Text.Json;

internal sealed class HostConfig
{
    public string AppName { get; init; } = "DesktopApp";
    public string MutexName { get; init; } = @"Local\DesktopApp.Windows";
    public int DevUiPort { get; init; } = 5173;
    public int DevApiPort { get; init; } = 8787;
    public int InstalledUiPort { get; init; } = 15173;
    public int InstalledApiPort { get; init; } = 18887;
    public string UiReadyPath { get; init; } = "/api/desktop-runtime";
    public string DevUiReadyPath { get; init; } = "/api/app-version";
    public string ApiReadyPath { get; init; } = "/api/health";
    public string StartEntry { get; init; } = "scripts/start-studio.mjs";
    public string[] StartArgs { get; init; } = ["--no-open"];
    public string UpdateRepo { get; init; } = "";
    public string TagPrefix { get; init; } = "app-win";
    public string PublicKeyPem { get; init; } = "";
    public string[] HostFiles { get; init; } = Array.Empty<string>();
    public string[] AllowedDirs { get; init; } = ["dist", "src", "scripts", "server", "modules", "public", "node_modules", "docs"];
    public string[] AllowedFiles { get; init; } = ["app-version.json", "app-release-history.json", "package.json", "package-lock.json", "index.html", "vite.config.ts"];
    public string[] ExcludedPrefixes { get; init; } = ["public/videos/", "public/cache/"];
    public string VersionFile { get; init; } = "app-version.json";

    public static HostConfig Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "desktop-host.json");
        if (!File.Exists(path)) return new HostConfig();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(path), options) ?? new HostConfig();
    }
}
