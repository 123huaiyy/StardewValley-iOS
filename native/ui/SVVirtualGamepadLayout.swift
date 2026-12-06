import Foundation
import SwiftUI
import UIKit

// ---- Stardew Valley Minimalist Theme System --------------------------------

enum SVHudTheme: Int, CaseIterable, Codable, Identifiable {
    case woodMinimal = 0     // 星露谷木框（简约深木 + 暖金描边，默认）
    case parchmentLight = 1  // 羊皮纸清透（经典羊皮纸 + 橡木框）
    case frostedMinimal = 2  // 极简雾透（低干扰通透石纹）

    var id: Int { rawValue }

    var displayName: String {
        switch self {
        case .woodMinimal: return "星露谷木框"
        case .parchmentLight: return "羊皮纸清透"
        case .frostedMinimal: return "极简雾透"
        }
    }

    var fillTop: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.27, green: 0.16, blue: 0.08).opacity(0.76)
        case .parchmentLight:
            return Color(red: 0.97, green: 0.87, blue: 0.67).opacity(0.84)
        case .frostedMinimal:
            return Color(red: 0.16, green: 0.13, blue: 0.10).opacity(0.46)
        }
    }

    var fillBottom: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.17, green: 0.10, blue: 0.05).opacity(0.84)
        case .parchmentLight:
            return Color(red: 0.89, green: 0.74, blue: 0.49).opacity(0.88)
        case .frostedMinimal:
            return Color(red: 0.10, green: 0.08, blue: 0.06).opacity(0.56)
        }
    }

    var pressedFill: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.78, green: 0.54, blue: 0.22).opacity(0.88)
        case .parchmentLight:
            return Color(red: 0.82, green: 0.56, blue: 0.20).opacity(0.92)
        case .frostedMinimal:
            return Color(red: 0.88, green: 0.72, blue: 0.38).opacity(0.78)
        }
    }

    var outerBorder: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.40, green: 0.22, blue: 0.09).opacity(0.92)
        case .parchmentLight:
            return Color(red: 0.46, green: 0.25, blue: 0.10).opacity(0.95)
        case .frostedMinimal:
            return Color(red: 0.95, green: 0.86, blue: 0.68).opacity(0.42)
        }
    }

    var innerRim: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.94, green: 0.77, blue: 0.43).opacity(0.58)
        case .parchmentLight:
            return Color(red: 1.00, green: 0.96, blue: 0.85).opacity(0.78)
        case .frostedMinimal:
            return Color.white.opacity(0.18)
        }
    }

    var primaryText: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 1.00, green: 0.95, blue: 0.84)
        case .parchmentLight:
            return Color(red: 0.24, green: 0.12, blue: 0.04)
        case .frostedMinimal:
            return Color(red: 0.98, green: 0.95, blue: 0.88)
        }
    }

    var secondaryText: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.92, green: 0.81, blue: 0.58).opacity(0.86)
        case .parchmentLight:
            return Color(red: 0.42, green: 0.24, blue: 0.10).opacity(0.88)
        case .frostedMinimal:
            return Color(red: 0.90, green: 0.85, blue: 0.74).opacity(0.75)
        }
    }

    var joystickTrackFill: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.18, green: 0.11, blue: 0.06).opacity(0.48)
        case .parchmentLight:
            return Color(red: 0.94, green: 0.84, blue: 0.64).opacity(0.46)
        case .frostedMinimal:
            return Color.black.opacity(0.28)
        }
    }

    var joystickKnobTop: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.93, green: 0.76, blue: 0.43).opacity(0.92)
        case .parchmentLight:
            return Color(red: 0.62, green: 0.37, blue: 0.16).opacity(0.90)
        case .frostedMinimal:
            return Color(red: 0.96, green: 0.88, blue: 0.70).opacity(0.78)
        }
    }

    var joystickKnobBottom: Color {
        switch self {
        case .woodMinimal:
            return Color(red: 0.68, green: 0.46, blue: 0.19).opacity(0.94)
        case .parchmentLight:
            return Color(red: 0.42, green: 0.23, blue: 0.09).opacity(0.94)
        case .frostedMinimal:
            return Color(red: 0.76, green: 0.66, blue: 0.48).opacity(0.82)
        }
    }
}

