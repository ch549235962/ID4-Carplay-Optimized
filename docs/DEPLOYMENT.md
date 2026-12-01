# 部署到已有环境

## 前置条件

- Apple Silicon Mac、Python 3.13、Node.js 和 Apple Command Line Tools。当前启动器默认使用 `/opt/homebrew/bin/python3.13` 与 Homebrew Node。
- 已能启动的原始 HU_NBT / QNX 6.5 x86 本地环境；工作区中已有 `NBT-Original`、`NBT-Dev`、`NBT-Dev-Cross`。
- 已有 `zh-CN-carplay-load` 基础配置和可用的本地 QNX 交叉编译环境、FFmpeg 静态库。原厂 HMI 和固件由使用者自行提供。
- `/Applications/MacPlay.app` 版本 1.2.4。先运行原软件一次，完成个人配置与 USB 测试；本项目不会获取、上传或替换认证文件。
- 对所使用的上游模拟器源码及任何本地适配拥有必要授权。仓库不附带上游受限源码。

## 安装与编译

先关闭当前运行的本地服务，再执行。`deploy.py` 会备份被覆盖的源码；图形集成工具也会备份目标文件。

```sh
python3 deploy.py --workspace /path/to/outputs --dry-run
python3 deploy.py --workspace /path/to/outputs
python3 integration/apply_local_graphics.py --workspace /path/to/outputs --dry-run
python3 integration/apply_local_graphics.py --workspace /path/to/outputs

python3 /path/to/outputs/NBT-Dev-Cross/tools/linux_vm.py start
python3 /path/to/outputs/CarPlay-QNX-Native/tools/build_native_hid.py
python3 /path/to/outputs/CarPlay-QNX-Native/tools/build_native_display_bridge.py
python3 /path/to/outputs/CarPlay-QNX-Native/tools/build_native_video.py
python3 /path/to/outputs/NBT-Original/tools/build_renderer.py
python3 /path/to/outputs/CarPlay-QNX-Native/tools/prepare_nbt_native.py
python3 /path/to/outputs/NBT-Launcher/build.py
```

`build_renderer.py` 沿用现有本地图形环境；它以及授权的 ANGLE 库、基础镜像重打包工具需已存在于工作区。编译桥接扩展时读取你本地的上游源码，不会将它复制到本 Git 仓库。旧版编译器需保留 `-march=pentium4`，否则原子操作可能生成 QNX 无法解析的辅助符号。

启动前确认 `NBT-Original/vm/selected-profile.json` 中的 `language` 是 `zh-CN-carplay-native`。首次设置可在已停止的工作区中把该文件写为：

```json
{"language":"zh-CN-carplay-native"}
```

固件中会放入你工作区已有的本地 SSH 主机密钥和授权公钥。这些文件必须由你自己生成并保管，不能提交到公开仓库。仅对本机回环端口 `2225` 开放 guest SSH。

## 日常使用

- 连接 iPhone USB 数据线，双击桌面“NBT CarPlay 启动器”。接收服务先开启，QNX 继续初始化。
- 网页由“打开 NBT 网页”和“打开 CarPlay 状态页”两个按钮手动打开。
- “重新连接 CarPlay”重启接收端并保留虚拟机；“全部停止”先关闭自动恢复，再关闭模拟服务、残留宿主进程及本工作区专用 Linux 编译虚拟机；编译机正常关机，不强杀。
- “开启”还会检查新鲜的 QNX 状态；若启动已超过 60 秒 QNX 时间且确认 HMI 线程为 0，会重启本地 VM 恢复。正在正常初始化或状态过旧时，不据此重启。
- 关闭控制台窗口会保留后台服务。
- 不要同时启动独立 MacPlay 接收端和本项目接收端。

## 无线测试

无线 CarPlay 使用蓝牙发现/认证，视频与音频通过 Wi-Fi。它不是只用蓝牙传画面。

在工作区 `CarPlay-Wireless/config-private.json` 保存你自己的配置；这个文件不能入 Git：

```json
{"bt_address":"00:11:22:33:44:55","wifi_ssid":"YOUR_WIFI","wifi_passphrase":"YOUR_PASSWORD","wifi_channel":48}
```

以上值是占位示例。手机先与 Mac 配对；两端接入允许互访的 Wi-Fi。程序读取当前 Mac 的真实蓝牙地址和当前信道。SSID 因定位权限不可读时保留你明确填写的名称，不会自动读取钥匙串密码或抹掉手机配对。

```sh
python3 /path/to/outputs/MacPlay-NBT/tools/macplay_nbt.py wireless-check
```

准备测试时拔掉 iPhone USB，再点“无线 CarPlay 测试”；只有收到非 USB 接口上的真实手机视频才算无线通过。随时用“切回 USB”恢复有线。当前实测状态见 VALIDATION.md。

## 帧率配置与 60 FPS 试验

仅用于本地模拟器，不会更改实车安装包。先在桌面启动器点击“全部停止”，再执行：

```sh
python3 /path/to/outputs/NBT-Original/tools/video_profile.py --fps 60
```

