# NBT 菜单就绪测试

原始 HU_NBT 的官方 Android Auto / CarPlay 文件已安装，但“多媒体”没有菜单时，本工具可读取诊断信息，并在严格匹配版本后进行一次性“远程应用就绪”事件补发实验。

**实验版：补发和菜单恢复已在隔离 QNX 虚拟机验证，尚未在实体车辆验证。调试调用失败时可能需要通过车辆网关重启 NBT。请停车并保持供电稳定。** 本工具不会开通 SSH、获取 root 密码或升级固件。

## 下载与操作

[Windows x64 / Mac Apple Silicon 下载](https://github.com/ch549235962/ID4-Carplay-Optimized/releases/tag/ready-test-v0.1.0)。两个下载包都包含运行环境，无需安装 Python 或 .NET。

1. ENET 连接自己的主机，输入主机 IP、SSH 端口和 root 密码，先点“检查与记录”。
2. Mac 同时连接 Wi-Fi 时，可选择 ENET 对应的有线网卡；程序只约束自身连接，不修改系统路由。
3. 仅当版本匹配、插件未加载、运行时检查通过，且本车网关可用时，才进行“补发一次（实验）”。
4. 查看车机“多媒体”菜单，并导出日志 ZIP。插件初始化成功不代表手机 CarPlay、声音或控制已验证。

详细说明：[Windows](使用说明.txt)、[Mac](mac/使用说明-Mac.txt)。macOS App 为本地 ad-hoc 签名，未做 Apple 公证；Windows EXE 未签名。

## 支持范围与实现

只接受已验证 HMI 主程序 SHA-256：

```text
554b67d4d6317cfb1715d544874fae8ddd2c975be503c9e2514e2dc2f3a0d693
```

同时核对 JayJay3071 官方 `2026.11.28` 的五个插件文件。CIC、NBT Evo、ID5/ID6、其他主程序和修改过的插件文件会被拒绝。不要通过改哈希常量绕过版本检查。

工具通过 QNX `/proc` 调试接口，在 HMI 的显示调用处设置临时断点，调用原生加载器装入 RAM 测试模块，恢复调用上下文后才允许投递一次事件。它不是 E-Sys 编码开关，也不是已验证的实车修复方案。

临时文件位于 `/fs/ram3/NbtReadyTest`，不改固件文件、NCD 编码或自启动配置。模块发送一次后结束工作线程；已加载模块保留到 HMI 正常重启。无法确认加载调用和上下文恢复时，程序尝试通过已确认的本车网关恢复，不自动重试补发。**实车故障恢复仍未验证，不能保证所有异常都能自动恢复。** 不要运行 `/sbin/shutdown`。

## 日志与验证

日志包含时间、执行阶段、退出码、HMI 哈希、临时文件回读校验、调试上下文恢复、事件结果、前后库映射及系统日志，可一键导出 ZIP。程序不保存 root 密码、SSH 私钥或手机配对数据。系统日志可能包含设备信息，公开分享前请检查。

- Windows：`%LOCALAPPDATA%\NBTReadyTest\logs\`
- Mac：`~/Library/Application Support/NBT Ready Test/logs/`
- [共享核心及原生工具验证范围](validation.json)
- [Mac 窗口、网卡绑定、日志与虚拟机联测](mac/validation.json)

Mac 原生窗口启动已在本机检查。共享控制逻辑分别完成 QNX 虚拟机联测，补发后库加载、初始化标记与菜单均出现。Windows GUI 尚未在 Windows 机器上运行验证；实体车辆补发、实际网关故障恢复及手机会话均未验证。上述记录不能证明任意实车没有菜单都由同一个原因造成。

## 开发构建

使用 .NET 10 SDK。仓库的 `payload` 包含本项目编写、已校验的 QNX 工具，不包含 BMW 固件、QNX SDK 或 QNX 系统库。

```sh
dotnet run --project tests/NbtReady.Tests.csproj
dotnet publish app/NbtReady.Windows.csproj -c Release -r win-x64 -p:DebugType=None -p:DebugSymbols=false -o dist/windows-x64
```

在 Apple Silicon Mac 安装 .NET 10 SDK 和 Xcode 命令行工具后：

```sh
python3 mac/build_app.py
```

如需改动原生工具，用自己的 QNX 6.5 x86 开发环境设置 `QNX_HOST`、`QNX_TARGET`，再运行 `python3 build_native.py`。可通过 `QNX_CC` 指定编译器及其参数；重新编译后需要重新验证，旧验证记录不会自动适用于新二进制。

代码许可见 [LICENSE.txt](LICENSE.txt)，依赖见 [第三方说明](第三方说明.txt)。源项目为 [JayJay3071/nbt-android-auto](https://github.com/JayJay3071/nbt-android-auto)，本工具由此仓库独立开发，不是 JayJay 的官方发行版。
