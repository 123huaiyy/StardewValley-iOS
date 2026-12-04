import SwiftUI

private struct SVHudHitRectsKey: PreferenceKey {
    static var defaultValue: [String: CGRect] = [:]
    static func reduce(value: inout [String: CGRect], nextValue: () -> [String: CGRect]) {
        value.merge(nextValue()) { _, new in new }
    }
}

private extension View {
    func svHudHitRegion(_ id: String) -> some View {
        background(
            GeometryReader { geo in
                Color.clear.preference(key: SVHudHitRectsKey.self, value: [id: geo.frame(in: .global)])
            }
        )
    }
}

struct SVRootOverlayView: View {
    @ObservedObject var state: SVOverlayState
    @State private var gearOffsetY: CGFloat = 0

    private var shouldShowTouchControls: Bool {
        !state.isHudHidden && !state.controllerConnected && state.controlMode != 2
    }

    var body: some View {
        ZStack {
            // Left virtual joystick + right action buttons + bottom-left Mod hotkey bar
            if shouldShowTouchControls {
                VStack {
                    Spacer()
                    HStack(alignment: .bottom) {
                        VStack(alignment: .leading, spacing: 10) {
                            if state.showModHotkeys {
                                SVModHotkeyStrip()
                                    .svHudHitRegion("hotkeys")
                            }
                            SVVirtualJoystick(diameter: 118 * state.hudScale)
                                .svHudHitRegion("joystick")
                        }
                        .padding(.leading, 18)
                        .padding(.bottom, 14)

                        Spacer()

                        SVActionCluster(scale: state.hudScale)
                            .svHudHitRegion("actions")
                            .padding(.trailing, 18)
                            .padding(.bottom, 14)
                    }
                }
                .opacity(state.hudOpacity)
            } else if !state.isHudHidden && state.showModHotkeys && !state.controllerConnected {
                // TapToMove mode still keeps compact Mod Hotkey Bar accessible
                VStack {
                    Spacer()
                    HStack {
                        SVModHotkeyStrip()
                            .svHudHitRegion("hotkeys")
                            .padding(.leading, 18)
                            .padding(.bottom, 14)
                        Spacer()
                    }
                }
                .opacity(state.hudOpacity)
            }

            // Right-edge floating collapse button + Stardew-themed gear button
            HStack {
                Spacer()
                VStack(spacing: 8) {
                    Button {
                        withAnimation(.easeInOut(duration: 0.18)) {
                            state.isHudHidden.toggle()
                        }
                    } label: {
                        HStack(spacing: 3) {
                            Image(systemName: state.isHudHidden ? "chevron.left" : "eye.slash")
                                .font(.system(size: 11, weight: .bold))
                            Text(state.isHudHidden ? "展开" : "隐藏")
                                .font(.system(size: 11, weight: .semibold))
                        }
                        .foregroundColor(Color(red: 1.0, green: 0.94, blue: 0.80))
                        .padding(.horizontal, 9)
                        .padding(.vertical, 5)
                        .background(
                            Capsule()
                                .fill(Color(red: 0.25, green: 0.16, blue: 0.08).opacity(state.isHudHidden ? 0.50 : 0.82))
                                .overlay(Capsule().stroke(Color(red: 0.85, green: 0.65, blue: 0.30).opacity(0.75), lineWidth: 1))
                        )
                    }

                    Button {
                        SVOverlayHost.shared.openModManager()
                    } label: {
                        ZStack {
                            Circle()
                                .fill(
                                    LinearGradient(
                                        colors: [Color(red: 0.38, green: 0.23, blue: 0.10), Color(red: 0.22, green: 0.13, blue: 0.06)],
                                        startPoint: .topLeading,
                                        endPoint: .bottomTrailing
                                    )
                                )
                                .frame(width: 44, height: 44)
                                .overlay(Circle().stroke(Color(red: 0.94, green: 0.74, blue: 0.32), lineWidth: 1.8))
                                .shadow(color: .black.opacity(0.45), radius: 4, x: 0, y: 2)

                            Image(systemName: "gearshape.fill")
                                .font(.system(size: 20, weight: .semibold))
                                .foregroundColor(Color(red: 1.0, green: 0.92, blue: 0.68))
                        }
                    }
                    .opacity(state.isHudHidden ? 0.45 : 0.92)

                    Button {
                        state.requestMemoryPurge()
                    } label: {
                        let memColor: Color = state.liveMemoryRatio >= 0.85
                            ? Color(red: 1.0, green: 0.42, blue: 0.38)
                            : (state.liveMemoryRatio >= 0.72
                                ? Color(red: 1.0, green: 0.80, blue: 0.36)
                                : Color(red: 0.65, green: 0.94, blue: 0.68))
                        let pillText: String = {
                            let ram = state.liveMemoryShortText.isEmpty ? "释放" : state.liveMemoryShortText
                            if state.liveFps > 0 {
                                return "\(state.liveFps)f·\(ram)"
                            }
                            return ram
                        }()
                        HStack(spacing: 3) {
                            Image(systemName: state.isJitEnabled ? "bolt.fill" : "sparkles")
                                .font(.system(size: 10, weight: .bold))
                            Text(pillText)
                                .font(.system(size: 10, weight: .bold, design: .monospaced))
                                .monospacedDigit()
                        }
                        .foregroundColor(memColor)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 5)
                        .background(
                            Capsule()
                                .fill(Color(red: 0.20, green: 0.12, blue: 0.06).opacity(state.isHudHidden ? 0.50 : 0.84))
                                .overlay(Capsule().stroke(memColor.opacity(0.75), lineWidth: 1))
                        )
                    }
                    .opacity(state.isHudHidden ? 0.48 : 0.92)
                }
                .offset(y: gearOffsetY)
                .svHudHitRegion("gear")
                .gesture(
                    DragGesture(minimumDistance: 6)
                        .onChanged { val in
                            gearOffsetY = max(-140, min(140, val.translation.height))
                        }
                )
                .padding(.trailing, 10)
            }

            // Live startup & mod-loading progress banner (non-blocking)
            if !state.loadingStatus.isEmpty {
                VStack {
                    SVLoadingStatusBanner(
                        status: state.loadingStatus,
                        progress: state.loadingProgress,
                        elapsedSeconds: state.loadingElapsedSeconds,
                        memoryText: state.loadingMemoryText,
                        memoryRatio: state.loadingMemoryRatio
                    )
                    .padding(.top, 14)
                    Spacer()
                }
                .transition(.opacity)
                .allowsHitTesting(false)
            }

            // Toast notification banner
            if let toast = state.toastMessage {
                VStack {
                    Text(toast)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(.white)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                        .background(Capsule().fill(Color.black.opacity(0.78)))
                        .padding(.top, state.loadingStatus.isEmpty ? 14 : 74)
                    Spacer()
                }
                .transition(.opacity)
                .allowsHitTesting(false)
            }
        }
        .onPreferenceChange(SVHudHitRectsKey.self) { rects in
            SVOverlayHost.shared.updateHudHitRects(rects)
        }
    }
}