随后点击“全部开启”，并刷新已打开的 NBT 网页。该模式向手机请求 60 FPS，将网页取帧间隔改为约 16.7 ms；CPU 仍为 `qemu32` / 1 vCPU、内存仍为 512 MiB，保留原先的固定 `icount` 时钟。

**该 60 FPS 模式尚未通过稳定性验证，不作为默认配置。** 2026-11-27 的尝试未实现稳定 60 FPS，当前本机已回退到 30 FPS 请求，见验证记录。静止页面会减少视频帧，网页取帧频率也不等于显示器刷新率。

恢复默认帧率：先点击“全部停止”，执行下列命令，再开启服务：

```sh
python3 /path/to/outputs/NBT-Original/tools/video_profile.py --fps 30
```

用持续画面变化测量实际速率（`--drive` 会往返旋转焦点，不进行选择）：

```sh
python3 /path/to/outputs/CarPlay-QNX-Native/tools/verify_frame_rate.py --seconds 20 --drive --label video-rate
```

测量在窗口起止直接读取 QNX 共享内存计数，以 Mac 单调时钟计时；若解码重启、HMI 退出或显示不再推进，报告标为无效，不会把解码率或请求值当成成功显示帧率。

## 验证与回退

2026-12-01 起，生成本地启动镜像要求外部 BMW-NBT-Emulator 包含 `4488cdad` 的 64 位 TSC／qtime 修复，已验证完整提交为 `ef67edeebf795da836fc60cde1919c0ed1686bbb`。先更新该本地依赖，再执行原有原生 profile 准备步骤；旧 loader 会在写出启动镜像前被拒绝。固件启动指令的精确校验由上游 loader 完成，本项目在 profile 元数据中记录 loader SHA-256 和修复来源。仍保持既有 512 MiB／1 核／30 FPS 请求及固定 icount 模式。

上游新增的 Pillow／Tk 取帧优化属于它的桌面窗口路径，本项目网页显示路径不直接使用它，也不因此安装 Pillow 到日常运行环境。Unicorn 仅用于独立测试虚拟环境，不是运行依赖。版本核对记录见根目录 `upstreams.json`。

```sh
node --test runtime/MacPlay-NBT/tools/avc.test.cjs runtime/MacPlay-NBT/tools/bridge_recovery.test.cjs
python3 runtime/NBT-Original/tools/test_vm_lifecycle.py
python3 /path/to/outputs/MacPlay-NBT/tools/verify_startup.py --cold
python3 /path/to/outputs/MacPlay-NBT/tools/verify_recovery.py
python3 /path/to/outputs/CarPlay-QNX-Native/tools/verify_display_performance.py
```

上述启动、恢复和显示验收有实际副作用：会重启测试 VM、终止本项目拥有的视频/接收进程，或发送成对旋钮动作。不要在需要保持当前手机会话的时刻执行。

持续稳定性检查（先让手机和 HMI 就绪）：

```sh
python3 /path/to/outputs/MacPlay-NBT/tools/verify_stability.py --seconds 300 --guest-seconds 240 --drive
```

该检查不重启服务、不打开网页；每 15 秒发送一组成对旋钮动作。它同时要求至少 300 秒电脑时间和 240 秒 QNX 时间，跨过此前 HMI 心跳故障窗口。报告保存在本地 `MacPlay-NBT/logs/startup-stability-soak.json`，包含新鲜度延迟计数、HMI／会话是否保留和原厂看门狗的新增超时数。连续 30 秒没有新鲜 HMI 状态会失败，较短延迟单独记录；这与逐样本要求低于 5 秒的严格检查不同。

回退时先点“全部停止”，从工作区 `.id4-backups/` 恢复被覆盖的源码，使用你保留的原启动镜像及原渲染器。这里的性能与调度调整仅用于模拟器，不要直接复制到真实车机。真实 NBT 重启按上游 ZGW 流程操作，不运行 `/sbin/shutdown`。

## 停止验收

桌面停止流程不再只依赖最后一份 PID 文件：按当前用户和工作区的精确可执行文件／脚本路径发现历史实例，并捕获接收端子进程；普通停止无效时只对已重新核对归属的宿主工作进程升级结束信号。QNX 模拟 VM 仍走 QMP，独立 Debian 编译 VM 走自己的正常关机工具，不使用宿主进程清理逻辑强杀 VM。系统蓝牙和配对记录不变。启动器仅在进程清单为空后显示“服务已停止”。

可复测（会开启并停止模拟器，最终保持停止）：

```sh
python3 /path/to/outputs/NBT-Launcher/verify_stop.py
python3 runtime/NBT-Original/tools/test_project_processes.py -v
```

首次两轮短启动后立即停止，随后重复停止并观察 12 秒；检查端口 2223、2225、8876、8877、8878、17000、27871、27872 无监听，且模拟器共享 RAM 已释放。报告保存在本地 `NBT-Launcher/stop-verification.json`。编译环境需在下次实际编译时单独开启，不随 CarPlay 启动。
