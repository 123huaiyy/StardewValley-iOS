import SwiftUI
import UIKit
import UniformTypeIdentifiers
import WebKit

// ---- Shared JSON Models (aligned 1:1 with SVMono.GameFixes/ModControlStore.cs) --

struct SVQuarantinedInfo: Codable {
    var reason: String
    var phase: String
    var timestamp: Int64
}

struct SVModControlConfig: Codable {
    var autoCompatEnabled: Bool = true
    var autoRepairShaders: Bool = true
    var disabledModIds: [String] = []
    var quarantined: [String: SVQuarantinedInfo] = [:]
}

struct SVModCompatEntry: Codable {
    var id: String
    var name: String
    var version: String?
    var path: String?
    var status: String
    var summary: String
    var rewrites: Int
    var actions: [String]
    var warnings: [String]
    var errors: [String]
}

struct SVModCompatReport: Codable {
    var gameVersion: String
    var smapiVersion: String?
    var engineVersion: Int
    var updatedAt: Int64
    var mods: [String: SVModCompatEntry]
}

struct SVInstalledMod: Identifiable {
    var id: String // UniqueID
    var name: String
    var author: String
    var version: String
    var description: String
    var folderURL: URL
    var isContentPack: Bool
    var contentPackFor: String?
    var enabled: Bool
    var quarantined: SVQuarantinedInfo?
    var report: SVModCompatEntry?
}

final class SVModStore: ObservableObject {
    @Published var mods: [SVInstalledMod] = []
    @Published var config = SVModControlConfig()
    @Published var report: SVModCompatReport?
    @Published var statusBanner: String?

    var docsURL: URL { URL(fileURLWithPath: String(cString: sv_bridge_get_documents_dir())) }
    var modsURL: URL { URL(fileURLWithPath: String(cString: sv_bridge_get_mods_dir())) }
    var dotnetURL: URL { URL(fileURLWithPath: String(cString: sv_bridge_get_dotnet_dir())) }
    var controlURL: URL { docsURL.appendingPathComponent("mods_control.json") }
    var reportURL: URL { docsURL.appendingPathComponent("mods_compat_report.json") }

    func reload() {
        loadControlConfig()
        loadCompatReport()
        scanInstalledMods()
    }

    private func loadControlConfig() {
        if let data = try? Data(contentsOf: controlURL),
           let cfg = try? JSONDecoder().decode(SVModControlConfig.self, from: data) {
            config = cfg
        } else {
            config = SVModControlConfig()
        }
    }

    func saveControlConfig() {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? enc.encode(config) {
            try? data.write(to: controlURL, options: .atomic)
        }
    }

    private func loadCompatReport() {
        if let data = try? Data(contentsOf: reportURL),
           let rep = try? JSONDecoder().decode(SVModCompatReport.self, from: data) {
            report = rep
        } else {
            report = nil
        }
    }

    private func scanInstalledMods() {
        let fm = FileManager.default
        var found: [SVInstalledMod] = []
        guard let enumerator = fm.enumerator(
            at: modsURL,
            includingPropertiesForKeys: [.isDirectoryKey],
            options: [.skipsHiddenFiles]
        ) else {
            mods = []
            return
        }

        let disabledSet = Set(config.disabledModIds.map { $0.lowercased() })
        var reportByLower: [String: SVModCompatEntry] = [:]
        if let rep = report {
            for (k, v) in rep.mods { reportByLower[k.lowercased()] = v }
        }
        var quarantinedByLower: [String: SVQuarantinedInfo] = [:]
        for (k, v) in config.quarantined { quarantinedByLower[k.lowercased()] = v }

        while let fileURL = enumerator.nextObject() as? URL {
            let name = fileURL.lastPathComponent
            if name == ".svcompat_cache" || name == ".svetc2_cache" || name == "__MACOSX" {
                enumerator.skipDescendants()
                continue
            }
            guard name.lowercased() == "manifest.json" else { continue }
            guard let raw = try? String(contentsOf: fileURL, encoding: .utf8) else { continue }
            let cleaned = stripJsonComments(raw)
            guard let data = cleaned.data(using: .utf8),
                  let dict = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { continue }

            let folder = fileURL.deletingLastPathComponent()
            let uniqueId = (dict["UniqueID"] as? String) ?? folder.lastPathComponent
            let modName = (dict["Name"] as? String) ?? uniqueId
            let author = (dict["Author"] as? String) ?? "未知作者"
            let version = (dict["Version"] as? String) ?? "?"
            let desc = (dict["Description"] as? String) ?? ""
            let cpFor = (dict["ContentPackFor"] as? [String: Any])?["UniqueID"] as? String
            let lowId = uniqueId.lowercased()

            found.append(SVInstalledMod(
                id: uniqueId,
                name: modName,
                author: author,
                version: version,
                description: desc,
                folderURL: folder,
                isContentPack: cpFor != nil,
                contentPackFor: cpFor,
                enabled: !disabledSet.contains(lowId),
                quarantined: quarantinedByLower[lowId],
                report: reportByLower[lowId]
            ))
        }

        found.sort { lhs, rhs in
            if (lhs.quarantined != nil) != (rhs.quarantined != nil) {
                return lhs.quarantined != nil
            }
            return lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
        }
        mods = found
    }

