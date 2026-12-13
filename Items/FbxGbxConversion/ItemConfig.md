# `item.info.json` Reference

`item.info.json` is the preferred configuration format for `FbxGbxConverter`.

It is a JSON-based configuration file that provides item metadata, mesh and material configuration, placement behavior, lighting, waypoints, and LOD information that cannot reliably be derived from the FBX itself.

Fields are described below using their serialized property names.

---

## `ItemConfig`

The root object of the configuration file.

| Field                   | Type                   | Default          | Description                                                             |
| ----------------------- | ---------------------- | ---------------- | ----------------------------------------------------------------------- |
| `Version`               | `int`                  | `1`              | Configuration format version. |
| `Type`                  | `string`               | `StaticObject`   | Dont change this! |
| `Collection`            | `string`               | `Stadium`        | Dont change this! |
| `AuthorName`            | `string`               | `""`             | Name of the item author.                                                |
| `Name`                  | `string?`              | `null`           | Optional name of the item.                                              |
| `Description`           | `string?`              | `null`           | Optional description of the item.                                       |
| `Waypoint`              | `Waypoint?`            | `null`           | Optional waypoint configuration.                                        |
| `Placement`             | `PlacementParameters?` | `null`           | Optional parameters controlling item placement in the editor.           |
| `Scale`                 | `float`                | `1.0`            | Global scale applied to the item.                                       |
| `DisableAutoCreateSound` | `bool?`                | `null`            | Prevents the item from automatically creating sound.                                       |
| `Materials`               | `MaterialConfig[]`     | `[]`             | Material definitions and their corresponding FBX/GBX material mappings. Required for each used material |
| `Meshes`                  | `MeshConfig[]`         | `[]`             | Configuration for individual nodes in the FBX.                          |
| `MovingGroups`          | `MovingGroupConfig[]`  | `[]`             | Moving-group configurations. |
| `Lights`                | `LightConfig[]`        | `[]`             | Light definitions to generate with the item.                            |
| `Assets`                | `AssetConfig[]`        | `[]`             | Files the item references by id (`Id`, `Path`, `Type`): textures of materials, particle fx bitmaps, light animation images. `Path` is relative to the config file unless absolute. |
| `Instances`             | `InstanceConfig[]`         | `[]`             | Configuration for used collection_instances, empties                          |
| `InstanceCollections`   | `InstanceCollectionConfig[]`         | `[]`             | Configuration for collection_instances                         |
| `LodParameters`         | `LodParameters?`       | `null`           | Optional LOD configuration. Required if meshes define LODs.                                             |
| `Variants`             | `VariantItemConfig?`           | `[]`  | Configuration for variants used in this item. Name identifier for each variant.            |

---

## `Waypoint`

Defines waypoint-related behavior for the item.

| Field                 | Type            | Default      | Description                                                               |
| --------------------- | --------------- | ------------ | ------------------------------------------------------------------------- |
| `Type`                | `EWaypointType` | `Checkpoint` | Type of waypoint represented by the item.                                 |
| `NoRespawn`           | `bool`          | `false`      | Prevents the waypoint from being used as a respawn point.                 |
| `DefaultGravitySpawn` | `Vec3?`         | `(0, -1, 0)` | Unknown effect. |
| `TorqueX`             | `float?`        | `0`          | Unknown effect.                                                           |
| `TorqueDuration`      | `int?`          | `0`          | Unknown effect.                                                           |

---

## `PlacementConfig`
Defines how an item can be positioned.

