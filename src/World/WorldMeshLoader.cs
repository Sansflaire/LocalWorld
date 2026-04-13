using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

using Lumina.Data.Files;

using Vortice.DXGI;

namespace LocalWorld.World;

/// <summary>
/// Loads any MDL file (bg/ or chara/) on a background thread.
/// Produces per-submesh float[n*8] vertex arrays (pos3+norm3+uv2) and ushort[] index arrays.
/// No auto-scaling — coordinates are in game units (yalms).
/// </summary>
internal sealed class WorldMeshLoader : IDisposable
{
    public bool IsReady { get; private set; }
    public string? Error { get; private set; }

    // Available once IsReady && Error == null
    // MaterialIndex is the MDL mesh's material slot — used to pick the correct texture.
    public (float[] Verts, ushort[] Indices, int MaterialIndex)[] Meshes { get; private set; }
        = Array.Empty<(float[], ushort[], int)>();

    /// <summary>Model-space AABB — computed from all vertex positions after loading.</summary>
    public Vector3 MeshMin { get; private set; }
    public Vector3 MeshMax { get; private set; }

    // Per-material diffuse texture data, indexed by material slot (parallel to MDL materials array).
    // Null entry = no diffuse found for that material.
    public record struct TexData(byte[] Raw, int Width, int Height, Format Fmt);
    public TexData?[] MatTextures { get; private set; } = Array.Empty<TexData?>();

    // Diagnostic string set during texture search — readable via status API for debugging.
    public string TexDiag { get; private set; } = "";

    private readonly CancellationTokenSource _cts = new();

    public WorldMeshLoader(string mdlPath)
    {
        Task.Run(() => Load(mdlPath, _cts.Token));
    }