    func toggleMod(_ mod: SVInstalledMod) {
        let low = mod.id.lowercased()
        if config.disabledModIds.contains(where: { $0.lowercased() == low }) {
            config.disabledModIds.removeAll { $0.lowercased() == low }
        } else {
            config.disabledModIds.append(mod.id)
        }
        saveControlConfig()
        reload()
        statusBanner = "已更新「\(mod.name)」开关，重启游戏后生效"
    }

    func unquarantine(_ mod: SVInstalledMod) {
        let keys = config.quarantined.keys.filter { $0.caseInsensitiveCompare(mod.id) == .orderedSame }
        for k in keys { config.quarantined.removeValue(forKey: k) }
        saveControlConfig()
        reload()
        statusBanner = "已解除「\(mod.name)」的崩溃隔离，下次启动将重新尝试加载"
    }

    func deleteMod(_ mod: SVInstalledMod) {
        try? FileManager.default.removeItem(at: mod.folderURL)
        reload()
        statusBanner = "已删除模组「\(mod.name)」"
    }

    func clearCompatCache() {
        let cache = modsURL.appendingPathComponent(".svcompat_cache")
        try? FileManager.default.removeItem(at: cache)
        statusBanner = "已清理自动修复缓存，下次启动将重新分析全部模组"
    }

    func etc2CacheSizeMB() -> Double {
        let cacheURL = docsURL.appendingPathComponent("svetc2_cache")
        guard let en = FileManager.default.enumerator(at: cacheURL, includingPropertiesForKeys: [.fileSizeKey]) else {
            return 0
        }
        var total: Int64 = 0
        while let u = en.nextObject() as? URL {
            if let sz = try? u.resourceValues(forKeys: [.fileSizeKey]).fileSize {
                total += Int64(sz)
            }
        }
        return Double(total) / (1024.0 * 1024.0)
    }

    func clearEtc2Cache() {
        sv_gl_clear_etc2_cache()
        statusBanner = "已清理纹理加速缓存，下次加载大图时将重新生成"
    }

    func importZip(from url: URL) {
        let scoped = url.startAccessingSecurityScopedResource()
        defer { if scoped { url.stopAccessingSecurityScopedResource() } }

        var errBuf = [CChar](repeating: 0, count: 512)
        let rc = url.path.withCString { zPtr in
            modsURL.path.withCString { dPtr in
                sv_zip_extract_to_dir(zPtr, dPtr, &errBuf, errBuf.count)
            }
        }
        if rc == 0 {
            reload()
            statusBanner = "成功导入并解压 \(url.lastPathComponent)，重启游戏后生效"
        } else {
            let msg = String(cString: errBuf)
            statusBanner = "导入失败: \(msg)"
        }
    }

