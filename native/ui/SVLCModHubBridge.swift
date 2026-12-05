import Foundation

// ---- Bidirectional Bridge between StardewValley-iOS (SVMono) & LCModHub ----
//
// Reads & syncs across three channels (gracefully degrading outside LiveContainer):
//   1. Per-game bridge manifest: <Game>/Documents/.lcmodhub_bridge.json (written by LCModHub v1.6.0+)
//   2. LiveContainer host store: <LC_ROOT>/Documents/LCModHub/{settings.json, mods_library.json, Downloads/}
//   3. In-game workshop manifest: <Game>/Documents/.sv_installed_meta.json (read by LCModHub v1.6.0+)

struct SVLCModHubRecordSummary {
    let modId: String
    let name: String
    let author: String
    let version: String
    let nexusModId: Int
    let enabled: Bool
    let isExternal: Bool
    let deployedFolders: [String]
    let smapiUniqueIds: [String]
    let previewImageUrl: String?
}

struct SVInGameMetaEntry {
    let folderName: String
    let nexusModId: Int
    let name: String
    let author: String
    let version: String
    let previewImageUrl: String?
}

final class SVLCModHubBridge {
    static let shared = SVLCModHubBridge()

    private init() {}

    /// Discovers LiveContainer host's Documents/LCModHub directory when running as a LiveContainer guest.
    func discoverHostLCModHubURL(gameDocsURL: URL) -> URL? {
        let fm = FileManager.default
        var candidates: [URL] = []

        if let lcHome = ProcessInfo.processInfo.environment["LC_HOME_PATH"], !lcHome.isEmpty {
            candidates.append(URL(fileURLWithPath: lcHome).appendingPathComponent("Documents/LCModHub", isDirectory: true))
        }

        // Standard LiveContainer guest path:
        // .../Documents/Data/Application/<GUEST-UUID>/Documents -> .../Documents/LCModHub
        let path = gameDocsURL.standardizedFileURL.path
        if let range = path.range(of: "/Data/Application/") {
            let lcDocsPrefix = String(path[..<range.lowerBound])
            candidates.append(URL(fileURLWithPath: lcDocsPrefix).appendingPathComponent("LCModHub", isDirectory: true))
        }

        // Fallback: walk up to 5 ancestors checking for LCModHub/settings.json or LCModHub/mods_library.json
        var cur = gameDocsURL.deletingLastPathComponent()
        for _ in 0..<5 {
            candidates.append(cur.appendingPathComponent("LCModHub", isDirectory: true))
            let parent = cur.deletingLastPathComponent()
            if parent.path == cur.path { break }
            cur = parent
        }

        for cand in candidates {
            var isDir: ObjCBool = false
            if fm.fileExists(atPath: cand.path, isDirectory: &isDir), isDir.boolValue {
                let hasKnownFile = fm.fileExists(atPath: cand.appendingPathComponent("settings.json").path) ||
                                   fm.fileExists(atPath: cand.appendingPathComponent("mods_library.json").path) ||
                                   fm.fileExists(atPath: cand.appendingPathComponent("Downloads").path)
                if hasKnownFile {
                    return cand
                }
            }
        }
        return nil
    }

    // MARK: - Shared Settings (Nexus API Key + Motrix Downloader Thread Count)

    func readSharedApiKey(gameDocsURL: URL) -> (key: String, fromLCModHub: Bool) {
        let local = (UserDefaults.standard.string(forKey: "svmono_nexus_apikey") ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if !local.isEmpty {
            return (local, false)
        }
        if let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL),
           let dict = readJSONDict(hostDir.appendingPathComponent("settings.json")),
           let key = dict["nexusApiKey"] as? String {
            let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty {
                return (trimmed, true)
            }
        }
        return ("", false)
    }

