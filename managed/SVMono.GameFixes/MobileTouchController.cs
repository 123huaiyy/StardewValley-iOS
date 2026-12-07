using System.Reflection;
using System.Runtime.InteropServices;

namespace SVMono.GameFixes;

/// <summary>
/// Mobile touch, pinch-zoom, iOS keyboard, tap-to-move, auto-tool, and auto-attack controller.
/// Uses late-bound reflection so SVMono.GameFixes compiles cleanly without copyrighted Stardew Valley.dll.
/// Invoked once per frame from our patched SGame / Game1 update hook.
/// </summary>
public static class MobileTouchController
{
    [DllImport("__Internal", EntryPoint = "sv_touch_consume_zoom_delta")]
    private static extern float NativeConsumeZoomDelta();

    [DllImport("__Internal", EntryPoint = "sv_touch_pop_tap")]
    private static extern int NativePopTap(out float x, out float y, out int fingers);

    [DllImport("__Internal", EntryPoint = "sv_touch_get_control_mode")]
    private static extern int NativeGetControlMode();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_auto_attack")]
    private static extern int NativeGetAutoAttack();

    [DllImport("__Internal", EntryPoint = "sv_overlay_prompt_text_input")]
    private static extern void NativePromptTextInput(string title, string initialText);

    [DllImport("__Internal", EntryPoint = "sv_sdl_is_resigning_active")]
    private static extern int NativeIsResigningActive();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_drawable_size")]
    private static extern void NativeGetDrawableSize(out int width, out int height);

    [DllImport("__Internal", EntryPoint = "sv_touch_get_drawable_generation")]
    private static extern int NativeGetDrawableGeneration();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_view_scale_config")]
    private static extern int NativeGetViewScaleConfig(out int preset, out float customZoom, out float customUi, out int version);

    [DllImport("__Internal", EntryPoint = "sv_input_consume_frame_latches")]
    private static extern void NativeConsumeFrameLatches();

    [DllImport("__Internal", EntryPoint = "sv_touch_is_movement_active")]
    private static extern int NativeIsMovementActive();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_target_fps_mode")]
    private static extern int NativeGetTargetFpsMode();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_active_finger_count")]
    private static extern int NativeGetActiveFingerCount();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_down_generation")]
    private static extern int NativeGetTouchDownGeneration();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_up_generation")]
    private static extern int NativeGetTouchUpGeneration();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_mouse_pos")]
    private static extern void NativeGetMousePos(out int x, out int y);

    [DllImport("__Internal", EntryPoint = "sv_input_park_mouse_cursor")]
    private static extern void NativeParkMouseCursor();

    private const long Ticks60Hz = 166_667L;
    private const long Ticks120Hz = 83_333L;

    private static bool reflectionInitialized;
    private static int lastAppliedViewVersion = -1;
    private static int lastSeenGameMode = -1;
    private static object? lastAppliedOptionsObj;
    private static int lastSyncedDrawableGen = -1;
    private static bool isSyncingBackBuffer;
    private static int appliedTargetFpsMode = -1;
    private static long logicAccumTicks;
    private static int sawHalfFrameRecently;
    private static int drawPhase;
    private static bool pendingPostUpdateCapture;
    private static bool hasPrevSnapshot;
    private static bool hasInterpPair;
    private static bool isDrawInterpolated;
    private static object? prevLocationObj;
    private static object? curLocationObj;
    private static int prevVpX, prevVpY, curVpX, curVpY;
    private static float prevPlayerX, prevPlayerY, curPlayerX, curPlayerY;
    private static object? savedPlayerObj;
    private static Type? game1Type;
    private static FieldInfo? game1InstanceField;
    private static FieldInfo? graphicsField;
    private static MethodInfo? refreshWindowSettingsMethod;
    private static MethodInfo? setWindowSizeMethod;
    private static PropertyInfo? optionsProp;
    private static FieldInfo? optionsField;
    private static FieldInfo? forceSnapViewportField;
    private static FieldInfo? onScreenMenusField;
    private static MethodInfo? isWithinBoundsMethod;
    private static MethodInfo? performHoverActionMethod;
    private static FieldInfo? gamepadControlsField;
    private static PropertyInfo? gamepadControlsProp;
    private static FieldInfo? lastCursorMotionWasMouseField;
    private static PropertyInfo? lastCursorMotionWasMouseProp;
    private static int lastSeenTouchDownGen;
    private static int lastSeenTouchUpGen;
    private static int pendingToolbarUnhoverTicks;
    private static FieldInfo? windowedBorderlessField;
    private static FieldInfo? fullscreenField;
    private static FieldInfo? optionsVsyncField;
    private static FieldInfo? takingMapScreenshotField;
    private static PropertyInfo? gdmIsFullScreenProp;
    private static PropertyInfo? gdmHardwareModeSwitchProp;
    private static PropertyInfo? gdmVsyncProp;
    private static PropertyInfo? gdmPrefWidthProp;
    private static PropertyInfo? gdmPrefHeightProp;
    private static MethodInfo? gdmApplyChangesMethod;
    private static PropertyInfo? gdmGraphicsDeviceProp;
    private static PropertyInfo? gdPresentationParamsProp;
    private static PropertyInfo? ppBackBufferWidthProp;
    private static PropertyInfo? ppBackBufferHeightProp;
    private static PropertyInfo? gameTargetElapsedProp;
    private static PropertyInfo? gameFixedTimeStepProp;
    private static PropertyInfo? gameTimeElapsedProp;
    private static PropertyInfo? vpXProp;
    private static PropertyInfo? vpYProp;
    private static ConstructorInfo? vec2Ctor;
    private static PropertyInfo? farmerUsingToolProp;
    private static PropertyInfo? activeMenuProp;
    private static PropertyInfo? playerProp;
    private static PropertyInfo? currentLocationProp;
    private static FieldInfo? viewportField;
    private static PropertyInfo? keyboardDispatcherProp;
    private static FieldInfo? keyboardDispatcherField;
    private static PropertyInfo? kbSubscriberProp;
    private static PropertyInfo? isSavingProp;
    private static PropertyInfo? gameModeProp;
    private static PropertyInfo? fadeAlphaProp;
    private static PropertyInfo? currentMinigameProp;
    private static PropertyInfo? currentEventProp;
    private static PropertyInfo? zoomLevelProp;
    private static FieldInfo? zoomLevelField;
    private static FieldInfo? spZoomField;
    private static PropertyInfo? uiScaleProp;
    private static FieldInfo? uiScaleField;
    private static FieldInfo? spUiScaleField;
    private static PropertyInfo? effectiveUiScaleProp;
    private static FieldInfo? locationCharsField;
    private static PropertyInfo? charsCountProp;
    private static PropertyInfo? characterPosProp;
    private static FieldInfo? vec2XField;
    private static FieldInfo? vec2YField;
    private static PropertyInfo? farmerCurrentToolProp;
    private static MethodInfo? faceDirectionMethod;
    private static MethodInfo? beginUsingToolMethod;
    private static FieldInfo? farmerControllerField;
    private static Type? pointType;
    private static ConstructorInfo? pathFindCtor;
    private static object? lastTextSubscriber;
    private static int autoAttackCooldown;
    private static int frameTickCounter;
    private static int visibleFramesDuringTransition;
    private static int prolongedBlackFrames;
    private static bool wasResigning;
    private static int startupTickCount;
    private static bool startupHudDismissed;