    // Minimal JSONC (// comments + trailing comma) stripper for Stardew SMAPI manifest.json files.
    private func stripJsonComments(_ text: String) -> String {
        var result = ""
        var inString = false
        var escaped = false
        let chars = Array(text)
        var i = 0
        while i < chars.count {
            let c = chars[i]
            if inString {
                result.append(c)
                if escaped { escaped = false }
                else if c == "\\" { escaped = true }
                else if c == "\"" { inString = false }
                i += 1
            } else {
                if c == "\"" {
                    inString = true
                    result.append(c)
                    i += 1
                } else if c == "/" && i + 1 < chars.count && chars[i + 1] == "/" {
                    i += 2
                    while i < chars.count && chars[i] != "\n" { i += 1 }
                } else if c == "/" && i + 1 < chars.count && chars[i + 1] == "*" {
                    i += 2
                    while i + 1 < chars.count && !(chars[i] == "*" && chars[i + 1] == "/") { i += 1 }
                    i += 2
                } else {
                    result.append(c)
                    i += 1
                }
            }
        }
        return result
    }
}

// ---- Main SwiftUI Sheet -----------------------------------------------------

struct SVModManagerView: View {
    @ObservedObject var state: SVOverlayState
    @StateObject private var store = SVModStore()
    @State private var selectedTab = 0
    @State private var searchQuery = ""
    @State private var showZipImporter = false
    @State private var expandedModId: String?
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            VStack(spacing: 0) {
                Picker("功能分区", selection: $selectedTab) {
                    Text("模组管理 (\(store.mods.count))").tag(0)
                    Text("N网工坊").tag(1)
                    Text("触控与诊断").tag(2)
                }
                .pickerStyle(.segmented)
                .padding(.horizontal, 14)
                .padding(.vertical, 8)

                if let banner = store.statusBanner {
                    HStack {
                        Image(systemName: "info.circle.fill").foregroundColor(.orange)
                        Text(banner).font(.caption)
                        Spacer()
                        Button("关闭") { store.statusBanner = nil }.font(.caption2)
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 6)
                    .background(Color.orange.opacity(0.14))
                }

                if selectedTab == 0 {
                    modManagerTab
                } else if selectedTab == 1 {
                    SVWorkshopTabView(store: store)
                } else {
                    diagnosticsAndTouchTab
                }
            }
            .navigationTitle("星露谷物语 · SVMono 工坊")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    Button {
                        showZipImporter = true
                    } label: {
                        Label("导入 ZIP", systemImage: "square.and.arrow.down")
                    }
                }
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("返回游戏") { dismiss() }
                        .fontWeight(.semibold)
                }
            }
        }
        .onAppear { store.reload() }
        .fileImporter(
            isPresented: $showZipImporter,
            allowedContentTypes: [UTType.zip],
            allowsMultipleSelection: false
        ) { res in
            if case .success(let urls) = res, let first = urls.first {
                store.importZip(from: first)
            }
        }
    }

    private var filteredMods: [SVInstalledMod] {
        let q = searchQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        if q.isEmpty { return store.mods }
        return store.mods.filter {
            $0.name.localizedCaseInsensitiveContains(q) ||
            $0.id.localizedCaseInsensitiveContains(q) ||
            $0.author.localizedCaseInsensitiveContains(q)
        }
    }

    private var modManagerTab: some View {
        List {
            Section {
                Toggle("自动兼容修复引擎 (AutoCompat)", isOn: Binding(
                    get: { store.config.autoCompatEnabled },
                    set: {
                        store.config.autoCompatEnabled = $0
                        store.saveControlConfig()
                        store.statusBanner = "AutoCompat 设置已保存，重启游戏后生效"
                    }
                ))
                HStack {
                    Button("刷新列表") { store.reload() }
                    Spacer()
                    Button("清理修复缓存") { store.clearCompatCache() }
                        .foregroundColor(.orange)
                }
                .buttonStyle(.borderless)
            } header: {
                Text("SMAPI 4.5.2 + Mono 9 解释器（免 JIT）")
            }

            Section {
                TextField("搜索已安装模组名称 / UniqueID / 作者", text: $searchQuery)
                    .textFieldStyle(.roundedBorder)

                if filteredMods.isEmpty {
                    VStack(spacing: 8) {
                        Text("Documents/mods 暂无模组")
                            .font(.subheadline).foregroundColor(.secondary)
                        Text("点击左上角「导入 ZIP」，或切换到「N网工坊」直接下载安装星露谷 PC SMAPI 模组。")
                            .font(.caption).foregroundColor(.secondary).multilineTextAlignment(.center)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 20)
                } else {
                    ForEach(filteredMods) { mod in
                        modRow(mod)
                    }
                }
            } header: {
                Text("已安装模组（切换开关后重启游戏生效）")
            }
        }
    }

    @ViewBuilder
    private func modRow(_ mod: SVInstalledMod) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .center, spacing: 10) {
                VStack(alignment: .leading, spacing: 2) {
                    HStack(spacing: 6) {
                        Text(mod.name).font(.headline)
                        statusPill(mod)
                    }
                    Text("\(mod.id) · v\(mod.version) · \(mod.author)")
                        .font(.caption2)
                        .foregroundColor(.secondary)
                }
                Spacer()
                Toggle("", isOn: Binding(
                    get: { mod.enabled },
                    set: { _ in store.toggleMod(mod) }
                ))
                .labelsHidden()
            }
            .contentShape(Rectangle())
            .onTapGesture {
                withAnimation {
                    expandedModId = (expandedModId == mod.id) ? nil : mod.id
                }
            }

            if expandedModId == mod.id {
                VStack(alignment: .leading, spacing: 6) {
                    if !mod.description.isEmpty {
                        Text(mod.description).font(.caption).foregroundColor(.secondary)
                    }
                    if let cp = mod.contentPackFor {
                        Text("内容包前置: \(cp)").font(.caption2).foregroundColor(.blue)
                    }
                    if let q = mod.quarantined {
                        VStack(alignment: .leading, spacing: 4) {
                            Text("🛑 崩溃哨兵已隔离: \(q.reason)").font(.caption).foregroundColor(.red)
                            Button("解除隔离并重试") { store.unquarantine(mod) }
                                .buttonStyle(.borderedProminent)
                                .tint(.orange)
                                .font(.caption)
                        }
                    }
                    if let rep = mod.report {
                        if !rep.summary.isEmpty {
                            Text("状态说明: \(rep.summary)").font(.caption)
                        }
                        ForEach(rep.actions, id: \.self) { act in
                            Text("🔧 \(act)").font(.caption2).foregroundColor(.green)
                        }
                        ForEach(rep.warnings, id: \.self) { warn in
                            Text("⚠️ \(warn)").font(.caption2).foregroundColor(.orange)
                        }
                        ForEach(rep.errors, id: \.self) { err in
                            Text("❌ \(err)").font(.caption2).foregroundColor(.red)
                        }
                    }
                    HStack {
                        Spacer()
                        Button(role: .destructive) {
                            store.deleteMod(mod)
                        } label: {
                            Label("删除模组", systemImage: "trash").font(.caption)
                        }
                        .buttonStyle(.borderless)
                    }
                }
                .padding(.top, 4)
            }
        }
        .padding(.vertical, 4)
    }

    @ViewBuilder
    private func statusPill(_ mod: SVInstalledMod) -> some View {
        if mod.quarantined != nil {
            pill("崩溃隔离", .red)
        } else if !mod.enabled {
            pill("已禁用", .gray)
        } else if let rep = mod.report {
            if rep.rewrites > 0 {
                pill("已修复 \(rep.rewrites) 项", .green)
            } else if rep.status == "failed" {
                pill("加载失败", .red)
            } else if rep.status == "ok" {
                pill("正常", .teal)
            } else {
                pill("待加载", .blue)
            }
        } else if mod.isContentPack {
            pill("内容包", .indigo)
        }
    }

    private func pill(_ text: String, _ color: Color) -> some View {
        Text(text)
            .font(.system(size: 10, weight: .bold))
            .foregroundColor(.white)
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(Capsule().fill(color))
    }

    private var diagnosticsAndTouchTab: some View {
        List {
            Section("触控操作设置") {
                Picker("操控模式", selection: $state.controlMode) {
                    Text("混合（点触 + 摇杆）").tag(0)
                    Text("纯虚拟手柄").tag(1)
                    Text("点触寻路优先").tag(2)
                }
                Toggle("矿洞自动攻击附近怪物", isOn: $state.autoAttackEnabled)
                Toggle("显示左下角 PC 模组快捷键栏 (F1/F2/Tab)", isOn: $state.showModHotkeys)
                VStack(alignment: .leading) {
                    Text("按键透明度: \(Int(state.hudOpacity * 100))%").font(.caption)
                    Slider(value: $state.hudOpacity, in: 0.25...1.0)
                }
                VStack(alignment: .leading) {
                    Text("按键缩放: \(Int(state.hudScale * 100))%").font(.caption)
                    Slider(value: $state.hudScale, in: 0.7...1.35)
                }
                Button("恢复默认触控布局") { state.resetDefaults() }
            }

            Section("实时性能、内存释放与渲染优化") {
                HStack {
                    Text("运行引擎")
                    Spacer()
                    Text(state.jitStatusText)
                        .font(.caption.weight(.semibold))
                        .foregroundColor(state.isJitEnabled ? .green : .orange)
                        .multilineTextAlignment(.trailing)
                }
                if state.liveFps > 0 {
                    HStack {
                        Text("实时帧率")
                        Spacer()
                        Text("\(state.liveFps) FPS（约 \(state.liveFrameMs) ms/帧）")
                            .font(.caption)
                            .foregroundColor(state.liveFps >= 45 ? .green : (state.liveFps >= 25 ? .orange : .red))
                            .monospacedDigit()
                    }
                }
                Picker("画面视野与界面预设（实时生效）", selection: $state.viewScalePreset) {
                    Text("自动适配（推荐，不裁切角色）").tag(0)
                    Text("近景大界面（角色/按钮最大）").tag(1)
                    Text("标准掌机比例（均衡清晰）").tag(2)
                    Text("宽广视野 / 适中界面").tag(3)
                    Text("极广全景 / PC 小界面").tag(4)
                    Text("自定义滑块微调").tag(5)
                }
                if state.viewScalePreset == 5 {
                    VStack(alignment: .leading) {
                        Text("游戏画面缩放: \(Int(state.customZoomLevel * 100))%").font(.caption)
                        Slider(value: $state.customZoomLevel, in: 0.75...2.0, step: 0.05)
                    }
                    VStack(alignment: .leading) {
                        Text("UI 界面大小: \(Int(state.customUiScale * 100))%").font(.caption)
                        Slider(value: $state.customUiScale, in: 0.75...1.5, step: 0.05)
                    }
                }
                Picker("渲染分辨率（重启生效）", selection: $state.renderResolutionMode) {
                    Text("流畅高清 2x（推荐：1:1 点对点直出，室外帧率最高）").tag(0)
                    Text("极限省电 ~760p（超大整合包室外提帧）").tag(1)
                    Text("原生 3x（高像素，室外帧率略低）").tag(2)
                }
                Picker("贴图与立绘画质（重启生效）", selection: $state.textureQualityMode) {
                    Text("高清原画（推荐：UI/文字/小人无损 + 立绘 1x 高清）").tag(0)
                    Text("极清无损（≤8MB 全无损，大内存 12G+ 专用）").tag(1)
                    Text("省内存模式（500+ 超大整合包防闪退）").tag(2)
                }
                if !state.liveMemoryFullText.isEmpty {
                    VStack(alignment: .leading, spacing: 6) {
                        HStack {
                            Text("物理内存占用")
                            Spacer()
                            Text(state.liveMemoryFullText)
                                .font(.caption)
                                .foregroundColor(state.liveMemoryRatio >= 0.85 ? .red : .secondary)
                                .monospacedDigit()
                        }
                        ProgressView(value: state.liveMemoryRatio)
                            .tint(state.liveMemoryRatio >= 0.85 ? .red : (state.liveMemoryRatio >= 0.72 ? .orange : .green))
                    }
                }
                if !state.liveVramText.isEmpty {
                    HStack {
                        Text("GPU 纹理显存")
                        Spacer()
                        Text(state.liveVramText)
                            .font(.caption)
                            .foregroundColor(.secondary)
                            .monospacedDigit()
                    }
                }
                Button {
                    state.requestMemoryPurge()
                } label: {
                    Label("立即一键深度释放内存", systemImage: "sparkles")
                        .font(.body.weight(.semibold))
                }
                .tint(.green)

                HStack {
                    Text("ETC2 纹理预载缓存")
                    Spacer()
                    Text(String(format: "%.1f MB", store.etc2CacheSizeMB()))
                        .foregroundColor(.secondary)
                        .monospacedDigit()
                }
                Button(role: .destructive) {
                    store.clearEtc2Cache()
                } label: {
                    Label("清理纹理预载缓存", systemImage: "internaldrive")
                }
            }

            Section("启动与排错开关（重启生效）") {
                SVFlagToggleRow(title: "禁用 JIT 强制解释器模式 (DISABLE_JIT)", flagURL: store.dotnetURL.appendingPathComponent("DISABLE_JIT"))
                SVFlagToggleRow(title: "纯净无 SMAPI 模式 (DISABLE_SMAPI)", flagURL: store.dotnetURL.appendingPathComponent("DISABLE_SMAPI"))
                SVFlagToggleRow(title: "输出详细 Mono 日志 (verbose)", flagURL: store.dotnetURL.appendingPathComponent("verbose"))
            }

            Section("存档与运行日志") {
                NavigationLink("查看运行日志 (SMAPI / console / bridge)") {
                    SVLogViewerView(store: store)
                }
            }
        }
    }
}

