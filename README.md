# tychat-installer

TYChat 安装器源码集合：C# / .NET 10 WinForms 安装器（SDK 风格 `.csproj`，用 `dotnet publish` 以**自包含单文件**方式发布：`-r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`——产物为单个 exe（约 100–140 MB），目标机无需安装 .NET 10 Desktop Runtime；不依赖 NSIS / Inno。2026-12-21 起切换；框架依赖多文件布局仍可兼容识别；插件安装器识别与导入兼容 .NET 8 与 .NET 10 构建的安装器）。

> 说明（2026-12-21 更新）：`api.nuget.org` 可达（实测 HTTP 200），`build-installer.ps1` 已切**自包含单文件**（当前不启用 `EnableCompressionInSingleFile`，产物约 100–140 MB；2026-12-21 实测 .NET 8 / .NET 10 的压缩单文件其托管程序集资源仍为明文、`/probe` 可识别；单文件内嵌的 `*Setup.dll` 可被扫描识别）。`IncludeNativeLibrariesForSelfExtract=true` 会在首次运行时把 native 库解压到 `%TEMP%\.net\...`；若 `%TEMP%` 只读可设 `DOTNET_BUNDLE_EXTRACT_BASE_DIR` 指定解压目录。

## 目录

| 路径 | 说明 |
|---|---|
| `csharp/TYChatSetup.cs` | 客户端安装器：内嵌 `payload.zip`，解压到目标目录；支持 `/S`、`/DIR=`、`/uninstall` 等 |
| `csharp/HubSetup.cs` | Hub 插件安装器（把 Hub 安装进客户端 `ExPlugin\hub` 等） |
| `csharp/OfficialPluginsSetup.cs` | 官方插件安装管理器：内置 / 导入 `.xprplugin`、插件库、导出/导入 `.zipx` 集合、识别插件安装器 `.exe`（.NET 内嵌 `.xprplugin` 或旧式 zip 载荷转换）；静默参数见 `/help`（`/S`、`/DIR=`、`/import=`、`/install=`、`/target=`、`/zipx=`、`/export=`、`/uninstall`） |
| `tychat.iss` / `tychat.nsi` | 历史 Inno / NSIS 安装脚本（仅参考） |
| `csharp/*.csproj` | 三个 SDK 风格项目（`TargetFramework=net10.0-windows`，`UseWindowsForms`）；payload 与图标通过 MSBuild 属性 `PayloadZip/PayloadName/HubPkgZip/ManagerPkgZip/AppIcon` 传入 |
| `csharp/*.ico`、`csharp/app.manifest` | 图标与清单资源 |

`OfficialPluginsSetup.cs` 内含 `.xprplugin` 解析/解密与 `.zipx` 处理的独立实现；格式契约见
`tychat-protocol` 仓的 <https://github.com/TYChat-org/tychat-protocol/blob/main/docs/xprplugin-format.md>。

## 构建

本仓只放安装器源码，**构建/签名由伞仓 `tychat` 的发布脚本编排**（`scripts/build-installer.ps1`、
`scripts/build-all.ps1`），因为需要其他子仓的产物：

需要 .NET 10 SDK（`dotnet --list-sdks` 含 10.0.x；含 `Microsoft.WindowsDesktop.App.Ref`）；自包含单文件发布需要可还原（或本机缓存）net10.0-windows win-x64 runtime packs。插件安装器 `.exe` 的识别/导入同时支持 .NET 8 与 .NET 10 构建的安装器（见下；本仓安装器工程自身目标框架仍为 net10.0-windows）。

```powershell
# 在伞仓 tychat 根目录（已拉齐 submodules）
pwsh -NoProfile -File scripts/build-all.ps1                # 客户端安装器 + Hub 安装器 + 官方插件安装管理器
pwsh -NoProfile -File scripts/build-installer.ps1 -OfficialPlugins   # 单独构建官方插件安装管理器
```

输入产物（由 `scripts/package.ps1` 生成）：`dist/TYChat/`、`dist/TYChat-Hub-Plugin/`，以及
`tychat-plugin-sdk` 仓的 `xprpack.cjs`（用于内嵌 `.xprplugin`）。

## 官方插件安装管理器的命令行

不带参数时打开图形界面；`/help`（或 `/?`、`-h`、`--help`）会弹出完整的参数说明。
`/` 与 `--` 前缀等价（如 `/silent` 与 `--silent`），大小写不敏感；未知参数、缺值、
非法 `/target` 都会报错并以退出码 1 结束。失败信息写入程序目录的 `officialplugins-setup-error.log`。