    /// <summary>
    /// Patched at the entry of GameRunner.Update(GameTime).
    /// Manages live 60 FPS vs 120 FPS (60Hz exact-speed logic + 120Hz smooth interpolated draw/input)
    /// and executes per-frame touch/HUD/display ticks. Returns false to skip simulation on intermediate 120Hz half-frames.
    /// </summary>
    public static bool OnBeforeGameUpdate(object? gameRunner, object? gameTime)
    {
        if (!OperatingSystem.IsIOS())
            return true;

        try
        {
            if (isDrawInterpolated)
                OnAfterGameDraw();
            if (!reflectionInitialized)
                InitializeReflection();

            int desiredFpsMode = NativeGetTargetFpsMode();
            if (desiredFpsMode != appliedTargetFpsMode && gameRunner != null)
            {
                ApplyTargetFpsMode(gameRunner, desiredFpsMode);
            }

            if (appliedTargetFpsMode == 1)
            {
                long elapsedTicks = Ticks120Hz;
                if (gameTime != null && gameTimeElapsedProp?.GetValue(gameTime) is TimeSpan ts)
                {
                    elapsedTicks = Math.Clamp(ts.Ticks, 40_000L, 333_334L);
                }

                logicAccumTicks += elapsedTicks;
                if (logicAccumTicks < Ticks60Hz)
                {
                    // Intermediate 120Hz render/input frame: keep movement cancel instant, skip 60Hz game logic!
                    if (sawHalfFrameRecently < 12)
                        sawHalfFrameRecently = 12;
                    CancelTapToMoveIfJoystickActive();
                    return false;
                }

                logicAccumTicks -= Ticks60Hz;
                if (logicAccumTicks > Ticks60Hz - 1L)
                    logicAccumTicks = Ticks60Hz - 1L;

                // Normalize GameTime.ElapsedGameTime to exact 1/60s so clock, buffs, and SMAPI mods stay 1.000x speed!
                if (gameTime != null && gameTimeElapsedProp != null && gameTimeElapsedProp.CanWrite)
                {
                    gameTimeElapsedProp.SetValue(gameTime, TimeSpan.FromTicks(Ticks60Hz));
                }

                CapturePreUpdateSnapshot();
                pendingPostUpdateCapture = true;
            }
            else
            {
                logicAccumTicks = 0;
                sawHalfFrameRecently = 0;
                hasPrevSnapshot = false;
                hasInterpPair = false;
                pendingPostUpdateCapture = false;
            }

            OnGameTick();
        }
        catch
        {
            // Never disrupt game loop.
        }
        return true;
    }

