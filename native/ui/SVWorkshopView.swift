import SwiftUI
import UIKit
import WebKit

// ---- Native Stardew Valley Workshop (NexusMods GraphQL v2 + LCModHub Multi-Stream Engine) --

struct SVWorkshopModItem: Identifiable, Hashable {
    var id: Int { modId }
    let modId: Int
    let gameId: Int
    let name: String
    let summary: String
    let author: String
    let category: String
    let pictureUrl: String?
    let endorsements: Int
    let downloads: Int
    let updatedAt: String
    let requirements: [SVWorkshopRequirement]
}

struct SVWorkshopRequirement: Identifiable, Hashable {
    var id: String { "\(modId)-\(modName)" }
    let modId: Int
    let modName: String
}

struct SVWorkshopModFile: Identifiable {
    var id: Int { fileId }
    let fileId: Int
    let name: String
    let version: String
    let category: String
    let sizeInBytes: Int64
    let description: String
    let uri: String
}

enum SVWorkshopSort: String, CaseIterable {
    case endorsements = "热门点赞"
    case downloads = "最多下载"
    case updatedAt = "最新更新"

    var graphqlField: String {
        switch self {
        case .endorsements: return "endorsements"
        case .downloads: return "downloads"
        case .updatedAt: return "updatedAt"
        }
    }
}

final class SVWorkshopClient: ObservableObject {
    static let gameDomain = "stardewvalley"
    static let gameId = 1303
    private static let graphqlURL = URL(string: "https://api.nexusmods.com/v2/graphql")!

    @Published var mods: [SVWorkshopModItem] = []
    @Published var totalCount: Int = 0
    @Published var isLoading = false
    @Published var errorMessage: String?

    private var docsURL: URL { URL(fileURLWithPath: String(cString: sv_bridge_get_documents_dir())) }

    var apiKey: String {
        get { SVLCModHubBridge.shared.readSharedApiKey(gameDocsURL: docsURL).key }
        set { SVLCModHubBridge.shared.saveSharedApiKey(newValue, gameDocsURL: docsURL) }
    }

    var apiKeyInheritedFromLCModHub: Bool {
        SVLCModHubBridge.shared.readSharedApiKey(gameDocsURL: docsURL).fromLCModHub
    }

