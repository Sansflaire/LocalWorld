using System;
using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using Lumina.Data.Files;

namespace LocalWorld.Viewport;

/// <summary>
/// Loads an MDL file directly from MdlFile raw bytes — bypasses Lumina.Models.Models.Model
/// which crashes on modern FFXIV MDL files due to missing VertexType cases.
///
/// Vertex layout written: pos3 + norm3 + uv2 (8 floats per vertex).
/// </summary>
public sealed class ModelLoader : IDisposable
{
    public bool    IsReady { get; private set; }
    public string? Error   { get; private set; }

    private readonly ViewportRenderer        _renderer;
    private readonly CancellationTokenSource _cts  = new();
    private readonly Task                    _task;

    public ModelLoader(string mdlPath, ViewportRenderer renderer)
    {
        _renderer = renderer;
        _task     = Task.Run(() => Load(mdlPath, _cts.Token));
    }

    private void Load(string path, CancellationToken ct)
    {
        try
        {
            Plugin.Log.Info($"[LocalWorld] ModelLoader: loading {path}");

            // Use Lumina GameData directly — DataManager.GetFile fails for some demihuman paths.
            var luminaGd = Plugin.DataManager.GetType()
                .GetProperty("GameData",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                ?.GetValue(Plugin.DataManager) as Lumina.GameData;

            MdlFile? mdlFile = null;
            if (luminaGd != null)
                try { mdlFile = luminaGd.GetFile<MdlFile>(path); } catch { }
            mdlFile ??= Plugin.DataManager.GetFile<MdlFile>(path);

            if (mdlFile == null)
            {
                Fail($"File not found: {path}");
                return;
            }

            var data = mdlFile.Data;
            if (data == null || data.Length == 0)
            {
                Fail("MdlFile.Data is null or empty");
                return;
            }

            // Pick LOD 0 (High)
            const int lodIdx = 0;
            var lod = mdlFile.Lods[lodIdx];

            Plugin.Log.Info($"[LocalWorld] ModelLoader: LodCount={mdlFile.FileHeader.LodCount}, " +
                            $"LOD0 meshIndex={lod.MeshIndex}, meshCount={lod.MeshCount}");

            if (lod.MeshCount == 0)
            {
                Fail("LOD0 has no meshes");
                return;
            }

            if (ct.IsCancellationRequested) return;

            uint lodVtxBase = mdlFile.FileHeader.VertexOffset[lodIdx];
            uint lodIdxBase = mdlFile.FileHeader.IndexOffset[lodIdx];

            Plugin.Log.Info($"[LocalWorld] ModelLoader: vtxBase=0x{lodVtxBase:X}, idxBase=0x{lodIdxBase:X}, " +
                            $"vtxBufSize={mdlFile.FileHeader.VertexBufferSize[lodIdx]}, " +
                            $"idxBufSize={mdlFile.FileHeader.IndexBufferSize[lodIdx]}");

            var allMeshData = new (float[], ushort[])[lod.MeshCount];
            var boundsMin   = new Vector3(float.MaxValue);
            var boundsMax   = new Vector3(float.MinValue);

            for (int mi = 0; mi < lod.MeshCount; mi++)
            {
                int   meshIdx = lod.MeshIndex + mi;
                var   mesh    = mdlFile.Meshes[meshIdx];
                var   elems   = mdlFile.VertexDeclarations[meshIdx].VertexElements;

                Plugin.Log.Info($"[LocalWorld] Mesh {mi}: verts={mesh.VertexCount}, idx={mesh.IndexCount}");

                var verts = new float[mesh.VertexCount * 8];
                int vi    = 0;

                for (int v = 0; v < mesh.VertexCount; v++)
                {
                    var pos  = Vector3.Zero;
                    var norm = Vector3.UnitY;
                    var uv   = Vector2.Zero;

                    foreach (var elem in elems)
                    {
                        long attrOff = lodVtxBase
                                     + mesh.VertexBufferOffset[elem.Stream]
                                     + (long)v * mesh.VertexBufferStride[elem.Stream]
                                     + elem.Offset;

                        switch (elem.Usage)
                        {
                            case 0: pos  = ReadVec3(data, attrOff, elem.Type); break; // Position
                            case 3: norm = ReadVec3(data, attrOff, elem.Type); break; // Normal
                            case 4: if (elem.UsageIndex == 0) uv = ReadVec2(data, attrOff, elem.Type); break; // UV0 only (UsageIndex disambiguates UV0 vs UV1)
                        }
                    }

                    verts[vi++] = pos.X;  verts[vi++] = pos.Y;  verts[vi++] = pos.Z;
                    verts[vi++] = norm.X; verts[vi++] = norm.Y; verts[vi++] = norm.Z;
                    verts[vi++] = uv.X;   verts[vi++] = uv.Y;

                    boundsMin = Vector3.Min(boundsMin, pos);
                    boundsMax = Vector3.Max(boundsMax, pos);
                }

                // Read index buffer
                long   idxByteOffset = lodIdxBase + mesh.StartIndex * 2L;
                var    indices       = new ushort[mesh.IndexCount];
                for (int i = 0; i < mesh.IndexCount; i++)
                    indices[i] = BinaryPrimitives.ReadUInt16LittleEndian(
                        data.AsSpan((int)(idxByteOffset + i * 2)));

                allMeshData[mi] = (verts, indices);
            }

            if (ct.IsCancellationRequested) return;

            var center  = (boundsMin + boundsMax) * 0.5f;
            var extents = boundsMax - boundsMin;
            float maxExt = MathF.Max(MathF.Max(extents.X, extents.Y), extents.Z);
            float scale  = maxExt > 0 ? 2.0f / maxExt : 1.0f;

            Plugin.Log.Info($"[LocalWorld] ModelLoader: {lod.MeshCount} mesh(es), " +
                            $"bounds={extents}, scale={scale:F3}");

            // Try to load the primary diffuse texture for preview.
            // Uses the same variant-suffix strategy as WorldMeshLoader.
            byte[]? rawTex = null;
            int     texW   = 0, texH = 0;
            var     texFmt = Vortice.DXGI.Format.Unknown;
            try
            {
                var texCandidates = DeriveTexPaths(path, mdlFile, luminaGd)
                    .Concat(FindTexPathsViaMtrl(path, mdlFile, luminaGd));
                foreach (var texPath in texCandidates)
                {
                    TexFile? t = null;
                    if (luminaGd != null) try { t = luminaGd.GetFile<TexFile>(texPath); } catch { }
                    t ??= Plugin.DataManager.GetFile<TexFile>(texPath);
                    if (t?.Data == null || t.Data.Length < 32) continue;

                    uint fmt = BinaryPrimitives.ReadUInt32LittleEndian(t.Data.AsSpan(4));
                    int  w   = BinaryPrimitives.ReadUInt16LittleEndian(t.Data.AsSpan(8));
                    int  h   = BinaryPrimitives.ReadUInt16LittleEndian(t.Data.AsSpan(10));
                    var  f   = fmt switch
                    {
                        0x3420 => Vortice.DXGI.Format.BC1_UNorm,
                        0x3430 => Vortice.DXGI.Format.BC2_UNorm,
                        0x3431 => Vortice.DXGI.Format.BC3_UNorm,
                        0x1450 or 0x1451 => Vortice.DXGI.Format.B8G8R8A8_UNorm,
                        _ => Vortice.DXGI.Format.Unknown,
                    };
                    if (f == Vortice.DXGI.Format.Unknown || w <= 0 || h <= 0) continue;

                    rawTex = t.Data; texW = w; texH = h; texFmt = f;
                    Plugin.Log.Info($"[LocalWorld] ModelLoader: diffuse tex {texPath} ({w}×{h})");
                    break;
                }
            }
            catch (Exception tex) { Plugin.Log.Warning($"[LocalWorld] Diffuse tex load failed: {tex.Message}"); }

            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                if (ct.IsCancellationRequested) return;
                _renderer.UploadMeshes(allMeshData, center, scale);
                if (rawTex != null && texFmt != Vortice.DXGI.Format.Unknown)
                    _renderer.UploadTexture(rawTex, texW, texH, texFmt);
                IsReady = true;
            });
        }
        catch (Exception ex)
        {
            Fail($"{ex.GetType().Name}: {ex.Message}");
            Plugin.Log.Error(ex, $"[LocalWorld] ModelLoader failed on {path}");
            if (ex.InnerException != null)
                Plugin.Log.Error(ex.InnerException, "[LocalWorld] ModelLoader inner exception");
        }
    }

    // ── Attribute readers ──────────────────────────────────────────────────────

    // VertexType byte constants (full table from xivModdingFramework VertexDataType.cs):
    //   1 = Float2      (2×f32, 8 bytes)
    //   2 = Single3     (3×f32, 12 bytes)
    //   3 = Single4     (4×f32, 16 bytes)
    //   5 = UInt        (4 bytes, opaque)
    //   8 = ByteFloat4  (4×s8 SNorm, 4 bytes)
    //   9 = Short2n     (2×s16 SNorm, 4 bytes)
    //  10 = Short4n     (4×s16 SNorm, 8 bytes)
    //  11 = Ushort2n    (2×u16 UNorm, 4 bytes)
    //  12 = Ushort4n    (4×u16 UNorm, 8 bytes)
    //  13 = Half2       (2×f16, 4 bytes)
    //  14 = Half4       (4×f16, 8 bytes)
    // Unknown types: return zero (caller uses default value).

    private static Vector3 ReadVec3(byte[] data, long offset, byte type)
    {
        var d = data.AsSpan();
        return type switch
        {
            2  => new Vector3(RF32(d, offset), RF32(d, offset + 4), RF32(d, offset + 8)), // Single3
            3  => new Vector3(RF32(d, offset), RF32(d, offset + 4), RF32(d, offset + 8)), // Single4 (XYZ)
            1  => new Vector3(RF32(d, offset), RF32(d, offset + 4), 0f),                  // Float2 (XY, Z=0)
            14 => new Vector3(RF16(d, offset), RF16(d, offset + 2), RF16(d, offset + 4)), // Half4 (XYZ)
            13 => new Vector3(RF16(d, offset), RF16(d, offset + 2), 0f),                  // Half2 (XY, Z=0)
            8  => new Vector3(                                                              // ByteFloat4 = SNorm8
                       (sbyte)data[offset]     / 127f,
                       (sbyte)data[offset + 1] / 127f,
                       (sbyte)data[offset + 2] / 127f),
            9  => new Vector3(RS16n(d, offset), RS16n(d, offset + 2), 0f),                // Short2n (XY, Z=0)
            10 => new Vector3(RS16n(d, offset), RS16n(d, offset + 2), RS16n(d, offset + 4)), // Short4n (XYZ)
            11 => new Vector3(RU16n(d, offset), RU16n(d, offset + 2), 0f),                // Ushort2n (XY, Z=0)
            12 => new Vector3(RU16n(d, offset), RU16n(d, offset + 2), RU16n(d, offset + 4)), // Ushort4n (XYZ)
            _  => Vector3.Zero,
        };
    }

    private static Vector2 ReadVec2(byte[] data, long offset, byte type)
    {
        var d = data.AsSpan();
        return type switch
        {
            13 => new Vector2(RF16(d, offset), RF16(d, offset + 2)), // Half2
            14 => new Vector2(RF16(d, offset), RF16(d, offset + 2)), // Half4 (UV = XY)
            2  => new Vector2(RF32(d, offset), RF32(d, offset + 4)), // Single3 (UV = XY)
            3  => new Vector2(RF32(d, offset), RF32(d, offset + 4)), // Single4 (UV = XY)
            1  => new Vector2(RF32(d, offset), RF32(d, offset + 4)), // Float2
            9  => new Vector2(RS16n(d, offset), RS16n(d, offset + 2)), // Short2n
            10 => new Vector2(RS16n(d, offset), RS16n(d, offset + 2)), // Short4n (UV = XY)
            11 => new Vector2(RU16n(d, offset), RU16n(d, offset + 2)), // Ushort2n
            12 => new Vector2(RU16n(d, offset), RU16n(d, offset + 2)), // Ushort4n (UV = XY)
            _  => Vector2.Zero,
        };
    }

    private static float RF32(Span<byte> d, long off) =>
        BinaryPrimitives.ReadSingleLittleEndian(d.Slice((int)off, 4));

    private static float RF16(Span<byte> d, long off) =>
        (float)BinaryPrimitives.ReadHalfLittleEndian(d.Slice((int)off, 2));

    private static float RS16n(Span<byte> d, long off) =>
        BinaryPrimitives.ReadInt16LittleEndian(d.Slice((int)off, 2)) / 32767f;

    private static float RU16n(Span<byte> d, long off) =>
        BinaryPrimitives.ReadUInt16LittleEndian(d.Slice((int)off, 2)) / 65535f;

    // ── Texture path ──────────────────────────────────────────────────────────

    // Yields candidate diffuse texture paths for the given MDL.
    // Reads the first material name from the MDL to derive the variant suffix (_b, _a, etc.)
    // then falls back to trying all common suffixes. Returns empty for non-chara paths.
    private static System.Collections.Generic.IEnumerable<string> DeriveTexPaths(
        string mdlPath, MdlFile mdl, Lumina.GameData? luminaGd)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            mdlPath,
            @"^(chara/(?:monster|demihuman)/[md]\d+/obj/body/[bd]\d+)/model/([md]\d+b\d+)\.mdl$");
        if (!m.Success) yield break;

        string texBase = $"{m.Groups[1].Value}/texture/v01_{m.Groups[2].Value}";

        // Try to read the first material name to get the variant suffix (e.g. _b from mt_m0002b0004_b.mtrl)
        string? knownSuffix = null;
        if (mdl.MaterialNameOffsets?.Length > 0 && mdl.Strings != null)
        {
            int start = (int)mdl.MaterialNameOffsets[0];
            if (start >= 0 && start < mdl.Strings.Length)
            {
                int end = start;
                while (end < mdl.Strings.Length && mdl.Strings[end] != 0) end++;
                var matName = System.Text.Encoding.UTF8.GetString(mdl.Strings, start, end - start);
                var sm = System.Text.RegularExpressions.Regex.Match(
                    matName, @"mt_[md]\d+b\d+(_[a-z])\.mtrl$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (sm.Success) knownSuffix = sm.Groups[1].Value;
            }
        }

        if (knownSuffix != null)
            yield return $"{texBase}{knownSuffix}_d.tex";

        foreach (var s in new[] { "_b", "_a", "_c", "" })
            if (s != knownSuffix)
                yield return $"{texBase}{s}_d.tex";
    }

    // For bg/ paths: read each material's .mtrl file and return any _d.tex paths found.
    private static System.Collections.Generic.IEnumerable<string> FindTexPathsViaMtrl(
        string mdlPath, MdlFile mdl, Lumina.GameData? luminaGd)
    {
        if (mdl.MaterialNameOffsets == null || mdl.Strings == null) yield break;

        int modelDirIdx = mdlPath.LastIndexOf("/model/", StringComparison.Ordinal);
        string baseDir  = modelDirIdx >= 0 ? mdlPath[..modelDirIdx] : "";

        foreach (var offset in mdl.MaterialNameOffsets)
        {
            int start = (int)offset;
            if (start < 0 || start >= mdl.Strings.Length) continue;
            int end = start;
            while (end < mdl.Strings.Length && mdl.Strings[end] != 0) end++;
            var rawMat = System.Text.Encoding.UTF8.GetString(mdl.Strings, start, end - start);
            if (string.IsNullOrEmpty(rawMat)) continue;

            string[] mtrlCandidates = rawMat.StartsWith('/')
                ? [$"{baseDir}/material/v0001/{rawMat.TrimStart('/')}",
                   $"{baseDir}/material/{rawMat.TrimStart('/')}"]
                : [rawMat];

            foreach (var mtrlPath in mtrlCandidates)
            {
                MtrlFile? mtrl = null;
                if (luminaGd != null) try { mtrl = luminaGd.GetFile<MtrlFile>(mtrlPath); } catch { }
                mtrl ??= Plugin.DataManager.GetFile<MtrlFile>(mtrlPath);
                if (mtrl?.TextureOffsets == null || mtrl.Strings == null) continue;

                foreach (var to in mtrl.TextureOffsets)
                {
                    int ts = (int)to.Offset;
                    if (ts < 0 || ts >= mtrl.Strings.Length) continue;
                    int te = ts;
                    while (te < mtrl.Strings.Length && mtrl.Strings[te] != 0) te++;
                    var rawTex = System.Text.Encoding.UTF8.GetString(mtrl.Strings, ts, te - ts);
                    if (string.IsNullOrEmpty(rawTex)) continue;
                    if (!rawTex.EndsWith("_d.tex", StringComparison.OrdinalIgnoreCase)) continue;

                    yield return rawTex.StartsWith("--")
                        ? $"{baseDir}/texture/{rawTex[2..]}"
                        : rawTex;
                }
                break; // used first mtrl that loaded
            }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void Fail(string msg)
    {
        Error   = msg;
        IsReady = true; // mark done so loaderRunning goes false
        Plugin.Log.Warning($"[LocalWorld] ModelLoader: {msg}");
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
