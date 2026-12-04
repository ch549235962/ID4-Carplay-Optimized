import AppKit
import SwiftUI
import UniformTypeIdentifiers
import Darwin

struct Adapter: Identifiable, Equatable {
    let id: String
    let label: String
    let addresses: [String]
}

@MainActor final class TestModel: ObservableObject {
    @Published var host = "169.254.199.99"
    @Published var port = "22"
    @Published var password = ""
    @Published var gateway = ""
    @Published var source = ""
    @Published var adapters: [Adapter] = []
    @Published var parked = false
    @Published var busy = false
    @Published var ready = false
    @Published var compatible = false
    @Published var pluginLoaded = false
    @Published var attempted = false
    @Published var status = "先连接 ENET，再点击“检查与记录”。"
    @Published var output = ""
    @Published var logFolder = ""
    private var backend: Process?
    private var input: FileHandle?
    private var reader: LineReader?
    private var stderrReader: LineReader?
    private var kinds: [String: String] = [:]
    private var terminating = false
    var canPost: Bool { ready && !busy && compatible && !pluginLoaded && !attempted && parked }

    func start() {
        guard let resources = Bundle.main.resourceURL else { status = "找不到应用资源。"; return }
        let executable = resources.appendingPathComponent("Backend/NBTReadyBackend")
        let child = Process(), stdinPipe = Pipe(), stdoutPipe = Pipe(), stderrPipe = Pipe()
        child.executableURL = executable
        child.currentDirectoryURL = resources
        child.standardInput = stdinPipe; child.standardOutput = stdoutPipe; child.standardError = stderrPipe
        var environment = ProcessInfo.processInfo.environment
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        environment["DOTNET_EnableDiagnostics"] = "0"
        child.environment = environment
        input = stdinPipe.fileHandleForWriting
        reader = LineReader(stdoutPipe.fileHandleForReading) { [weak self] data in
            guard let message = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
            Task { @MainActor in self?.receive(message) }
        }
        stderrReader = LineReader(stderrPipe.fileHandleForReading) { [weak self] data in
            let text = String(decoding: data, as: UTF8.self)
            Task { @MainActor in self?.append("[程序诊断] " + text) }
        }
        child.terminationHandler = { [weak self] process in
            Task { @MainActor in
                guard let self = self, !self.terminating else { return }
                self.ready = false; self.busy = false
                self.status = "后台已退出（\(process.terminationStatus)）。日志已保留，请重新打开程序。"
                self.append(self.status)
            }
        }
        do { try child.run(); backend = child }
        catch { status = "无法启动后台：\(error.localizedDescription)"; append(status) }
    }
    private func append(_ text: String) {
        output += text + "\n"
        if output.count > 70000 { output = String(output.suffix(60000)) }
    }
    private func send(_ op: String, fields: [String: Any] = [:], changesBusy: Bool = true) {
        guard let input = input, backend?.isRunning == true else { status = "后台尚未启动。"; return }
        let id = UUID().uuidString
        var request = fields; request["id"] = id; request["op"] = op
        guard var data = try? JSONSerialization.data(withJSONObject: request) else { status = "无法生成操作请求。"; return }
        data.append(10); kinds[id] = op
        if changesBusy { busy = true }
        do { try input.write(contentsOf: data) }
        catch { busy = false; status = "后台连接中断，请保留日志并重新打开程序。" }
    }
    func receive(_ message: [String: Any]) {
        if let folder = message["logFolder"] as? String { logFolder = folder }
        switch message["type"] as? String {
        case "ready":
            ready = true; status = "程序已就绪。日志会自动保存，密码不会保存。"; refresh()
        case "log": append(message["text"] as? String ?? "")
        case "busy": busy = message["value"] as? Bool ?? false
        case "host-key":
            let alert = NSAlert()
            alert.messageText = "核对车机 SSH 身份"
            alert.informativeText = "首次连接 \(message["host"] as? String ?? "")，请核对指纹：\n\n\(message["fingerprint"] as? String ?? "")\n\n确认这是你正在连接的车机？"
            alert.addButton(withTitle: "确认连接"); alert.addButton(withTitle: "取消")
            let accepted = alert.runModal() == .alertFirstButtonReturn
            send("trust-reply", fields: ["challenge": message["challenge"] as? String ?? "", "accept": accepted], changesBusy: false)
        case "result":
            let id = message["id"] as? String ?? ""
            let kind = kinds.removeValue(forKey: id) ?? ""
            if let values = message["interfaces"] as? [[String: Any]] {
                adapters = values.compactMap { item in
                    guard let name = item["name"] as? String, let ips = item["addresses"] as? [String] else { return nil }
                    return Adapter(id: name, label: name + " · " + ips.joined(separator: ", "), addresses: ips)
                }
                if source.isEmpty, host.hasPrefix("169.254."), let wired = adapters.first(where: { $0.addresses.contains(where: { $0.hasPrefix("169.254.") }) }) { source = wired.id }
                if !source.isEmpty && !adapters.contains(where: { $0.id == source }) { source = "" }
            }
            if let value = message["check"] as? [String: Any] {
                compatible = value["Compatible"] as? Bool ?? false
                pluginLoaded = (value["PluginLoaded"] as? Bool ?? false) || (value["Initialized"] as? Bool ?? false)
                attempted = false
            }
            if let value = message["gateway"] as? String, !value.isEmpty { gateway = value }
            if message["disconnected"] as? Bool == true { invalidate() }
            if message["postFinished"] as? Bool == true { attempted = true; parked = false }
            if kind == "check", message["ok"] as? Bool == false { compatible = false }
            if let text = message["message"] as? String { status = text }
            if message["ok"] as? Bool == false {
                append("[未完成] " + status)
                let alert = NSAlert(); alert.messageText = "本次操作未完成"; alert.informativeText = status + "\n\n日志已保留，可以点击“导出日志 ZIP”。"; alert.addButton(withTitle: "好"); alert.runModal()
            }
        case "error": status = message["message"] as? String ?? "控制消息错误。"
        default: break
        }
    }
    func refresh() { send("info", changesBusy: false) }
    func invalidate() { compatible = false; pluginLoaded = false; attempted = false }
    func check() {
        guard let number = Int(port), (1...65535).contains(number) else { status = "请输入有效 SSH 端口。"; return }
        invalidate(); status = "正在核对主机、HMI 版本与插件加载状态…"
        let secret = password; password = ""
        send("check", fields: ["host": host.trimmingCharacters(in: .whitespaces), "port": number, "password": secret, "interface": source, "gateway": gateway])
    }
    func post() {
        guard canPost else { return }
        attempted = true; status = "正在执行一次性实验，请保持 ENET 和供电，等待操作完成。"
        send("post", fields: ["gateway": gateway.trimmingCharacters(in: .whitespaces), "parked": parked])
    }
    func export() {
        let panel = NSSavePanel(); panel.allowedContentTypes = [.zip]
        let f = DateFormatter(); f.dateFormat = "yyyyMMdd-HHmmss"
        panel.nameFieldStringValue = "NBT-ReadyTest-Mac-Logs-" + f.string(from: Date()) + ".zip"
        panel.title = "导出诊断日志 ZIP"
        if panel.runModal() == .OK, let url = panel.url { send("export", fields: ["path": url.path]) }
    }
    func openLogs() { if !logFolder.isEmpty { NSWorkspace.shared.open(URL(fileURLWithPath: logFolder, isDirectory: true)) } }
    func reset() {
        let alert = NSAlert(); alert.messageText = "通过本车网关重启 NBT？"
        alert.informativeText = "请先停车、保持供电稳定，并导出需要保留的日志。程序不会自动重复补发。"
        alert.addButton(withTitle: "重启主机"); alert.addButton(withTitle: "取消")
        if alert.runModal() == .alertFirstButtonReturn { send("reset", fields: ["gateway": gateway]) }
    }
    func forget() {
        guard let p = Int(port) else { return }
        let alert = NSAlert(); alert.messageText = "重置此地址保存的 SSH 身份？"
        alert.informativeText = "仅在确认换车或 SSH 密钥确实更换时使用。下次连接会重新核对指纹。"
        alert.addButton(withTitle: "重置身份"); alert.addButton(withTitle: "取消")
        if alert.runModal() == .alertFirstButtonReturn { send("forget", fields: ["host": host, "port": p]) }
    }
    func stop() {
        terminating = true
        send("quit", changesBusy: false)
        try? input?.close(); input = nil
    }
}

