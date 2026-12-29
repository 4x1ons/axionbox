# 真机验收与架构收口清单

本文记录无法由离线单元测试替代的物理硬件验收项、OCR v3 升级评估步骤，以及 `anchor-locator.exe` 退役评估标准。

## 1. 物理硬件验收矩阵

| 类别 | 验收步骤 | 预期结果 | 状态 / 备注 |
| --- | --- | --- | --- |
| **多屏异构 DPI** | 主屏 100% + 副屏 150%/200%，在两屏分别触发 `CapsLock` HUD 芯片、翻译面板（含追问输入框）与摇鼠寻标 | 芯片贴近光标无偏移，翻译面板无裁剪或模糊，光标放大还原正常 | 待记录 |
| **蓝牙耳机热切换** | 播放音频时执行 `Caps + D`，再断开/重连蓝牙耳机并执行 `axionbox-cli audio` | A2DP 枚举与切换成功，无死锁或音画不同步 | 待记录 |
| **RGB 灯带断连/重连** | 运行 `AxionBox-RgbAmbient` 时插拔 Hi75 USB 或重启 OpenRGB 服务，再执行 `toggle-rgb.ps1` | 无崩溃、无进程泄漏，重连后恢复正常取色推灯 | 待记录 |
| **合盖/睡眠恢复** | Caffeine 开启/关闭各合盖一次并唤醒 | `styx` 盒盖已通过；其他设备按需补充 | `styx` 已通过 |
| **实网翻译/视觉/TTS** | 在线调用腾讯云/阿里云/OpenAI 追问、截图 `ai-vision`、`axionbox-cli tts speak` / `tts stop` | 流式输出顺畅，中止立即生效，无密钥泄露至日志 | 待记录 |

## 2. RapidOCR v3 / PP-OCRv5 基准评估步骤

当前生产 `tools/raycast-scripts/ocr/config.toml` 默认使用 `ocr = "auto"`（WinRT `<100ms` 优先，失败回退 `.venv314` RapidOCR PP-OCRv4）。评估升级至 `rapidocr 3.10.1` 时：

1. 在独立临时 venv（不修改现有 `.venv314`）安装 `rapidocr==3.10.1`。
2. 准备 4 类本地样本（每类 3～5 张，**不入库**）：代码片段、小字号 UI 文本、中英混排段落、表格。
3. 对比 PP-OCRv4 与 v3/v5 的：**字符准确率（CER）、冷启动耗时、单图推理耗时、内存峰值**。
4. 仅当准确率明显优于 v4 且冷启动/内存无回退时，再更新 `requirements.in` / `requirements.lock` 并运行 `tools/raycast-scripts/ocr/install-deps.py --check`。

## 3. `anchor-locator.exe` 收口评估标准

`ImeHudWinUi` 内置的 `CaretTrackerService` 已实现零轮询 WinEvent `OBJID_CARET` 跟踪。退役 `shared/notify/AnchorLocator.cs`、`anchor-locator.exe` 与 `tools/build/` 前，需在以下目标应用中连续 1 周验证无光标丢失：

- VS Code / VSCodium / Zed（Electron / GPU 渲染）
- Windows Terminal / PowerShell
- Chrome / Edge 地址栏与网页文本框
- 系统记事本 / 资源管理器重命名框

验证通过后，可将仅剩的 UIA 回退内聚到 `CaretTrackerService`，清零仓库内最后一个预编译 `.exe`。
