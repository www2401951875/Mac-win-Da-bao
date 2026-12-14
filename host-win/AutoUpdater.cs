using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

internal sealed partial class DesktopHost
{
    private readonly UpdatePackage updates = new(InstalledRoot, Config);
    private string PrefsPath => Path.Combine(Path.GetDirectoryName(logPath)!, "update-prefs.json");
    private bool autoDownload = true;
    private bool checking;
    private bool applying;
    private bool restarting;
    private string version = "";
    private string updateStatus = "idle";
    private UpdateOffer? pendingOffer;
    private UpdateFile[]? readyFiles;
    private int downloadProgress;
    private string statusMessage = "";
    private string? pendingSwapScript;

    private sealed record UpdatePrefs(bool AutoDownload);

    private void LoadUpdatePrefs()
    {
        try
        {
            if (File.Exists(PrefsPath))
            {
                var prefs = JsonSerializer.Deserialize<UpdatePrefs>(File.ReadAllText(PrefsPath));
                if (prefs is not null) autoDownload = prefs.AutoDownload;
            }
        }
        catch (Exception) { }
    }

    private void SaveUpdatePrefs()
    {
        try { File.WriteAllText(PrefsPath, JsonSerializer.Serialize(new UpdatePrefs(autoDownload))); }
        catch (Exception) { }
    }

    private void PushUpdateState()
    {
        if (IsDisposed || showingSplash || web.CoreWebView2 is null) return;
        var payload = JsonSerializer.Serialize(new
        {
            status = updateStatus,
            version = pendingOffer?.Version ?? "",
            summary = pendingOffer?.Summary ?? "",
            details = pendingOffer?.Details ?? Array.Empty<string>(),
            size = pendingOffer?.Size ?? 0L,
            progress = downloadProgress,
            message = statusMessage,
            autoDownload
        });
        var script = $"window.__desktopUpdateState={payload};window.dispatchEvent(new CustomEvent('desktop-update-state',{{detail:window.__desktopUpdateState}}));";
        void Execute()
        {
            if (!IsDisposed && !showingSplash && web.CoreWebView2 is not null)
                _ = web.CoreWebView2.ExecuteScriptAsync(script);
        }
        if (InvokeRequired) BeginInvoke((Action)Execute);
        else Execute();
    }