    private func postGraphQL(_ query: String, completion: @escaping ([String: Any]?, String?) -> Void) {
        var req = URLRequest(url: Self.graphqlURL)
        req.httpMethod = "POST"
        req.timeoutInterval = 25
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        req.setValue("SVMono-StardewValley-iOS/1.6.15", forHTTPHeaderField: "User-Agent")
        req.httpBody = try? JSONSerialization.data(withJSONObject: ["query": query])

        URLSession.shared.dataTask(with: req) { data, resp, err in
            DispatchQueue.main.async {
                if let err {
                    completion(nil, "无法连接 N网工坊：\(err.localizedDescription)")
                    return
                }
                guard let data,
                      let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                    let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
                    completion(nil, "N网返回格式异常 (HTTP \(code))")
                    return
                }
                if let dataDict = root["data"] as? [String: Any] {
                    completion(dataDict, nil)
                } else {
                    let msg = ((root["errors"] as? [[String: Any]])?.first?["message"] as? String) ?? "查询失败"
                    completion(nil, msg)
                }
            }
        }.resume()
    }

    private static func escapeGQL(_ s: String) -> String {
        s.replacingOccurrences(of: "\\", with: "\\\\")
         .replacingOccurrences(of: "\"", with: "\\\"")
         .replacingOccurrences(of: "\n", with: " ")
         .replacingOccurrences(of: "\r", with: "")
    }

    func fetchMods(keyword: String, sort: SVWorkshopSort, offset: Int = 0, append: Bool = false) {
        isLoading = true
        errorMessage = nil

        let trimmed = keyword.trimmingCharacters(in: .whitespacesAndNewlines)
        if let directId = Self.extractModId(from: trimmed) {
            fetchModById(directId) { [weak self] item, err in
                self?.isLoading = false
                if let item {
                    self?.mods = [item]
                    self?.totalCount = 1
                } else {
                    self?.mods = []
                    self?.errorMessage = err ?? "未找到 ID 为 \(directId) 的星露谷模组"
                }
            }
            return
        }

        let nameFilter = trimmed.isEmpty
            ? ""
            : ", name: [{ value: \"\(Self.escapeGQL(trimmed))\", op: WILDCARD }]"

        let q = """
        { mods(filter: { gameDomainName: [{ value: "\(Self.gameDomain)", op: EQUALS }]\(nameFilter) }, sort: [{ \(sort.graphqlField): { direction: DESC } }], count: 24, offset: \(offset)) {
            totalCount
            nodes {
              modId gameId name summary author pictureUrl endorsements downloads updatedAt
              modCategory { name }
              modRequirements { nexusRequirements { nodes { modId modName } } }
            }
          }
        }
        """

        postGraphQL(q) { [weak self] dataDict, err in
            guard let self else { return }
            self.isLoading = false
            if let err {
                self.errorMessage = err
                return
            }
            let modsObj = dataDict?["mods"] as? [String: Any]
            self.totalCount = (modsObj?["totalCount"] as? Int) ?? 0
            let nodes = (modsObj?["nodes"] as? [[String: Any]]) ?? []
            let parsed = nodes.compactMap { Self.parseModNode($0) }
            if append {
                let existing = Set(self.mods.map(\.modId))
                self.mods.append(contentsOf: parsed.filter { !existing.contains($0.modId) })
            } else {
                self.mods = parsed
            }
        }
    }

    func fetchModById(_ modId: Int, completion: @escaping (SVWorkshopModItem?, String?) -> Void) {
        let q = """
        { mods(filter: { gameDomainName: [{ value: "\(Self.gameDomain)", op: EQUALS }], modId: [{ value: "\(modId)", op: EQUALS }] }, count: 1) {
            nodes {
              modId gameId name summary author pictureUrl endorsements downloads updatedAt
              modCategory { name }
              modRequirements { nexusRequirements { nodes { modId modName } } }
            }
          }
        }
        """
        postGraphQL(q) { dataDict, err in
            if let err { completion(nil, err); return }
            let nodes = ((dataDict?["mods"] as? [String: Any])?["nodes"] as? [[String: Any]]) ?? []
            completion(nodes.first.flatMap { Self.parseModNode($0) }, nil)
        }
    }

    func fetchFiles(modId: Int, completion: @escaping ([SVWorkshopModFile], String?) -> Void) {
        let q = "{ modFiles(modId: \(modId), gameId: \(Self.gameId)) { fileId name version sizeInBytes category description uri } }"
        postGraphQL(q) { dataDict, err in
            if let err { completion([], err); return }
            let raw = (dataDict?["modFiles"] as? [[String: Any]]) ?? []
            let order: [String: Int] = ["MAIN": 0, "UPDATE": 1, "OPTIONAL": 2, "MISCELLANEOUS": 3, "OLD_VERSION": 4]
            let parsed: [SVWorkshopModFile] = raw.compactMap { obj in
                let cat = ((obj["category"] as? String) ?? "").uppercased()
                if cat == "REMOVED" || cat == "DELETED" { return nil }
                let fid = (obj["fileId"] as? Int) ?? 0
                guard fid > 0 else { return nil }
                let sz: Int64
                if let n = obj["sizeInBytes"] as? NSNumber { sz = n.int64Value }
                else if let s = obj["sizeInBytes"] as? String, let v = Int64(s) { sz = v }
                else { sz = 0 }
                return SVWorkshopModFile(
                    fileId: fid,
                    name: (obj["name"] as? String) ?? "File #\(fid)",
                    version: (obj["version"] as? String) ?? "",
                    category: cat,
                    sizeInBytes: sz,
                    description: (obj["description"] as? String) ?? "",
                    uri: (obj["uri"] as? String) ?? ""
                )
            }.sorted { a, b in
                let ra = order[a.category] ?? 6
                let rb = order[b.category] ?? 6
                return ra != rb ? ra < rb : a.fileId > b.fileId
            }
            completion(parsed, nil)
        }
    }

    func fetchPremiumDirectURL(modId: Int, fileId: Int, completion: @escaping (URL?, String?) -> Void) {
        let key = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !key.isEmpty else { completion(nil, "未设置 API Key"); return }
        guard let url = URL(string: "https://api.nexusmods.com/v1/games/\(Self.gameDomain)/mods/\(modId)/files/\(fileId)/download_link.json") else {
            completion(nil, "无效链接"); return
        }
        var req = URLRequest(url: url)
        req.setValue(key, forHTTPHeaderField: "apikey")
        URLSession.shared.dataTask(with: req) { data, resp, err in
            DispatchQueue.main.async {
                if let err { completion(nil, err.localizedDescription); return }
                let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
                guard code == 200, let data,
                      let arr = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]],
                      let uri = arr.first?["URI"] as? String,
                      let dl = URL(string: uri) else {
                    completion(nil, "需要 N网会员 API Key，将自动切换免费内置下载页（仍享多线程加速）")
                    return
                }
                completion(dl, nil)
            }
        }.resume()
    }

    static func extractModId(from input: String) -> Int? {
        if let n = Int(input), n > 0 { return n }
        let pattern = #"stardewvalley/mods/(\d+)"#
        if let regex = try? NSRegularExpression(pattern: pattern, options: .caseInsensitive),
           let match = regex.firstMatch(in: input, range: NSRange(input.startIndex..., in: input)),
           let range = Range(match.range(at: 1), in: input) {
            return Int(input[range])
        }
        return nil
    }

    private static func parseModNode(_ obj: [String: Any]) -> SVWorkshopModItem? {
        let modId = (obj["modId"] as? Int) ?? 0
        guard modId > 0 else { return nil }
        let reqNodes = (((obj["modRequirements"] as? [String: Any])?["nexusRequirements"] as? [String: Any])?["nodes"] as? [[String: Any]]) ?? []
        let reqs: [SVWorkshopRequirement] = reqNodes.compactMap { rn in
            let name = (rn["modName"] as? String) ?? ""
            guard !name.isEmpty else { return nil }
            let rid: Int
            if let i = rn["modId"] as? Int { rid = i }
            else if let s = rn["modId"] as? String, let i = Int(s) { rid = i }
            else { rid = 0 }
            return SVWorkshopRequirement(modId: rid, modName: name)
        }
        return SVWorkshopModItem(
            modId: modId,
            gameId: (obj["gameId"] as? Int) ?? Self.gameId,
            name: (obj["name"] as? String) ?? "Mod #\(modId)",
            summary: (obj["summary"] as? String) ?? "",
            author: (obj["author"] as? String) ?? "未知作者",
            category: ((obj["modCategory"] as? [String: Any])?["name"] as? String) ?? "",
            pictureUrl: (obj["pictureUrl"] as? String).flatMap { $0.isEmpty ? nil : $0 },
            endorsements: (obj["endorsements"] as? Int) ?? 0,
            downloads: (obj["downloads"] as? Int) ?? 0,
            updatedAt: String(((obj["updatedAt"] as? String) ?? "").prefix(10)),
            requirements: reqs
        )
    }
}

