namespace TM_GenericMapping.Messaging;

public static class ErrorCodes
{
    public const string MissingErrorCode = "ErrorCodes.MissingErrorCode";

    public static class MeshExtractor
    {
        public const string UnsupportedMesh = "MeshExtractor.UnsupportedMesh";
        public const string MissingMesh = "MeshExtractor.MissingMesh";
        public const string MissingTriggerShape = "MeshExtractor.MissingTriggerShape";
        public const string MissingDynaModel = "MeshExtractor.MissingDynaModel";
        public const string UnsupportedPrefabEntity = "MeshExtractor.UnsupportedPrefabEntity";
    }
    public static class MeshBuilder
    {
        public const string MissingTrigger = "MeshBuilder.MissingTrigger";
        public const string MissingDynaShape = "MeshBuilder.MissingDynaShape";
        public const string MissingStaticShape = "MeshBuilder.MissingStaticShape";
        public const string UnsupportedType = "MeshBuilder.UnsupportedType";
    }
    public static class MovingItemCreator
    {

        public const string MeshExtractionFailed = "MovingItemCreator.MeshExtractionFailed";
        public const string MeshBuildingFailed = "MovingItemCreator.MeshBuildingFailed";
    }
    public static class EmbeddedItemExtractor
    {
        public const string MissingEmbeddedData = "EmbeddedItemExtractor.MissingEmbeddedZipData";
        //public const string ItemParsingFailed = "EmbeddedItemExtractor.ItemParsingFailed";
    }

    public static class BlockToMediaObjectConverter
    {
        public const string MissingTriangleBlocks = "BlockToMediaObjectConverter.MissingTriangleBlocks";
        public const string MissingKeys = "BlockToMediaObjectConverter.MissingKeys";
        public const string UnsupportedBlockType = "BlockToMediaObjectConverter.UnsupportedBlockType";

    }
    public static class TriangleProjector
    {
        public const string InvalidCameraType = "TriangleProjector.InvalidCameraType";
        public const string MissingTriangleBlock = "TriangleProjector.MissingTriangleBlock";
    }
    public static class ItemEffectVariantCreator
    {
        public const string MissingTriggerSpecial = "ItemEffectVariantCreator.MissingTriggerSpecial";
    }

    public static class FbxGbxConverter
    {
        public const string FbxParsingError = "FbxGbxConverter.FbxParsingError";
        public const string InvalidItemOutputPath = "FbxGbxConverter.InvalidItemOutputPath";
        public const string MissingMaterialConfig = "FbxGbxConverter.MissingMaterialConfig";
        public const string MissingMeshConfig = "FbxGbxConverter.MissingMeshConfig";
        public const string MissingLightConfig = "FbxGbxConverter.MissingLightConfig";
        public const string MultipleSocketsNotSupported = "FbxGbxConverter.MultipleSocketsNotSupported";
        public const string MissingStaticMeshGroup = "FbxGbxConverter.MissingStaticMeshGroup";
        public const string MissingLodDistanceConfig = "FbxGbxConverter.MissingLodDistanceConfig";
        public const string MissingInstanceCollection = "FbxGbxConverter.MissingInstanceCollection";
        public const string MissingVegetTreeConfig = "FbxGbxConverter.MissingVegetTreeConfig";
        public const string MissingVegetTextureSet = "FbxGbxConverter.MissingVegetTextureSet";
        public const string MissingAsset = "FbxGbxConverter.MissingAsset";
        public const string InvalidVegetTreeConfig = "FbxGbxConverter.InvalidVegetTreeConfig";
        public const string InvalidParticleFx = "FbxGbxConverter.InvalidParticleFx";
        public const string InvalidLightAnimation = "FbxGbxConverter.InvalidLightAnimation";
        public const string MissingParticleFxConfig = "FbxGbxConverter.MissingParticleFxConfig";
        public const string ParticleFxInMovingGroup = "FbxGbxConverter.ParticleFxInMovingGroup";
        public const string SharedPartNested = "FbxGbxConverter.SharedPartNested";
        public const string SharedPartScaled = "FbxGbxConverter.SharedPartScaled";
        public const string SharedPartUnsupportedContent = "FbxGbxConverter.SharedPartUnsupportedContent";
        public const string SharedPartFile = "FbxGbxConverter.SharedPartFile";

    }
    public static class VariantItemBuilder
    {
        public const string MissingVariantInputs = "VariantItemBuilder.MissingVariantInputs";
    }
    public static class NormalizedItemValidator
    {
        public const string ValidationError = "NormalizedItemValidator.ValidationError";
    }

    public static class ItemParser
    {
        public const string UnsupportedMesh = "MeshCompiler.UnsupportedMesh";
        public const string MissingDynamicConstraintTarget = "MeshCompiler.MissingDynamicConstraintTarget";
        public const string MissingDynamicConstraintParent = "MeshCompiler.MissingDynamicConstraintParent";
        public const string MissingMesh = "MeshCompiler.MissingMesh";
        public const string UnsupportedSurfaceType = "MeshCompiler.UnsupportedSurfaceType";
        public const string MissingTriggerShape = "MeshCompiler.MissingTriggerShape";
        public const string UnsupportedVariantType = "MeshCompiler.UnsupportedVariantType";
    }
    public static class ItemCompiler
    {
        public const string MissingDynaCollisionShape = "ItemCompiler.MissingDynaCollisionShape";
        public const string UnsupportedSurfaceType = "ItemCompiler.UnsupportedSurfaceType";
        public const string MissingVisibleMesh = "ItemCompiler.MissingVisibleMesh";
        public const string MissingFxSystem = "ItemCompiler.MissingFxSystem";
        public const string SharedPartFile = "ItemCompiler.SharedPartFile";
        public const string SharedPartNotSupported = "ItemCompiler.SharedPartNotSupported";
    }
    public static class ItemAttachmentCreator
    {
        public const string UnsupportedEntityModel = "ItemAttachmentCreator.UnsupportedEntityModel";
        public const string InvalidAttachmentLocations = "ItemAttachmentCreator.InvalidAttachmentLocations";
    }
}