    private void UpdateMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) != Editor.GetLeftPart(UriPartial.Authority)) return;
        try
        {
            var message = args.WebMessageAsJson;
            if (message == "\"desktop-update:state\"") PushUpdateState();
            else if (message == "\"desktop-update:check\"") _ = CheckUpdatesAsync(true);
            else if (message == "\"desktop-update:download\"") _ = DownloadAndApplyAsync();
            else if (message == "\"desktop-update:apply\"") _ = ApplyReadyUpdateAsync();
            else if (message == "\"desktop-update:auto-download:on\"")
            {
                autoDownload = true;
                SaveUpdatePrefs();
                PushUpdateState();
                if (updateStatus == "available" && pendingOffer is not null)
                    _ = DownloadPendingInBackgroundAsync();
            }
            else if (message == "\"desktop-update:auto-download:off\"")
            {
                autoDownload = false;
                SaveUpdatePrefs();
                PushUpdateState();
            }
        }
        catch (Exception error) { AppendLog(error.Message); }
    }

    private static HttpClient CreateUpdateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DesktopReleaseKitUpdater/1.0");
        return client;
    }

    private string ReleaseTagUrl()
    {
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return $"https://github.com/{Config.UpdateRepo}/releases/download/{Config.TagPrefix}-{arch}-from-{version}";
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (string.IsNullOrWhiteSpace(Config.UpdateRepo) || string.IsNullOrWhiteSpace(Config.PublicKeyPem)) return;
        if (updateStatus == "ready" && readyFiles is not null)
        {
            PushUpdateState();
            return;
        }
        if (checking || applying || closing.IsCancellationRequested)
        {
            PushUpdateState();
            return;
        }
        checking = true;
        updateStatus = "checking";
        statusMessage = "";
        PushUpdateState();
        var token = closing.Token;
        try
        {
            using var client = CreateUpdateClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var baseUrl = ReleaseTagUrl();
            using var response = await client.GetAsync($"{baseUrl}/update.json", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                pendingOffer = null;
                readyFiles = null;
                updateStatus = "up-to-date";
                statusMessage = "当前已是最新版本";
                PushUpdateState();
                return;
            }
            response.EnsureSuccessStatusCode();
            var envelope = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            var offer = updates.Verify(envelope, version, fingerprint!);
            pendingOffer = offer;
            readyFiles = null;
            downloadProgress = 0;

            if (autoDownload)
            {
                await DownloadOfferAsync(client, baseUrl, offer, token);
                updateStatus = "ready";
                statusMessage = "";
                PushUpdateState();
            }
            else
            {
                updateStatus = "available";
                statusMessage = "";
                PushUpdateState();
            }
        }
        catch (Exception error) when (!closing.IsCancellationRequested)
        {
            AppendLog("Update check failed: " + error.Message);
            updateStatus = "error";
            statusMessage = manual ? ("检查更新失败：" + error.Message) : "";
            PushUpdateState();
        }
        catch (Exception) when (closing.IsCancellationRequested) { }
        finally { checking = false; }
    }

    private async Task DownloadPendingInBackgroundAsync()
    {
        if (checking || applying || pendingOffer is null || closing.IsCancellationRequested) return;
        checking = true;
        var token = closing.Token;
        try
        {
            using var client = CreateUpdateClient();
            await DownloadOfferAsync(client, ReleaseTagUrl(), pendingOffer, token);
            updateStatus = "ready";
            statusMessage = "";
            PushUpdateState();
        }
        catch (Exception error) when (!closing.IsCancellationRequested)
        {
            AppendLog("Background download failed: " + error.Message);
            updateStatus = "available";
            statusMessage = error.Message;
            PushUpdateState();
        }
        catch (Exception) when (closing.IsCancellationRequested) { }
        finally { checking = false; }
    }

    private async Task DownloadAndApplyAsync()
    {
        if (checking || applying || closing.IsCancellationRequested) return;
        if (updateStatus == "ready" && readyFiles is not null)
        {
            await ApplyReadyUpdateAsync();
            return;
        }
        if (pendingOffer is null)
        {
            await CheckUpdatesAsync(true);
            if (updateStatus == "ready" && readyFiles is not null)
                await ApplyReadyUpdateAsync();
            return;
        }
        checking = true;
        var token = closing.Token;
        try
        {
            using var client = CreateUpdateClient();
            await DownloadOfferAsync(client, ReleaseTagUrl(), pendingOffer, token);
            updateStatus = "ready";
            statusMessage = "";
            PushUpdateState();
        }
        catch (Exception error) when (!closing.IsCancellationRequested)
        {
            AppendLog("Download failed: " + error.Message);
            updateStatus = "error";
            statusMessage = "下载更新失败：" + error.Message;
            PushUpdateState();
            MessageBox.Show(this, statusMessage, Config.AppName);
            return;
        }
        catch (Exception) when (closing.IsCancellationRequested) { return; }
        finally { checking = false; }
        await ApplyReadyUpdateAsync();
    }

    private async Task DownloadOfferAsync(HttpClient client, string baseUrl, UpdateOffer offer, CancellationToken token)
    {
        var zip = Path.Combine(Path.GetDirectoryName(logPath)!, "update.zip");
        updateStatus = "downloading";
        downloadProgress = 0;
        statusMessage = "";
        PushUpdateState();
        try
        {
            using var response = await client.GetAsync($"{baseUrl}/update.zip", HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var download = await response.Content.ReadAsStreamAsync(token))
            await using (var output = File.Create(zip))
            {
                var buffer = new byte[131072];
                int count;
                var lastPct = -1;
                var lastPush = Environment.TickCount64;
                while ((count = await download.ReadAsync(buffer, token)) != 0)
                {
                    if (output.Position + count > offer.Size) throw new InvalidDataException("更新文件大小异常。");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    var pct = (int)Math.Min(99, output.Position * 100L / offer.Size);
                    var now = Environment.TickCount64;
                    if (pct >= lastPct + 2 || now - lastPush >= 250)
                    {
                        lastPct = pct;
                        lastPush = now;
                        downloadProgress = pct;
                        PushUpdateState();
                    }
                }
            }
            downloadProgress = 100;
            PushUpdateState();
            readyFiles = await Task.Run(() => updates.Prepare(zip, offer), token);
        }
        finally
        {
            try { File.Delete(zip); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task ApplyReadyUpdateAsync()
    {
        if (readyFiles is null || applying || closing.IsCancellationRequested) return;
        applying = true;
        updateStatus = "applying";
        PushUpdateState();
        try
        {
            web.Visible = false;
            status.Text = $"正在更新 {Config.AppName}…";
            status.Visible = true;
            StopService();
            await Task.Run(() => updates.Apply(readyFiles));
            var hostChanges = updates.HostChanges(readyFiles);
            if (hostChanges.Length > 0)
            {
                var script = Path.Combine(Path.GetDirectoryName(logPath)!, "apply-host.ps1");
                updates.WriteHostSwapScript(script, Environment.ProcessId, Application.ExecutablePath, hostChanges, rollback: false);
                pendingSwapScript = script;
                RestartDesktop();
            }
            else
            {
                trial = true;
                RestartDesktop();
            }
        }
        catch (Exception error) when (!closing.IsCancellationRequested)
        {
            AppendLog("Apply update failed: " + error.Message);
            var hostRollback = updates.Rollback();
            if (hostRollback.Length > 0)
            {
                var script = Path.Combine(Path.GetDirectoryName(logPath)!, "rollback-host.ps1");
                updates.WriteHostSwapScript(script, Environment.ProcessId, Application.ExecutablePath, hostRollback, rollback: true);
                pendingSwapScript = script;
            }
            MessageBox.Show(this, "更新未完成，正在重新启动并恢复原版本。", Config.AppName);
            RestartDesktop();
        }
    }

    private void RestartDesktop()
    {
        restarting = true;
        Close();
    }

    private void StopService()
    {
        if (service is null) return;
        try
        {
            if (!service.HasExited) service.Kill(entireProcessTree: true);
            service.WaitForExit(5000);
        }
        catch (InvalidOperationException) { }
        finally { service.Dispose(); service = null; }
    }
}