    /// <summary>
    /// Patched right before GameRunner.Update(GameTime) returns (runs ONLY after a real 60Hz logic tick).
    /// Releases 1-frame mouse/keyboard press latches and records post-update camera/player positions for 120Hz interpolation.
    /// </summary>
    public static void OnAfterGameUpdate()
    {
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
            NativeConsumeFrameLatches();

            if (pendingPostUpdateCapture)
            {
                pendingPostUpdateCapture = false;
                CapturePostUpdateSnapshot();
                drawPhase = 0;
            }
        }
        catch { }
    }

    /// <summary>
    /// Patched at the entry of GameRunner.Draw(GameTime).
    /// In 120 FPS mode (when actual frame rate exceeds ~70 FPS), smoothly interpolates camera &amp; player
    /// at the 0.5 midpoint on draw phase 0, then draws exact cur on draw phase 1 (8.33ms later).
    /// </summary>
    public static void OnBeforeGameDraw()
    {
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
            if (appliedTargetFpsMode == 1 && sawHalfFrameRecently > 0 && drawPhase == 0 && hasInterpPair)
            {
                int curMode = gameModeProp?.GetValue(null) is byte gm ? gm : -1;
                if (curMode == 3
                    && activeMenuProp?.GetValue(null) == null
                    && currentEventProp?.GetValue(null) == null
                    && currentMinigameProp?.GetValue(null) == null)
                {
                    object? loc = currentLocationProp?.GetValue(null);
                    object? player = playerProp?.GetValue(null);
                    if (loc != null && player != null
                        && ReferenceEquals(loc, prevLocationObj)
                        && ReferenceEquals(loc, curLocationObj))
                    {
                        int dvx = curVpX - prevVpX;
                        int dvy = curVpY - prevVpY;
                        float dpx = curPlayerX - prevPlayerX;
                        float dpy = curPlayerY - prevPlayerY;
                        bool moving = (dvx != 0 || dvy != 0 || MathF.Abs(dpx) > 0.01f || MathF.Abs(dpy) > 0.01f);
                        bool smooth = Math.Abs(dvx) <= 24 && Math.Abs(dvy) <= 24
                            && MathF.Abs(dpx) <= 24f && MathF.Abs(dpy) <= 24f;
                        if (moving && smooth)
                        {
                            ApplyInterpolatedTransform(
                                player,
                                (prevVpX + curVpX) / 2,
                                (prevVpY + curVpY) / 2,
                                (prevPlayerX + curPlayerX) * 0.5f,
                                (prevPlayerY + curPlayerY) * 0.5f);
                            savedPlayerObj = player;
                            isDrawInterpolated = true;
                        }
                    }
                }
            }
            drawPhase = 1;
            if (sawHalfFrameRecently > 0)
                sawHalfFrameRecently--;
        }
        catch { }
    }

    /// <summary>
    /// Patched right before GameRunner.Draw(GameTime) returns.
    /// Restores exact post-logic camera &amp; player coordinates so Stardew &amp; SMAPI state stays 100% identical to 60 FPS.
    /// </summary>
    public static void OnAfterGameDraw()
    {
        if (!isDrawInterpolated)
            return;

        try
        {
            if (savedPlayerObj != null)
            {
                ApplyInterpolatedTransform(savedPlayerObj, curVpX, curVpY, curPlayerX, curPlayerY);
            }
        }
        catch { }
        finally
        {
            savedPlayerObj = null;
            isDrawInterpolated = false;
        }
    }

    private static void ApplyTargetFpsMode(object gameRunner, int mode)
    {
        try
        {
            Type grType = gameRunner.GetType();
            gameTargetElapsedProp ??= grType.GetProperty("TargetElapsedTime", BindingFlags.Public | BindingFlags.Instance);
            gameFixedTimeStepProp ??= grType.GetProperty("IsFixedTimeStep", BindingFlags.Public | BindingFlags.Instance);
            if (gameTargetElapsedProp == null)
                return;

            bool enable120 = (mode == 1);
            gameFixedTimeStepProp?.SetValue(gameRunner, true);
            gameTargetElapsedProp.SetValue(gameRunner, TimeSpan.FromTicks(enable120 ? Ticks120Hz : Ticks60Hz));

            object? options = GetGameOptions();
            if (options != null && optionsVsyncField != null)
                optionsVsyncField.SetValue(options, !enable120);
            object? graphics = graphicsField?.GetValue(null);
            if (graphics != null && gdmVsyncProp != null && gdmVsyncProp.CanWrite)
                gdmVsyncProp.SetValue(graphics, !enable120);

            appliedTargetFpsMode = enable120 ? 1 : 0;
            logicAccumTicks = 0;
            sawHalfFrameRecently = 0;
            hasPrevSnapshot = false;
            hasInterpPair = false;
            Console.WriteLine($"[SVMono.FPS] Applied target FPS mode -> {(enable120 ? "120 FPS (60Hz logic + 120Hz interpolated render)" : "60 FPS standard")}");
        }
        catch { }
    }

    private static void CapturePreUpdateSnapshot()
    {
        hasPrevSnapshot = false;
        if (gameModeProp?.GetValue(null) is not byte gm || gm != 3)
            return;
        if (activeMenuProp?.GetValue(null) != null)
            return;
        object? loc = currentLocationProp?.GetValue(null);
        object? player = playerProp?.GetValue(null);
        object? vp = viewportField?.GetValue(null);
        if (loc == null || player == null || vp == null || vpXProp == null || vpYProp == null || characterPosProp == null || vec2XField == null || vec2YField == null)
            return;
        object? pPos = characterPosProp.GetValue(player);
        if (pPos == null)
            return;
        prevLocationObj = loc;
        prevVpX = vpXProp.GetValue(vp) is int vx ? vx : 0;
        prevVpY = vpYProp.GetValue(vp) is int vy ? vy : 0;
        prevPlayerX = vec2XField.GetValue(pPos) is float fx ? fx : 0f;
        prevPlayerY = vec2YField.GetValue(pPos) is float fy ? fy : 0f;
        hasPrevSnapshot = true;
    }

    private static void CapturePostUpdateSnapshot()
    {
        hasInterpPair = false;
        if (!hasPrevSnapshot)
            return;
        object? loc = currentLocationProp?.GetValue(null);
        object? player = playerProp?.GetValue(null);
        object? vp = viewportField?.GetValue(null);
        if (loc == null || player == null || vp == null || vpXProp == null || vpYProp == null || characterPosProp == null || vec2XField == null || vec2YField == null)
            return;
        object? pPos = characterPosProp.GetValue(player);
        if (pPos == null)
            return;
        curLocationObj = loc;
        curVpX = vpXProp.GetValue(vp) is int vx ? vx : 0;
        curVpY = vpYProp.GetValue(vp) is int vy ? vy : 0;
        curPlayerX = vec2XField.GetValue(pPos) is float fx ? fx : 0f;
        curPlayerY = vec2YField.GetValue(pPos) is float fy ? fy : 0f;
        hasInterpPair = ReferenceEquals(prevLocationObj, curLocationObj);
    }

    private static void ApplyInterpolatedTransform(object player, int vpX, int vpY, float px, float py)
    {
        object? vp = viewportField?.GetValue(null);
        if (vp != null && vpXProp != null && vpYProp != null)
        {
            vpXProp.SetValue(vp, vpX);
            vpYProp.SetValue(vp, vpY);
            viewportField?.SetValue(null, vp);
        }
        if (characterPosProp != null && characterPosProp.CanWrite && vec2Ctor != null)
        {
            object? vec = vec2Ctor.Invoke(new object[] { px, py });
            if (vec != null)
                characterPosProp.SetValue(player, vec);
        }
    }

    private static void CancelTapToMoveIfJoystickActive()
    {
        if (NativeIsMovementActive() == 0 || farmerControllerField == null)
            return;
        object? player = playerProp?.GetValue(null);
        if (player != null && farmerControllerField.GetValue(player) != null)
        {
            farmerControllerField.SetValue(player, null);
        }
    }

    public static void OnGameTick()
    {
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
            if (isDrawInterpolated)
                OnAfterGameDraw();
            if (!reflectionInitialized)
                InitializeReflection();
            if (game1Type == null)
                return;

            // 0. Transition loading progress HUD into content-pack phase on tick 1, release Cecil cache + GC,
            //    then dismiss HUD cleanly once Title Screen is rendering.
            if (!startupHudDismissed)
            {
                startupTickCount++;
                if (startupTickCount == 1)
                {
                    SmapiRuntimeHooks.NotifyGameLoopStarted();
                    ModControlStore.FlushReport();
                    MemoryPressureGuard.ForceReclaim("post-mod-load");
                    int count = SmapiRuntimeHooks.LoadedModCount;
                    if (count == 0)
                        SmapiRuntimeHooks.ReportLoadingProgress(0.65f, "正在初始化游戏资源...");
                }
                else if (startupTickCount >= 6)
                {
                    startupHudDismissed = true;
                    ModControlStore.FlushReport();
                    MemoryPressureGuard.ForceReclaim("title-ready");
                    SmapiRuntimeHooks.MarkStartupComplete();
                }
            }
            else
            {
                MemoryPressureGuard.CheckOnTick();
                if ((frameTickCounter & 7) == 0)
                {
                    UpdateTransitionBanner();
                    bool canUnloadTemp = (activeMenuProp?.GetValue(null) == null)
                        && (currentMinigameProp?.GetValue(null) == null)
                        && (currentEventProp?.GetValue(null) == null);
                    MemoryPressureGuard.PollUserPurgeRequest(canUnloadTemp);
                }
            }

            frameTickCounter++;

            // 1. Background resign safety: flush reports cleanly when going background.
            bool resigning = NativeIsResigningActive() != 0;
            if (resigning && !wasResigning)
            {
                ModControlStore.FlushReport();
            }
            wasResigning = resigning;
            if (resigning)
                return;

            // Zero-reflection fast path: check cheap native drawable generation & view-scale atomics first,
            // and only read Game1.graphics / Game1.options via reflection when actually needed.
            int drawableGen = NativeGetDrawableGeneration();
            bool drawableChanged = (drawableGen != lastSyncedDrawableGen);
            if (drawableChanged || startupTickCount == 1 || startupTickCount == 6 || (frameTickCounter & 15) == 0)
            {
                EnsureBackBufferMatchesDrawable(drawableGen);
            }

            // Poll cheap native view-scale config version EVERY frame so preset/slider changes apply on the very next frame!
            if (NativeGetViewScaleConfig(out int preset, out float customZoom, out float customUi, out int ver) != 0)
            {
                bool periodicCheck = drawableChanged || (frameTickCounter & 15) == 0;
                if (ver != lastAppliedViewVersion || periodicCheck)
                {
                    int curMode = gameModeProp?.GetValue(null) is byte gm ? gm : -1;
                    bool enteredGameplay = (curMode == 3 && lastSeenGameMode != 3);
                    lastSeenGameMode = curMode;
                    object? options = GetGameOptions();
                    bool optionsReplaced = options != null && !ReferenceEquals(options, lastAppliedOptionsObj);
                    if (options != null && (ver != lastAppliedViewVersion || enteredGameplay || optionsReplaced))
                    {
                        lastAppliedViewVersion = ver;
                        lastAppliedOptionsObj = options;
                        ApplyViewScalePreset(options, preset, customZoom, customUi, curMode);
                    }
                }
            }

            // 2. Smooth pinch-to-zoom -> Game1.options.zoomLevel (lock-free C atomic fast path)
            if ((frameTickCounter & 1) == 0)
            {
                float zoomDelta = NativeConsumeZoomDelta();
                if (MathF.Abs(zoomDelta) > 0.001f)
                {
                    object? options = GetGameOptions();
                    if (options != null)
                        AdjustZoom(options, zoomDelta);
                }
            }

            // 3. Auto-open iOS keyboard prompt when a Stardew TextBox gains focus (~7.5 Hz)
            if ((frameTickCounter & 7) == 2)
                CheckTextInputSubscriber();

            // 3b. Ensure touch taps immediately exit gamepadControls mode (so the very first tap on Toolbar/UI
            //     always registers cleanly) and auto-unhover on-screen HUD (Toolbar) after finger lift so tooltips
            //     and toolbar hit-state never stay stuck requiring a second tap on blank space.
            SyncTouchCursorLifecycle();

            // 4. Instant joystick override over stale Tap-to-Move + optional Tap-to-Move
            CancelTapToMoveIfJoystickActive();
            bool hasTap = NativePopTap(out float tx, out float ty, out int fingers) != 0;
            bool runAutoAttack = (frameTickCounter & 7) == 4 && NativeGetAutoAttack() != 0;
            if (hasTap || runAutoAttack)
            {
                object? activeMenu = activeMenuProp?.GetValue(null);
                if (activeMenu == null)
                {
                    if (hasTap)
                    {
                        int mode = NativeGetControlMode(); // 0=Hybrid, 1=VirtualPad, 2=TapToMove
                        if (mode != 1 && fingers == 1)
                            TryHandleTapToMove(tx, ty, mode);
                        while (NativePopTap(out tx, out ty, out fingers) != 0)
                        {
                            if (mode != 1 && fingers == 1)
                                TryHandleTapToMove(tx, ty, mode);
                        }
                    }

                    if (runAutoAttack)
                        TryAutoAttackNearbyMonster();
                }
                else if (hasTap)
                {
                    while (NativePopTap(out _, out _, out _) != 0) { }
                }
            }
        }
        catch
        {
            // Never crash the game loop from touch helpers.
        }
    }

    private static void InitializeReflection()
    {
        reflectionInitialized = true;
        Assembly? svAsm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "Stardew Valley", StringComparison.OrdinalIgnoreCase));
        if (svAsm == null)
            return;

        game1Type = svAsm.GetType("StardewValley.Game1");
        if (game1Type == null)
            return;

        game1InstanceField = game1Type.GetField("game1", BindingFlags.Public | BindingFlags.Static);
        graphicsField = game1Type.GetField("graphics", BindingFlags.Public | BindingFlags.Static);
        refreshWindowSettingsMethod = game1Type.GetMethod("refreshWindowSettings", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        setWindowSizeMethod = game1Type.GetMethod("SetWindowSize", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
        // Stardew Valley 1.6+: Game1.options & Game1.keyboardDispatcher are static PROPERTIES (not fields!).
        optionsProp = game1Type.GetProperty("options", BindingFlags.Public | BindingFlags.Static);
        optionsField = game1Type.GetField("options", BindingFlags.Public | BindingFlags.Static);
        forceSnapViewportField = game1Type.GetField("forceSnapOnNextViewportUpdate", BindingFlags.Public | BindingFlags.Static);
        onScreenMenusField = game1Type.GetField("onScreenMenus", BindingFlags.Public | BindingFlags.Static);
        takingMapScreenshotField = game1Type.GetField("takingMapScreenshot", BindingFlags.Public | BindingFlags.Instance);
        lastCursorMotionWasMouseField = game1Type.GetField("lastCursorMotionWasMouse", BindingFlags.Public | BindingFlags.Static);
        lastCursorMotionWasMouseProp = game1Type.GetProperty("lastCursorMotionWasMouse", BindingFlags.Public | BindingFlags.Static);
        Type? clickableMenuType = svAsm.GetType("StardewValley.Menus.IClickableMenu");
        isWithinBoundsMethod = clickableMenuType?.GetMethod("isWithinBounds", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
        performHoverActionMethod = clickableMenuType?.GetMethod("performHoverAction", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);

        Type? gdmType = graphicsField?.FieldType;
        if (gdmType != null)
        {
            gdmIsFullScreenProp = gdmType.GetProperty("IsFullScreen", BindingFlags.Public | BindingFlags.Instance);
            gdmHardwareModeSwitchProp = gdmType.GetProperty("HardwareModeSwitch", BindingFlags.Public | BindingFlags.Instance);
            gdmVsyncProp = gdmType.GetProperty("SynchronizeWithVerticalRetrace", BindingFlags.Public | BindingFlags.Instance);
            gdmPrefWidthProp = gdmType.GetProperty("PreferredBackBufferWidth", BindingFlags.Public | BindingFlags.Instance);
            gdmPrefHeightProp = gdmType.GetProperty("PreferredBackBufferHeight", BindingFlags.Public | BindingFlags.Instance);
            gdmApplyChangesMethod = gdmType.GetMethod("ApplyChanges", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            gdmGraphicsDeviceProp = gdmType.GetProperty("GraphicsDevice", BindingFlags.Public | BindingFlags.Instance);
            Type? gdType = gdmGraphicsDeviceProp?.PropertyType;
            if (gdType != null)
            {
                gdPresentationParamsProp = gdType.GetProperty("PresentationParameters", BindingFlags.Public | BindingFlags.Instance);
                Type? ppType = gdPresentationParamsProp?.PropertyType;
                if (ppType != null)
                {
                    ppBackBufferWidthProp = ppType.GetProperty("BackBufferWidth", BindingFlags.Public | BindingFlags.Instance);
                    ppBackBufferHeightProp = ppType.GetProperty("BackBufferHeight", BindingFlags.Public | BindingFlags.Instance);
                }
            }
        }
        Assembly? mgAsm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "MonoGame.Framework", StringComparison.OrdinalIgnoreCase));
        Type? gtType = mgAsm?.GetType("Microsoft.Xna.Framework.GameTime");
        gameTimeElapsedProp = gtType?.GetProperty("ElapsedGameTime", BindingFlags.Public | BindingFlags.Instance);
        activeMenuProp = game1Type.GetProperty("activeClickableMenu", BindingFlags.Public | BindingFlags.Static);
        playerProp = game1Type.GetProperty("player", BindingFlags.Public | BindingFlags.Static);
        currentLocationProp = game1Type.GetProperty("currentLocation", BindingFlags.Public | BindingFlags.Static);
        viewportField = game1Type.GetField("viewport", BindingFlags.Public | BindingFlags.Static);
        Type? vpRectType = viewportField?.FieldType;
        if (vpRectType != null)
        {
            vpXProp = vpRectType.GetProperty("X", BindingFlags.Public | BindingFlags.Instance);
            vpYProp = vpRectType.GetProperty("Y", BindingFlags.Public | BindingFlags.Instance);
        }
        keyboardDispatcherProp = game1Type.GetProperty("keyboardDispatcher", BindingFlags.Public | BindingFlags.Static);
        keyboardDispatcherField = game1Type.GetField("keyboardDispatcher", BindingFlags.Public | BindingFlags.Static);
        isSavingProp = game1Type.GetProperty("IsSaving", BindingFlags.Public | BindingFlags.Static);
        gameModeProp = game1Type.GetProperty("gameMode", BindingFlags.Public | BindingFlags.Static);
        fadeAlphaProp = game1Type.GetProperty("fadeToBlackAlpha", BindingFlags.Public | BindingFlags.Static);
        currentMinigameProp = game1Type.GetProperty("currentMinigame", BindingFlags.Public | BindingFlags.Static);
        currentEventProp = game1Type.GetProperty("CurrentEvent", BindingFlags.Public | BindingFlags.Static);

        Type? optsType = svAsm.GetType("StardewValley.Options");
        if (optsType != null)
        {
            zoomLevelProp = optsType.GetProperty("desiredBaseZoomLevel", BindingFlags.Public | BindingFlags.Instance);
            spZoomField = optsType.GetField("singlePlayerBaseZoomLevel", BindingFlags.Public | BindingFlags.Instance);
            zoomLevelField = optsType.GetField("baseZoomLevel", BindingFlags.Public | BindingFlags.Instance);
            uiScaleProp = optsType.GetProperty("desiredUIScale", BindingFlags.Public | BindingFlags.Instance);
            spUiScaleField = optsType.GetField("singlePlayerDesiredUIScale", BindingFlags.Public | BindingFlags.Instance);
            uiScaleField = optsType.GetField("baseUIScale", BindingFlags.Public | BindingFlags.Instance);
            effectiveUiScaleProp = optsType.GetProperty("uiScale", BindingFlags.Public | BindingFlags.Instance);
            windowedBorderlessField = optsType.GetField("windowedBorderlessFullscreen", BindingFlags.Public | BindingFlags.Instance);
            fullscreenField = optsType.GetField("fullscreen", BindingFlags.Public | BindingFlags.Instance);
            optionsVsyncField = optsType.GetField("vsyncEnabled", BindingFlags.Public | BindingFlags.Instance);
            gamepadControlsField = optsType.GetField("gamepadControls", BindingFlags.Public | BindingFlags.Instance);
            gamepadControlsProp = optsType.GetProperty("gamepadControls", BindingFlags.Public | BindingFlags.Instance);
        }

        Type? kbType = svAsm.GetType("StardewValley.KeyboardDispatcher");
        if (kbType != null)
            kbSubscriberProp = kbType.GetProperty("Subscriber", BindingFlags.Public | BindingFlags.Instance);

        Type? locType = svAsm.GetType("StardewValley.GameLocation");
        if (locType != null)
        {
            locationCharsField = locType.GetField("characters", BindingFlags.Public | BindingFlags.Instance);
            charsCountProp = locationCharsField?.FieldType.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
        }

        Type? charType = svAsm.GetType("StardewValley.Character");
        if (charType != null)
        {
            characterPosProp = charType.GetProperty("Position", BindingFlags.Public | BindingFlags.Instance);
            faceDirectionMethod = charType.GetMethod("faceDirection", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
            Type? vec2Type = characterPosProp?.PropertyType;
            if (vec2Type != null)
            {
                vec2XField = vec2Type.GetField("X", BindingFlags.Public | BindingFlags.Instance);
                vec2YField = vec2Type.GetField("Y", BindingFlags.Public | BindingFlags.Instance);
                vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });
            }
        }

        Type? farmerType = svAsm.GetType("StardewValley.Farmer");
        if (farmerType != null)
        {
            farmerCurrentToolProp = farmerType.GetProperty("CurrentTool", BindingFlags.Public | BindingFlags.Instance);
            farmerUsingToolProp = farmerType.GetProperty("UsingTool", BindingFlags.Public | BindingFlags.Instance);
            beginUsingToolMethod = farmerType.GetMethod("BeginUsingTool", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            farmerControllerField = farmerType.GetField("controller", BindingFlags.Public | BindingFlags.Instance);
        }

        Type? pfcType = svAsm.GetType("StardewValley.Pathfinding.PathFindController");
        if (pfcType != null)
        {
            pathFindCtor = pfcType.GetConstructors().FirstOrDefault(c =>
            {
                ParameterInfo[] ps = c.GetParameters();
                return ps.Length == 4
                    && ps[0].ParameterType.Name == "Character"
                    && ps[1].ParameterType.Name == "GameLocation"
                    && ps[2].ParameterType.Name == "Point"
                    && ps[3].ParameterType == typeof(int);
            });
            if (pathFindCtor != null)
                pointType = pathFindCtor.GetParameters()[2].ParameterType;
        }
    }

    private static void UpdateTransitionBanner()
    {
        try
        {
            bool isSaving = isSavingProp?.GetValue(null) is bool s && s;
            int mode = gameModeProp?.GetValue(null) is byte m ? m : 3;
            float fadeAlpha = fadeAlphaProp?.GetValue(null) is float fa ? fa : 0f;

            if (isSaving)
            {
                visibleFramesDuringTransition = 0;
                prolongedBlackFrames = 0;
                if (!SmapiRuntimeHooks.InGameTransitionActive)
                    SmapiRuntimeHooks.OnSaveGameStarted();
                return;
            }

            // Loading gameMode (6 = loadingMode, 2 = newGameMode, 1 = loadScreenGameMode) keeps transition HUD visible.
            bool inLoadingMode = (mode == 1 || mode == 2 || mode == 6);
            bool screenIsBlack = fadeAlpha >= 0.96f;

            if (SmapiRuntimeHooks.InGameTransitionActive)
            {
                if (!inLoadingMode && (mode == 0 || fadeAlpha < 0.85f))
                {
                    visibleFramesDuringTransition++;
                    if (visibleFramesDuringTransition >= 3)
                    {
                        visibleFramesDuringTransition = 0;
                        prolongedBlackFrames = 0;
                        SmapiRuntimeHooks.EndInGameTransition();
                    }
                }
                else
                {
                    visibleFramesDuringTransition = 0;
                }
                return;
            }

            // Fallback safety net: if the game sits on a solid black fade for > ~2.5s during overnight/warp/init,
            // surface a live progress banner so it never looks frozen/black-screened.
            if (inLoadingMode || (mode == 3 && screenIsBlack))
            {
                prolongedBlackFrames++;
                if (prolongedBlackFrames >= 18)
                {
                    prolongedBlackFrames = 0;
                    SmapiRuntimeHooks.BeginInGameTransition(0.50f, "正在切换场景与加载模组...");
                }
            }
            else
            {
                prolongedBlackFrames = 0;
            }
        }
        catch { }
    }

    private static void EnsureBackBufferMatchesDrawable(int drawableGen)
    {
        if (isSyncingBackBuffer)
            return;
        try
        {
            NativeGetDrawableSize(out int dw, out int dh);
            if (dw < 320 || dh < 240)
                return;

            object? graphics = graphicsField?.GetValue(null);
            object? g1 = game1InstanceField?.GetValue(null);
            object? options = GetGameOptions();
            if (graphics == null || g1 == null || options == null)
                return;

            if (isSavingProp?.GetValue(null) is bool saving && saving)
                return;
            if (takingMapScreenshotField?.GetValue(g1) is bool takingShot && takingShot)
                return;

            object? gd = gdmGraphicsDeviceProp?.GetValue(graphics);
            object? pp = gd != null ? gdPresentationParamsProp?.GetValue(gd) : null;
            if (gd == null || pp == null)
                return;

            int prefW = gdmPrefWidthProp?.GetValue(graphics) is int pw ? pw : 0;
            int prefH = gdmPrefHeightProp?.GetValue(graphics) is int ph ? ph : 0;
            int bbW = ppBackBufferWidthProp?.GetValue(pp) is int bw ? bw : 0;
            int bbH = ppBackBufferHeightProp?.GetValue(pp) is int bh ? bh : 0;
            bool isFs = gdmIsFullScreenProp?.GetValue(graphics) is bool fs && fs;

            lastSyncedDrawableGen = drawableGen;

            if (prefW == dw && prefH == dh && bbW == dw && bbH == dh && isFs)
                return;

            isSyncingBackBuffer = true;
            try
            {
                windowedBorderlessField?.SetValue(options, true);
                fullscreenField?.SetValue(options, false);
                gdmHardwareModeSwitchProp?.SetValue(graphics, false);
                gdmIsFullScreenProp?.SetValue(graphics, true);
                gdmPrefWidthProp?.SetValue(graphics, dw);
                gdmPrefHeightProp?.SetValue(graphics, dh);
                gdmApplyChangesMethod?.Invoke(graphics, null);

                if (setWindowSizeMethod != null)
                    setWindowSizeMethod.Invoke(g1, new object[] { dw, dh });
                else
                    refreshWindowSettingsMethod?.Invoke(g1, null);

                lastAppliedViewVersion = -1;
                Console.WriteLine($"[SVMono.Display] Synced BackBuffer/Viewport ({prefW}x{prefH}, bb={bbW}x{bbH}, fs={isFs}) -> {dw}x{dh}");
            }
            finally
            {
                isSyncingBackBuffer = false;
            }
        }
        catch
        {
            isSyncingBackBuffer = false;
        }
    }

    private static void ApplyViewScalePreset(object options, int preset, float customZoom, float customUi, int gameMode)
    {
        try
        {
            NativeGetDrawableSize(out _, out int dh);
            if (dh < 480) dh = 880;
            // Normalize against 880p (2x Retina on iPhone Pro Max) so every preset feels consistent
            // across 760p, 2x (880p), and 3x (1320p) without clipping Character Creation or menus.
            float ratio = dh / 880.0f;

            float targetZoom;
            float targetUi;
            switch (preset)
            {
                case 1: // 近景大界面（角色与按钮最大）
                    targetZoom = 1.35f * ratio;
                    targetUi = 1.15f * ratio;
                    break;
                case 2: // 标准掌机比例（均衡清晰，匹配 UI=Zoom 免 uiScreen 离屏渲染）
                    targetZoom = 1.15f * ratio;
                    targetUi = targetZoom;
                    break;
                case 3: // 宽广视野 / 适中界面
                    targetZoom = 0.85f * ratio;
                    targetUi = 0.85f * ratio;
                    break;
                case 4: // 极广全景 / PC 小界面
                    targetZoom = 0.75f * ratio;
                    targetUi = 0.75f * ratio;
                    break;
                case 5: // 自定义滑块
                    targetZoom = customZoom;
                    targetUi = customUi;
                    break;
                default: // 0: 自动适配（推荐 — 2x 严格 1.00x 直出免双 FBO & 免 LinearClamp 模糊；3x 匹配 1.50x 免 uiScreen FBO）
                    if (dh >= 820 && dh <= 960)
                    {
                        targetZoom = 1.00f;
                        targetUi = 1.00f;
                    }
                    else if (dh < 820)
                    {
                        targetZoom = 1.00f;
                        targetUi = 0.90f;
                    }
                    else
                    {
                        targetZoom = 1.00f * ratio;
                        targetUi = 1.00f * ratio;
                    }
                    break;
            }

            // Clamp safely within Stardew Valley 1.6 valid bounds (0.75..2.00 zoom, 0.75..1.50 UI).
            // Ensure at least ~820 logical vertical UI pixels on Title/Character Creation so menus never clip.
            float maxSafeUi = Math.Clamp(dh / 820.0f, 0.75f, 1.50f);
            if (preset == 0 && targetUi > maxSafeUi)
                targetUi = maxSafeUi;

            targetZoom = Math.Clamp(MathF.Round(targetZoom * 20f) / 20f, 0.75f, 2.00f);
            targetUi = Math.Clamp(MathF.Round(targetUi * 20f) / 20f, 0.75f, 1.50f);

            // Write singlePlayer*, desired*, AND base* fields so Stardew applies instantaneously on the very next frame!
            // Note: Stardew's Options.get_desiredUIScale() forces 1.0f when gameMode != 3 (Title Screen),
            // so baseUIScale is synced to targetUi in Gameplay (mode 3) and 1.0f on Title Screen.
            spZoomField?.SetValue(options, targetZoom);
            SetFloat(options, zoomLevelProp, zoomLevelField, targetZoom);
            zoomLevelField?.SetValue(options, targetZoom);

            spUiScaleField?.SetValue(options, targetUi);
            if (uiScaleProp != null && uiScaleProp.CanWrite)
                uiScaleProp.SetValue(options, targetUi);
            uiScaleField?.SetValue(options, gameMode == 3 ? targetUi : 1.0f);

            forceSnapViewportField?.SetValue(null, true);

            // Trigger immediate viewport & menu layout refresh right now.
            object? g1 = game1InstanceField?.GetValue(null);
            if (g1 != null)
                refreshWindowSettingsMethod?.Invoke(g1, null);

            Console.WriteLine($"[SVMono.ViewScale] Applied preset={preset} zoom={targetZoom:F2} ui={targetUi:F2} (dh={dh}, mode={gameMode})");
        }
        catch { }
    }

    private static object? GetGameOptions()
        => optionsProp?.GetValue(null) ?? optionsField?.GetValue(null);

    private static object? GetKeyboardDispatcher()
        => keyboardDispatcherProp?.GetValue(null) ?? keyboardDispatcherField?.GetValue(null);

    private static void AdjustZoom(object options, float delta)
    {
        float cur = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
        float next = Math.Clamp(cur + delta, 0.75f, 2.0f);
        spZoomField?.SetValue(options, next);
        SetFloat(options, zoomLevelProp, zoomLevelField, next);
    }

    private static void CheckTextInputSubscriber()
    {
        if (kbSubscriberProp == null)
            return;
        object? dispatcher = GetKeyboardDispatcher();
        if (dispatcher == null)
            return;
        object? sub = kbSubscriberProp.GetValue(dispatcher);
        if (!ReferenceEquals(sub, lastTextSubscriber))
        {
            lastTextSubscriber = sub;
            if (sub != null)
            {
                string initial = "";
                try
                {
                    PropertyInfo? textProp = sub.GetType().GetProperty("Text", BindingFlags.Public | BindingFlags.Instance);
                    if (textProp?.GetValue(sub) is string s)
                        initial = s;
                }
                catch { }
                NativePromptTextInput("输入文本", initial);
            }
        }
    }

    private static void TryHandleTapToMove(float screenX, float screenY, int controlMode)
    {
        if (NativeIsMovementActive() != 0)
            return;
        int curMode = gameModeProp?.GetValue(null) is byte gm ? gm : -1;
        if (curMode != 3)
            return;
        if (currentEventProp?.GetValue(null) != null || currentMinigameProp?.GetValue(null) != null)
            return;

        object? player = playerProp?.GetValue(null);
        object? location = currentLocationProp?.GetValue(null);
        object? viewport = viewportField?.GetValue(null);
        object? options = GetGameOptions();
        if (player == null || location == null || viewport == null || options == null)
            return;

        // Never override an active tool swing / interaction with Tap-to-Move!
        if (farmerUsingToolProp?.GetValue(player) is true)
            return;

        // Ignore taps inside on-screen HUD menus (bottom Hotbar / top-right Clock / Journal / Energy)
        // so tapping items or HUD icons never triggers unintended pathfinding.
        if (onScreenMenusField?.GetValue(null) is System.Collections.IEnumerable hudMenus && isWithinBoundsMethod != null)
        {
            float uiScale = GetFloat(options, effectiveUiScaleProp, uiScaleField, 1.0f);
            if (uiScale <= 0.1f) uiScale = 1.0f;
            int uiX = (int)(screenX / uiScale);
            int uiY = (int)(screenY / uiScale);
            foreach (object? menu in hudMenus)
            {
                if (menu != null && isWithinBoundsMethod.Invoke(menu, new object[] { uiX, uiY }) is true)
                    return;
            }
        }

        // Convert screen pixel coordinates to world tile via Game1.viewport + zoomLevel.
        float zoom = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
        if (zoom <= 0.1f) zoom = 1.0f;

        int vpX = vpXProp?.GetValue(viewport) is int vx ? vx : 0;
        int vpY = vpYProp?.GetValue(viewport) is int vy ? vy : 0;

        int worldX = (int)(screenX / zoom) + vpX;
        int worldY = (int)(screenY / zoom) + vpY;
        int tileX = worldX / 64;
        int tileY = worldY / 64;

        // In Hybrid mode (0), NEVER override clicks within the player's 2.2-tile tool/interaction reach
        // so tapping crops, chests, doors, NPCs, beds, or trees stays a pure left-click!
        if (characterPosProp != null && vec2XField != null && vec2YField != null)
        {
            object? pPos = characterPosProp.GetValue(player);
            if (pPos != null)
            {
                float pTileX = (vec2XField.GetValue(pPos) is float fx ? fx : 0f) / 64f + 0.5f;
                float pTileY = (vec2YField.GetValue(pPos) is float fy ? fy : 0f) / 64f + 0.5f;
                float dx = tileX - pTileX;
                float dy = tileY - pTileY;
                float minDist = (controlMode == 0) ? 2.2f : 1.1f;
                if (dx * dx + dy * dy <= minDist * minDist)
                    return;
            }
        }

        // Assign PathFindController on player.controller if tile is within reasonable range and not already adjacent.
        if (pathFindCtor == null || pointType == null)
            return;

        object? targetPoint = Activator.CreateInstance(pointType, tileX, tileY);
        if (targetPoint == null)
            return;

        object? controller = pathFindCtor.Invoke(new[] { player, location, targetPoint, (object)2 });
        farmerControllerField?.SetValue(player, controller);
    }

    private static void TryAutoAttackNearbyMonster()
    {
        if (autoAttackCooldown > 0)
        {
            autoAttackCooldown--;
            return;
        }

        if (locationCharsField == null || characterPosProp == null || vec2XField == null || vec2YField == null)
            return;

        object? location = currentLocationProp?.GetValue(null);
        if (location == null)
            return;

        object? charsObj = locationCharsField.GetValue(location);
        if (charsObj is not System.Collections.IEnumerable chars)
            return;

        // Fast-path skip when location has 0 characters (most indoor rooms & empty maps).
        if (charsCountProp?.GetValue(charsObj) is int cnt && cnt == 0)
            return;

        // Only swing if player is actually holding a MeleeWeapon — skip all NPC iteration otherwise!
        object? player = playerProp?.GetValue(null);
        if (player == null)
            return;

        object? tool = farmerCurrentToolProp?.GetValue(player);
        if (tool == null || !tool.GetType().Name.Contains("MeleeWeapon", StringComparison.Ordinal))
            return;

        object? pPos = characterPosProp.GetValue(player);
        if (pPos == null)
            return;

        float px = vec2XField.GetValue(pPos) is float fx ? fx : 0f;
        float py = vec2YField.GetValue(pPos) is float fy ? fy : 0f;

        foreach (object? npc in chars)
        {
            if (npc == null) continue;
            if (!(npc.GetType().Namespace?.Contains("Monsters", StringComparison.Ordinal) ?? false))
                continue;

            object? mPos = characterPosProp.GetValue(npc);
            if (mPos == null) continue;
            float mx = vec2XField.GetValue(mPos) is float mfx ? mfx : 0f;
            float my = vec2YField.GetValue(mPos) is float mfy ? mfy : 0f;

            float dx = mx - px;
            float dy = my - py;
            if (dx * dx + dy * dy < 115f * 115f)
            {
                int dir = MathF.Abs(dx) > MathF.Abs(dy) ? (dx > 0 ? 1 : 3) : (dy > 0 ? 2 : 0);
                faceDirectionMethod?.Invoke(player, new object[] { dir });
                beginUsingToolMethod?.Invoke(player, null);
                autoAttackCooldown = 2; // 2 * 8 ticks = ~16 frames cooldown
                break;
            }
        }
    }

    private static void SyncTouchCursorLifecycle()
    {
        int downGen = NativeGetTouchDownGeneration();
        if (downGen != lastSeenTouchDownGen)
        {
            lastSeenTouchDownGen = downGen;
            pendingToolbarUnhoverTicks = 0;

            object? opts = GetGameOptions();
            if (opts != null && GetBool(opts, gamepadControlsProp, gamepadControlsField))
            {
                SetBool(opts, gamepadControlsProp, gamepadControlsField, false);
            }
            SetStaticBool(lastCursorMotionWasMouseProp, lastCursorMotionWasMouseField, true);
        }

        int upGen = NativeGetTouchUpGeneration();
        if (upGen != lastSeenTouchUpGen)
        {
            lastSeenTouchUpGen = upGen;
            // Wait 1 full logic tick after finger lift so Game1.Update sees the clean ButtonState.Released
            // transition at the exact tap location before parking the cursor off the Toolbar.
            pendingToolbarUnhoverTicks = 2;
        }

        if (pendingToolbarUnhoverTicks > 0)
        {
            pendingToolbarUnhoverTicks--;
            if (pendingToolbarUnhoverTicks == 0 && NativeGetActiveFingerCount() == 0)
            {
                TryUnhoverOnScreenMenusAfterTouch();
            }
        }
    }

    private static void TryUnhoverOnScreenMenusAfterTouch()
    {
        if (activeMenuProp?.GetValue(null) != null)
            return;
        int curMode = gameModeProp?.GetValue(null) is byte gm ? gm : -1;
        if (curMode != 3)
            return;
        object? options = GetGameOptions();
        if (options == null || GetBool(options, gamepadControlsProp, gamepadControlsField))
            return;
        if (onScreenMenusField?.GetValue(null) is not System.Collections.IEnumerable hudMenus || isWithinBoundsMethod == null)
            return;

        NativeGetMousePos(out int mx, out int my);
        float uiScale = GetFloat(options, effectiveUiScaleProp, uiScaleField, 1.0f);
        if (uiScale <= 0.1f) uiScale = 1.0f;
        int uiX = (int)(mx / uiScale);
        int uiY = (int)(my / uiScale);

        bool overHud = false;
        foreach (object? menu in hudMenus)
        {
            if (menu != null && isWithinBoundsMethod.Invoke(menu, new object[] { uiX, uiY }) is true)
            {
                overHud = true;
                break;
            }
        }
        if (!overHud)
            return;

        NativeParkMouseCursor();
        if (performHoverActionMethod != null)
        {
            foreach (object? menu in hudMenus)
            {
                if (menu != null)
                {
                    try { performHoverActionMethod.Invoke(menu, new object[] { -100, -100 }); }
                    catch { }
                }
            }
        }
    }

    private static bool GetBool(object obj, PropertyInfo? prop, FieldInfo? field)
    {
        object? val = prop != null ? prop.GetValue(obj) : field?.GetValue(obj);
        return val is bool b && b;
    }

    private static void SetBool(object obj, PropertyInfo? prop, FieldInfo? field, bool val)
    {
        if (prop != null && prop.CanWrite) prop.SetValue(obj, val);
        else field?.SetValue(obj, val);
    }

    private static void SetStaticBool(PropertyInfo? prop, FieldInfo? field, bool val)
    {
        if (prop != null && prop.CanWrite) prop.SetValue(null, val);
        else field?.SetValue(null, val);
    }

    private static float GetFloat(object obj, PropertyInfo? prop, FieldInfo? field, float fallback)
    {
        object? val = prop != null ? prop.GetValue(obj) : field?.GetValue(obj);
        return val != null ? Convert.ToSingle(val) : fallback;
    }

    private static void SetFloat(object obj, PropertyInfo? prop, FieldInfo? field, float val)
    {
        if (prop != null && prop.CanWrite) prop.SetValue(obj, val);
        else field?.SetValue(obj, val);
    }
}