// ---- Native Card Workshop Tab (Synced with LCModHub + Motrix Multi-Stream Engine) --

struct SVWorkshopTabView: View {
    @ObservedObject var store: SVModStore
    @StateObject private var client = SVWorkshopClient()
    @State private var searchText = ""
    @State private var sortMode: SVWorkshopSort = .endorsements
    @State private var selectedMod: SVWorkshopModItem?
    @State private var showApiKeySheet = false
    @State private var apiKeyInput = ""
    @State private var showDirectURLAlert = false
    @State private var directURLInput = ""
    @State private var directDownloadRequest: SVDownloadRequest?
    @State private var directDownloadTitle = "直链多线程下载"
    @State private var showWebFallback = false

    private let gridColumns = [GridItem(.adaptive(minimum: 260), spacing: 12)]

    var body: some View {
        VStack(spacing: 8) {
            // Search + ID direct lookup + Thread picker + Direct URL + API Key
            HStack(spacing: 8) {
                HStack(spacing: 6) {
                    Image(systemName: "magnifyingglass").foregroundColor(.secondary)
                    TextField("搜星露谷 Mod / 输入数字 ID 或粘贴 N网链接直达", text: $searchText)
                        .submitLabel(.search)
                        .onSubmit { reloadMods() }
                    if !searchText.isEmpty {
                        Button { searchText = ""; reloadMods() } label: {
                            Image(systemName: "xmark.circle.fill").foregroundColor(.secondary)
                        }
                    }
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .background(RoundedRectangle(cornerRadius: 10).fill(Color(.secondarySystemBackground)))

                Button("搜索") { reloadMods() }
                    .buttonStyle(.borderedProminent)
                    .tint(.green)

                // Thread count picker (synced bidirectionally with LCModHub/settings.json!)
                Menu {
                    Text("类 Motrix 多线程加速（与 LCModHub 同步）")
                    ForEach([1, 4, 6, 8], id: \.self) { n in
                        Button {
                            store.updateDownloaderConnections(n)
                        } label: {
                            Label("\(n) 线程\(n == 6 ? "（推荐）" : "")", systemImage: store.downloaderConnections == n ? "checkmark" : "bolt.fill")
                        }
                    }
                } label: {
                    Label("\(store.downloaderConnections)T", systemImage: "bolt.fill")
                        .font(.caption.weight(.bold))
                }
                .buttonStyle(.bordered)
                .tint(.teal)

                Button {
                    let clip = UIPasteboard.general.string ?? ""
                    directURLInput = (clip.lowercased().hasPrefix("http://") || clip.lowercased().hasPrefix("https://")) ? clip : ""
                    showDirectURLAlert = true
                } label: {
                    Image(systemName: "link.badge.plus")
                }
                .buttonStyle(.bordered)
                .tint(.indigo)
                .help("粘贴直链启动多线程加速下载")

                Button {
                    apiKeyInput = client.apiKey
                    showApiKeySheet = true
                } label: {
                    Image(systemName: client.apiKey.isEmpty ? "key" : "key.fill")
                }
                .buttonStyle(.bordered)
                .tint(client.apiKey.isEmpty ? .primary : .teal)
                .help("配置 N网会员 API Key（与 LCModHub 自动共享）")
            }
            .padding(.horizontal, 14)
            .padding(.top, 4)

            HStack {
                Picker("排序", selection: $sortMode) {
                    ForEach(SVWorkshopSort.allCases, id: \.self) { s in
                        Text(s.rawValue).tag(s)
                    }
                }
                .pickerStyle(.segmented)
                .onChange(of: sortMode) { _ in reloadMods() }

                Button("网页模式") { showWebFallback = true }
                    .font(.caption)
                    .buttonStyle(.bordered)
            }
            .padding(.horizontal, 14)

            if let err = client.errorMessage {
                VStack(spacing: 8) {
                    Text(err).font(.caption).foregroundColor(.red).multilineTextAlignment(.center)
                    HStack {
                        Button("重试") { reloadMods() }.buttonStyle(.borderedProminent)
                        Button("切换 N网内置浏览器") { showWebFallback = true }.buttonStyle(.bordered)
                    }
                }
                .padding()
                Spacer()
            } else if client.isLoading && client.mods.isEmpty {
                Spacer()
                ProgressView("正在加载星露谷 N网创意工坊（免登录/免 API Key）...")
                Spacer()
            } else {
                ScrollView {
                    LazyVGrid(columns: gridColumns, spacing: 12) {
                        ForEach(client.mods) { mod in
                            let isInstalled = store.installedNexusModIds.contains(mod.modId)
                            let fromLC = store.lcModHubInstalledNexusIds.contains(mod.modId)
                            SVWorkshopModCard(mod: mod, isInstalled: isInstalled, fromLCModHub: fromLC)
                                .onTapGesture { selectedMod = mod }
                        }
                    }
                    .padding(.horizontal, 14)
                    .padding(.bottom, 12)

                    if client.mods.count < client.totalCount && !client.isLoading {
                        Button("加载更多（已显示 \(client.mods.count) / \(client.totalCount)）") {
                            client.fetchMods(keyword: searchText, sort: sortMode, offset: client.mods.count, append: true)
                        }
                        .buttonStyle(.bordered)
                        .padding(.bottom, 16)
                    } else if client.isLoading {
                        ProgressView().padding(.bottom, 16)
                    }
                }
            }
        }
        .onAppear {
            if client.mods.isEmpty { reloadMods() }
        }
        .sheet(item: $selectedMod) { mod in
            SVWorkshopDetailSheet(mod: mod, client: client, store: store) { jumpModId in
                client.fetchModById(jumpModId) { target, _ in
                    if let target { selectedMod = target }
                }
            }
        }
        .sheet(isPresented: $showWebFallback) {
            NavigationStack {
                SVNexusBrowserTab(store: store)
                    .navigationTitle("N网网页直连（自动抓直链多线程加速）")
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .navigationBarTrailing) {
                            Button("关闭") { showWebFallback = false }
                        }
                    }
            }
        }
        .sheet(isPresented: Binding(
            get: { directDownloadRequest != nil },
            set: { if !$0 { directDownloadRequest = nil } }
        )) {
            if let req = directDownloadRequest {
                SVMultiStreamDownloadSheet(
                    request: req,
                    modTitle: directDownloadTitle,
                    store: store,
                    nexusModId: 0,
                    modMeta: nil,
                    onFinished: { _ in
                        directDownloadRequest = nil
                    },
                    onRequestWebFallback: nil
                )
            }
        }
        .alert("NexusMods API Key（与 LCModHub 共享）", isPresented: $showApiKeySheet) {
            TextField("免费账号留空即可，会员填 API Key", text: $apiKeyInput)
            Button("保存") { client.apiKey = apiKeyInput.trimmingCharacters(in: .whitespacesAndNewlines) }
            Button("取消", role: .cancel) {}
        } message: {
            Text(client.apiKeyInheritedFromLCModHub
                 ? "当前已自动继承 LiveContainer LCModHub 模块中的 API Key。免费账号留空也能自动抓取 Slow Download 直链并启用多线程下载。"
                 : "不填 API Key 也能完整浏览、搜索并自动将免费 Slow Download 转入 \(store.downloaderConnections) 线程加速下载器；会员填 API Key 可直接免跳转下载（并与 LCModHub 自动共享）。")
        }
        .alert("⚡ 类 Motrix 直链多线程下载", isPresented: $showDirectURLAlert) {
            TextField("https://... (.zip / .rar / .7z)", text: $directURLInput)
            Button("开始 \(store.downloaderConnections) 线程下载") {
                var raw = directURLInput.trimmingCharacters(in: .whitespacesAndNewlines)
                if !raw.isEmpty && !raw.contains("://") { raw = "https://" + raw }
                guard let u = URL(string: raw) else { return }
                let req = SVDownloadRequest()
                req.url = u
                req.suggestedFileName = u.lastPathComponent.isEmpty ? "direct_mod.zip" : u.lastPathComponent
                req.maxConnections = UInt(store.downloaderConnections)
                directDownloadTitle = req.suggestedFileName ?? "直链多线程下载"
                directDownloadRequest = req
            }
            Button("取消", role: .cancel) {}
        } message: {
            Text("粘贴任意 N网 CDN / GitHub / 香蕉网 / 网盘直链，使用与 LCModHub 同款的 \(store.downloaderConnections) 线程分片引擎下载并自动解压安装到 Documents/mods。")
        }
    }

    private func reloadMods() {
        client.fetchMods(keyword: searchText, sort: sortMode, offset: 0, append: false)
    }
}