private struct SVFlagToggleRow: View {
    let title: String
    let flagURL: URL
    @State private var enabled = false

    var body: some View {
        Toggle(title, isOn: $enabled)
            .onAppear { enabled = FileManager.default.fileExists(atPath: flagURL.path) }
            .onChange(of: enabled) { newValue in
                if newValue {
                    FileManager.default.createFile(atPath: flagURL.path, contents: Data())
                } else {
                    try? FileManager.default.removeItem(at: flagURL)
                }
            }
    }
}

private struct SVLogViewerView: View {
    let store: SVModStore
    @State private var selectedLog = 0
    @State private var logText = ""

    private var logFiles: [(String, URL)] {
        [
            ("SMAPI", store.docsURL.appendingPathComponent("StardewValley/ErrorLogs/SMAPI-latest.txt")),
            ("console", store.dotnetURL.appendingPathComponent("console.log")),
            ("bridge", store.dotnetURL.appendingPathComponent("bridge.log")),
            ("兼容报告", store.reportURL),
        ]
    }

    var body: some View {
        VStack(spacing: 8) {
            Picker("日志", selection: $selectedLog) {
                ForEach(0..<logFiles.count, id: \.self) { idx in
                    Text(logFiles[idx].0).tag(idx)
                }
            }
            .pickerStyle(.segmented)
            .padding(.horizontal)

            ScrollView {
                Text(logText.isEmpty ? "（当前日志文件为空）" : logText)
                    .font(.system(size: 11, design: .monospaced))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(10)
                    .textSelection(.enabled)
            }
        }
        .navigationTitle("诊断日志")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Button("复制") { UIPasteboard.general.string = logText }
            }
        }
        .onAppear { loadSelected() }
        .onChange(of: selectedLog) { _ in loadSelected() }
    }

    private func loadSelected() {
        let url = logFiles[selectedLog].1
        if let text = try? String(contentsOf: url, encoding: .utf8) {
            // Keep tail 24 KB to stay super snappy on mobile.
            logText = text.count > 24000 ? String(text.suffix(24000)) : text
        } else {
            logText = ""
        }
    }
}