    private void Load(string path, CancellationToken ct)
    {
        try
        {
            // Use the Lumina GameData directly (same reflection trick as BrowserWindow scan —
            // Plugin.DataManager.GetFile<MdlFile> fails for some demihuman/bg paths).
            var luminaGd = Plugin.DataManager.GetType()
                .GetProperty("GameData",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                ?.GetValue(Plugin.DataManager) as Lumina.GameData;

            MdlFile? mdl = null;
            if (luminaGd != null)
                try { mdl = luminaGd.GetFile<MdlFile>(path); } catch { }

            if (mdl == null)
                mdl = Plugin.DataManager.GetFile<MdlFile>(path);

            if (mdl == null)
            {
                Fail($"MDL not found: {path}");
                return;
            }

            if (ct.IsCancellationRequested) { IsReady = true; return; }

            var results = new List<(float[], ushort[], int)>();

            // LOD 0
            if (mdl.FileHeader.LodCount == 0 || mdl.Lods.Length == 0)
            {
                Fail("No LODs in MDL");
                return;
            }

            var lod = mdl.Lods[0];
            uint lodVtxBase = mdl.FileHeader.VertexOffset[0];
            uint lodIdxBase = mdl.FileHeader.IndexOffset[0];
            var  data       = mdl.Data;

            for (int mi = 0; mi < lod.MeshCount; mi++)
            {
                if (ct.IsCancellationRequested) { IsReady = true; return; }
                int meshIdx = lod.MeshIndex + mi;
                if (meshIdx >= mdl.Meshes.Length) break;
                try
                {
                    var (v, idx) = ExtractMesh(mdl, data, meshIdx, lodVtxBase, lodIdxBase);
                    if (v.Length > 0 && idx.Length > 0)
                        results.Add((v, idx, mdl.Meshes[meshIdx].MaterialIndex));
                }
                catch (Exception ex)
                {
                    Plugin.Log.Warning($"[LocalWorld] WorldMeshLoader: mesh {mi} failed: {ex.Message}");
                }
            }

            if (results.Count == 0)
            {
                Fail("No usable submeshes extracted");
                return;
            }

            Meshes = results.ToArray();

            // Compute model-space AABB from all vertex positions (pos is at stride-8 offsets 0,1,2)
            var bMin = new Vector3(float.MaxValue);
            var bMax = new Vector3(float.MinValue);
            foreach (var (v, _, _) in results)
            {
                for (int i = 0; i < v.Length; i += 8)
                {
                    var p = new Vector3(v[i], v[i + 1], v[i + 2]);
                    bMin = Vector3.Min(bMin, p);
                    bMax = Vector3.Max(bMax, p);
                }
            }
            if (bMin.X <= bMax.X) { MeshMin = bMin; MeshMax = bMax; }

            // Load one diffuse texture per MDL material slot. Failure is non-fatal.
            int matCount = mdl.MaterialNameOffsets?.Length ?? 0;
            var matTextures = new TexData?[Math.Max(matCount, 1)];
            var diagParts = new List<string>();
            for (int mi = 0; mi < matCount; mi++)
                matTextures[mi] = LoadMatTexture(path, mdl, mi, luminaGd, diagParts);
            MatTextures = matTextures;
            TexDiag = string.Join("|", diagParts);

            int texLoaded = matTextures.Count(t => t.HasValue);
            Plugin.Log.Info($"[LocalWorld] WorldMeshLoader: {path} — {results.Count} submesh(es), {texLoaded}/{matCount} textures");
        }
        catch (Exception ex)
        {
            Fail($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsReady = true;
        }
    }

    private static (float[] Verts, ushort[] Indices) ExtractMesh(
        MdlFile mdl, byte[] data, int meshIdx, uint lodVtxBase, uint lodIdxBase)
    {
        var mesh  = mdl.Meshes[meshIdx];
        var elems = mdl.VertexDeclarations[meshIdx].VertexElements;

        var verts = new float[mesh.VertexCount * 8];
        int vi    = 0;

        for (int v = 0; v < mesh.VertexCount; v++)
        {
            var pos  = Vector3.Zero;
            var norm = Vector3.UnitY;
            var uv   = Vector2.Zero;

            foreach (var elem in elems)
            {
                long off = lodVtxBase
                         + mesh.VertexBufferOffset[elem.Stream]
                         + (long)v * mesh.VertexBufferStride[elem.Stream]
                         + elem.Offset;

                switch (elem.Usage)
                {
                    case 0: pos  = ReadVec3(data, off, elem.Type); break;
                    case 3: norm = ReadVec3(data, off, elem.Type); break;
                    case 4: if (elem.UsageIndex == 0) uv = ReadVec2(data, off, elem.Type); break;
                }
            }

            verts[vi++] = pos.X;  verts[vi++] = pos.Y;  verts[vi++] = pos.Z;
            verts[vi++] = norm.X; verts[vi++] = norm.Y; verts[vi++] = norm.Z;
            verts[vi++] = uv.X;   verts[vi++] = uv.Y;
        }

        long   idxOff = lodIdxBase + mesh.StartIndex * 2L;
        var    idx    = new ushort[mesh.IndexCount];
        for (int i = 0; i < mesh.IndexCount; i++)
            idx[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)(idxOff + i * 2)));

        return (verts, idx);
    }

    private static Vector3 ReadVec3(byte[] d, long off, byte t) => t switch
    {
        2  => new(RF32(d,off), RF32(d,off+4), RF32(d,off+8)),
        3  => new(RF32(d,off), RF32(d,off+4), RF32(d,off+8)),
        1  => new(RF32(d,off), RF32(d,off+4), 0f),
        14 => new(RF16(d,off), RF16(d,off+2), RF16(d,off+4)),
        13 => new(RF16(d,off), RF16(d,off+2), 0f),
        8  => new((sbyte)d[off]/127f, (sbyte)d[off+1]/127f, (sbyte)d[off+2]/127f),
        9  => new(RS16n(d,off), RS16n(d,off+2), 0f),
        10 => new(RS16n(d,off), RS16n(d,off+2), RS16n(d,off+4)),
        11 => new(RU16n(d,off), RU16n(d,off+2), 0f),
        12 => new(RU16n(d,off), RU16n(d,off+2), RU16n(d,off+4)),
        _  => Vector3.Zero,
    };

