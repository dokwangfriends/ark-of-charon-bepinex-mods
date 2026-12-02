using System;
using System.Collections.Generic;
using System.Reflection;
using Chocolate.Common.Vfx;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.VFX;

namespace ArkFirstPlugin;

internal sealed class SparkleTint
{
    private readonly List<Action> undo = new();
    private readonly List<string> channels = new();
    private readonly List<string> details = new();
    private static readonly string[] commonColors =
        { "Color", "MainColor", "BaseColor", "Tint", "TintColor", "SparkleColor", "ColorGradient", "Gradient",
          "_Color", "_BaseColor", "_TintColor", "_EmissionColor", "_MainColor" };

    internal string Apply(ChocolateVisualEffect effect)
    {
        foreach (var obj in effect.GetComponentsInChildren(Il2CppType.Of<VisualEffect>(), true))
            Try(() => TintGraph(obj.Cast<VisualEffect>()));
        foreach (var obj in effect.GetComponentsInChildren(Il2CppType.Of<ParticleSystem>(), true))
            Try(() => TintParticles(obj.Cast<ParticleSystem>()));
        if (channels.Count == 0)
            foreach (var obj in effect.GetComponentsInChildren(Il2CppType.Of<Renderer>(), true))
                Try(() => TintRenderer(obj.Cast<Renderer>()));
        return channels.Count != 0 ? "유물 하늘색 적용: " + string.Join(", ", channels)
            : "유물 색상 입력을 찾지 못했습니다. " + effect.name + " / " + string.Join(", ", details);
    }

    private void Try(Action apply)
    {
        try { apply(); }
        catch (Exception e) { details.Add(e.GetBaseException().Message); }
    }

    internal void Restore()
    {
        for (int i = undo.Count - 1; i >= 0; --i)
        {
            try { undo[i](); }
            catch (Exception e) { RelicSparkleColor.Warn(e); }
        }
        undo.Clear();
    }

    private static Color Sky(Color c)
    {
        float peak = Math.Max(c.r, Math.Max(c.g, c.b));
        return new Color(0.06f * peak, 0.52f * peak, peak, c.a);
    }

