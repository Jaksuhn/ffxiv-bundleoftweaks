using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Interface;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;

namespace ComplexTweaks.Tweaks;

// slop warning. but it's kind of fitting to fight slop ui with slop code.
public class ForceDalamudThemeConfiguration {
    [BoolConfig(Description = "Block text and plot colour pushes.")]
    public bool BlockTextColours = false;

    [BoolConfig(Description = "Block rounding and border size overrides.")]
    public bool BlockRounding = true;

    [BoolConfig(Description = "Block window-wide padding/spacing overrides.")]
    public bool BlockSpacing = true;

    [BoolConfig(Description = "Recolour custom-drawn shapes/text that reuse a colour the plugin tried to push.")]
    public bool RemapDrawColours = true;

    public HashSet<string> Plugins = [];
}

public unsafe class ForceDalamudTheme : Tweak<ForceDalamudThemeConfiguration> {
    public override string Name => "Force Dalamud Theme";
    public override string Description => "Stops plugins from overriding your Dalamud theme.";

    private delegate void PushColorVec4Delegate(ImGuiCol idx, Vector4* col);
    private delegate void PushColorU32Delegate(ImGuiCol idx, uint col);
    private delegate void PushVarFloatDelegate(ImGuiStyleVar idx, float val);
    private delegate void PushVarVec2Delegate(ImGuiStyleVar idx, Vector2 val);
    private delegate byte BeginDelegate(byte* name, byte* open, ImGuiWindowFlags flags);
    private delegate void EndDelegate();
    private delegate void AddLineDelegate(nint self, Vector2 p1, Vector2 p2, uint col, float thickness);
    private delegate void AddRectDelegate(nint self, Vector2 min, Vector2 max, uint col, float rounding, ImDrawFlags flags, float thickness);
    private delegate void AddRectFilledDelegate(nint self, Vector2 min, Vector2 max, uint col, float rounding, ImDrawFlags flags);
    private delegate void AddTextDelegate(nint self, Vector2 pos, uint col, nint begin, nint end);
    private delegate void AddTextFontDelegate(nint self, nint font, float size, Vector2 pos, uint col, nint begin, nint end, float wrap, nint clip);

    private Hook<PushColorVec4Delegate>? PushColorVec4Hook { get; set; }
    private Hook<PushColorU32Delegate>? PushColorU32Hook { get; set; }
    private Hook<PushVarFloatDelegate>? PushVarFloatHook { get; set; }
    private Hook<PushVarVec2Delegate>? PushVarVec2Hook { get; set; }
    private Hook<BeginDelegate>? BeginHook { get; set; }
    private Hook<EndDelegate>? EndHook { get; set; }
    private Hook<AddLineDelegate>? AddLineHook { get; set; }
    private Hook<AddRectDelegate>? AddRectHook { get; set; }
    private Hook<AddRectFilledDelegate>? AddRectFilledHook { get; set; }
    private Hook<AddTextDelegate>? AddTextHook { get; set; }
    private Hook<AddTextFontDelegate>? AddTextFontHook { get; set; }

    private bool _blocking;
    private int _depth;
    private readonly Dictionary<string, Palette> _palettes = []; // per plugin: rgb it tried to push (bit 24 set for text slots) -> the style colour substituted
    private Palette? _palette;

    private sealed class Palette {
        public readonly Dictionary<uint, ImGuiCol> Slots = [];
        // unmatched key -> the two slots it's a blend of (hover/selection animations), null if it isn't one
        public readonly Dictionary<uint, (ImGuiCol A, ImGuiCol B, float T)?> Blends = [];

        public void Record(uint key, ImGuiCol idx) {
            if (Slots.TryAdd(key, idx))
                Blends.Clear();
        }
    }
    private object _interfaceManager = null!;
    private FieldInfo _drawField = null!;
    private Func<object, Delegate, Delegate, Delegate> _casDraw = null!;
    private Delegate? _lastWritten;

    // each plugin's UiBuilder subscribes UiBuilder.OnDraw to InterfaceManager.Draw; a marker before each tells the hooks who is drawing
    private sealed class Marker(ForceDalamudTheme owner, string? plugin, bool end = false) {
        public void Invoke() {
            owner._depth = 0;
            owner._blocking = plugin != null && owner.Config.Plugins.Contains(plugin);
            owner._palette = owner._blocking && owner.Config.RemapDrawColours ? (owner._palettes.TryGetValue(plugin!, out var p) ? p : owner._palettes[plugin!] = new()) : null;
            if (end && !ReferenceEquals(owner._drawField.GetValue(owner._interfaceManager), owner._lastWritten))
                owner.Interleave();
        }
    }

