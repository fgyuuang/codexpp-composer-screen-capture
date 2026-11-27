# 聊天截图 · Composer Screen Capture

Codex++ 拓展：从聊天输入区框选桌面区域，将截图作为图片附件加入当前聊天的草稿。

## 安装

- 在 Codex++ 的「社区拓展」中搜索「聊天截图」或 `composer-screen-capture`。
- 也可以在本仓库的 [Releases](https://github.com/fgyuuang/codexpp-composer-screen-capture/releases) 下载 `composer-screen-capture-v1.0.0.zip`，将内容解压至 Codex++ 本地拓展目录下的 `composer-screen-capture` 文件夹，确保 `codexpp.json` 位于该文件夹根目录。

需要 Windows 桌面版 Codex 和支持 `registerComposerAction`、本地拓展后台的 Codex++。在 Windows 11 上验收；不支持 macOS 或 Linux。

## 使用

1. 点击聊天输入区的相机图标，选择「保留当前窗口」或「隐藏当前窗口」。
2. 拖动框选。按 `Esc` 或右键取消。隐藏模式会暂时最小化 Codex，完成或取消后恢复。
3. 在原聊天输入区确认图片附件，再手动发送。截图过程中切换聊天，不会向其他聊天添加附件。

## 本机权限与数据

只有点击菜单命令时才启动本机 Windows PowerShell 截图组件。它会读取桌面像素，隐藏模式还会最小化并恢复 Codex 窗口。截图由拓展在本机内存中处理，再交给 Codex 原生附件流程；拓展不写系统剪贴板、不自动发送，也不向外部地址上传截图。