private struct SVLoadingStatusBanner: View {
    let status: String
    let progress: Double
    let elapsedSeconds: Int
    let memoryText: String
    let memoryRatio: Double

    private var elapsedText: String {
        let mins = elapsedSeconds / 60
        let secs = elapsedSeconds % 60
        return String(format: "%02d:%02d", mins, secs)
    }

    private var percentText: String {
        "\(Int((min(1.0, max(0.0, progress)) * 100.0).rounded()))%"
    }

    private var memoryColor: Color {
        if memoryRatio >= 0.86 { return Color(red: 1.0, green: 0.42, blue: 0.38) }
        if memoryRatio >= 0.72 { return Color(red: 1.0, green: 0.78, blue: 0.34) }
        return Color(red: 0.65, green: 0.94, blue: 0.68)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                ProgressView()
                    .progressViewStyle(.circular)
                    .tint(Color(red: 1.0, green: 0.85, blue: 0.42))
                    .scaleEffect(0.82)

                Text(status)
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundColor(Color(red: 1.0, green: 0.96, blue: 0.86))
                    .lineLimit(1)
                    .truncationMode(.tail)

                Spacer(minLength: 4)

                Text(percentText)
                    .font(.system(size: 11.5, weight: .heavy, design: .monospaced))
                    .monospacedDigit()
                    .foregroundColor(Color(red: 1.0, green: 0.92, blue: 0.52))
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2.5)
                    .background(
                        RoundedRectangle(cornerRadius: 6)
                            .fill(Color(red: 0.35, green: 0.22, blue: 0.08).opacity(0.85))
                    )

