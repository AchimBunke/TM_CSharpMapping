using GBX.NET;
using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Meta;
using GBX.NET.Engines.MetaNotPersistent;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;
using System.Numerics;
using System.Reflection;
using TM_GenericMapping.Common;
using TM_GenericMapping.Messaging;
using static GBX.NET.Engines.GameData.CGameItemModel;
using static GBX.NET.Engines.Meta.CPlugVegetTreeModel;
using static GBX.NET.Engines.Plug.CPlugPrefab;
using static GBX.NET.Engines.Plug.CPlugSkel;
using static GBX.NET.Engines.Plug.CPlugSurface;

namespace TM_GenericMapping.Items.MeshCompilation;

public class ItemParser
{
    internal class ParseContext
    {
        public NodeRefTable nodeRefTable = new();
        public Dictionary<int, EntityRef> dynaIndexToEntityRef = new();
        public List<CPlugDynaObjectModel> processedDynaObjectModels = new();

        public Dictionary<int, EntityRef> waypointIndexToEntityRef = new();
        public List<NPlugTrigger_SWaypoint> processedWaypointModels = new();
        /// <summary>A prefab spawn ent no waypoint trigger took (Start without trigger).</summary>
        public (Vector3 Position, Quaternion Rotation)? unassignedSpawn;
        /// <summary>MaterialPool key per external material link (Solid2Model.Materials), so meshes share one entry.</summary>
        public Dictionary<string, int> externalMaterialKeys = new(StringComparer.OrdinalIgnoreCase);

        public void Reset()
        {
            unassignedSpawn = null;
            externalMaterialKeys.Clear();
            nodeRefTable.Clear();
            dynaIndexToEntityRef.Clear();
            processedDynaObjectModels.Clear();
            waypointIndexToEntityRef.Clear();
            processedWaypointModels.Clear();
        }
    }
    ParseContext parseContext = new();

    public ToolResult<NormalizedItem> Parse(CGameItemModel item)
    {
        parseContext.Reset();

        NormalizedItem normalizedItem = new NormalizedItem();

        ParseMetadata(item, normalizedItem);

        if (ItemExtensions.TryGetCrystal(item, out var crystal))
        {
            ParseCPlugCrystal(crystal, normalizedItem);
        }
        else if(ItemExtensions.TryGetPrefab(item, out var prefab))
        {
            var result = ParsePrefabEntityModel(prefab, null, normalizedItem);
            if (result.IsFailure)
                return ToolResult.Fail(result);
        }
        else if (ItemExtensions.TryGetCommonItemEntityModel(item, out var commonEntityModel))
        {
            var result = ParseCommonItemEntityModel(commonEntityModel, null, normalizedItem);
            if (result.IsFailure)
                return ToolResult.Fail(result);
        }
        else if (ItemExtensions.TryGetVariantList(item, out var variantList))
        {
            var result = ParseVariantList(variantList, normalizedItem);
            if (result.IsFailure)
                return ToolResult.Fail(result);
        }
        else
        {
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.UnsupportedMesh);
        }

        // Start without waypoint trigger: the prefab spawn ent belongs to the item (parsed relative to the root prefab)
        if (normalizedItem.TriggerlessSpawn is null && parseContext.unassignedSpawn is { } spawn
            && normalizedItem.WaypointType == EWaypointType.Start
            && !parseContext.waypointIndexToEntityRef.Values.Any(w => w.WaypointSpawnPosition.HasValue))
            normalizedItem.TriggerlessSpawn = spawn;