final class LineReader {
    private let handle: FileHandle
    private var pending = Data()
    init(_ handle: FileHandle, callback: @escaping (Data) -> Void) {
        self.handle = handle
        handle.readabilityHandler = { [weak self] h in
            guard let self = self else { return }
            let bytes = h.availableData
            if bytes.isEmpty { h.readabilityHandler = nil; return }
            self.pending.append(bytes)
            while let newline = self.pending.firstIndex(of: 10) {
                let line = Data(self.pending[..<newline]); self.pending.removeSubrange(...newline)
                if !line.isEmpty { callback(line) }
            }
            if self.pending.count > 1024 * 1024 { self.pending.removeAll() }
        }
    }
    deinit { handle.readabilityHandler = nil }
}

struct MainView: View {
    @ObservedObject var model: TestModel
    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack(spacing: 12) {
                Image(systemName: "car.side").font(.system(size: 34)).foregroundStyle(.blue)
                VStack(alignment: .leading, spacing: 4) {
                    Text("NBT 菜单就绪测试").font(.system(size: 25, weight: .semibold))
                    Text("Mac 实验版 0.1.0 · 检查、一次性补发、日志导出").foregroundStyle(.secondary)
                }
                Spacer()
                if model.busy { ProgressView().controlSize(.small) }
            }
            Text("支持已验证的 HU_NBT Build 103 与官方 2026.11.28 插件。补发会临时调试 HMI，失败时可能重启车机；请停车、保持供电稳定。实车补发尚未验证。")
                .font(.callout).foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
            GroupBox("连接车机") {
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 16) {
                        field("主机 IP") { TextField("169.254.199.99", text: $model.host).onChange(of: model.host) { model.invalidate() } }.frame(maxWidth: 240)
                        field("SSH 端口") { TextField("22", text: $model.port).onChange(of: model.port) { model.invalidate() } }.frame(width: 90)
                        field("root 密码") { SecureField("不保存密码", text: $model.password).privacySensitive() }.frame(maxWidth: .infinity)
                        field("本车网关 IP") { TextField("检查时自动查找，也可填写", text: $model.gateway) }.frame(maxWidth: 250)
                    }
                    HStack {
                        Text("连接网卡").foregroundStyle(.secondary)
                        Picker("网卡", selection: $model.source) {
                            Text("自动（系统路由）").tag("")
                            ForEach(model.adapters) { Text($0.label).tag($0.id) }
                        }.labelsHidden().frame(maxWidth: 420).onChange(of: model.source) { model.invalidate() }
                        Button("刷新网卡") { model.refresh() }
                        Spacer()
                        Menu("更多") {
                            Button("重启主机恢复") { model.reset() }
                            Button("重置此地址身份") { model.forget() }
                        }.menuStyle(.borderlessButton).frame(width: 75)
                    }
                }.padding(7)
            }.disabled(model.busy || !model.ready)
            HStack(spacing: 10) {
                Button("① 检查与记录") { model.check() }.buttonStyle(.borderedProminent).disabled(model.busy || !model.ready)
                Button("② 补发一次（实验）") { model.post() }.disabled(!model.canPost)
                Spacer()
                Button("打开日志文件夹") { model.openLogs() }.disabled(model.logFolder.isEmpty)
                Button("导出日志 ZIP") { model.export() }.disabled(model.busy || !model.ready)
            }
            Toggle("已停车，允许本次实验及失败时通过网关重启车机", isOn: $model.parked).disabled(model.busy || !model.ready)
            Text(model.status).font(.callout).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading).padding(10).background(.quaternary, in: RoundedRectangle(cornerRadius: 7))
            VStack(alignment: .leading, spacing: 7) {
                HStack { Text("操作日志").font(.headline); Spacer(); Text("完整记录自动保存").font(.caption).foregroundStyle(.secondary) }
                ScrollViewReader { proxy in
                    ScrollView {
                        Text(model.output.isEmpty ? "等待操作…" : model.output).font(.system(size: 11, design: .monospaced)).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
                        Color.clear.frame(height: 1).id("bottom")
                    }.padding(10).background(Color(nsColor: .textBackgroundColor), in: RoundedRectangle(cornerRadius: 7))
                        .onChange(of: model.output) { proxy.scrollTo("bottom", anchor: .bottom) }
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
        }.padding(22).frame(minWidth: 890, minHeight: 660)
    }
    private func field<Content: View>(_ label: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 5) { Text(label).font(.caption).foregroundStyle(.secondary); content().textFieldStyle(.roundedBorder) }
    }
}