    private static bool ColorName(string name) =>
        name.Contains("color", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("colour", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("tint", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("gradient", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("色") || name.Contains("カラー") || name.Contains("색");

    private static Gradient TintGradient(Gradient source, Func<Color, Color> recolor)
    {
        var keys = source.colorKeys;
        for (int i = 0; i < keys.Length; ++i)
        {
            var key = keys[i];
            key.color = recolor(key.color);
            keys[i] = key;
        }
        var copy = new Gradient();
        copy.SetKeys(keys, source.alphaKeys);
        copy.mode = source.mode;
        return copy;
    }

    private void TintParticles(ParticleSystem system)
    {
        // Some Unity player builds omit unused public API members from their interop assembly.
        // Keep optional channels independent so a missing one can fall through to the material.
        if (!TintParticleModule(system, "main", "startColor", Sky)) return;
        // Unity multiplies these channels. Keep animated brightness and alpha without mixing
        // the original yellow hue into the new blue start color.
        foreach (var name in new[] { "colorOverLifetime", "colorBySpeed" })
            Try(() => TintParticleModule(system, name, "color", c =>
            {
                float peak = Math.Max(c.r, Math.Max(c.g, c.b));
                return new Color(peak, peak, peak, c.a);
            }));
    }

    private bool TintParticleModule(ParticleSystem system, string moduleName, string propertyName,
        Func<Color, Color> recolor)
    {
        var main = typeof(ParticleSystem).GetProperty(moduleName)?.GetValue(system);
        if (main == null) return false;
        var module = main.GetType();
        if (module.GetProperty("enabled")?.GetValue(main) is bool enabled && !enabled) return false;
        var property = module.GetProperty(propertyName);
        if (property == null || !property.CanWrite) return false;
        var original = property.GetValue(main);
        if (original == null) return false;
        var type = original.GetType();
        var mode = type.GetProperty("mode");
        var value = mode?.GetValue(original);
        if (value == null) return false;

        string[] fields;
        switch (value.ToString())
        {
            case "Color": fields = new[] { "color" }; break;
            case "TwoColors": fields = new[] { "colorMin", "colorMax" }; break;
            case "Gradient":
            case "RandomColor": fields = new[] { "gradient" }; break;
            case "TwoGradients": fields = new[] { "gradientMin", "gradientMax" }; break;
            default: return false;
        }
        // MinMaxGradient can be a boxed IL2CPP value type with no public parameterless constructor.
        var colorCtor = type.GetConstructor(new[] { typeof(Color) });
        var copy = colorCtor != null ? colorCtor.Invoke(new object[] { Color.white }) : Activator.CreateInstance(type);
        foreach (var name in fields)
        {
            var channel = type.GetProperty(name);
            var old = channel?.GetValue(original);
            if (channel == null || !channel.CanWrite) return false;
            if (old is Color c) channel.SetValue(copy, recolor(c));
            else if (old is Gradient g) channel.SetValue(copy, TintGradient(g, recolor));
            else return false;
        }
        mode.SetValue(copy, value);
        property.SetValue(main, copy);
        undo.Add(() => { if (system) property.SetValue(main, original); });
        channels.Add("입자 " + propertyName + "/" + value);
        return true;
    }

    private void TintGraph(VisualEffect graph)
    {
        var type = typeof(VisualEffect);
        var asset = graph.visualEffectAsset;
        if (!asset) return;
        var names = new HashSet<string>(commonColors, StringComparer.Ordinal);
        // Discover the game's own names in addition to conventional Unity property names.
        Try(() =>
        {
            var listMethod = asset.GetType().GetMethod("GetExposedProperties");
            if (listMethod == null) return;
            var listType = listMethod.GetParameters()[0].ParameterType;
            var list = Activator.CreateInstance(listType);
            listMethod.Invoke(asset, new[] { list });
            var count = (int)listType.GetProperty("Count").GetValue(list);
            var item = listType.GetProperty("Item");
            for (int i = 0; i < count; ++i)
            {
                var entry = item.GetValue(list, new object[] { i });
                var et = entry.GetType();
                var name = (et.GetProperty("name")?.GetValue(entry) ?? et.GetField("name")?.GetValue(entry)) as string;
                if (name == null) continue;
                details.Add(name);
                if (ColorName(name)) names.Add(name);
            }
        });

        foreach (var name in names)
        {
            int id = Shader.PropertyToID(name);
            foreach (var kind in new[] { "Gradient", "Vector4", "Vector3" })
            {
                var has = type.GetMethod("Has" + kind, new[] { typeof(int) });
                if (has == null || !(bool)has.Invoke(graph, new object[] { id })) continue;
                var get = type.GetMethod("Get" + kind, new[] { typeof(int) });
                if (get == null) continue;
                var set = type.GetMethod("Set" + kind, new[] { typeof(int), get.ReturnType });
                if (set == null) continue;
                var old = get.Invoke(graph, new object[] { id });
                object replacement;
                if (old is Gradient gradient) replacement = TintGradient(gradient, Sky);
                else if (old is Vector4 v)
                {
                    if (Math.Max(v.x, Math.Max(v.y, v.z)) <= 0f) continue;
                    var c = Sky(new Color(v.x, v.y, v.z, v.w));
                    replacement = new Vector4(c.r, c.g, c.b, v.w);
                }
                else if (old is Vector3 v3)
                {
                    if (Math.Max(v3.x, Math.Max(v3.y, v3.z)) <= 0f) continue;
                    var c = Sky(new Color(v3.x, v3.y, v3.z));
                    replacement = new Vector3(c.r, c.g, c.b);
                }
                else continue;
                set.Invoke(graph, new object[] { id, replacement });
                undo.Add(() => { if (graph) set.Invoke(graph, new object[] { id, old }); });
                channels.Add("VFX " + name);
                break;
            }
        }
        details.Add("VFX=" + asset.name);
    }

    private void TintRenderer(Renderer renderer)
    {
        // A slot-specific block takes precedence over a renderer-wide block. Copy the effective
        // block for that slot and restore its exact previous scope when the object returns to the pool.
        var materials = renderer.sharedMaterials;
        for (int i = 0; i < materials.Length; i++)
        {
            var material = materials[i];
            if (!material || !material.shader) continue;
            details.Add("shader=" + material.shader.name);
            var names = new HashSet<string>(StringComparer.Ordinal)
                { "_Color", "_BaseColor", "_TintColor", "_EmissionColor", "_MainColor" };
            Try(() =>
            {
                var shader = material.shader;
                var type = typeof(Shader);
                var count = type.GetMethod("GetPropertyCount", Type.EmptyTypes);
                var kind = type.GetMethod("GetPropertyType", new[] { typeof(int) });
                var name = type.GetMethod("GetPropertyName", new[] { typeof(int) });
                if (count == null || kind == null || name == null) return;
                var declared = new HashSet<string>(StringComparer.Ordinal);
                for (int n = 0, length = (int)count.Invoke(shader, null); n < length; ++n)
                    if (kind.Invoke(shader, new object[] { n })?.ToString() == "Color")
                    {
                        var key = (string)name.Invoke(shader, new object[] { n });
                        declared.Add(key);
                    }
                names = declared;
            });

            var before = new MaterialPropertyBlock();
            var edit = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(before, i);
            if (before.isEmpty) renderer.GetPropertyBlock(edit);
            else renderer.GetPropertyBlock(edit, i);
            var hasColor = typeof(MaterialPropertyBlock).GetMethod("HasColor", new[] { typeof(int) });
            var written = new List<string>();
            foreach (var name in names)
            {
                int id = Shader.PropertyToID(name);
                if (!material.HasProperty(id)) continue;
                var old = hasColor != null && (bool)hasColor.Invoke(edit, new object[] { id })
                    ? edit.GetColor(id) : material.GetColor(id);
                if (Math.Max(old.r, Math.Max(old.g, old.b)) <= 0f) continue;
                edit.SetColor(id, Sky(old));
                written.Add("재질 " + name);
            }
            if (written.Count == 0) continue;
            int slot = i;
            renderer.SetPropertyBlock(edit, slot);
            undo.Add(() => { if (renderer) renderer.SetPropertyBlock(before.isEmpty ? null : before, slot); });
            channels.AddRange(written);
        }
    }
}