enum SVButtonAccent: String, CaseIterable, Codable, Identifiable {
    case wood
    case green
    case gold
    case coral
    case sky
    case lavender

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .wood: return "原木"
        case .green: return "草绿"
        case .gold: return "麦金"
        case .coral: return "珊瑚红"
        case .sky: return "晴空蓝"
        case .lavender: return "淡紫"
        }
    }

    var tintColor: Color {
        switch self {
        case .wood:     return Color(red: 0.91, green: 0.74, blue: 0.40)
        case .green:    return Color(red: 0.48, green: 0.82, blue: 0.44)
        case .gold:     return Color(red: 0.96, green: 0.77, blue: 0.30)
        case .coral:    return Color(red: 0.90, green: 0.46, blue: 0.40)
        case .sky:      return Color(red: 0.46, green: 0.76, blue: 0.92)
        case .lavender: return Color(red: 0.74, green: 0.60, blue: 0.92)
        }
    }
}

// ---- Virtual Control Model & Input Dispatch --------------------------------

enum SVControlKind: String, CaseIterable, Codable, Identifiable {
    case joystick
    case dpad
    case faceButton
    case shoulderButton
    case miniButton

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .joystick: return "左摇杆"
        case .dpad: return "十字键"
        case .faceButton: return "手柄圆键"
        case .shoulderButton: return "肩键条"
        case .miniButton: return "简约小键"
        }
    }

    var baseSize: CGSize {
        switch self {
        case .joystick: return CGSize(width: 116, height: 116)
        case .dpad: return CGSize(width: 118, height: 118)
        case .faceButton: return CGSize(width: 54, height: 54)
        case .shoulderButton: return CGSize(width: 68, height: 32)
        case .miniButton: return CGSize(width: 44, height: 30)
        }
    }
}

enum SVControlAction: Codable, Equatable, Hashable {
    case joystick
    case dpad
    case key(scancode: Int32, keycode: Int32)
    case keyCombo(modScancode: Int32, modKeycode: Int32, scancode: Int32, keycode: Int32)
    case hotbarPrev
    case hotbarNext
    case mouseLeft
    case mouseRight
    case zoomIn
    case zoomOut
    case keyboardPrompt

    var shortDescription: String {
        switch self {
        case .joystick: return "WASD 摇杆"
        case .dpad: return "WASD 十字键"
        case .key(let sc, _): return SVKeyCatalog.keyName(forScancode: sc)
        case .keyCombo(let msc, _, let sc, _):
            return "\(SVKeyCatalog.modifierShortName(forScancode: msc))+\(SVKeyCatalog.keyName(forScancode: sc))"
        case .hotbarPrev: return "滚轮上一格 (LB)"
        case .hotbarNext: return "滚轮下一格 (RB)"
        case .mouseLeft: return "鼠标左键"
        case .mouseRight: return "鼠标右键"
        case .zoomIn: return "画面放大"
        case .zoomOut: return "画面缩小"
        case .keyboardPrompt: return "弹出输入法"
        }
    }

    func trigger(pressed: Bool) {
        switch self {
        case .joystick, .dpad:
            break
        case .key(let sc, let kc):
            sv_input_push_key(sc, kc, pressed ? 1 : 0)
        case .keyCombo(let msc, let mkc, let sc, let kc):
            if pressed {
                sv_input_push_key(msc, mkc, 1)
                sv_input_push_key(sc, kc, 1)
            } else {
                sv_input_push_key(sc, kc, 0)
                sv_input_push_key(msc, mkc, 0)
            }
        case .hotbarPrev:
            if pressed { sv_input_push_mouse_wheel(1) }
        case .hotbarNext:
            if pressed { sv_input_push_mouse_wheel(-1) }
        case .mouseLeft:
            sv_input_push_mouse_button(1, pressed ? 1 : 0, 1, 0, 0)
        case .mouseRight:
            sv_input_push_mouse_button(3, pressed ? 1 : 0, 1, 0, 0)
        case .zoomIn:
            if pressed { sv_input_add_zoom_delta(0.15) }
        case .zoomOut:
            if pressed { sv_input_add_zoom_delta(-0.15) }
        case .keyboardPrompt:
            if pressed {
                SVOverlayHost.shared.promptTextInput(title: "发送键盘文本", initialText: "")
            }
        }
    }
}