    public override void SetupHooks() {
        var lib = NativeLibrary.Load("cimgui.dll");
        PushColorVec4Hook = IGameInteropProvider.Get().HookFromAddress<PushColorVec4Delegate>(NativeLibrary.GetExport(lib, "igPushStyleColor_Vec4"), PushColorVec4);
        PushColorU32Hook = IGameInteropProvider.Get().HookFromAddress<PushColorU32Delegate>(NativeLibrary.GetExport(lib, "igPushStyleColor_U32"), PushColorU32);
        PushVarFloatHook = IGameInteropProvider.Get().HookFromAddress<PushVarFloatDelegate>(NativeLibrary.GetExport(lib, "igPushStyleVar_Float"), PushVarFloat);
        PushVarVec2Hook = IGameInteropProvider.Get().HookFromAddress<PushVarVec2Delegate>(NativeLibrary.GetExport(lib, "igPushStyleVar_Vec2"), PushVarVec2);
        BeginHook = IGameInteropProvider.Get().HookFromAddress<BeginDelegate>(NativeLibrary.GetExport(lib, "igBegin"), Begin);
        EndHook = IGameInteropProvider.Get().HookFromAddress<EndDelegate>(NativeLibrary.GetExport(lib, "igEnd"), End);
        // don't do circles and gradient rects cause they're often on those pill buttons and it ruins them
        AddLineHook = IGameInteropProvider.Get().HookFromAddress<AddLineDelegate>(NativeLibrary.GetExport(lib, "ImDrawList_AddLine"), (self, p1, p2, col, t) => AddLineHook!.Original(self, p1, p2, Remap(col, false), t));
        AddRectHook = IGameInteropProvider.Get().HookFromAddress<AddRectDelegate>(NativeLibrary.GetExport(lib, "ImDrawList_AddRect"), (self, min, max, col, r, f, t) => AddRectHook!.Original(self, min, max, Remap(col, false), r, f, t));
        AddRectFilledHook = IGameInteropProvider.Get().HookFromAddress<AddRectFilledDelegate>(NativeLibrary.GetExport(lib, "ImDrawList_AddRectFilled"), (self, min, max, col, r, f) => AddRectFilledHook!.Original(self, min, max, Remap(col, false), r, f));
        AddTextHook = IGameInteropProvider.Get().HookFromAddress<AddTextDelegate>(NativeLibrary.GetExport(lib, "ImDrawList_AddText_Vec2"), (self, pos, col, b, e) => AddTextHook!.Original(self, pos, Remap(col, true), b, e));
        AddTextFontHook = IGameInteropProvider.Get().HookFromAddress<AddTextFontDelegate>(NativeLibrary.GetExport(lib, "ImDrawList_AddText_FontPtr"), (self, font, size, pos, col, b, e, w, clip) => AddTextFontHook!.Original(self, font, size, pos, Remap(col, true), b, e, w, clip));
    }

    public override void OnEnable() {
        _interfaceManager = typeof(UiBuilder).GetField("interfaceManager", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Svc.Interface.UiBuilder)!;
        _drawField = _interfaceManager.GetType().GetField("Draw", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // CAS on the event's backing field so we don't race plugins (un)subscribing from other threads
        var ft = _drawField.FieldType;
        var dm = new DynamicMethod("CasDraw", typeof(Delegate), [typeof(object), typeof(Delegate), typeof(Delegate)], typeof(ForceDalamudTheme).Module, true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _interfaceManager.GetType());
        il.Emit(OpCodes.Ldflda, _drawField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, ft);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, ft);
        il.Emit(OpCodes.Call, typeof(Interlocked).GetMethods().First(m => m.Name == nameof(Interlocked.CompareExchange) && m.IsGenericMethodDefinition).MakeGenericMethod(ft));
        il.Emit(OpCodes.Ret);
        _casDraw = dm.CreateDelegate<Func<object, Delegate, Delegate, Delegate>>();

        Interleave();
    }

    public override void OnDisable() {
        Rewrite(list => list.Where(d => d.Target is not Marker));
        _blocking = false;
        _palette = null;
        _palettes.Clear();
    }