| Field                 | Type              | Default | Description                                                                       |
| --------------------- | ----------------- | ------- | --------------------------------------------------------------------------------- |
| `YawOnly`             | `bool`            | `false` | Restricts rotation to the yaw axis.                                               |
| `NotOnObject`         | `bool`            | `false` | Prevents the item from being placed on objects.                                   |
| `AutoRotation`        | `bool`            | `false` | Automatically rotates the item according to the placement surface.                |
| `SwitchPivotManually` | `bool`            | `false` | Allows the placement pivot to be switched manually.                               |
| `GhostMode`           | `bool`            | `true`  | Enables ghost mode for the item during placement.                |
| `HasPath`             | `bool`            | `false` | Enables PathMode for the item. Not sure what it does                |
| `IsFreelyAnchorable`  | `bool`            | `true`  | Indicates whether the item can be freely anchored or only on pivots.                |
| `CubeCenter`          | `Vec3?`           | `null`  | Center position of the placement/snap cube.                                       |
| `CubeSize`            | `float`           | `0`     | Size of the placement/snap cube.                                                  |
| `GridSnapHStep`       | `float`           | `0`     | Horizontal grid snapping step.                                                    |
| `GridSnapVStep`       | `float`           | `0`     | Vertical grid snapping step.                                                      |
| `GridSnapHOffset`     | `float`           | `0`     | Horizontal offset applied to grid snapping.                                       |
| `GridSnapVOffset`     | `float`           | `0`     | Vertical offset applied to grid snapping.                                         |
| `FlyVStep`            | `float`           | `0`     | Vertical step used when moving/flying the item during placement.                  |
| `FlyVOffset`          | `float`           | `0`     | Vertical offset used when moving/flying the item during placement.                |
| `PivotSnapDistance`   | `float`           | `0`     | Maximum distance at which a pivot can snap to another pivot.                      |
| `PivotPositions`      | `Vec3[]?`         | `[]`    | Available local pivot positions for placement.                                    |
| `PivotRotations`      | `Quat[]?`         | `[]`    | Rotations associated with the configured pivot positions.                         |
| `PlacementClass`      | `PlacementClass?` | `null`  | Optional configuration for snap placement on compatible groups, such as track borders. |

---

## `PlacementClass`
Defines placement snapping and layout attached to items such as on track borders.

| Field                  | Type                      | Default | Description                                                                |
| ---------------------- | ------------------------- | ------- | -------------------------------------------------------------------------- |
| `SizeGroup`            | `string?`                 | `null`  | Size category used to determine compatibility with placement groups.       |
| `CompatibleGroupsIds`  | `string[]?` | `[]`    | Groups on which this item can be placed.                                   |
| `AlwaysUp`             | `bool`                    | `false` | Keeps the item oriented upright regardless of the surface normal.          |
| `AlignToInterior`      | `bool`                    | `false` | Makes the item face toward the interior of the group.                      |
| `AlignToWorldDir`      | `bool`                    | `false` | Aligns the item according to the configured world direction.               |
| `WorldDir`             | `Vec3?`                   | `null`  | World-space direction used when `AlignToWorldDir` is enabled.              |
| `PatchLayouts`         | `PlacementPatchLayout[]?` | `[]`    | Placement layouts defining how items are distributed on compatible groups. |
| `GroupCurPatchLayouts` | `int[]?`                  | `[]`    | Current patch-layout index for each compatible group.                      |


---

## `PlacementPatchLayout`
Defines how multiple items are distributed within a placement patch.

| Field          | Type                      | Default | Description                                                                                  |
| -------------- | ------------------------- | ------- | -------------------------------------------------------------------------------------------- |
| `ItemCount`    | `int`                     | `0`     | Number of items placed in the patch. `0` uses as many items as the available spacing allows. |
| `ItemSpacing`  | `float`                   | `0`     | Space between consecutive items.                                                             |
| `FillAlign`    | `FillAlign`               | `0`     | Controls how the items are aligned within the available patch space.                         |
| `FillDir`      | `FillDir`                 | `U`  | Direction in which the items are filled within the patch. U = Left/Right, V= Front/Back                                         |
| `FillOffsetU`  | `float`                   | `0`  | Horizontal offset for fill alignment.                                         |
| `FillOffsetV`  | `float`                   | `0`  | Offset for fill alignment in back/front direction.                                         |
| `NormedPos`    | `float`                   | `0.5`   | Normalized horizontal position along the patch width. `0` is one side, `1` the other.        |
| `OnlyOnGroups` | `string[]?` | `[]`    | Restricts this layout to the specified patch groups.                                         |
| `Altitude`     | `float`                   | `0`     | Vertical offset above the patch.                                                             |


---
## `VariantItemConfig` 
Defines configuration for variants used in this item.

