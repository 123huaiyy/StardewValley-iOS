import SwiftUI
import UIKit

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

// ---- Root Overlay (Live Minimalist Stardew Gamepad + Live Layout Editor) ---

struct SVRootOverlayView: View {
    @ObservedObject var state: SVOverlayState
    @ObservedObject var layoutStore: SVTouchLayoutStore = .shared
    @State private var gearOffsetY: CGFloat = 0

    private var visibleControls: [SVVirtualControlItem] {
        guard !state.isHudHidden && !state.controllerConnected else { return [] }
        if state.controlMode == 2 {
            // Tap-to-move mode hides movement controls while keeping user's utility/action buttons available
            return layoutStore.controls.filter { !$0.isMovementControl }
        }
        return layoutStore.controls
    }

    var body: some View {
        GeometryReader { geo in
            ZStack {
                if state.isEditingLayout {
                    SVLayoutEditorOverlayView(
                        state: state,
                        layoutStore: layoutStore,
                        canvasSize: geo.size
                    )
                } else {
                    // Live customizable Stardew Valley minimalist virtual gamepad controls
                    ForEach(visibleControls) { item in
                        let px = CGFloat(item.normX) * geo.size.width
                        let py = CGFloat(item.normY) * geo.size.height
                        SVLiveControlNode(
                            item: item,
                            theme: layoutStore.theme,
                            globalScale: CGFloat(state.hudScale),
                            layoutStore: layoutStore
                        )
                        .opacity(max(0.15, min(1.0, state.hudOpacity * item.opacityScale)))
                        .svHudHitRegion("ctrl_\(item.id)")
                        .position(x: px, y: py)
                    }

                    // Right-edge floating Stardew wood utility bar (Single-item menu toggle / Hide / Gear / FPS·RAM)
                    HStack {
                        Spacer()
                        VStack(spacing: 8) {
                            if state.isGameMenuActive {
                                Button {
                                    SVTouchLayoutStore.shared.fireLightHaptic()
                                    state.isMenuRightTapMode.toggle()
                                    if state.isMenuRightTapMode {
                                        state.showToast("单拿已开启：点物品每次拿1个，点空位/按钮正常操作", duration: 2.2)
                                    }
                                } label: {
                                    HStack(spacing: 4) {
                                        Image(systemName: state.isMenuRightTapMode ? "1.circle.fill" : "hand.tap")
                                            .font(.system(size: 11, weight: .bold))
                                        Text(state.isMenuRightTapMode ? "单拿:开" : "单拿:关")
                                            .font(.system(size: 11, weight: .bold))
                                    }
                                    .foregroundColor(
                                        state.isMenuRightTapMode
                                            ? Color(red: 0.96, green: 1.0, blue: 0.88)
                                            : Color(red: 1.0, green: 0.94, blue: 0.80)
                                    )
                                    .padding(.horizontal, 9)
                                    .padding(.vertical, 5)
                                    .background(
                                        Capsule()
                                            .fill(
                                                state.isMenuRightTapMode
                                                    ? Color(red: 0.14, green: 0.48, blue: 0.22).opacity(0.94)
                                                    : Color(red: 0.25, green: 0.16, blue: 0.08).opacity(0.86)
                                            )
                                            .overlay(
                                                Capsule().stroke(
                                                    state.isMenuRightTapMode
                                                        ? Color(red: 0.45, green: 0.95, blue: 0.55)
                                                        : Color(red: 0.85, green: 0.65, blue: 0.30).opacity(0.75),
                                                    lineWidth: state.isMenuRightTapMode ? 1.5 : 1.0
                                                )
                                            )
                                    )
                                }
                                .transition(.opacity.combined(with: .scale(scale: 0.92)))
                            }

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

                            SVTelemetryPillView(isHudHidden: state.isHudHidden) {
                                state.requestMemoryPurge()
                            }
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
                            .foregroundColor(Color(red: 1.0, green: 0.96, blue: 0.86))
                            .padding(.horizontal, 14)
                            .padding(.vertical, 8)
                            .background(
                                Capsule()
                                    .fill(Color(red: 0.20, green: 0.12, blue: 0.06).opacity(0.92))
                                    .overlay(Capsule().stroke(Color(red: 0.92, green: 0.74, blue: 0.36).opacity(0.8), lineWidth: 1))
                            )
                            .padding(.top, state.loadingStatus.isEmpty ? (state.isEditingLayout ? 60 : 14) : 74)
                        Spacer()
                    }
                    .transition(.opacity)
                    .allowsHitTesting(false)
                }
            }
            .frame(width: geo.size.width, height: geo.size.height)
        }
        .ignoresSafeArea()
        .onPreferenceChange(SVHudHitRectsKey.self) { rects in
            SVOverlayHost.shared.updateHudHitRects(rects)
        }
    }
}

// ---- Isolated Live FPS & RAM Pill (avoids rebuilding SVRootOverlayView every 3s) ---

private struct SVTelemetryPillView: View {
    @ObservedObject var telemetry: SVTelemetryState = .shared
    let isHudHidden: Bool
    let onTap: () -> Void

    var body: some View {
        let hot = telemetry.thermalState >= 2
        let memColor: Color = (telemetry.liveMemoryRatio >= 0.85 || telemetry.thermalState >= 3)
            ? Color(red: 1.0, green: 0.42, blue: 0.38)
            : ((telemetry.liveMemoryRatio >= 0.72 || hot)
                ? Color(red: 1.0, green: 0.80, blue: 0.36)
                : Color(red: 0.65, green: 0.94, blue: 0.68))
        let pillText: String = {
            let ram = telemetry.liveMemoryShortText.isEmpty ? "释放" : telemetry.liveMemoryShortText
            if telemetry.liveFps > 0 {
                return "\(telemetry.liveFps)f·\(ram)"
            }
            return ram
        }()
        Button(action: onTap) {
            HStack(spacing: 3) {
                Image(systemName: hot ? "flame.fill" : (telemetry.isJitEnabled ? "bolt.fill" : "sparkles"))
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
                    .fill(Color(red: 0.20, green: 0.12, blue: 0.06).opacity(isHudHidden ? 0.50 : 0.84))
                    .overlay(Capsule().stroke(memColor.opacity(0.75), lineWidth: 1))
            )
        }
        .opacity(isHudHidden ? 0.48 : 0.92)
    }
}

// ---- Live Control Node Dispatcher ------------------------------------------

private struct SVLiveControlNode: View {
    let item: SVVirtualControlItem
    let theme: SVHudTheme
    let globalScale: CGFloat
    let layoutStore: SVTouchLayoutStore

    var body: some View {
        let effScale = globalScale * CGFloat(item.sizeScale)
        switch item.kind {
        case .joystick:
            SVStardewJoystickView(diameter: item.kind.baseSize.width * effScale, theme: theme, isInteractive: true)
        case .dpad:
            SVStardewDPadView(size: item.kind.baseSize.width * effScale, theme: theme, isInteractive: true)
        case .faceButton, .shoulderButton, .miniButton:
            SVStardewButtonView(item: item, theme: theme, scale: effScale, isInteractive: true, layoutStore: layoutStore)
        }
    }
}

// ---- Direct UIKit Multi-Touch Pad (Immune to SwiftUI DragGesture Stuck-Touch Bug) ---

/// Direct UIKit touch receiver (`touchesBegan/Moved/Ended/Cancelled`) pinned to one `UITouch`.
/// Unlike SwiftUI `DragGesture`:
/// 1. ALWAYS fires `onTouchEnd` on `touchesCancelled` (Home Bar edge swipe, notifications, modals) -> NEVER sticks!
/// 2. Tracks one specific `UITouch` by identity -> 100% simultaneous multi-touch across Joystick + ABXY + World!
/// 3. Auto-evicts stale touches if a previous touch ended outside UIKit delivery -> NEVER locks out!
final class SVDirectTouchUIView: UIView {
    private static let registry = NSHashTable<SVDirectTouchUIView>.weakObjects()