    private void Interleave() {
        var nameField = typeof(UiBuilder).GetField("plugin", BindingFlags.NonPublic | BindingFlags.Instance)!;
        string? PluginOf(Delegate d) => d.Target is UiBuilder ub && nameField.GetValue(ub) is { } lp ? lp.GetType().GetProperty("InternalName")?.GetValue(lp) as string : null;

        Rewrite(list => list
            .Where(d => d.Target is not Marker)
            .SelectMany(d => new[] { MarkerDelegate(new Marker(this, PluginOf(d))), d })
            .Append(MarkerDelegate(new Marker(this, null, end: true))));
    }

    private Delegate MarkerDelegate(Marker m) => Delegate.CreateDelegate(_drawField.FieldType, m, nameof(Marker.Invoke));

    private void Rewrite(Func<Delegate[], IEnumerable<Delegate>> transform) {
        while (true) {
            var cur = (Delegate?)_drawField.GetValue(_interfaceManager);
            if (cur == null) return;
            var next = Delegate.Combine([.. transform(cur.GetInvocationList())])!;
            if (ReferenceEquals(_casDraw(_interfaceManager, next, cur), cur)) {
                _lastWritten = next;
                return;
            }
        }
    }

    private bool BlockColour(ImGuiCol idx)
        => _blocking && (Config.BlockTextColours || idx is not (ImGuiCol.Text or ImGuiCol.TextDisabled or ImGuiCol.PlotLines or ImGuiCol.PlotLinesHovered or ImGuiCol.PlotHistogram or ImGuiCol.PlotHistogramHovered));

    // re-push the current value instead of skipping so the plugin's pops stay balanced
    private void PushColorVec4(ImGuiCol idx, Vector4* col) {
        if (BlockColour(idx)) {
            _palette?.Record(PaletteKey(ImGui.ColorConvertFloat4ToU32(*col), IsTextCol(idx)), idx);
            var current = ImGui.GetStyle().Colors[(int)idx];
            PushColorVec4Hook!.Original(idx, &current);
            return;
        }
        PushColorVec4Hook!.Original(idx, col);
    }

    private void PushColorU32(ImGuiCol idx, uint col) {
        if (BlockColour(idx)) {
            _palette?.Record(PaletteKey(col, IsTextCol(idx)), idx);
            var current = ImGui.GetStyle().Colors[(int)idx];
            PushColorVec4Hook!.Original(idx, &current);
            return;
        }
        PushColorU32Hook!.Original(idx, col);
    }

    // keep the plugin's alpha on top of the style colour's so translucent overlays (hover/selection tints) stay translucent
    // text and shapes are keyed separately, plugins reuse the same grey for muted text and e.g. separators
    private static bool IsTextCol(ImGuiCol idx) => idx is ImGuiCol.Text or ImGuiCol.TextDisabled;
    private static uint PaletteKey(uint col, bool text) => col & 0xFFFFFF | (text ? 1u << 24 : 0);

    private uint Remap(uint col, bool text) {
        if (_palette == null) return col;
        var key = PaletteKey(col, text);
        var colors = ImGui.GetStyle().Colors;
        Vector4 c;
        if (_palette.Slots.TryGetValue(key, out var idx))
            c = colors[(int)idx];
        else {
            if (!_palette.Blends.TryGetValue(key, out var blend)) {
                if (_palette.Blends.Count > 4096) _palette.Blends.Clear();
                _palette.Blends[key] = blend = FindBlend(_palette, key);
            }
            if (blend is not var (a, b, t)) return col;
            c = Vector4.Lerp(colors[(int)a], colors[(int)b], t);
        }
        c.W *= (col >> 24) / 255f;
        return ImGui.ColorConvertFloat4ToU32(c);
    }

    // col = a + t(b - a) on every channel (within rounding) for two same-kind slots; narrowest pair wins since greys fit many pairs
    private static (ImGuiCol, ImGuiCol, float)? FindBlend(Palette palette, uint key) {
        static Vector3 Rgb(uint k) => new(k & 0xFF, (k >> 8) & 0xFF, (k >> 16) & 0xFF);
        var c = Rgb(key);
        var slots = palette.Slots.Where(s => (s.Key >> 24) == (key >> 24)).Select(s => (Rgb: Rgb(s.Key), s.Value)).ToArray();
        (ImGuiCol, ImGuiCol, float)? best = null;
        var bestSpan = float.MaxValue;
        for (var i = 0; i < slots.Length; i++)
            for (var j = i + 1; j < slots.Length; j++) {
                var (a, b) = (slots[i].Rgb, slots[j].Rgb);
                var d = b - a;
                var span = MathF.Abs(d.X) + MathF.Abs(d.Y) + MathF.Abs(d.Z);
                if (span >= bestSpan) continue;
                var t = MathF.Abs(d.X) >= MathF.Abs(d.Y) && MathF.Abs(d.X) >= MathF.Abs(d.Z) ? (c.X - a.X) / d.X
                    : MathF.Abs(d.Y) >= MathF.Abs(d.Z) ? (c.Y - a.Y) / d.Y : (c.Z - a.Z) / d.Z;
                if (t is <= 0 or >= 1 || float.IsNaN(t)) continue;
                var err = Vector3.Abs(a + d * t - c);
                if (err.X > 1.5f || err.Y > 1.5f || err.Z > 1.5f) continue;
                best = (slots[i].Value, slots[j].Value, t);
                bestSpan = span;
            }
        return best;
    }

