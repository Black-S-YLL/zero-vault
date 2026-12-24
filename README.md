# KEYCOFFER · 钥匣

> 你的秘密，只属于这台机器。给 AI 助手用的，用另一把钥匙开。

**钥匣（KeyCoffer）是一个本地离线、双钥匙隔离的 Windows 密码保险箱**：一个原生桌面界面 + 一套只操作“托管区”的命令行工具（CLI 完全不读写 self 区），共用同一个加密库。5.0 用 Windows 自带的 .NET Framework 4.8 与 WebView2 Runtime，不再捆绑 Electron / Chromium / Node，免安装文件夹只有几 MB，解压即用。

> [!WARNING]
> **钥匣尚未经过第三方独立安全审计**。源码以 MIT 许可公开，商业发行版沿用同一套核心与加密格式；请先评估源码并在隔离环境试用，再决定是否存放重要凭据。主密码和恢复码务必离线备份。

![钥匣主界面](docs/screenshots/real-v5-zero-main.png)

## 为什么要两把钥匙？

很多“AI 助手密码本”的问题在于：助手要用密码，就得把一个能解开整个库的主密码交给它。钥匣把库拆成两个密码学上独立的区域：

| 区域 | 谁能打开 | 适合放什么 |
|---|---|---|
| **托管区（zero 区）** | 独立随机 256-bit DEK，由当前 Windows 用户的 **DPAPI** 保护（`agent-key.dpapi`）；命令行工具可免主密码读写 | 愿意交给 AI 助手/自动化脚本使用的 API Key、测试账号、演示凭据 |
| **私人区（self 区）** | 独立随机 256-bit DEK，只由 **您的主密码**（或 recovery code）解包；CLI 不提供任何读写入口 | 私人账号等不想让助手接触的凭据 |

- 两边各自有独立的加密文件、密钥、备份和**恢复码**。主密码错误时，self 绝不会退回使用 zero 的密钥。
- 托管区的恢复码可在 `agent-key.dpapi` 丢失或换机时重建 zero 区访问；它打不开 self。
- 私人区恢复码可在忘记主密码时重置 self 主密码；它打不开 zero。

## 功能

- **原生轻量**：C# WinForms 宿主 + WebView2 渲染原有 HTML/CSS/JS 界面；核心 `KeyCoffer.Core.dll` 通过 P/Invoke 调用 `libsodium.dll`。
- **原生应用图标**：`KeyCoffer.exe` 内嵌重绘的多尺寸 ICO（16/20/24/32/40/48/64/128/256 px），运行时为窗口分别设置标题栏小图标与任务栏大图标，不再显示系统默认图标。图标源文件与生成脚本在 `assets/`、`scripts/make-app-icon.py`。
- **加密**：主密码/恢复码经 **Argon2id13**（`opslimit=3`、`memlimit=64 MiB`、16 字节盐）派生 KEK；**XChaCha20-Poly1305-IETF** 包装密钥与加密数据，独立 AAD 做区域/用途域分离，每次写入使用新随机 nonce。
- **离线**：不联网、不遥测、不加载远程字体/脚本；除首次 `restore-dependencies.ps1` 拉取构建依赖外，运行时无任何网络请求。
- **一次性恢复码**：设置完成后完整显示一次（分别用于两个区域），之后只在界面显示掩码；不落盘。重启或关闭窗口后不再显示。
- **按区加密备份**：每次改动只为被改的那一区写 `.zvb` 加密备份，**每区只保留最近 3 份**；设置里可更改备份目录（旧目录中的备份原样保留，不自动迁移或删除）。
- **恢复**：zero 备份用当前 DPAPI 托管密钥解密，不需要主密码；self 备份需要输入该备份生成时的旧主密码。
- **日常保护**：默认 10 分钟无操作自动锁定；系统锁屏/休眠、关闭窗口、页面异常均有锁定路径；密码默认隐藏、点击才显示。
- **受控剪贴板**：密码/验证码可一键复制；宿主记录受控内容，**30 秒**后若剪贴板仍是这次复制的内容才清空；手动锁定、超时锁定与退出时也会清理仍匹配的受控内容，不覆盖您后来复制的其他内容。
- **内置密码生成器**：密码字段旁可打开，长度 12–40、自选大小写/数字/符号，使用系统安全随机数。
- **搜索与即时保存**：按标题、账号、网址、备注搜索；新增/编辑/删除即时加密写入，无“保存按钮忘记点”。

