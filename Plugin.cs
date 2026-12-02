using System;
using System.Runtime.InteropServices;
using Chocolate.Common.Rendering;
using CoreEnergy = Chocolate.Common.Map.CoreEnergy;
using CoreEnergyManager = Chocolate.Map.CoreEnergyManager;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppSystem.Reflection;
using UnityEngine;
using Il2CppObject = Il2CppSystem.Object;

namespace ArkFirstPlugin;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BasePlugin
{
    internal static new ManualLogSource Log;
    private SelectionWatcher watcher;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal static bool EndKeyIsDown => GetAsyncKeyState(0x23) < 0;
    internal static bool HomeKeyIsDown => GetAsyncKeyState(0x24) < 0;

    public override void Load()
    {
        Log = base.Log;
        Log.LogInfo("[EP08] Ready. Home: toggle dowsing; End: resident / soul stones.");
        RelicSparkleColor.Install();
        watcher = AddComponent<SelectionWatcher>();
    }

    public override bool Unload()
    {
        if (watcher)
        {
            watcher.enabled = false;
            UnityEngine.Object.Destroy(watcher);
        }
        RelicSparkleColor.Uninstall();
        return true;
    }
}

// 게임 창에 포커스가 있을 때 키를 눌렀는지 Unity 메인 스레드에서 확인한다.
public sealed class SelectionWatcher : MonoBehaviour
{
    private bool endWasReleased;
    private bool homeWasReleased;

    public SelectionWatcher(IntPtr pointer) : base(pointer) { }

    public void Start() => RelicSparkleColor.ApplyToLoadedSettings();