struct SVVirtualControlItem: Identifiable, Codable, Equatable {
    var id: String
    var kind: SVControlKind
    var label: String
    var sublabel: String
    var symbolName: String?
    var accent: SVButtonAccent
    var action: SVControlAction
    var normX: Double
    var normY: Double
    var sizeScale: Double
    var opacityScale: Double

    init(
        id: String = UUID().uuidString,
        kind: SVControlKind,
        label: String,
        sublabel: String = "",
        symbolName: String? = nil,
        accent: SVButtonAccent = .wood,
        action: SVControlAction,
        normX: Double,
        normY: Double,
        sizeScale: Double = 1.0,
        opacityScale: Double = 1.0
    ) {
        self.id = id
        self.kind = kind
        self.label = label
        self.sublabel = sublabel
        self.symbolName = symbolName
        self.accent = accent
        self.action = action
        self.normX = normX
        self.normY = normY
        self.sizeScale = sizeScale
        self.opacityScale = opacityScale
    }

    var isMovementControl: Bool {
        kind == .joystick || kind == .dpad
    }
}

// ---- Built-in Presets & Addable Control Catalog ----------------------------

enum SVLayoutPreset: Int, CaseIterable, Identifiable {
    case minimalGamepad = 0      // 简约手柄（推荐）
    case fullGamepadWithMods = 1 // 完整手柄 + 模组快捷键
    case retroDpad = 2           // 复古十字键掌机
    case minimalTapAssist = 3    // 极简点触辅助（4 键）

    var id: Int { rawValue }

    var displayName: String {
        switch self {
        case .minimalGamepad: return "简约手柄（推荐）"
        case .fullGamepadWithMods: return "完整手柄 + 模组键"
        case .retroDpad: return "十字键复古掌机"
        case .minimalTapAssist: return "极简点触辅助"
        }
    }

    var subtitle: String {
        switch self {
        case .minimalGamepad: return "左摇杆 + ABXY 菱形键 + LB/RB 切栏 + 4 枚简约功能键"
        case .fullGamepadWithMods: return "左摇杆 + ABXY + LB/RB/LT + 地图/日志/F1/F2/P/K/缩放/键盘"
        case .retroDpad: return "木纹十字键 + ABXY + LB/RB + 地图/日志/F1"
        case .minimalTapAssist: return "仅保留工具/交互/取消/查物 4 键，画面最清爽"
        }
    }