private struct SVWorkshopModCard: View {
    let mod: SVWorkshopModItem
    let isInstalled: Bool
    let fromLCModHub: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            ZStack {
                if let pic = mod.pictureUrl, let url = URL(string: pic) {
                    AsyncImage(url: url) { phase in
                        switch phase {
                        case .success(let image):
                            image.resizable().aspectRatio(contentMode: .fill)
                        default:
                            Color(.tertiarySystemFill)
                                .overlay(Image(systemName: "leaf.fill").foregroundColor(.green.opacity(0.5)))
                        }
                    }
                    .frame(height: 112)
                    .clipped()
                } else {
                    Color(.tertiarySystemFill)
                        .frame(height: 112)
                        .overlay(Image(systemName: "leaf.fill").font(.title).foregroundColor(.green.opacity(0.5)))
                }

                VStack {
                    HStack {
                        if isInstalled {
                            Text(fromLCModHub ? "✅ LCModHub" : "✅ 已安装")
                                .font(.system(size: 10, weight: .bold))
                                .foregroundColor(.white)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(Capsule().fill(fromLCModHub ? Color.teal.opacity(0.92) : Color.green.opacity(0.9)))
                        }
                        Spacer()
                        Text("ID \(mod.modId)")
                            .font(.system(size: 10, weight: .bold, design: .monospaced))
                            .foregroundColor(.white)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(Capsule().fill(Color.black.opacity(0.65)))
                    }
                    .padding(6)
                    Spacer()
                }
            }