更多截图（均为最终发布版真实运行画面，测试数据为虚构）：

| 设置（每区 3 份 + 更改备份目录） | 一次性恢复钥匙包（码已掩码） |
|---|---|
| ![设置](docs/screenshots/real-v5-settings.png) | ![恢复钥匙包](docs/screenshots/real-v5-recovery-kit-masked.png) |

![我的私人邮箱](docs/screenshots/real-v5-self-main.png)

## 下载与运行

前往 [GitHub Releases](https://github.com/Black-S-YLL/keycoffer/releases/latest) 下载最新 `KeyCoffer-v5.0.0-win-x64.zip`，解压后双击 `KeyCoffer.exe`。无需安装，无需管理员权限，不写注册表、不装服务或计划任务。

运行环境：

- Windows 10 1903+ / Windows 11 x64。
- **WebView2 Runtime**：Windows 11 自带；大多数 Windows 10 已由 Edge 安装，如缺少请从微软官网安装 Evergreen Runtime。
- .NET Framework 4.8：Windows 10/11 自带，不随包重复分发。

首次启动会要求设置主密码（10–256 个 UTF-16 字符，不做 trim/Unicode 归一化；建议用一句只有您记得住的长口令，不要复用其他网站的密码）。随后显示两把恢复码，请**分别抄写在纸上或保存在离线介质**，勾选“已保存”后再进入密钥库。**主密码和恢复码都丢失 = 永久无法解密**；本项目没有后门、没有找回通道。

### 数据放哪里

| 内容 | 默认位置 |
|---|---|
| `vault-zero.json`、`vault-self.json`、`agent-key.dpapi`、`settings.json` | `%APPDATA%\KeyCoffer\` |
| 每区加密备份 `zero\*.zvb`、`self\*.zvb` | `文档\KeyCoffer\Backups\`（可在设置中修改） |
| 运行日志 `host.log`（不记录密码/密钥/条目明文） | `%LOCALAPPDATA%\KeyCoffer\logs\host.log` |
| WebView2 用户数据/缓存（界面渲染内核） | `%LOCALAPPDATA%\KeyCoffer\WebView2\` |

应用目录本身不保存数据；替换版本或把程序目录移动到别处不会影响密钥库。备份是密文但**不是异地容灾**，请自行定期复制到可信离线介质并妥善保管恢复码。

### 从旧版 ZeroVault / 零号密码库升级

5.0 起产品、程序名、仓库和数据目录统一更名为 **钥匣 · KeyCoffer**。新版不会在启动时自动搬动旧版数据，也不会删除任何旧目录；升级请手动迁移：

1. 完全退出旧版与新版。
2. 旧版数据默认在 `%APPDATA%\ZeroVault\`。把其中的 `vault-zero.json`、`vault-self.json`、`agent-key.dpapi`、`settings.json`（如存在）复制到 `%APPDATA%\KeyCoffer\`。旧版的 Electron 缓存不需要复制。
3. 旧版默认备份在 `文档\ZeroVault\Backups\`。可以原样保留，也可以复制到 `文档\KeyCoffer\Backups\`，或在设置里重新选择备份目录。若复制了 `settings.json`，其中的自定义备份路径会继续生效。
4. 新版默认可读取旧版 v4 的 vault、`agent-key.dpapi` 和 `.zvb` 备份；修改或新增内容时会写成新版格式。**迁移后不要再用旧版 v4.0.1 写入这个库**（它不认识新版格式）；需要回退时请用迁移前完整复制的数据。
5. 命令行封装从 `zerovault.cmd` / `zvcli.exe` 改为 `keycoffer.cmd` / `kccli.exe`，环境变量前缀从 `ZERO_VAULT_*` 改为 `KEYCOFFER_*`，scripts 请同步修改。

### 环境变量（可选）

| 变量 | 作用 |
|---|---|
| `KEYCOFFER_DATA_DIR` | 覆盖数据目录（默认 `%APPDATA%\KeyCoffer`） |
| `KEYCOFFER_BACKUP_DIR` | 覆盖备份根目录（默认 `文档\KeyCoffer\Backups`） |
| `KEYCOFFER_DEFAULT_BACKUP_DIR` | CLI/恢复默认备份目录的内部覆盖项（自动化测试用） |
| `KEYCOFFER_AUTO_LOCK_MS` | 空闲自动锁定毫秒数（默认 `600000`，即 10 分钟） |

`KEYCOFFER_HIDE_WINDOW`、`KEYCOFFER_DEBUG_PORT`、`KEYCOFFER_DEVTOOLS` 等仅用于自动化测试，正常使用请勿设置。

## 给助手/脚本用的 CLI（只操作 zero 区）

发布包内 `cli\keycoffer.cmd` 调用原生 `cli\kccli.exe`，不需要 Node 或 Python。所有命令在 stdout 输出单行 JSON：

```bat
cli\keycoffer.cmd help
cli\keycoffer.cmd status
cli\keycoffer.cmd list
cli\keycoffer.cmd get <id|title>
echo {"title":"Demo API","username":"demo","password":"only-a-demo","url":"https://example.invalid","notes":"demo"} | cli\keycoffer.cmd add --json
type entry.json | cli\keycoffer.cmd add --json
type patch.json | cli\keycoffer.cmd update <id> --json
cli\keycoffer.cmd delete <id> --yes
cli\keycoffer.cmd backup
cli\keycoffer.cmd list-backups
cli\keycoffer.cmd restore <备份文件名> --yes
```

- 密码等敏感字段只经**标准输入 JSON** 传入（不要在命令行参数中直接传密码；上面 `echo` 里的假密码仅是格式示例，真实使用请重定向受保护文件或由程序写入 stdin）。
- 恢复 zero 区用 `recover --code -`，从标准输入读恢复码，避免留在命令行历史或进程参数：

```bat
cli\keycoffer.cmd recover --code - < recovery-code.txt
```

- `delete`、`restore` 等破坏性命令强制 `--yes`；`restore` 前会自动写安全快照。
- CLI 只认识 `vault-zero.json`、`agent-key.dpapi` 与 `zero\` 备份，**不读取 self 区的 vault、备份、主密码或恢复码**。

## 安全设计与边界

**请先明确它能防什么、不能防什么。**

能防：

- 只拿到磁盘上的 vault / `.zvb` 备份文件的人：没有主密码/恢复码/当前 Windows 用户 DPAPI 上下文时无法还原明文；篡改密文会认证失败。
- 偷看界面：密码默认掩码，只有点眼睛才显示。
- 离开电脑：默认 10 分钟空闲自动锁定，锁定时清除内存中 key 并清理仍受控的剪贴板。

不能防：

- **同一 Windows 账户下的恶意软件、键盘记录器、内存抓取、调试注入、管理员权限攻击**。DPAPI CurrentUser 的目标就是让当前用户下的程序可调用；zero 区通过 CLI 读取是设计功能，不是漏洞。如果要防同账户恶意软件，请换用独立硬件密钥/隔离账户/专用设备。
- 解锁时被肩窥、被逼交出主密码、屏幕录制。
- 离线暴力破解：攻击者拿到密文后可绕过应用内 5 次限速猜主密码/恢复码；安全性取决于密码和恢复码的熵（恢复码为 160-bit 随机熵）。
- 系统时间被篡改、Windows/WebView2/.NET 本身被攻破或供应链投毒、未来依赖的 0-day。
- 不提供多设备同步、浏览器填充、TOTP、导入导出其他密码本、TPM/硬件密钥。5.0 只面向 Windows x64。

其他实现边界：

- 主进程/JS 字符串无法保证从内存中彻底擦除；锁定只对原生侧可控的密钥字节做清零。
- 剪贴板清理是“读到仍匹配再清”的尽力而为，存在读与清之间的固有竞态；应用被强杀、系统崩溃时可能未来得及清理。
- 系统锁屏/休眠等真实电源事件自动锁定在代码与单元层有覆盖，但尚未在每种硬件/驱动组合上逐台人工验证。
- 复用系统 WebView2 意味着渲染安全补丁跟随系统更新，不再由应用自身携带可独立升级的 Chromium。
- **未做独立第三方安全审计**；请自行审阅或委托审计。漏洞报告请私下通过 GitHub Security Advisory 联系维护者，不要在公开 issue 里贴可利用细节或真实凭据。

## 从源码构建

要求：Windows 10/11 x64、Windows PowerShell 5.1、可访问 `nuget.org` 的网络（仅首次拉取构建依赖）。使用系统自带的 .NET Framework 4.8 编译器/引用程序集和 Roslyn `csc.exe`，**不需要 Visual Studio 或 .NET SDK**。

```powershell
# 仓库根目录
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\restore-dependencies.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build-core.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build-host.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package-release.ps1
```

产物：

- `build\KeyCoffer.Core.dll`、`build\kccli.exe`（Core 与 CLI）
- `build\host\KeyCoffer.exe` 及运行时依赖/前端
- `release\KeyCoffer\`：可直接运行的免安装目录
- `release\KeyCoffer-v5.0.0-win-x64.zip`：Release 资产；脚本会打印 SHA-256

`restore-dependencies.ps1` 从 `api.nuget.org` 下载固定版本包（Microsoft.Net.Compilers.Toolset 5.13.0、Microsoft.Web.WebView2 1.0.4402.50、Newtonsoft.Json 13.0.3、libsodium 1.0.23）到仓库内 `packages\nuget\`，不改全局 NuGet 配置。`package-release.ps1` 只写 `release\`。

`build-host.ps1 -StubCore` 仅供 UI 开发调试，生成的是假 Core，**绝不可发布**；发布请用默认生产构建。

### 自动化验收

`tests/production-e2e.cjs` 用 Playwright 通过 WebView2 CDP 驱动**真实发布目录** `release\KeyCoffer\KeyCoffer.exe`（隐藏窗口；隔离的临时数据/备份目录；全部为虚构测试凭据），覆盖首次设置/恢复码门禁、zero 增删改与保留 3 份、修改主密码、self 旧备份恢复、zero 免密恢复、更改备份目录、重启、自动锁、退出后 CLI 回读及明文落盘扫描等 **40 项**检查；其中包含对可执行文件内嵌图标资源（9 个 RT_ICON + 1 组 RT_GROUP_ICON）和运行中宿主窗口 `WM_GETICON` 大/小图标的真实读取校验（钥匣图标：青色匣体、深色钥匙孔、透明圆角）：

```powershell
npm install
npm run test:e2e
```

测试产物默认写入仓库内已被忽略的 `tests\.artifacts\`；如需指定目录，可设置环境变量 `KEYCOFFER_E2E_OUT`。

v5.0.0 公开发布的 staging 目录按上面四步重新还原依赖、构建、打包，并对**最终 ZIP 解压后的发布目录**运行 `tests/production-e2e.cjs`，40 项检查全部通过（含真实 Core/原生宿主/WebView2、内嵌图标资源与窗口图标句柄、双区数据与 CLI 回读、退出清理及明文落盘扫描）。仓库内附这套可本地复跑的生产 E2E；其它内部回归与审计记录不在公开发布范围内。

## 仓库结构

```
src/App/          C# WinForms 宿主：窗口、WebView2、对话框、剪贴板守卫、日志
src/Core/         C# 密码库核心：VaultStore、VaultService、AgentVault、Envelope、Sodium、Dpapi、Storage…
src/Cli/          原生 CLI（kccli.exe）参数解析与 JSON 输出
wwwroot/          本地前端：HTML/CSS/JS + bridge.js（宿主白名单 IPC）
build-core.ps1    编译 KeyCoffer.Core.dll 和 kccli.exe
build-host.ps1    编译 WinForms 宿主（默认 build\host）
scripts/          restore-dependencies.ps1、package-release.ps1
assets/           应用图标：keycoffer.ico（多尺寸）、keycoffer-1024.png
scripts/make-app-icon.py  图标源文件生成脚本（Python + Pillow + numpy）
licenses/         第三方许可原文
tests/            production-e2e.cjs（真实成品验收）、ui/run-host.ps1、ui/stub（仅开发测试桩）
docs/screenshots/ 最终版真实运行截图（虚构演示数据）
```

## 许可与第三方

本项目源码以 [MIT License](LICENSE) 发布。

第三方组件及其许可原文在 [licenses](licenses/)：

- [libsodium](https://github.com/jedisct1/libsodium) 1.0.23（ISC）及 NuGet 包 `libsodium`
- [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) 13.0.3（MIT）
- [Microsoft Edge WebView2 SDK](https://learn.microsoft.com/microsoft-edge/webview2/)（按 `WebView2-LICENSE.txt` / `WebView2-NOTICE.txt` 分发）；WebView2 Runtime 由系统的 Microsoft Edge 提供，不随包分发
- 构建期：Microsoft.Net.Compilers.Toolset 5.13.0（MIT，Roslyn）

测试脚本使用 [playwright-core](https://github.com/microsoft/playwright)（Apache-2.0，仅开发期）。

欢迎 Issue、Pull Request、独立安全审查与改进建议。
