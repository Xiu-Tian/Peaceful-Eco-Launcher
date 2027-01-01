# 许可与署名

Peaceful Eco Launcher · EMOCHAN、F1xSky

原创源码采用 MPL-2.0，完整文本见 LICENSE。保留原有署名、许可声明和第三方声明。分发含受 MPL 约束代码的可执行文件时，应向接收者提供对应源码的获取方式。

## 标识与素材

PEL、Peaceful Eco Launcher 的名称、Logo、图标和官方品牌插画不作为 MPL 源代码授权。允许在本仓库及其原样副本中保留标识并用于本地构建；独立发行的修改版请替换品牌标识，不得暗示官方背书。第三方游戏资源、皮肤、截图、厂商图标及翻译资料按各自权利和许可处理，不因本仓库的源码许可改变归属。项目不附带 Minecraft 客户端、游戏音乐或账户数据。

## 第三方组件

- 前端依赖版本与完整性记录见 package-lock.json。React、React DOM、quick-liquid、Liquid Glass React、OpenCC 的声明见 public/assets/licenses/；skinview3d、skinview-utils 和 Three.js 见 public/licenses/。
- 部分图标的来源见 public/assets/loader-icons/SOURCES.txt。Lucide 图标许可保留于 public/index.html。
- WebView2、Roslyn、TinyCC 由 setup:vendor 独立获取，未随本源码包分发。源码包含联机桥接脚本 scripts/mc-relay.ps1。联机模块二进制与 [Ruffle](https://github.com/ruffle-rs/ruffle) 为独立下载项，不包含在源码包内。
- 生成安装包时请同时保留所分发组件的许可与声明。本项目非 Mojang 或 Microsoft 官方产品。