            VStack(alignment: .leading, spacing: 4) {
                Text(mod.name)
                    .font(.subheadline.bold())
                    .lineLimit(1)
                Text(mod.summary)
                    .font(.caption2)
                    .foregroundColor(.secondary)
                    .lineLimit(2)
                    .frame(height: 28, alignment: .topLeading)

                HStack(spacing: 8) {
                    Label(formatCount(mod.endorsements), systemImage: "hand.thumbsup.fill")
                        .foregroundColor(.orange)
                    Label(formatCount(mod.downloads), systemImage: "arrow.down.circle.fill")
                        .foregroundColor(.blue)
                    Spacer()
                    if !mod.requirements.isEmpty {
                        Text("前置 \(mod.requirements.count)")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundColor(.purple)
                    }
                }
                .font(.caption2)
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 10)
        }
        .background(RoundedRectangle(cornerRadius: 12).fill(Color(.secondarySystemBackground)))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private func formatCount(_ n: Int) -> String {
        if n >= 1_000_000 { return String(format: "%.1fM", Double(n) / 1_000_000.0) }
        if n >= 1_000 { return String(format: "%.1fK", Double(n) / 1_000.0) }
        return "\(n)"
    }
}

// ---- Mod Detail + Requirements Guide + Multi-Stream Direct/Web Installer ----

private struct SVWorkshopDetailSheet: View {
    let mod: SVWorkshopModItem
    @ObservedObject var client: SVWorkshopClient
    @ObservedObject var store: SVModStore
    var onJumpToRequirement: (Int) -> Void

    @State private var files: [SVWorkshopModFile] = []
    @State private var loadingFiles = true
    @State private var fileError: String?
    @State private var installBanner: String?
    @State private var webDownloadURL: URL?
    @State private var webDownloadFileMeta: SVWorkshopModFile?
    @State private var directDownloadRequest: SVDownloadRequest?
    @State private var directDownloadFileMeta: SVWorkshopModFile?
    @Environment(\.dismiss) private var dismiss

    private var isAlreadyInstalled: Bool {
        store.installedNexusModIds.contains(mod.modId)
    }

    private var isFromLCModHub: Bool {
        store.lcModHubInstalledNexusIds.contains(mod.modId)
    }

