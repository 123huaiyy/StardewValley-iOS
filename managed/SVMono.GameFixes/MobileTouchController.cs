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

    private static bool reflectionInitialized;
    private static bool defaultsApplied;
    private static Type? game1Type;
    private static FieldInfo? optionsField;
    private static PropertyInfo? activeMenuProp;
    private static PropertyInfo? playerProp;
    private static PropertyInfo? currentLocationProp;
    private static FieldInfo? viewportField;
    private static FieldInfo? keyboardDispatcherField;
    private static PropertyInfo? kbSubscriberProp;
    private static PropertyInfo? isSavingProp;
    private static PropertyInfo? gameModeProp;
    private static PropertyInfo? fadeAlphaProp;
    private static PropertyInfo? currentMinigameProp;
    private static PropertyInfo? currentEventProp;
    private static PropertyInfo? zoomLevelProp;
    private static FieldInfo? zoomLevelField;
    private static FieldInfo? uiScaleField;
    private static object? cachedOptions;
    private static object? lastTextSubscriber;
    private static int autoAttackCooldown;
    private static int frameTickCounter;
    private static int visibleFramesDuringTransition;
    private static int prolongedBlackFrames;
    private static bool wasResigning;
    private static int startupTickCount;
    private static bool startupHudDismissed;

    public static void OnGameTick()
    {
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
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

            object? options = cachedOptions ?? (cachedOptions = optionsField?.GetValue(null));
            if (options != null && !defaultsApplied)
            {
                defaultsApplied = true;
                ApplyMobileDefaults(options);
            }

            // 2. Smooth pinch-to-zoom -> Game1.options.zoomLevel
            float zoomDelta = NativeConsumeZoomDelta();
            if (options != null && MathF.Abs(zoomDelta) > 0.001f)
            {
                AdjustZoom(options, zoomDelta);
            }

            // 3. Auto-open iOS keyboard prompt when a Stardew TextBox gains focus (10 Hz check avoids per-frame reflection)
            if ((frameTickCounter % 6) == 0)
                CheckTextInputSubscriber();

            // 4. Optional Tap-to-Move / Auto-Attack when in active gameplay (no menu open)
            object? activeMenu = activeMenuProp?.GetValue(null);
            if (activeMenu == null)
            {
                int mode = NativeGetControlMode(); // 0=Hybrid, 1=VirtualPad, 2=TapToMove
                if (mode != 1)
                {
                    while (NativePopTap(out float tx, out float ty, out int fingers) != 0)
                    {
                        if (fingers == 1)
                            TryHandleTapToMove(tx, ty);
                    }
                }
                else
                {
                    // Drain taps while in pure VirtualPad mode.
                    while (NativePopTap(out _, out _, out _) != 0) { }
                }

                if (NativeGetAutoAttack() != 0)
                    TryAutoAttackNearbyMonster();
            }
            else
            {
                while (NativePopTap(out _, out _, out _) != 0) { }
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

        optionsField = game1Type.GetField("options", BindingFlags.Public | BindingFlags.Static);
        activeMenuProp = game1Type.GetProperty("activeClickableMenu", BindingFlags.Public | BindingFlags.Static);
        playerProp = game1Type.GetProperty("player", BindingFlags.Public | BindingFlags.Static);
        currentLocationProp = game1Type.GetProperty("currentLocation", BindingFlags.Public | BindingFlags.Static);
        viewportField = game1Type.GetField("viewport", BindingFlags.Public | BindingFlags.Static);
        keyboardDispatcherField = game1Type.GetField("keyboardDispatcher", BindingFlags.Public | BindingFlags.Static);
        isSavingProp = game1Type.GetProperty("IsSaving", BindingFlags.Public | BindingFlags.Static);
        gameModeProp = game1Type.GetProperty("gameMode", BindingFlags.Public | BindingFlags.Static);
        fadeAlphaProp = game1Type.GetProperty("fadeToBlackAlpha", BindingFlags.Public | BindingFlags.Static);
        currentMinigameProp = game1Type.GetProperty("currentMinigame", BindingFlags.Public | BindingFlags.Static);
        currentEventProp = game1Type.GetProperty("CurrentEvent", BindingFlags.Public | BindingFlags.Static);

        Type? optsType = svAsm.GetType("StardewValley.Options");
        if (optsType != null)
        {
            zoomLevelProp = optsType.GetProperty("desiredBaseZoomLevel", BindingFlags.Public | BindingFlags.Instance)
                ?? optsType.GetProperty("baseZoomLevel", BindingFlags.Public | BindingFlags.Instance);
            zoomLevelField = optsType.GetField("desiredBaseZoomLevel", BindingFlags.Public | BindingFlags.Instance)
                ?? optsType.GetField("baseZoomLevel", BindingFlags.Public | BindingFlags.Instance);
            uiScaleField = optsType.GetField("desiredUIScale", BindingFlags.Public | BindingFlags.Instance)
                ?? optsType.GetField("baseUIScale", BindingFlags.Public | BindingFlags.Instance);
        }

        Type? kbType = svAsm.GetType("StardewValley.KeyboardDispatcher");
        if (kbType != null)
            kbSubscriberProp = kbType.GetProperty("Subscriber", BindingFlags.Public | BindingFlags.Instance);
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

    private static void ApplyMobileDefaults(object options)
    {
        try
        {
            // Comfortable mobile zoom & UI scale defaults if user is at default 1.0 desktop zoom.
            float curZoom = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
            if (MathF.Abs(curZoom - 1.0f) < 0.01f)
                SetFloat(options, zoomLevelProp, zoomLevelField, 1.25f);
            if (uiScaleField != null && uiScaleField.GetValue(options) is float ui && MathF.Abs(ui - 1.0f) < 0.01f)
                uiScaleField.SetValue(options, 1.15f);
        }
        catch { }
    }

    private static void AdjustZoom(object options, float delta)
    {
        float cur = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
        float next = Math.Clamp(cur + delta, 0.65f, 2.0f);
        SetFloat(options, zoomLevelProp, zoomLevelField, next);
    }

    private static void CheckTextInputSubscriber()
    {
        if (keyboardDispatcherField == null || kbSubscriberProp == null)
            return;
        object? dispatcher = keyboardDispatcherField.GetValue(null);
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

    private static void TryHandleTapToMove(float screenX, float screenY)
    {
        object? player = playerProp?.GetValue(null);
        object? location = currentLocationProp?.GetValue(null);
        object? viewport = viewportField?.GetValue(null);
        object? options = optionsField?.GetValue(null);
        if (player == null || location == null || viewport == null || options == null)
            return;

        // Convert screen pixel coordinates to world tile via Game1.viewport + zoomLevel.
        float zoom = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
        if (zoom <= 0.1f) zoom = 1.0f;

        Type vpType = viewport.GetType();
        int vpX = Convert.ToInt32(vpType.GetField("X")?.GetValue(viewport) ?? vpType.GetProperty("X")?.GetValue(viewport) ?? 0);
        int vpY = Convert.ToInt32(vpType.GetField("Y")?.GetValue(viewport) ?? vpType.GetProperty("Y")?.GetValue(viewport) ?? 0);

        int worldX = (int)(screenX / zoom) + vpX;
        int worldY = (int)(screenY / zoom) + vpY;
        int tileX = worldX / 64;
        int tileY = worldY / 64;

        // Assign PathFindController on player.controller if tile is within reasonable range and not already adjacent.
        Assembly svAsm = game1Type!.Assembly;
        Type? pfcType = svAsm.GetType("StardewValley.Pathfinding.PathFindController");
        Type? pointType = viewport.GetType().Assembly.GetType("Microsoft.Xna.Framework.Point")
            ?? Type.GetType("Microsoft.Xna.Framework.Point, MonoGame.Framework");
        if (pfcType == null || pointType == null)
            return;

        object? targetPoint = Activator.CreateInstance(pointType, tileX, tileY);
        if (targetPoint == null)
            return;

        // PathFindController(Character c, GameLocation location, Point endPoint, int finalFacingDirection)
        ConstructorInfo? ctor = pfcType.GetConstructors().FirstOrDefault(c =>
        {
            ParameterInfo[] ps = c.GetParameters();
            return ps.Length == 4
                && ps[0].ParameterType.Name == "Character"
                && ps[1].ParameterType.Name == "GameLocation"
                && ps[2].ParameterType.Name == "Point"
                && ps[3].ParameterType == typeof(int);
        });
        if (ctor == null)
            return;

        object? controller = ctor.Invoke(new[] { player, location, targetPoint, (object)2 });
        FieldInfo? ctrlField = player.GetType().GetField("controller", BindingFlags.Public | BindingFlags.Instance);
        ctrlField?.SetValue(player, controller);
    }

    private static void TryAutoAttackNearbyMonster()
    {
        if (autoAttackCooldown > 0)
        {
            autoAttackCooldown--;
            return;
        }

        object? player = playerProp?.GetValue(null);
        object? location = currentLocationProp?.GetValue(null);
        if (player == null || location == null)
            return;

        FieldInfo? charsField = location.GetType().GetField("characters", BindingFlags.Public | BindingFlags.Instance);
        if (charsField?.GetValue(location) is not System.Collections.IEnumerable chars)
            return;

        PropertyInfo? posProp = player.GetType().GetProperty("Position", BindingFlags.Public | BindingFlags.Instance);
        object? pPos = posProp?.GetValue(player);
        if (pPos == null)
            return;

        float px = Convert.ToSingle(pPos.GetType().GetField("X")?.GetValue(pPos) ?? 0f);
        float py = Convert.ToSingle(pPos.GetType().GetField("Y")?.GetValue(pPos) ?? 0f);

        foreach (object? npc in chars)
        {
            if (npc == null) continue;
            if (!(npc.GetType().Namespace?.Contains("Monsters", StringComparison.Ordinal) ?? false))
                continue;

            object? mPos = posProp?.GetValue(npc);
            if (mPos == null) continue;
            float mx = Convert.ToSingle(mPos.GetType().GetField("X")?.GetValue(mPos) ?? 0f);
            float my = Convert.ToSingle(mPos.GetType().GetField("Y")?.GetValue(mPos) ?? 0f);

            float dx = mx - px;
            float dy = my - py;
            if (dx * dx + dy * dy < 115f * 115f)
            {
                // Face monster and trigger weapon swing if holding a MeleeWeapon.
                PropertyInfo? curToolProp = player.GetType().GetProperty("CurrentTool", BindingFlags.Public | BindingFlags.Instance);
                object? tool = curToolProp?.GetValue(player);
                if (tool != null && tool.GetType().Name.Contains("MeleeWeapon", StringComparison.Ordinal))
                {
                    int dir = MathF.Abs(dx) > MathF.Abs(dy) ? (dx > 0 ? 1 : 3) : (dy > 0 ? 2 : 0);
                    player.GetType().GetMethod("faceDirection", BindingFlags.Public | BindingFlags.Instance)?.Invoke(player, new object[] { dir });
                    player.GetType().GetMethod("BeginUsingTool", BindingFlags.Public | BindingFlags.Instance)?.Invoke(player, null);
                    autoAttackCooldown = 14;
                }
                break;
            }
        }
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
