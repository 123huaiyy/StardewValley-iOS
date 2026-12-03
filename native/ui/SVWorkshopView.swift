import SwiftUI
import UIKit
import WebKit

// ---- Native Stardew Valley Workshop (NexusMods GraphQL v2, StS2-style Card UI) --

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

    var apiKey: String {
        get { UserDefaults.standard.string(forKey: "svmono_nexus_apikey") ?? "" }
        set { UserDefaults.standard.set(newValue, forKey: "svmono_nexus_apikey") }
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
        // Support direct numeric Mod ID or Nexus URL lookup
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
                    completion(nil, "需要 N网会员 API Key，将自动切换免费内置下载页")
                    return
                }
                completion(dl, nil)
            }
        }.resume()
    }

    static func extractModId(from input: String) -> Int? {
        if let n = Int(input), n > 0 { return n }
        // Match nexusmods.com/stardewvalley/mods/12345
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

// ---- StS2-Style Native Card Workshop Tab ------------------------------------

struct SVWorkshopTabView: View {
    @ObservedObject var store: SVModStore
    @StateObject private var client = SVWorkshopClient()
    @State private var searchText = ""
    @State private var sortMode: SVWorkshopSort = .endorsements
    @State private var selectedMod: SVWorkshopModItem?
    @State private var showApiKeySheet = false
    @State private var apiKeyInput = ""
    @State private var showWebFallback = false

    private let gridColumns = [GridItem(.adaptive(minimum: 260), spacing: 12)]

    var body: some View {
        VStack(spacing: 8) {
            // Search + ID direct lookup + Sort bar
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

                Button {
                    apiKeyInput = client.apiKey
                    showApiKeySheet = true
                } label: {
                    Image(systemName: client.apiKey.isEmpty ? "key" : "key.fill")
                }
                .buttonStyle(.bordered)
                .help("可选：填写 N网会员 API Key 一键高速直下")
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
                            SVWorkshopModCard(mod: mod)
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
                    .navigationTitle("N网网页直连（免费账号自动接管下载）")
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .navigationBarTrailing) {
                            Button("关闭") { showWebFallback = false }
                        }
                    }
            }
        }
        .alert("NexusMods API Key（可选）", isPresented: $showApiKeySheet) {
            TextField("免费账号留空即可，会员填 API Key", text: $apiKeyInput)
            Button("保存") { client.apiKey = apiKeyInput.trimmingCharacters(in: .whitespacesAndNewlines) }
            Button("取消", role: .cancel) {}
        } message: {
            Text("不填 API Key 也能完整浏览、搜索并自动拦截免费 Slow Download 解压安装；仅 N网 Premium 会员需要填写以开启一键直链下载。")
        }
    }

    private func reloadMods() {
        client.fetchMods(keyword: searchText, sort: sortMode, offset: 0, append: false)
    }
}