        return ToolResult.Success(normalizedItem, nameof(ItemParser));
    }

    void ParseMetadata(CGameItemModel item, NormalizedItem normalizedItem)
    {
        try
        {
            normalizedItem.PlacementParam = item.DefaultPlacement;
        }
        catch (Exception e)
        {
            // external placement param that GBX.NET can't read (seen with game pack files, e.g. Veget12m8m.PlaceParam.Gbx)
            normalizedItem.ParseWarnings.Add($"default placement could not be read ({e.Message}), placement left at defaults");
        }
        normalizedItem.IconWebP = item.IconWebP;
        normalizedItem.Icon = item.Icon ?? IconCodec.DecodeWebP(item.IconWebP);
        normalizedItem.Name = item.Name ?? string.Empty;
        normalizedItem.Author = item.Ident?.Author ?? string.Empty;
        normalizedItem.Description = item.Description ?? string.Empty;
        normalizedItem.WaypointType = item.WaypointType;
        normalizedItem.ItemFlags = item.ItemFlags;
    }

    class MaterialBucket
    {
        public List<Vec3> Positions = new();
        public List<Vec3> Normals = new();
        public List<Vec2> TexCoords = new();
        public List<Vec2> LightmapCoords = new();
        public List<int> Indices = new();
        public int Type;
        public bool Collidable;
        public Dictionary<(Vec3, Vec2, Vec2), int> WeldMap = new();
        public int SmoothingGroup;
    }
    
    void ParseCPlugCrystal(CPlugCrystal crystal, NormalizedItem normalizedItem)
    {
        const int Mesh = 0;
        const int Trigger = 1;
        const int Collision = 2;

        List<MeshRef> meshes = new List<MeshRef>();
        List<ShapeRef> triggers = new List<ShapeRef>();
        List<ShapeRef> collisionShapes = new List<ShapeRef>();

        CPlugSpawnModel? spawnModel = null;
        List<int> smoothingGroups = crystal.FaceSmoothingGroupIndices?.ToList() ?? new List<int>(); //crystal.GetChunk<CPlugCrystal.Chunk09003007>()?.U01?.ToList() ?? new List<int>();
        int firstSmoothingGroupIdx = 0;
        Vector3? waypointSpawnPos = null;
        Quaternion? waypointSpawnRot = null;

        foreach (var layer in crystal.Layers)
        {
            // per-material (+ per-smoothing-group, for visible geo) buckets, scoped to this layer
            var buckets = new Dictionary<(CPlugMaterialUserInst mat, int smoothingGroup), MaterialBucket>();

            MeshProperties properties = MeshProperties.None;

            switch (layer)
            {
                case CPlugCrystal.GeometryLayer geo:
                    {
                        var sourcePositions = geo.Crystal!.Positions;
                        if (geo.IsEnabled)
                            properties |= MeshProperties.Enabled;
                        if (geo.IsVisible)
                            properties |= MeshProperties.Visible;
                        if (geo.Collidable)
                            properties |= MeshProperties.Collidable;

                        for (int faceIdx = 0; faceIdx < geo.Crystal.Faces.Length; faceIdx++)
                        {
                            var face = geo.Crystal.Faces[faceIdx];
                            var mat = face.Material!.MaterialUserInst!;

                            // per-face smoothing group — advances with faceIdx, not shared across the whole layer
                            int faceSmoothingGroup = geo.IsVisible
                                ? smoothingGroups[firstSmoothingGroupIdx + faceIdx]
                                : -1; // invisible/collision geo doesn't need shading groups

                            var bucketKey = (mat, faceSmoothingGroup);
                            if (!buckets.TryGetValue(bucketKey, out var bucket))
                            {
                                bucket = new MaterialBucket()
                                {
                                    Positions = new List<Vec3>(),
                                    Normals = geo.IsVisible ? new List<Vec3>() : null,
                                    TexCoords = geo.IsVisible ? new List<Vec2>() : null,
                                    LightmapCoords = geo.IsVisible ? new List<Vec2>() : null,
                                    Indices = new List<int>(),
                                    Type = geo.IsVisible ? Mesh : Collision,
                                    Collidable = geo.Collidable && mat.SurfacePhysicId != CPlugSurface.MaterialId.NotCollidable,
                                    WeldMap = new Dictionary<(Vec3, Vec2, Vec2), int>(),
                                    SmoothingGroup = faceSmoothingGroup
                                };
                                buckets[bucketKey] = bucket;
                            }

                            // fan triangulation — fully split vertices (per corner)
                            for (int i = 1; i < face.Vertices.Length - 1; i++)
                            {
                                var corners = new[] { face.Vertices[0], face.Vertices[i], face.Vertices[i + 1] };

                                foreach (var corner in corners)
                                {
                                    var texCoord = geo.IsVisible ? corner.TexCoord : default;
                                    var lmCoord = geo.IsVisible ? corner.LightmapCoord : default;
                                    var key = (sourcePositions[corner.Index], texCoord, lmCoord);

                                    if (!bucket.WeldMap.TryGetValue(key, out int dst))
                                    {
                                        dst = bucket.Positions.Count;
                                        bucket.WeldMap[key] = dst;
                                        bucket.Positions.Add(sourcePositions[corner.Index]);
                                        if (geo.IsVisible)
                                        {
                                            bucket.TexCoords.Add(texCoord);
                                            bucket.LightmapCoords.Add(lmCoord);
                                            bucket.Normals.Add(Vec3.Zero);
                                        }
                                    }
                                    bucket.Indices.Add(dst);
                                }
                            }
                        }

                        if (geo.IsVisible)
                            firstSmoothingGroupIdx += geo.Crystal.Faces.Length;
                    }
                    break;
                case CPlugCrystal.TriggerLayer trigger:
                    {
                        var sourcePositions = trigger.Crystal!.Positions;
                        if (trigger.IsEnabled)
                            properties |= MeshProperties.Enabled;
                        foreach (var face in trigger.Crystal.Faces)
                        {
                            var mat = face.Material!.MaterialUserInst!;
                            var bucketKey = (mat, -1); // no smoothing groups for triggers
                            if (!buckets.TryGetValue(bucketKey, out var bucket))
                            {
                                bucket = new MaterialBucket()
                                {
                                    Positions = new List<Vec3>(),
                                    Normals = new List<Vec3>(),
                                    TexCoords = new List<Vec2>(),
                                    LightmapCoords = new List<Vec2>(),
                                    Indices = new List<int>(),
                                    Type = Trigger,
                                    Collidable = false,
                                    WeldMap = new Dictionary<(Vec3, Vec2, Vec2), int>(),
                                    SmoothingGroup = -1
                                };
                                buckets[bucketKey] = bucket;
                            }

                            for (int i = 1; i < face.Vertices.Length - 1; i++)
                            {
                                var corners = new[] { face.Vertices[0], face.Vertices[i], face.Vertices[i + 1] };

                                foreach (var corner in corners)
                                {
                                    var key = (sourcePositions[corner.Index], corner.TexCoord, corner.LightmapCoord);
                                    if (!bucket.WeldMap.TryGetValue(key, out int dst))
                                    {
                                        dst = bucket.Positions.Count;
                                        bucket.WeldMap[key] = dst;
                                        bucket.Positions.Add(sourcePositions[corner.Index]);
                                        bucket.TexCoords.Add(corner.TexCoord);
                                        bucket.LightmapCoords.Add(corner.LightmapCoord);
                                        bucket.Normals.Add(Vec3.Zero);
                                    }
                                    bucket.Indices.Add(dst);
                                }
                            }
                        }
                    }
                    break;
                case CPlugCrystal.SpawnPositionLayer spawn:
                    {
                        if (!spawn.IsEnabled)
                            continue;
                        spawnModel = GbxItemUtils.CreateSpawnModel();
                        waypointSpawnPos = spawn.SpawnPosition;
                        waypointSpawnRot = Quaternion.CreateFromYawPitchRoll(spawn.HorizontalAngle * MathUtils.Deg2Rad, spawn.VerticalAngle * MathUtils.Deg2Rad, spawn.RollAngle * MathUtils.Deg2Rad);

                        var position = spawn.SpawnPosition.ToVector3();
                        spawnModel.Loc = Iso4Utils.IsoFromPitchYawRoll(position, spawn.VerticalAngle, spawn.HorizontalAngle, spawn.RollAngle);
                    }
                    break;
                default:
                    continue;
            }

            // concatenate buckets into final index buffer, recording submesh ranges
            foreach (var (bucketKey, bucket) in buckets)
            {
                var mat = bucketKey.mat;
                var posArr = bucket.Positions.ToArray();
                var idxArr = bucket.Indices.ToArray();
                var texArr = bucket.TexCoords?.ToArray() ?? [];
                var lmArr = bucket.LightmapCoords?.ToArray() ?? [];

                var normalizedModel = new NormalizedModel();
                if (bucket.Type == Mesh)
                {

                    var nrmArr = GbxItemUtils.ComputeFlatNormals(posArr, idxArr);
                  
                    Vector3[] tangents = [];
                    Vector3[] bitangents = [];
                    if (bucket.TexCoords.Count > 0)
                    {
                        CalculateTangents(
                            posArr.Select(v => v.AsVector3()).ToArray(), 
                            nrmArr.Select(v => v.AsVector3()).ToArray(),
                            idxArr,
                            texArr.Select(v => v.AsVector2()).ToArray(),
                            out tangents, 
                            out bitangents);
                        tangents = tangents.Select(v=>QuantizeVec3_10b(v)).Select(v=>v.ToVector3()).ToArray();
                        bitangents = bitangents.Select(v=>QuantizeVec3_10b(v)).Select(v=>v.ToVector3()).ToArray();
                    }
                    nrmArr = nrmArr.Select(QuantizeVec3_10b).ToArray();

                    ParseCPlugMaterialUserInst(mat, normalizedItem, out int materialPoolKey);

                    normalizedModel.Type = ModelType.Static;
                    var mesh = new NormalizedMesh()
                    {
                        Positions = posArr,
                        Normals = nrmArr,
                        TexCoords0 = texArr.Length> 0 ? texArr.ToArray() : null,
                        LightmapCoords = lmArr.Length > 0 ? lmArr.ToArray() : null,
                        TangentUs = tangents.Length > 0 ? tangents.Select(v => v.ToVec3()).ToArray() : null,
                        TangentVs = bitangents.Length > 0 ? bitangents.Select(v => v.ToVec3()).ToArray() : null,
                        Colors = null,
                        Indices = idxArr,
                        Name = GbxItemUtils.MaterialToName(mat),
                    };
                    int key = normalizedItem.MeshPool.Count;
                    normalizedItem.MeshPool.Add(key, mesh);

                    var meshRef = new MeshRef()
                    {
                        MeshKey = key,
                        MaterialKey = materialPoolKey,
                        Properties = properties,
                        SmoothingGroup = bucket.SmoothingGroup
                    };
                    meshes.Add(meshRef);
                }
                else if (bucket.Type == Trigger)
                {
                    var shape = new NormalizedShape()
                    {
                        Positions = posArr,
                        Indices = idxArr,
                        SurfaceMaterialIds = Enumerable.Repeat(mat.SurfacePhysicId, idxArr.Length / 3).ToArray(),
                        SurfaceGameplayIds = Enumerable.Repeat(mat.SurfaceGameplayId, idxArr.Length / 3).ToArray()
                    };
                    int key = normalizedItem.ShapePool.Count;
                    normalizedItem.ShapePool.Add(key, shape);
                    triggers.Add(new ShapeRef()
                    {
                        ShapeKey = key,
                        Role = ShapeRole.Trigger_Waypoint,
                    });
                }
                else if (bucket.Type == Collision)
                {
                    var shape = new NormalizedShape()
                    {
                        Positions = posArr,
                        Indices = idxArr,
                        SurfaceMaterialIds = Enumerable.Repeat(mat.SurfacePhysicId, idxArr.Length / 3).ToArray(),
                        SurfaceGameplayIds = Enumerable.Repeat(mat.SurfaceGameplayId, idxArr.Length / 3).ToArray()
                    };
                    int key = normalizedItem.ShapePool.Count;
                    normalizedItem.ShapePool.Add(key, shape);
                    collisionShapes.Add(new ShapeRef()
                    {
                        ShapeKey = key,
                        Role = ShapeRole.Static,
                    });
                }
            }
        }

        var root = new NormalizedModel()
        {
            Type = ModelType.Container,
        };
        normalizedItem.ModelPool.Add(normalizedItem.ModelPool.Count, root);
        if (meshes.Count > 0 || collisionShapes.Count > 0)
        {
            var model = new NormalizedModel()
            {
                Type = ModelType.Static,
                Meshes = meshes,
                Shapes = collisionShapes,
            };
            var key = normalizedItem.ModelPool.Count;
            normalizedItem.ModelPool.Add(key, model);
            root.Children.Add(new EntityRef() { ModelKey = key });
        }
        if (triggers.Count == 0 && waypointSpawnPos is { } triggerlessPos && normalizedItem.WaypointType == EWaypointType.Start)
            normalizedItem.TriggerlessSpawn = (triggerlessPos, waypointSpawnRot ?? Quaternion.Identity);   // Start without trigger
        if (triggers.Count > 0)
        {
            var model = new NormalizedModel()
            {
                Type = ModelType.Trigger_Waypoint,
                Shapes = triggers,
                WaypointNoRespawn = false,
                WaypointType = normalizedItem.WaypointType,
            };
            var key = normalizedItem.ModelPool.Count;
            normalizedItem.ModelPool.Add(key, model);
            root.Children.Add(new EntityRef()
            {
                ModelKey = key,
                WaypointSpawnPosition = waypointSpawnPos,
                WaypointSpawnRotation = waypointSpawnRot,
            });
        }
        

        normalizedItem.Model = root;
    }

    public Vec3 QuantizeVec3_10b(Vec3 value)
    {
        float x = Math.Clamp(value.X, -1f, 1f);
        float y = Math.Clamp(value.Y, -1f, 1f);
        float z = Math.Clamp(value.Z, -1f, 1f);

        x = MathF.Round(x * 511f) / 511f;
        y = MathF.Round(y * 511f) / 511f;
        z = MathF.Round(z * 511f) / 511f;

        return new Vec3(x, y, z);
    }
    public static void CalculateTangents(
        Vector3[] positions,
        Vector3[] normals,
        int[] indices,
        Vector2[] texCoords,
        out Vector3[] tangents,
        out Vector3[] bitangents)
    {
        int vertexCount = positions.Length;

        tangents = new Vector3[vertexCount];
        bitangents = new Vector3[vertexCount];

        for (int i = 0; i < indices.Length; i += 3)
        {
            int i0 = indices[i + 0];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];

            Vector3 p0 = positions[i0];
            Vector3 p1 = positions[i1];
            Vector3 p2 = positions[i2];

            Vector2 uv0 = texCoords[i0];
            Vector2 uv1 = texCoords[i1];
            Vector2 uv2 = texCoords[i2];

            Vector3 edge1 = p1 - p0;
            Vector3 edge2 = p2 - p0;

            float du1 = uv1.X - uv0.X;
            float dv1 = uv1.Y - uv0.Y;
            float du2 = uv2.X - uv0.X;
            float dv2 = uv2.Y - uv0.Y;

            float det = du1 * dv2 - du2 * dv1;

            // Degenerate UV triangle
            if (MathF.Abs(det) < 1e-8f)
                continue;

            float invDet = 1.0f / det;

            Vector3 tangent =
                (edge1 * dv2 - edge2 * dv1) * invDet;

            Vector3 bitangent =
                (edge2 * du1 - edge1 * du2) * invDet;

            tangents[i0] += tangent;
            tangents[i1] += tangent;
            tangents[i2] += tangent;

            bitangents[i0] += bitangent;
            bitangents[i1] += bitangent;
            bitangents[i2] += bitangent;
        }

        // Orthogonalize and normalize per vertex.
        for (int i = 0; i < vertexCount; i++)
        {
            Vector3 n = normals[i].Normalized();

            // Gram-Schmidt: T must be perpendicular to N.
            Vector3 t = tangents[i];
            t = t - n * Vector3.Dot(n, t);

            if (t.LengthSquared() > 1e-8f)
                t = Vector3.Normalize(t);
            else
                t = Vector3.Zero;

            tangents[i] = t;

            // Reconstruct B from N × T.
            Vector3 b = Vector3.Cross(n, t);

            // Preserve the UV handedness.
            if (Vector3.Dot(b, bitangents[i]) < 0.0f)
                b = -b;

            bitangents[i] = b;
        }
    }

    ToolResult<None> ParsePrefabEntityModel(CPlugPrefab prefab, EntityRefBase? entityRef, NormalizedItem normalizedItem) 
    {
        if (parseContext.nodeRefTable.TryGetKey(prefab, out var key))
        {
            entityRef!.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();
        var container = new NormalizedModel()
        {
            Type = ModelType.Container,
        };
        normalizedItem.ModelPool.Add(key.GetHashCode(), container);

        if (entityRef is null)
            normalizedItem.Model = container; // set model if entityref is null (root entityModel)
        else
            entityRef.ModelKey = key.GetHashCode(); // set model key if entityref is provided (variant)


        foreach (var ent in prefab.Ents)
        {
            var entParseResult = ParseEntRef(ent, normalizedItem, container);
            if (entParseResult.IsFailure)
                return entParseResult;
        }
        return ToolResult.Success(nameof(ItemParser));
    }
    ToolResult<None> ParsePrefab(CPlugPrefab prefab, EntityRefBase entityRef, NormalizedItem normalizedItem)
    {
        if (parseContext.nodeRefTable.TryGetKey(prefab, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }
        key = normalizedItem.ModelPool.Count.ToString();


        var model = new NormalizedModel()
        {
            Type = ModelType.Container,
        };
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        entityRef.ModelKey = key.GetHashCode();
        parseContext.nodeRefTable.Register(key, prefab);

        foreach (var ent in prefab.Ents)
        {
            var entParseResult = ParseEntRef(ent, normalizedItem, model);
            if (entParseResult.IsFailure)
                return entParseResult;
        }
        return ToolResult.Success(nameof(ItemParser));
    }
    ToolResult<None> ParseEntRef(EntRef entRef, NormalizedItem normalizedItem, NormalizedModel container)
    {
        // Special case kinematic constraints, which are not represented as a model but rather as a constraint on another entity
        if (entRef.Model is NPlugDyna_SKinematicConstraint kinematicConstraint)
        {
            return ParseKinematicConstraint(kinematicConstraint, entRef);
        }
        // Special case spawnModel, which are not represented as a model but rather as a constraint on another entity
        if (entRef.Model is CPlugSpawnModel spawnModel)
        {
            ParseSpawnModel(spawnModel, entRef);
            return ToolResult.Success(nameof(ItemParser));
        }

        
        var entityRef = new EntityRef()
        {
            Position = entRef.Position.ToVector3(),
            Rotation = entRef.Rotation.ToQuaternion(),
        };
        container.Children.Add(entityRef);

        return ParseEntityModel(entRef.Model, entRef, entityRef, normalizedItem);
    }
    ToolResult<None> ParseEntityModel(CMwNod? entityModel, EntRef entRef, EntityRefBase entityRefBase, NormalizedItem normalizedItem)
    {
        var entityRef = entityRefBase as EntityRef;
        switch (entityModel)
        {
            case CPlugStaticObjectModel staticObjectModel:
                return ParseStaticObjectModel(staticObjectModel, entityRefBase, normalizedItem);
            case CPlugDynaObjectModel dynaObjectModel:
                return ParseDynamicObjectModel(dynaObjectModel, entRef, entityRef!, normalizedItem);
            case NPlugTrigger_SSpecial triggerSpecial:
                return ParseTriggerSpecial(triggerSpecial, entityRef!, normalizedItem);
            case NPlugTrigger_SWaypoint triggerWaypoint:
                return ParseTriggerWaypoint(triggerWaypoint, entityRef!, normalizedItem);
            case CGameCommonItemEntityModel commonItemEntityModel:
                return ParseCommonItemEntityModel(commonItemEntityModel, entityRefBase, normalizedItem);
            case CPlugPrefab nestedPrefab:
                return ParsePrefab(nestedPrefab, entityRefBase, normalizedItem);
            case CPlugVegetTreeModel vegetTreeModel:
                return ParseVegetTreeModel(vegetTreeModel, entityRefBase, normalizedItem);
            case CPlugFxSystem fxSystem:
                return ParseFxSystem(fxSystem, entityRefBase, normalizedItem);
            case CPlugPlacementPatch placementPatch:
                return ParsePlacementPatch(placementPatch, entityRefBase, normalizedItem);
            case null:
                {
                    switch (entRef?.Params)
                    {
                        case NPlugItemPlacement_SPlacement sPlacement:
                            return ParseSPlacement(sPlacement, entityRef!, normalizedItem);
                        case NPlugItemPlacement_SPlacementGroup sPlacementGroup:
                            return ParseSPlacementGroup(sPlacementGroup, entityRef!, normalizedItem);
                        default:
                            return ToolResult.Success(nameof(ItemParser));
                    }
                }
        }
        return ToolResult.Success(nameof(ItemParser));
    }
    ToolResult<None> ParseKinematicConstraint(NPlugDyna_SKinematicConstraint kinematicConstraint, EntRef entRef)
    {
        var constraintParams = (entRef.Params as NPlugDyna_SPrefabConstraintParams)!;
        if (constraintParams.Ent2 >= parseContext.processedDynaObjectModels.Count)
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingDynamicConstraintTarget);
        
        if(!parseContext.dynaIndexToEntityRef.TryGetValue(constraintParams.Ent2, out var targetEntityRef))
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingDynamicConstraintTarget);

        targetEntityRef.KinematicConstraint = kinematicConstraint;

        if (constraintParams.Ent1 >= 0)
        {
            if (constraintParams.Ent1 >= parseContext.processedDynaObjectModels.Count)
                return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingDynamicConstraintParent);

            if(!parseContext.dynaIndexToEntityRef.TryGetValue(constraintParams.Ent1, out var parentEntityRef))
                return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingDynamicConstraintParent);
            targetEntityRef.RelativeMovingParentKey = parentEntityRef.ModelKey;
        }

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseStaticObjectModel(CPlugStaticObjectModel staticObjectModel, EntityRefBase entityRef, NormalizedItem normalizedItem)
    {
        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(staticObjectModel, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();

        // register this model in the nodeRefTable so we don't parse it again
        parseContext.nodeRefTable.Register(key, staticObjectModel);

        var model = new NormalizedModel()
        {
            Type = ModelType.Static,
        };
        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();

        model.SourcePartFiles = SourcePartFiles(staticObjectModel.References.Mesh.File, staticObjectModel.References.Shape.File);

        // mesh
        var mesh = staticObjectModel.Mesh;
        if (mesh is not null)
            ParseSolid2Model(mesh, model, normalizedItem, staticObjectModel.IsMeshCollidable);

        // staticShape
        var shape = staticObjectModel.Shape;
        if (shape is null)
            return ToolResult.Success(nameof(ItemParser)); // early return if no shape

        model.GameplayMainDir = shape.Surf?.GameplayMainDir ?? new Vec3(0, 0, 1);

        var shapeRef = new ShapeRef()
        {
            Role = ShapeRole.Static,
        };
        var shapeResult = ParseShape(shape, shapeRef, normalizedItem);
        if (shapeResult.IsFailure)
            return shapeResult;
        model.Shapes.Add(shapeRef);


        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseDynamicObjectModel(CPlugDynaObjectModel dynamicObjectModel, EntRef ent, EntityRef entityRef, NormalizedItem normalizedItem)
    {
        // register this model in the dynaIndexToEntityRef so that kinematic constraints can reference it later
        parseContext.dynaIndexToEntityRef[parseContext.processedDynaObjectModels.Count] = entityRef;
        parseContext.processedDynaObjectModels.Add(dynamicObjectModel);
       

        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(dynamicObjectModel, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            entityRef.DynaObjectModelParams = ent.Params as NPlugDynaObjectModel_SInstanceParams;
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();

        // register this model in the nodeRefTable so we don't parse it again
        parseContext.nodeRefTable.Register(key, dynamicObjectModel);


        var model = new NormalizedModel()
        {
            Type = ModelType.Dynamic,
        };
        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();
        entityRef.DynaObjectModelParams = ent.Params as NPlugDynaObjectModel_SInstanceParams;

        model.SourcePartFiles = SourcePartFiles(dynamicObjectModel.References.Mesh.File,
            dynamicObjectModel.References.DynaShape.File ?? dynamicObjectModel.References.StaticShape.File);

        // mesh
        var mesh = dynamicObjectModel.Mesh;
        if (mesh is not null)
            ParseSolid2Model(mesh, model, normalizedItem, meshIsCollisionSource: false);

        // staticShape
        var staticShape = dynamicObjectModel.StaticShape;
        if (staticShape is not null)
        {
            var staticShapeRef = new ShapeRef()
            {
                Role = ShapeRole.Static,
            };
            model.GameplayMainDir = staticShape.Surf?.GameplayMainDir ?? new Vec3(0, 0, 1);

            var shapeResult = ParseShape(staticShape, staticShapeRef, normalizedItem);
            if (shapeResult.IsFailure)
                return shapeResult;
            model.Shapes.Add(staticShapeRef);
        }

        // dynamicShape
        var dynaShape = dynamicObjectModel.DynaShape;
        if (dynaShape is not null)
        {
            var dynamicShapeRef = new ShapeRef()
            {
                Role = ShapeRole.Dynamic,
            };
            model.GameplayMainDir = dynaShape.Surf?.GameplayMainDir ?? new Vec3(0, 0, 1);
            var shapeResult = ParseShape(dynaShape, dynamicShapeRef, normalizedItem);
            if (shapeResult.IsFailure)
                return shapeResult;

            model.Shapes.Add(dynamicShapeRef);
        }

        return ToolResult.Success(nameof(ItemParser));
    }

    /// <summary>
    /// Files of a shared part (<see cref="NormalizedModel.SourcePartFiles"/>): the external mesh, plus the shape when it is
    /// external too. Empty when the mesh is the model's own.
    /// </summary>
    static List<string> SourcePartFiles(GBX.NET.Components.GbxRefTableFile? meshFile, GBX.NET.Components.GbxRefTableFile? shapeFile)
    {
        if (meshFile is null || string.IsNullOrEmpty(meshFile.FilePath))
            return [];
        var files = new List<string> { RefPath(meshFile) };
        if (shapeFile is not null && !string.IsNullOrEmpty(shapeFile.FilePath))
            files.Add(RefPath(shapeFile));
        return files;
    }

    /// <summary>Absolute path of a reference when the Gbx was read from a file, else the path as stored.</summary>
    static string RefPath(GBX.NET.Components.GbxRefTableFile file)
    {
        try
        {
            var full = file.GetFullPath();
            if (Path.IsPathRooted(full))
                return Path.GetFullPath(full);
        }
        catch (Exception)
        {
            // no file system path on the ref table
        }
        return file.FilePath;
    }

    ToolResult<None> ParseTriggerSpecial(NPlugTrigger_SSpecial triggerSpecial, EntityRef entityRef, NormalizedItem normalizedItem)
    {
        if (parseContext.nodeRefTable.TryGetKey(triggerSpecial, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        var triggerShape = triggerSpecial.TriggerShape;
        if (triggerShape == null)
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingTriggerShape);

        key = normalizedItem.ModelPool.Count.ToString();
        parseContext.nodeRefTable.Register(key, triggerSpecial);

        // trigger gameplay
        ushort gamplayIdShort = ChunkSafeItemOperations.GetSurfaceGameplayId(triggerShape);
        var triggerGameplayId = ItemTriggerEffectConverter.ShortToGameplayId(gamplayIdShort);

        var model = new NormalizedModel()
        {
            Type = ModelType.Trigger_Special,
            TriggerGameplayId = triggerGameplayId,
            GameplayMainDir = triggerShape.Surf?.GameplayMainDir ?? new Vector3(0,0,1),
        };

        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();


        var triggerShapeRef = new ShapeRef()
        {
            Role = ShapeRole.Trigger_Special,
        };
        var shapeResult = ParseShape(triggerShape, triggerShapeRef, normalizedItem);
        if (shapeResult.IsFailure)
            return shapeResult;
        model.Shapes.Add(triggerShapeRef);

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseTriggerWaypoint(NPlugTrigger_SWaypoint triggerWaypoint, EntityRef entityRef, NormalizedItem normalizedItem)
    {
        // register this model in the waypointIndexToEntityRef so that waypoint spawn can reference it later
        parseContext.waypointIndexToEntityRef[parseContext.processedWaypointModels.Count] = entityRef;
        parseContext.processedWaypointModels.Add(triggerWaypoint);

        if (parseContext.nodeRefTable.TryGetKey(triggerWaypoint, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        var triggerShape = triggerWaypoint.TriggerShape;
        if (triggerShape == null)
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingTriggerShape);

        key = normalizedItem.ModelPool.Count.ToString();

        parseContext.nodeRefTable.Register(key, triggerWaypoint);


        var model = new NormalizedModel()
        {
            Type = ModelType.Trigger_Waypoint,
            WaypointType = (EWaypointType?)triggerWaypoint.Type,
            WaypointNoRespawn = triggerWaypoint.NoRespawn,
        };

        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();


        var triggerShapeRef = new ShapeRef()
        {
            Role = ShapeRole.Trigger_Waypoint,
        };
        var shapeResult = ParseShape(triggerShape, triggerShapeRef, normalizedItem);
        if (shapeResult.IsFailure)
            return shapeResult;
        model.Shapes.Add(triggerShapeRef);

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseSPlacement(NPlugItemPlacement_SPlacement sPlacement, EntityRef entityRef, NormalizedItem normalizedItem)
    {
        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(sPlacement, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();

        // register this model in the nodeRefTable so we don't parse it again
        parseContext.nodeRefTable.Register(key, sPlacement);

        var model = new NormalizedModel()
        {
            Type = ModelType.ItemAttachmentPoint,
        };
        var itemAttachmentPoint = ItemPlacementUtils.ReadSPlacement(sPlacement, entityRef.Position, entityRef.Rotation);
        model.AttachmentPoint = itemAttachmentPoint;

        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseSPlacementGroup(NPlugItemPlacement_SPlacementGroup sPlacementGroup, EntityRef entityRef, NormalizedItem normalizedItem)
    {
        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(sPlacementGroup, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();

        // register this model in the nodeRefTable so we don't parse it again
        parseContext.nodeRefTable.Register(key, sPlacementGroup);

        var model = new NormalizedModel()
        {
            Type = ModelType.ItemAttachmentGroup,
        };
        var itemAttachmentPoints = ItemPlacementUtils.ReadSPlacementGroup(sPlacementGroup);
        model.AttachmentGroup = itemAttachmentPoints;

        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseFxSystem(CPlugFxSystem fxSystem, EntityRefBase entityRef, NormalizedItem normalizedItem)
    {
        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(fxSystem, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();
        parseContext.nodeRefTable.Register(key, fxSystem);

        // not normalized, the compiler writes the same node back
        var model = new NormalizedModel()
        {
            Type = ModelType.ParticleFx,
            FxSystem = fxSystem,
        };
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        entityRef.ModelKey = key.GetHashCode();

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParsePlacementPatch(CPlugPlacementPatch patch, EntityRefBase entityRef, NormalizedItem normalizedItem)
    {
        if (parseContext.nodeRefTable.TryGetKey(patch, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();
        parseContext.nodeRefTable.Register(key, patch);

        // not normalized, the compiler writes the same node back
        var model = new NormalizedModel()
        {
            Type = ModelType.PlacementPatch,
            PlacementPatch = patch,
        };
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        entityRef.ModelKey = key.GetHashCode();

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseVegetTreeModel(CPlugVegetTreeModel treeModel, EntityRefBase entityRef, NormalizedItem normalizedItem)
    {
        //already parsed this model, just reference it
        if (parseContext.nodeRefTable.TryGetKey(treeModel, out var key))
        {
            entityRef.ModelKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ModelPool.Count.ToString();

        // register this model in the nodeRefTable so we don't parse it again
        parseContext.nodeRefTable.Register(key, treeModel);

        var model = new NormalizedModel()
        {
            Type = ModelType.VegetTreeModel,
        };
        // add the model to the pool so it can be referenced by other entities
        normalizedItem.ModelPool.Add(key.GetHashCode(), model);
        // set the entityRef to reference this model
        entityRef.ModelKey = key.GetHashCode();

        // data
        ParseVegetModelData(treeModel, model, normalizedItem);

        // mesh
        ParseVegetModelMeshes(treeModel, model, normalizedItem);

        // collision
        var collision = treeModel.Collision;
        if (collision is null)
            return ToolResult.Success(nameof(ItemParser)); // early return if no shape

        var shapeRef = new ShapeRef()
        {
            Role = ShapeRole.Static,
        };
        var shapeResult = ParseCollisionSurface(collision, shapeRef, normalizedItem);
        if (shapeResult.IsFailure)
            return shapeResult;
        model.Shapes.Add(shapeRef);

        return ToolResult.Success(nameof(ItemParser));
    }

    void ParseSpawnModel(CPlugSpawnModel spawnModel, EntRef entRef)
    {
        parseContext.unassignedSpawn ??= (entRef.Position.ToVector3(), entRef.Rotation.ToQuaternion());
        foreach(var waypointTrigger in parseContext.waypointIndexToEntityRef.Values)
        {
            if (waypointTrigger.WaypointSpawnPosition.HasValue)
                continue; // only first waypoint model can register spawn position
            // it is assumed that all waypoint triggers that are targeted are under the same prefab parent so position is relative to that.
            waypointTrigger.WaypointSpawnPosition = entRef.Position; 
            waypointTrigger.WaypointSpawnRotation = entRef.Rotation;
        }
    }
    void ParseSolid2Model(
        CPlugSolid2Model solid2Model,
        NormalizedModel normalizedModel,
        NormalizedItem normalizedItem,
        bool meshIsCollisionSource)
    {
        bool hasLods = solid2Model.LodMaxDistAtFov90?.Length > 0;
        normalizedModel.LODDistances = solid2Model.LodMaxDistAtFov90 ?? [];

        foreach (var shaded in solid2Model.ShadedGeoms ?? [])
        {
            var visual = solid2Model.Visuals![shaded.VisualIndex];
            if (!TryParseSolid2Material(solid2Model, shaded.MaterialIndex, normalizedItem, out int materialPoolKey))
                continue;
            var normalizedMaterial = normalizedItem.MaterialPool[materialPoolKey];

            if (visual is not CPlugVisualIndexedTriangles vit)
                continue;

            var meshRef = new MeshRef();
            meshRef.MaterialKey = materialPoolKey;
            ParseIndexedTriangles(vit, normalizedMaterial, meshRef, LightmapMode.Default_1_or_Last, normalizedItem);

            // disable collision for non-collision source meshes (shape takes role of collision)
            if (!meshIsCollisionSource)
                meshRef.Properties &= ~MeshProperties.Collidable; 

            // set LOD properties
            if (hasLods)
            {
                // LOD count = distances + 1 (ItemCompiler writes the distances here and counts Length + 1)
                if (!LODUtils.IsVisibleInAllLods(shaded.LodMask, solid2Model.LodMaxDistAtFov90!.Length + 1)) // check if has any lod or always visible
                {
                    meshRef.Properties |= MeshProperties.LOD;
                }
                meshRef.LODMask = shaded.LodMask;
            }

            // setting smoothing group to 0 for now. This can be updated if smoothing group information is available in the future.
            meshRef.SmoothingGroup = 0; 

            normalizedModel.Meshes.Add(meshRef);
        }

        if (solid2Model.LightInsts?.Length > 0)
        {
            var (skel, sockets) = GbxItemUtils.ParseSkel(solid2Model.Skel!);
            foreach (var light in solid2Model.LightInsts)
            {
                var model = solid2Model.LightUserModels![light.ModelIndex];
                var socket = sockets[light.SocketIndex];

                socket.LocalTransform.Deconstruct(out var rot, out var xyz);
                var m = new Matrix4x4(
                    rot.XX, rot.XY, rot.XZ, 0,
                    rot.YX, rot.YY, rot.YZ, 0,
                    rot.ZX, rot.ZY, rot.ZZ, 0,
                    0, 0, 0, 1);

                var lightRef = new LightRef()
                {
                    Position = xyz,
                    Rotation = Quaternion.CreateFromRotationMatrix(m),
                };
                ParseLightModel(model, socket, lightRef, normalizedItem);

                normalizedModel.Lights.Add(lightRef);
            }
        }
        else if(solid2Model.Lights?.Length > 0)
        {
            foreach(var l in solid2Model.Lights)
            {
                l.U05.Deconstruct(out var rot, out var xyz);
                var m = new Matrix4x4(
                   rot.XX, rot.XY, rot.XZ, 0,
                   rot.YX, rot.YY, rot.YZ, 0,
                   rot.ZX, rot.ZY, rot.ZZ, 0,
                   0, 0, 0, 1);

                var lightRef = new LightRef()
                {
                    Position = xyz,
                    Rotation = Quaternion.CreateFromRotationMatrix(m),
                };
                ParseLight(l, lightRef, normalizedItem);
                normalizedModel.Lights.Add(lightRef);
            }
        }
    }
    enum LightmapMode
    {
        None,
        Default_1_or_Last
    }
    ToolResult<None> ParseIndexedTriangles(
        CPlugVisualIndexedTriangles visual,
        NormalizedMaterial normalizedMaterial, 
        MeshRef meshRef,
        LightmapMode lightmapMode,
        NormalizedItem normalizedItem)
    {
        bool isMaterialUserInst = normalizedMaterial.Type == MaterialType.UserInstance;
        // properties, lod/smoothing group, etc. are set within static object model compilation.
        meshRef.Properties = MeshProperties.Enabled | MeshProperties.Visible;
        if (isMaterialUserInst && normalizedMaterial.MaterialUserInst!.SurfacePhysicId != CPlugSurface.MaterialId.NotCollidable)
            meshRef.Properties |= MeshProperties.Collidable;

        // already parsed this mesh, just reference it
        if (parseContext.nodeRefTable.TryGetKey(visual, out var key))
        {
            meshRef.MeshKey = key.GetHashCode();
        }
        else if(visual.VertexStreams.Count == 1) 
        {
            var stream = visual.VertexStreams[0];

            var tangentsUs = stream.TangentUs;
            var tangentVs = stream.TangentVs;

            Vec2[]? texCoords0 = null;
            Vec2[]? texCoords1 = null;
            Vec2[]? texCoords2 = null;
            Vec2[]? lightmapCoords = null;


            bool hasUv0 = stream.UVs.TryGetValue(0, out var uv0);
            bool hasUv1 = stream.UVs.TryGetValue(1, out var uv1);
            bool hasUv2 = stream.UVs.TryGetValue(2, out var uv2);
            if (isMaterialUserInst && (normalizedMaterial.MaterialUserInst!.CstValues is null || normalizedMaterial.MaterialUserInst.CstValues.Length == 0))
            {
                switch(lightmapMode)
                {
                    case LightmapMode.Default_1_or_Last:
                        if (hasUv0)
                            texCoords0 = uv0;
                        if (hasUv1)
                            lightmapCoords = uv1;
                        break;

                    case LightmapMode.None:
                        if (hasUv0)
                            texCoords0 = uv0;
                        if (hasUv1)
                            texCoords1 = uv1;
                        break;
                }
            }
            else
            {
                switch (lightmapMode)
                {
                    case LightmapMode.Default_1_or_Last:
                        if (hasUv2)
                        {
                            texCoords0 = uv0;
                            lightmapCoords = uv1;
                            texCoords1 = uv2;

                        }
                        else if (hasUv1)
                        {
                            texCoords0 = uv0;
                            lightmapCoords = uv1;
                        }
                        else if (hasUv0)
                        {
                            lightmapCoords = uv0;
                        }
                        break;

                    case LightmapMode.None:
                        if (hasUv2)
                        {
                            texCoords0 = uv0;
                            texCoords1 = uv1;
                            texCoords2 = uv2;

                        }
                        else if (hasUv1)
                        {
                            texCoords0 = uv0;
                            texCoords1 = uv1;
                        }
                        else if (hasUv0)
                        {
                            texCoords0 = uv0;
                        }
                        break;
                }
               

            }
            var normalizedMesh = new NormalizedMesh()
            {
                Positions = stream.Positions!,
                Normals = stream.Normals!,
                TexCoords0 = texCoords0,
                TexCoords1 = texCoords1,
                TexCoords2 = texCoords2,
                LightmapCoords = lightmapCoords,
                Colors = stream.Colors.TryGetValue(0, out var col) ? col : null,
                Colors2 = stream.Colors.TryGetValue(1, out var col2) ? col2 : null,
                Indices = visual.IndexBuffer!.Indices,
                TangentUs = tangentsUs,
                TangentVs = tangentVs,
                Name = normalizedMaterial.Name,
                DirtyVision = stream.DirtyVision,
                IsStatic = stream.IsStatic,
                SkipVision = stream.SkipVision,
                CompressTexCoords = stream.CompressTexCoords,
                CompressLocalFloat3 = stream.CompressLocalFloat3,
            };
            key = normalizedItem.MeshPool.Count.ToString();
            parseContext.nodeRefTable.Register(key, visual);
            normalizedItem.MeshPool.Add(key.GetHashCode(), normalizedMesh);
            meshRef.MeshKey = key.GetHashCode();
        }
        else if (visual.Vertices.Length > 0)
        {
            var emptyMesh = new NormalizedMesh()
            {
                Positions = visual.Vertices.Select(v => v.Position).ToArray(),
                Normals = visual.Vertices.Select(v => v.Normal ?? new Vec3(0, 1, 0)).ToArray(),
                Name = normalizedMaterial.Name,
                TangentUs = visual.Tangents?.ToArray(),
                TangentVs = visual.BiTangents?.ToArray(),
                // missing texcoords, lightmapcoords, colors, tangents, bitangents. This is a fallback for meshes that don't have a vertex stream but have vertices.
            };
            key = normalizedItem.MeshPool.Count.ToString();
            parseContext.nodeRefTable.Register(key, visual);
            normalizedItem.MeshPool.Add(key.GetHashCode(), emptyMesh);
            meshRef.MeshKey = key.GetHashCode();
        }
        else
        {
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingMesh);
        }
        var mesh = normalizedItem.MeshPool[meshRef.MeshKey];
        meshRef.PreLightGenerator = GbxItemUtils.ComputePreLightGenFromMeshData(mesh);
        return ToolResult.Success(nameof(ItemParser));
    }

    void ParseLightModel(CPlugLightUserModel lightModel, Socket socket, LightRef lightRef, NormalizedItem normalizedItem)
    {
        // currently no reference reuse for lights as they are lightweight.

        var key = normalizedItem.LightPool.Count.ToString();
        var normalizedLight = new NormalizedLight
        {
            LightModel = ObjectCloner.DeepCloneObject(lightModel)!,
            Name = $"Light_{key}",
        };

        normalizedItem.LightPool.Add(key.GetHashCode(), normalizedLight);
        lightRef.LightKey = key.GetHashCode();
    }
    void ParseLight(CPlugSolid2Model.Light light, LightRef lightRef, NormalizedItem normalizedItem)
    {
        var key = normalizedItem.LightPool.Count.ToString();
        var normalizedLight = new NormalizedLight
        {
            Light = ObjectCloner.DeepCloneObject(light)!,
            Name = $"Light_{key}",
        };

        normalizedItem.LightPool.Add(key.GetHashCode(), normalizedLight);
        lightRef.LightKey = key.GetHashCode();
    }

    ToolResult<None> ParseCollisionSurface(CollisionSurface collisionSurface, ShapeRef shapeRef, NormalizedItem normalizedItem)
    {
        var key = normalizedItem.ShapePool.Count.ToString();

        var shape = new NormalizedShape()
        {
        };

        // handle different surface types (only mesh was seen before)
        switch (collisionSurface.Surf)
        {
            case CPlugSurface.Mesh mesh:
                ParseSurfaceMesh(mesh, shape, normalizedItem);
                break;
            default:
                return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.UnsupportedSurfaceType);
        }
        normalizedItem.ShapePool.Add(key.GetHashCode(), shape);
        shapeRef.ShapeKey = key.GetHashCode();


        return ToolResult.Success(nameof(ItemParser));
    }
    void ParseVegetModelMeshes(CPlugVegetTreeModel treeModel, NormalizedModel normalizedModel, NormalizedItem normalizedItem)
    {
        bool hasLods = treeModel.LodMaxDists?.Length > 0;
        normalizedModel.LODDistances = treeModel.LodMaxDists ?? [];
        Dictionary<int, int> materialPoolKeysByIndex = [];
        for (int i = 0; i < treeModel.LodModels?.Length; ++i)
        {
            var lodMask = LODUtils.LodMaskFromLods([i]);
            var group = treeModel.LodModels[i];
            foreach(var shadedGeom in group.ShadedGeoms ?? [])
            {
                var material = treeModel.Materials![shadedGeom.ModelMaterialIndex];
                if(!materialPoolKeysByIndex.TryGetValue(shadedGeom.ModelMaterialIndex, out var materialPoolKey))
                {
                    ParseTextureSet(material, normalizedItem, out materialPoolKey);
                    materialPoolKeysByIndex[shadedGeom.ModelMaterialIndex] = materialPoolKey;
                }
                var normalizedMaterial = normalizedItem.MaterialPool[materialPoolKey];
                normalizedMaterial.Name = treeModel.TextureNames?.ElementAtOrDefault(shadedGeom.ModelMaterialIndex) ?? normalizedMaterial.Name;

                var visual = shadedGeom.Visual;
                if (visual is not CPlugVisualIndexedTriangles vit)
                    continue;

                var meshRef = new MeshRef();
                meshRef.MaterialKey = materialPoolKey;

                ParseIndexedTriangles(vit, normalizedMaterial, meshRef, material.U09 != 1 ? LightmapMode.Default_1_or_Last : LightmapMode.None, normalizedItem);

                meshRef.Properties &= ~MeshProperties.Collidable;

                // set LOD properties
                if (hasLods)
                {
                    // LOD count = distances + 1 (like ItemCompiler); with Length alone the LOD 0 meshes of a 2-LOD tree
                    // counted as "visible in all LODs" and were exported into LOD 1 as well (game crashed)
                    if (!LODUtils.IsVisibleInAllLods(lodMask, treeModel.LodMaxDists!.Length + 1)) // check if has any lod or always visible
                    {
                        meshRef.Properties |= MeshProperties.LOD;
                    }
                    meshRef.LODMask = lodMask;
                }
                meshRef.SmoothingGroup = 0;

                normalizedModel.Meshes.Add(meshRef);
            }
        }
    }
    void ParseVegetModelData(CPlugVegetTreeModel treeModel, NormalizedModel normalizedModel, NormalizedItem normalizedItem)
    {
        normalizedModel.VegetTreeModel = treeModel;
    }

    ToolResult<None> ParseShape(CPlugSurface surface, ShapeRef shapeRef, NormalizedItem normalizedItem)
    {
        if (parseContext.nodeRefTable.TryGetKey(surface, out var key))
        {
            shapeRef.ShapeKey = key.GetHashCode();
            return ToolResult.Success(nameof(ItemParser));
        }

        key = normalizedItem.ShapePool.Count.ToString();

        parseContext.nodeRefTable.Register(key, surface);

        var shape = new NormalizedShape()
        {
        };

        // handle different surface types (only mesh was seen before)
        switch (surface.Surf)
        {
            case CPlugSurface.Mesh mesh:
                ParseSurfaceMesh(mesh, shape, normalizedItem);
                break;
            // Nadeo moving parts (ObstaclePusher DynaShape): convex hull with polygon faces
            case CPlugSurface.ConvexPolyhedron { Representation: 0 } polyhedron:
                ParseConvexPolyhedron(polyhedron, SurfaceMaterialId(surface, polyhedron.SurfaceIndex), shape);
                break;
            default:
                return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.UnsupportedSurfaceType);
        }


        normalizedItem.ShapePool.Add(key.GetHashCode(), shape);
        shapeRef.ShapeKey = key.GetHashCode();
      

        return ToolResult.Success(nameof(ItemParser));
    }

    /// <summary>Physics id of a primitive's material slot: SurfMaterial.SurfaceId, else the chunk 0x003 id list, else Concrete.</summary>
    static MaterialId SurfaceMaterialId(CPlugSurface surface, short index)
    {
        if (index >= 0 && index < surface.Materials.Length && surface.Materials[index].SurfaceId is { } id)
            return id;
        var chunk = surface.GetChunk<CPlugSurface.Chunk0900C003>();
        var ids = chunk?.U04 is { Length: > 0 } ? chunk.U04 : chunk?.U02;
        if (ids is not null && index >= 0 && index < ids.Length)
            return (MaterialId)ids[index];
        return MaterialId.Concrete;
    }

    /// <summary>Convex hull (polygon faces into Indices) as a triangle fan shape, one physics id for all faces.</summary>
    static void ParseConvexPolyhedron(CPlugSurface.ConvexPolyhedron polyhedron, MaterialId physicsId, NormalizedShape normalizedShape)
    {
        var indices = new List<int>();
        foreach (var face in polyhedron.Faces)
        {
            int start = (int)face.StartIndex;
            int count = (int)face.Count;
            if (count < 3 || start + count > polyhedron.Indices.Length)
                continue;
            for (int i = 1; i < count - 1; i++)
            {
                indices.Add((int)polyhedron.Indices[start]);
                indices.Add((int)polyhedron.Indices[start + i]);
                indices.Add((int)polyhedron.Indices[start + i + 1]);
            }
        }
        int triangles = indices.Count / 3;
        normalizedShape.Positions = polyhedron.Vertices.ToArray();
        normalizedShape.Indices = indices.ToArray();
        normalizedShape.SurfaceMaterialIds = Enumerable.Repeat(physicsId, triangles).ToArray();
        normalizedShape.SurfaceGameplayIds = Enumerable.Repeat(GameplayId.None, triangles).ToArray();
    }

    void ParseSurfaceMesh(CPlugSurface.Mesh mesh, NormalizedShape normalizedShape, NormalizedItem normalizedItem)
    {
        normalizedShape.Positions = mesh.Vertices.ToArray();

        // prepare arrays
        normalizedShape.Indices = new int[mesh.Triangles!.Length * 3];
        normalizedShape.SurfaceMaterialIds = new CPlugSurface.MaterialId[mesh.Triangles.Length];
        normalizedShape.SurfaceGameplayIds = new GameplayId[mesh.Triangles.Length];

        for (int i = 0; i < mesh.Triangles.Length; i++)
        {
            var triangle = mesh.Triangles[i];
            normalizedShape.Indices[i * 3 + 0] = triangle.Indices.X;
            normalizedShape.Indices[i * 3 + 1] = triangle.Indices.Y;
            normalizedShape.Indices[i * 3 + 2] = triangle.Indices.Z;

            // material id for collision surfaces
            normalizedShape.SurfaceMaterialIds[i] = (MaterialId)triangle.U02;
            normalizedShape.SurfaceGameplayIds[i] = (GameplayId)triangle.U03;
        }
    }
    /// <summary>
    /// Material of a shaded geom. Items made with the item editor / NadeoImporter store CustomMaterials (embedded
    /// CPlugMaterialUserInst); Nadeo's own items (ObstaclePusher etc.) leave them empty and reference external
    /// CPlugMaterial files in Materials instead ("Material\TechnicsTrims.Material.Gbx"). Those become a game
    /// material link ("Media\Material\TechnicsTrims") whose ids come from the material library on conversion.
    /// </summary>
    bool TryParseSolid2Material(CPlugSolid2Model solid2Model, int materialIndex, NormalizedItem normalizedItem, out int materialPoolKey)
    {
        materialPoolKey = 0;
        var customMaterials = solid2Model.CustomMaterials;
        if (customMaterials is { Length: > 0 } && materialIndex >= 0 && materialIndex < customMaterials.Length
            && customMaterials[materialIndex].MaterialUserInst is { } userInst)
        {
            ParseCPlugMaterialUserInst(userInst, normalizedItem, out materialPoolKey);
            return true;
        }

        var materials = solid2Model.Materials;
        string? materialFile = null;
        if (materials is not null && materialIndex >= 0 && materialIndex < materials.Count)
            materialFile = materials.Get(materialIndex)?.File?.FilePath;
        // MaterialIds: old solids name the material by id only
        if (materialFile is null && solid2Model.MaterialIds is { } ids && materialIndex >= 0 && materialIndex < ids.Length)
            materialFile = ids[materialIndex];
        if (string.IsNullOrWhiteSpace(materialFile))
            return false;

        string link = ExternalMaterialLink(materialFile);
        if (parseContext.externalMaterialKeys.TryGetValue(link, out materialPoolKey))
            return true;

        var material = GbxItemUtils.CreateErrorMat();
        material.IsUsingGameMaterial = true;
        material.Link = link;
        // unknown here (TM2020 CPlugMaterial has no surface id): collidable placeholder, the library decides on conversion
        material.SurfacePhysicId = MaterialId.Concrete;
        material.SurfaceGameplayId = GameplayId.None;

        materialPoolKey = normalizedItem.MaterialPool.Count.ToString().GetHashCode();
        normalizedItem.MaterialPool.Add(materialPoolKey, new NormalizedMaterial()
        {
            Type = MaterialType.UserInstance,
            MaterialUserInst = material,
            Name = link.Split('\\').Last(),
            ExternalMaterialFile = materialFile,
        });
        parseContext.externalMaterialKeys[link] = materialPoolKey;
        return true;
    }

    /// <summary>"Material\TechnicsTrims.Material.Gbx" / "..\Media\Material\X.Material.Gbx" -> "Media\Material\X".</summary>
    internal static string ExternalMaterialLink(string materialFile)
    {
        var parts = materialFile.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".." && p != ".").ToList();
        if (parts.Count == 0)
            return materialFile;
        string last = parts[^1];
        int dot = last.IndexOf('.');
        parts[^1] = dot > 0 ? last[..dot] : last;
        int media = parts.FindIndex(p => p.Equals("Media", StringComparison.OrdinalIgnoreCase));
        if (media >= 0)
            parts = parts.Skip(media).ToList();
        else
            parts.Insert(0, "Media");
        return string.Join('\\', parts);
    }

    void ParseCPlugMaterialUserInst(CPlugMaterialUserInst material, NormalizedItem normalizedItem, out int materialPoolKey)
    {
        // already parsed this material, just reference it
        if (parseContext.nodeRefTable.TryGetKey(material, out var key))
        {
            materialPoolKey = key.GetHashCode();
            return;
        }
        key = normalizedItem.MaterialPool.Count.ToString();
        parseContext.nodeRefTable.Register(key, material);
        var normalizedMaterial = new NormalizedMaterial()
        {
            Type = MaterialType.UserInstance,
            MaterialUserInst = material,
            Name = GbxItemUtils.MaterialToName(material),
        };
        materialPoolKey = key.GetHashCode();
        normalizedItem.MaterialPool.Add(materialPoolKey, normalizedMaterial);
    }
    void ParseTextureSet(TextureSet textureSet, NormalizedItem normalizedItem, out int materialPoolKey)
    {
        var key = normalizedItem.MaterialPool.Count.ToString();

        var normalizedMaterial = new NormalizedMaterial()
        {
            Type = MaterialType.TextureSet,
            TextureSet = textureSet,
            Name = Path.GetFileNameWithoutExtension(textureSet?.References.ColorImage.File?.FilePath ?? "Unknown TextureSet"),
        };
        materialPoolKey = key.GetHashCode();
        normalizedItem.MaterialPool.Add(materialPoolKey, normalizedMaterial);
    }


    /// <param name="entityRef">The variant the model belongs to, null: it is the whole item.</param>
    ToolResult<None> ParseCommonItemEntityModel(CGameCommonItemEntityModel commonItemEntityModel, EntityRefBase? entityRef, NormalizedItem normalizedItem)
    {
        if (entityRef is not null && parseContext.nodeRefTable.TryGetKey(commonItemEntityModel, out var parsedKey))
        {
            entityRef.ModelKey = parsedKey.GetHashCode();   // several variants with the same model
            return ToolResult.Success(nameof(ItemParser));
        }
        var containerkey = normalizedItem.ModelPool.Count.ToString();

        if (commonItemEntityModel.StaticObject is null)
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.MissingMesh);
        var staticModel = commonItemEntityModel.StaticObject;

        // root container
        var container = new NormalizedModel()
        {
            Type = ModelType.Container,
        };
        normalizedItem.ModelPool.Add(containerkey.GetHashCode(), container);
        if (entityRef is null)
            normalizedItem.Model = container;
        else
        {
            entityRef.ModelKey = containerkey.GetHashCode();
            parseContext.nodeRefTable.Register(containerkey, commonItemEntityModel);
        }

        // mesh
        var staticMeshRef = new EntityRef()
        {
            Position = Vec3.Zero,
            Rotation = Quaternion.Identity,
        };
        container.Children.Add(staticMeshRef);

        
        ParseStaticObjectModel(staticModel, staticMeshRef, normalizedItem);

        // triggerShape
        if (commonItemEntityModel.TriggerShape is null || commonItemEntityModel.TriggerShape is not CPlugSurface surface)
        {
            // Start without trigger: SpawnLoc alone is the spawn (rotation stored transposed, see ItemCompiler)
            if (normalizedItem.WaypointType == EWaypointType.Start)
            {
                var spawnLoc = commonItemEntityModel.SpawnLoc;
                var spawnRotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    spawnLoc.XX, spawnLoc.XY, spawnLoc.XZ, 0,
                    spawnLoc.YX, spawnLoc.YY, spawnLoc.YZ, 0,
                    spawnLoc.ZX, spawnLoc.ZY, spawnLoc.ZZ, 0,
                    0, 0, 0, 1));
                normalizedItem.TriggerlessSpawn = (new Vector3(spawnLoc.TX, spawnLoc.TY, spawnLoc.TZ), Quaternion.Normalize(Quaternion.Conjugate(spawnRotation)));
            }
            return ToolResult.Success(nameof(ItemParser)); // early return if no triggershape
        }

        bool isWaypoint = normalizedItem.WaypointType != EWaypointType.None;
        var triggerModel = new NormalizedModel()
        {
            Type = isWaypoint ? ModelType.Trigger_Waypoint : ModelType.Trigger_Special,
        };
        var triggerModelKey = normalizedItem.ModelPool.Count;
        normalizedItem.ModelPool.Add(triggerModelKey, triggerModel);
        
        var triggerShapeEntityRef = new EntityRef()
        {
            Position = Vec3.Zero,
            Rotation = Quaternion.Identity,
            ModelKey = triggerModelKey,
        };
        container.Children.Add(triggerShapeEntityRef);

        var shapeRef = new ShapeRef()
        {
            Role = isWaypoint ? ShapeRole.Trigger_Waypoint : ShapeRole.Trigger_Special,
        };
        triggerModel.Shapes.Add(shapeRef);

        var shapeResult = ParseShape(surface, shapeRef, normalizedItem);
        if (shapeResult.IsFailure)
            return shapeResult;


        if (isWaypoint)
        {
            triggerModel.WaypointType = normalizedItem.WaypointType;
            triggerModel.WaypointNoRespawn = false;

            // SpawnLoc rotation is stored transposed (inverse) compared to System.Numerics, see ItemCompiler
            var loc = commonItemEntityModel.SpawnLoc;
            var locRotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                loc.XX, loc.XY, loc.XZ, 0,
                loc.YX, loc.YY, loc.YZ, 0,
                loc.ZX, loc.ZY, loc.ZZ, 0,
                0, 0, 0, 1));
            triggerShapeEntityRef.WaypointSpawnPosition = new Vector3(loc.TX, loc.TY, loc.TZ);
            triggerShapeEntityRef.WaypointSpawnRotation = Quaternion.Normalize(Quaternion.Conjugate(locRotation));
        }
        else
        {
            ushort gamplayIdShort = ChunkSafeItemOperations.GetSurfaceGameplayId(surface);
            var triggerGameplayId = ItemTriggerEffectConverter.ShortToGameplayId(gamplayIdShort);
            triggerModel.TriggerGameplayId = triggerGameplayId;
        }

        return ToolResult.Success(nameof(ItemParser));
    }

    ToolResult<None> ParseVariantList(NPlugItem_SVariantList variantList, NormalizedItem normalizedItem)
    {
        // root container
        var containerkey = normalizedItem.ModelPool.Count;

        var container = new NormalizedModel()
        {
            Type = ModelType.Variant_List,
        };
        normalizedItem.ModelPool.Add(containerkey, container);
        normalizedItem.Model = container;

        // variants
        foreach(var variant in variantList.Variants ?? [])
        {
            var result = ParseVariant(variant, normalizedItem, container);
            if(result.IsFailure)
                return result;
        }
        return ToolResult.Success(nameof(ItemParser));
    }
    ToolResult<None> ParseVariant(NPlugItem_SVariant variant, NormalizedItem normalizedItem, NormalizedModel container)
    {
        if (variant.EntityModel is not CPlugPrefab && 
            variant.EntityModel is not CPlugStaticObjectModel &&
            variant.EntityModel is not CGameCommonItemEntityModel &&
            variant.EntityModel is not CPlugVegetTreeModel)
            return ToolResult.Fail(nameof(ItemParser), ErrorCodes.ItemParser.UnsupportedVariantType);


        var key = normalizedItem.ModelPool.Count;

        var normVariant = new NormalizedVariant()
        {
            Tags = [.. variant.Tags],
            HiddenInManualCycle = variant.HiddenInManualCycle,
        };
        container.Variants.Add(normVariant);

        var result = ParseEntityModel(variant.EntityModel, default!, normVariant, normalizedItem);
        if (result.IsFailure)
            return result;
        return ToolResult.Success(nameof(ItemParser));
    }
}
