import AppKit
import Foundation
import WebKit

private struct DesktopConfig {
    let appName: String
    let workspace: String
    let uiPort: Int
    let apiPort: Int
    let startEntry: String
    let uiReadyPath: String
    let apiReadyPath: String

    static func load() -> DesktopConfig {
        let info = Bundle.main.infoDictionary ?? [:]
        return DesktopConfig(
            appName: (info["DesktopAppName"] as? String) ?? "DesktopApp",
            workspace: (info["DesktopWorkspace"] as? String) ?? FileManager.default.currentDirectoryPath,
            uiPort: (info["DesktopUiPort"] as? Int) ?? 15173,
            apiPort: (info["DesktopApiPort"] as? Int) ?? 18887,
            startEntry: (info["DesktopStartEntry"] as? String) ?? "scripts/start-studio.mjs",
            uiReadyPath: (info["DesktopUiReadyPath"] as? String) ?? "/api/desktop-runtime",
            apiReadyPath: (info["DesktopApiReadyPath"] as? String) ?? "/api/health"
        )
    }
}

final class DesktopHostDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, WKNavigationDelegate, WKScriptMessageHandler {
    private let config = DesktopConfig.load()
    private var window: NSWindow!
    private var web: WKWebView!
    private var service: Process?
    private var splashReady = false
    private var showingSplash = false
    private var pendingSplash: [String] = []

    func applicationDidFinishLaunching(_ notification: Notification) {
        let screen = NSScreen.main?.visibleFrame.size ?? NSSize(width: 1440, height: 900)
        let size = NSSize(width: min(1440, screen.width - 48), height: min(900, screen.height - 64))
        window = NSWindow(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = config.appName
        window.backgroundColor = NSColor(calibratedRed: 0.055, green: 0.059, blue: 0.071, alpha: 1.0)
        window.center()
        window.delegate = self

        let userContent = WKUserContentController()
        userContent.add(self, name: "desktopSplash")
        let wkConfig = WKWebViewConfiguration()
        wkConfig.userContentController = userContent

        web = WKWebView(frame: window.contentView!.bounds, configuration: wkConfig)
        web.autoresizingMask = [.width, .height]
        web.navigationDelegate = self
        web.setValue(false, forKey: "drawsBackground")
        window.contentView?.addSubview(web)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)

        if let splash = Bundle.main.resourceURL?.appendingPathComponent("Splash.html"),
           let html = try? String(contentsOf: splash, encoding: .utf8) {
            showingSplash = true
            web.loadHTMLString(html, baseURL: splash.deletingLastPathComponent())
        }

        startService()
        waitUntilReady()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    func applicationWillTerminate(_ notification: Notification) {
        if let proc = service, proc.isRunning {
            proc.terminate()
        }
    }

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        if message.name == "desktopSplash" {
            splashReady = true
            let queued = pendingSplash
            pendingSplash.removeAll()
            for js in queued {
                web.evaluateJavaScript(js, completionHandler: nil)
            }
        }
    }

    private func pushSplash(stage: String, progress: Int, tag: String, detail: String) {
        let payload: [String: Any] = ["stage": stage, "progress": progress, "tag": tag, "detail": detail]
        guard let data = try? JSONSerialization.data(withJSONObject: payload),
              let json = String(data: data, encoding: .utf8) else { return }
        let js = "window.desktopSplashUpdate && window.desktopSplashUpdate(\(json));"
        DispatchQueue.main.async {
            if self.splashReady {
                self.web.evaluateJavaScript(js, completionHandler: nil)
            } else {
                self.pendingSplash.append(js)
            }
        }
    }

    private func resolveNode() -> String {
        let fm = FileManager.default
        var candidates = [
            "/opt/homebrew/bin/node",
            "/usr/local/bin/node",
            "/usr/bin/node"
        ]
        let nvmRoot = NSHomeDirectory() + "/.nvm/versions/node"
        if let versions = try? fm.contentsOfDirectory(atPath: nvmRoot) {
            for ver in versions.sorted().reversed() {
                candidates.insert("\(nvmRoot)/\(ver)/bin/node", at: 0)
            }
        }
        return candidates.first(where: { fm.isExecutableFile(atPath: $0) }) ?? "node"
    }

    private func startService() {
        guard let uiDir = Bundle.main.resourceURL?.appendingPathComponent("Workbench", isDirectory: true) else { return }
        let entry = URL(fileURLWithPath: config.workspace).appendingPathComponent(config.startEntry).path
        let node = resolveNode()

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: node)
        proc.currentDirectoryURL = URL(fileURLWithPath: config.workspace, isDirectory: true)
        proc.arguments = [
            entry,
            "--no-open",
            "--desktop-ui", uiDir.path,
            "--port", String(config.uiPort),
            "--export-port", String(config.apiPort)
        ]
        var env = ProcessInfo.processInfo.environment
        let nodeBin = URL(fileURLWithPath: node).deletingLastPathComponent().path
        env["PATH"] = "\(nodeBin):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin"
        env["OVERLAY_INSTALLED_EDITOR_URL"] = "http://127.0.0.1:\(config.uiPort)/"
        env["OVERLAY_EXPORT_PORT"] = String(config.apiPort)
        proc.environment = env
        try? proc.run()
        service = proc
    }

    private func isEndpointOk(_ urlString: String) -> Bool {
        guard let url = URL(string: urlString) else { return false }
        let sem = DispatchSemaphore(value: 0)
        var ok = false
        var req = URLRequest(url: url)
        req.timeoutInterval = 1.5
        URLSession.shared.dataTask(with: req) { _, response, _ in
            if let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) {
                ok = true
            }
            sem.signal()
        }.resume()
        _ = sem.wait(timeout: .now() + 2.0)
        return ok
    }

    private func waitUntilReady() {
        pushSplash(stage: "正在启动本地工作台", progress: 22, tag: "BOOT", detail: "初始化 \(config.appName) 桌面环境")
        DispatchQueue.global(qos: .userInitiated).async {
            var progress = 28
            let uiUrl = "http://127.0.0.1:\(self.config.uiPort)\(self.config.uiReadyPath)"
            let apiUrl = "http://127.0.0.1:\(self.config.apiPort)\(self.config.apiReadyPath)"
            for _ in 0..<180 {
                if self.isEndpointOk(uiUrl) && self.isEndpointOk(apiUrl) {
                    DispatchQueue.main.async {
                        if self.showingSplash {
                            self.web.evaluateJavaScript("window.desktopSplashDone && window.desktopSplashDone();", completionHandler: nil)
                        }
                        DispatchQueue.main.asyncAfter(deadline: .now() + 0.16) {
                            self.showingSplash = false
                            if let editor = URL(string: "http://127.0.0.1:\(self.config.uiPort)/") {
                                self.web.load(URLRequest(url: editor))
                            }
                        }
                    }
                    return
                }
                progress = min(90, progress + 4)
                self.pushSplash(stage: progress >= 60 ? "正在连接本地服务" : "正在启动本地工作台", progress: progress, tag: "SERVICE", detail: "等待本地服务就绪")
                Thread.sleep(forTimeInterval: 0.3)
            }
        }
    }
}

let app = NSApplication.shared
let delegate = DesktopHostDelegate()
app.delegate = delegate
app.setActivationPolicy(.regular)
app.run()