    func makeControls() -> [SVVirtualControlItem] {
        switch self {
        case .minimalGamepad:
            return [
                SVVirtualControlItem(id: "stick", kind: .joystick, label: "摇杆", accent: .wood, action: .joystick, normX: 0.125, normY: 0.74),
                SVVirtualControlItem(id: "lb", kind: .shoulderButton, label: "LB", sublabel: "上格", accent: .wood, action: .hotbarPrev, normX: 0.085, normY: 0.14),
                SVVirtualControlItem(id: "rb", kind: .shoulderButton, label: "RB", sublabel: "下格", accent: .wood, action: .hotbarNext, normX: 0.825, normY: 0.14),
                SVVirtualControlItem(id: "btn_y", kind: .faceButton, label: "Y", sublabel: "背包", accent: .sky, action: .key(scancode: 8, keycode: 101), normX: 0.855, normY: 0.56),
                SVVirtualControlItem(id: "btn_x", kind: .faceButton, label: "X", sublabel: "工具", accent: .gold, action: .key(scancode: 6, keycode: 99), normX: 0.785, normY: 0.70),
                SVVirtualControlItem(id: "btn_b", kind: .faceButton, label: "B", sublabel: "菜单", accent: .coral, action: .key(scancode: 41, keycode: 27), normX: 0.925, normY: 0.70),
                SVVirtualControlItem(id: "btn_a", kind: .faceButton, label: "A", sublabel: "交互", accent: .green, action: .key(scancode: 27, keycode: 120), normX: 0.855, normY: 0.84),
                SVVirtualControlItem(id: "mini_map", kind: .miniButton, label: "地图", accent: .sky, action: .key(scancode: 16, keycode: 109), normX: 0.20, normY: 0.14),
                SVVirtualControlItem(id: "mini_journal", kind: .miniButton, label: "日志", accent: .gold, action: .key(scancode: 9, keycode: 102), normX: 0.275, normY: 0.14),
                SVVirtualControlItem(id: "mini_f1", kind: .miniButton, label: "F1", accent: .wood, action: .key(scancode: 58, keycode: 1073741882), normX: 0.655, normY: 0.14),
                SVVirtualControlItem(id: "mini_kb", kind: .miniButton, label: "键盘", symbolName: "keyboard", accent: .wood, action: .keyboardPrompt, normX: 0.73, normY: 0.14),
            ]
        case .fullGamepadWithMods:
            return [
                SVVirtualControlItem(id: "stick", kind: .joystick, label: "摇杆", accent: .wood, action: .joystick, normX: 0.125, normY: 0.74),
                SVVirtualControlItem(id: "lb", kind: .shoulderButton, label: "LB", sublabel: "上格", accent: .wood, action: .hotbarPrev, normX: 0.085, normY: 0.13),
                SVVirtualControlItem(id: "lt", kind: .shoulderButton, label: "LT", sublabel: "切行", accent: .lavender, action: .key(scancode: 43, keycode: 9), normX: 0.185, normY: 0.13),
                SVVirtualControlItem(id: "rb", kind: .shoulderButton, label: "RB", sublabel: "下格", accent: .wood, action: .hotbarNext, normX: 0.83, normY: 0.13),
                SVVirtualControlItem(id: "btn_y", kind: .faceButton, label: "Y", sublabel: "背包", accent: .sky, action: .key(scancode: 8, keycode: 101), normX: 0.855, normY: 0.56),
                SVVirtualControlItem(id: "btn_x", kind: .faceButton, label: "X", sublabel: "工具", accent: .gold, action: .key(scancode: 6, keycode: 99), normX: 0.785, normY: 0.70),
                SVVirtualControlItem(id: "btn_b", kind: .faceButton, label: "B", sublabel: "菜单", accent: .coral, action: .key(scancode: 41, keycode: 27), normX: 0.925, normY: 0.70),
                SVVirtualControlItem(id: "btn_a", kind: .faceButton, label: "A", sublabel: "交互", accent: .green, action: .key(scancode: 27, keycode: 120), normX: 0.855, normY: 0.84),
                SVVirtualControlItem(id: "mini_map", kind: .miniButton, label: "地图", accent: .sky, action: .key(scancode: 16, keycode: 109), normX: 0.285, normY: 0.13),
                SVVirtualControlItem(id: "mini_journal", kind: .miniButton, label: "日志", accent: .gold, action: .key(scancode: 9, keycode: 102), normX: 0.355, normY: 0.13),
                SVVirtualControlItem(id: "mini_f1", kind: .miniButton, label: "F1", accent: .wood, action: .key(scancode: 58, keycode: 1073741882), normX: 0.08, normY: 0.48),
                SVVirtualControlItem(id: "mini_f2", kind: .miniButton, label: "F2", accent: .wood, action: .key(scancode: 59, keycode: 1073741883), normX: 0.15, normY: 0.48),
                SVVirtualControlItem(id: "mini_p", kind: .miniButton, label: "P", accent: .wood, action: .key(scancode: 19, keycode: 112), normX: 0.22, normY: 0.48),
                SVVirtualControlItem(id: "mini_k", kind: .miniButton, label: "K", accent: .wood, action: .key(scancode: 14, keycode: 107), normX: 0.29, normY: 0.48),
                SVVirtualControlItem(id: "mini_zout", kind: .miniButton, label: "−", symbolName: "minus", accent: .wood, action: .zoomOut, normX: 0.59, normY: 0.13),
                SVVirtualControlItem(id: "mini_zin", kind: .miniButton, label: "+", symbolName: "plus", accent: .wood, action: .zoomIn, normX: 0.655, normY: 0.13),
                SVVirtualControlItem(id: "mini_kb", kind: .miniButton, label: "键盘", symbolName: "keyboard", accent: .wood, action: .keyboardPrompt, normX: 0.725, normY: 0.13),
            ]
        case .retroDpad:
            return [
                SVVirtualControlItem(id: "dpad", kind: .dpad, label: "十字键", accent: .wood, action: .dpad, normX: 0.13, normY: 0.74),
                SVVirtualControlItem(id: "lb", kind: .shoulderButton, label: "LB", sublabel: "上格", accent: .wood, action: .hotbarPrev, normX: 0.085, normY: 0.14),
                SVVirtualControlItem(id: "rb", kind: .shoulderButton, label: "RB", sublabel: "下格", accent: .wood, action: .hotbarNext, normX: 0.825, normY: 0.14),
                SVVirtualControlItem(id: "btn_y", kind: .faceButton, label: "Y", sublabel: "背包", accent: .sky, action: .key(scancode: 8, keycode: 101), normX: 0.855, normY: 0.56),
                SVVirtualControlItem(id: "btn_x", kind: .faceButton, label: "X", sublabel: "工具", accent: .gold, action: .key(scancode: 6, keycode: 99), normX: 0.785, normY: 0.70),
                SVVirtualControlItem(id: "btn_b", kind: .faceButton, label: "B", sublabel: "菜单", accent: .coral, action: .key(scancode: 41, keycode: 27), normX: 0.925, normY: 0.70),
                SVVirtualControlItem(id: "btn_a", kind: .faceButton, label: "A", sublabel: "交互", accent: .green, action: .key(scancode: 27, keycode: 120), normX: 0.855, normY: 0.84),
                SVVirtualControlItem(id: "mini_map", kind: .miniButton, label: "地图", accent: .sky, action: .key(scancode: 16, keycode: 109), normX: 0.20, normY: 0.14),
                SVVirtualControlItem(id: "mini_journal", kind: .miniButton, label: "日志", accent: .gold, action: .key(scancode: 9, keycode: 102), normX: 0.275, normY: 0.14),
                SVVirtualControlItem(id: "mini_f1", kind: .miniButton, label: "F1", accent: .wood, action: .key(scancode: 58, keycode: 1073741882), normX: 0.725, normY: 0.14),
            ]
        case .minimalTapAssist:
            return [
                SVVirtualControlItem(id: "btn_x", kind: .faceButton, label: "X", sublabel: "工具", accent: .gold, action: .key(scancode: 6, keycode: 99), normX: 0.83, normY: 0.78),
                SVVirtualControlItem(id: "btn_a", kind: .faceButton, label: "A", sublabel: "交互", accent: .green, action: .key(scancode: 27, keycode: 120), normX: 0.915, normY: 0.70),
                SVVirtualControlItem(id: "btn_b", kind: .miniButton, label: "Esc", accent: .coral, action: .key(scancode: 41, keycode: 27), normX: 0.915, normY: 0.86),
                SVVirtualControlItem(id: "mini_f1", kind: .miniButton, label: "F1", accent: .wood, action: .key(scancode: 58, keycode: 1073741882), normX: 0.085, normY: 0.86),
            ]
        }
    }
}

