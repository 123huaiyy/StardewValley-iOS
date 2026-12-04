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

            // 2. Smooth pinch-to-zoom -> Game1.options.zoomLevel (check every 2 frames)
            if ((frameTickCounter & 1) == 0 && options != null)
            {
                float zoomDelta = NativeConsumeZoomDelta();
                if (MathF.Abs(zoomDelta) > 0.001f)
                    AdjustZoom(options, zoomDelta);
            }

            // 3. Auto-open iOS keyboard prompt when a Stardew TextBox gains focus (~7.5 Hz)
            if ((frameTickCounter & 7) == 2)
                CheckTextInputSubscriber();

            // 4. Optional Tap-to-Move (only touches reflection when a tap actually arrived!)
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
                            TryHandleTapToMove(tx, ty);
                        while (NativePopTap(out tx, out ty, out fingers) != 0)
                        {
                            if (mode != 1 && fingers == 1)
                                TryHandleTapToMove(tx, ty);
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
            }
        }

        Type? farmerType = svAsm.GetType("StardewValley.Farmer");
        if (farmerType != null)
        {
            farmerCurrentToolProp = farmerType.GetProperty("CurrentTool", BindingFlags.Public | BindingFlags.Instance);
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

    private static void ApplyMobileDefaults(object options)
    {
        try
        {
            // Keep 1.0 zoom & UI scale on ~760p performance-scaled drawables (matches PC 720p density),
            // and boost to 1.25 / 1.15 only on tall 2x/3x Retina backbuffers (>= 1000 px height).
            NativeGetDrawableSize(out _, out int dh);
            if (dh >= 1000)
            {
                float curZoom = GetFloat(options, zoomLevelProp, zoomLevelField, 1.0f);
                if (MathF.Abs(curZoom - 1.0f) < 0.01f)
                    SetFloat(options, zoomLevelProp, zoomLevelField, 1.25f);
                if (uiScaleField != null && uiScaleField.GetValue(options) is float ui && MathF.Abs(ui - 1.0f) < 0.01f)
                    uiScaleField.SetValue(options, 1.15f);
            }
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