    func saveSharedApiKey(_ key: String, gameDocsURL: URL) {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        UserDefaults.standard.set(trimmed, forKey: "svmono_nexus_apikey")
        // Also write through to LCModHub/settings.json when accessible so both sides stay in sync
        if let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL) {
            let settingsURL = hostDir.appendingPathComponent("settings.json")
            if var dict = readJSONDict(settingsURL) {
                if trimmed.isEmpty {
                    dict.removeValue(forKey: "nexusApiKey")
                } else {
                    dict["nexusApiKey"] = trimmed
                }
                writeJSONDict(dict, to: settingsURL)
            }
        }
    }

    func readSharedDownloaderConnections(gameDocsURL: URL) -> Int {
        // Priority: live LCModHub/settings.json -> local UserDefaults -> per-game bridge -> default 6
        if let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL),
           let dict = readJSONDict(hostDir.appendingPathComponent("settings.json")),
           let n = dict["downloaderMaxConnections"] as? Int, (1...8).contains(n) {
            return n
        }
        let local = UserDefaults.standard.integer(forKey: "svmono_dl_connections")
        if (1...8).contains(local) {
            return local
        }
        if let bridge = readJSONDict(gameDocsURL.appendingPathComponent(".lcmodhub_bridge.json")),
           let n = bridge["downloaderMaxConnections"] as? Int, (1...8).contains(n) {
            return n
        }
        return 6
    }

    func saveSharedDownloaderConnections(_ connections: Int, gameDocsURL: URL) {
        let clamped = max(1, min(8, connections))
        UserDefaults.standard.set(clamped, forKey: "svmono_dl_connections")
        if let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL) {
            let settingsURL = hostDir.appendingPathComponent("settings.json")
            if var dict = readJSONDict(settingsURL) {
                dict["downloaderMaxConnections"] = clamped
                writeJSONDict(dict, to: settingsURL)
            }
        }
    }

    // MARK: - Unified LCModHub Records Loader

    func loadLCModHubRecords(gameDocsURL: URL) -> (connected: Bool, version: String?, records: [SVLCModHubRecordSummary]) {
        var connected = false
        var version: String? = nil
        var byId: [String: SVLCModHubRecordSummary] = [:]

        // 1. Per-game bridge manifest (most accurate, works in shared AppGroup too)
        if let bridge = readJSONDict(gameDocsURL.appendingPathComponent(".lcmodhub_bridge.json")) {
            connected = true
            version = bridge["lcModHubVersion"] as? String
            if let arr = bridge["mods"] as? [[String: Any]] {
                for obj in arr {
                    if let rec = parseBridgeModRecord(obj) {
                        byId[rec.modId] = rec
                    }
                }
            }
        }

        // 2. LiveContainer host Documents/LCModHub/mods_library.json (covers mods installed before v1.6.0 bridge file)
        if let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL) {
            connected = true
            if let lib = readJSONDict(hostDir.appendingPathComponent("mods_library.json")),
               let arr = lib["mods"] as? [[String: Any]] {
                for obj in arr {
                    let dom = ((obj["nexusDomain"] as? String) ?? "").lowercased()
                    let gk = ((obj["gameKey"] as? String) ?? "").lowercased()
                    let isStardew = (dom == "stardewvalley") || gk.contains("stardew") || gk.contains("星露谷")
                    guard isStardew else { continue }
                    if let rec = parseLibraryModRecord(obj), byId[rec.modId] == nil {
                        byId[rec.modId] = rec
                    }
                }
            }
        }

        return (connected, version, Array(byId.values))
    }

    private func parseBridgeModRecord(_ obj: [String: Any]) -> SVLCModHubRecordSummary? {
        guard let modId = obj["modId"] as? String, !modId.isEmpty else { return nil }
        let ext = (obj["externalSource"] as? String) ?? ""
        return SVLCModHubRecordSummary(
            modId: modId,
            name: (obj["name"] as? String) ?? "Mod",
            author: (obj["author"] as? String) ?? "",
            version: (obj["version"] as? String) ?? "",
            nexusModId: (obj["nexusModId"] as? Int) ?? 0,
            enabled: (obj["enabled"] as? Bool) ?? true,
            isExternal: !ext.isEmpty,
            deployedFolders: (obj["deployedFolders"] as? [String]) ?? [],
            smapiUniqueIds: (obj["smapiUniqueIds"] as? [String]) ?? [],
            previewImageUrl: obj["previewImageUrl"] as? String
        )
    }

    private func parseLibraryModRecord(_ obj: [String: Any]) -> SVLCModHubRecordSummary? {
        guard let modId = obj["modId"] as? String, !modId.isEmpty else { return nil }
        var folders: [String] = []
        var seen = Set<String>()
        if let extFn = obj["externalFolderName"] as? String, !extFn.isEmpty {
            seen.insert(extFn.lowercased())
            folders.append(extFn)
        }
        if let rels = obj["deployedRelativePaths"] as? [String] {
            for rel in rels {
                let first = rel.split(separator: "/").first.map(String.init) ?? ""
                if !first.isEmpty && !seen.contains(first.lowercased()) {
                    seen.insert(first.lowercased())
                    folders.append(first)
                }
            }
        }
        let ext = (obj["externalSource"] as? String) ?? ""
        return SVLCModHubRecordSummary(
            modId: modId,
            name: (obj["name"] as? String) ?? "Mod",
            author: (obj["author"] as? String) ?? "",
            version: (obj["version"] as? String) ?? "",
            nexusModId: (obj["nexusModId"] as? Int) ?? 0,
            enabled: (obj["enabled"] as? Bool) ?? true,
            isExternal: !ext.isEmpty,
            deployedFolders: folders,
            smapiUniqueIds: (obj["smapiUniqueIds"] as? [String]) ?? [],
            previewImageUrl: obj["previewImageUrl"] as? String
        )
    }

    // MARK: - In-Game Workshop Metadata (.sv_installed_meta.json)

    func loadInGameMeta(gameDocsURL: URL) -> [String: SVInGameMetaEntry] {
        let metaURL = gameDocsURL.appendingPathComponent(".sv_installed_meta.json")
        guard let root = readJSONDict(metaURL),
              let folders = root["folders"] as? [String: [String: Any]] else {
            return [:]
        }
        var out: [String: SVInGameMetaEntry] = [:]
        for (folder, obj) in folders {
            out[folder.lowercased()] = SVInGameMetaEntry(
                folderName: folder,
                nexusModId: (obj["nexusModId"] as? Int) ?? 0,
                name: (obj["name"] as? String) ?? folder,
                author: (obj["author"] as? String) ?? "",
                version: (obj["version"] as? String) ?? "",
                previewImageUrl: obj["previewImageUrl"] as? String
            )
        }
        return out
    }

    func recordInGameInstall(gameDocsURL: URL,
                             deployedFolders: [String],
                             nexusModId: Int,
                             name: String,
                             author: String,
                             version: String,
                             pictureUrl: String?) {
        guard !deployedFolders.isEmpty else { return }
        let metaURL = gameDocsURL.appendingPathComponent(".sv_installed_meta.json")
        var root = readJSONDict(metaURL) ?? ["schemaVersion": 1]
        var folders = (root["folders"] as? [String: Any]) ?? [:]
        let now = Int64(Date().timeIntervalSince1970)
        for fn in deployedFolders {
            var entry: [String: Any] = [
                "nexusModId": nexusModId,
                "name": name,
                "author": author,
                "version": version,
                "source": "sv_workshop",
                "installedAt": now
            ]
            if let pic = pictureUrl, !pic.isEmpty {
                entry["previewImageUrl"] = pic
            }
            folders[fn] = entry
        }
        root["schemaVersion"] = 1
        root["updatedAt"] = now
        root["folders"] = folders
        writeJSONDict(root, to: metaURL)
    }

    func removeInGameMeta(gameDocsURL: URL, folderName: String) {
        let metaURL = gameDocsURL.appendingPathComponent(".sv_installed_meta.json")
        guard var root = readJSONDict(metaURL),
              var folders = root["folders"] as? [String: Any] else { return }
        let matched = folders.keys.filter { $0.caseInsensitiveCompare(folderName) == .orderedSame }
        guard !matched.isEmpty else { return }
        for k in matched { folders.removeValue(forKey: k) }
        root["folders"] = folders
        root["updatedAt"] = Int64(Date().timeIntervalSince1970)
        writeJSONDict(root, to: metaURL)
    }

    // MARK: - Pending LCModHub Downloads Discovery

    func pendingLCModHubDownloads(gameDocsURL: URL) -> [URL] {
        guard let hostDir = discoverHostLCModHubURL(gameDocsURL: gameDocsURL) else { return [] }
        let dlDir = hostDir.appendingPathComponent("Downloads", isDirectory: true)
        guard let items = try? FileManager.default.contentsOfDirectory(
            at: dlDir,
            includingPropertiesForKeys: [.isRegularFileKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else { return [] }
        let exts: Set<String> = ["zip", "rar", "7z", "tar", "gz", "tgz", "xz"]
        return items.filter { exts.contains($0.pathExtension.lowercased()) }.sorted { a, b in
            let da = (try? a.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            let db = (try? b.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            return da > db
        }
    }

    // MARK: - Legacy Documents/Mods -> Documents/mods Safe Migration (APFS Case-Sensitive Fix)

    @discardableResult
    func migrateLegacyCapitalModsIfNeeded(gameDocsURL: URL, modsURL: URL) -> Int {
        let fm = FileManager.default
        let capURL = gameDocsURL.appendingPathComponent("Mods", isDirectory: true)
        var capSt = stat()
        var lowSt = stat()
        guard lstat(capURL.path, &capSt) == 0 else { return 0 }
        // Ignore symlinks (e.g. Mods -> mods already created by bridge.m)
        guard (Int32(capSt.st_mode) & Int32(S_IFMT)) == Int32(S_IFDIR) else { return 0 }
        try? fm.createDirectory(at: modsURL, withIntermediateDirectories: true)
        guard stat(modsURL.path, &lowSt) == 0 else { return 0 }
        // Case-insensitive guard: same inode means same folder
        if capSt.st_dev == lowSt.st_dev && capSt.st_ino == lowSt.st_ino { return 0 }

        guard let items = try? fm.contentsOfDirectory(at: capURL, includingPropertiesForKeys: nil) else { return 0 }
        var moved = 0
        for item in items {
            let name = item.lastPathComponent
            if name == ".DS_Store" {
                try? fm.removeItem(at: item)
                continue
            }
            let dst = modsURL.appendingPathComponent(name)
            if !fm.fileExists(atPath: dst.path) {
                if (try? fm.moveItem(at: item, to: dst)) != nil {
                    moved += 1
                }
            }
        }
        if let rem = try? fm.contentsOfDirectory(at: capURL, includingPropertiesForKeys: nil), rem.isEmpty {
            try? fm.removeItem(at: capURL)
            try? fm.createSymbolicLink(atPath: capURL.path, withDestinationPath: "mods")
        }
        return moved
    }

    // MARK: - UpdateKeys Helper

    static func parseNexusModId(fromUpdateKeys obj: Any?) -> Int? {
        guard let arr = obj as? [Any] else { return nil }
        for item in arr {
            guard let s = item as? String else { continue }
            guard let r = s.range(of: "nexus:", options: .caseInsensitive) else { continue }
            let tail = s[r.upperBound...].trimmingCharacters(in: .whitespaces)
            let digits = tail.prefix { $0.isNumber }
            if let v = Int(digits), v > 0 { return v }
        }
        return nil
    }

    // MARK: - JSON Helpers

    private func readJSONDict(_ url: URL) -> [String: Any]? {
        guard let data = try? Data(contentsOf: url),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return nil
        }
        return obj
    }

    private func writeJSONDict(_ dict: [String: Any], to url: URL) {
        guard let data = try? JSONSerialization.data(withJSONObject: dict, options: [.prettyPrinted, .sortedKeys]) else {
            return
        }
        try? data.write(to: url, options: .atomic)
    }
}