struct SVControlTemplate: Identifiable {
    let id: String
    let title: String
    let detail: String
    let makeItem: () -> SVVirtualControlItem
}

struct SVSDLKeyDef: Identifiable, Hashable {
    var id: Int32 { scancode }
    let name: String
    let scancode: Int32
    let keycode: Int32
}

enum SVKeyCatalog {
    static let allKeyboardKeys: [SVSDLKeyDef] = {
        var list: [SVSDLKeyDef] = []
        // A-Z (scancode 4...29, keycode 97...122)
        for i in 0..<26 {
            let letter = String(UnicodeScalar(65 + i)!)
            list.append(SVSDLKeyDef(name: letter, scancode: Int32(4 + i), keycode: Int32(97 + i)))
        }
        // F1-F12 (scancode 58...69)
        for i in 0..<12 {
            let sc = Int32(58 + i)
            list.append(SVSDLKeyDef(name: "F\(i + 1)", scancode: sc, keycode: 0x40000000 | sc))
        }
        // 1-9, 0
        for i in 0..<9 {
            list.append(SVSDLKeyDef(name: "\(i + 1)", scancode: Int32(30 + i), keycode: Int32(49 + i)))
        }
        list.append(SVSDLKeyDef(name: "0", scancode: 39, keycode: 48))
        // Common special keys
        list.append(contentsOf: [
            SVSDLKeyDef(name: "Esc", scancode: 41, keycode: 27),
            SVSDLKeyDef(name: "Tab", scancode: 43, keycode: 9),
            SVSDLKeyDef(name: "Space", scancode: 44, keycode: 32),
            SVSDLKeyDef(name: "Enter", scancode: 40, keycode: 13),
            SVSDLKeyDef(name: "Backspace", scancode: 42, keycode: 8),
            SVSDLKeyDef(name: "Shift", scancode: 225, keycode: 1073742049),
            SVSDLKeyDef(name: "Ctrl", scancode: 224, keycode: 1073742048),
            SVSDLKeyDef(name: "Alt", scancode: 226, keycode: 1073742050),
            SVSDLKeyDef(name: "-", scancode: 45, keycode: 45),
            SVSDLKeyDef(name: "=", scancode: 46, keycode: 61),
            SVSDLKeyDef(name: "[", scancode: 47, keycode: 91),
            SVSDLKeyDef(name: "]", scancode: 48, keycode: 93),
            SVSDLKeyDef(name: "↑", scancode: 82, keycode: 1073741906),
            SVSDLKeyDef(name: "↓", scancode: 81, keycode: 1073741905),
            SVSDLKeyDef(name: "←", scancode: 80, keycode: 1073741904),
            SVSDLKeyDef(name: "→", scancode: 79, keycode: 1073741903),
        ])
        return list
    }()