| Field        | Type          | Default | Description                                                                                 |
| ------------ | ------------- | ------- | ------------------------------------------------------------------------------------------- |
| `Name`       | `string`      | `""`    | Name of the variant.                                    |
| `Tags`       | `Dictionary<string,string>`      | `[]`    | Options which define where this variant is applicable. |
| `HiddenInManualCycle`      | `bool`      | `false`  | is this variant hidden during cycling of variants.                                               |

---

## `MaterialConfig`

Defines how a material in the FBX is converted. **Required for every material used!**

| Field        | Type          | Default | Description                                                                                 |
| ------------ | ------------- | ------- | ------------------------------------------------------------------------------------------- |
| `Name`       | `string`      | `""`    | Name of the material used in the fbx.                                    |
| `Type`       | `MaterialConfigType` | `Link` | `Link` (Nadeo material), `Custom` (own/game textures, see below) or `TextureSet` (VegetTree; also detected from the image fields). |
| `Link`       | `string`      | `""`    | Links the configured material to the corresponding material/resource in the Nadeo material library. |
| `Color`      | `Color?`      | `null`  | Optional color override (`TargetColor`; only colorizable game materials react to it).          |
| `PhysicsId`  | `MaterialId?` | `null`  | Optional physics/surface material override.                                               |
| `GameplayId` | `GameplayId?` | `null`  | Optional gameplay material override.                                                      |
| `BaseTexture`| `string?` | `null`  | Optional base texture override.                                                      |
| `Model`      | `string?` | `null`  | Shading model of a `Custom` material (see below).                                          |
| `ColorImage`, `NormalImage`, `RoughnessImage` | `string?` | `null` | Asset ids (`Assets`). VegetTree materials, and texture slots of `Custom` materials. |
| `SelfIllumImage`, `EnergyImage` | `string?` | `null` | Asset ids: self-illumination / energy texture of a `Custom` material. |
| `SelfIllumScale` | `float?` | `null` | `Custom`: glow strength (TDSNI, TDSNI_Night). Not set looks like 8; 1 is clearly dimmer. |
| `TilingU`, `TilingV` | `ETexAddress?` | `null` | Texture addressing: `Wrap` repeats, `Clamp` stretches the edge pixels outside 0..1. |
| `UvAnims`    | `UvAnimConfig[]?` | `null` | `Custom`: texture coordinate animations (see below). |

### Material linking

`Name` and `Link` are used to associate configuration entries with materials from the FBX/conversion pipeline.

`item.fbx` includes the material names used in blender. `Name` identifies these materials and `Link` is then used to find the entry in the `NadeoImporterMaterialLib.txt`.

This entry defines default material link, uv channels and gameplay effects.

### Custom materials (`"Type": "Custom"`)

Own or game textures on one of Nadeo's shading models, written as `UserTextures` of the material. Found by in-game
tests; details in `TM_Various/CustomMaterialTest/CustomMaterials.md`.