                if !memoryText.isEmpty {
                    Text(memoryText)
                        .font(.system(size: 11, weight: .bold, design: .monospaced))
                        .monospacedDigit()
                        .foregroundColor(memoryColor)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2.5)
                        .background(
                            RoundedRectangle(cornerRadius: 6)
                                .fill(Color.black.opacity(0.35))
                        )
                }

                Text(elapsedText)
                    .font(.system(size: 11.5, weight: .bold, design: .monospaced))
                    .monospacedDigit()
                    .foregroundColor(Color(red: 1.0, green: 0.85, blue: 0.42))
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2.5)
                    .background(
                        RoundedRectangle(cornerRadius: 6)
                            .fill(Color.black.opacity(0.35))
                    )
            }

            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule()
                        .fill(Color.black.opacity(0.42))
                    Capsule()
                        .fill(
                            LinearGradient(
                                colors: [
                                    Color(red: 0.95, green: 0.72, blue: 0.24),
                                    Color(red: 0.46, green: 0.86, blue: 0.45),
                                ],
                                startPoint: .leading,
                                endPoint: .trailing
                            )
                        )
                        .frame(width: max(8, geo.size.width * CGFloat(min(1.0, max(0.02, progress)))))
                        .animation(.linear(duration: 0.12), value: progress)
                }
            }
            .frame(height: 6)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 9)
        .frame(maxWidth: 560)
        .background(
            RoundedRectangle(cornerRadius: 14)
                .fill(Color(red: 0.16, green: 0.10, blue: 0.05).opacity(0.92))
                .overlay(
                    RoundedRectangle(cornerRadius: 14)
                        .stroke(Color(red: 0.90, green: 0.70, blue: 0.30).opacity(0.84), lineWidth: 1.2)
                )
                .shadow(color: .black.opacity(0.50), radius: 8, x: 0, y: 3)
        )
    }
}

/// Smooth virtual WASD thumbstick
private struct SVVirtualJoystick: View {
    let diameter: CGFloat
    @State private var knobOffset: CGSize = .zero

    var body: some View {
        let radius = diameter * 0.5
        let maxTravel = radius * 0.62

        ZStack {
            Circle()
                .fill(Color.black.opacity(0.32))
                .frame(width: diameter, height: diameter)
                .overlay(Circle().stroke(Color(red: 0.92, green: 0.75, blue: 0.40).opacity(0.6), lineWidth: 1.5))

            Circle()
                .fill(Color(red: 0.95, green: 0.80, blue: 0.48).opacity(0.75))
                .frame(width: diameter * 0.38, height: diameter * 0.38)
                .offset(knobOffset)
        }
        .contentShape(Circle())
        .gesture(
            DragGesture(minimumDistance: 0)
                .onChanged { value in
                    let dx = value.location.x - radius
                    let dy = value.location.y - radius
                    let dist = hypot(dx, dy)
                    let clamped = min(dist, maxTravel)
                    let angle = atan2(dy, dx)
                    let ox = cos(angle) * clamped
                    let oy = sin(angle) * clamped
                    knobOffset = CGSize(width: ox, height: oy)
                    sv_input_set_joystick(Float(ox / maxTravel), Float(oy / maxTravel))
                }
                .onEnded { _ in
                    knobOffset = .zero
                    sv_input_set_joystick(0, 0)
                }
        )
    }
}

/// Right-hand Stardew Valley action buttons (Tool, Interact, Inventory, Menu, Map, Journal)
private struct SVActionCluster: View {
    let scale: CGFloat

    var body: some View {
        VStack(alignment: .trailing, spacing: 10 * scale) {
            HStack(spacing: 8 * scale) {
                SVKeyHoldButton(label: "地图", scancode: 16, keycode: 109, size: 40 * scale, accent: .blue)      // M
                SVKeyHoldButton(label: "日志", scancode: 9, keycode: 102, size: 40 * scale, accent: .orange)     // F
                SVKeyHoldButton(label: "背包", scancode: 8, keycode: 101, size: 40 * scale, accent: .purple)     // E
                SVKeyHoldButton(label: "Esc", scancode: 41, keycode: 27, size: 40 * scale, accent: .red)         // ESC
            }
            HStack(spacing: 12 * scale) {
                // Interact / Place / Right-click (X key + right mouse fallback)
                SVKeyHoldButton(label: "交互", scancode: 27, keycode: 120, size: 58 * scale, accent: .green)     // X
                // Use Tool / Swing Weapon (C key)
                SVKeyHoldButton(label: "工具", scancode: 6, keycode: 99, size: 64 * scale, accent: .yellow)      // C
            }
        }
    }
}

