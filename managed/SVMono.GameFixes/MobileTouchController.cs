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

    [DllImport("__Internal", EntryPoint = "sv_touch_get_view_scale_version")]
    private static extern int NativeGetViewScaleVersion();

    [DllImport("__Internal", EntryPoint = "sv_touch_sync_view_scale_from_game")]
    private static extern int NativeSyncViewScaleFromGame(int preset, float customZoom, float customUi);

    [DllImport("__Internal", EntryPoint = "sv_input_consume_frame_latches")]
    private static extern void NativeConsumeFrameLatches();

    [DllImport("__Internal", EntryPoint = "sv_touch_is_movement_active")]
    private static extern int NativeIsMovementActive();

    [DllImport("__Internal", EntryPoint = "sv_touch_get_target_fps_mode")]
    private static extern int NativeGetTargetFpsMode();

    [DllImport("__Internal", EntryPoint = "sv_sdl_get_effective_target_fps")]
    private static extern int NativeGetEffectiveTargetFps();

    [DllImport("__Internal", EntryPoint = "sv_sdl_sleep_us")]
    private static extern void NativeSleepUs(int microseconds);

    [DllImport("__Internal", EntryPoint = "sv_sdl_consume_frame_paced")]
    private static extern int NativeConsumeFramePaced();

    [DllImport("__Internal", EntryPoint = "sv_sdl_consume_modal_resumed")]
    private static extern int NativeConsumeModalResumed();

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

    [DllImport("__Internal", EntryPoint = "sv_touch_set_menu_active")]
    private static extern void NativeSetMenuActive(int active);

    [DllImport("__Internal", EntryPoint = "sv_touch_consume_smart_right_tap")]
    private static extern int NativeConsumeSmartRightTap(out int x, out int y);

    [DllImport("__Internal", EntryPoint = "sv_touch_rewrite_latched_right_to_left")]
    private static extern void NativeRewriteLatchedRightToLeft();

    private const long Ticks60Hz = 166_667L;
    private const long Ticks120Hz = 83_333L;

    private static bool reflectionInitialized;
    private static int lastAppliedViewVersion = -1;
    private static int cachedViewPreset;
    private static float cachedCustomZoom = 1.15f;
    private static float cachedCustomUi = 1.00f;
    private static bool hasCachedViewScale;
    private static float expectedAppliedZoom = -1f;
    private static float expectedAppliedUi = -1f;
    private static int appliedViewScaleGameMode = -1;
    private static bool wasSavingForView;
    private static int pendingPinchSaveTicks;
    private static float pendingPinchZoom = 1.00f;
    private static int lastZoomTapDownGen = -1;
    private static int lastZoomTapUpGen = -1;
    private static int recentTapCooldown;
    private static int lastSeenGameMode = -1;
    private static object? lastAppliedOptionsObj;
    private static int lastSyncedDrawableGen = -1;
    private static bool isSyncingBackBuffer;
    private static int appliedTargetFpsMode = -1;
    private static int appliedEffectiveFps = -1;
    private static long vsyncDebtTicks;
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
    private static FieldInfo? zoomButtonsField;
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
    private static Func<byte>? getGameModeFast;
    private static Func<object?>? getActiveMenuFast;
    private static Func<object?>? getCurrentLocationFast;
    private static Func<object?>? getPlayerFast;
    private static Func<object?>? getCurrentMinigameFast;
    private static Func<object?>? getCurrentEventFast;
    private static Func<object?>? getOptionsFast;
    private static Func<bool>? getIsSavingFast;
    private static Func<float>? getFadeAlphaFast;
    private static Func<object, TimeSpan>? getGameTimeElapsedFast;
    private static Action<object, TimeSpan>? setGameTimeElapsedFast;
    private static object? lastTextSubscriber;
    private static int autoAttackCooldown;
    private static int frameTickCounter;
    private static FieldInfo? gameMenuCurrentTabField;
    private static FieldInfo? gameMenuPagesField;
    private static FieldInfo? gameMenuTabsField;
    private static MethodInfo? getChildMenuMethod;
    private static Type? menuWithInventoryType;
    private static MethodInfo? invGetPosOfClickMethod;
    private static MethodInfo? invGetItemAtMethod;
    private static MethodInfo? ccContainsPointMethod;
    private static readonly Dictionary<Type, bool> itemStackMenuTypeCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> inventoryMenuFieldsCache = new();
    private static readonly Dictionary<Type, MethodInfo?> containsPointCache = new();
    private static int lastReportedMenuActive = -1;
    private static int visibleFramesDuringTransition;
    private static int prolongedBlackFrames;
    private static bool wasResigning;
    private static int startupTickCount;
    private static bool startupHudDismissed;

    private static readonly Action<int> NativeSleepDelegate = NativeSleepUs;

    /// <summary>
    /// Called by patched MonoGame Game.Tick() instead of Sleep(1) + SpinWait(1).
    /// Eliminates ~4 ms/frame busy-spinning while keeping exact 1.000x game timing under CADisplayLink VSync.
    /// </summary>
    public static void WaitForNextTick(
        ref TimeSpan accumulatedElapsedTime,
        TimeSpan targetElapsedTime,
        System.Diagnostics.Stopwatch gameTimer,
        ref long previousTicks)
    {
        if (!OperatingSystem.IsIOS())
        {
            while (accumulatedElapsedTime < targetElapsedTime)
            {
                long cur = gameTimer.Elapsed.Ticks;
                accumulatedElapsedTime += TimeSpan.FromTicks(cur - previousTicks);
                previousTicks = cur;
                if (accumulatedElapsedTime < targetElapsedTime)
                    Thread.Sleep(1);
            }
            return;
        }

        if (TryConsumeModalResumeReset(ref accumulatedElapsedTime, targetElapsedTime, gameTimer, ref previousTicks))
            return;

        bool hwPaced = NativeConsumeFramePaced() != 0;
        WaitForNextTickCore(
            ref accumulatedElapsedTime,
            targetElapsedTime,
            gameTimer,
            null,
            ref previousTicks,
            hwPaced,
            NativeSleepDelegate,
            ref vsyncDebtTicks);

        TryConsumeModalResumeReset(ref accumulatedElapsedTime, targetElapsedTime, gameTimer, ref previousTicks);
    }

    private static bool TryConsumeModalResumeReset(
        ref TimeSpan accumulatedElapsedTime,
        TimeSpan targetElapsedTime,
        System.Diagnostics.Stopwatch gameTimer,
        ref long previousTicks)
    {
        if (NativeConsumeModalResumed() == 0)
            return false;
        previousTicks = gameTimer.Elapsed.Ticks;
        accumulatedElapsedTime = targetElapsedTime;
        vsyncDebtTicks = 0;
        return true;
    }

    public static void WaitForNextTickCore(
        ref TimeSpan accumulatedElapsedTime,
        TimeSpan targetElapsedTime,
        System.Diagnostics.Stopwatch? gameTimer,
        Func<long>? testClockTicks,
        ref long previousTicks,
        bool hwPaced,
        Action<int> sleepUs,
        ref long debtTicks)
    {
        long targetTicks = targetElapsedTime.Ticks;
        if (targetTicks <= 0)
            return;

        AdvanceClock(ref accumulatedElapsedTime, gameTimer, testClockTicks, ref previousTicks);
        PayVsyncDebt(ref accumulatedElapsedTime, targetTicks, ref debtTicks);

        long remaining = targetTicks - accumulatedElapsedTime.Ticks;
        if (remaining <= 0)
            return;

        const long HwVsyncSnapMaxTicks = 22_000L;   // 2.2 ms DisplayLink wakeup jitter tolerance
        const long SoftSleepSnapMaxTicks = 15_000L; // 1.5 ms kernel nanosleep remainder tolerance
        const long MaxDebtTicks = 40_000L;          // 4.0 ms strict ceiling prevents cumulative speed drift

        if (hwPaced && remaining <= HwVsyncSnapMaxTicks && debtTicks + remaining <= MaxDebtTicks)
        {
            accumulatedElapsedTime = targetElapsedTime;
            debtTicks += remaining;
            return;
        }

        for (int iter = 0; iter < 16; iter++)
        {
            remaining = targetTicks - accumulatedElapsedTime.Ticks;
            if (remaining <= 0)
                return;

            if (remaining <= SoftSleepSnapMaxTicks && debtTicks + remaining <= MaxDebtTicks)
            {
                accumulatedElapsedTime = targetElapsedTime;
                debtTicks += remaining;
                return;
            }

            long sleepMicros = (remaining / 10L) - 800L;
            if (sleepMicros < 250L)
                sleepMicros = Math.Max(150L, remaining / 10L);
            if (sleepMicros > 50_000L)
                sleepMicros = 50_000L;

            sleepUs((int)sleepMicros);
            AdvanceClock(ref accumulatedElapsedTime, gameTimer, testClockTicks, ref previousTicks);
            PayVsyncDebt(ref accumulatedElapsedTime, targetTicks, ref debtTicks);
        }
    }

    private static void AdvanceClock(
        ref TimeSpan accumulatedElapsedTime,
        System.Diagnostics.Stopwatch? gameTimer,
        Func<long>? testClockTicks,
        ref long previousTicks)
    {
        long cur = testClockTicks != null ? testClockTicks() : (gameTimer != null ? gameTimer.Elapsed.Ticks : previousTicks);
        long delta = cur - previousTicks;
        if (delta > 0)
            accumulatedElapsedTime += TimeSpan.FromTicks(delta);
        previousTicks = cur;
    }

    private static void PayVsyncDebt(ref TimeSpan accumulatedElapsedTime, long targetTicks, ref long debtTicks)
    {
        if (debtTicks <= 0 || accumulatedElapsedTime.Ticks <= targetTicks)
            return;
        long pay = Math.Min(debtTicks, accumulatedElapsedTime.Ticks - targetTicks);
        accumulatedElapsedTime -= TimeSpan.FromTicks(pay);
        debtTicks -= pay;
    }

    private static int ReadGameModeFast()
    {
        if (getGameModeFast != null) return getGameModeFast();
        return gameModeProp?.GetValue(null) is byte gm ? gm : -1;
    }

    /// <summary>
    /// Patched at the entry of GameRunner.Update(GameTime).
    /// Manages live 30/40/60/120 FPS modes (60Hz exact-speed logic + VSync Draw pacing)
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

            int effectiveFps = NativeGetEffectiveTargetFps();
            if (effectiveFps != appliedEffectiveFps && gameRunner != null)
            {
                ApplyEffectiveTargetFps(gameRunner, effectiveFps);
            }

            if (appliedTargetFpsMode == 1)
            {
                long elapsedTicks = Ticks120Hz;
                if (gameTime != null)
                {
                    if (getGameTimeElapsedFast != null)
                    {
                        elapsedTicks = Math.Clamp(getGameTimeElapsedFast(gameTime).Ticks, 40_000L, 333_334L);
                    }
                    else if (gameTimeElapsedProp?.GetValue(gameTime) is TimeSpan ts)
                    {
                        elapsedTicks = Math.Clamp(ts.Ticks, 40_000L, 333_334L);
                    }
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
                if (gameTime != null)
                {
                    TimeSpan step60 = TimeSpan.FromTicks(Ticks60Hz);
                    if (setGameTimeElapsedFast != null)
                        setGameTimeElapsedFast(gameTime, step60);
                    else if (gameTimeElapsedProp != null && gameTimeElapsedProp.CanWrite)
                        gameTimeElapsedProp.SetValue(gameTime, step60);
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
                int curMode = ReadGameModeFast();
                object? activeMenu = getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null);
                object? curEvent = getCurrentEventFast != null ? getCurrentEventFast() : currentEventProp?.GetValue(null);
                object? curMinigame = getCurrentMinigameFast != null ? getCurrentMinigameFast() : currentMinigameProp?.GetValue(null);
                if (curMode == 3 && activeMenu == null && curEvent == null && curMinigame == null)
                {
                    object? loc = getCurrentLocationFast != null ? getCurrentLocationFast() : currentLocationProp?.GetValue(null);
                    object? player = getPlayerFast != null ? getPlayerFast() : playerProp?.GetValue(null);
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
        CompatGraphicsShims.PrepareDrawablePresent();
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

    private static void ApplyEffectiveTargetFps(object gameRunner, int effectiveFps)
    {
        try
        {
            bool enable120 = (effectiveFps >= 90);
            int nextMode = enable120 ? 1 : (effectiveFps <= 32 ? 3 : (effectiveFps <= 45 ? 2 : 0));
            bool stepChanged = (appliedTargetFpsMode < 0) || ((appliedTargetFpsMode == 1) != enable120);

            if (stepChanged)
            {
                Type grType = gameRunner.GetType();
                gameTargetElapsedProp ??= grType.GetProperty("TargetElapsedTime", BindingFlags.Public | BindingFlags.Instance);
                gameFixedTimeStepProp ??= grType.GetProperty("IsFixedTimeStep", BindingFlags.Public | BindingFlags.Instance);
                if (gameTargetElapsedProp == null)
                    return;

                gameFixedTimeStepProp?.SetValue(gameRunner, true);
                gameTargetElapsedProp.SetValue(gameRunner, TimeSpan.FromTicks(enable120 ? Ticks120Hz : Ticks60Hz));

                object? options = GetGameOptions();
                if (options != null && optionsVsyncField != null)
                    optionsVsyncField.SetValue(options, !enable120);
                object? graphics = graphicsField?.GetValue(null);
                if (graphics != null && gdmVsyncProp != null && gdmVsyncProp.CanWrite)
                    gdmVsyncProp.SetValue(graphics, !enable120);
            }

            appliedTargetFpsMode = nextMode;
            appliedEffectiveFps = effectiveFps;
            logicAccumTicks = 0;
            sawHalfFrameRecently = 0;
            hasPrevSnapshot = false;
            hasInterpPair = false;
            Console.WriteLine(enable120
                ? "[SVMono.FPS] Applied effective FPS -> 120 FPS (60Hz logic + 120Hz interpolated draw)"
                : $"[SVMono.FPS] Applied effective FPS -> {effectiveFps} FPS (60Hz logic + {effectiveFps}Hz DisplayLink VSync)");
        }
        catch { }
    }

    private static void CapturePreUpdateSnapshot()
    {
        hasPrevSnapshot = false;
        if (ReadGameModeFast() != 3)
            return;
        if ((getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null)) != null)
            return;
        object? loc = getCurrentLocationFast != null ? getCurrentLocationFast() : currentLocationProp?.GetValue(null);
        object? player = getPlayerFast != null ? getPlayerFast() : playerProp?.GetValue(null);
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
        object? loc = getCurrentLocationFast != null ? getCurrentLocationFast() : currentLocationProp?.GetValue(null);
        object? player = getPlayerFast != null ? getPlayerFast() : playerProp?.GetValue(null);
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
                if ((frameTickCounter & 15) == 0)
                {
                    UpdateTransitionBanner();
                    bool canUnloadTemp = ((getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null)) == null)
                        && ((getCurrentMinigameFast != null ? getCurrentMinigameFast() : currentMinigameProp?.GetValue(null)) == null)
                        && ((getCurrentEventFast != null ? getCurrentEventFast() : currentEventProp?.GetValue(null)) == null);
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

            // Zero-reflection, lock-free fast path: read single atomic ints first; only inspect
            // Game1.graphics / Game1.options or acquire g_input_lock when versions actually change.
            int drawableGen = NativeGetDrawableGeneration();
            bool drawableChanged = (drawableGen != lastSyncedDrawableGen);
            if (drawableChanged || startupTickCount == 1 || startupTickCount == 6 || (frameTickCounter & 63) == 0)
            {
                EnsureBackBufferMatchesDrawable(drawableGen);
            }

            int ver = NativeGetViewScaleVersion();
            bool versionChanged = (ver != lastAppliedViewVersion) || !hasCachedViewScale;
            int curMode = ReadGameModeFast();
            bool isSavingNow = getIsSavingFast != null ? getIsSavingFast() : (isSavingProp?.GetValue(null) is bool s && s);
            bool saveJustFinished = wasSavingForView && !isSavingNow;
            wasSavingForView = isSavingNow;
            bool enteredGameplay = (curMode == 3 && lastSeenGameMode != 3);
            bool modeNeedsUiSync = (curMode == 3 && appliedViewScaleGameMode != 3);
            lastSeenGameMode = curMode;

            if (versionChanged || drawableChanged || enteredGameplay || modeNeedsUiSync || saveJustFinished || (frameTickCounter & 15) == 0)
            {
                if (versionChanged && NativeGetViewScaleConfig(out int p, out float cz, out float cu, out int cfgVer) != 0)
                {
                    cachedViewPreset = p;
                    cachedCustomZoom = cz;
                    cachedCustomUi = cu;
                    ver = cfgVer;
                    hasCachedViewScale = true;
                }
                if (hasCachedViewScale)
                {
                    object? options = GetGameOptions();
                    bool optionsReplaced = options != null && !ReferenceEquals(options, lastAppliedOptionsObj);
                    if (options != null && (ver != lastAppliedViewVersion || enteredGameplay || modeNeedsUiSync || optionsReplaced || saveJustFinished))
                    {
                        lastAppliedViewVersion = ver;
                        lastAppliedOptionsObj = options;
                        pendingPinchSaveTicks = 0;
                        ApplyViewScalePreset(options, cachedViewPreset, cachedCustomZoom, cachedCustomUi, curMode);
                    }
                    else if (options != null && curMode == 3 && pendingPinchSaveTicks == 0 && (frameTickCounter & 15) == 0)
                    {
                        float actualZoom = ReadRawOptionFloat(options, spZoomField, zoomLevelProp, zoomLevelField, 1.0f);
                        float actualUi = ReadRawOptionFloat(options, spUiScaleField, uiScaleProp, uiScaleField, 1.0f);
                        object? activeMenu = getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null);
                        bool inGameMenuOptions = activeMenu != null && string.Equals(activeMenu.GetType().Name, "GameMenu", StringComparison.Ordinal);

                        int curDownGen = NativeGetTouchDownGeneration();
                        int curUpGen = NativeGetTouchUpGeneration();
                        if (curDownGen != lastZoomTapDownGen || curUpGen != lastZoomTapUpGen)
                        {
                            lastZoomTapDownGen = curDownGen;
                            lastZoomTapUpGen = curUpGen;
                            recentTapCooldown = 2;
                        }
                        else if (recentTapCooldown > 0)
                        {
                            recentTapCooldown--;
                        }
                        bool zoomBtnsEnabled = zoomButtonsField != null && zoomButtonsField.GetValue(options) is bool zb && zb;
                        bool hudBtnTap = zoomBtnsEnabled && recentTapCooldown > 0 && activeMenu == null;
                        bool isTransition = isSavingNow || SmapiRuntimeHooks.InGameTransitionActive;

                        ViewScaleSyncAction driftAction = EvaluateViewScaleDrift(
                            actualZoom, actualUi, expectedAppliedZoom, expectedAppliedUi,
                            inGameMenuOptions, hudBtnTap, isTransition, curMode);

                        if (driftAction == ViewScaleSyncAction.AdoptFromGame)
                        {
                            PersistViewScaleToNativeAndDisk(actualZoom, actualUi);
                        }
                        else if (driftAction == ViewScaleSyncAction.RestoreSaved)
                        {
                            ApplyViewScalePreset(options, cachedViewPreset, cachedCustomZoom, cachedCustomUi, curMode);
                        }
                    }
                }
            }

            // Consume pending gestures in every mode so they cannot carry into a newly loaded map.
            if ((frameTickCounter & 1) == 0)
            {
                float zoomDelta = NativeConsumeZoomDelta();
                if (curMode == 3 && !isSavingNow && !SmapiRuntimeHooks.InGameTransitionActive &&
                    float.IsFinite(zoomDelta) && MathF.Abs(zoomDelta) > 0.001f)
                {
                    object? menu = getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null);
                    if (menu == null && GetGameOptions() is object options)
                        AdjustZoom(options, zoomDelta);
                }
            }
            if (pendingPinchSaveTicks > 0)
            {
                pendingPinchSaveTicks--;
                if (pendingPinchSaveTicks == 0)
                {
                    object? options = GetGameOptions();
                    float ui = (options != null)
                        ? ReadRawOptionFloat(options, spUiScaleField, uiScaleProp, uiScaleField, expectedAppliedUi >= 0.75f ? expectedAppliedUi : 1.0f)
                        : (expectedAppliedUi >= 0.75f ? expectedAppliedUi : 1.0f);
                    PersistViewScaleToNativeAndDisk(pendingPinchZoom, ui);
                }
            }

            // 3. Auto-open iOS keyboard prompt when a Stardew TextBox gains focus (~7.5 Hz)
            if ((frameTickCounter & 7) == 2)
                CheckTextInputSubscriber();

            // 3b. Ensure touch taps immediately exit gamepadControls mode (so the very first tap on Toolbar/UI
            //     always registers cleanly) and auto-unhover on-screen HUD (Toolbar) after finger lift so tooltips
            //     and toolbar hit-state never stay stuck requiring a second tap on blank space.
            SyncTouchCursorLifecycle();

            object? rawActiveMenu = getActiveMenuFast != null ? getActiveMenuFast() : activeMenuProp?.GetValue(null);
            object? tickActiveMenu = ResolveEffectiveMenu(rawActiveMenu);
            int menuActiveFlag = IsItemStackMenu(tickActiveMenu, curMode) ? 1 : 0;
            if (menuActiveFlag != lastReportedMenuActive)
            {
                lastReportedMenuActive = menuActiveFlag;
                NativeSetMenuActive(menuActiveFlag);
            }

            if (NativeConsumeSmartRightTap(out int smartRx, out int smartRy) != 0)
            {
                object? opts = GetGameOptions();
                float uiScale = opts != null ? GetFloat(opts, effectiveUiScaleProp, uiScaleField, 1.0f) : 1.0f;
                if (uiScale <= 0.1f) uiScale = 1.0f;
                int uiX = (int)(smartRx / uiScale);
                int uiY = (int)(smartRy / uiScale);
                if (ShouldSmartSingleTapUseLeftClick(tickActiveMenu, uiX, uiY))
                {
                    NativeRewriteLatchedRightToLeft();
                }
            }

            // 4. Instant joystick override over stale Tap-to-Move + optional Tap-to-Move
            CancelTapToMoveIfJoystickActive();
            bool hasTap = NativePopTap(out float tx, out float ty, out int fingers) != 0;
            bool runAutoAttack = (frameTickCounter & 7) == 4 && NativeGetAutoAttack() != 0;
            if (hasTap || runAutoAttack)
            {
                if (tickActiveMenu == null)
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
        getChildMenuMethod = clickableMenuType?.GetMethod("GetChildMenu", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        menuWithInventoryType = svAsm.GetType("StardewValley.Menus.MenuWithInventory");
        Type? invMenuType = svAsm.GetType("StardewValley.Menus.InventoryMenu");
        invGetPosOfClickMethod = invMenuType?.GetMethod("getInventoryPositionOfClick", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
        invGetItemAtMethod = invMenuType?.GetMethod("getItemAt", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
        Type? ccType = svAsm.GetType("StardewValley.Menus.ClickableComponent");
        ccContainsPointMethod = ccType?.GetMethod("containsPoint", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);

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
            zoomButtonsField = optsType.GetField("zoomButtons", BindingFlags.Public | BindingFlags.Instance);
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

        // Bind hot static & GameTime property getters/setters to typed delegates once to eliminate
        // per-frame boxing and reflection overhead.
        getGameModeFast = BindStaticGetter<byte>(gameModeProp);
        getActiveMenuFast = BindStaticGetter<object?>(activeMenuProp);
        getCurrentLocationFast = BindStaticGetter<object?>(currentLocationProp);
        getPlayerFast = BindStaticGetter<object?>(playerProp);
        getCurrentMinigameFast = BindStaticGetter<object?>(currentMinigameProp);
        getCurrentEventFast = BindStaticGetter<object?>(currentEventProp);
        getOptionsFast = BindStaticGetter<object?>(optionsProp);
        getIsSavingFast = BindStaticGetter<bool>(isSavingProp);
        getFadeAlphaFast = BindStaticGetter<float>(fadeAlphaProp);
        getGameTimeElapsedFast = BindInstanceGetter<TimeSpan>(gameTimeElapsedProp);
        setGameTimeElapsedFast = BindInstanceSetter<TimeSpan>(gameTimeElapsedProp);
    }

    private static Func<T>? BindStaticGetter<T>(PropertyInfo? prop)
    {
        try
        {
            MethodInfo? mi = prop?.GetGetMethod(true);
            if (mi == null || !mi.IsStatic)
                return null;
            return Delegate.CreateDelegate(typeof(Func<T>), mi, false) as Func<T>;
        }
        catch
        {
            return null;
        }
    }

    private static Func<object, TProp>? BindInstanceGetter<TProp>(PropertyInfo? prop)
    {
        try
        {
            MethodInfo? mi = prop?.GetGetMethod(true);
            if (mi == null || mi.IsStatic || mi.DeclaringType == null)
                return null;
            MethodInfo? helper = typeof(MobileTouchController)
                .GetMethod(nameof(CreateInstanceGetterImpl), BindingFlags.NonPublic | BindingFlags.Static)
                ?.MakeGenericMethod(mi.DeclaringType, typeof(TProp));
            return helper?.Invoke(null, new object[] { mi }) as Func<object, TProp>;
        }
        catch
        {
            return null;
        }
    }

    private static Action<object, TProp>? BindInstanceSetter<TProp>(PropertyInfo? prop)
    {
        try
        {
            MethodInfo? mi = prop?.GetSetMethod(true);
            if (mi == null || mi.IsStatic || mi.DeclaringType == null)
                return null;
            MethodInfo? helper = typeof(MobileTouchController)
                .GetMethod(nameof(CreateInstanceSetterImpl), BindingFlags.NonPublic | BindingFlags.Static)
                ?.MakeGenericMethod(mi.DeclaringType, typeof(TProp));
            return helper?.Invoke(null, new object[] { mi }) as Action<object, TProp>;
        }
        catch
        {
            return null;
        }
    }

    private static Func<object, TProp> CreateInstanceGetterImpl<TTarget, TProp>(MethodInfo mi) where TTarget : class
    {
        var fn = (Func<TTarget, TProp>)Delegate.CreateDelegate(typeof(Func<TTarget, TProp>), mi);
        return obj => fn((TTarget)obj);
    }

    private static Action<object, TProp> CreateInstanceSetterImpl<TTarget, TProp>(MethodInfo mi) where TTarget : class
    {
        var fn = (Action<TTarget, TProp>)Delegate.CreateDelegate(typeof(Action<TTarget, TProp>), mi);
        return (obj, val) => fn((TTarget)obj, val);
    }

    private static void UpdateTransitionBanner()
    {
        try
        {
            bool isSaving = getIsSavingFast != null ? getIsSavingFast() : (isSavingProp?.GetValue(null) is bool s && s);
            int mode = getGameModeFast != null ? getGameModeFast() : (gameModeProp?.GetValue(null) is byte m ? m : 3);
            float fadeAlpha = getFadeAlphaFast != null ? getFadeAlphaFast() : (fadeAlphaProp?.GetValue(null) is float fa ? fa : 0f);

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

            expectedAppliedZoom = targetZoom;
            expectedAppliedUi = targetUi;
            appliedViewScaleGameMode = gameMode;

            forceSnapViewportField?.SetValue(null, true);

            // Trigger immediate viewport & menu layout refresh right now.
            object? g1 = game1InstanceField?.GetValue(null);
            if (g1 != null)
                refreshWindowSettingsMethod?.Invoke(g1, null);

            Console.WriteLine($"[SVMono.ViewScale] Applied preset={preset} zoom={targetZoom:F2} ui={targetUi:F2} (dh={dh}, mode={gameMode})");
        }
        catch { }
    }

    public enum ViewScaleSyncAction
    {
        None = 0,
        RestoreSaved = 1,
        AdoptFromGame = 2
    }

    /// <summary>
    /// Decides whether a mismatch between Stardew's live Options zoom/UI and our saved view-scale
    /// comes from explicit in-game user interaction (GameMenu options / HUD +/- buttons) or an
    /// unexpected reset (overnight sleep / save load / NewDay / mod overwrite) that should be restored.
    /// </summary>
    public static ViewScaleSyncAction EvaluateViewScaleDrift(
        float actualZoom,
        float actualUi,
        float expectedZoom,
        float expectedUi,
        bool inGameMenuOptions,
        bool hudZoomButtonJustTapped,
        bool isSavingOrTransition,
        int gameMode)
    {
        if (gameMode != 3 || isSavingOrTransition || expectedZoom < 0.70f || expectedUi < 0.70f)
            return ViewScaleSyncAction.None;

        bool zoomChanged = MathF.Abs(actualZoom - expectedZoom) > 0.015f;
        bool uiChanged = MathF.Abs(actualUi - expectedUi) > 0.015f;
        if (!zoomChanged && !uiChanged)
            return ViewScaleSyncAction.None;

        if (inGameMenuOptions || (hudZoomButtonJustTapped && !uiChanged && MathF.Abs(MathF.Abs(actualZoom - expectedZoom) - 0.05f) < 0.015f))
            return ViewScaleSyncAction.AdoptFromGame;

        return ViewScaleSyncAction.RestoreSaved;
    }

    private static float ReadRawOptionFloat(object options, FieldInfo? primaryField, PropertyInfo? prop, FieldInfo? fallbackField, float fallback)
    {
        if (primaryField?.GetValue(options) is float pv && pv > 0.1f)
            return pv;
        return GetFloat(options, prop, fallbackField, fallback);
    }

    private static void PersistViewScaleToNativeAndDisk(float zoom, float ui)
    {
        float cz = Math.Clamp(MathF.Round(zoom * 100f) / 100f, 0.75f, 2.00f);
        float cu = Math.Clamp(MathF.Round(ui * 100f) / 100f, 0.75f, 1.50f);
        expectedAppliedZoom = cz;
        expectedAppliedUi = cu;
        cachedViewPreset = 5;
        cachedCustomZoom = cz;
        cachedCustomUi = cu;
        hasCachedViewScale = true;
        int syncedVer = NativeSyncViewScaleFromGame(5, cz, cu);
        lastAppliedViewVersion = syncedVer;
    }

    private static object? GetGameOptions()
        => getOptionsFast?.Invoke() ?? optionsProp?.GetValue(null) ?? optionsField?.GetValue(null);

    private static object? GetKeyboardDispatcher()
        => keyboardDispatcherProp?.GetValue(null) ?? keyboardDispatcherField?.GetValue(null);

    private static void AdjustZoom(object options, float delta)
    {
        float cur = GetFloat(options, zoomLevelProp, spZoomField, 1.0f);
        float next = Math.Clamp(cur + delta, 0.75f, 2.0f);
        if (next == cur)
            return;

        // Game1 updates baseZoomLevel itself and recreates the viewport and render targets
        // when that value differs from the requested zoom.
        SetFloat(options, zoomLevelProp, spZoomField, next);

        if (expectedAppliedUi < 0.70f)
            expectedAppliedUi = ReadRawOptionFloat(options, spUiScaleField, uiScaleProp, uiScaleField, 1.0f);
        expectedAppliedZoom = next;
        pendingPinchZoom = next;
        pendingPinchSaveTicks = 12;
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

    public static object? ResolveEffectiveMenu(object? rootMenu)
    {
        object? cur = rootMenu;
        for (int depth = 0; cur != null && depth < 8; depth++)
        {
            MethodInfo? getChild = (getChildMenuMethod != null && getChildMenuMethod.DeclaringType != null && getChildMenuMethod.DeclaringType.IsInstanceOfType(cur))
                ? getChildMenuMethod
                : cur.GetType().GetMethod("GetChildMenu", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (getChild == null)
                break;
            object? child = getChild.Invoke(cur, null);
            if (child == null || ReferenceEquals(child, cur))
                break;
            cur = child;
        }
        return cur;
    }

    public static bool IsItemStackMenu(object? activeMenu, int curMode)
    {
        if (curMode != 3 || activeMenu == null)
            return false;

        activeMenu = ResolveEffectiveMenu(activeMenu);
        if (activeMenu == null)
            return false;

        string typeName = activeMenu.GetType().Name;
        if (string.Equals(typeName, "GameMenu", StringComparison.Ordinal))
        {
            object? page = GetGameMenuCurrentPage(activeMenu);
            if (page != null)
                return IsItemStackPageOrMenu(page);

            gameMenuCurrentTabField ??= activeMenu.GetType().GetField("currentTab", BindingFlags.Public | BindingFlags.Instance);
            if (gameMenuCurrentTabField?.GetValue(activeMenu) is int tab)
            {
                // 0 = InventoryPage, 4 = CraftingPage (both support single-item right-click pickup/craft).
                return tab == 0 || tab == 4;
            }
            return true;
        }

        return IsItemStackPageOrMenu(activeMenu);
    }

    private static object? GetGameMenuCurrentPage(object gameMenu)
    {
        Type gmType = gameMenu.GetType();
        FieldInfo? tabField = (gameMenuCurrentTabField != null && gameMenuCurrentTabField.DeclaringType == gmType)
            ? gameMenuCurrentTabField
            : gmType.GetField("currentTab", BindingFlags.Public | BindingFlags.Instance);
        FieldInfo? pagesField = (gameMenuPagesField != null && gameMenuPagesField.DeclaringType == gmType)
            ? gameMenuPagesField
            : gmType.GetField("pages", BindingFlags.Public | BindingFlags.Instance);
        if (gmType.Namespace == "StardewValley.Menus")
        {
            gameMenuCurrentTabField ??= tabField;
            gameMenuPagesField ??= pagesField;
        }

        if (tabField?.GetValue(gameMenu) is int tab && pagesField?.GetValue(gameMenu) is System.Collections.IList pages)
        {
            if (tab >= 0 && tab < pages.Count)
                return pages[tab];
        }
        return null;
    }

    private static bool IsItemStackPageOrMenu(object menu)
    {
        Type t = menu.GetType();
        if (itemStackMenuTypeCache.TryGetValue(t, out bool cached))
            return cached;

        bool result = ComputeIsItemStackPageOrMenu(t);
        itemStackMenuTypeCache[t] = result;
        return result;
    }

    private static bool ComputeIsItemStackPageOrMenu(Type t)
    {
        if (menuWithInventoryType != null && menuWithInventoryType.IsAssignableFrom(t))
            return true;

        for (Type? b = t.BaseType; b != null; b = b.BaseType)
        {
            if (string.Equals(b.Name, "MenuWithInventory", StringComparison.Ordinal))
                return true;
        }

        string typeName = t.Name;
        if (string.Equals(typeName, "ItemGrabMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "ShopMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "InventoryPage", StringComparison.Ordinal)
            || string.Equals(typeName, "CraftingPage", StringComparison.Ordinal)
            || string.Equals(typeName, "ForgeMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "GeodeMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "TailoringMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "JunimoNoteMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "FieldOfficeMenu", StringComparison.Ordinal)
            || string.Equals(typeName, "StorageFurniture", StringComparison.Ordinal))
        {
            return true;
        }

        if (typeName.Contains("Chest", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Inventory", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Shop", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Storage", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Craft", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("ItemMenu", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("ItemSpawner", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Shipping", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Bundle", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Fridge", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return GetInventoryMenuFields(t).Length > 0;
    }

    /// <summary>
    /// When single-item tap mode ("单拿:开") is active, quick taps on non-empty item slots,
    /// shop items, or crafting recipes keep Right-Click (pick up / transfer / buy / craft 1).
    /// Taps on empty slots (e.g. dropping held items), GameMenu tabs, close buttons, trash can,
    /// organize/fill-stacks buttons, or scroll arrows automatically route to Left-Click so the
    /// player can both split items AND place them / navigate / close without toggling modes.
    /// </summary>
    public static bool ShouldSmartSingleTapUseLeftClick(object? activeMenu, int uiX, int uiY)
    {
        activeMenu = ResolveEffectiveMenu(activeMenu);
        if (activeMenu == null)
            return true;

        object targetMenu = activeMenu;
        if (string.Equals(activeMenu.GetType().Name, "GameMenu", StringComparison.Ordinal))
        {
            if (IsPointInComponent(GetFieldValue(activeMenu, "upperRightCloseButton"), uiX, uiY))
                return true;

            Type gmType = activeMenu.GetType();
            FieldInfo? tabsField = (gameMenuTabsField != null && gameMenuTabsField.DeclaringType == gmType)
                ? gameMenuTabsField
                : gmType.GetField("tabs", BindingFlags.Public | BindingFlags.Instance);
            if (gmType.Namespace == "StardewValley.Menus")
                gameMenuTabsField ??= tabsField;

            if (tabsField?.GetValue(activeMenu) is System.Collections.IEnumerable tabs)
            {
                foreach (object? tab in tabs)
                {
                    if (IsPointInComponent(tab, uiX, uiY))
                        return true;
                }
            }

            object? page = GetGameMenuCurrentPage(activeMenu);
            if (page != null)
                targetMenu = page;
        }

        if (IsPointInComponent(GetFieldValue(targetMenu, "upperRightCloseButton"), uiX, uiY))
            return true;

        foreach (FieldInfo invField in GetInventoryMenuFields(targetMenu.GetType()))
        {
            object? invMenu = invField.GetValue(targetMenu);
            if (invMenu == null)
                continue;
            if (TryCheckInventoryMenuTap(invMenu, uiX, uiY, out bool useLeftClick))
                return useLeftClick;
        }

        if (GetFieldValue(targetMenu, "forSaleButtons") is System.Collections.IList forSaleButtons)
        {
            System.Collections.IList? forSale = GetFieldValue(targetMenu, "forSale") as System.Collections.IList;
            int currentIdx = GetFieldValue(targetMenu, "currentItemIndex") is int ci ? ci : 0;
            for (int i = 0; i < forSaleButtons.Count; i++)
            {
                if (IsPointInComponent(forSaleButtons[i], uiX, uiY))
                {
                    if (forSale != null)
                    {
                        int saleIdx = currentIdx + i;
                        return saleIdx < 0 || saleIdx >= forSale.Count || forSale[saleIdx] == null;
                    }
                    return false;
                }
            }
        }

        if (GetFieldValue(targetMenu, "pagesOfCraftingRecipes") is System.Collections.IList recipePages)
        {
            int pageIdx = GetFieldValue(targetMenu, "currentCraftingPage") is int cp ? cp : 0;
            if (pageIdx >= 0 && pageIdx < recipePages.Count && recipePages[pageIdx] is System.Collections.IDictionary recipeDict)
            {
                foreach (object? key in recipeDict.Keys)
                {
                    if (IsPointInComponent(key, uiX, uiY))
                        return false;
                }
            }
        }

        // Known vanilla container menus route non-item clicks (empty margins, buttons,
        // bundle/forge/tailoring slots, scrollbars) to Left-Click; unrecognized mod menus
        // stay Right-Click outside InventoryMenu/close button so custom item grids keep single-item pick.
        return IsKnownVanillaSmartLeftFallback(targetMenu.GetType().Name);
    }

    private static bool IsKnownVanillaSmartLeftFallback(string typeName)
    {
        return string.Equals(typeName, "ItemGrabMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "InventoryPage", StringComparison.Ordinal) ||
               string.Equals(typeName, "CraftingPage", StringComparison.Ordinal) ||
               string.Equals(typeName, "ShopMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "ForgeMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "GeodeMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "TailoringMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "JunimoNoteMenu", StringComparison.Ordinal) ||
               string.Equals(typeName, "FieldOfficeMenu", StringComparison.Ordinal);
    }

    private static bool TryCheckInventoryMenuTap(object invMenu, int uiX, int uiY, out bool useLeftClick)
    {
        useLeftClick = false;
        Type t = invMenu.GetType();
        MethodInfo? posMethod = (invGetPosOfClickMethod != null && invGetPosOfClickMethod.DeclaringType == t)
            ? invGetPosOfClickMethod
            : t.GetMethod("getInventoryPositionOfClick", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
        MethodInfo? itemAtMethod = (invGetItemAtMethod != null && invGetItemAtMethod.DeclaringType == t)
            ? invGetItemAtMethod
            : t.GetMethod("getItemAt", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);

        if (posMethod != null)
        {
            if (posMethod.Invoke(invMenu, new object[] { uiX, uiY }) is int slotIdx && slotIdx >= 0)
            {
                object? item = itemAtMethod != null
                    ? itemAtMethod.Invoke(invMenu, new object[] { uiX, uiY })
                    : GetInventoryItemAtIndex(GetFieldValue(invMenu, "actualInventory"), slotIdx);
                useLeftClick = (item == null);
                return true;
            }
            return false;
        }

        if (GetFieldValue(invMenu, "inventory") is System.Collections.IEnumerable slots)
        {
            object? actualInv = GetFieldValue(invMenu, "actualInventory");
            foreach (object? cc in slots)
            {
                if (!IsPointInComponent(cc, uiX, uiY))
                    continue;
                string? nameStr = GetFieldValue(cc!, "name") as string;
                if (int.TryParse(nameStr, out int slotIdx) && slotIdx >= 0)
                {
                    object? item = GetInventoryItemAtIndex(actualInv, slotIdx);
                    useLeftClick = (item == null);
                    return true;
                }
                return false;
            }
        }

        return false;
    }

    private static object? GetInventoryItemAtIndex(object? actualInv, int idx)
    {
        if (actualInv == null || idx < 0)
            return null;
        if (actualInv is System.Collections.IList list)
            return idx < list.Count ? list[idx] : null;
        if (actualInv is System.Collections.IEnumerable enumerable)
        {
            int i = 0;
            foreach (object? entry in enumerable)
            {
                if (i == idx)
                    return entry;
                i++;
            }
        }
        return null;
    }

    private static FieldInfo[] GetInventoryMenuFields(Type t)
    {
        if (inventoryMenuFieldsCache.TryGetValue(t, out FieldInfo[]? cached))
            return cached;

        var fields = new List<FieldInfo>();
        // Prioritize ItemsToGrabMenu before player inventory just in case.
        FieldInfo? grabField = t.GetField("ItemsToGrabMenu", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (grabField != null)
            fields.Add(grabField);

        for (Type? cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            foreach (FieldInfo f in cur.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (fields.Contains(f))
                    continue;
                if (string.Equals(f.FieldType.Name, "InventoryMenu", StringComparison.Ordinal))
                    fields.Add(f);
            }
        }

        FieldInfo[] arr = fields.ToArray();
        inventoryMenuFieldsCache[t] = arr;
        return arr;
    }

    private static object? GetFieldValue(object obj, string fieldName)
    {
        for (Type? t = obj.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            FieldInfo? f = t.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null)
                return f.GetValue(obj);
        }
        return null;
    }

    private static bool IsPointInComponent(object? comp, int uiX, int uiY)
    {
        if (comp == null)
            return false;
        if (ccContainsPointMethod != null && ccContainsPointMethod.DeclaringType != null && ccContainsPointMethod.DeclaringType.IsInstanceOfType(comp))
            return ccContainsPointMethod.Invoke(comp, new object[] { uiX, uiY }) is true;

        Type t = comp.GetType();
        if (!containsPointCache.TryGetValue(t, out MethodInfo? mi))
        {
            mi = t.GetMethod("containsPoint", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
            containsPointCache[t] = mi;
        }
        return mi != null && mi.Invoke(comp, new object[] { uiX, uiY }) is true;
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