// ---- Built-in NexusMods Stardew Valley Browser + WKDownload Auto-Importer ---

struct SVNexusBrowserTab: View {
    @ObservedObject var store: SVModStore
    @State private var searchText = ""
    @State private var currentURL = URL(string: "https://www.nexusmods.com/games/stardewvalley/mods")!
    @State private var downloadStatus: String?

    var body: some View {
        VStack(spacing: 6) {
            HStack(spacing: 8) {
                TextField("搜索 N网星露谷 Mod（英文名或 Mod ID）", text: $searchText)
                    .textFieldStyle(.roundedBorder)
                    .submitLabel(.search)
                    .onSubmit { triggerSearch() }
                Button("搜索") { triggerSearch() }
                    .buttonStyle(.borderedProminent)
            }
            .padding(.horizontal, 12)
            .padding(.top, 4)

            if let dl = downloadStatus {
                Text(dl)
                    .font(.caption)
                    .foregroundColor(.white)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .frame(maxWidth: .infinity)
                    .background(Color.blue.opacity(0.85))
            }

            SVNexusWebViewPublic(url: $currentURL) { fileURL in
                downloadStatus = "正在解压安装 \(fileURL.lastPathComponent)..."
                DispatchQueue.global(qos: .userInitiated).async {
                    var errBuf = [CChar](repeating: 0, count: 512)
                    let rc = fileURL.path.withCString { zPtr in
                        store.modsURL.path.withCString { dPtr in
                            sv_zip_extract_to_dir(zPtr, dPtr, &errBuf, errBuf.count)
                        }
                    }
                    try? FileManager.default.removeItem(at: fileURL)
                    DispatchQueue.main.async {
                        if rc == 0 {
                            store.reload()
                            downloadStatus = "✅ 已自动安装至 Documents/mods，重启游戏即可生效！"
                        } else {
                            downloadStatus = "❌ 解压失败（仅支持 .zip）: \(String(cString: errBuf))"
                        }
                    }
                }
            } onProgress: { msg in
                downloadStatus = msg
            }
        }
    }

