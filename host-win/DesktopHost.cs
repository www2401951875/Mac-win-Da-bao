using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal sealed partial class DesktopHost : Form
{
    private static readonly HostConfig Config = HostConfig.Load();
    private static readonly string InstalledRoot = Path.Combine(AppContext.BaseDirectory, "Workbench");
    private static readonly bool Installed = File.Exists(Path.Combine(InstalledRoot, Config.VersionFile))
        || File.Exists(Path.Combine(InstalledRoot, ".update-pending", "changes.json"));
    private static readonly Uri Editor = new($"http://127.0.0.1:{(Installed ? Config.InstalledUiPort : Config.DevUiPort)}/");
    private static readonly Uri ApiHealth = new($"http://127.0.0.1:{(Installed ? Config.InstalledApiPort : Config.DevApiPort)}{Config.ApiReadyPath}");
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };
    private readonly CancellationTokenSource closing = new();
    private readonly Label status = new()
    {
        Text = $"正在启动 {Config.AppName}…",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        BackColor = Color.FromArgb(14, 15, 18),
        ForeColor = Color.FromArgb(200, 205, 214)
    };
    private readonly WebView2 web = new() { Dock = DockStyle.Fill, Visible = false };
    private Process? service;
    private readonly string logPath;
    private string? fingerprint;
    private bool showingSplash;

    private DesktopHost()
    {
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Config.AppName);
        Directory.CreateDirectory(appData);
        logPath = Path.Combine(appData, "desktop.log");
        LoadUpdatePrefs();
        web.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(appData, "WebView2")
        };
        Text = Config.AppName;
        BackColor = Color.FromArgb(14, 15, 18);
        StartPosition = FormStartPosition.CenterScreen;
        var screen = Screen.PrimaryScreen?.WorkingArea.Size ?? new Size(1440, 900);
        ClientSize = new Size(Math.Min(1440, screen.Width - 48), Math.Min(900, screen.Height - 64));
        Controls.Add(web);
        Controls.Add(status);
        Shown += async (_, _) => await StartAsync();
    }

    [STAThread]
    private static void Main()
    {
        var first = true;
        using var instance = Installed ? new Mutex(true, Config.MutexName, out first) : null;
        if (Installed && !first) return;
        ApplicationConfiguration.Initialize();
        using var window = new DesktopHost();
        Application.Run(window);
        if (window.restarting)
        {
            instance?.ReleaseMutex();
            instance?.Dispose();
            if (!string.IsNullOrEmpty(window.pendingSwapScript))
            {
                Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{window.pendingSwapScript}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, window.trial ? "--trial" : "") { UseShellExecute = true });
            }
        }
    }

    private bool trial;
    private async Task StartAsync()
    {
        try
        {
            var token = closing.Token;
            var root = Installed ? InstalledRoot : FindWorkspace();
            if (Installed)
            {
                trial = updates.InProgress && Environment.GetCommandLineArgs().Contains("--trial");
                if (updates.InProgress && !trial)
                {
                    var hostRollback = updates.Rollback();
                    if (hostRollback.Length > 0)
                    {
                        var script = Path.Combine(Path.GetDirectoryName(logPath)!, "rollback-host.ps1");
                        updates.WriteHostSwapScript(script, Environment.ProcessId, Application.ExecutablePath, hostRollback, rollback: true);
                        pendingSwapScript = script;
                        RestartDesktop();
                        return;
                    }
                }
                if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(endpoint => endpoint.Port == Editor.Port || endpoint.Port == ApiHealth.Port))
                    throw new InvalidOperationException($"{Config.AppName} 的本地服务端口已被占用，请关闭占用程序后再启动。");
                using var versionDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, Config.VersionFile)));
                this.version = versionDoc.RootElement.GetProperty("version").GetString()!;
                fingerprint = versionDoc.RootElement.GetProperty("fingerprint").GetString();
                if (string.IsNullOrEmpty(fingerprint)) throw new InvalidDataException("安装包版本信息不完整。");
            }

            await web.EnsureCoreWebView2Async();
            token.ThrowIfCancellationRequested();
            web.DefaultBackgroundColor = Color.FromArgb(14, 15, 18);
            web.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (showingSplash && (e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                    || e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
                    return;
                e.Cancel = !Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)
                    || target.Scheme != Editor.Scheme || target.Host != Editor.Host || target.Port != Editor.Port;
            };
            web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            web.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                if (!showingSplash && Installed) PushUpdateState();
            };

            var splashPath = Path.Combine(AppContext.BaseDirectory, "Splash.html");
            if (File.Exists(splashPath))
            {
                showingSplash = true;
                web.Visible = true;
                status.Visible = false;
                web.NavigateToString(File.ReadAllText(splashPath));
            }

            if (Installed || !await IsReady(token))
                StartService(root);

            await PushSplashAsync("正在启动本地工作台", 24, "BOOT", $"启动 {Config.AppName} 工作台与本地服务");

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            var progress = 28;
            while (!await IsReady(startup.Token))
            {
                if (service?.HasExited == true)
                    throw new InvalidOperationException($"后台启动提前退出（{service.ExitCode}）。");
                progress = Math.Min(88, progress + 4);
                await PushSplashAsync(progress >= 60 ? "正在连接本地服务" : "正在启动本地工作台", progress, "SERVICE", "等待工作台与本地服务就绪");
                await Task.Delay(300, startup.Token);
            }

            if (showingSplash)
            {
                await PushSplashDoneAsync();
                await Task.Delay(140, startup.Token);
                showingSplash = false;
            }
            if (Installed) web.CoreWebView2.WebMessageReceived += UpdateMessage;
            web.Source = Editor;
            if (trial)
            {
                while (await web.CoreWebView2.ExecuteScriptAsync("!!document.querySelector('#root > *') && document.body.innerText.length > 10").WaitAsync(startup.Token) != "true")
                    await Task.Delay(300, startup.Token);
                updates.Commit();
                trial = false;
            }
            status.Visible = false;
            web.Visible = true;
            if (Installed) _ = CheckUpdatesAsync(false);
        }
        catch (Exception) when (closing.IsCancellationRequested) { }
        catch (Exception error)
        {
            showingSplash = false;
            if (trial)
            {
                trial = false;
                AppendLog(error.ToString());
                MessageBox.Show(this, "新版本启动失败，即将恢复上一版。", Config.AppName);
                var hostRollback = updates.Rollback();
                if (hostRollback.Length > 0)
                {
                    var script = Path.Combine(Path.GetDirectoryName(logPath)!, "rollback-host.ps1");
                    updates.WriteHostSwapScript(script, Environment.ProcessId, Application.ExecutablePath, hostRollback, rollback: true);
                    pendingSwapScript = script;
                }
                RestartDesktop();
                return;
            }
            var message = error is OperationCanceledException ? "等待本地服务启动超时。" : error.Message;
            web.Visible = false;
            status.Visible = true;
            status.Text = $"{Config.AppName} 未能启动。\n\n{message}\n\n日志：{logPath}";
            AppendLog(error.ToString());
        }
    }

    private async Task PushSplashAsync(string stage, int progress, string tag, string detail)
    {
        if (!showingSplash || web.CoreWebView2 is null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new { stage, progress, tag, detail });
            await web.CoreWebView2.ExecuteScriptAsync($"window.desktopSplashUpdate && window.desktopSplashUpdate({payload});");
        }
        catch (Exception) { }
    }

    private async Task PushSplashDoneAsync()
    {
        if (!showingSplash || web.CoreWebView2 is null) return;
        try
        {
            await web.CoreWebView2.ExecuteScriptAsync("window.desktopSplashDone && window.desktopSplashDone();");
        }
        catch (Exception) { }
    }

    private static string FindWorkspace()
    {
        var entryRel = Config.StartEntry.Replace('/', Path.DirectorySeparatorChar);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, entryRel)))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException($"请将桌面程序放在已安装的 {Config.AppName} 项目目录内。");
    }

    private void StartService(string root)
    {
        var start = new ProcessStartInfo
        {
            FileName = "node.exe",
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Installed)
        {
            var runtime = Path.Combine(AppContext.BaseDirectory, "Runtime");
            start.FileName = Path.Combine(runtime, "node.exe");
            start.Environment["PATH"] = runtime + Path.PathSeparator + start.Environment["PATH"];
            start.Environment["OVERLAY_INSTALLED_VERSION_ROOT"] = root;
            start.Environment["PLAYWRIGHT_BROWSERS_PATH"] = "0";
            start.Environment["OVERLAY_INSTALLED_EDITOR_URL"] = Editor.AbsoluteUri;
            start.Environment["OVERLAY_EXPORT_PORT"] = ApiHealth.Port.ToString();
        }
        var entryPath = Path.Combine(root, Config.StartEntry.Replace('/', Path.DirectorySeparatorChar));
        start.ArgumentList.Add(entryPath);
        foreach (var arg in Config.StartArgs) start.ArgumentList.Add(arg);
        if (Installed)
        {
            start.ArgumentList.Add("--desktop-ui");
            start.ArgumentList.Add(Path.Combine(root, "dist"));
            start.ArgumentList.Add("--port");
            start.ArgumentList.Add(Editor.Port.ToString());
            start.ArgumentList.Add("--export-port");
            start.ArgumentList.Add(ApiHealth.Port.ToString());
        }

        service = new Process { StartInfo = start };
        service.OutputDataReceived += (_, e) => AppendLog(e.Data);
        service.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        service.Start();
        service.BeginOutputReadLine();
        service.BeginErrorReadLine();
    }

    private async Task<bool> IsReady(CancellationToken token)
    {
        try
        {
            var readyPath = Installed ? Config.UiReadyPath : Config.DevUiReadyPath;
            using var app = JsonDocument.Parse(await http.GetStringAsync(new Uri(Editor, readyPath), token));
            if (Installed && !MatchesVersion(app.RootElement)) return false;
            using var health = JsonDocument.Parse(await http.GetStringAsync(ApiHealth, token));
            return health.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && (!Installed || !health.RootElement.TryGetProperty("appVersion", out var backend) || MatchesVersion(backend));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
                                     (error is OperationCanceledException && !token.IsCancellationRequested))
        {
            return false;
        }
    }

    private bool MatchesVersion(JsonElement version) =>
        version.TryGetProperty("fingerprint", out var value) && value.GetString() == fingerprint;

    private void AppendLog(string? message)
    {
        if (message is null) return;
        lock (logPath)
        {
            try { File.AppendAllText(logPath, message + Environment.NewLine); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (applying && !restarting) e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        closing.Cancel();
        StopService();
        http.Dispose();
        base.OnFormClosed(e);
    }
}