    var onTouchUpdate: ((CGPoint, CGSize) -> Void)?
    var onTouchEnd: (() -> Void)?
    var circularHitArea: Bool = false
    private weak var activeTouch: UITouch?
    private var isTracking = false

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = .clear
        isMultipleTouchEnabled = true
        isExclusiveTouch = false
        SVDirectTouchUIView.registry.add(self)
    }

    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    override func point(inside point: CGPoint, with event: UIEvent?) -> Bool {
        guard super.point(inside: point, with: event) else { return false }
        if !circularHitArea { return true }
        let rx = bounds.width * 0.5
        let ry = bounds.height * 0.5
        guard rx > 0 && ry > 0 else { return true }
        let dx = (point.x - rx) / rx
        let dy = (point.y - ry) / ry
        return (dx * dx + dy * dy) <= 1.04
    }

    static func resetAll() {
        let doReset = {
            for view in registry.allObjects {
                view.forceRelease()
            }
        }
        if Thread.isMainThread {
            doReset()
        } else {
            DispatchQueue.main.async(execute: doReset)
        }
    }

    func forceRelease() {
        if activeTouch != nil || isTracking {
            activeTouch = nil
            isTracking = false
            onTouchEnd?()
        }
    }

    override var isHidden: Bool {
        didSet {
            if isHidden { forceRelease() }
        }
    }

    override func didMoveToWindow() {
        super.didMoveToWindow()
        if window == nil {
            forceRelease()
        }
    }

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        if let prev = activeTouch {
            let stillLive = (prev.phase != .ended && prev.phase != .cancelled)
                && (event?.allTouches?.contains(prev) ?? false)
            if !stillLive {
                forceRelease()
            }
        }
        guard activeTouch == nil, let t = touches.first else { return }
        activeTouch = t
        isTracking = true
        onTouchUpdate?(t.location(in: self), bounds.size)
    }

    override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) {
        guard let t = activeTouch, touches.contains(t) else { return }
        onTouchUpdate?(t.location(in: self), bounds.size)
    }

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) {
        guard let t = activeTouch, touches.contains(t) else { return }
        forceRelease()
    }

    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) {
        guard let t = activeTouch, touches.contains(t) else { return }
        forceRelease()
    }
}

private struct SVDirectTouchPad: UIViewRepresentable {
    var circular: Bool = false
    let onUpdate: (CGPoint, CGSize) -> Void
    let onEnd: () -> Void

    func makeUIView(context: Context) -> SVDirectTouchUIView {
        let v = SVDirectTouchUIView(frame: .zero)
        v.circularHitArea = circular
        v.onTouchUpdate = onUpdate
        v.onTouchEnd = onEnd
        return v
    }

    func updateUIView(_ uiView: SVDirectTouchUIView, context: Context) {
        uiView.circularHitArea = circular
        uiView.onTouchUpdate = onUpdate
        uiView.onTouchEnd = onEnd
    }
}

// ---- Minimalist Stardew Valley Styled Controls -----------------------------

/// Minimalist Stardew wood-compass analog stick (maps smoothly to WASD via direct UIKit touch)
private struct SVStardewJoystickView: View {
    let diameter: CGFloat
    let theme: SVHudTheme
    let isInteractive: Bool
    @State private var knobOffset: CGSize = .zero
    @State private var isActive = false

    var body: some View {
        let radius = diameter * 0.5
        let knobDia = diameter * 0.40

        ZStack {
            // Subtle outer wooden track ring
            Circle()
                .fill(theme.joystickTrackFill)
                .frame(width: diameter, height: diameter)
                .overlay(
                    Circle()
                        .stroke(theme.outerBorder, lineWidth: 2.0)
                )
                .overlay(
                    Circle()
                        .inset(by: 2.0)
                        .stroke(theme.innerRim, lineWidth: 1.0)
                )

            // Minimalist 4-way compass ticks
            ForEach(0..<4, id: \.self) { idx in
                Capsule()
                    .fill(theme.innerRim.opacity(0.75))
                    .frame(width: 2.2, height: max(4, diameter * 0.065))
                    .offset(y: -(radius - max(7, diameter * 0.085)))
                    .rotationEffect(.degrees(Double(idx) * 90))
            }

            // Minimalist wood-gold thumb cap
            Circle()
                .fill(
                    LinearGradient(
                        colors: [theme.joystickKnobTop, theme.joystickKnobBottom],
                        startPoint: .topLeading,
                        endPoint: .bottomTrailing
                    )
                )
                .frame(width: knobDia, height: knobDia)
                .overlay(
                    Circle()
                        .stroke(theme.outerBorder, lineWidth: 1.6)
                )
                .overlay(
                    Circle()
                        .inset(by: 3)
                        .stroke(theme.innerRim.opacity(isActive ? 0.95 : 0.65), lineWidth: 1.0)
                )
                .shadow(color: .black.opacity(0.32), radius: 3, x: 0, y: 1.5)
                .scaleEffect(isActive ? 1.06 : 1.0)
                .offset(knobOffset)
        }
        .frame(width: diameter, height: diameter)
        .allowsHitTesting(false)
        .overlay {
            if isInteractive {
                SVDirectTouchPad(
                    circular: true,
                    onUpdate: { loc, size in
                        let cx = size.width > 0 ? size.width * 0.5 : radius
                        let cy = size.height > 0 ? size.height * 0.5 : radius
                        let travel = max(1, min(cx, cy) * 0.58)
                        isActive = true
                        let dx = loc.x - cx
                        let dy = loc.y - cy
                        let dist = hypot(dx, dy)
                        let clamped = min(dist, travel)
                        let angle = atan2(dy, dx)
                        let ox = cos(angle) * clamped
                        let oy = sin(angle) * clamped
                        knobOffset = CGSize(width: ox, height: oy)
                        sv_input_set_joystick(Float(ox / travel), Float(oy / travel))
                    },
                    onEnd: {
                        withAnimation(.spring(response: 0.14, dampingFraction: 0.74)) {
                            knobOffset = .zero
                            isActive = false
                        }
                        sv_input_set_joystick(0, 0)
                    }
                )
            }
        }
        .onDisappear {
            if isInteractive {
                knobOffset = .zero
                isActive = false
                sv_input_set_joystick(0, 0)
            }
        }
    }
}

/// Unified wooden cross silhouette for Stardew D-Pad
private struct SVWoodCrossShape: Shape {
    var armRatio: CGFloat = 0.35
    var corner: CGFloat = 7

    func path(in rect: CGRect) -> Path {
        let w = rect.width
        let h = rect.height
        let armW = w * armRatio
        let armH = h * armRatio
        let x0 = (w - armW) * 0.5
        let y0 = (h - armH) * 0.5
        let c = min(corner, armW * 0.32)

        var p = Path()
        // Horizontal bar
        p.addRoundedRect(in: CGRect(x: 0, y: y0, width: w, height: armH), cornerSize: CGSize(width: c, height: c))
        // Vertical bar
        p.addRoundedRect(in: CGRect(x: x0, y: 0, width: armW, height: h), cornerSize: CGSize(width: c, height: c))
        return p
    }
}

/// Smooth 8-way slide Stardew wooden D-Pad (maps cleanly to W/A/S/D)
private struct SVStardewDPadView: View {
    let size: CGFloat
    let theme: SVHudTheme
    let isInteractive: Bool

    @State private var upHeld = false
    @State private var downHeld = false
    @State private var leftHeld = false
    @State private var rightHeld = false

    private func applyDirections(u: Bool, d: Bool, l: Bool, r: Bool) {
        if u != upHeld { upHeld = u; sv_input_push_key(26, 119, u ? 1 : 0) }
        if d != downHeld { downHeld = d; sv_input_push_key(22, 115, d ? 1 : 0) }
        if l != leftHeld { leftHeld = l; sv_input_push_key(4, 97, l ? 1 : 0) }
        if r != rightHeld { rightHeld = r; sv_input_push_key(7, 100, r ? 1 : 0) }
    }