    static let modifiers: [SVSDLKeyDef] = [
        SVSDLKeyDef(name: "无组合", scancode: 0, keycode: 0),
        SVSDLKeyDef(name: "Shift", scancode: 225, keycode: 1073742049),
        SVSDLKeyDef(name: "Ctrl", scancode: 224, keycode: 1073742048),
        SVSDLKeyDef(name: "Alt", scancode: 226, keycode: 1073742050),
    ]

    static func keyName(forScancode sc: Int32) -> String {
        allKeyboardKeys.first(where: { $0.scancode == sc })?.name ?? "Key#\(sc)"
    }

    static func modifierShortName(forScancode sc: Int32) -> String {
        modifiers.first(where: { $0.scancode == sc })?.name ?? "Mod"
    }

    static let gamepadTemplates: [SVControlTemplate] = [
        SVControlTemplate(id: "tpl_stick", title: "左摇杆（360° 移动）", detail: "星露谷木框摇杆，映射 WASD 移动") {
            SVVirtualControlItem(kind: .joystick, label: "摇杆", accent: .wood, action: .joystick, normX: 0.14, normY: 0.72)
        },
        SVControlTemplate(id: "tpl_dpad", title: "木纹十字键（D-Pad）", detail: "支持 8 向滑移按住，复古掌机手感") {
            SVVirtualControlItem(kind: .dpad, label: "十字键", accent: .wood, action: .dpad, normX: 0.14, normY: 0.72)
        },
        SVControlTemplate(id: "tpl_a", title: "A 键 · 交互 / 确认", detail: "拾取、对话、收菜、放置物品（X 键）") {
            SVVirtualControlItem(kind: .faceButton, label: "A", sublabel: "交互", accent: .green, action: .key(scancode: 27, keycode: 120), normX: 0.5, normY: 0.5)
        },
        SVControlTemplate(id: "tpl_x", title: "X 键 · 使用工具 / 攻击", detail: "挥舞工具、武器、浇水、蓄力（C 键）") {
            SVVirtualControlItem(kind: .faceButton, label: "X", sublabel: "工具", accent: .gold, action: .key(scancode: 6, keycode: 99), normX: 0.5, normY: 0.5)
        },
        SVControlTemplate(id: "tpl_b", title: "B 键 · 取消 / 菜单", detail: "关闭窗口、打开暂停菜单（Esc 键）") {
            SVVirtualControlItem(kind: .faceButton, label: "B", sublabel: "菜单", accent: .coral, action: .key(scancode: 41, keycode: 27), normX: 0.5, normY: 0.5)
        },
        SVControlTemplate(id: "tpl_y", title: "Y 键 · 背包 / 制作", detail: "快速开关背包与制作栏（E 键）") {
            SVVirtualControlItem(kind: .faceButton, label: "Y", sublabel: "背包", accent: .sky, action: .key(scancode: 8, keycode: 101), normX: 0.5, normY: 0.5)
        },
        SVControlTemplate(id: "tpl_lb", title: "LB 肩键 · 上一格物品", detail: "向左切换快捷工具栏格（滚轮上）") {
            SVVirtualControlItem(kind: .shoulderButton, label: "LB", sublabel: "上格", accent: .wood, action: .hotbarPrev, normX: 0.5, normY: 0.35)
        },
        SVControlTemplate(id: "tpl_rb", title: "RB 肩键 · 下一格物品", detail: "向右切换快捷工具栏格（滚轮下）") {
            SVVirtualControlItem(kind: .shoulderButton, label: "RB", sublabel: "下格", accent: .wood, action: .hotbarNext, normX: 0.5, normY: 0.35)
        },
        SVControlTemplate(id: "tpl_lt", title: "LT 肩键 · 切换物品栏行", detail: "背包三排工具栏快速轮切（Tab 键）") {
            SVVirtualControlItem(kind: .shoulderButton, label: "LT", sublabel: "切行", accent: .lavender, action: .key(scancode: 43, keycode: 9), normX: 0.5, normY: 0.35)
        },
        SVControlTemplate(id: "tpl_rt", title: "RT 肩键 · 步行 / 冲刺切换", detail: "按住切换跑步与慢走（Shift 键）") {
            SVVirtualControlItem(kind: .shoulderButton, label: "RT", sublabel: "慢走", accent: .wood, action: .key(scancode: 225, keycode: 1073742049), normX: 0.5, normY: 0.35)
        },
    ]

