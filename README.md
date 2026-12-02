# 拾字

拾字可以从屏幕或图片中提取文字，保留识别出的换行。macOS 版使用 Apple Vision，Windows 版使用 Windows.Media.Ocr。截图和文字只在当前会话中使用。

## Windows

适用于 Windows 10 22H2 和 Windows 11，安装包内含 x64 桌面运行时。[下载 Windows 版](https://github.com/mingx-ai/shizi-ocr/releases/tag/windows-v1.0.0)

1. 从发布页下载 `Shizi-1.0.0-Windows-x64.msix` 和 `Shizi-Publisher.cer`。此社区版本使用自签名发布证书。请先核对发布说明中的 SHA-256，再把公钥证书安装到「本地计算机 → 受信任的人」证书存储区，这一步需要管理员权限。
2. 双击 MSIX 选择「安装」，从开始菜单打开「拾字」。
3. 按 **Ctrl+Shift+2** 或点击「截屏取字」，拖动框选，松开后自动识别。按 **Esc** 或右键取消。用 **Ctrl+O** 可以导入已有图片。
4. 在右侧拖选所需文字，按 **Ctrl+C** 复制，然后到目标应用按 **Ctrl+V** 粘贴。点击「复制全文」可以复制整段结果。

窗口底部可以选择本机已安装的 OCR 语言。所需语言缺失时，点「语言设置」，在 Windows 中安装对应语言的光学字符识别组件，返回拾字后即可选用。全局快捷键在应用运行期间生效，窗口最小化时也能使用。

## macOS

支持 macOS 13 及以上的 Apple Silicon 和 Intel Mac。[下载 macOS 版](https://github.com/mingx-ai/shizi-ocr/releases/tag/v1.0)

1. 解压后将「拾字.app」拖到「应用程序」，双击打开。
2. 点击「截屏取字」，或在其他应用中按 **⌘⇧2**。在目标屏幕上拖动框选区域，松开后自动识别。按 **Esc** 取消。
3. 在结果的文字区域拖选需要的部分，按 **⌘C**，再切换到目标应用按 **⌘V**。也可以点击复制按钮直接复制全文或选区。

应用运行期间，菜单栏的取字图标可以启动截图或重新打开结果窗口。关闭窗口后仍可用快捷键截图，按 **⌘Q** 退出应用。如果快捷键已被占用，使用菜单栏的「截屏取字」即可。

第一次截图时，根据系统提示在「系统设置 → 隐私与安全性 → 录屏与系统录音」（早期系统称「屏幕录制」）允许拾字录屏。系统如提示重新打开应用，照提示操作即可。也可以使用窗口中的图片导入按钮或 **⌘O** 打开现有图片，无需录屏权限。

## 从源码构建

**Windows** 需要 .NET 10 SDK、PowerShell 7 和 Windows SDK（含 MakeAppx、SignTool）。在 Windows 的项目根目录运行下面的命令，会生成使用本地测试证书签名的 MSIX 和公钥证书。若已有与清单 Publisher 匹配的签名证书，可改用 `-SigningThumbprint` 指定证书。

```powershell
./Scripts/build-windows.ps1 -CreateTestCertificate
```

在有 Swift 5.9 或更新版本及 macOS 14 或更新 SDK 的 Mac 上运行以下命令。脚本会生成同时包含 Apple Silicon 和 Intel 架构的本地签名应用。

```sh
./Scripts/build.sh
open build/拾字.app
```