| 参数 | 说明 |
|---|---|
| `/S`、`--silent` | 静默：不显示窗口、不弹提示 |
| `/DIR=<目录>`、`--dir=` | 指定 TYChat 安装目录（默认自动搜索） |
| `/import=<文件>` | 按内容分派导入：`.xprplugin`、`.zipx`，或插件安装器 `.exe`（.NET 8 / .NET 10：PE 内嵌资源、框架依赖 exe 同目录伴生 `*Setup.dll`，或单文件 bundle 内嵌托管 PE；读取内嵌 `.xprplugin` / 转换旧式 zip 载荷）到插件库（不自动安装） |
| `/install=<插件id>` | 从插件库安装指定插件，配合 `/target=` |
| `/target=client\|server` | 安装目标：客户端（默认）或服务端 |
| `/zipx=<文件.zipx>` | 导入 `.zipx` 插件集合（集合内全部插件） |
| `/export=<文件.zipx>` | 把插件库导出为 `.zipx` 插件集合 |
| `/uninstall` | 删除可卸载的官方插件（保留 `ExPluginManager`） |
| `/probe=<文件>` | 只读识别插件安装器（`.exe`）内嵌的插件包（不导入、不修改文件、不触发 UAC）；结果写入程序目录 `officialplugins-result.txt`；退出码 0 = 识别到且无错误，1 = 未识别/出错 |
| `/help`、`/?`、`-h`、`--help` | 显示参数说明（弹窗） |

退出码：0 = 成功；1 = 失败。

## 插件安装器（.exe）识别

- 入口：GUI 的「导入插件包 / 安装器…」、静默 `/import=<文件>` 与只读 `/probe=<文件>` 按**文件内容**分派；`.exe` 支持两种形式：
  - 带 **PE 内嵌 Manifest 资源的 .NET 程序集**（旧 .NET Framework 安装器）；
  - **.NET（Core）框架依赖安装器 exe（apphost）+ 同目录伴生 `*Setup.dll`**（.NET 8 / .NET 10 实测）：apphost 内嵌主程序集 dll 名（`TYChatSetup.dll` / `HubSetup.dll` / `OfficialPluginsSetup.dll`），安装管理器按该名称在同目录找到伴生 dll 并只读其 PE 元数据嵌入资源（不加载程序集、不执行代码；找不到时回退同名 `.dll`）。实测：`TYChat-Setup-0.1.0.exe` → ExPluginManager 1.0.0（源 `TYCHAT_PAYLOAD`）；`TYChat-Hub-Setup.exe` → hub 0.1.0（源 `TYCHAT_HUB_PAYLOAD`）；`TYChat-OfficialPlugins-Setup.exe` → hub + ExPluginManager；非安装器 `TYChat-backend.exe` 返回未识别。
  - **单文件安装器 exe（.NET bundle：自包含或框架依赖）**（.NET 8 / .NET 10 实测）：payload 在单文件内嵌的 `*Setup.dll` 托管资源里；安装管理器扫描 exe 内嵌的托管 PE（MZ → PE 头 → 节表大小 → `ReadEmbeddedResources`），找含 `.xprplugin`/zip 载荷的资源即识别（只读 PE 元数据，不加载程序集、不执行代码）。2026-12-21 实测（单文件产物、dist 无任何伴随 dll）：`TYChat-OfficialPlugins-Setup.exe`（135.9 MB）→ hub 0.1.0 + ExPluginManager 1.0.0；`TYChat-Hub-Setup.exe`（136.0 MB）→ hub 0.1.0；`TYChat-Setup-0.1.0.exe`（116.8 MB）→ ExPluginManager 1.0.0；非安装器 `TYChat-backend.exe` → 0 个/未识别（rc=1）。**.NET 8 实测**：用 .NET 8 SDK 8.0.428 构建的 `OfficialPluginsSetup.exe`（自包含单文件 172.6 MB / ReadyToRun 单文件 188.2 MB / 压缩单文件 96.4 MB / 框架依赖单文件 33.3 MB / 框架依赖多文件）与 `HubSetup.exe`（zip 载荷，自包含单文件 172.7 MB）`/probe` 识别正确、`/import` 导入隔离插件库成功；.NET 8 构建的管理器自身也能 `/probe` .NET 10 与 .NET 8 单文件。
  - **已知限制**：2026-12-21 实测 .NET 8（96.4 MB）与 .NET 10（80.2 MB）的 `EnableCompressionInSingleFile=true` 自包含单文件仍可识别（bundle 内托管程序集资源仍为明文）；若发布方式真正压缩/加壳了托管程序集或删去元数据，则无法识别。`build-installer.ps1` 仍不启用压缩（产物约 100–140 MB）；框架依赖多文件（伴生 `*Setup.dll`）保持兼容。
