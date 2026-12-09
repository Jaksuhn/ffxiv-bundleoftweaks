using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ComplexTweaks.UI;

public static class AsciiSplash {
    private sealed record Splash(int Cols, int Rows, char[] Chars, uint[] Colours, char[] Distinct, int[] Counts);
    private struct Quad { public int Tex; public float X0, Y0, X1, Y1, U0, V0, U1, V1; } // glyph scaled to the splash font size

    private static readonly Lock _lock = new();
    private static int _generation; // bumped on reset so stale builds get dropped
    private static Task? _buildTask;
    private static volatile Splash? _art;
    private static volatile bool _failed;
    private static int _cols; // 0 = not measured yet
    private static float _cell;
    private const float FontScale = 0.5f;

    public static void Reset() {
        lock (_lock) {
            _generation++;
            _buildTask = null;
            _art = null;
            _failed = false;
            _cols = 0;
        }
    }

    private static ref readonly Guid GUID_ContainerFormatPng // straight from terrafx
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            ReadOnlySpan<byte> data = [
                0xF4, 0xFA, 0x7C, 0x1B,
                0x3F, 0x71,
                0x3C, 0x47,
                0xBB,
                0xCD,
                0x61,
                0x37,
                0x42,
                0x5F,
                0xAE,
                0xAF
            ];