    private static Vector2 ReadVec2(byte[] d, long off, byte t) => t switch
    {
        13 => new(RF16(d,off), RF16(d,off+2)),
        14 => new(RF16(d,off), RF16(d,off+2)),
        2  => new(RF32(d,off), RF32(d,off+4)),
        3  => new(RF32(d,off), RF32(d,off+4)),
        1  => new(RF32(d,off), RF32(d,off+4)),
        9  => new(RS16n(d,off), RS16n(d,off+2)),
        10 => new(RS16n(d,off), RS16n(d,off+2)),
        11 => new(RU16n(d,off), RU16n(d,off+2)),
        12 => new(RU16n(d,off), RU16n(d,off+2)),
        _  => Vector2.Zero,
    };

    private static float RF32(byte[] d, long off) =>
        BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)off, 4));
    private static float RF16(byte[] d, long off) =>
        (float)BinaryPrimitives.ReadHalfLittleEndian(d.AsSpan((int)off, 2));
    private static float RS16n(byte[] d, long off) =>
        BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan((int)off, 2)) / 32767f;
    private static float RU16n(byte[] d, long off) =>
        BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)off, 2)) / 65535f;

    /// <summary>
    /// Loads the diffuse texture for one MDL material slot.
    /// Tries derived path candidates first (fast path), then falls back to loading the .mtrl.
    /// Returns null if no texture found/loadable.
    /// </summary>
    private TexData? LoadMatTexture(string mdlPath, MdlFile mdl, int matIdx,
                                    Lumina.GameData? luminaGd, List<string> diagOut)
    {
        try
        {
            if (mdl.MaterialNameOffsets == null || matIdx >= mdl.MaterialNameOffsets.Length || mdl.Strings == null)
                return null;

            int modelDirIdx = mdlPath.LastIndexOf("/model/", StringComparison.Ordinal);
            string baseDir = modelDirIdx >= 0 ? mdlPath[..modelDirIdx] : "";

            var rawMat = ReadStrings(mdl.Strings, [(int)mdl.MaterialNameOffsets[matIdx]])[0];

            // Build candidate tex paths
            var candidates = new List<string>();

            // 1) Derived path: extract material variant suffix from rawMat filename
            //    e.g. /mt_m0040b0001_b.mtrl  →  suffix = "_b"
            //         /mt_m0040b0001_a.mtrl  →  suffix = "_a"
            var matMatch = Regex.Match(rawMat, @"mt_[md]\d+b\d+(_[a-z])\.mtrl$", RegexOptions.IgnoreCase);
            var mdlMatch = Regex.Match(mdlPath,
                @"^(chara/(?:monster|demihuman)/[md]\d+/obj/body/[bd]\d+)/model/([md]\d+b\d+)\.mdl$");
            if (mdlMatch.Success)
            {
                string texBase = $"{mdlMatch.Groups[1].Value}/texture/v01_{mdlMatch.Groups[2].Value}";
                if (matMatch.Success)
                {
                    // Exact variant suffix from the material name
                    candidates.Add($"{texBase}{matMatch.Groups[1].Value}_d.tex");
                }
                else
                {
                    // Fallback: try all common suffixes
                    foreach (var s in new[] { "_b", "_a", "_c", "" })
                        candidates.Add($"{texBase}{s}_d.tex");
                }
            }

            // 2) Fallback: load the .mtrl and read texture list from it
            string? mtrlTexPath = FindTexInMtrl(rawMat, baseDir, luminaGd, diagOut);
            if (mtrlTexPath != null && !candidates.Contains(mtrlTexPath))
                candidates.Add(mtrlTexPath);

            // Try each candidate
            foreach (var c in candidates)
            {
                TexFile? t = null;
                if (luminaGd != null) try { t = luminaGd.GetFile<TexFile>(c); } catch { }
                t ??= Plugin.DataManager.GetFile<TexFile>(c);
                if (t?.Data == null || t.Data.Length < 32) continue;

                uint fmt = BinaryPrimitives.ReadUInt32LittleEndian(t.Data.AsSpan(4));
                int  w   = BinaryPrimitives.ReadUInt16LittleEndian(t.Data.AsSpan(8));
                int  h   = BinaryPrimitives.ReadUInt16LittleEndian(t.Data.AsSpan(10));
                var dxgi = fmt switch
                {
                    0x3420 => Format.BC1_UNorm,
                    0x3430 => Format.BC2_UNorm,
                    0x3431 => Format.BC3_UNorm,
                    0x1450 or 0x1451 => Format.B8G8R8A8_UNorm,
                    _ => Format.Unknown,
                };
                if (dxgi == Format.Unknown || w <= 0 || h <= 0) continue;

                diagOut.Add($"mat{matIdx}=ok:{c} {w}x{h} {dxgi}");
                return new TexData(t.Data, w, h, dxgi);
            }

            diagOut.Add($"mat{matIdx}=notfound(tried {candidates.Count})");
        }
        catch (Exception ex)
        {
            diagOut.Add($"mat{matIdx}=ex:{ex.Message}");
            Plugin.Log.Warning($"[LocalWorld] WorldMeshLoader: mat{matIdx} tex load failed: {ex.Message}");
        }
        return null;
    }

    // Loads a .mtrl for rawMat and returns the first _d.tex path found, or null.
    private string? FindTexInMtrl(string rawMat, string baseDir, Lumina.GameData? luminaGd, List<string> diagOut)
    {
        try
        {
            IEnumerable<string> mtrlCandidates;
            if (rawMat.StartsWith('/'))
            {
                string filename = rawMat.TrimStart('/');
                mtrlCandidates = new[]
                {
                    $"{baseDir}/material/v0001/{filename}",
                    $"{baseDir}/material/{filename}",
                };
            }
            else
                mtrlCandidates = [rawMat];

            foreach (var mtrlPath in mtrlCandidates)
            {
                MtrlFile? mtrl = null;
                if (luminaGd != null) try { mtrl = luminaGd.GetFile<MtrlFile>(mtrlPath); } catch { }
                mtrl ??= Plugin.DataManager.GetFile<MtrlFile>(mtrlPath);
                if (mtrl?.TextureOffsets == null || mtrl.Strings == null) continue;

                var texPaths = ReadStrings(mtrl.Strings, mtrl.TextureOffsets.Select(t => (int)t.Offset).ToArray());
                foreach (var rawTex in texPaths)
                {
                    if (string.IsNullOrEmpty(rawTex)) continue;
                    if (!rawTex.EndsWith("_d.tex", StringComparison.OrdinalIgnoreCase)) continue;
                    return rawTex.StartsWith("--") ? $"{baseDir}/texture/{rawTex[2..]}" : rawTex;
                }
                break; // mtrl loaded but no _d.tex
            }
        }
        catch { }
        return null;
    }

    // Read null-terminated UTF-8 strings from a byte[] at given offsets.
    private static string[] ReadStrings(byte[] strings, int[] offsets)
    {
        var result = new string[offsets.Length];
        for (int i = 0; i < offsets.Length; i++)
        {
            int start = offsets[i];
            if (start < 0 || start >= strings.Length) { result[i] = ""; continue; }
            int end = start;
            while (end < strings.Length && strings[end] != 0) end++;
            result[i] = System.Text.Encoding.UTF8.GetString(strings, start, end - start);
        }
        return result;
    }

    private void Fail(string msg) { Error = msg; Plugin.Log.Warning($"[LocalWorld] WorldMeshLoader: {msg}"); }

    public void Dispose() { _cts.Cancel(); _cts.Dispose(); }
}