    private func triggerSearch() {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines)
        if q.isEmpty {
            currentURL = URL(string: "https://www.nexusmods.com/games/stardewvalley/mods")!
        } else if Int(q) != nil {
            currentURL = URL(string: "https://www.nexusmods.com/stardewvalley/mods/\(q)")!
        } else if let enc = q.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed),
                  let u = URL(string: "https://www.nexusmods.com/games/stardewvalley/mods?keyword=\(enc)") {
            currentURL = u
        }
    }
}

struct SVNexusWebViewPublic: UIViewRepresentable {
    @Binding var url: URL
    var onDownloadedZip: (URL) -> Void
    var onProgress: (String) -> Void

    func makeCoordinator() -> Coordinator { Coordinator(parent: self) }

    func makeUIView(context: Context) -> WKWebView {
        let cfg = WKWebViewConfiguration()
        cfg.websiteDataStore = .default()
        let wv = WKWebView(frame: .zero, configuration: cfg)
        wv.navigationDelegate = context.coordinator
        wv.allowsBackForwardNavigationGestures = true
        wv.load(URLRequest(url: url))
        return wv
    }

    func updateUIView(_ uiView: WKWebView, context: Context) {
        if uiView.url?.absoluteString != url.absoluteString {
            uiView.load(URLRequest(url: url))
        }
    }