            return ref Unsafe.As<byte, Guid>(ref MemoryMarshal.GetReference(data));
        }
    }

    public static unsafe void Draw(int maxWidthChars = 80) {
        if (_cols == 0) {
            ImGui.SetWindowFontScale(FontScale);
            _cell = Math.Max(ImGui.CalcTextSize("M").X, ImGui.GetTextLineHeight());
            var avail = ImGui.GetContentRegionAvail();
            var maxRows = Math.Max(1, (int)((avail.Y - _cell * 2) / _cell));
            var maxCols = Math.Max(1, (int)(avail.X / _cell));
            _cols = Math.Min(Math.Min(maxCols, maxRows), Math.Clamp(maxWidthChars, 32, 400)); // square since icons are square
            ImGui.SetWindowFontScale(1f);
        }

        var art = _art;
        if (art is null) {
            EnsureStarted();
            ImGui.PushCursorY(10);
            ImGui.Text(_failed ? "Failed to build ASCII splash." : "Loading icon…");
            return;
        }

        ImGui.SetWindowFontScale(FontScale);
        var font = ImGui.GetFont();
        var scale = ImGui.GetFontSize() / font.FontSize;
        ImGui.SetWindowFontScale(1f);

        // one FindGlyph per distinct char rather than one AddText per cell
        var quads = stackalloc Quad[128];
        var counts = stackalloc int[64]; // quads per atlas texture
        for (var k = 0; k < art.Distinct.Length; k++) {
            var c = art.Distinct[k];
            var g = font.FindGlyph(c);
            if (g == null || g->Visible == 0) {
                quads[c].Tex = -1;
                continue;
            }
            var tex = (int)Math.Min(g->TextureIndex, 63);
            quads[c] = new() { Tex = tex, X0 = g->X0 * scale, Y0 = g->Y0 * scale, X1 = g->X1 * scale, Y1 = g->Y1 * scale, U0 = g->U0, V0 = g->V0, U1 = g->U1, V1 = g->V1 };
            counts[tex] += art.Counts[k];
        }

        var dl = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        origin.X += Math.Max(0, (ImGui.GetContentRegionAvail().X - art.Cols * _cell) * 0.5f);

        for (var tex = 0; tex < 64; tex++) {
            if (counts[tex] == 0)
                continue;

            dl.PushTextureID(font.ContainerAtlas.Textures[tex].TexID);
            dl.PrimReserve(counts[tex] * 6, counts[tex] * 4);
            var d = dl.Handle;
            var vtx = d->VtxWritePtr;
            var idx = d->IdxWritePtr;
            var baseIdx = d->VtxCurrentIdx;

            var i = 0;
            var y = origin.Y;
            for (var row = 0; row < art.Rows; row++, y += _cell) {
                var x = origin.X;
                for (var col = 0; col < art.Cols; col++, i++, x += _cell) {
                    ref var q = ref quads[art.Chars[i]];
                    if (q.Tex != tex)
                        continue;

                    // same maths as ImFont::RenderText, which floors the pen position
                    var (px, py) = (MathF.Floor(x), MathF.Floor(y));
                    var colour = art.Colours[i];
                    vtx[0].Pos = new(px + q.X0, py + q.Y0); vtx[0].Uv = new(q.U0, q.V0); vtx[0].Col = colour;
                    vtx[1].Pos = new(px + q.X1, py + q.Y0); vtx[1].Uv = new(q.U1, q.V0); vtx[1].Col = colour;
                    vtx[2].Pos = new(px + q.X1, py + q.Y1); vtx[2].Uv = new(q.U1, q.V1); vtx[2].Col = colour;
                    vtx[3].Pos = new(px + q.X0, py + q.Y1); vtx[3].Uv = new(q.U0, q.V1); vtx[3].Col = colour;
                    var b = (ushort)baseIdx;
                    idx[0] = b; idx[1] = (ushort)(b + 1); idx[2] = (ushort)(b + 2);
                    idx[3] = b; idx[4] = (ushort)(b + 2); idx[5] = (ushort)(b + 3);
                    vtx += 4;
                    idx += 6;
                    baseIdx += 4;
                }
            }

            d->VtxWritePtr = vtx;
            d->IdxWritePtr = idx;
            d->VtxCurrentIdx = baseIdx;
            dl.PopTextureID();
        }

        ImGui.Dummy(new Vector2(ImGui.GetContentRegionAvail().X, art.Rows * _cell));
    }

    private static void EnsureStarted() {
        lock (_lock) {
            if (_buildTask != null)
                return;
            var (generation, cols) = (_generation, _cols);
            _buildTask = Task.Run(() => BuildAsync(generation, cols));
        }
    }

    private static async Task BuildAsync(int generation, int cols) {
        Splash? art = null;
        try {
            uint iconId = 0;
            for (var attempt = 0; attempt < 30 && art is null; attempt++) {
                if (iconId == 0) {
                    var candidate = (uint)Random.Shared.Next(0, 100_000); // everything above 100k is way too complex
                    if (!ITextureProvider.Get().TryGetIconPath(new GameIconLookup(candidate), out _))
                        continue;
                    iconId = candidate;
                }

                try {
                    using var rented = await ITextureProvider.Get().GetFromGameIcon(new GameIconLookup(iconId)).RentAsync().ConfigureAwait(false);
                    using var image = await WrapToImageAsync(rented).ConfigureAwait(false);
                    art = BuildSplash(image, cols);
                    IPluginLog.Get().Debug($"[{nameof(AsciiSplash)}] Chosen icon: #{iconId}");
                }
                catch {
                    // every few attempts, pick a new candidate
                    if (attempt % 5 == 4)
                        iconId = 0;
                }
            }
        }
        catch { }

        lock (_lock) {
            if (generation != _generation)
                return;
            _art = art;
            _failed = art is null;
        }
    }

    private static async Task<Image<Rgba32>> WrapToImageAsync(IDalamudTextureWrap wrap) {
        try {
            using var ms = new MemoryStream();
            await ITextureReadbackProvider.Get().SaveToStreamAsync(wrap, GUID_ContainerFormatPng, ms, props: null, leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
            ms.Position = 0;
            return Image.Load<Rgba32>(ms);
        }
        catch (Exception ex) {
            IPluginLog.Get().Warning($"AsciiSplash PNG save failed; falling back to raw. {ex.Message}");
        }

        var tuple = await ITextureReadbackProvider.Get().GetRawImageAsync(wrap, default, leaveWrapOpen: true).ConfigureAwait(false);
        var specs = tuple.Specification;
        var bytes = tuple.RawData;

        var width = specs.Width;
        var height = specs.Height;
        var pitch = specs.Pitch;
        var dxgi = specs.DxgiFormat;

        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor => {
            for (var y = 0; y < height; y++) {
                var dst = accessor.GetRowSpan(y);
                var srcOffset = y * pitch;
                for (var x = 0; x < width; x++) {
                    var i = srcOffset + (x * 4);
                    if (i + 3 >= bytes.Length)
                        break;

                    // 28/87 are common; treat SRGB variants same as UNORM for byte order
                    if (dxgi == 87) // B8G8R8A8
                        dst[x] = new Rgba32(bytes[i + 2], bytes[i + 1], bytes[i + 0], bytes[i + 3]);
                    else // assume R8G8B8A8 or similar
                        dst[x] = new Rgba32(bytes[i + 0], bytes[i + 1], bytes[i + 2], bytes[i + 3]);
                }
            }
        });

        return image;
    }

    private static Splash BuildSplash(Image<Rgba32> image, int cols) {
        using var resized = image.Clone(ctx => ctx.Resize(new ResizeOptions {
            Size = new Size(cols, cols),
            Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.NearestNeighbor
        }));

        var chars = new char[cols * cols];
        var colours = new uint[cols * cols];
        resized.ProcessPixelRows(accessor => {
            for (var y = 0; y < accessor.Height; y++) {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < cols; x++) {
                    var p = row[x];
                    var brightness = (0.299 * p.R + 0.587 * p.G + 0.114 * p.B) / 255.0;
                    var ch = Img2Ascii.MapBrightnessToAscii(Math.Pow(brightness, 0.5), detailed: true);
                    chars[y * cols + x] = ch < 128 ? ch : ' '; // glyph table in Draw is ascii only
                    static uint Boost(byte c) => (uint)Math.Min(255, (int)(c * 1.4f));
                    colours[y * cols + x] = 0xFF000000 | Boost(p.B) << 16 | Boost(p.G) << 8 | Boost(p.R); // ImGui packs ABGR
                }
            }
        });

        var groups = chars.GroupBy(c => c).ToArray();
        return new(cols, cols, chars, colours, [.. groups.Select(g => g.Key)], [.. groups.Select(g => g.Count())]);
    }
}
