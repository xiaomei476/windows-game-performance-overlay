# Windows 游戏性能顶栏

用独立的置顶窗口查看 CPU、内存、GPU、网络、FPS 和 1% Low。桌面使用 DWM 合成数据，前台应用有可用帧时切换到 PresentMon 统计。

## 构建和使用

需要 64 位 Windows 10/11、Windows 自带的 .NET Framework C# 编译器和 PowerShell。在仓库根目录执行。

```powershell
pwsh -File ./source/game_overlay/run.ps1 -Action Build
pwsh -File ./source/game_overlay/run.ps1 -Action Launch
```

构建会下载并校验 Intel PresentMon。输出在 `work/game-overlay/`，手动移动时将顶栏 EXE 和 PresentMon EXE 放在一起。

托盘右键可显示、隐藏或退出。选「解锁位置」后拖动顶栏，再锁定即可恢复鼠标穿透。使用无边框全屏可同时看到游戏和顶栏。独占全屏可能盖住顶栏。GPU 利用率和温度依赖 NVIDIA 指标，缺失指标显示为不可用。

## 指标与验证

FPS 为最近约 1 秒的 Present 提交帧率。桌面使用 DWM 合成节奏。1% Low 按最近 10 秒中最慢 1% 的帧时间计算，至少需要 100 帧。游戏渲染方式、插帧与独占全屏会影响读数和显示。

```powershell
pwsh -File ./source/game_overlay/run.ps1 -Action Plan
pwsh -File ./source/game_overlay/run.ps1 -Action Verify
```

已知渲染进程可用 `-RenderProcessId` 指定。建议从托盘正常退出，便于清理采集会话。

帧事件采集使用按 MIT 许可分发的 [Intel PresentMon](https://github.com/GameTechDev/PresentMon)。构建时下载其许可文本。