    private byte Begin(byte* name, byte* open, ImGuiWindowFlags flags) {
        _depth++;
        return BeginHook!.Original(name, open, flags);
    }

    private void End() {
        _depth--;
        EndHook!.Original();
    }

    private bool BlockSpacing => _blocking && Config.BlockSpacing && _depth <= 0;

    private void PushVarVec2(ImGuiStyleVar idx, Vector2 val) {
        if (BlockSpacing) {
            var s = ImGui.GetStyle();
            val = idx switch {
                ImGuiStyleVar.WindowPadding => s.WindowPadding,
                ImGuiStyleVar.FramePadding => s.FramePadding,
                ImGuiStyleVar.ItemSpacing => s.ItemSpacing,
                ImGuiStyleVar.ItemInnerSpacing => s.ItemInnerSpacing,
                ImGuiStyleVar.CellPadding => s.CellPadding,
                _ => val,
            };
        }
        PushVarVec2Hook!.Original(idx, val);
    }

    private void PushVarFloat(ImGuiStyleVar idx, float val) {
        if (BlockSpacing) {
            var s = ImGui.GetStyle();
            val = idx switch {
                ImGuiStyleVar.ScrollbarSize => s.ScrollbarSize,
                ImGuiStyleVar.IndentSpacing => s.IndentSpacing,
                ImGuiStyleVar.GrabMinSize => s.GrabMinSize,
                _ => val,
            };
        }
        if (_blocking && Config.BlockRounding) {
            var s = ImGui.GetStyle();
            val = idx switch {
                ImGuiStyleVar.WindowRounding => s.WindowRounding,
                ImGuiStyleVar.ChildRounding => s.ChildRounding,
                ImGuiStyleVar.FrameRounding => s.FrameRounding,
                ImGuiStyleVar.PopupRounding => s.PopupRounding,
                ImGuiStyleVar.ScrollbarRounding => s.ScrollbarRounding,
                ImGuiStyleVar.GrabRounding => s.GrabRounding,
                ImGuiStyleVar.TabRounding => s.TabRounding,
                ImGuiStyleVar.WindowBorderSize => s.WindowBorderSize,
                ImGuiStyleVar.ChildBorderSize => s.ChildBorderSize,
                ImGuiStyleVar.PopupBorderSize => s.PopupBorderSize,
                ImGuiStyleVar.FrameBorderSize => s.FrameBorderSize,
                _ => val,
            };
        }
        PushVarFloatHook!.Original(idx, val);
    }

    protected override void DrawCustomConfig() {
        ImGui.DrawSection("Plugins");

        // someone will say it's hypocritical to not allow my own plugin to be selected. go ahead and get rid of this check and see the nothing that changes because I don't override dal's theme.
        var plugins = Svc.Interface.InstalledPlugins.Where(p => p.InternalName != Svc.Interface.InternalName).OrderBy(p => p.Name).ToList();
        if (ImGui.Button("Select All")) {
            Config.Plugins.UnionWith(plugins.Select(p => p.InternalName));
            ConfigService.Get().Save();
        }
        ImGui.SameLine();
        if (ImGui.Button("Unselect All")) {
            Config.Plugins.Clear();
            ConfigService.Get().Save();
        }
        foreach (var p in plugins) {
            var on = Config.Plugins.Contains(p.InternalName);
            if (ImGui.Checkbox($"{p.Name}{(p.IsDev ? " (dev)" : "")}##{p.InternalName}", ref on)) {
                if (on) Config.Plugins.Add(p.InternalName);
                else Config.Plugins.Remove(p.InternalName);
                ConfigService.Get().Save();
            }
        }
    }
}
