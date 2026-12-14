# Desktop Release Kit

通用 **Mac / Windows 双端桌面打包与免 Token 剪映式自动更新套件**。

一套代码和一份配置文件，解决 Web / Node 工作台项目的以下问题：
1. **在 Mac 上单机打出双端桌面版**：原生 Mac `.app`（WKWebView）+ 自包含 Windows x64 `.exe` 安装包（WebView2 + NSIS 自定义安装路径）。
2. **暗色启动动画**：Mac 与 Windows 启动时自动显示 `Splash.html` 进度与状态动画，不再出现白屏或灰窗闪现。
3. **免 Token 剪映式增量更新**：
   - 更新包发布到**独立的公开更新仓库**（只含编译产物与资源差异，**不含任何源码**），Windows 客户端无需配置 GitHub Token。
   - 客户端启动后台静默下载并用 **ECDSA P-256** 公钥验签，顶部亮出蓝色圆形下载图标（悬停提示「有可用更新」），点击直接重启生效。
   - 支持**启动器本体（`.exe` / `.dll` / `Splash.html`）在线自更新**，升级失败或新版本启动失败自动回滚，且绝不触碰用户项目/草稿目录。

---

## 目录结构

```text
desktop-release-kit/
├── desktop-kit.example.json   # 唯一配置模板（应用名、端口、更新仓库、路径规则）
├── SKILL.md                   # 给 AI 编码助手读取的接入与发版规范
├── host-win/                  # 通用 Windows WebView2 启动器（.NET 8 + NSIS）
│   ├── DesktopHost.csproj
│   ├── HostConfig.cs
│   ├── DesktopHost.cs
│   ├── AutoUpdater.cs
│   ├── UpdatePackage.cs
│   └── installer.nsi.tmpl
├── host-mac/                  # 通用 Mac WKWebView 启动器（Swift）
│   ├── DesktopHost.swift
│   └── build-mac.sh
├── ui-react/                  # 开箱即用的 React 更新 UI
│   ├── useDesktopUpdate.ts
│   ├── UpdateBadge.tsx / updateBadge.css
│   └── ReleaseDialog.tsx / releaseDialog.css
├── cli/                       # Mac 端命令行工具
│   ├── init.py                # 生成配置、ECDSA 密钥对与公开更新仓库
│   ├── build_win.py           # 在 Mac 上交叉编译 Windows 启动器并打 NSIS 安装包
│   └── publish_delta.py       # 对比新旧安装包生成签名差异包并发布到 GitHub
└── templates/
    └── splash.html            # 通用暗色启动动画页
```

---

## Mac 构建机环境准备

```bash
# 1. NSIS 与 7-Zip 与 GitHub CLI
brew install makensis sevenzip gh

# 2. 微软官方 .NET 8 SDK（注意：不要用 Homebrew 的 dotnet@8，它缺少 WindowsDesktop SDK）
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 8.0 --install-dir "$HOME/.dotnet"
rm -f /tmp/dotnet-install.sh

# 3. 登录 GitHub CLI
gh auth login
```

---

## 5 分钟接入新项目

### 1. 初始化配置与签名密钥
在你的目标项目根目录运行：

```bash
python3 /path/to/desktop-release-kit/cli/init.py \
  --project . \
  --app-name "MyApp" \
  --app-id "com.example.myapp" \
  --updates-repo "YOUR_GITHUB_USER/myapp-updates" \
  --create-repo
```

这会：
- 在 `~/.config/myapp/windows-update.pem` 生成签名私钥（仅本机保留，`0600` 权限，**切勿提交到 Git**）。
- 在项目里导出公钥 `desktop-update-pub.pem` 并生成 `desktop-kit.json`。
- 自动创建一个公开的 `myapp-updates` 仓库用于托管签名更新包。

### 2. 接入前端 React 更新组件
把 `ui-react/` 下的文件复制到你的前端组件目录：
- 在顶部 Brand / 标题栏旁放置 `<UpdateBadge installedPort={15173} localUpdatePending={...} onOpenHistory={...} />`
- 版本记录弹窗使用 `<ReleaseDialog ... />`（自带 72% 压暗磨砂背景、双列验证卡片和「自动下载更新」开关）。

### 3. 构建 Mac 桌面端
```bash
bash /path/to/desktop-release-kit/host-mac/build-mac.sh . ./desktop-kit.json
```

### 4. 在 Mac 上构建 Windows 完整安装包
```bash
python3 /path/to/desktop-release-kit/cli/build_win.py \
  --project . \
  --base-installer /path/to/base-win-x64-Setup.exe
```
> 首次需要一份含 Windows `Runtime/node.exe`、Windows `node_modules` 及 `wv.exe` 的基线包（之后每次可直接拿上一版生成的 `.exe` 作为 `--base-installer`）。

### 5. 发布在线增量更新
每次改完代码（无论是 UI、后端逻辑还是启动器外壳）重新打出新版安装包后：

```bash
python3 /path/to/desktop-release-kit/cli/publish_delta.py \
  ./output/deploy/windows/MyApp-1.0.0-win-x64-Setup.exe \
  ./output/deploy/windows/MyApp-1.0.1-win-x64-Setup.exe \
  --project . \
  --summary "修复问题并优化界面" \
  --detail "详细更新内容 1" \
  --detail "详细更新内容 2" \
  --publish
```

Windows 客户端下次启动（或点「检查更新」）时就会免 Token 自动下载并校验，顶部亮起蓝色下载图标，点一下直接重启升级。

---

## 安全边界

1. **源码不公开**：公开更新仓库只存 `update.zip`（编译产物与静态资源差异）和 `update.json`（ECDSA 签名包），源码始终留在你自己的私有仓库。
2. **防篡改**：Windows 客户端内置公钥验证 `update.json` 签名，再核对 `update.zip` 与每个修改文件的 SHA-256。
3. **防损坏与保数据**：白名单路径校验拒绝任何越权路径；升级前先校验本机文件哈希；替换失败或新版启动异常自动回滚；用户草稿和项目数据目录不在更新清单内。