    var body: some View {
        let center = size * 0.5
        let arm = size * 0.34
        let chevronOffset = size * 0.33
        let chevronSize = max(9, size * 0.115)

        ZStack {
            SVWoodCrossShape(armRatio: 0.35, corner: max(5, size * 0.065))
                .fill(
                    LinearGradient(
                        colors: [theme.fillTop, theme.fillBottom],
                        startPoint: .topLeading,
                        endPoint: .bottomTrailing
                    )
                )
                .overlay(
                    SVWoodCrossShape(armRatio: 0.35, corner: max(5, size * 0.065))
                        .stroke(theme.outerBorder, lineWidth: 1.8)
                )
                .shadow(color: .black.opacity(0.32), radius: 3, x: 0, y: 1.5)

            // Center subtle wooden pivot dot
            Circle()
                .fill(theme.outerBorder.opacity(0.45))
                .frame(width: arm * 0.36, height: arm * 0.36)
                .overlay(Circle().stroke(theme.innerRim.opacity(0.5), lineWidth: 0.8))

            // Cardinal minimalist directional indicators
            Image(systemName: "arrowtriangle.up.fill")
                .font(.system(size: chevronSize))
                .foregroundColor(upHeld ? SVButtonAccent.gold.tintColor : theme.primaryText.opacity(0.75))
                .offset(y: -chevronOffset)

            Image(systemName: "arrowtriangle.down.fill")
                .font(.system(size: chevronSize))
                .foregroundColor(downHeld ? SVButtonAccent.gold.tintColor : theme.primaryText.opacity(0.75))
                .offset(y: chevronOffset)

            Image(systemName: "arrowtriangle.left.fill")
                .font(.system(size: chevronSize))
                .foregroundColor(leftHeld ? SVButtonAccent.gold.tintColor : theme.primaryText.opacity(0.75))
                .offset(x: -chevronOffset)

            Image(systemName: "arrowtriangle.right.fill")
                .font(.system(size: chevronSize))
                .foregroundColor(rightHeld ? SVButtonAccent.gold.tintColor : theme.primaryText.opacity(0.75))
                .offset(x: chevronOffset)
        }
        .frame(width: size, height: size)
        .allowsHitTesting(false)
        .overlay {
            if isInteractive {
                SVDirectTouchPad(
                    onUpdate: { loc, boundsSize in
                        let cx = boundsSize.width > 0 ? boundsSize.width * 0.5 : center
                        let cy = boundsSize.height > 0 ? boundsSize.height * 0.5 : center
                        let dx = loc.x - cx
                        let dy = loc.y - cy
                        let dead = min(cx, cy) * 0.20
                        let u = dy < -dead && abs(dy) > abs(dx) * 0.42
                        let d = dy > dead && abs(dy) > abs(dx) * 0.42
                        let l = dx < -dead && abs(dx) > abs(dy) * 0.42
                        let r = dx > dead && abs(dx) > abs(dy) * 0.42
                        applyDirections(u: u, d: d, l: l, r: r)
                    },
                    onEnd: {
                        applyDirections(u: false, d: false, l: false, r: false)
                    }
                )
            }
        }
        .onDisappear {
            if isInteractive {
                applyDirections(u: false, d: false, l: false, r: false)
            }
        }
    }
}

/// Minimalist Stardew Valley wood-styled Face / Shoulder / Mini button
private struct SVStardewButtonView: View {
    let item: SVVirtualControlItem
    let theme: SVHudTheme
    let scale: CGFloat
    let isInteractive: Bool
    let layoutStore: SVTouchLayoutStore
    @State private var isPressed = false

    private var accentColor: Color {
        item.accent.tintColor
    }

    var body: some View {
        let base = item.kind.baseSize
        let w = base.width * scale
        let h = base.height * scale

        buttonContent(w: w, h: h)
            .scaleEffect(isPressed ? 0.91 : 1.0)
            .animation(.easeOut(duration: 0.08), value: isPressed)
            .allowsHitTesting(false)
            .overlay {
                if isInteractive {
                    SVDirectTouchPad(
                        circular: item.kind == .faceButton,
                        onUpdate: { _, _ in
                            if !isPressed {
                                isPressed = true
                                layoutStore.fireLightHaptic()
                                item.action.trigger(pressed: true)
                            }
                        },
                        onEnd: {
                            if isPressed {
                                isPressed = false
                                item.action.trigger(pressed: false)
                            }
                        }
                    )
                }
            }
            .onDisappear {
                if isInteractive && isPressed {
                    isPressed = false
                    item.action.trigger(pressed: false)
                }
            }
    }

    @ViewBuilder
    private func buttonContent(w: CGFloat, h: CGFloat) -> some View {
        switch item.kind {
        case .faceButton:
            faceButtonView(w: w, h: h)
        case .shoulderButton:
            shoulderButtonView(w: w, h: h)
        case .miniButton, .joystick, .dpad:
            miniButtonView(w: w, h: h)
        }
    }

    private func faceButtonView(w: CGFloat, h: CGFloat) -> some View {
        let rimColor = (item.accent == .wood ? theme.innerRim : accentColor.opacity(theme == .parchmentLight ? 0.72 : 0.68))
        let fillGrad = isPressed
            ? LinearGradient(colors: [theme.pressedFill, theme.pressedFill], startPoint: .top, endPoint: .bottom)
            : LinearGradient(colors: [theme.fillTop, theme.fillBottom], startPoint: .topLeading, endPoint: .bottomTrailing)
        return ZStack {
            Circle()
                .fill(fillGrad)
                .overlay(Circle().stroke(theme.outerBorder, lineWidth: 2.0))
                .overlay(Circle().inset(by: 2.2).stroke(rimColor, lineWidth: 1.35))
                .shadow(color: .black.opacity(0.30), radius: 3, x: 0, y: 1.5)

            VStack(spacing: 0) {
                if let sym = item.symbolName, !sym.isEmpty {
                    Image(systemName: sym)
                        .font(.system(size: max(13, h * 0.34), weight: .bold))
                        .foregroundColor(theme.primaryText)
                } else {
                    Text(item.label)
                        .font(.system(size: max(13, h * (item.sublabel.isEmpty ? 0.34 : 0.31)), weight: .heavy, design: .rounded))
                        .foregroundColor(item.accent == .wood || theme == .parchmentLight ? theme.primaryText : accentColor.opacity(0.96))
                        .lineLimit(1)
                        .minimumScaleFactor(0.65)
                }
                if !item.sublabel.isEmpty {
                    Text(item.sublabel)
                        .font(.system(size: max(8.5, h * 0.165), weight: .semibold))
                        .foregroundColor(theme.secondaryText)
                        .lineLimit(1)
                }
            }
            .padding(.horizontal, 4)
        }
        .frame(width: w, height: h)
        .contentShape(Circle())
    }