/// Bottom-left PC Mod Hotkey Bar (F1 / F2 / Tab / P / R / K + Zoom + Keyboard)
private struct SVModHotkeyStrip: View {
    var body: some View {
        HStack(spacing: 6) {
            SVMiniKeyButton(label: "F1", scancode: 58, keycode: 1073741882)
            SVMiniKeyButton(label: "F2", scancode: 59, keycode: 1073741883)
            SVMiniKeyButton(label: "Tab", scancode: 43, keycode: 9)
            SVMiniKeyButton(label: "P", scancode: 19, keycode: 112)
            SVMiniKeyButton(label: "K", scancode: 14, keycode: 107)

            Button {
                sv_input_add_zoom_delta(-0.15)
            } label: {
                Text("−")
                    .font(.system(size: 13, weight: .bold))
                    .frame(width: 28, height: 28)
                    .background(RoundedRectangle(cornerRadius: 7).fill(Color.black.opacity(0.55)))
                    .foregroundColor(.white)
            }
            Button {
                sv_input_add_zoom_delta(0.15)
            } label: {
                Text("+")
                    .font(.system(size: 13, weight: .bold))
                    .frame(width: 28, height: 28)
                    .background(RoundedRectangle(cornerRadius: 7).fill(Color.black.opacity(0.55)))
                    .foregroundColor(.white)
            }
            Button {
                SVOverlayHost.shared.promptTextInput(title: "发送键盘文本", initialText: "")
            } label: {
                Image(systemName: "keyboard")
                    .font(.system(size: 12, weight: .semibold))
                    .frame(width: 30, height: 28)
                    .background(RoundedRectangle(cornerRadius: 7).fill(Color.black.opacity(0.55)))
                    .foregroundColor(.white)
            }
        }
    }
}

private struct SVKeyHoldButton: View {
    let label: String
    let scancode: Int32
    let keycode: Int32
    let size: CGFloat
    let accent: Color
    @State private var isPressed = false

    var body: some View {
        ZStack {
            Circle()
                .fill(isPressed ? accent.opacity(0.82) : Color(red: 0.16, green: 0.12, blue: 0.08).opacity(0.74))
                .frame(width: size, height: size)
                .overlay(Circle().stroke(accent.opacity(0.85), lineWidth: 1.8))
            Text(label)
                .font(.system(size: max(11, size * 0.24), weight: .bold))
                .foregroundColor(.white)
        }
        .scaleEffect(isPressed ? 0.92 : 1.0)
        .gesture(
            DragGesture(minimumDistance: 0)
                .onChanged { _ in
                    if !isPressed {
                        isPressed = true
                        sv_input_push_key(scancode, keycode, 1)
                    }
                }
                .onEnded { _ in
                    if isPressed {
                        isPressed = false
                        sv_input_push_key(scancode, keycode, 0)
                    }
                }
        )
    }
}

private struct SVMiniKeyButton: View {
    let label: String
    let scancode: Int32
    let keycode: Int32
    @State private var isPressed = false

    var body: some View {
        Text(label)
            .font(.system(size: 11, weight: .bold, design: .monospaced))
            .foregroundColor(.white)
            .padding(.horizontal, 8)
            .frame(height: 28)
            .background(
                RoundedRectangle(cornerRadius: 7)
                    .fill(isPressed ? Color.orange.opacity(0.85) : Color.black.opacity(0.55))
                    .overlay(RoundedRectangle(cornerRadius: 7).stroke(Color.white.opacity(0.28), lineWidth: 1))
            )
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { _ in
                        if !isPressed {
                            isPressed = true
                            sv_input_push_key(scancode, keycode, 1)
                        }
                    }
                    .onEnded { _ in
                        if isPressed {
                            isPressed = false
                            sv_input_push_key(scancode, keycode, 0)
                        }
                    }
            )
    }
}
