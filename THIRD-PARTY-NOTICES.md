# 第三方组件与许可

ClassroomKit 本体自 1.4.0 起以 **GNU General Public License v3.0 only（GPL-3.0-only）** 开源，版权归 Copyright © 2026 FoolishWiser 及 ClassroomKit 贡献者所有；许可全文见 [LICENSE](LICENSE)。1.4.0 之前的版本仍按各自随附的 MIT 许可分发，已经授予的许可不因本次变更而撤销。

ClassroomKit 是自由软件：你可以再分发和／或修改它，但须遵守 GPL-3.0-only；本软件不提供任何担保，包括适销性或特定用途适用性的默示担保。对应源码由本仓库的发行标签提供：<https://github.com/FoolishWiser/ClassroomKit>。

## 右键菜单管理的设计与规则来源

- 项目：**ContextMenuManager**（Windows 右键菜单管理工具），作者 BluePointLilac 及贡献者；<https://github.com/BluePointLilac/ContextMenuManager>。
- 参考版本：提交 `55507155dd8e49c7ab4606da97f2af192d590dfe`（2024-05-05）；上游以 GPL-3.0 发布。
- 使用与修改说明：ClassroomKit 参考了其菜单场景、注册表位置的领域知识及可逆开关规则，在现有 .NET 8/WPF 架构中重新实现了检测、界面、账本与受控写入，没有引入其 .NET Framework/WinForms 程序集作为运行时依赖。对直接改写自上游的受版权保护代码，源文件会保留来源说明并标注 ClassroomKit 的修改；这些部分与整个发布版一并以 GPL-3.0-only 提供。上游项目不为此修改版提供担保或认可。
- 对应源码：本仓库的 `v1.4.0` 标签及其发行资产对应同一份源码；上游对应源码为上述公开仓库及提交。

以下列出随安装包一起分发的其他第三方资源及其许可与来源；它们不因 ClassroomKit 改为 GPL-3.0-only 而改变许可。

## HarmonyOS Sans 字体

- 文件：`HarmonyOS_SansSC_Regular.ttf`、`HarmonyOS_SansSC_Semibold.ttf`
- 用途：桌面界面字体（以 WPF 资源内嵌进程序，只在本程序内使用，不安装到系统）
- 版权：Copyright © 2021 Huawei Device Co., Ltd.
- 许可：HarmonyOS Sans Fonts License Agreement（随包提供全文：安装目录 `licenses/HarmonyOS-Sans-LICENSE.txt`）
- 说明：未对字体文件做任何修改；字体也未单独对外分发，只作为本软件的一部分提供。

许可要点（以许可原文为准）：

1. 允许在软件中嵌入、捆绑并随软件一起再分发字体；
2. 再分发时须保留版权声明与许可文本，并在文档中注明使用了该字体；
3. 不得单独分发字体文件，不得修改字体、不得使用其保留字体名称（Reserved Font Name）。

## 图标字体

- Segoe MDL2 Assets / Segoe Fluent Icons：Windows 系统自带字体，仅通过字体族名引用，不随包分发。
- 应用图标 `Assets/app.ico`、`Assets/app-64.png`：本项目自制。

## 维词自动领读脚本

- 文件：`src/ClassroomKit.Agent/Weici/automation.js`（以资源内嵌进程序，运行时由 CDP 注入维词页面）
- 来源：Teachers' own weici-autoread experimental project, bundled with permission; no third-party open-source code is included.
- 说明：脚本只在本机已登录的维词窗口里操作页面，不收集账号、密码或页面内容；不使用时不注入。

## .NET 运行时与第三方库

单文件安装包内含 .NET 8 运行时与下列 NuGet 依赖，均以各自许可分发（MIT / Apache-2.0）：

- Microsoft.Extensions.*、System.Text.Json（MIT，.NET Foundation）
- Microsoft.Win32.* / Windows API 互操作代码为本项目自有实现

完整依赖清单见仓库中的各个 `*.csproj` 文件；如需某一依赖的许可全文，请在仓库提 issue。