    static let stardewTemplates: [SVControlTemplate] = [
        SVControlTemplate(id: "tpl_map", title: "地图 (M)", detail: "快速打开星露谷世界地图") {
            SVVirtualControlItem(kind: .miniButton, label: "地图", accent: .sky, action: .key(scancode: 16, keycode: 109), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_journal", title: "任务日志 (F)", detail: "快速查看当前任务与布告栏") {
            SVVirtualControlItem(kind: .miniButton, label: "日志", accent: .gold, action: .key(scancode: 9, keycode: 102), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_bag", title: "背包 (E)", detail: "打开背包/技能/社交界面") {
            SVVirtualControlItem(kind: .miniButton, label: "背包", accent: .lavender, action: .key(scancode: 8, keycode: 101), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_tab", title: "切栏 (Tab)", detail: "切换物品栏行") {
            SVVirtualControlItem(kind: .miniButton, label: "Tab", accent: .wood, action: .key(scancode: 43, keycode: 9), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_zoom_in", title: "画面放大 (+)", detail: "实时拉近游戏视野") {
            SVVirtualControlItem(kind: .miniButton, label: "+", symbolName: "plus", accent: .wood, action: .zoomIn, normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_zoom_out", title: "画面缩小 (−)", detail: "实时拉远游戏视野") {
            SVVirtualControlItem(kind: .miniButton, label: "−", symbolName: "minus", accent: .wood, action: .zoomOut, normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_kb", title: "弹出键盘", detail: "唤起 iOS 软键盘输入中英文文本") {
            SVVirtualControlItem(kind: .miniButton, label: "键盘", symbolName: "keyboard", accent: .wood, action: .keyboardPrompt, normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_lclick", title: "鼠标左键", detail: "在当前光标位置按下左键") {
            SVVirtualControlItem(kind: .miniButton, label: "左键", accent: .gold, action: .mouseLeft, normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_rclick", title: "鼠标右键", detail: "在当前光标位置按下右键（收割/放置）") {
            SVVirtualControlItem(kind: .miniButton, label: "右键", accent: .green, action: .mouseRight, normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_emote", title: "表情轮盘 (Y)", detail: "打开农夫表情菜单") {
            SVVirtualControlItem(kind: .miniButton, label: "表情", accent: .coral, action: .key(scancode: 28, keycode: 121), normX: 0.5, normY: 0.45)
        },
    ]

    static let modHotkeyTemplates: [SVControlTemplate] = [
        SVControlTemplate(id: "tpl_f1", title: "F1 · Lookup Anything 查物", detail: "查看光标下物品/NPC/作物详情") {
            SVVirtualControlItem(kind: .miniButton, label: "F1", accent: .wood, action: .key(scancode: 58, keycode: 1073741882), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_f2", title: "F2 · 常用模组菜单", detail: "GMCM / 调试模组常用键") {
            SVVirtualControlItem(kind: .miniButton, label: "F2", accent: .wood, action: .key(scancode: 59, keycode: 1073741883), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_p", title: "P · CJB Cheats Menu", detail: "CJB 作弊菜单默认热键") {
            SVVirtualControlItem(kind: .miniButton, label: "P", accent: .gold, action: .key(scancode: 19, keycode: 112), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_i", title: "I · CJB Item Spawner", detail: "CJB 刷物菜单默认热键") {
            SVVirtualControlItem(kind: .miniButton, label: "I", accent: .gold, action: .key(scancode: 12, keycode: 105), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_k", title: "K · 模组快捷键 K", detail: "便携箱子 / 自动化等常用键") {
            SVVirtualControlItem(kind: .miniButton, label: "K", accent: .wood, action: .key(scancode: 14, keycode: 107), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_u", title: "U · 模组快捷键 U", detail: "Automate 叠加显示等常用键") {
            SVVirtualControlItem(kind: .miniButton, label: "U", accent: .wood, action: .key(scancode: 24, keycode: 117), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_b_mod", title: "B · 模组快捷键 B", detail: "Chests Anywhere 等常用键") {
            SVVirtualControlItem(kind: .miniButton, label: "B", accent: .wood, action: .key(scancode: 5, keycode: 98), normX: 0.5, normY: 0.45)
        },
        SVControlTemplate(id: "tpl_r", title: "R · 模组快捷键 R", detail: "常用交互 / 骑马召回键") {
            SVVirtualControlItem(kind: .miniButton, label: "R", accent: .wood, action: .key(scancode: 21, keycode: 114), normX: 0.5, normY: 0.45)
        },
    ]
}

// ---- Persisted Custom Layout Store -----------------------------------------

private struct SVTouchLayoutFileDTO: Codable {
    var version: Int
    var theme: SVHudTheme
    var hapticsEnabled: Bool
    var snapToGrid: Bool
    var controls: [SVVirtualControlItem]
}

final class SVTouchLayoutStore: ObservableObject {
    static let shared = SVTouchLayoutStore()

    @Published var theme: SVHudTheme = .woodMinimal { didSet { persist() } }
    @Published var hapticsEnabled: Bool = true { didSet { persist() } }
    @Published var snapToGrid: Bool = true { didSet { persist() } }
    @Published var controls: [SVVirtualControlItem] = []

    private var isBootstrapping = false

    private var fileURL: URL {
        let docs = String(cString: sv_bridge_get_documents_dir())
        return URL(fileURLWithPath: docs).appendingPathComponent("sv_touch_layout.json")
    }

    private init() {
        load()
    }

    func load() {
        isBootstrapping = true
        defer { isBootstrapping = false }

        if let data = try? Data(contentsOf: fileURL),
           let dto = try? JSONDecoder().decode(SVTouchLayoutFileDTO.self, from: data),
           !dto.controls.isEmpty {
            theme = dto.theme
            hapticsEnabled = dto.hapticsEnabled
            snapToGrid = dto.snapToGrid
            controls = dto.controls
        } else {
            theme = .woodMinimal
            hapticsEnabled = true
            snapToGrid = true
            controls = SVLayoutPreset.minimalGamepad.makeControls()
        }
    }

    func persist() {
        guard !isBootstrapping else { return }
        let dto = SVTouchLayoutFileDTO(
            version: 1,
            theme: theme,
            hapticsEnabled: hapticsEnabled,
            snapToGrid: snapToGrid,
            controls: controls
        )
        if let data = try? JSONEncoder().encode(dto) {
            try? data.write(to: fileURL, options: .atomic)
        }
    }

    func applyPreset(_ preset: SVLayoutPreset) {
        controls = preset.makeControls()
        persist()
    }

    @discardableResult
    func addControl(_ item: SVVirtualControlItem) -> SVVirtualControlItem {
        var placed = item
        // Avoid dropping directly on top of an existing control at the same spot
        var nx = placed.normX
        var ny = placed.normY
        for _ in 0..<8 {
            let overlaps = controls.contains { abs($0.normX - nx) < 0.035 && abs($0.normY - ny) < 0.055 }
            if !overlaps { break }
            nx = min(0.88, max(0.12, nx + 0.045))
            ny = min(0.84, max(0.16, ny + 0.045))
        }
        placed.normX = nx
        placed.normY = ny
        controls.append(placed)
        persist()
        return placed
    }

    func updateControl(_ updated: SVVirtualControlItem, persistNow: Bool = true) {
        guard let idx = controls.firstIndex(where: { $0.id == updated.id }) else { return }
        controls[idx] = updated
        if persistNow {
            persist()
        }
    }

    func deleteControl(id: String) {
        controls.removeAll { $0.id == id }
        persist()
    }

    func fireLightHaptic() {
        guard hapticsEnabled else { return }
        let gen = UIImpactFeedbackGenerator(style: .light)
        gen.impactOccurred()
    }
}
