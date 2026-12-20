# dsh-adsh

ADSH（Ask DeepSeek Harness）——DSH 插件：在任意应用输入 `/adst`（核验真实性）或 `/adsr`（解释），立即冻结画面并进入扁平风格的框选截屏页（淡青色选区、左下角图形化提示、走马灯同步播放）→ 截图交给 DSH 已配置模型联网搜索并回答 → 置顶悬浮窗流式显示。截图设置集成在 DSH「设置 → ADSH」。

- 使用说明见 [docs/DETAIL.md](docs/DETAIL.md)。
- 联网搜索查不到任何信息时，回答固定为「无法确认」，不猜测、不编造。
- Host 插件：`index.js`；Client（模式按钮 + 设置页）：`client.js`；Windows 悬浮层助手：`helper/AdshHelper.cs`（已编译为 `helper/AdshHelper.exe`）。
- 重新编译助手：`helper/build.ps1`（使用 .NET Framework 4.x `csc.exe`）。

## 安装

1. 在 DSH 插件管理器中安装本目录（本地 bundle）。
2. 点击对话框工具栏的「ADSH 模式」开启全局监听。
3. 在任意应用输入 `/adst` 或 `/adsr` 触发截屏提问。

## 环境

- Windows 10/11，需要 .NET Framework 4.x（用于自带的 `helper/AdshHelper.exe`）。
- DSH 需已配置可用的模型 API；联网核验依赖 DSH 的 `web_search` / `web_fetch`。

## 许可证

[MIT](LICENSE)
