# Somnium

Somnium 是一个 Windows 全屏视觉小说启动器。游戏以Coverflow的形式轮播呈现，翻面后显示海报、简介和启动按钮。支持本地海报视频、搜索和拖动排序。

从 [GitHub Releases](https://github.com/Wuesbland/Somnium/releases) 下载 Windows x64 便携包。完整解压后运行 `Somnium.exe`。

## 构建与运行

在 Windows 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，然后在仓库目录运行以下命令。

```powershell
pwsh -File tools/Prepare-LibVlc.ps1
dotnet run --project Somnium.csproj -c Release
```

生成 Windows x64 便携程序时，可使用以下命令。运行发布目录中的 `Somnium.exe`。

```powershell
dotnet publish Somnium.csproj -c Release -r win-x64 --self-contained true
```

## 操作

- 鼠标滚轮或左右方向键切换封面。左键、空格或回车翻到详情。翻面途中右键从当前角度折返。
- 鼠标移到上边缘或按上方向键唤出设置图标。进入设置后可以添加游戏的 `.exe`，并编辑封面、海报和视频。
- 鼠标移到左边缘可打开搜索。右键返回，空白游戏库也可以通过设置添加游戏。

应用将游戏库与设置保存在当前用户的 `%LOCALAPPDATA%\Somnium`。游戏及其素材由使用者自行添加。

## 视频兼容播放

便携包自带 VideoLAN LibVLC 3.0.24，可播放 AV1 等格式的海报视频。构建脚本从 VideoLAN 获取同版本的原始组件，构建时复制到程序旁的 `media` 文件夹。对应源码和许可见 [第三方说明](THIRD_PARTY_NOTICES.md)。

## 许可

项目代码和 Somnium 原创图标使用 [MIT 许可证](LICENSE)。第三方字体和视频组件适用各自的许可。 [第三方说明](THIRD_PARTY_NOTICES.md)