    private func shoulderButtonView(w: CGFloat, h: CGFloat) -> some View {
        let corner = max(7, h * 0.32)
        let rimColor = (item.accent == .wood ? theme.innerRim : accentColor.opacity(0.62))
        let fillGrad = isPressed
            ? LinearGradient(colors: [theme.pressedFill, theme.pressedFill], startPoint: .top, endPoint: .bottom)
            : LinearGradient(colors: [theme.fillTop, theme.fillBottom], startPoint: .top, endPoint: .bottom)
        return ZStack {
            RoundedRectangle(cornerRadius: corner, style: .continuous)
                .fill(fillGrad)
                .overlay(
                    RoundedRectangle(cornerRadius: corner, style: .continuous)
                        .stroke(theme.outerBorder, lineWidth: 1.8)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: max(5, corner - 1.8), style: .continuous)
                        .inset(by: 1.8)
                        .stroke(rimColor, lineWidth: 1.0)
                )
                .shadow(color: .black.opacity(0.28), radius: 2.5, x: 0, y: 1.2)

            HStack(spacing: 4) {
                if let sym = item.symbolName, !sym.isEmpty {
                    Image(systemName: sym)
                        .font(.system(size: max(11, h * 0.38), weight: .bold))
                        .foregroundColor(theme.primaryText)
                }
                Text(item.label)
                    .font(.system(size: max(11, h * 0.38), weight: .heavy, design: .rounded))
                    .foregroundColor(theme.primaryText)
                    .lineLimit(1)
                if !item.sublabel.isEmpty {
                    Text(item.sublabel)
                        .font(.system(size: max(9, h * 0.28), weight: .medium))
                        .foregroundColor(theme.secondaryText)
                        .lineLimit(1)
                }
            }
            .padding(.horizontal, 8)
        }
        .frame(minWidth: w, minHeight: h, maxHeight: h)
        .fixedSize(horizontal: true, vertical: false)
        .contentShape(RoundedRectangle(cornerRadius: corner, style: .continuous))
    }

    private func miniButtonView(w: CGFloat, h: CGFloat) -> some View {
        let corner = max(6, h * 0.28)
        let rimColor = (item.accent == .wood ? theme.innerRim : accentColor.opacity(0.58))
        let fillGrad = isPressed
            ? LinearGradient(colors: [theme.pressedFill, theme.pressedFill], startPoint: .top, endPoint: .bottom)
            : LinearGradient(colors: [theme.fillTop, theme.fillBottom], startPoint: .top, endPoint: .bottom)
        return ZStack {
            RoundedRectangle(cornerRadius: corner, style: .continuous)
                .fill(fillGrad)
                .overlay(
                    RoundedRectangle(cornerRadius: corner, style: .continuous)
                        .stroke(theme.outerBorder, lineWidth: 1.5)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: max(4, corner - 1.5), style: .continuous)
                        .inset(by: 1.5)
                        .stroke(rimColor, lineWidth: 0.9)
                )
                .shadow(color: .black.opacity(0.26), radius: 2, x: 0, y: 1)

            if let sym = item.symbolName, !sym.isEmpty {
                Image(systemName: sym)
                    .font(.system(size: max(11, h * 0.42), weight: .bold))
                    .foregroundColor(theme.primaryText)
                    .padding(.horizontal, 8)
            } else {
                Text(item.label)
                    .font(.system(size: max(10.5, h * 0.38), weight: .bold, design: .rounded))
                    .foregroundColor(theme.primaryText)
                    .lineLimit(1)
                    .padding(.horizontal, 8)
            }
        }
        .frame(minWidth: w, minHeight: h, maxHeight: h)
        .fixedSize(horizontal: true, vertical: false)
        .contentShape(RoundedRectangle(cornerRadius: corner, style: .continuous))
    }
}

// ---- Live On-Screen Visual Custom Layout Editor ----------------------------

private enum SVEditorDropdown {
    case none
    case theme
    case preset
}

private struct SVLayoutEditorOverlayView: View {
    @ObservedObject var state: SVOverlayState
    @ObservedObject var layoutStore: SVTouchLayoutStore
    let canvasSize: CGSize

    @State private var selectedId: String? = nil
    @State private var activeDropdown: SVEditorDropdown = .none

    private var selectedControl: SVVirtualControlItem? {
        guard let id = selectedId else { return nil }
        return layoutStore.controls.first(where: { $0.id == id })
    }

    var body: some View {
        ZStack {
            // Subtle dim backdrop (tap empty area to deselect / close dropdown)
            Color.black.opacity(0.24)
                .contentShape(Rectangle())
                .onTapGesture {
                    activeDropdown = .none
                    selectedId = nil
                }

            // Optional crisp alignment grid
            if layoutStore.snapToGrid {
                Canvas { ctx, size in
                    let stepX = size.width * 0.05
                    let stepY = size.height * 0.05
                    var path = Path()
                    var x: CGFloat = stepX
                    while x < size.width {
                        path.move(to: CGPoint(x: x, y: 0))
                        path.addLine(to: CGPoint(x: x, y: size.height))
                        x += stepX
                    }
                    var y: CGFloat = stepY
                    while y < size.height {
                        path.move(to: CGPoint(x: 0, y: y))
                        path.addLine(to: CGPoint(x: size.width, y: y))
                        y += stepY
                    }
                    ctx.stroke(path, with: .color(Color(red: 1.0, green: 0.88, blue: 0.56).opacity(0.16)), lineWidth: 0.6)
                }
                .allowsHitTesting(false)
            }

            // Draggable, selectable, deletable virtual controls (fixed named canvas coordinate space!)
            ForEach(layoutStore.controls) { item in
                SVEditableControlNode(
                    item: item,
                    isSelected: selectedId == item.id,
                    theme: layoutStore.theme,
                    globalScale: CGFloat(state.hudScale),
                    globalOpacity: state.hudOpacity,
                    canvasSize: canvasSize,
                    snapToGrid: layoutStore.snapToGrid,
                    layoutStore: layoutStore,
                    onSelect: {
                        activeDropdown = .none
                        selectedId = item.id
                    },
                    onDelete: {
                        layoutStore.deleteControl(id: item.id)
                        if selectedId == item.id { selectedId = nil }
                    }
                )
            }

            // Top Stardew wood floating editor bar + pure SwiftUI dropdown panels + auto-flipping inspector bar
            VStack(spacing: 8) {
                editorTopBar
                    .padding(.top, 10)
                    .padding(.horizontal, 14)

                if activeDropdown == .theme {
                    themeDropdownCard
                        .padding(.horizontal, 14)
                } else if activeDropdown == .preset {
                    presetDropdownCard
                        .padding(.horizontal, 14)
                } else if let sel = selectedControl, sel.normY > 0.62 {
                    inspectorBar(for: sel)
                        .padding(.horizontal, 14)
                }

                Spacer()

                if activeDropdown == .none {
                    if let sel = selectedControl, sel.normY <= 0.62 {
                        inspectorBar(for: sel)
                            .padding(.horizontal, 14)
                            .padding(.bottom, 10)
                    } else if selectedControl == nil {
                        Text("按住拖拽任意按键排版 · 点选按键调大小/改键/删除 · 点左上角「+ 添加」自由新增")
                            .font(.system(size: 11.5, weight: .semibold))
                            .foregroundColor(Color(red: 1.0, green: 0.95, blue: 0.84))
                            .padding(.horizontal, 14)
                            .padding(.vertical, 6)
                            .background(
                                Capsule()
                                    .fill(Color(red: 0.22, green: 0.13, blue: 0.06).opacity(0.88))
                                    .overlay(Capsule().stroke(Color(red: 0.92, green: 0.74, blue: 0.36).opacity(0.65), lineWidth: 1))
                            )
                            .padding(.bottom, 10)
                            .allowsHitTesting(false)
                    }
                }
            }
        }
        .frame(width: canvasSize.width, height: canvasSize.height)
        .coordinateSpace(name: "svEditorCanvas")
    }

