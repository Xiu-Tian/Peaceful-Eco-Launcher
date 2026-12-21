<div align="center">

# Peaceful Eco Launcher

PEL 是一个 Windows 上的 Minecraft Java 版启动器。装游戏、找模组、理存档，或者临时开个房间和朋友玩，都可以在这里完成。

<sub>支持系统：Windows 10 / 11（x64） · **当前版本：1.3.6 BetaFix**</sub>

</div>

[ [下载启动器（GitHub Releases）](https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/releases) ] [ [夸克网盘](https://pan.quark.cn/s/30adaf0cf935#/list/share) ] [ [官网](https://www.peacefulecolauncher.com/) ]

PEL 暂不开源，不过后续会开放源码。GitHub 页面用于提供下载和版本公告。

## 1.3.6 BetaFix 更新

- 优化部分UI交互动画
- 优化整合包实例图标
- 优化储存管理的深度搜索功能
- 添加引导中启动器快捷方式
- 添加下载任务详细写入位置
- 修复各别已知或反馈的BUG

## 第一次用 PEL

前往 [Releases](https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/releases) 下载最新的 `PeacefulEcoLauncher.exe`，把它放到打算长期使用的文件夹里，再双击打开。先登录账号和游戏目录，就可以去「下载」页安装游戏了。若系统缺少 .NET Framework 4.8 或 WebView2，启动器会给出提示。

**下载安全提醒：** 如果使用 Edge 浏览器下载，可能会看到“通常不会下载……请在打开前确保信任……”的安全提示。处理步骤：将光标移到下载列表 → 点击列表右侧的三个点 → 选择「保留」→ 点击删除右侧的倒三角 → 选择「仍然保留」。

**日志目录：** `%LOCALAPPDATA%\PEL\Logs` 下按 `launcher`（启动器）、`startup`（启动诊断）、`games`（游戏启动）、`downloads`（下载性能）分类；旧版启动器的常见日志会在启动时归类。启动卡住时优先提供 `startup\startup-latest.txt`。**数据目录：** 设置保存在程序目录的 `Launcher` 文件夹；运行时、日志、Java 和其他大型数据保存在用户数据目录。旧版 `PEL.portable` / `Geode.portable` 标记不再启用便携模式，旧数据会按启动器的数据迁移逻辑处理。

**已经装过游戏？** 不用重新下载。打开「存储位置 → 导入或找回游戏目录」，可以检测 PCL2、HMCL 或旧版 PEL 的目录，也可以手动添加 `.minecraft`。导入只是登记位置，不会移动或删除你的文件。

**有正版账号？** 选 Microsoft 登录，会跳到系统浏览器授权，不需要在 PEL 里输入微软密码。你也可以使用离线账号或第三方皮肤站登录。新版把账号保存在当前 Windows 用户的加密存储中，因此同一 Windows 用户下不同目录的新版 PEL 可共用账号；首次升级时会合并旧版按目录保存的账号。不同 Windows 用户或电脑之间不共享。分享启动器时只发 EXE，不要附带包含个人配置和日志的 `Launcher` 文件夹。

## 平时能用它做什么

- **装版本和整合包：** 支持原版和 Fabric、Forge、NeoForge 等加载器。缺少合适的 Java 时，可以在启动器里下载安装。
- **找模组、光影和材质包：** 在资源页搜索 Modrinth 和 CurseForge，按游戏版本和加载器筛选。购物车支持「批量安装到已有实例」（仅模组）和「检查并安装新版本」（新建实例）；两种方式都先预览清单，再确认安装。
- **管理已有版本：** 点左侧游戏列表里的实例，就能管理它的模组、存档、截图、光影和材质包。常用的键位和模组配置也可以存成预设，换版本时不用从头调。
- **和朋友联机：** 联机模块主页中有详细的联机步骤，包含房主和好友的联机方法。游玩时房主需要让游戏和 PEL 都保持运行。如果用的是整合包，要对齐双方的游戏版本和模组。

## 更新和反馈

主页的「启动器更新」可以检查新版，下载完成后会自动重启启动器。如果遇到更新失败可以手动更新，点启动器主页的「导入更新包」手动选择 EXE。

遇到问题，可以点启动器右上角的「反馈」说一下在哪个页面、点了什么、出现了什么提示。有截图或日志可以一并附上，发送前记得遮掉个人信息。

<div align="center">

**注意事项**

**不要只发：「打不开」「为什么 XXX」「怎么 XXX」**

<img width="628" height="355" alt="反馈问题时请说明具体页面、操作和提示" src="https://github.com/user-attachments/assets/fdf5aee8-ebbc-4235-b6e9-e5869a2e1b3e" />

</div>

**升级或排查启动失败：** 关闭旧版后，只替换原目录的 `PeacefulEcoLauncher.exe`，不用删除 `Launcher` 文件夹或重装游戏。若弹窗提示无法准备数据目录，请附上完整截图，保留失败阶段、Windows 错误码和进程完整性级别。

如果旧版安装整合包时提示找不到 `client.lzma`，覆盖升级后可以重新导入原来的整合包 ZIP，不需要清空游戏目录。

如果已经生成日志，可在 `%LOCALAPPDATA%\PEL\Logs\startup` 查找 `bootstrap.log`、`startup-latest.txt` 和 `update.log`；界面与启动器错误日志在 `%LOCALAPPDATA%\PEL\Logs\launcher`。如果在日志目录创建前就退出，发弹窗截图即可。

## 制作启动器的初衷

我们做这个启动器原因很简单，只想让玩我的世界这件事变得简单。每次想装个模组、加个光影，光是安装就特别麻烦，甚至根本不知道从哪下手；装错一个就启动不了，报错还看不懂。我们做的事情就一件：把这些麻烦都揽过来，让安装变得简单。选好想要的，点一下，剩下的交给启动器。

## 作者与声明

**作者 EMOCHAN · F1xSky**

**声明**

- 禁止在非授权情况下私自买卖该启动器
- 禁止在转发后未声明原作者、出处
- 禁止反编译公开源码

*一切违规相关声明内容将追究相应的责任*