- 内嵌 `.xprplugin`：读 manifest 资源，按 `XPRPLUG\0` 魔数识别（资源名不限，建议 `TYCHAT_PLUGIN_<id>`），再走完整 `XprPackage` 校验后导入插件库。
- 旧式 zip 载荷：资源为 zip 时把其中插件目录转换为 `.xprplugin`（加密 payload）再导入：zip 根目录含清单（如 `TYCHAT_HUB_PAYLOAD`），或 zip 内 `ExPlugin/<id>/`、`ExPlugin/hub/ServerExPlugin/<id>/` 含清单（如 `TYCHAT_PAYLOAD`，允许带前导路径前缀）。
- **不执行**被识别的 exe；只读资源。读取上限：exe ≤ 512 MiB、资源 ≤ 256 MiB、资源数 ≤ 64；内嵌包仍受 `.xprplugin` 全部输入上限约束。
- v1 不校验 Authenticode 签名；识别不等于信任。NSIS / Inno / 自解压等其它安装器形式不支持。
- 完整格式约定见 `tychat-protocol` 仓的 `docs/xprplugin-format.md` §7。

## License

GPL-3.0-or-later，详见 [LICENSE](LICENSE)。

## 发布者签名、插件源与回滚（§3.5）

- `/verify=<文件.xprplugin>`：校验发布者签名（Ed25519）——有效退出 0；无效/未签名退出 1；结果写入程序目录 `officialplugins-result.txt`。
- 导入时验签：带 `XSIG` 签名且验签失败的包直接拒绝；结构篡改（payload/清单/CRC）由包结构校验拒绝；未签名旧包仍可导入（兼容）。
- 发布者信任：有效签名包的发布者公钥指纹（keyId）记入 `PluginLibrary\.trusted-publishers.txt`。
- `/source=<目录|URL> /check`：读取源里的 `index.json`（`{"plugins":[{"id","version","file"}]}`），列出可更新插件（本地库 vs 源版本）。
- `/update=<id> /source=<源>`：取源中的包，必须**签名有效**且与本地已装包发布者 keyId 一致（不一致拒绝），覆盖前自动备份旧包到 `PluginLibrary\.backups\<id>-<时间戳>.xprplugin`。
- `/rollback=<id>`：用 `.backups` 里最新的 `<id>-*.xprplugin` 还原上一版（还原后再备份当前版）。
- 源 URL 支持 http/https（内网不强制 TLS；签名校验兜底）；本地目录源直接读。
- 图形界面（官方插件安装管理器 `MainForm`）：底部新增「插件源…」「检查更新」「更新选中」「回滚选中」四个按钮——插件源保存在 `PluginLibrary\.source.txt`（一行：本地目录或 http(s) 基地址）；「更新选中」调用与 CLI `/update` 相同的逻辑（验签、发布者一致校验、旧包备份）。
- 客户端（C++）侧已补：`PluginPackage` 验签（Ed25519）、`flags` bit1 加密包解密、插件管理面板「安装插件包…」（签名无效拒绝 / 未签名警告 / 信任此发布者并安装 / 仅本次安装）与「发布者信任…」管理 UI。.NET 8 / .NET 10 安装器 exe 已支持作插件安装器识别：框架依赖多文件读伴生 `*Setup.dll`，单文件（自包含或框架依赖）扫描内嵌托管 PE（`/probe=<文件>` 只读验证、`/import=<文件>` 实测导入）；压缩单文件实测亦可识别（见上）。

## UAC 与 asInvoker（2026-12-20）

- `csharp/app.manifest` 现为 `asInvoker`：启动安装器不再默认弹 UAC。
- 真正需要管理员时才自动提权（`csharp/Elevation.cs`）：`Process.Start` + `Verb=runas` 以原参数重新启动自身（追加内部 `--elevated`），触发 UAC，当前实例退出；已带 `--elevated` 仍非管理员 → 报错（防无限循环）；用户取消 UAC → 报错（静默时写 `*-error.log`，退出码 1）。
- 需要管理员的判定：
  - `TYChatSetup` / `Uninstall.exe`：安装/卸载会写 `Program Files`、`HKLM` 卸载项、公共桌面与 LocalMachine 证书存储，**总是需要管理员**；
  - `HubSetup`：未给 `/DIR=`（默认 TYChat 安装目录）或 `/DIR=` 位于 `Program Files*` / `ProgramData` / `Windows` 时需要；
  - `OfficialPluginsSetup`：写入目标（`PluginLibrary`、`/DIR=`、`/install=` 目标 TYChat 目录）位于系统位置时需要；`/verify`、`/check` 只读，不触发提权；装到用户可写目录（如 `/DIR=D:\\...`）时不弹 UAC。
- `--elevated` 是内部参数，官方安装管理器在解析参数时忽略。
