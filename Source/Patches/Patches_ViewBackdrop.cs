using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 视野空洞补画（2026-12-04 移植自 RimExodus 分支的 `CollectViewBackdrop`，改为附属包实现）。
    ///
    /// 【为什么】六边形拼花在接缝顶点处有 1–2 格既不在本图多边形内、也不在任何邻图多边形内
    /// （多边形投影残差），那些格谁都不画，露的就是相机清色 = 接缝黑缝。用户定案：视野里不允许
    /// 出现这种黑底。
    ///
    /// 【怎么做】不改 RE 渲染器、不新建 mesh：RE 的 `SeamlessTileRenderer.MapComponentDrawInner`
    /// 在一帧里做「收集 drawCommands → 排序 → 提交」，收集的最后一步是 `CollectSkyTintRects()`。
    /// 这里给它挂 Postfix，在**提交之前**把我们算出的补画 quad 追加进 RE 自己的 `drawCommands`，
    /// 之后框架/即时两条提交路径都会原样处理它们（矩阵就是宿主格坐标，与邻图收集口径一致）。
    ///
    /// 【补哪些格】只补「没有任何**正在被画**的地图覆盖、且距已画地形 ≤2 格」的格：
    /// - 远处大片 void 不补（会铺出整块假地表，反而更难看，且是用户明说"不处理"的世界外虚空）；
    /// - 休眠/生成中的邻图不算"已画"（它们这一帧不提交）。
    ///
    /// 【材质】取本图 terrain 层里**带主贴图且不是 ShadowMask** 的真实子网格材质：
    /// RE 分支实测过，用 void 占位材质 / 现造材质 / 水面材质单独画 quad 都会渲染成纯黑。
    /// 只在本图第一次使用时扫一次，之后缓存。
    ///
    /// 【性能】格子集合与 boxed 命令只在「视区 / 邻图集合 / 休眠状态」变化时重算；
    /// 每帧只做 `drawCommands.Add`（O(格数)，无反射、无材质查找）。
    /// 2026-12-04 RE 分支那次 1fps 就是"每帧每格找最近材质"造成的，这里必须避开。
    ///
    /// 【门控】总开关 → `viewBackdropEnabled`（默认开）。RE 渲染器内部结构拿不到时只记一条
    /// Warning 并永久降级（补画关闭，其余功能不受影响）。
    /// </summary>
    internal static class ViewBackdrop
    {
        /// <summary>只补贴着已画地形多远的空洞（格）。</summary>
        /// <summary>补画区向邻图方向扩张的格数（2026-12-06）。</summary>
        private const int DilateRadius = 2;

        /// <summary>水深通道开关（默认 false，见 BuildMeshes 里的性能说明）。</summary>
        private const bool WaterDepthPassEnabled = false;
        private const int NearDrawnRadius = 8;

        private static bool resolved;
        private static bool ready;
        private static string resolveError;

        private static FieldInfo drawCommandsField;
        private static Type commandType;
        private static FieldInfo meshField;
        private static FieldInfo materialField;
        private static FieldInfo matrixField;
        private static FieldInfo renderQueueField;
        private static FieldInfo renderLayerField;
        private static FieldInfo sequenceField;
        private static AccessTools.FieldRef<MapDrawer, Section[,]> sectionsRef;
        private static AccessTools.FieldRef<Section, List<SectionLayer>> layersRef;

        private static IList drawCommands;
        private static SeamlessTileRenderer ownerRenderer;
        private static Material material;
        private static Map materialMap;

        /// <summary>所有地图都没覆盖的缝隙用的"固体水色"材质（不依赖水深 RT，不会渲染成黑）。</summary>
        private static Material solidWaterMaterial;
        private static bool solidWaterTried;

        private static Material SolidWaterMaterial
        {
            get
            {
                if (solidWaterTried) return solidWaterMaterial;
                solidWaterTried = true;
                try
                {
                    solidWaterMaterial = MaterialPool.MatFrom(BaseContent.WhiteTex,
                        ShaderDatabase.Transparent, new Color(0.15f, 0.26f, 0.29f, 1f));
                    solidWaterMaterial.name = "RimExodusBorderless_WaterGapFill";
                }
                catch
                {
                    solidWaterMaterial = null;
                }
                return solidWaterMaterial;
            }
        }

        private static long cacheKey = long.MinValue;
        private static readonly List<IntVec3> cells = new List<IntVec3>();

        /// <summary>Waves 兼容包读取的补画格（只读；见 <see cref="SeamlessViewBackdrop"/>）。</summary>
        internal static IReadOnlyList<IntVec3> BackdropCells => cells;
        private static readonly List<Material> materials = new List<Material>();
        private static readonly List<object> commands = new List<object>();
        private static readonly List<SeamlessTileGraph.NeighborInfo> drawnNeighbors =
            new List<SeamlessTileGraph.NeighborInfo>();
        private static readonly List<SeamlessTileGraph.NeighborInfo> allNeighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static float logTime;

        private static bool? hostPaintsBackdrop;
        private static bool hostDuplicateWarned;

        /// <summary>RE 的渲染器是否已经有自己的补画（私有方法 `CollectViewBackdrop`）。</summary>
        private static bool HostPaintsBackdrop
            => hostPaintsBackdrop ??= typeof(SeamlessTileRenderer)
                .GetMethod("CollectViewBackdrop", BindingFlags.Instance | BindingFlags.NonPublic) != null;

        internal static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                return BorderlessMod.Settings == null || BorderlessMod.Settings.viewBackdropEnabled;
            }
        }

        /// <summary>补画入口：由 <see cref="Patch_CollectSkyTintRects_ViewBackdrop"/> 在收集末尾调用。</summary>
        internal static void Paint(SeamlessTileRenderer renderer)
        {
            if (!Active || renderer == null) return;
            // 上游/本地 RE 已经自带同一套补画时不再叠加（2026-12-05 交接文档 §1.1 的重复补画风险）。
            if (HostPaintsBackdrop)
            {
                if (!hostDuplicateWarned)
                {
                    hostDuplicateWarned = true;
                    Log.Message("[RimExodus.Borderless] RE already paints the view backdrop; "
                                + "Borderless's copy stays disabled.");
                }
                return;
            }
            var map = renderer.map;
            if (map == null || map.Disposed || map != Find.CurrentMap) return;
            if (!WorldRendererUtility.DrawingMap) return;

            if (!Resolve()) return;
            try
            {
                if (drawCommands == null || ownerRenderer != renderer)
                {
                    drawCommands = drawCommandsField.GetValue(renderer) as IList;
                    ownerRenderer = renderer;
                    cacheKey = long.MinValue;
                }

                if (drawCommands == null) return;
                if (materialMap != map)
                {
                    materialMap = map;
                    material = FindBackdropMaterial(map) ?? SolidWaterMaterial;
                    cacheKey = long.MinValue;
                }

                if (material == null) return;

                var view = Find.CameraDriver?.CurrentViewRect ?? CellRect.Empty;
                if (view.Width <= 0 || view.Height <= 0) return;

                RebuildIfNeeded(map, view);
                for (var i = 0; i < commands.Count; i++) drawCommands.Add(commands[i]);
                for (var i = 0; i < waterCommands.Count; i++) drawCommands.Add(waterCommands[i]);

                if (CameraRange.ProbeEnabled && Time.realtimeSinceStartup - logTime > 20f)
                {
                    logTime = Time.realtimeSinceStartup;
                    Log.Message("[RimExodus.Borderless] view backdrop: painted " + commands.Count
                                + " uncovered cell(s) in view " + view
                                + " mat=" + (material != null ? material.name : "null"));
                }
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus.Borderless] view backdrop disabled after failure: " + ex, 0x0B0D9B01);
            }
        }

        // ------------------------------------------------------------------ 反射解析

        private static bool Resolve()
        {
            if (resolved) return ready;
            resolved = true;
            try
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
                commandType = typeof(SeamlessTileRenderer).GetNestedType("TerrainDrawCommand", BindingFlags.NonPublic);
                drawCommandsField = typeof(SeamlessTileRenderer).GetField("drawCommands", Flags);
                if (commandType == null || drawCommandsField == null)
                {
                    resolveError = "TerrainDrawCommand/drawCommands not found";
                    return false;
                }

                meshField = commandType.GetField("mesh", BindingFlags.Instance | BindingFlags.Public);
                materialField = commandType.GetField("material", BindingFlags.Instance | BindingFlags.Public);
                matrixField = commandType.GetField("matrix", BindingFlags.Instance | BindingFlags.Public);
                renderQueueField = commandType.GetField("renderQueue", BindingFlags.Instance | BindingFlags.Public);
                renderLayerField = commandType.GetField("renderLayer", BindingFlags.Instance | BindingFlags.Public);
                sequenceField = commandType.GetField("sequence", BindingFlags.Instance | BindingFlags.Public);
                if (meshField == null || materialField == null || matrixField == null
                    || renderQueueField == null || renderLayerField == null || sequenceField == null)
                {
                    resolveError = "TerrainDrawCommand fields not found";
                    return false;
                }

                sectionsRef = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
                layersRef = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
                if (sectionsRef == null || layersRef == null)
                {
                    resolveError = "MapDrawer.sections / Section.layers not resolved";
                    return false;
                }

                ready = true;
                return true;
            }
            catch (Exception ex)
            {
                resolveError = ex.Message;
                return false;
            }
            finally
            {
                if (!ready && resolveError != null)
                {
                    Log.WarningOnce("[RimExodus.Borderless] view backdrop unavailable (" + resolveError
                                    + "); the seam holes will show the camera clear colour.", 0x0B0D9B02);
                }
            }
        }

        // ------------------------------------------------------------------ 材质

        /// <summary>本图 terrain 层里带主贴图、且不是 ShadowMask/水面的真实子网格材质。找不到返回 null。</summary>
        private static Material FindBackdropMaterial(Map map)
        {
            try
            {
                var sections = sectionsRef(map.mapDrawer);
                if (sections == null) return null;
                foreach (var section in sections)
                {
                    if (section == null) continue;
                    var layers = layersRef(section);
                    if (layers == null) continue;
                    foreach (var layer in layers)
                    {
                        if (layer == null || layer.GetType() != typeof(SectionLayer_Terrain)) continue;
                        foreach (var sub in layer.subMeshes)
                        {
                            var candidate = sub?.material;
                            if (candidate == null || candidate.shader == null) continue;
                            if (candidate.mainTexture == null) continue;
                            if (candidate.shader.name.IndexOf("ShadowMask", StringComparison.OrdinalIgnoreCase) >= 0)
                                continue;
                            // 水面材质单独画 quad 没有水深 RT，会渲染成纯黑（2026-12-05 实机日志确认）。
                            if (IsWaterMaterial(candidate)) continue;
                            return candidate;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] view backdrop material scan failed: " + ex, 0x0B0D9B03);
            }

            return null;
        }

        /// <summary>水面系材质（名字或 shader 含 Water）。</summary>
        private static bool IsWaterMaterial(Material m)
        {
            if (m == null) return false;
            if (!string.IsNullOrEmpty(m.name)
                && m.name.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            var shader = m.shader;
            return shader != null && !string.IsNullOrEmpty(shader.name)
                && shader.name.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>host 坐标系下 (x,z) 命中的第一个已画地形 def。</summary>
        private static TerrainDef DrawnDefAt(Map host, int x, int z)
        {
            if (x >= 0 && z >= 0 && x < host.Size.x && z < host.Size.z)
            {
                var def = host.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                if (def != null && !def.dontRender) return def;
            }

            for (var i = 0; i < drawnNeighbors.Count; i++)
            {
                var n = drawnNeighbors[i];
                var lx = x - n.offset.x;
                var lz = z - n.offset.z;
                if (lx < 0 || lz < 0 || lx >= n.map.Size.x || lz >= n.map.Size.z) continue;
                var def = n.map.terrainGrid.TerrainAt(new IntVec3(lx, 0, lz));
                if (def != null && !def.dontRender) return def;
            }

            return null;
        }

        /// <summary>
        /// 最近一圈已画地形里有没有**陆地**。水面/无 → 这是水缝，补画不接管（水面材质没有水深 RT，画出来是黑的）。
        /// </summary>
        private static bool HasLandWithin(Map host, int x, int z, int maxRadius)
        {
            for (var r = 1; r <= maxRadius; r++)
            {
                var water = false;
                for (var dz = -r; dz <= r; dz++)
                for (var dx = -r; dx <= r; dx++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var def = DrawnDefAt(host, x + dx, z + dz);
                    if (def == null) continue;
                    if (!def.IsWater) return true;
                    water = true;
                }

                if (water) return false; // 最近一圈只有水
            }

            return false;
        }

        // ------------------------------------------------------------------ 格子集合

        private static void RebuildIfNeeded(Map map, CellRect view)
        {
            drawnNeighbors.Clear();
            allNeighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(map, allNeighbors);
            for (var i = 0; i < allNeighbors.Count; i++)
            {
                var n = allNeighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(n.map)) continue;
                if (IncrementalMapGenerator.IsGenerating(n.map)) continue;
                drawnNeighbors.Add(n);
            }

            var key = ComputeKey(map, view);
            if (key == cacheKey) return;
            cacheKey = key;
            SeamlessViewBackdrop.Bumped();

            cells.Clear();
            materials.Clear();
            commands.Clear();
            for (var z = view.minZ; z <= view.maxZ; z++)
            {
                for (var x = view.minX; x <= view.maxX; x++)
                {
                    if (DrawnAt(map, x, z)) continue;
                    if (!NearDrawn(map, x, z)) continue;
                    var cell = new IntVec3(x, 0, z);
                    // 2026-12-05：不再区分水/陆、也不再退固体水色——水缝直接用水面材质（见 BuildMeshes 注释）。
                    var cellMaterial = MaterialFor(map, cell) ?? material;
                    if (cellMaterial == null) continue;
                    cells.Add(cell);
                    materials.Add(cellMaterial);
                }
            }

            BuildMeshes();
            // 2026-12-06：把补画区沿邻图方向再扩 2 格，让它的锯齿边藏到邻图自己的水面/浪面下面。
            // 宿主在邻图之前绘制，扩出来的部分会被邻图覆盖，只有原本空着的那条缝会被垫上 —— 正是要的效果。
            DilateIntoNeighbourArea(map, view);
            BuildMeshes();
        }

        /// <summary>
        /// 把已选中的补画格向四周扩 <see cref="DilateRadius"/> 格（只扩到「宿主自己没画、但邻图可能画了」的格）。
        /// 目的：补画区原来的方形边界正好落在两片六边形之间，形成用户看到的锯齿；扩到邻图底下后边界被遮住。
        /// </summary>
        private static void DilateIntoNeighbourArea(Map host, CellRect view)
        {
            if (cells.Count == 0) return;
            var seeds = new System.Collections.Generic.HashSet<IntVec3>(cells);
            var additions = new System.Collections.Generic.List<IntVec3>();
            foreach (var seed in seeds)
            {
                for (var dz = -DilateRadius; dz <= DilateRadius; dz++)
                for (var dx = -DilateRadius; dx <= DilateRadius; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var x = seed.x + dx;
                    var z = seed.z + dz;
                    if (x < view.minX || x > view.maxX || z < view.minZ || z > view.maxZ) continue;
                    var cell = new IntVec3(x, 0, z);
                    if (seeds.Contains(cell)) continue;
                    // 宿主自己画了的地方绝不覆盖（那是本图真实地形/水面）。
                    if (x >= 0 && z >= 0 && x < host.Size.x && z < host.Size.z)
                    {
                        var hostDef = host.terrainGrid.TerrainAt(cell);
                        if (hostDef != null && !hostDef.dontRender) continue;
                    }

                    additions.Add(cell);
                }
            }

            for (var i = 0; i < additions.Count; i++)
            {
                var cell = additions[i];
                if (!seeds.Add(cell)) continue;
                var cellMaterial = MaterialFor(host, cell) ?? material;
                if (cellMaterial == null) continue;
                cells.Add(cell);
                materials.Add(cellMaterial);
            }
        }

        /// <summary>最近已画地形的材质（水面也照用）。半径与 <see cref="NearDrawn"/> 一致。</summary>
        private static Material MaterialFor(Map host, IntVec3 cell)
        {
            for (var radius = 1; radius <= NearDrawnRadius; radius++)
            {
                TerrainDef found = null;
                for (var dz = -radius; dz <= radius && found == null; dz++)
                {
                    for (var dx = -radius; dx <= radius; dx++)
                    {
                        if (Math.Abs(dx) != radius && Math.Abs(dz) != radius) continue;
                        var def = DrawnDefAt(host, cell.x + dx, cell.z + dz);
                        if (def == null) continue;
                        found = def;
                        break;
                    }
                }

                if (found == null) continue;
                if (materialByDef.TryGetValue(found, out var cached)) return cached;
                Material mat = null;
                try { mat = host.terrainGrid.GetMaterial(found, false, null); } catch { mat = null; }
                materialByDef[found] = mat;
                return mat;
            }

            return null;
        }

        // ------------------------------------------------------------------ 世界坐标网格
        //
        // 2026-12-05 定案（与 RimExodus 侧同一修法）：地形 shader 把物体空间 XZ 当 UV
        // （Core/Shaders/Map/MapWorldUV.vert.glsl / TerrainWater.vert.glsl 的 `vUv = inPosition.xz`），
        // plane10 + 平移矩阵会让每格采样同一小块贴图 → 格子大小的"纯贴图"方块，还因为排在浪层之后把它盖住。
        // 改成世界坐标顶点 + 单位矩阵（原版 SectionLayer_Terrain 同口径），水面材质就能正常平铺。
        private sealed class MeshBucket
        {
            public Material material;
            public Mesh mesh;
            public readonly List<Vector3> verts = new List<Vector3>();
            public readonly List<Color32> colors = new List<Color32>();
            public readonly List<int> tris = new List<int>();
        }

        private static readonly Dictionary<Material, MeshBucket> buckets = new Dictionary<Material, MeshBucket>();
        private static readonly List<MeshBucket> bucketOrder = new List<MeshBucket>();
        private static readonly Dictionary<TerrainDef, Material> materialByDef = new Dictionary<TerrainDef, Material>();
        private static readonly Color32 VertexColor = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue);

        private static void BuildMeshes()
        {
            commands.Clear();
            for (var i = 0; i < bucketOrder.Count; i++)
            {
                bucketOrder[i].verts.Clear();
                bucketOrder[i].colors.Clear();
                bucketOrder[i].tris.Clear();
            }

            var y = AltitudeLayer.Terrain.AltitudeFor() - 0.05f;
            for (var i = 0; i < cells.Count; i++)
            {
                var cellMaterial = i < materials.Count ? materials[i] : null;
                if (cellMaterial == null) continue;
                var bucket = BucketFor(cellMaterial);
                var cell = cells[i];
                var n = bucket.verts.Count;
                bucket.verts.Add(new Vector3(cell.x, y, cell.z));
                bucket.verts.Add(new Vector3(cell.x, y, cell.z + 1));
                bucket.verts.Add(new Vector3(cell.x + 1, y, cell.z + 1));
                bucket.verts.Add(new Vector3(cell.x + 1, y, cell.z));
                bucket.colors.Add(VertexColor);
                bucket.colors.Add(VertexColor);
                bucket.colors.Add(VertexColor);
                bucket.colors.Add(VertexColor);
                bucket.tris.Add(n);
                bucket.tris.Add(n + 1);
                bucket.tris.Add(n + 2);
                bucket.tris.Add(n);
                bucket.tris.Add(n + 2);
                bucket.tris.Add(n + 3);
            }

            for (var i = 0; i < bucketOrder.Count; i++)
            {
                var bucket = bucketOrder[i];
                if (bucket.tris.Count == 0) continue;
                Upload(bucket);
                commands.Add(CreateCommand(bucket));
            }

            // 2026-12-06：水深通道先关掉 —— 它让横扫掉到 24 fps（每帧重建 + 逐格 `NearDrawnDef`）。
            // 要做完必须先把"格 → 最近地形 def"和颜色表都做成**跨重建复用的缓存**，否则别开。
            if (WaterDepthPassEnabled) BuildWaterDepthPass();
        }

        // ------------------------------------------------------------------ 水深通道（2026-12-06）
        //
        // 【为什么必须补这一条】补画格用的是"最近已画地形"的**主通道**材质，画出来是没有涟漪/深度的
        // 平水；周围真正的海水由 `SectionLayer_Watergen` 提交到 `SubcameraDefOf.WaterDepth` 才有起伏。
        // 两者并排就是用户看到的"平水带 + 锯齿边"。所以同一批格要再画一遍深度通道。
        //
        // 【顶点颜色】照抄该图**真实 Watergen 子网格**的颜色/alpha（颜色里带水深与色调）；没有样本时
        // 退化为白色 + alpha 255（alpha=0 会让 shader 的法线退化，实测发暗）。

        private static readonly List<IntVec3> waterCells = new List<IntVec3>();
        private static readonly Dictionary<Material, MeshBucket> waterBuckets =
            new Dictionary<Material, MeshBucket>();
        private static readonly List<MeshBucket> waterBucketOrder = new List<MeshBucket>();
        private static readonly List<object> waterCommands = new List<object>();
        private static Color32[] waterColorGrid;
        private static int waterGridW;
        private static int waterGridH;

        private static void BuildWaterDepthPass()
        {
            waterCells.Clear();
            waterCommands.Clear();
            waterBucketOrder.Clear();
            waterBuckets.Clear();
            waterColorGrid = null;

            if (cells.Count == 0) return;

            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                var def = NearDrawnDef(materialMap, cell);
                if (def == null || !def.IsWater) continue;
                var depth = def.waterDepthMaterial;
                if (depth == null) continue;
                waterCells.Add(cell);
                waterBuckets.TryGetValue(depth, out var bucket);
                if (bucket != null) continue;
                bucket = new MeshBucket { material = depth };
                waterBuckets[depth] = bucket;
                waterBucketOrder.Add(bucket);
            }

            if (waterCells.Count == 0) return;

            BuildWaterColorGrid(materialMap);

            var y = AltitudeLayer.Terrain.AltitudeFor() - 0.04f;
            for (var i = 0; i < waterCells.Count; i++)
            {
                var cell = waterCells[i];
                var def = NearDrawnDef(materialMap, cell);
                if (def?.waterDepthMaterial == null) continue;
                if (!waterBuckets.TryGetValue(def.waterDepthMaterial, out var bucket) || bucket == null) continue;

                var n = bucket.verts.Count;
                bucket.verts.Add(new Vector3(cell.x, y, cell.z));
                bucket.verts.Add(new Vector3(cell.x, y, cell.z + 1));
                bucket.verts.Add(new Vector3(cell.x + 1, y, cell.z + 1));
                bucket.verts.Add(new Vector3(cell.x + 1, y, cell.z));
                bucket.colors.Add(WaterColorAt(cell.x, cell.z));
                bucket.colors.Add(WaterColorAt(cell.x, cell.z + 1));
                bucket.colors.Add(WaterColorAt(cell.x + 1, cell.z + 1));
                bucket.colors.Add(WaterColorAt(cell.x + 1, cell.z));
                bucket.tris.Add(n);
                bucket.tris.Add(n + 1);
                bucket.tris.Add(n + 2);
                bucket.tris.Add(n);
                bucket.tris.Add(n + 2);
                bucket.tris.Add(n + 3);
            }

            var layer = WaterDepthLayerId();
            for (var i = 0; i < waterBucketOrder.Count; i++)
            {
                var bucket = waterBucketOrder[i];
                if (bucket.tris.Count == 0) continue;
                Upload(bucket);
                waterCommands.Add(CreateCommand(bucket, layer));
            }
        }

        /// <summary>抄本图真实 `SectionLayer_Watergen` 子网格的顶点颜色，形成一张按格索引的颜色表。</summary>
        private static void BuildWaterColorGrid(Map host)
        {
            if (host == null) return;
            var size = host.Size;
            waterGridW = size.x;
            waterGridH = size.z;
            var grid = new Color32[size.x * size.z];
            var seen = new HashSet<long>();
            var sections = sectionsRef != null ? sectionsRef(host.mapDrawer) : null;

            for (var i = 0; i < waterCells.Count; i++)
            {
                var section = host.mapDrawer?.SectionAt(waterCells[i]);
                if (section == null) continue;
                var rect = section.CellRect;
                var key = ((long)rect.minX << 32) ^ (uint)rect.minZ;
                if (!seen.Add(key)) continue;

                var layers = layersRef != null ? layersRef(section) : null;
                if (layers == null) continue;
                for (var l = 0; l < layers.Count; l++)
                {
                    // `SectionLayer_Watergen` 是 internal，这里按类型名识别（水层＝地形层的子类，材质是 waterDepthMaterial）。
                    var watergen = layers[l];
                    if (watergen == null || watergen.GetType().Name != "SectionLayer_Watergen") continue;
                    if (watergen.subMeshes == null) continue;
                    for (var s = 0; s < watergen.subMeshes.Count; s++)
                    {
                        var sub = watergen.subMeshes[s];
                        if (sub?.verts == null || sub.colors == null) continue;
                        var count = Math.Min(sub.verts.Count, sub.colors.Count);
                        for (var k = 0; k < count; k++)
                        {
                            var v = sub.verts[k];
                            var x = (int)v.x;
                            var z = (int)v.z;
                            if (x < 0 || z < 0 || x >= waterGridW || z >= waterGridH) continue;
                            var index = z * waterGridW + x;
                            if (grid[index].a < sub.colors[k].a) grid[index] = sub.colors[k];
                        }
                    }
                }
            }

            waterColorGrid = grid;
        }

        private static Color32 WaterColorAt(int x, int z)
        {
            var fallback = new Color32(255, 255, 255, 255);
            if (waterColorGrid == null) return fallback;
            if (x < 0 || z < 0 || x >= waterGridW || z >= waterGridH) return fallback;
            var own = waterColorGrid[z * waterGridW + x];
            if (own.a != 0) return own;

            for (var r = 1; r <= 3; r++)
            {
                for (var dz = -r; dz <= r; dz++)
                for (var dx = -r; dx <= r; dx++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var nx = x + dx;
                    var nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= waterGridW || nz >= waterGridH) continue;
                    var c = waterColorGrid[nz * waterGridW + nx];
                    if (c.a != 0) return c;
                }
            }

            return fallback;
        }

        private static int WaterDepthLayerId()
        {
            try
            {
                return SubcameraDefOf.WaterDepth != null ? SubcameraDefOf.WaterDepth.LayerId : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>最近已画地形的 TerrainDef（与 <see cref="MaterialFor"/> 同一半径口径）。</summary>
        private static TerrainDef NearDrawnDef(Map host, IntVec3 cell)
        {
            if (host == null) return null;
            for (var radius = 1; radius <= NearDrawnRadius; radius++)
            {
                for (var dz = -radius; dz <= radius; dz++)
                for (var dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Abs(dx) != radius && Math.Abs(dz) != radius) continue;
                    var def = DrawnDefAt(host, cell.x + dx, cell.z + dz);
                    if (def != null) return def;
                }
            }

            return null;
        }

        private static MeshBucket BucketFor(Material material)
        {
            if (!buckets.TryGetValue(material, out var bucket))
            {
                bucket = new MeshBucket { material = material };
                buckets[material] = bucket;
                bucketOrder.Add(bucket);
            }

            return bucket;
        }

        private static void Upload(MeshBucket bucket)
        {
            if (bucket.mesh == null)
            {
                bucket.mesh = new Mesh { name = "RimExodusBorderless_ViewBackdrop_" + bucket.material.name };
                try { bucket.mesh.MarkDynamic(); } catch { }
            }

            var mesh = bucket.mesh;
            mesh.Clear();
            mesh.SetVertices(bucket.verts);
            mesh.SetColors(bucket.colors);
            mesh.SetTriangles(bucket.tris, 0);   // SetVertices 会按需把索引格式切到 UInt32，必须晚于它
            mesh.RecalculateBounds();
        }

        private static long ComputeKey(Map map, CellRect view)
        {            long key = map.uniqueID;
            key = key * 1000003 ^ view.minX * 73856093L ^ view.minZ * 19349663L
                  ^ view.maxX * 83492791L ^ view.maxZ * 2654435761L;
            for (var i = 0; i < allNeighbors.Count; i++)
            {
                var n = allNeighbors[i];
                if (n.map == null) continue;
                key = key * 31 + n.map.uniqueID;
                key = key * 31 + n.offset.x;
                key = key * 31 + n.offset.z;
                key = key * 31 + (SeamlessDormancyManager.IsDormant(n.map) ? 1 : 0);
                key = key * 31 + (IncrementalMapGenerator.IsGenerating(n.map) ? 2 : 0);
            }

            return key;
        }

        /// <summary>(x,z) 是否有正在被画的地图提交了地形（宿主或非休眠邻图）。</summary>
        private static bool DrawnAt(Map host, int x, int z)
        {
            if (x >= 0 && z >= 0 && x < host.Size.x && z < host.Size.z)
            {
                var def = host.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                if (def != null && !def.dontRender) return true;
            }

            for (var i = 0; i < drawnNeighbors.Count; i++)
            {
                var n = drawnNeighbors[i];
                var lx = x - n.offset.x;
                var lz = z - n.offset.z;
                if (lx < 0 || lz < 0 || lx >= n.map.Size.x || lz >= n.map.Size.z) continue;
                var def = n.map.terrainGrid.TerrainAt(new IntVec3(lx, 0, lz));
                if (def != null && !def.dontRender) return true;
            }

            return false;
        }

        /// <summary>(x,z) 周围是否紧邻已画地形（只补贴边空洞，不铺大片假地表）。</summary>
        private static bool NearDrawn(Map host, int x, int z)
        {
            for (var dz = -NearDrawnRadius; dz <= NearDrawnRadius; dz++)
            {
                for (var dx = -NearDrawnRadius; dx <= NearDrawnRadius; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    if (DrawnAt(host, x + dx, z + dz)) return true;
                }
            }

            return false;
        }

        /// <summary>构造一条 boxed 的 <c>TerrainDrawCommand</c>：世界坐标网格 + 单位矩阵（见 BuildMeshes）。</summary>
        private static object CreateCommand(MeshBucket bucket)
        {
            return CreateCommand(bucket, 0);
        }

        /// <summary>同 <see cref="CreateCommand(MeshBucket)"/>，但可以指定渲染层（水深通道用）。</summary>
        private static object CreateCommand(MeshBucket bucket, int renderLayer)
        {
            // private 嵌套 struct：显式 nonPublic，避免 Activator 的可见性检查。
            var box = Activator.CreateInstance(commandType, true);
            meshField.SetValue(box, bucket.mesh);
            materialField.SetValue(box, bucket.material);
            matrixField.SetValue(box, Matrix4x4.identity);
            renderQueueField.SetValue(box, bucket.material.renderQueue);
            renderLayerField.SetValue(box, renderLayer);
            sequenceField.SetValue(box, 0);
            return box;
        }
    }

    /// <summary>
    /// RE 渲染器每帧「收集 drawCommands」的最后一步是 `CollectSkyTintRects()`；在它之后追加补画命令，
    /// 后续的框架/即时提交会原样处理。方法缺失时由 PatchAllResilient 记失败并跳过本功能。
    /// </summary>
    [HarmonyPatch(typeof(SeamlessTileRenderer), "CollectSkyTintRects")]
    internal static class Patch_CollectSkyTintRects_ViewBackdrop
    {
        private static void Postfix(SeamlessTileRenderer __instance) => ViewBackdrop.Paint(__instance);
    }
}
