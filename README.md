# tychat-installer

TYChat 安装器源码集合：C# 单文件安装器（用 .NET Framework 4 的 `csc.exe` 编译，不依赖 NSIS / Inno / 外部运行时）。

## 目录

| 路径 | 说明 |
|---|---|
| `csharp/TYChatSetup.cs` | 客户端安装器：内嵌 `payload.zip`，解压到目标目录；支持 `/S`、`/DIR=`、`/uninstall` 等 |
| `csharp/HubSetup.cs` | Hub 插件安装器（把 Hub 安装进客户端 `ExPlugin\hub` 等） |
| `csharp/OfficialPluginsSetup.cs` | 官方插件安装管理器：内置 / 导入 `.xprplugin`、插件库、导出/导入 `.zipx` 集合、静默 `/import=` `/install=` `/zipx=` `/export=` 等 |
| `tychat.iss` / `tychat.nsi` | 历史 Inno / NSIS 安装脚本（仅参考） |
| `csharp/*.ico`、`csharp/app.manifest` | 图标与清单资源 |

`OfficialPluginsSetup.cs` 内含 `.xprplugin` 解析/解密与 `.zipx` 处理的独立实现；格式契约见
`tychat-protocol` 仓的 <https://github.com/TYChat-org/tychat-protocol/blob/main/docs/xprplugin-format.md>。

## 构建

本仓只放安装器源码，**构建/签名由伞仓 `tychat` 的发布脚本编排**（`scripts/build-installer.ps1`、
`scripts/build-all.ps1`），因为需要其他子仓的产物：

```powershell
# 在伞仓 tychat 根目录（已拉齐 submodules）
pwsh -NoProfile -File scripts/build-all.ps1                # 客户端安装器 + Hub 安装器 + 官方插件安装管理器
pwsh -NoProfile -File scripts/build-installer.ps1 -OfficialPlugins   # 单独构建官方插件安装管理器
```

输入产物（由 `scripts/package.ps1` 生成）：`dist/TYChat/`、`dist/TYChat-Hub-Plugin/`，以及
`tychat-plugin-sdk` 仓的 `xprpack.cjs`（用于内嵌 `.xprplugin`）。

## License

GPL-3.0-or-later，详见 [LICENSE](LICENSE)。