    private var editorTopBar: some View {
        HStack(spacing: 7) {
            Button {
                activeDropdown = .none
                SVOverlayHost.shared.presentEditorSheet(
                    SVAddControlSheet(layoutStore: layoutStore) { added in
                        selectedId = added.id
                    }
                )
            } label: {
                Label("添加", systemImage: "plus.circle.fill")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(Color(red: 0.18, green: 0.10, blue: 0.03))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 6)
                    .background(Capsule().fill(Color(red: 0.96, green: 0.78, blue: 0.34)))
            }

            // Pure SwiftUI inline dropdown (never uses UIContextMenu / Menu inside overlay UIHostingController!)
            Button {
                withAnimation(.easeInOut(duration: 0.15)) {
                    activeDropdown = (activeDropdown == .theme) ? .none : .theme
                }
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: "paintpalette.fill")
                    Text(layoutStore.theme.displayName)
                    Image(systemName: activeDropdown == .theme ? "chevron.up" : "chevron.down")
                        .font(.system(size: 9, weight: .bold))
                }
                .font(.system(size: 12, weight: .semibold))
                .foregroundColor(activeDropdown == .theme ? Color(red: 0.20, green: 0.12, blue: 0.04) : Color(red: 1.0, green: 0.94, blue: 0.80))
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(
                    Capsule()
                        .fill(activeDropdown == .theme ? Color(red: 0.94, green: 0.78, blue: 0.42) : Color(red: 0.30, green: 0.18, blue: 0.09).opacity(0.9))
                        .overlay(Capsule().stroke(Color(red: 0.88, green: 0.69, blue: 0.34).opacity(0.6), lineWidth: 1))
                )
            }

            Button {
                withAnimation(.easeInOut(duration: 0.15)) {
                    activeDropdown = (activeDropdown == .preset) ? .none : .preset
                }
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: "square.grid.2x2")
                    Text("预设")
                    Image(systemName: activeDropdown == .preset ? "chevron.up" : "chevron.down")
                        .font(.system(size: 9, weight: .bold))
                }
                .font(.system(size: 12, weight: .semibold))
                .foregroundColor(activeDropdown == .preset ? Color(red: 0.20, green: 0.12, blue: 0.04) : Color(red: 1.0, green: 0.94, blue: 0.80))
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(
                    Capsule()
                        .fill(activeDropdown == .preset ? Color(red: 0.94, green: 0.78, blue: 0.42) : Color(red: 0.30, green: 0.18, blue: 0.09).opacity(0.9))
                        .overlay(Capsule().stroke(Color(red: 0.88, green: 0.69, blue: 0.34).opacity(0.6), lineWidth: 1))
                )
            }

            Button {
                activeDropdown = .none
                layoutStore.snapToGrid.toggle()
            } label: {
                Label("网格", systemImage: "grid")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundColor(layoutStore.snapToGrid ? Color(red: 0.20, green: 0.12, blue: 0.04) : Color(red: 1.0, green: 0.94, blue: 0.80))
                    .padding(.horizontal, 9)
                    .padding(.vertical, 6)
                    .background(
                        Capsule()
                            .fill(layoutStore.snapToGrid ? Color(red: 0.94, green: 0.78, blue: 0.42) : Color(red: 0.30, green: 0.18, blue: 0.09).opacity(0.9))
                            .overlay(Capsule().stroke(Color(red: 0.88, green: 0.69, blue: 0.34).opacity(0.6), lineWidth: 1))
                    )
            }

            Spacer(minLength: 4)

            Button {
                activeDropdown = .none
                layoutStore.persist()
                state.isEditingLayout = false
                sv_sdl_reset_touches()
                state.showToast("✅ 已保存自定义手柄排版", duration: 2.0)
            } label: {
                Label("完成", systemImage: "checkmark.circle.fill")
                    .font(.system(size: 12.5, weight: .bold))
                    .foregroundColor(.white)
                    .padding(.horizontal, 12)
                    .padding(.vertical, 6)
                    .background(Capsule().fill(Color(red: 0.25, green: 0.66, blue: 0.32)))
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(Color(red: 0.18, green: 0.11, blue: 0.05).opacity(0.94))
                .overlay(
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .stroke(Color(red: 0.90, green: 0.72, blue: 0.34).opacity(0.75), lineWidth: 1.2)
                )
                .shadow(color: .black.opacity(0.42), radius: 6, x: 0, y: 2)
        )
    }

    private var themeDropdownCard: some View {
        HStack(spacing: 8) {
            ForEach(SVHudTheme.allCases) { t in
                let isCurrent = layoutStore.theme == t
                Button {
                    layoutStore.theme = t
                    activeDropdown = .none
                    state.showToast("已切换风格：\(t.displayName)", duration: 1.5)
                } label: {
                    HStack(spacing: 6) {
                        Circle()
                            .fill(LinearGradient(colors: [t.fillTop, t.fillBottom], startPoint: .topLeading, endPoint: .bottomTrailing))
                            .frame(width: 18, height: 18)
                            .overlay(Circle().stroke(t.outerBorder, lineWidth: 1.5))
                        Text(t.displayName)
                            .font(.system(size: 12, weight: .bold))
                            .foregroundColor(isCurrent ? Color(red: 0.18, green: 0.10, blue: 0.03) : Color(red: 1.0, green: 0.95, blue: 0.84))
                        if isCurrent {
                            Image(systemName: "checkmark")
                                .font(.system(size: 10, weight: .heavy))
                                .foregroundColor(Color(red: 0.18, green: 0.10, blue: 0.03))
                        }
                    }
                    .padding(.horizontal, 11)
                    .padding(.vertical, 7)
                    .background(
                        RoundedRectangle(cornerRadius: 10, style: .continuous)
                            .fill(isCurrent ? Color(red: 0.95, green: 0.78, blue: 0.38) : Color(red: 0.28, green: 0.17, blue: 0.08).opacity(0.92))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Color(red: 0.88, green: 0.69, blue: 0.34).opacity(0.65), lineWidth: 1))
                    )
                }
            }
        }
        .padding(8)
        .background(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .fill(Color(red: 0.16, green: 0.10, blue: 0.05).opacity(0.95))
                .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).stroke(Color(red: 0.92, green: 0.74, blue: 0.36).opacity(0.8), lineWidth: 1.2))
                .shadow(color: .black.opacity(0.45), radius: 6, x: 0, y: 2)
        )
    }

    private var presetDropdownCard: some View {
        HStack(spacing: 8) {
            ForEach(SVLayoutPreset.allCases) { p in
                Button {
                    layoutStore.applyPreset(p)
                    selectedId = nil
                    activeDropdown = .none
                    state.showToast("已切换预设：\(p.displayName)", duration: 1.8)
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(p.displayName)
                            .font(.system(size: 12, weight: .bold))
                            .foregroundColor(Color(red: 1.0, green: 0.95, blue: 0.84))
                            .lineLimit(1)
                        Text(p.subtitle)
                            .font(.system(size: 9.5))
                            .foregroundColor(Color(red: 0.92, green: 0.80, blue: 0.56).opacity(0.85))
                            .lineLimit(2)
                            .multilineTextAlignment(.leading)
                    }
                    .frame(maxWidth: 155, alignment: .leading)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 7)
                    .background(
                        RoundedRectangle(cornerRadius: 10, style: .continuous)
                            .fill(Color(red: 0.28, green: 0.17, blue: 0.08).opacity(0.92))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Color(red: 0.88, green: 0.69, blue: 0.34).opacity(0.65), lineWidth: 1))
                    )
                }
            }
        }
        .padding(8)
        .background(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .fill(Color(red: 0.16, green: 0.10, blue: 0.05).opacity(0.95))
                .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).stroke(Color(red: 0.92, green: 0.74, blue: 0.36).opacity(0.8), lineWidth: 1.2))
                .shadow(color: .black.opacity(0.45), radius: 6, x: 0, y: 2)
        )
    }

    private func adjustControl(_ id: String, sizeDelta: Double = 0, opacityDelta: Double = 0) {
        guard var cur = layoutStore.controls.first(where: { $0.id == id }) else { return }
        if sizeDelta != 0 {
            cur.sizeScale = min(1.60, max(0.65, ((cur.sizeScale + sizeDelta) * 20).rounded() / 20))
        }
        if opacityDelta != 0 {
            cur.opacityScale = min(1.0, max(0.35, ((cur.opacityScale + opacityDelta) * 20).rounded() / 20))
        }
        layoutStore.updateControl(cur, persistNow: true)
    }

    private func inspectorBar(for item: SVVirtualControlItem) -> some View {
        let currentItem = layoutStore.controls.first(where: { $0.id == item.id }) ?? item
        let sizeBinding = Binding<Double>(
            get: { layoutStore.controls.first(where: { $0.id == item.id })?.sizeScale ?? item.sizeScale },
            set: { newVal in
                guard var cur = layoutStore.controls.first(where: { $0.id == item.id }) else { return }
                cur.sizeScale = newVal
                layoutStore.updateControl(cur, persistNow: false)
            }
        )
        let opacityBinding = Binding<Double>(
            get: { layoutStore.controls.first(where: { $0.id == item.id })?.opacityScale ?? item.opacityScale },
            set: { newVal in
                guard var cur = layoutStore.controls.first(where: { $0.id == item.id }) else { return }
                cur.opacityScale = newVal
                layoutStore.updateControl(cur, persistNow: false)
            }
        )

        // Zero ScrollView wrapping so Slider drag gestures are NEVER stolen!
        return VStack(spacing: 6) {
            HStack(spacing: 8) {
                Text(currentItem.sublabel.isEmpty ? currentItem.label : "\(currentItem.label) · \(currentItem.sublabel)")
                    .font(.system(size: 12.5, weight: .bold))
                    .foregroundColor(Color(red: 1.0, green: 0.94, blue: 0.80))
                    .lineLimit(1)

                Text(currentItem.action.shortDescription)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundColor(Color(red: 0.96, green: 0.82, blue: 0.46))
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2)
                    .background(Capsule().fill(Color(red: 0.30, green: 0.19, blue: 0.08)))
                    .lineLimit(1)

                Spacer(minLength: 4)

                Button {
                    if let latest = layoutStore.controls.first(where: { $0.id == item.id }) {
                        SVOverlayHost.shared.presentEditorSheet(
                            SVEditControlSheet(item: latest, layoutStore: layoutStore) {
                                selectedId = nil
                            }
                        )
                    }
                } label: {
                    Label("改键/外观", systemImage: "slider.horizontal.3")
                        .font(.system(size: 11.5, weight: .bold))
                        .foregroundColor(Color(red: 1.0, green: 0.95, blue: 0.84))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 4)
                        .background(Capsule().fill(Color(red: 0.36, green: 0.24, blue: 0.12)))
                }

                Button {
                    layoutStore.deleteControl(id: item.id)
                    selectedId = nil
                } label: {
                    Label("删除", systemImage: "trash.fill")
                        .font(.system(size: 11.5, weight: .bold))
                        .foregroundColor(.white)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 4)
                        .background(Capsule().fill(Color.red.opacity(0.84)))
                }
            }

            HStack(spacing: 12) {
                HStack(spacing: 4) {
                    Text("大小")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundColor(Color(red: 1.0, green: 0.94, blue: 0.80))
                    Button { adjustControl(item.id, sizeDelta: -0.10) } label: {
                        Image(systemName: "minus.circle.fill").foregroundColor(Color(red: 0.94, green: 0.76, blue: 0.34))
                    }
                    Slider(value: sizeBinding, in: 0.65...1.60, step: 0.05) { editing in
                        if !editing { layoutStore.persist() }
                    }
                    .tint(Color(red: 0.94, green: 0.76, blue: 0.34))
                    .frame(maxWidth: 110)
                    Button { adjustControl(item.id, sizeDelta: 0.10) } label: {
                        Image(systemName: "plus.circle.fill").foregroundColor(Color(red: 0.94, green: 0.76, blue: 0.34))
                    }
                    Text("\(Int(currentItem.sizeScale * 100))%")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundColor(Color(red: 0.96, green: 0.86, blue: 0.62))
                        .frame(width: 36)
                }

                HStack(spacing: 4) {
                    Text("透明")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundColor(Color(red: 1.0, green: 0.94, blue: 0.80))
                    Button { adjustControl(item.id, opacityDelta: -0.10) } label: {
                        Image(systemName: "minus.circle.fill").foregroundColor(Color(red: 0.52, green: 0.82, blue: 0.56))
                    }
                    Slider(value: opacityBinding, in: 0.35...1.0, step: 0.05) { editing in
                        if !editing { layoutStore.persist() }
                    }
                    .tint(Color(red: 0.52, green: 0.82, blue: 0.56))
                    .frame(maxWidth: 96)
                    Button { adjustControl(item.id, opacityDelta: 0.10) } label: {
                        Image(systemName: "plus.circle.fill").foregroundColor(Color(red: 0.52, green: 0.82, blue: 0.56))
                    }
                    Text("\(Int(currentItem.opacityScale * 100))%")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundColor(Color(red: 0.74, green: 0.94, blue: 0.76))
                        .frame(width: 36)
                }
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .frame(maxWidth: 580)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(Color(red: 0.18, green: 0.11, blue: 0.05).opacity(0.95))
                .overlay(
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .stroke(Color(red: 0.95, green: 0.78, blue: 0.38).opacity(0.85), lineWidth: 1.2)
                )
                .shadow(color: .black.opacity(0.45), radius: 6, x: 0, y: 2)
        )
    }
}

