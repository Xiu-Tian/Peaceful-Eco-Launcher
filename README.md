<div align="center">

# Peaceful Eco Launcher

PEL 是一个 Windows 上的 Minecraft 启动器，支持 Java 版和基岩版。装游戏、找模组、理存档，或者临时开个房间和朋友玩，都可以在这里完成。

<sub>支持系统：Windows 10 / 11（x64） · **当前版本：1.4.4 Beta**</sub>

</div>

[下载启动器（GitHub Releases）](https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/releases) · [夸克网盘](https://pan.quark.cn/s/30adaf0cf935#/list/share)

本仓库是 PEL Windows 桌面客户端源码，保留五套主题。上面的下载地址指向官方发行版，不是本地编译结果。

## 从源码构建

[完整构建说明、验证与常见问题](BUILD.md)

在 Windows 10 / 11 x64 普通用户终端执行。安装 Node.js 24 LTS（含 npm）、JDK 21（javac 加入 PATH）、.NET Framework 4.8 和 WebView2 Runtime。需要系统自带的 PowerShell、curl.exe、tar.exe。首次安装依赖需要联网。

```powershell
npm.cmd ci
npm.cmd run setup:vendor
npm.cmd run build
npm.cmd test
npm.cmd run test:features
```

输出：`build/PeacefulEcoLauncher.exe`。构建脚本会从 Java 源码生成 OptiFine 辅助类、打包网页并编译 C# 和原生引导程序。工具链下载和校验见 scripts/build-toolchain.mjs。测试需要本机安装 Edge 或 Chrome。

- 公开版不附带官方反馈凭据、服务器后台和个人数据。默认不连接统计服务，反馈入口打开 GitHub Issues。作者照片用姓名首字母代替。
- CurseForge 和翻译服务密钥由使用者自行配置。不要提交密钥、用户数据或带凭据的发行包。
- 自编译版本仍使用官方更新地址、联机资源和在线服务。独立发行前请替换更新源、应用标识和反馈地址，避免被官方版本覆盖。测试请使用空目录，不要覆盖已有游戏数据。
- 兼容部分 Flash 游戏的 Ruffle 组件按需下载，源码包不含游戏、音频包或 Ruffle 二进制文件。
- 本地构建生成 EXE 和 .sha256 摘要，不生成官方更新清单。

## 1.4.4 Beta 更新

- 联机页支持添加、检测和删除自定义中转节点。
- 房间成员可以互相对比游戏版本、加载器和已启用的模组，方便排查联机时的环境差异。
- 将文件拖入启动器即可识别支持的资源类型，并选择目标实例导入。
- 在资源页查找模组时，可按已安装的游戏实例筛选。
- 资源页支持在网格视图和列表视图之间切换。
- 在基岩版资源页粘贴 MCPEDL 项目链接，可查找 CurseForge 上的对应资源。
- 优化启动器的构建和打包流程，降低安全软件误报的可能性。
- 改进界面交互，优化启动和资源加载性能。
- 修复部分已知漏洞和稳定性问题。

## 第一次用 PEL

前往 [Releases](https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/releases) 下载最新的 `PeacefulEcoLauncher.exe`，把它放到打算长期使用的文件夹里，再双击打开。先登录账号和游戏目录，就可以去「下载」页安装游戏了。若系统缺少 .NET Framework 4.8 或 WebView2，启动器会给出提示。

**下载校验：** 请核对发布来源和文件的 SHA-256 摘要。若安全软件提示风险，请暂停运行并反馈检测名称和文件摘要。

**日志目录：** `%LOCALAPPDATA%\PEL\Logs` 下按 `launcher`（启动器）、`startup`（启动诊断）、`games`（游戏启动）、`downloads`（下载性能）分类；旧版启动器的常见日志会在启动时归类。启动卡住时优先提供 `startup\startup-latest.txt`。**数据目录：** 设置默认保存在 EXE 同目录的 `PEL` 文件夹。新版首次启动会自动迁移旧版 `Launcher` 的数据；若文件同名且内容不同，保留 `PEL` 中的文件，旧文件另存为 `.legacy-…` 备份；运行时、日志、Java 和其他大型数据保存在用户数据目录。旧版 `PEL.portable` / `Geode.portable` 标记不再启用便携模式，旧数据会按启动器的数据迁移逻辑处理。

**已经装过游戏？** 不用重新下载。打开「存储位置 → 导入或找回游戏目录」，可以检测 PCL2、HMCL 或旧版 PEL 的目录，也可以手动添加 `.minecraft`。导入只是登记位置，不会移动或删除你的文件。

**有正版账号？** 选 Microsoft 登录，会跳到系统浏览器授权，不需要在 PEL 里输入微软密码。你也可以使用离线账号或第三方皮肤站登录。新版把账号保存在当前 Windows 用户的加密存储中，因此同一 Windows 用户下不同目录的新版 PEL 可共用账号；首次升级时会合并旧版按目录保存的账号。不同 Windows 用户或电脑之间不共享。分享启动器时只发 EXE，不要附带包含个人数据的 `PEL` 或旧版 `Launcher` 文件夹。

## 晶透主题与 Windows 兼容性

在「设置 → 外观」中选择「晶透」，启动器会自动模糊窗口背后的桌面。晶透不分白天和黑夜。「背景透明度」只改变底板的染色，调到 100% 仍保留模糊，不会让文字和图标变淡。晶透默认使用浅色字，浅色桌面可改用深色字。已有的手动选择会保留。

- **Windows 10**：使用系统桌面模糊。
- **Windows 11（内部版本 22000 起）**：使用亚克力模糊。启用晶透桌面模糊时，PEL 只关闭自身窗口的系统过渡动画，减少最大化和还原时的闪烁。
- **桌面模糊不可用时**：使用纯色底板，暂时停用透明度滑杆。若想显示桌面，请确认 Windows 的「个性化 → 颜色 → 透明效果」已打开。高对比度或要求减少透明效果时，界面优先保证文字清晰。

## 平时能用它做什么

- **装版本和整合包：** 支持原版和 Fabric、Forge、NeoForge 等加载器。缺少合适的 Java 时，可以在启动器里下载安装。
- **找模组、光影和材质包：** 在资源页搜索 Modrinth 和 CurseForge，按游戏版本和加载器筛选。购物车支持「批量安装到已有实例」（仅模组）和「检查并安装新版本」（新建实例）；两种方式都先预览清单，再确认安装。
- **资源翻译：** 优先使用本地词库和缓存。缺失的简介按项目 ID 向 MCIM 批量查询，未命中时才用已配置的 DeepSeek 补译。没有译文会保留原文，可点「重试未翻译项」。如需补充译名，在设置文件同目录创建 UTF-8 的 `resource-zh.tsv`，每行用制表符分隔平台（`Modrinth` 或 `CurseForge`）、项目 ID（区分大小写）、参考 slug、中文名和可选简介，重启后生效。
- **个人服务密钥：** 开源版不含内置密钥。需要使用 CurseForge 或 AI 翻译时，请在「设置 → 下载 → 个人服务密钥（可选）」中自行配置，密钥仅为当前 Windows 用户加密保存。
- **管理已有版本：** 点左侧游戏列表里的实例，就能管理它的模组、存档、截图、光影和材质包。常用的键位和模组配置也可以存成预设，换版本时不用从头调。
- **和朋友联机：** 联机模块主页中有详细的联机步骤，包含房主和好友的联机方法。游玩时房主需要让游戏和 PEL 都保持运行。如果用的是整合包，要对齐双方的游戏版本和模组。

## 更新和反馈

主页的「启动器更新」可以检查新版，下载完成后会自动重启启动器。如果遇到更新失败可以手动更新，点启动器主页的「导入更新包」手动选择 EXE。

开源版右上角的「反馈」默认打开 [GitHub Issues](https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/issues)。请说明复现步骤和实际提示，发布前请检查截图和日志，删除个人信息和凭据。

<div align="center">

**注意事项**

**不要只发：「打不开」「为什么 XXX」「怎么 XXX」**

<img width="628" height="355" alt="反馈问题时请说明具体页面、操作和提示" src="https://github.com/user-attachments/assets/fdf5aee8-ebbc-4235-b6e9-e5869a2e1b3e" />

</div>

**升级或排查启动失败：** 关闭旧版后，只替换原目录的 `PeacefulEcoLauncher.exe`，保留原有数据文件夹即可，不用手动改名，也不用重装游戏。若弹窗提示无法准备数据目录，请附上完整截图，保留失败阶段、Windows 错误码和进程完整性级别。

如果旧版安装整合包时提示找不到 `client.lzma`，覆盖升级后可以重新导入原来的整合包 ZIP，不需要清空游戏目录。

如果已经生成日志，可在 `%LOCALAPPDATA%\PEL\Logs\startup` 查找 `bootstrap.log`、`startup-latest.txt` 和 `update.log`；界面与启动器错误日志在 `%LOCALAPPDATA%\PEL\Logs\launcher`。如果在日志目录创建前就退出，发弹窗截图即可。

## 制作启动器的初衷

我们做这个启动器原因很简单，只想让玩我的世界这件事变得简单。每次想装个模组、加个光影，光是安装就特别麻烦，甚至根本不知道从哪下手；装错一个就启动不了，报错还看不懂。我们做的事情就一件：把这些麻烦都揽过来，让安装变得简单。选好想要的，点一下，剩下的交给启动器。

## 作者与许可

EMOCHAN · F1xSky

本项目原创源代码采用 [Mozilla Public License 2.0](LICENSE)。标识、素材及第三方组件的适用范围见 [NOTICE.md](NOTICE.md)。