private struct SVWorkshopModCard: View {
    let mod: SVWorkshopModItem

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            ZStack(alignment: .topTrailing) {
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

                Text("ID \(mod.modId)")
                    .font(.system(size: 10, weight: .bold, design: .monospaced))
                    .foregroundColor(.white)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background(Capsule().fill(Color.black.opacity(0.65)))
                    .padding(6)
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

// ---- Mod Detail + Requirements Guide + Direct/Web Download Installer --------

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
    @Environment(\.dismiss) private var dismiss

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
                        Text(mod.name).font(.title3.bold())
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
                        Text(banner).font(.caption).foregroundColor(.blue)
                    }
                }

                // StS2-style Prerequisite Dependencies Guide
                if !mod.requirements.isEmpty {
                    Section("前置依赖检测（仿工坊引导）") {
                        ForEach(mod.requirements) { req in
                            let isSmapi = req.modName.localizedCaseInsensitiveContains("SMAPI")
                            let installed = isSmapi || isRequirementInstalled(req.modName)
                            HStack {
                                Image(systemName: installed ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                                    .foregroundColor(installed ? .green : .orange)
                                VStack(alignment: .leading) {
                                    Text(req.modName).font(.subheadline)
                                    Text(isSmapi ? "已内置 SMAPI 4.5.2（无需重复安装）" : (installed ? "本地已检测到同名模组" : "建议先安装此前置依赖"))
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
                Section("可下载文件（下载后自动解压至 Documents/mods）") {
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
                                Button("安装") {
                                    startDownload(file)
                                }
                                .buttonStyle(.borderedProminent)
                                .tint(.green)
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
        .sheet(isPresented: Binding(get: { webDownloadURL != nil }, set: { if !$0 { webDownloadURL = nil } })) {
            if let u = webDownloadURL {
                NavigationStack {
                    SVDirectWebDownloadSheet(url: u, store: store) { msg in
                        installBanner = msg
                        webDownloadURL = nil
                    }
                    .navigationTitle("点击 Slow Download 自动解压安装")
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

    private func isRequirementInstalled(_ reqName: String) -> Bool {
        let low = reqName.lowercased()
        return store.mods.contains { m in
            let mn = m.name.lowercased()
            let mid = m.id.lowercased()
            return mn.contains(low) || low.contains(mn) || mid.contains(low.replacingOccurrences(of: " ", with: ""))
        }
    }

    private func startDownload(_ file: SVWorkshopModFile) {
        if !client.apiKey.isEmpty {
            installBanner = "正在请求会员直链下载 \(file.name)..."
            client.fetchPremiumDirectURL(modId: mod.modId, fileId: file.fileId) { directURL, _ in
                if let directURL {
                    downloadAndExtractDirect(directURL, displayName: file.name)
                } else {
                    openWebDownload(file)
                }
            }
        } else {
            openWebDownload(file)
        }
    }

    private func openWebDownload(_ file: SVWorkshopModFile) {
        let str = "https://www.nexusmods.com/stardewvalley/mods/\(mod.modId)?tab=files&file_id=\(file.fileId)&nmm=0"
        webDownloadURL = URL(string: str)
    }

    private func downloadAndExtractDirect(_ url: URL, displayName: String) {
        installBanner = "正在高速下载 \(displayName)..."
        URLSession.shared.downloadTask(with: url) { tmpURL, _, err in
            if let err {
                DispatchQueue.main.async { installBanner = "下载失败: \(err.localizedDescription)" }
                return
            }
            guard let tmpURL else { return }
            var errBuf = [CChar](repeating: 0, count: 512)
            let rc = tmpURL.path.withCString { zPtr in
                store.modsURL.path.withCString { dPtr in
                    sv_zip_extract_to_dir(zPtr, dPtr, &errBuf, errBuf.count)
                }
            }
            DispatchQueue.main.async {
                if rc == 0 {
                    store.reload()
                    installBanner = "✅ 「\(displayName)」已解压安装到 Documents/mods，重启游戏即可生效！"
                } else {
                    installBanner = "❌ 解压失败: \(String(cString: errBuf))"
                }
            }
        }.resume()
    }

    private func formatSize(_ bytes: Int64) -> String {
        if bytes <= 0 { return "未知大小" }
        let bcf = ByteCountFormatter()
        bcf.countStyle = .file
        return bcf.string(fromByteCount: bytes)
    }
}

private struct SVDirectWebDownloadSheet: View {
    let url: URL
    @ObservedObject var store: SVModStore
    var onFinished: (String) -> Void
    @State private var currentURL: URL
    @State private var progressText = "请在下方页面登录 N网账号并点击「Slow Download」，下载完成后会自动解压安装"

    init(url: URL, store: SVModStore, onFinished: @escaping (String) -> Void) {
        self.url = url
        self.store = store
        self.onFinished = onFinished
        _currentURL = State(initialValue: url)
    }

    var body: some View {
        VStack(spacing: 0) {
            Text(progressText)
                .font(.caption)
                .foregroundColor(.white)
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .frame(maxWidth: .infinity)
                .background(Color.green.opacity(0.85))

            SVNexusWebViewPublic(url: $currentURL) { fileURL in
                progressText = "正在解压安装 \(fileURL.lastPathComponent)..."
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
                            onFinished("✅ 已自动解压安装 \(fileURL.lastPathComponent) 到 Documents/mods，重启游戏后生效！")
                        } else {
                            progressText = "❌ 解压失败（仅支持 .zip）: \(String(cString: errBuf))"
                        }
                    }
                }
            } onProgress: { msg in
                progressText = msg
            }
        }
    }
}