private struct SVEditableControlNode: View {
    let item: SVVirtualControlItem
    let isSelected: Bool
    let theme: SVHudTheme
    let globalScale: CGFloat
    let globalOpacity: Double
    let canvasSize: CGSize
    let snapToGrid: Bool
    let layoutStore: SVTouchLayoutStore
    let onSelect: () -> Void
    let onDelete: () -> Void

    // Track drag in FIXED named "svEditorCanvas" coordinates and attach gesture BEFORE .position()!
    @State private var activeCanvasPos: CGPoint? = nil
    @State private var grabOffset: CGSize? = nil
    @State private var hasMoved: Bool = false

    private func clampedCanvasPoint(_ raw: CGPoint) -> CGPoint {
        CGPoint(
            x: min(canvasSize.width * 0.96, max(canvasSize.width * 0.04, raw.x)),
            y: min(canvasSize.height * 0.93, max(canvasSize.height * 0.08, raw.y))
        )
    }

    var body: some View {
        let effScale = globalScale * CGFloat(item.sizeScale)
        let savedPos = CGPoint(
            x: CGFloat(item.normX) * canvasSize.width,
            y: CGFloat(item.normY) * canvasSize.height
        )
        let displayPos = activeCanvasPos ?? savedPos
        let isDragging = activeCanvasPos != nil
        let cornerRadius: CGFloat = (item.kind == .faceButton || item.kind == .joystick) ? 999 : 12
        let pctX = Int((displayPos.x / max(1, canvasSize.width) * 100).rounded())
        let pctY = Int((displayPos.y / max(1, canvasSize.height) * 100).rounded())

        controlPreview(effScale: effScale)
            .opacity(max(0.28, min(1.0, globalOpacity * item.opacityScale)))
            .allowsHitTesting(false)
            .padding(6)
            .background(
                // Solid non-zero alpha hit target so touches on the control interior ALWAYS register!
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .fill(
                        isDragging
                            ? Color(red: 1.0, green: 0.84, blue: 0.34).opacity(0.22)
                            : (isSelected ? Color(red: 1.0, green: 0.84, blue: 0.34).opacity(0.10) : Color.white.opacity(0.01))
                    )
            )
            .overlay(
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .stroke(
                        isSelected || isDragging ? Color(red: 1.0, green: 0.84, blue: 0.34) : Color.white.opacity(0.42),
                        style: StrokeStyle(lineWidth: isDragging ? 2.8 : (isSelected ? 2.2 : 1.1), dash: isDragging ? [] : [5, 3])
                    )
                    .allowsHitTesting(false)
            )
            .scaleEffect(isDragging ? 1.05 : 1.0)
            .contentShape(Rectangle())
            .highPriorityGesture(
                DragGesture(minimumDistance: 0, coordinateSpace: .named("svEditorCanvas"))
                    .onChanged { val in
                        if grabOffset == nil {
                            if !isSelected { onSelect() }
                            grabOffset = CGSize(
                                width: savedPos.x - val.startLocation.x,
                                height: savedPos.y - val.startLocation.y
                            )
                        }
                        let dist = hypot(val.location.x - val.startLocation.x, val.location.y - val.startLocation.y)
                        if dist >= 3 {
                            hasMoved = true
                        }
                        if hasMoved {
                            let off = grabOffset ?? .zero
                            let target = CGPoint(x: val.location.x + off.width, y: val.location.y + off.height)
                            activeCanvasPos = clampedCanvasPoint(target)
                        }
                    }
                    .onEnded { val in
                        if hasMoved {
                            let off = grabOffset ?? .zero
                            let finalPt = clampedCanvasPoint(
                                CGPoint(x: val.location.x + off.width, y: val.location.y + off.height)
                            )
                            var nx = Double(finalPt.x / max(1, canvasSize.width))
                            var ny = Double(finalPt.y / max(1, canvasSize.height))
                            nx = min(0.96, max(0.04, nx))
                            ny = min(0.93, max(0.08, ny))
                            if snapToGrid {
                                nx = (nx / 0.02).rounded() * 0.02
                                ny = (ny / 0.02).rounded() * 0.02
                            }
                            var updated = item
                            updated.normX = nx
                            updated.normY = ny
                            layoutStore.updateControl(updated, persistNow: true)
                        }
                        activeCanvasPos = nil
                        grabOffset = nil
                        hasMoved = false
                    }
            )
            .overlay(alignment: .top) {
                Text("X \(pctX)% · Y \(pctY)%")
                    .font(.system(size: 9.5, weight: .bold, design: .monospaced))
                    .foregroundColor(Color(red: 0.18, green: 0.10, blue: 0.03))
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background(Capsule().fill(Color(red: 0.98, green: 0.82, blue: 0.36)))
                    .fixedSize()
                    .offset(y: -22)
                    .opacity(isDragging ? 1 : 0)
                    .allowsHitTesting(false)
            }
            .overlay(alignment: .topTrailing) {
                Button(action: onDelete) {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 19, weight: .bold))
                        .foregroundColor(.red)
                        .background(Circle().fill(Color.white).frame(width: 15, height: 15))
                }
                .offset(x: 7, y: -7)
                .opacity(isSelected && !isDragging ? 1 : 0)
                .allowsHitTesting(isSelected && !isDragging)
            }
            .position(displayPos)
            .zIndex(isDragging ? 20 : (isSelected ? 10 : 1))
    }

    @ViewBuilder
    private func controlPreview(effScale: CGFloat) -> some View {
        switch item.kind {
        case .joystick:
            SVStardewJoystickView(diameter: item.kind.baseSize.width * effScale, theme: theme, isInteractive: false)
        case .dpad:
            SVStardewDPadView(size: item.kind.baseSize.width * effScale, theme: theme, isInteractive: false)
        case .faceButton, .shoulderButton, .miniButton:
            SVStardewButtonView(item: item, theme: theme, scale: effScale, isInteractive: false, layoutStore: layoutStore)
        }
    }
}

