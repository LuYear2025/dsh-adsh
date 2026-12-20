# dsh-adsh

ADSH（Ask DeepSeek Harness）——DSH 插件：在任意应用输入 `/adst`（核验真实性）或 `/adsr`（解释），立即冻结画面并进入扁平风格的框选截屏页（淡青色选区、左下角图形化提示、走马灯同步播放）→ 截图交给 DSH 已配置模型联网搜索并回答 → 置顶悬浮窗流式显示。截图设置集成在 DSH「设置 → ADSH」。

- 使用说明见 [docs/DETAIL.md](docs/DETAIL.md)。
- 联网搜索查不到任何信息时，回答固定为「无法确认」，不猜测、不编造。
- Host 插件：`index.js`；Client（模式按钮 + 设置页）：`client.js`；Windows 悬浮层助手：`helper/AdshHelper.cs`（已编译为 `helper/AdshHelper.exe`）。
- 重新编译助手：`helper/build.ps1`（使用 .NET Framework 4.x `csc.exe`）。

## 安装

**直接在线安装（推荐）**

1. 在 DSH 侧栏打开「插件」→「添加插件」。
2. 填入 GitHub 地址：`https://github.com/LuYear2025/dsh-adsh`
3. 安装后选择「立即启用」，再点击对话框工具栏的「ADSH 模式」开启全局监听。

**本地目录安装**

1. 下载/克隆本仓库到本地。
2. 在「添加插件」中填入本地目录的绝对路径（或选择本地目录）并安装。
3. 点击对话框工具栏的「ADSH 模式」开启全局监听。

安装后，在任意应用输入 `/adst` 或 `/adsr` 即可触发截屏提问。

## 环境

- Windows 10/11，需要 .NET Framework 4.x（用于自带的 `helper/AdshHelper.exe`）。
- DSH 需已配置可用的模型 API；联网核验依赖 DSH 的 `web_search` / `web_fetch`。

## 许可证

[MIT](LICENSE)