    var body: some View {
        NavigationStack {
            List {
                // Header cover + metadata
                Section {
                    VStack(alignment: .leading, spacing: 8) {
                        if let pic = mod.pictureUrl, let url = URL(string: pic) {
                            AsyncImage(url: url) { phase in
                                if case .success(let img) = phase {
                                    img.resizable().aspectRatio(contentMode: .fill).frame(maxHeight: 165).clipped().cornerRadius(10)
                                }
                            }
                        }
                        HStack(alignment: .center, spacing: 8) {
                            Text(mod.name).font(.title3.bold())
                            if isAlreadyInstalled {
                                Text(isFromLCModHub ? "✅ 已通过 LCModHub 安装" : "✅ 本地已安装")
                                    .font(.caption2.weight(.bold))
                                    .foregroundColor(.white)
                                    .padding(.horizontal, 7)
                                    .padding(.vertical, 3)
                                    .background(Capsule().fill(isFromLCModHub ? Color.teal : Color.green))
                            }
                        }
                        HStack(spacing: 12) {
                            Text("作者: \(mod.author)")
                            Text("更新: \(mod.updatedAt)")
                            Text("ID: \(mod.modId)")
                        }
                        .font(.caption).foregroundColor(.secondary)
                        Text(mod.summary).font(.footnote)
                    }
                }

                if let banner = installBanner {
                    Section {
                        Text(banner).font(.caption).foregroundColor(.teal)
                    }
                }

                // Prerequisite Dependencies Guide (exact Nexus ID + LCModHub + name matching)
                if !mod.requirements.isEmpty {
                    Section("前置依赖检测（联动 LCModHub 与本机已装模组）") {
                        ForEach(mod.requirements) { req in
                            let isSmapi = req.modName.localizedCaseInsensitiveContains("SMAPI")
                            let matchState = requirementMatchState(req)
                            let installed = isSmapi || matchState != nil
                            HStack {
                                Image(systemName: installed ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                                    .foregroundColor(installed ? .green : .orange)
                                VStack(alignment: .leading) {
                                    Text(req.modName).font(.subheadline)
                                    Text(isSmapi
                                         ? "已内置 SMAPI 4.5.2（无需重复安装）"
                                         : (matchState ?? "建议先安装此前置依赖"))
                                        .font(.caption2).foregroundColor(.secondary)
                                }
                                Spacer()
                                if !installed && req.modId > 0 {
                                    Button("去安装") {
                                        onJumpToRequirement(req.modId)
                                    }
                                    .buttonStyle(.borderedProminent)
                                    .tint(.orange)
                                    .font(.caption)
                                }
                            }
                        }
                    }
                }

                // Downloadable Files
                Section("可下载文件（⚡ \(store.downloaderConnections) 线程分片加速 + 自动解压至 Documents/mods）") {
                    if loadingFiles {
                        ProgressView("正在拉取文件列表...")
                    } else if let err = fileError {
                        Text(err).font(.caption).foregroundColor(.red)
                    } else if files.isEmpty {
                        Text("暂无可下载文件").font(.caption).foregroundColor(.secondary)
                    } else {
                        ForEach(files) { file in
                            HStack(alignment: .center, spacing: 10) {
                                VStack(alignment: .leading, spacing: 3) {
                                    HStack(spacing: 6) {
                                        Text(file.name).font(.subheadline.bold())
                                        if file.category == "MAIN" {
                                            Text("主文件").font(.system(size: 10, weight: .bold))
                                                .foregroundColor(.white).padding(.horizontal, 5).padding(.vertical, 1)
                                                .background(Capsule().fill(Color.green))
                                        }
                                    }
                                    Text("v\(file.version) · \(formatSize(file.sizeInBytes)) · \(file.category)")
                                        .font(.caption2).foregroundColor(.secondary)
                                    if !file.description.isEmpty {
                                        Text(file.description).font(.caption2).foregroundColor(.secondary).lineLimit(2)
                                    }
                                }
                                Spacer()
                                Button("加速安装") {
                                    startDownload(file)
                                }
                                .buttonStyle(.borderedProminent)
                                .tint(.teal)
                                .font(.caption)
                            }
                        }
                    }
                }
            }
            .navigationTitle("模组详情 #\(mod.modId)")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("关闭") { dismiss() }
                }
            }
        }
        .onAppear {
            client.fetchFiles(modId: mod.modId) { list, err in
                loadingFiles = false
                files = list
                fileError = err
            }
        }
        // Multi-stream direct download sheet (Premium API key path)
        .sheet(isPresented: Binding(get: { directDownloadRequest != nil }, set: { if !$0 { directDownloadRequest = nil } })) {
            if let req = directDownloadRequest {
                SVMultiStreamDownloadSheet(
                    request: req,
                    modTitle: mod.name,
                    store: store,
                    nexusModId: mod.modId,
                    modMeta: (name: mod.name, author: mod.author, version: directDownloadFileMeta?.version ?? "", pictureUrl: mod.pictureUrl),
                    onFinished: { msg in
                        installBanner = msg
                        directDownloadRequest = nil
                    },
                    onRequestWebFallback: { _ in
                        let f = directDownloadFileMeta
                        directDownloadRequest = nil
                        if let f { openWebDownload(f) }
                    }
                )
            }
        }
        // Free account Slow Download web sheet -> intercepts CDN link into the same multi-stream downloader!
        .sheet(isPresented: Binding(get: { webDownloadURL != nil }, set: { if !$0 { webDownloadURL = nil } })) {
            if let u = webDownloadURL {
                NavigationStack {
                    SVDirectWebDownloadSheet(
                        url: u,
                        mod: mod,
                        file: webDownloadFileMeta,
                        store: store
                    ) { msg in
                        installBanner = msg
                        webDownloadURL = nil
                    }
                    .navigationTitle("点击 Slow Download 自动多线程加速")
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .navigationBarTrailing) {
                            Button("关闭") { webDownloadURL = nil }
                        }
                    }
                }
            }
        }
    }

    private func requirementMatchState(_ req: SVWorkshopRequirement) -> String? {
        if req.modId > 0 && store.lcModHubInstalledNexusIds.contains(req.modId) {
            return "已通过 LCModHub 安装此前置 (Nexus #\(req.modId))"
        }
        if req.modId > 0 && store.installedNexusModIds.contains(req.modId) {
            return "本机已检测到此前置 (Nexus #\(req.modId))"
        }
        let low = req.modName.lowercased()
        let compact = low.replacingOccurrences(of: " ", with: "")
        if let hit = store.mods.first(where: { m in
            let mn = m.name.lowercased()
            let mid = m.id.lowercased()
            return mn.contains(low) || low.contains(mn) || mid.contains(compact)
        }) {
            let src = hit.sourceLabel.map { "（\($0)）" } ?? ""
            return "本地已检测到同名模组「\(hit.name)」\(src)"
        }
        return nil
    }

    private func startDownload(_ file: SVWorkshopModFile) {
        if !client.apiKey.isEmpty {
            installBanner = "正在请求会员直链，即将启动 ⚡ \(store.downloaderConnections) 线程下载 \(file.name)..."
            client.fetchPremiumDirectURL(modId: mod.modId, fileId: file.fileId) { directURL, note in
                if let directURL {
                    let req = SVDownloadRequest()
                    req.url = directURL
                    req.suggestedFileName = file.uri.isEmpty ? "\(file.name).zip" : file.uri
                    req.maxConnections = UInt(store.downloaderConnections)
                    directDownloadFileMeta = file
                    directDownloadRequest = req
                } else {
                    if let note { installBanner = note }
                    openWebDownload(file)
                }
            }
        } else {
            openWebDownload(file)
        }
    }

    private func openWebDownload(_ file: SVWorkshopModFile) {
        webDownloadFileMeta = file
        let str = "https://www.nexusmods.com/stardewvalley/mods/\(mod.modId)?tab=files&file_id=\(file.fileId)&nmm=0"
        webDownloadURL = URL(string: str)
    }

    private func formatSize(_ bytes: Int64) -> String {
        if bytes <= 0 { return "未知大小" }
        let bcf = ByteCountFormatter()
        bcf.countStyle = .file
        return bcf.string(fromByteCount: bytes)
    }
}

// ---- Free Slow Download Sheet with Multi-Stream CDN Handoff -----------------