// ---- Add Button & Custom Key Creator Sheet ---------------------------------

struct SVAddControlSheet: View {
    @ObservedObject var layoutStore: SVTouchLayoutStore
    var onAdded: (SVVirtualControlItem) -> Void

    @State private var tab = 0 // 0=快捷添加, 1=完全自定义, 2=已添加管理
    @State private var customLabel = "F3"
    @State private var customSublabel = ""
    @State private var customKind: SVControlKind = .miniButton
    @State private var customAccent: SVButtonAccent = .wood
    @State private var selectedKeyIndex = 28 // F3
    @State private var selectedModIndex = 0  // None
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            VStack(spacing: 8) {
                Picker("模式", selection: $tab) {
                    Text("快捷添加").tag(0)
                    Text("完全自定义按键").tag(1)
                    Text("已添加 (\(layoutStore.controls.count))").tag(2)
                }
                .pickerStyle(.segmented)
                .padding(.horizontal, 14)
                .padding(.top, 6)

                if tab == 0 {
                    quickCatalogList
                } else if tab == 1 {
                    customKeyBuilderForm
                } else {
                    activeControlsList
                }
            }
            .navigationTitle("添加 / 管理手柄按键")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("完成") { dismiss() }
                }
            }
        }
    }

    private var quickCatalogList: some View {
        List {
            Section("手柄核心按键（Gamepad）") {
                ForEach(SVKeyCatalog.gamepadTemplates) { tpl in
                    templateRow(tpl)
                }
            }
            Section("星露谷快捷功能") {
                ForEach(SVKeyCatalog.stardewTemplates) { tpl in
                    templateRow(tpl)
                }
            }
            Section("常用 PC 模组快捷键") {
                ForEach(SVKeyCatalog.modHotkeyTemplates) { tpl in
                    templateRow(tpl)
                }
            }
        }
    }

    private func templateRow(_ tpl: SVControlTemplate) -> some View {
        Button {
            let added = layoutStore.addControl(tpl.makeItem())
            onAdded(added)
            dismiss()
        } label: {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(tpl.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(.primary)
                    Text(tpl.detail)
                        .font(.caption2)
                        .foregroundColor(.secondary)
                }
                Spacer()
                Image(systemName: "plus.circle.fill")
                    .foregroundColor(.green)
                    .font(.title3)
            }
        }
    }

    private var customKeyBuilderForm: some View {
        let keys = SVKeyCatalog.allKeyboardKeys
        let mods = SVKeyCatalog.modifiers
        let chosenKey = keys[min(max(0, selectedKeyIndex), keys.count - 1)]
        let chosenMod = mods[min(max(0, selectedModIndex), mods.count - 1)]
        let action: SVControlAction = chosenMod.scancode > 0
            ? .keyCombo(modScancode: chosenMod.scancode, modKeycode: chosenMod.keycode, scancode: chosenKey.scancode, keycode: chosenKey.keycode)
            : .key(scancode: chosenKey.scancode, keycode: chosenKey.keycode)
        let previewItem = SVVirtualControlItem(
            kind: customKind,
            label: customLabel.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? chosenKey.name : customLabel,
            sublabel: customSublabel.trimmingCharacters(in: .whitespacesAndNewlines),
            accent: customAccent,
            action: action,
            normX: 0.5,
            normY: 0.45
        )

        return Form {
            Section("实时星露谷样式预览") {
                HStack {
                    Spacer()
                    SVStardewButtonView(
                        item: previewItem,
                        theme: layoutStore.theme,
                        scale: 1.15,
                        isInteractive: false,
                        layoutStore: layoutStore
                    )
                    .padding(.vertical, 8)
                    Spacer()
                }
                .listRowBackground(Color(red: 0.24, green: 0.42, blue: 0.22).opacity(0.35))
            }

            Section("按键外观") {
                TextField("主文字（如 F3 / 刷物 / 瞬移）", text: $customLabel)
                TextField("小副标题（可选，如 查物 / 菜单）", text: $customSublabel)
                Picker("外观形状", selection: $customKind) {
                    Text("简约小键").tag(SVControlKind.miniButton)
                    Text("手柄圆键").tag(SVControlKind.faceButton)
                    Text("肩键条").tag(SVControlKind.shoulderButton)
                }
                .pickerStyle(.segmented)
                Picker("星露谷配色点缀", selection: $customAccent) {
                    ForEach(SVButtonAccent.allCases) { a in
                        Text(a.displayName).tag(a)
                    }
                }
            }

            Section("绑定键盘按键（支持 SMAPI 任意模组热键）") {
                Picker("主按键", selection: $selectedKeyIndex) {
                    ForEach(0..<keys.count, id: \.self) { idx in
                        Text(keys[idx].name).tag(idx)
                    }
                }
                .onChange(of: selectedKeyIndex) { newIdx in
                    let newKeyName = keys[min(max(0, newIdx), keys.count - 1)].name
                    if customLabel.isEmpty || keys.contains(where: { $0.name == customLabel }) {
                        customLabel = newKeyName
                    }
                }
                Picker("修饰组合键", selection: $selectedModIndex) {
                    ForEach(0..<mods.count, id: \.self) { idx in
                        Text(mods[idx].name).tag(idx)
                    }
                }
            }

            Section {
                Button {
                    let added = layoutStore.addControl(previewItem)
                    onAdded(added)
                    dismiss()
                } label: {
                    HStack {
                        Spacer()
                        Label("添加到画面", systemImage: "plus.circle.fill")
                            .font(.headline)
                        Spacer()
                    }
                }
                .foregroundColor(.green)
            }
        }
    }

    private var activeControlsList: some View {
        List {
            if layoutStore.controls.isEmpty {
                Text("当前画面暂无按键，请切换到「快捷添加」或选择一套预设。")
                    .font(.caption)
                    .foregroundColor(.secondary)
            } else {
                ForEach(layoutStore.controls) { item in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(item.sublabel.isEmpty ? item.label : "\(item.label) · \(item.sublabel)")
                                .font(.subheadline.weight(.semibold))
                            Text("\(item.kind.displayName) · \(item.action.shortDescription)")
                                .font(.caption2)
                                .foregroundColor(.secondary)
                        }
                        Spacer()
                        Button(role: .destructive) {
                            layoutStore.deleteControl(id: item.id)
                        } label: {
                            Image(systemName: "trash")
                        }
                        .buttonStyle(.borderless)
                    }
                }
            }
        }
    }
}

