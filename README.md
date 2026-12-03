# StardewValley-iOS (SVMono)

将《星露谷物语》PC v1.6.15 + **SMAPI 4.5.2** 原生移植到 iOS arm64（iOS 16+ / LiveContainer），**无需 JIT、无需越狱**，即可直接加载并运行绝大多数 PC C# SMAPI 模组与 Harmony 补丁，并内置**设备端自动兼容修复引擎（AutoCompat）**与**崩溃哨兵隔离**。

> 本仓库仅包含开源宿主、原生桥接与补丁工具源码，不包含任何游戏本体文件或资源。

## 核心架构

1. **原生 iOS arm64 宿主（非模拟器，免 JIT）**
   - `native/bridge.m` + `native/sdl_shim.m` + `native/gl_shim.c`：基于 SDL2 iOS + OpenGL ES 3.0 兼容层（含 EAGL 默认 FBO 0 重映射、`glGetTexImage` FBO 回读、DXT1/3/5 软件解码、桌面 GLSL→GLES 自动净化）+ OpenAL-Soft + SkiaSharp + LWJGL LZ4。
   - 复用 `StS2Mono` 打过补丁的 **Mono 9.0.22 解释器**（AOT `System.Private.CoreLib` + `mono_interp_redirect_method` 解释器级 Harmony 重定向 + C 层签名漂移自动适配）。
2. **完整 PC SMAPI 4.5.2 模组生态 + 设备端自动修复（AutoCompat）**
   - `managed/SVMono.SmapiPatcher`：对上游 SMAPI 4.5.2 及本地 PC 游戏 DLL 做手术级 IL 适配。
   - `managed/SVMono.GameFixes`：
     - `ModCompatRewriter`：加载前 Cecil 自动改写 Windows P/Invoke（`user32`/`winmm`/`shell32`/`Imm32` 等）为安全垫片、自动修复 Windows 反斜杠与 APFS 大小写敏感 IO、保护 `Assembly.Location` 原始路径、统一 `0Harmony` 版本至 2.4.2、自动修复跨版本继承/签名漂移并按 SHA-256 缓存于 `Documents/mods/.svcompat_cache/`。
     - `ModCrashSentinel`：每个模组加载前落盘哨兵，闪退下次启动自动隔离并输出原因，防止死循环闪退。
3. **移动端触控增强 + 内置 SwiftUI 模组工坊**
   - 单指触控、双指轻点右键、双指捏合缩放、自定义虚拟摇杆/动作键/PC Mod 快捷键栏（F1/F2/Tab/P/K）、手柄接入自动隐藏、点触寻路（`PathFindController`）与矿洞自动攻击开关、iOS 原生键盘弹窗。
   - 右侧悬浮齿轮唤起 SwiftUI 界面：一键开关模组、查看自动修复报告、解除崩溃隔离、导入本地 `.zip` 模组、内置 N网（NexusMods）浏览器自动拦截下载并解压安装。