private struct SVDirectWebDownloadSheet: View {
    let url: URL
    let mod: SVWorkshopModItem
    let file: SVWorkshopModFile?
    @ObservedObject var store: SVModStore
    var onFinished: (String) -> Void

    @State private var currentURL: URL
    @State private var progressText: String
    @State private var interceptedRequest: SVDownloadRequest?
    @State private var fallbackURL: URL?
    @State private var fallbackTriggerNonce = 0

    init(url: URL, mod: SVWorkshopModItem, file: SVWorkshopModFile?, store: SVModStore, onFinished: @escaping (String) -> Void) {
        self.url = url
        self.mod = mod
        self.file = file
        self.store = store
        self.onFinished = onFinished
        _currentURL = State(initialValue: url)
        _progressText = State(initialValue: "⚡ 已启用同款 \(store.downloaderConnections) 线程加速：登录 N网并点「Slow Download」，自动抓取直链转入多线程下载器并解压安装！")
    }

    var body: some View {
        VStack(spacing: 0) {
            Text(progressText)
                .font(.caption)
                .foregroundColor(.white)
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color.teal.opacity(0.92))

            SVNexusWebViewPublic(
                url: $currentURL,
                maxConnections: store.downloaderConnections,
                fallbackURL: $fallbackURL,
                fallbackTriggerNonce: $fallbackTriggerNonce,
                onInterceptDirectDownload: { req, _ in
                    if (req.suggestedFileName?.isEmpty ?? true), let f = file, !f.uri.isEmpty {
                        req.suggestedFileName = f.uri
                    }
                    interceptedRequest = req
                },
                onDownloadedFallbackFile: { fileURL in
                    progressText = "正在解压安装 \(fileURL.lastPathComponent)..."
                    store.installArchive(
                        at: fileURL,
                        fallbackName: mod.name,
                        nexusModId: mod.modId,
                        modName: mod.name,
                        author: mod.author,
                        version: file?.version ?? "",
                        pictureUrl: mod.pictureUrl,
                        removeSourceAfter: true
                    ) { ok, msg in
                        if ok { onFinished(msg) } else { progressText = msg }
                    }
                },
                onProgress: { msg in
                    progressText = msg
                }
            )
        }
        .sheet(isPresented: Binding(
            get: { interceptedRequest != nil },
            set: { if !$0 { interceptedRequest = nil } }
        )) {
            if let req = interceptedRequest {
                SVMultiStreamDownloadSheet(
                    request: req,
                    modTitle: mod.name,
                    store: store,
                    nexusModId: mod.modId,
                    modMeta: (name: mod.name, author: mod.author, version: file?.version ?? "", pictureUrl: mod.pictureUrl),
                    onFinished: { msg in
                        interceptedRequest = nil
                        onFinished(msg)
                    },
                    onRequestWebFallback: { fbURL in
                        interceptedRequest = nil
                        fallbackURL = fbURL
                        fallbackTriggerNonce += 1
                    }
                )
            }
        }
    }
}

// ---- LCModHub-Identical Motrix Multi-Stream Download Progress Sheet ---------

struct SVMultiStreamDownloadSheet: View {
    let request: SVDownloadRequest
    let modTitle: String
    @ObservedObject var store: SVModStore
    let nexusModId: Int
    let modMeta: (name: String, author: String, version: String, pictureUrl: String?)?
    var onFinished: (String) -> Void
    var onRequestWebFallback: ((URL) -> Void)?

    @State private var task: SVDownloadTask?
    @State private var progress = SVDownloadProgress()
    @State private var latestDirectURL = ""
    @State private var isExtracting = false
    @State private var errorObj: NSError?
    @State private var copiedHint = false
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            VStack(spacing: 16) {
                VStack(alignment: .leading, spacing: 12) {
                    Text(modTitle)
                        .font(.headline)
                        .lineLimit(2)

                    HStack(spacing: 8) {
                        Text(modeBadgeText)
                            .font(.system(size: 11, weight: .bold))
                            .foregroundColor(.white)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 4)
                            .background(Capsule().fill(modeBadgeColor))
                        Spacer()
                        if progress.retryCount > 0 {
                            Text("续传 \(progress.retryCount) 次")
                                .font(.caption2)
                                .foregroundColor(.orange)
                        }
                    }

                    Text("\(progress.resolvedFileName) · \(URL(string: latestDirectURL)?.host ?? request.url.host ?? "CDN")")
                        .font(.caption)
                        .foregroundColor(.secondary)
                        .lineLimit(2)

                    Text(speedDisplayText)
                        .font(.system(size: 26, weight: .bold, design: .monospaced))
                        .foregroundColor(progress.isPaused ? .orange : .teal)

                    Text(statsDisplayText)
                        .font(.system(size: 12.5, weight: .medium, design: .monospaced))
                        .foregroundColor(.secondary)

                    ProgressView(value: isExtracting ? 1.0 : progress.fraction)
                        .tint(isExtracting ? .green : .teal)

                    Text(copiedHint
                         ? "✅ 已复制真实下载直链（也可粘贴到 Motrix / 迅雷等工具）"
                         : (isExtracting ? "正在使用内置引擎解压并写入 Documents/mods…" : progress.statusMessage))
                        .font(.caption)
                        .foregroundColor(copiedHint ? .green : .secondary)
                        .lineLimit(3)

                    if let err = errorObj {
                        VStack(alignment: .leading, spacing: 8) {
                            Text("❌ \(err.localizedDescription)")
                                .font(.caption)
                                .foregroundColor(.red)
                            HStack(spacing: 10) {
                                Button("立即重试") { startDownload() }
                                    .buttonStyle(.borderedProminent)
                                    .tint(.teal)
                                if onRequestWebFallback != nil,
                                   err.code == SVDownloadErrorCode.authOrExpired.rawValue {
                                    Button("改用浏览器直下") {
                                        let u = request.url
                                        dismiss()
                                        onRequestWebFallback?(u)
                                    }
                                    .buttonStyle(.bordered)
                                    .tint(.orange)
                                }
                            }
                            .font(.caption.weight(.semibold))
                        }
                        .padding(.top, 4)
                    }

                    HStack(spacing: 10) {
                        Button {
                            guard let t = task else { return }
                            if t.isPaused { t.resume() } else { t.pause() }
                        } label: {
                            Text(progress.isPaused ? "继续" : "暂停")
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.bordered)
                        .tint(.teal)
                        .disabled(isExtracting || errorObj != nil)

                        Button {
                            if !latestDirectURL.isEmpty {
                                UIPasteboard.general.string = latestDirectURL
                                copiedHint = true
                            }
                        } label: {
                            Text("复制直链")
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.bordered)
                        .tint(.indigo)

                        Button(role: .destructive) {
                            task?.cancel()
                            dismiss()
                        } label: {
                            Text("取消")
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.bordered)
                    }
                    .font(.subheadline.weight(.semibold))
                    .padding(.top, 4)
                }
                .padding(18)
                .background(RoundedRectangle(cornerRadius: 18).fill(Color(.secondarySystemBackground)))
                .padding(.horizontal, 16)