// ---- Edit Existing Control Sheet (Rename / Restyle / Rebind / Delete) ------

struct SVEditControlSheet: View {
    @ObservedObject var layoutStore: SVTouchLayoutStore
    var onDeleted: () -> Void

    @State private var draft: SVVirtualControlItem
    @State private var actionMode: Int // 0=键盘单键/组合键, 1=上一格(LB), 2=下一格(RB), 3=鼠标左键, 4=鼠标右键, 5=放大, 6=缩小, 7=软键盘
    @State private var selectedKeyIndex: Int
    @State private var selectedModIndex: Int
    @Environment(\.dismiss) private var dismiss

    init(item: SVVirtualControlItem, layoutStore: SVTouchLayoutStore, onDeleted: @escaping () -> Void) {
        self.layoutStore = layoutStore
        self.onDeleted = onDeleted
        _draft = State(initialValue: item)

        let keys = SVKeyCatalog.allKeyboardKeys
        let mods = SVKeyCatalog.modifiers
        var initMode = 0
        var initKeyIdx = 0
        var initModIdx = 0

        switch item.action {
        case .key(let sc, _):
            initMode = 0
            initKeyIdx = keys.firstIndex(where: { $0.scancode == sc }) ?? 0
        case .keyCombo(let msc, _, let sc, _):
            initMode = 0
            initKeyIdx = keys.firstIndex(where: { $0.scancode == sc }) ?? 0
            initModIdx = mods.firstIndex(where: { $0.scancode == msc }) ?? 0
        case .hotbarPrev: initMode = 1
        case .hotbarNext: initMode = 2
        case .mouseLeft: initMode = 3
        case .mouseRight: initMode = 4
        case .zoomIn: initMode = 5
        case .zoomOut: initMode = 6
        case .keyboardPrompt: initMode = 7
        case .joystick, .dpad: initMode = 0
        }

        _actionMode = State(initialValue: initMode)
        _selectedKeyIndex = State(initialValue: initKeyIdx)
        _selectedModIndex = State(initialValue: initModIdx)
    }

    private func resolvedAction() -> SVControlAction {
        if draft.isMovementControl {
            return draft.kind == .dpad ? .dpad : .joystick
        }
        switch actionMode {
        case 1: return .hotbarPrev
        case 2: return .hotbarNext
        case 3: return .mouseLeft
        case 4: return .mouseRight
        case 5: return .zoomIn
        case 6: return .zoomOut
        case 7: return .keyboardPrompt
        default:
            let keys = SVKeyCatalog.allKeyboardKeys
            let mods = SVKeyCatalog.modifiers
            let k = keys[min(max(0, selectedKeyIndex), keys.count - 1)]
            let m = mods[min(max(0, selectedModIndex), mods.count - 1)]
            if m.scancode > 0 {
                return .keyCombo(modScancode: m.scancode, modKeycode: m.keycode, scancode: k.scancode, keycode: k.keycode)
            }
            return .key(scancode: k.scancode, keycode: k.keycode)
        }
    }

    var body: some View {
        let keys = SVKeyCatalog.allKeyboardKeys
        let mods = SVKeyCatalog.modifiers

        NavigationStack {
            Form {
                if !draft.isMovementControl {
                    Section("外观与文字") {
                        TextField("主文字", text: $draft.label)
                        TextField("小副标题（可选）", text: $draft.sublabel)
                        Picker("按键形状", selection: $draft.kind) {
                            Text("手柄圆键").tag(SVControlKind.faceButton)
                            Text("肩键条").tag(SVControlKind.shoulderButton)
                            Text("简约小键").tag(SVControlKind.miniButton)
                        }
                        .pickerStyle(.segmented)
                        Picker("配色点缀", selection: $draft.accent) {
                            ForEach(SVButtonAccent.allCases) { a in
                                Text(a.displayName).tag(a)
                            }
                        }
                    }

                    Section("按键功能绑定") {
                        Picker("功能类型", selection: $actionMode) {
                            Text("键盘按键 / 组合键").tag(0)
                            Text("上一格物品 (LB)").tag(1)
                            Text("下一格物品 (RB)").tag(2)
                            Text("鼠标左键").tag(3)
                            Text("鼠标右键").tag(4)
                            Text("画面放大 (+)").tag(5)
                            Text("画面缩小 (−)").tag(6)
                            Text("弹出软键盘").tag(7)
                        }
                        if actionMode == 0 {
                            Picker("主按键", selection: $selectedKeyIndex) {
                                ForEach(0..<keys.count, id: \.self) { idx in
                                    Text(keys[idx].name).tag(idx)
                                }
                            }
                            Picker("修饰组合键", selection: $selectedModIndex) {
                                ForEach(0..<mods.count, id: \.self) { idx in
                                    Text(mods[idx].name).tag(idx)
                                }
                            }
                        }
                    }
                } else {
                    Section("方向控制类型") {
                        Picker("方向形态", selection: $draft.kind) {
                            Text("360° 摇杆").tag(SVControlKind.joystick)
                            Text("木纹十字键 (D-Pad)").tag(SVControlKind.dpad)
                        }
                        .pickerStyle(.segmented)
                    }
                }

                Section("尺寸与透明度") {
                    VStack(alignment: .leading) {
                        Text("单独缩放：\(Int(draft.sizeScale * 100))%").font(.caption)
                        Slider(value: $draft.sizeScale, in: 0.65...1.60, step: 0.05)
                    }
                    VStack(alignment: .leading) {
                        Text("单独透明度：\(Int(draft.opacityScale * 100))%").font(.caption)
                        Slider(value: $draft.opacityScale, in: 0.35...1.0, step: 0.05)
                    }
                }

                Section {
                    Button(role: .destructive) {
                        layoutStore.deleteControl(id: draft.id)
                        onDeleted()
                        dismiss()
                    } label: {
                        HStack {
                            Spacer()
                            Label("删除此按键", systemImage: "trash.fill")
                            Spacer()
                        }
                    }
                }
            }
            .navigationTitle("编辑按键")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    Button("取消") { dismiss() }
                }
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("保存") {
                        var finalItem = draft
                        if finalItem.isMovementControl {
                            finalItem.label = finalItem.kind == .dpad ? "十字键" : "摇杆"
                            finalItem.action = finalItem.kind == .dpad ? .dpad : .joystick
                        } else {
                            finalItem.action = resolvedAction()
                            if finalItem.label.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                                finalItem.label = finalItem.action.shortDescription
                            }
                            if actionMode == 5 { finalItem.symbolName = "plus" }
                            else if actionMode == 6 { finalItem.symbolName = "minus" }
                            else if actionMode == 7 { finalItem.symbolName = "keyboard" }
                            else { finalItem.symbolName = nil }
                        }
                        layoutStore.updateControl(finalItem)
                        dismiss()
                    }
                    .font(.body.bold())
                }
            }
        }
    }
}

// ---- Startup & Mod Loading Progress Banner (Stardew Wood Style) ------------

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