    public void LateUpdate()
    {
        bool focused = Application.isFocused;
        bool down = focused && Plugin.EndKeyIsDown;
        bool pressed = down && endWasReleased;
        endWasReleased = focused && !down;

        bool homeDown = focused && Plugin.HomeKeyIsDown;
        bool homePressed = homeDown && homeWasReleased;
        homeWasReleased = focused && !homeDown;
        if (homePressed)
            ToggleDowsing();

        if (!pressed)
            return;

        Plugin.Log.LogInfo("[KEY] End detected");
        try
        {
            var selection = new ResidentSelection();
            uint? current = selection.ReadSelectedId();
            if (current.HasValue)
            {
                Plugin.Log.LogInfo($"[SELECT] ActorId={current.Value}");
                selection.ApplyZeroHp(current.Value);
            }
            else
            {
                Plugin.Log.LogInfo("[SOUL] No resident selected; filling souls");
                SoulStones.FillToMax();
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[END] {e.GetBaseException().Message}");
        }
    }

    private static void ToggleDowsing()
    {
        try
        {
            var manager = ChocolateRendererManager.Instance;
            if (manager == null || manager.Controller == null ||
                !manager.QueryInterface<ITwinkle>(out var twinkle) || twinkle == null)
            {
                Plugin.Log.LogInfo("[HOME] 현재 맵에서 다우징을 사용할 수 없습니다.");
                return;
            }

            var component = twinkle.TryCast<TwinkleComponent>();
            if (component == null)
            {
                Plugin.Log.LogWarning("[HOME] TwinkleComponent를 찾지 못했습니다.");
                return;
            }

            bool before = twinkle.IsEnabledDowsing;
            component._IsEnabledDowsing_k__BackingField = !before;
            bool after = twinkle.IsEnabledDowsing;
            if (after == before)
                Plugin.Log.LogWarning($"[HOME] 다우징 값이 바뀌지 않았습니다 ({after}).");
            else
            {
                Plugin.Log.LogInfo($"[HOME] 다우징 {before} -> {after}");
                if (after)
                    RelicSparkleColor.ApplyToLoadedSettings(inMap: true);
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[HOME] {e.GetBaseException().Message}");
        }
    }
}

internal sealed class ResidentSelection
{
    private const string PanelPath = "InGameUiSelectedInformationWindowUnit/WindowRoot";
    private const BindingFlags Members =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private Component window;
    private FieldInfo unitDataField;
    private PropertyInfo selectedIdProperty;
    private FieldInfo idValueField;
    private PropertyInfo idValueProperty;
    internal uint? ReadSelectedId()
    {
        var panel = GameObject.Find(PanelPath);
        if (!panel)
            return null;

        window = panel.transform.parent.GetComponent("SelectedUnitInformationWindow");
        if (!window)
            throw new InvalidOperationException("SelectedUnitInformationWindow not found");

        unitDataField ??= RequireField(window, "m_UnitData");
        var data = unitDataField.GetValue(window);
        if (data == null || data.GetIl2CppType().Name != "ResidentDataReadOnly")
            throw new InvalidOperationException("Unit panel is open but the resident cannot be identified; End skipped.");

        selectedIdProperty ??= RequireProperty(data, "Id");
        return ReadActorId(selectedIdProperty.GetValue(data, null));
    }

    private uint ReadActorId(Il2CppObject boxedId)
    {
        if (boxedId == null)
            throw new InvalidOperationException("ActorId is missing");

        if (idValueField == null && idValueProperty == null)
        {
            var type = boxedId.GetIl2CppType();
            idValueField = type.GetField("<Id>k__BackingField", Members)
                ?? type.GetField("_Id_k__BackingField", Members);
            if (idValueField == null)
                idValueProperty = RequireProperty(boxedId, "Id");
        }

        var value = idValueField != null
            ? idValueField.GetValue(boxedId)
            : idValueProperty.GetValue(boxedId, null);
        return value.Unbox<uint>();
    }

    internal void ApplyZeroHp(uint selectedId)
    {
        var manager = ReadField(window, "m_UnitProvider");
        var residents = ReadField(manager, "m_ResidentActors");
        var list = residents.Cast<Il2CppSystem.Collections.IList>();
        int count = residents.Cast<Il2CppSystem.Collections.ICollection>().Count;
        Il2CppObject match = null;
        for (int i = 0; i < count; i++)
        {
            var actor = list[i];
            if (actor == null || ReadActorId(RequireProperty(actor, "Id").GetValue(actor, null)) != selectedId)
                continue;

            if (match != null)
                throw new InvalidOperationException($"ActorId={selectedId}: more than one matching actor");
            match = actor;
        }
        if (match == null)
            throw new InvalidOperationException($"ActorId={selectedId}: no match among {count} residents");

        Plugin.Log.LogInfo($"[MATCH] ActorId={selectedId}");
        var status = FindStatus(match);
        Plugin.Log.LogInfo($"[HOLDER] ActorId={selectedId} ResidentStatusComponent");
        var hp = RequireProperty(status, "Hp");
        if (hp.PropertyType.FullName != "System.Single" || !hp.CanRead || !hp.CanWrite)
            throw new InvalidOperationException("ResidentStatusComponent.Hp must be a writable float");

        float before = hp.GetValue(status, null).Unbox<float>();
        if (!float.IsFinite(before))
            throw new InvalidOperationException($"ActorId={selectedId}: invalid Hp={before}");
        if (before <= 0f)
        {
            Plugin.Log.LogInfo($"[HP] skipped: ActorId={selectedId} Hp={before}");
            return;
        }

        // 게임의 Single 형식으로 박싱한 0을 현재 Hp의 setter에 전달한다.
        var zero = Il2CppSystem.Activator.CreateInstance(hp.PropertyType);
        if (ReadSelectedId() != selectedId)
        {
            Plugin.Log.LogInfo("[HP] skipped: selection changed");
            return;
        }

        Plugin.Log.LogInfo($"[HP] ActorId={selectedId} applying Hp=0 (before {before})");
        hp.SetValue(status, zero, null);
        try
        {
            float after = hp.GetValue(status, null).Unbox<float>();
            if (after == 0f)
                Plugin.Log.LogInfo($"[HP] ActorId={selectedId} Hp={before} -> 0");
            else
                Plugin.Log.LogWarning($"[HP] ActorId={selectedId} requested 0, read back {after}");
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[HP] ActorId={selectedId} setter returned; readback unavailable: {e.GetBaseException().Message}");
        }
    }

    private static Il2CppObject FindStatus(Il2CppObject actor)
    {
        var collection = ReadField(actor, "m_Collection");
        var components = ReadField(collection, "m_Components");
        var snapshot = CopyComponents(components);
        Il2CppObject status = null;
        for (int i = 0; i < snapshot.Length; i++)
        {
            var component = snapshot.GetValue(i);
            if (component == null || component.GetIl2CppType().FullName != "Chocolate.Units.AreaDamageReciever")
                continue;

            var holder = ReadField(component, "m_StatusHolder");
            if (holder.GetIl2CppType().FullName != "Chocolate.Units.ResidentStatusComponent")
                throw new InvalidOperationException("AreaDamageReciever has an unexpected status holder");
            if (status != null && status.Pointer != holder.Pointer)
                throw new InvalidOperationException("Actor has more than one resident status holder");
            status = holder;
        }
        return status ?? throw new InvalidOperationException("AreaDamageReciever / ResidentStatusComponent not found");
    }

    private static Il2CppSystem.Array CopyComponents(Il2CppObject set)
    {
        var setType = set.GetIl2CppType();
        var countProperty = RequireProperty(set, "Count");
        int count = countProperty.GetValue(set, null).Unbox<int>();
        var elementType = setType.GetGenericArguments()[0];
        var snapshot = Il2CppSystem.Array.CreateInstance(elementType, count);
        var arrayType = snapshot.GetIl2CppType();

        // 게임의 실제 IComponent[] 형식으로 HashSet.CopyTo를 호출한다.
        var copy = setType.GetMethod("CopyTo", new[] { arrayType });
        if (copy != null)
        {
            copy.Invoke(set, new Il2CppObject[] { snapshot });
        }
        else
        {
            // 일부 게임 빌드에는 시작 인덱스를 받는 오버로드만 남는다.
            copy = setType.GetMethod("CopyTo", new[] { arrayType, countProperty.PropertyType })
                ?? throw new MissingMethodException(setType.FullName, "CopyTo(T[]) / CopyTo(T[], Int32)");
            var indexZero = Il2CppSystem.Activator.CreateInstance(countProperty.PropertyType);
            copy.Invoke(set, new Il2CppObject[] { snapshot, indexZero });
        }

        if (countProperty.GetValue(set, null).Unbox<int>() != count)
            throw new InvalidOperationException("Component count changed during CopyTo; Hp was not applied");
        return snapshot;
    }

    private static FieldInfo RequireField(Il2CppObject owner, string name)
    {
        for (var type = owner.GetIl2CppType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, Members | BindingFlags.DeclaredOnly);
            if (field != null)
                return field;
        }
        throw new MissingFieldException(owner.GetIl2CppType().FullName, name);
    }

    private static Il2CppObject ReadField(Il2CppObject owner, string name) =>
        RequireField(owner, name).GetValue(owner)
        ?? throw new InvalidOperationException($"{owner.GetIl2CppType().Name}.{name} is null");

    private static PropertyInfo RequireProperty(Il2CppObject owner, string name) =>
        owner.GetIl2CppType().GetProperty(name, Members)
        ?? throw new MissingMemberException(owner.GetIl2CppType().FullName, name);
}

internal static class SoulStones
{
    internal static void FillToMax()
    {
        CoreEnergyManager manager = null;
        var instances = Resources.FindObjectsOfTypeAll(Il2CppType.Of<CoreEnergyManager>());
        foreach (var instance in instances)
        {
            var candidate = instance.Cast<CoreEnergyManager>();
            if (candidate.name != "InGameProvider" || !candidate.gameObject.activeInHierarchy)
                continue;
            if (manager != null)
                throw new InvalidOperationException("Multiple active CoreEnergyManager instances found.");
            manager = candidate;
        }

        if (manager == null)
        {
            Plugin.Log.LogInfo("[SOUL] Load a game first.");
            return;
        }

        var amounts = manager.m_Energies;
        if (amounts == null || amounts.Count == 0)
        {
            Plugin.Log.LogInfo("[SOUL] Soul inventory is not ready.");
            return;
        }

        // 게임 로그에서 확인한 AddEnergy(CoreEnergy, Int32 ByRef)만 호출한다.
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var addEnergy = typeof(CoreEnergyManager).GetMethod("AddEnergy", flags, null,
            new[] { typeof(CoreEnergy), typeof(int).MakeByRefType() }, null)
            ?? throw new MissingMethodException(typeof(CoreEnergyManager).FullName, "AddEnergy(CoreEnergy, ref int)");

        // 수량이 바뀌면 사전의 열거 상태도 바뀔 수 있으므로 키만 먼저 복사한다.
        var keys = new Il2CppReferenceArray<CoreEnergy>(amounts.Count);
        amounts.Keys.CopyTo(keys, 0);
        int full = 0;
        foreach (var key in keys)
        {
            try
            {
                int before = manager.m_Energies[key];
                int limit = key.MaxEnergy;
                if (before < 0 || limit <= 0)
                    throw new InvalidOperationException($"Unexpected amount or maximum: {before}/{limit}");

                if (before < limit)
                    addEnergy.Invoke(manager, new object[] { key, limit - before });

                int after = manager.m_Energies[key];
                if (after >= limit)
                    full++;
                Plugin.Log.LogInfo($"[SOUL] {key.name}: {before} -> {after} (max {limit})");
            }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"[SOUL] {key?.name}: {error.GetBaseException().Message}");
            }
        }
        Plugin.Log.LogInfo($"[SOUL] Full: {full}/{keys.Length}");
    }
}