                Spacer()
            }
            .padding(.top, 20)
            .navigationTitle("⚡ 内置多线程加速下载器")
            .navigationBarTitleDisplayMode(.inline)
        }
        .interactiveDismissDisabled(!isExtracting && errorObj == nil)
        .onAppear {
            latestDirectURL = request.url.absoluteString
            startDownload()
        }
        .onDisappear {
            if let t = task, !t.isFinished && !t.isCancelled {
                t.cancel()
            }
        }
    }

    private var modeBadgeText: String {
        if isExtracting { return "📦 正在自动解压安装" }
        if progress.isPaused { return "⏸️ 已暂停（可断点续传）" }
        if progress.supportsMultiStream {
            return "⚡ \(max(1, Int(progress.activeConnections))) 线程并发加速"
        }
        return "🚀 单线程断点续传直链"
    }

    private var modeBadgeColor: Color {
        if isExtracting { return .green }
        if progress.isPaused { return .orange }
        return progress.supportsMultiStream ? .teal : .blue
    }

    private var speedDisplayText: String {
        if isExtracting { return "解压安装中…" }
        if progress.isPaused { return "已暂停" }
        if progress.bytesPerSecond > 10.0 {
            return "\(SVDownloader.formatBytes(UInt64(progress.bytesPerSecond)))/s"
        }
        return progress.supportsMultiStream ? "加速连接中…" : "连接中…"
    }

    private var statsDisplayText: String {
        let doneStr = SVDownloader.formatBytes(UInt64(max(0, progress.bytesDownloaded)))
        if progress.totalBytes > 0 {
            let totStr = SVDownloader.formatBytes(UInt64(progress.totalBytes))
            var eta = ""
            if !progress.isPaused && progress.bytesPerSecond > 1024.0 && progress.totalBytes > progress.bytesDownloaded {
                let secs = Double(progress.totalBytes - progress.bytesDownloaded) / progress.bytesPerSecond
                if secs < 60.0 { eta = String(format: " · 剩余 %.0f 秒", ceil(secs)) }
                else { eta = String(format: " · 剩余 %.1f 分钟", secs / 60.0) }
            }
            return String(format: "%@ / %@ (%.1f%%)%@", doneStr, totStr, progress.fraction * 100.0, eta)
        }
        return "已下载 \(doneStr)"
    }

    private func startDownload() {
        errorObj = nil
        copiedHint = false
        isExtracting = false
        task = SVDownloader.shared().startDownload(with: request, progress: { p in
            self.progress = p
            if !p.directURLString.isEmpty {
                self.latestDirectURL = p.directURLString
            }
        }, completion: { localURL, fileName, err in
            if let nsErr = err as NSError? {
                if nsErr.code == SVDownloadErrorCode.cancelled.rawValue {
                    dismiss()
                    return
                }
                self.errorObj = nsErr
                return
            }
            guard let localURL else { return }
            self.isExtracting = true
            let displayName = modMeta?.name ?? modTitle
            let fbName = (fileName?.isEmpty == false ? URL(fileURLWithPath: fileName!).deletingPathExtension().lastPathComponent : modTitle)
            store.installArchive(
                at: localURL,
                fallbackName: fbName,
                nexusModId: nexusModId,
                modName: displayName,
                author: modMeta?.author,
                version: modMeta?.version,
                pictureUrl: modMeta?.pictureUrl,
                removeSourceAfter: true
            ) { ok, msg in
                self.isExtracting = false
                if ok {
                    onFinished(msg)
                    dismiss()
                } else {
                    self.errorObj = NSError(domain: "com.svmono.extract", code: 1, userInfo: [NSLocalizedDescriptionKey: msg])
                }
            }
        })
    }
}
