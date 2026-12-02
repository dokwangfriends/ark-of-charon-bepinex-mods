using System;
using System.Collections.Generic;
using System.Reflection;
using Chocolate.Common;
using Chocolate.Common.Vfx;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace ArkFirstPlugin;

internal static class RelicSparkleColor
{
    private sealed record RelicSlot(InGameStartupSetting Owner, VfxSetupSettings Original, VfxSetupSettings Tagged);
    private static readonly Dictionary<IntPtr, RelicSlot> slots = new();
    private static readonly Dictionary<IntPtr, SparkleTint> active = new();
    private static readonly HashSet<string> reported = new();
    private static readonly Harmony hooks = new(MyPluginInfo.PLUGIN_GUID + ".reliccolor");
    private static readonly List<(MethodInfo Target, MethodInfo Patch)> installed = new();
    private static volatile bool ready;

    internal static void Install()
    {
        try
        {
            Hook(typeof(ChocolateVisualEffect), "Stop", nameof(BeforeStop));
            Hook(typeof(ChocolateVisualEffect), "Play", nameof(BeforePlay));
            Hook(typeof(InGameStartupSetting), "OnEnable", nameof(AfterSettingEnabled), postfix: true);
            ready = true;
        }
        catch (Exception e)
        {
            Uninstall();
            Plugin.Log.LogWarning($"[RELIC-COLOR] 색상 기능 초기화 실패: {e.GetBaseException().Message}");
        }
    }

    private static void Hook(Type type, string method, string callback, bool postfix = false)
    {
        // The no-argument Play runs when a pooled effect actually starts playing.
        var target = AccessTools.DeclaredMethod(type, method, Type.EmptyTypes)
            ?? throw new MissingMethodException(type.FullName, method + "()");
        var patch = AccessTools.DeclaredMethod(typeof(RelicSparkleColor), callback);
        var handler = new HarmonyMethod(patch);
        hooks.Patch(target, prefix: postfix ? null : handler, postfix: postfix ? handler : null);
        installed.Add((target, patch));
    }

    private static void AfterSettingEnabled(InGameStartupSetting __instance) => Tag(__instance);

    internal static void ApplyToLoadedSettings(bool inMap = false)
    {
        if (!ready) return;
        try
        {
            bool late = false;
            foreach (var item in Resources.FindObjectsOfTypeAll(Il2CppType.Of<InGameStartupSetting>()))
                late |= Tag(item.Cast<InGameStartupSetting>());
            if (inMap && late)
                Plugin.Log.LogInfo("[RELIC-COLOR] 맵이 열린 뒤 설정을 찾았습니다. 같은 저장을 다시 불러와 주세요.");
            else if (inMap)
            {
                lock (slots)
                    if (slots.Count == 0) Plugin.Log.LogWarning("[RELIC-COLOR] 유물 효과 설정을 찾지 못했습니다.");
            }
        }
        catch (Exception e) { Warn(e); }
    }

    private static bool Tag(InGameStartupSetting owner)
    {
        lock (slots) return TagLocked(owner);
    }

    private static bool TagLocked(InGameStartupSetting owner)
    {
        if (!ready) return false;
        try
        {
            var original = owner.RelicTwinkleVfxSettings;
            if (original == null || original.Setup == null) return false;
            if (slots.TryGetValue(owner.Pointer, out var old) && old.Tagged.Pointer == original.Pointer)
                return false;

            // Identity distinguishes the relic even when a vein uses the very same VFX asset.
            var copy = new VfxSetupSettings
            {
                m_VfxSetup = original.Setup,
                m_OffsetPosition = original.OffsetPosition,
                m_OffsetScale = original.OffsetScale
            };
            owner.m_RelicTwinkleSettings = copy;
            if (owner.RelicTwinkleVfxSettings?.Pointer != copy.Pointer)
            {
                if (owner.m_RelicTwinkleSettings?.Pointer == copy.Pointer)
                    owner.m_RelicTwinkleSettings = original;
                throw new InvalidOperationException("유물 효과 설정을 다시 읽을 수 없습니다.");
            }
            slots[owner.Pointer] = new RelicSlot(owner, original, copy);
            Plugin.Log.LogInfo($"[RELIC-COLOR] 유물 설정 준비. 게임 기본 크기 {original.OffsetScale}");
            return true;
        }
        catch (Exception e) { Warn(e); return false; }
    }

    private static void BeforePlay(ChocolateVisualEffect __instance)
    {
        if (!ready) return;
        try
        {
            BeforeStop(__instance);
            var settings = __instance.m_Context?.VfxSetupSettings;
            if (settings == null) return;
            if (!IsRelic(settings.Pointer)) return;
            var tint = new SparkleTint();
            active.Add(__instance.Pointer, tint);
            var summary = tint.Apply(__instance);
            lock (reported)
                if (reported.Add(summary)) Plugin.Log.LogInfo("[RELIC-COLOR] " + summary);
        }
        catch (Exception e) { BeforeStop(__instance); Warn(e); }
    }

    private static bool IsRelic(IntPtr settings)
    {
        lock (slots)
        {
            foreach (var slot in slots.Values)
                if (slot.Tagged.Pointer == settings) return true;
            return false;
        }
    }

    private static void BeforeStop(ChocolateVisualEffect __instance)
    {
        if (active.Remove(__instance.Pointer, out var tint)) tint.Restore();
    }

    internal static void Warn(Exception e)
    {
        var message = e.GetBaseException().Message;
        lock (reported)
            if (reported.Add(message)) Plugin.Log.LogWarning("[RELIC-COLOR] " + message);
    }

    internal static void Uninstall()
    {
        ready = false;
        foreach (var item in installed)
        {
            try { hooks.Unpatch(item.Target, item.Patch); }
            catch (Exception e) { Warn(e); }
        }
        installed.Clear();
        foreach (var tint in active.Values) tint.Restore();
        active.Clear();
        lock (slots)
        {
            foreach (var slot in slots.Values)
            {
                try
                {
                    if (slot.Owner && slot.Owner.m_RelicTwinkleSettings?.Pointer == slot.Tagged.Pointer)
                        slot.Owner.m_RelicTwinkleSettings = slot.Original;
                }
                catch (Exception e) { Warn(e); }
            }
            slots.Clear();
        }
        lock (reported) reported.Clear();
    }
}