@MainActor final class AppDelegate: NSObject, NSApplicationDelegate {
    let model = TestModel()
    var window: NSWindow?
    var smokeTimer: Timer?
    func applicationDidFinishLaunching(_ notification: Notification) {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1060, height: 760), styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = "NBT 菜单就绪测试 · Mac 实验版"
        window.contentViewController = NSHostingController(rootView: MainView(model: model))
        window.setFrameAutosaveName("NBTReadyTestWindow"); window.center(); window.makeKeyAndOrderFront(nil)
        self.window = window
        NSApplication.shared.applicationIconImage = NSImage(systemSymbolName: "car.side", accessibilityDescription: "NBT Ready Test")
        buildMenu(); NSApplication.shared.activate(ignoringOtherApps: true); model.start()
        if let index = CommandLine.arguments.firstIndex(of: "--ui-smoke-test"), CommandLine.arguments.count > index + 1 {
            let output = CommandLine.arguments[index + 1], deadline = Date().addingTimeInterval(25)
            smokeTimer = Timer.scheduledTimer(withTimeInterval: 0.2, repeats: true) { [weak self] timer in
                MainActor.assumeIsolated {
                guard let self = self else { timer.invalidate(); return }
                if self.model.ready || Date() > deadline {
                    timer.invalidate()
                    let result: [String: Any] = ["native_window_created": self.window != nil, "window_visible": self.window?.isVisible ?? false, "backend_ready": self.model.ready, "post_locked_before_check": !self.model.canPost, "password_empty_at_startup": self.model.password.isEmpty, "log_folder_created": FileManager.default.fileExists(atPath: self.model.logFolder), "screenshots_used": false]
                    if let data = try? JSONSerialization.data(withJSONObject: result, options: .prettyPrinted) { try? data.write(to: URL(fileURLWithPath: output)) }
                    NSApplication.shared.terminate(nil)
                }
                }
            }
        }
    }
    private func buildMenu() {
        let menu = NSMenu(), item = NSMenuItem(), appMenu = NSMenu()
        appMenu.addItem(withTitle: "关于 NBT 菜单就绪测试", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(.separator()); appMenu.addItem(withTitle: "退出 NBT 菜单就绪测试", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        item.submenu = appMenu; menu.addItem(item)
        let edit = NSMenuItem(title: "编辑", action: nil, keyEquivalent: ""); edit.submenu = NSMenu(title: "编辑")
        for (title, action, key) in [("剪切", "cut:", "x"), ("复制", "copy:", "c"), ("粘贴", "paste:", "v"), ("全选", "selectAll:", "a")] { edit.submenu?.addItem(withTitle: title, action: Selector(action), keyEquivalent: key) }
        menu.addItem(edit); NSApplication.shared.mainMenu = menu
    }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if model.busy {
            let alert = NSAlert(); alert.messageText = "正在完成本次操作"; alert.informativeText = "请等待检查、补发或恢复结束后再退出，避免中断 HMI 调试。"; alert.addButton(withTitle: "继续等待"); alert.runModal(); return .terminateCancel
        }
        return .terminateNow
    }
    func applicationWillTerminate(_ notification: Notification) { model.stop() }
}

@main struct MacApplication {
    @MainActor static func main() {
        signal(SIGPIPE, SIG_IGN)
        let app = NSApplication.shared; let delegate = AppDelegate()
        app.delegate = delegate; app.setActivationPolicy(.regular)
        withExtendedLifetime(delegate) { app.run() }
    }
}