| `Model` | Look | Texture slots |
|---|---|---|
| `TDSN` | Opaque | `ColorImage`, `NormalImage` |
| `TDOSN` | Alpha test (alpha 0 = hole) | `ColorImage` (with alpha), `NormalImage` |
| `TDOBSN` | Alpha blend | `ColorImage` (with alpha), `NormalImage` |
| `TDSNE` | Dark by day, energy glow at night (after the shadow calculation) | `ColorImage`, `NormalImage`, `EnergyImage` |
| `TDSNI` | Self-illumination (`SelfIllumScale`) | `ColorImage`, `NormalImage`, `SelfIllumImage` |
| `TDSNI_Night` | Self-illumination at night only | `ColorImage`, `NormalImage`, `SelfIllumImage` |
| `TIAdd` | Additive glow (color added to what's behind, black = invisible) | `SelfIllumImage` |

- **Assets:** `"Type": "ImgFile"` = a `.dds` on disk (full mip chain, no PNG; light animations use `.tga`/`.png` instead), `"Type": "GameTexture"` = a path inside
  the game data, e.g. `"Stadium\\Media\\Texture\\Image\\RoadIce_D.dds"` (used as is, nothing is shipped).
- **Paths:** the game reads `ImgFile` textures relative to `Documents\Trackmania`, so they must lie below `Items\`; the
  asset path is cut at its first `Items\` segment (e.g. `Items\_BlenderAssets\Tex_B.dds`). Where the game finds them:
  - Editor: on disk, for every item.
  - Play mode: the editor embeds the items when saving the map, but not these texture files. Embedded static items then
    find textures only in the map's files (so they must be embedded as well); moving items/prefabs only on disk (so in a
    shared map they only work with `GameTexture` assets).
  - `GameTexture` assets always work.
- The mesh needs UVs (the compiler then writes the tangents the custom shaders require).
- `RoughnessImage` is written but had no visible effect in any test. Moving items show no texture animation.

```json
"Assets": [ { "Id": "IceD", "Path": "Stadium\\Media\\Texture\\Image\\RoadIce_D.dds", "Type": "GameTexture" },
            { "Id": "IceN", "Path": "Stadium\\Media\\Texture\\Image\\IcePy_N.dds", "Type": "GameTexture" } ],
"Materials": [ { "Name": "Ice", "Type": "Custom", "Model": "TDSN", "ColorImage": "IceD", "NormalImage": "IceN", "PhysicsId": "RoadIce" } ]
```

### `UvAnimConfig`

Animates the texture coordinates of a `Custom` material. In-game only on `TIAdd` with `Layer` `SelfIllum`, static items.

| Field | Type | Default | Description |
|---|---|---|---|
| `Layer` | `string` | `SelfIllum` | Texture layer to animate. |
| `Type` | `string` | `TransLinear` | `TransLinear` scrolls, `TransSubTexture` plays a flip-book over an atlas (other types are written but didn't animate). |
| `Period` | `float` | `1` | Seconds per cycle. |
| `InputVal` | `string` | `GameTime` | Time source (`GameTime`, `RaceTime`, ...). |
| `SpeedU`, `SpeedV` | `float` | `0` | `TransLinear`: scroll per period. |
| `FrameCount`, `FramesX`, `FramesY` | `int` | `0` | `TransSubTexture`: frames and atlas grid. |
| `Data` | `ulong?` | `null` | Raw value written instead of the one encoded from the fields above. |

---

## `LodParameters`

Defines global LOD distance settings for the item.

| Field             | Type      | Default | Description                                                   |
| ----------------- | --------- | ------- | ------------------------------------------------------------- |
| `MaxLodDistances` | `float[]` | `[]`    | Maximum distance value associated with each global LOD level. More than 3 entries might result in nodes splitting into multiple groups.|

The values represent the configured LOD distance.

For example:

```text
MaxLodDistances = [100, 200, 400]
```

corresponds to the configured LOD distance values for the respective LOD levels.
Implicitly the last LOD level is from the last configured distance (or 0 in case of empty array) to infinity.


> **Note:** A configured value of `100` corresponds to approximately `200` units of actual in-game distance.

Every LOD level in the `MeshConfig` must be associated with a distance range.

---

## `MeshConfig`

Defines conversion behavior for an individual mesh.

| Field           | Type                | Default | Description                                                                                  |
| --------------- | ------------------- | ------- | -------------------------------------------------------------------------------------------- |
| `Name`          | `string`            | —       | Name of the mesh in the FBX. Used to identify the node this configuration applies to.        |
| `MeshFlags`     | `MeshFlags`         | `None`  | Flags controlling how the mesh is converted and represented. Multiple flags can be combined. |
| `TriggerEffect` | `LegacyGameplayId?` | `null`  | Optional gameplay/trigger effect associated with the mesh.                                   |
| `WaypointType`  | `EWaypointType?`    | `null`  | Optional waypoint type assigned to the mesh.                                                 |
| `MovingGroup`   | `string?`           | `null`  | Optional moving group identifier for meshes that belong to a moving object/group.            |
| `Lods`          | `int[]`             | `[]`    | LOD indices pointing to the global MaxLodDistances.                             |
| `GameplayMainDir`| `Vec3?`            | `null`  | Optional main direction vector for trigger and effect purposes.                                 |
| `LightmapSize`  | `float?`              | `null`  | Optional override size for the mesh. Multiple meshes merged together will use the max value of all lightmap sizes (also includes generated lightmap sizes) |
| `Variant`   | `string?`           | `null`  | Optional variant identifier for meshes that belong to a specific variant.            |

### `Lods`

The `Lods` field specifies the global LOD levels for which the mesh has geometry.

The indices do not have to be contiguous.

For example:

```json
{
  "Name": "Building",
  "Lods": [1, 3, 5]
}
```

means that the mesh provides geometry for LODs `1`, `3`, and `5`.

An empty list means that the mesh has no LOD variance.

>**Note:** Constructed Gbx structures only allow max 4 LOD levels per mesh (one of which is the infinity LOD), so additional LODs will lead to the mesh data being duplicated to achieve the requested LOD levels.

---

## `MeshFlags`

`MeshFlags` controls special behavior of individual nodes.

Flags can be combined using their bitwise values.

| Flag              | Value | Description                                                                      |
| ----------------- | ----: | -------------------------------------------------------------------------------- |
| `None`            |   `0` | No special behavior. Considered 'static' node.                                                            |
| `NonCollidable`   |   `1` | Mesh does not participate in collision.                                          |
| `Invisible`       |   `2` | Mesh is not rendered.                                                            |
| `Moving`          |   `4` | Mesh is treated as part of a moving object.                                      |
| `TriggerEffect`   |   `8` | Mesh acts as a trigger for a gameplay effect.                                    |
| `TriggerWaypoint` |  `16` | Mesh acts as a waypoint trigger.                                                 |
| `Socket`          |  `32` | Mesh is ignored and position is treated as a socket for waypoint respawns.                                                     |
| `NoMerge`      |  `64` | Meshes will receive their own group rather than being merged with other similar type geometry. |
| `Skip`            | `128` | Node is skipped during conversion.                                               |

Example:

```json
{
  "Name": "CollisionOnly",
  "MeshFlags": "Invisible"
}
```

The default NadeoImporter groups all meshes into 1 mesh structure producing 1 lightmap.

You can use `NoMerge` to force a mesh to be treated as a separate mesh structure having its own lightmap and is easily identified using Editor++ in the ingame editor.

```json
{
  "Name": "Main_Mesh",
  "MeshFlags": "None"
},
{
  "Name": "CustomGroup",
  "MeshFlags": "NoMerge"
}
```

In the resulting Gbx structure this will produce 2 mesh structures, one for `Main_Mesh` and one for `CustomGroup`.

```json
{
  "Name": "MovingMesh",
  "MeshFlags": "Moving"
},
{
  "Name": "StaticMesh",
  "MeshFlags": ""
},
{
  "Name": "StaticMesh_2",
  "MeshFlags": ""
}
```

Moving nodes will always get their own group / mesh structure unless you specify a `MovingGroup`. This example will produce 2 mesh structures, one for `MovingMesh` and one for the other 2 static meshes.

>**Note:** Only 1 socket is allowed per item. If multiple meshes are marked as `Socket`, the last one found will be used and the others will be ignored.

---

## `LightConfig`

Defines a light generated as part of the GBX item.

| Field                 | Type        | Default | Description                            |
| --------------------- | ----------- | ------- | -------------------------------------- |
| `Name`                | `string`    | —       | Name identifying the node.            |
| `Type`                | `LightType?` | —       | Type of light. (Point=0, Spot=1). *null* will use light type from fbx|                         
| `Color`               | `Color`     | —       | Light color.                           |
| `Intensity`           | `float`     | —       | Light intensity.                       |
| `Distance`            | `float`     | —       | Maximum/functional light distance.     |
| `NightOnly`           | `bool`      | `false` | Restricts the light to nighttime.      |
| `PointEmissionRadius` | `float`     | `0`     | Radius of point-light emission.        |
| `PointEmissionLength` | `float`     | `0`     | Length of point-light emission.        |
| `SpotInnerAngle`      | `float`     | `40`    | Inner cone angle for spot lights.      |
| `SpotOuterAngle`      | `float`     | `60`    | Outer cone angle for spot lights.      |
| `SpotEmissionRadius`   | `float`     | `0`     | Radius of the spot emission area. |
| `SpotEmissionLength`   | `float`     | `0`     | Length of the spot emission area. |
| `SpotLightCount`      | `int`       | `1`     | Spot only: number of spots side by side inside the cone (`GxLightSpot.SubLightCountX`), spread by `SpotEmissionRadius`. |
| `Animation`           | `LightAnimationConfig?` | `null` | Brightness/colour animation from an image strip, see below. |
| `Advanced`            | `AdvancedLightConfig?` | `null` | Advanced light parameters, see below. |
| `Variant`   | `string?`           | `null`  | Optional variant identifier for lights that belong to a specific variant.            |


Fields specific to point or spot lights only have an effect when the corresponding `Type` is used.

A light with `Advanced`, `Animation` or `SpotLightCount > 1` is written as a full game light (`CPlugLight`); a plain
light is written as a light user model, which the game expands on load. Tested in game: `SpotLightCount` 2–4 gives
that many spots in a line (`SpotEmissionRadius` 0 = all on top of each other, too large = cut off by the cone).

---

## `LightAnimationConfig`

Animates a light with an image (`CPlugLight.ImageAnim`): the game multiplies the light (`Color` × `Intensity`) with
the image, read left → right over time, then repeats. Gray = brightness factor, colour = tint.

| Field       | Type     | Default    | Description |
| ----------- | -------- | ---------- | ----------- |
| `Image`     | `string` | `""`       | Asset id (`Assets`) of an `ImgFile` asset: a `.tga` or `.png` file. |
| `Timer`     | `string` | `RaceTime` | Game timer that drives the animation (`AnimTimerName`). |
| `PeriodMin` | `float`  | `1`        | Seconds per loop (> 0). |
| `PeriodMax` | `float`  | `1`        | Each placed copy picks a random period between `PeriodMin` and `PeriodMax` (values below `PeriodMin` count as `PeriodMin`). |

Image rules (tested in game, the converter fails with `InvalidLightAnimation` when they are broken):
- **Width a power of two** (other widths stay static). Height doesn't matter; only the **bottom row** is read (TGA and PNG).
- **No alpha channel**: RGBA images never animate. Use 24-bit RGB or 8-bit gray.
- **Speed**: one period covers 512 px of an RGB image, but 2048 px of a gray image (the game seems to count 2048 bytes
  per period, gray = 1 byte, colour = 4 bytes per pixel). Write 512 px wide RGB strips so a loop takes exactly
  `PeriodMin` seconds.
- DDS doesn't work (uncompressed: static, DXT1: random colour flicker).
- The item refers to the image as an external file, saved relative to the item (e.g. `Anims\Blink.tga`), so it must
  lie below `Items\`. EmbedItems copies it into maps.

Timers (tested in play mode):
| Timer | Behaviour |
| ----- | --------- |
| `RaceTime` | Holds during the start countdown, restarts on respawn. |
| `GameTime` | Keeps running, also in the map editor. |
| `TurboRoulette` | Resets on respawn. |
| others / unknown / empty | Behave like `GameTime`. |

Spot light animations only play in test mode, not in the map editor. Lights don't follow moving groups (they're
always placed in the static part of the item).

Import (`GbxFbxConverter`): an animation image referenced by a light becomes an `ImgFile` asset and the light gets
`Animation` back; an image embedded in the item is skipped with a warning. `SpotLightCount` is read back as well.

```json
"Assets": [ { "Id": "Blink", "Path": "C:\\Users\\Me\\Documents\\Trackmania\\Items\\Lamps\\Anims\\Blink.tga", "Type": "ImgFile" } ],
"Lights": [ { "Name": "Lamp", "Type": "POINT", "Color": "ffffff", "Intensity": 4, "Distance": 12,
              "Animation": { "Image": "Blink", "Timer": "GameTime", "PeriodMin": 2, "PeriodMax": 2 } } ]
```

---

## `AdvancedLightConfig`

Defines advanced light parameters for a GBX item. These properties are not easily edited with editor++.
Some fields may have unknown effects and are not fully documented. In the future there may be more advanced light parameters added to the configuration.

| Field                          | Type    | Default | Description                                                                 |
| ------------------------------ | ------- | ------- | --------------------------------------------------------------------------- |
| `LightingEnabled`              | `bool`  | `true`  | Enables or disables lighting.                                               |
| `SpecularEnabled`              | `bool`  | `true` | Enables or disables specular highlights.                                   |
| `CastShadows`                  | `bool`  | `true`  | Enables or disables shadow casting.                                         |
| `Inverted`                     | `bool`  | `false` | Inverts the light direction.                                               |
| `AttenuationTension`           | `float` | `0.3`   | Controls the tension of light attenuation. Effectively controlling light falloff curve.                                  |
| `AttenuationDerivativeAtZero`  | `float` | `-1.5`  | Derivative of the attenuation function at zero distance. Effectively controlling light falloff curve.                |
| `AttenuationHdrRadiusCoefficient` | `float` | `0.015625` | Coefficient for HDR radius attenuation.                                     |

---

## `MovingGroupConfig`

Defines the moving parameters for a specific moving group.

| Field                  | Type                   | Default | Description                                                                                                      |
| ---------------------- | ---------------------- | ------- | ---------------------------------------------------------------------------------------------------------------- |
| `MovingGroupId`        | `string`               | —       | Identifier of the moving group.                                                                                  |
| `ParentMovingGroupId`  | `string?`               | `null` | Optional parent moving-group identifier. This group will attach its movement to the parent group if specified, but doesn't offer any collisions.|
| `RotationAnchorNode`   | `string?`              | `null`  | Rotation anchor for that group. All nodes within this moving group will rotate around this node.                                                                |
| `KinematicMovement`    | `KinematicMovement`    | —       | Defines the translation, rotation, and optional texture animation of the moving group.                           |
| `KinematicModel`       | `KinematicModelConfig` | —       | Defines general runtime parameters of the kinematic model, such as periodic scaling, phase, and shadow behavior. |

---


## `KinematicMovement`

Defines the physical movement of a moving group.

### Translation

| Field              | Type            | Default | Description                                                                                   |
| ------------------ | --------------- | ------- | --------------------------------------------------------------------------------------------- |
| `TransAxis`        | `EAxis`         | —       | Axis along which the group translates.                                                        |
| `TransMin`         | `float`         | `0`     | Minimum translation position.                                                                 |
| `TransMax`         | `float`         | `0`     | Maximum translation position.                                                                 |
| `TranslationAnims` | `SubAnimFunc[]` | `[]`    | Animation segments used to control the translation between the minimum and maximum positions. |

### Rotation

| Field           | Type            | Default | Description                                                                             |
| --------------- | --------------- | ------- | --------------------------------------------------------------------------------------- |
| `RotAxis`       | `EAxis`         | —       | Axis around which the group rotates.                                                    |
| `AngleMinDeg`   | `float`         | `0`     | Minimum rotation angle in degrees.                                                      |
| `AngleMaxDeg`   | `float`         | `0`     | Maximum rotation angle in degrees.                                                      |
| `RotationAnims` | `SubAnimFunc[]` | `[]`    | Animation segments used to control the rotation between the minimum and maximum angles. |

### Texture

| Field           | Type                   | Default | Description                                                                                                          |
| --------------- | ---------------------- | ------- | -------------------------------------------------------------------------------------------------------------------- |
| `MovingTexture` | `MovingTextureConfig?` | `null`  | Optional animated texture configuration. When present, the moving group can display different subtextures over time. |

---

## `SubAnimFunc`

Defines one segment of a translation or rotation animation.

| Field      | Type       | Default | Description                                                           |
| ---------- | ---------- | ------- | --------------------------------------------------------------------- |
| `Ease`     | `AnimEase` | —       | Easing function controlling the progression of the animation segment. |
| `Reverse`  | `bool`     | `false` | Reverses the direction of the animation segment.                      |
| `Duration` | `uint`     | `0`     | Duration of the animation segment in milliseconds.                    |

---

## `MovingTextureConfig`

Defines an animated texture using a texture atlas/subtexture layout.

| Field                   | Type            | Default | Description                                                    |
| ----------------------- | --------------- | ------- | -------------------------------------------------------------- |
| `SubTextures`          | `int`           | `0`     | Total number of subtextures in the texture atlas.              |
| `SubTexturesPerLine`   | `int`           | `0`     | Number of subtextures per horizontal row.                      |
| `SubTexturesPerColumn` | `int`           | `0`     | Number of subtextures per vertical column.                     |
| `TopToBottom`           | `bool`          | `false` | Determines whether subtextures are indexed from top to bottom. |
| `TextureAnims`          | `TextureAnim[]` | `[]`    | Sequence of texture frames displayed during the animation. ! Max. 12 anims possible !     |

For example, an atlas with 8 subtextures arranged as 4 × 2 can be represented as:

+----+----+----+----+
|  0 |  1 |  2 |  3 |
+----+----+----+----+
|  4 |  5 |  6 |  7 |
+----+----+----+----+

### TextureAnim

| Field       | Type   | Default | Description                                                          |
| ----------- | ------ | ------- | -------------------------------------------------------------------- |
| `Duration`  | `uint` | `0`     | Duration for which this texture frame is displayed, in milliseconds. |
| `TextureID` | `int`  | `0`     | ID of the texture/subtexture to display.                             |

---

## `KinematicModelConfig`

Defines general parameters of the kinematic model.

| Field              | Type    | Default | Description                                                                                                |
| ------------------ | ------- | ------- | ---------------------------------------------------------------------------------------------------------- |
| `CastStaticShadow` | `bool`  | `false` | Determines whether the moving object casts a static shadow.                                                |
| `IsKinematic`      | `bool`  | `true`  | Determines whether the object is treated as kinematic rather than being dynamically controlled by physics. |
| `PeriodicSc`       | `float` | `1`     | Period scaling value for the kinematic animation.                                                          |
| `PeriodicScMax`    | `float` | `-1`    | Maximum period scaling value. `-1` indicates that no maximum is configured.                                |
| `Phase01`          | `float` | `-1`    | Normalized animation phase. `-1` indicates that no phase is configured.                                    |
| `Phase01Max`       | `float` | `-1`    | Maximum normalized animation phase. `-1` indicates that no maximum is configured.                          |
| `TextureId`        | `int`   | `0`     | Texture ID associated with the kinematic model.                                                            |

---

## `InstanceConfig`
Defines configuration for a collection instance used on an empty node.

| Field              | Type    | Default | Description                                                                                                |
| ------------------ | ------- | ------- | ---------------------------------------------------------------------------------------------------------- |
| `Name` | `string`  | - | Name of the empty node that defines the collection instance.                                                |
| `Collection` | `string`  | - | Name of the collection instance configuration.                                                |
| `MovingGroup`   | `string?`           | `null`  | Moving group this instance belongs to.            |
| `Lods`   | `int[]`           | `[]`  | Lod levels for this instance.            |
| `Variant`   | `string?`           | `null`  | Optional variant identifier for instances that belong to a specific variant.            |


---

## `InstanceCollectionConfig`

Defines configuration for a collection instance used on an empty node.

| Field              | Type    | Default | Description                                                                                                |
| ------------------ | ------- | ------- | ---------------------------------------------------------------------------------------------------------- |
| `Name`             | `string`| -       | Name of the master collection.                                                |
| `Meshes`           | `string[]`  | -   | Names of the meshes in the master collection.                                                |
| `Lights`           | `string[]`  | -   | Names of the lights in the master collection.                                                |
| `Instances`           | `string[]`  | -   | Names of the empties in the master collection that define further collection instances.                                                |

---

## Optional Configuration Sections

The following sections are optional and are omitted from serialized JSON when they are not configured:

* `Waypoint`
* `PlacementParams`
* `LodParameters`

This allows a minimal configuration to contain only the information required for the specific item.

## Minimal Example

```json
{
  "Type": "StaticObject",
  "Collection": "Stadium",
  "AuthorName": "Author",
  "Name": "Example Item",
  "Scale": 1.0,
  "MaterialConfiguration": [
    {
      "Name": "TM_DecoTechnics_asset",
      "Link": "DecoTechnics"
    }
  ],
  "MeshConfiguration": [
    {
      "Name": "MainMesh",
      "MeshFlags": "None"
    }
  ],
  "Lights": []
}
```

## Configuration and FBX

The configuration references objects contained in the FBX by name. Therefore, changes to mesh or material names in Blender can require corresponding changes to `item.info.json`.

The FBX and configuration should be treated as a single input asset:

```text
<item>.fbx
<item>.info.json
```

Both files must remain consistent with each other for conversion to succeed.