    final class Coordinator: NSObject, WKNavigationDelegate, WKDownloadDelegate {
        let parent: SVNexusWebViewPublic
        private var destURL: URL?

        init(parent: SVNexusWebViewPublic) { self.parent = parent }

        func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse,
                     decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
            if !navigationResponse.canShowMIMEType ||
               (navigationResponse.response.suggestedFilename?.lowercased().hasSuffix(".zip") == true) {
                decisionHandler(.download)
            } else {
                decisionHandler(.allow)
            }
        }

        func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
            download.delegate = self
            DispatchQueue.main.async { self.parent.onProgress("正在从 NexusMods 下载模组压缩包...") }
        }

        func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                      suggestedFilename: String, completionHandler: @escaping (URL?) -> Void) {
            let tmp = FileManager.default.temporaryDirectory.appendingPathComponent(suggestedFilename)
            try? FileManager.default.removeItem(at: tmp)
            destURL = tmp
            completionHandler(tmp)
        }

        func downloadDidFinish(_ download: WKDownload) {
            if let file = destURL {
                DispatchQueue.main.async { self.parent.onDownloadedZip(file) }
            }
        }

        func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
            DispatchQueue.main.async {
                self.parent.onProgress("下载失败: \(error.localizedDescription)")
            }
        }
    }
}
