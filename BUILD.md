# 在 Windows 上构建 PEL 1.4.4 Beta

本文适用于公开源码。构建不需要官方反馈密钥、签名私钥或游戏账号。生成的是本地测试版，不会签发官方更新清单。

## 1. 准备环境

使用 Windows 10 / 11 x64，安装 Node.js 24 LTS（含 npm）、JDK 21、.NET Framework 4.8 和 WebView2 Runtime。将 JDK 的 bin 目录加入 PATH。测试还需要 Edge 或 Chrome 和可交互的桌面会话。

把源码完整解压到独立、可写的本地目录，不要在压缩包、同步链接或现有游戏目录内构建。在包含 package.json 的目录打开普通 PowerShell，检查环境：

```powershell
node -v
npm.cmd -v
javac -version
Get-Command powershell.exe,curl.exe,tar.exe
```

## 2. 安装依赖并编译

依次运行，每步成功后再执行下一步：

```powershell
npm.cmd ci
npm.cmd run setup:vendor
npm.cmd run build
```

- ci 按 package-lock.json 安装前端依赖。setup:vendor 联网获取 WebView2 SDK、Roslyn 和 TinyCC，并按 scripts/build-toolchain.mjs 校验工具链。
- build 会打包前端、用 javac 编译 OptiFine 辅助类、编译 C# 主程序和原生引导程序。联机桥接脚本来自 scripts/mc-relay.ps1，无需手动复制 vendor 文件。
- 输出为 build/PeacefulEcoLauncher.exe 和同名 .sha256 文件。仅修改代码时通常只需重新执行 build。不要把 build 当作游戏目录，也不要提交其中的运行数据。

## 3. 校验并测试

```powershell
Get-FileHash .\build\PeacefulEcoLauncher.exe -Algorithm SHA256
Get-Content .\build\PeacefulEcoLauncher.exe.sha256
npm.cmd test
npm.cmd run test:features
```

前两项的摘要应相同，大小写可忽略。默认测试检查版本、公告、产物摘要、播放器、主题、响应式布局及窗口行为；专项测试覆盖中转节点、房间环境对比和拖入导入。测试期间可能出现浏览器和启动器窗口。界面测试不代表真实跨网络联机、第三方资源可用性或安全软件扫描结果。

## 4. 常见问题

| 现象 | 处理方法 |
| --- | --- |
| 找不到 javac | 安装完整 JDK 21，配置 PATH 后重开终端。 |
| npm.ps1 无法运行 | 直接使用上面的 npm.cmd 命令。 |
| 下载失败、工具缺失或摘要不匹配 | 检查网络和代理，在全新源码目录重新执行安装步骤。不要跳过哈希校验或修改预设摘要。 |
| EXE 无法替换 | 退出正在运行的测试启动器，再重新构建。 |
| 页面空白或窗口测试失败 | 检查 WebView2 Runtime 和浏览器安装，使用已登录的交互式桌面。 |
| 安全软件告警 | 暂停运行，记录文件摘要、检测名称、系统及安全软件版本，反馈时不要附带账号或密钥。 |

## 5. 维护与提交

- 正式页面在 public/，前端组件在 src/，桌面端在 cs/，引导程序在 native/。不要编辑生成的 bundle。
- 升版时同步 assets/version.txt、package.json、package-lock.json 根版本、README 当前版本和公告、CHANGELOG 首条记录。运行 npm.cmd run check:release-metadata，再构建并测试。
- 上传 GitHub 时将解压后的源码目录内容放在仓库根目录，保留 .gitignore、LICENSE 和 NOTICE.md。不要提交 node_modules、vendor、build、账号、日志、私钥或本机服务配置。
- 本地摘要只用于比较文件是否一致，不是发布者签名。独立发行前应配置自己的更新与反馈服务，并核对第三方许可。
