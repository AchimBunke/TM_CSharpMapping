using GBX.NET.Engines.GameData;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;

namespace TM_GenericMapping.Items;

public record ItemVariantInput(CGameItemModel ItemModel, List<KeyValuePair<string, string>> Tags, bool HiddenInManualCycle);

public class VariantItemBuilder
{
    public ToolResult<CGameItemModel> CreateVariantItem(ReadOnlySpan<ItemVariantInput> variantInputs)
    {
        if(variantInputs.Length == 0)
            return ToolResult.Fail(nameof(VariantItemBuilder), ErrorCodes.VariantItemBuilder.MissingVariantInputs);

        var meshParser = new ItemParser();
        var firstVariantItem = variantInputs[0];

        var firstExtractionResult = meshParser.Parse(firstVariantItem.ItemModel);
        if(firstExtractionResult.IsFailure)
            return ToolResult.Fail(firstExtractionResult);
        var normalizedItem = firstExtractionResult.Value;

        var firstModel = normalizedItem.Model;

        var normVariantItem = new NormalizedItem
        {
            PlacementParam = normalizedItem.PlacementParam,
            Description = normalizedItem.Description,
            Name = normalizedItem.Name,
            Author = normalizedItem.Author,
            Icon = normalizedItem.Icon,
            IconWebP = normalizedItem.IconWebP,
            WaypointType = normalizedItem.WaypointType,
            ItemFlags = normalizedItem.ItemFlags,
        };
       
        normVariantItem.Model = new NormalizedModel
        {
            Type = ModelType.Variant_List,
            Variants = [],
        };
        normVariantItem.ModelPool.Add(0, normVariantItem.Model);


        var mergedRootKeys = new Dictionary<CGameItemModel, int>(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < variantInputs.Length; i++)
        {
            if (mergedRootKeys.TryGetValue(variantInputs[i].ItemModel, out int sharedRootKey))
            {
                var sharedVariant = CreateVariantModel(normalizedItem, variantInputs[i]);
                sharedVariant.ModelKey = sharedRootKey;
                normVariantItem.Model.Variants.Add(sharedVariant);
                continue;
            }

            int meshCount = normVariantItem.MeshPool.Count;
            int modelCount = normVariantItem.ModelPool.Count;
            int shapeCount = normVariantItem.ShapePool.Count;
            int lightCount = normVariantItem.LightPool.Count;

            NormalizedItem normItem;
            if (i == 0)
                normItem = normalizedItem;
            else
            {
                var extractionResult = meshParser.Parse(variantInputs[i].ItemModel);
                if (extractionResult.IsFailure)
                    return ToolResult.Fail(extractionResult);
                normItem = extractionResult.Value;
            }

            Dictionary<int, int> meshKeyMapping = [];
            Dictionary<int, int> shapeKeyMapping = [];
            Dictionary<int, int> lightKeyMapping = [];
            Dictionary<int, int> modelKeyMapping = [];


            foreach (var kv in normItem.MeshPool)
            {
                var targetKey = normVariantItem.MeshPool.Count;
                meshKeyMapping.Add(kv.Key, targetKey);
                normVariantItem.MeshPool.Add(targetKey, kv.Value);
            }
            foreach (var kv in normItem.ShapePool)
            {
                var targetKey = normVariantItem.ShapePool.Count;
                shapeKeyMapping.Add(kv.Key, targetKey);
                normVariantItem.ShapePool.Add(targetKey, kv.Value);
            }
            foreach (var kv in normItem.LightPool)
            {
                var targetKey = normVariantItem.LightPool.Count;
                lightKeyMapping.Add(kv.Key, targetKey);
                normVariantItem.LightPool.Add(targetKey, kv.Value);
            }

            foreach (var kv in normItem.ModelPool)
            {
                var targetKey = normVariantItem.ModelPool.Count;
                modelKeyMapping.Add(kv.Key, targetKey);
                normVariantItem.ModelPool.Add(targetKey, kv.Value);

                foreach (var meshRef in kv.Value.Meshes)
                    meshRef.MeshKey = meshKeyMapping[meshRef.MeshKey];
                foreach (var shapeRef in kv.Value.Shapes)
                    shapeRef.ShapeKey = shapeKeyMapping[shapeRef.ShapeKey];
                foreach (var lightRef in kv.Value.Lights)
                    lightRef.LightKey = lightKeyMapping[lightRef.LightKey];
              
            }
           
            foreach (var kv in normItem.ModelPool) // second round every mdoel added
            {
                foreach (var childRef in kv.Value.Children)
                    childRef.ModelKey = modelKeyMapping[childRef.ModelKey];
            }

            var rootEntry = normItem.ModelPool.FirstOrDefault(kv => ReferenceEquals(kv.Value, normItem.Model));
            if (rootEntry.Value is null)
                return ToolResult.Fail(nameof(VariantItemBuilder), ErrorCodes.VariantItemBuilder.MissingVariantInputs);
            int rootModelKey = modelKeyMapping[rootEntry.Key];
            mergedRootKeys[variantInputs[i].ItemModel] = rootModelKey;

            var variantModel = CreateVariantModel(normItem, variantInputs[i]);
            variantModel.ModelKey = rootModelKey;
            normVariantItem.Model.Variants.Add(variantModel);

        }

        var meshBuilder = new ItemCompiler();
        var settings = BuildSettings.DefaultFromItem(normVariantItem);
        var compileOptions = new CompileOptions()
        {
            Target = ItemModel.Prefab,
            Optimization = ItemCompilerOptimization.None
        };
        var buildResult = meshBuilder.Compile(normVariantItem, settings, compileOptions);
        if(buildResult.IsFailure)
            return ToolResult.Fail(buildResult);

        return ToolResult.Success(buildResult.Value, nameof(VariantItemBuilder));

    }



    NormalizedVariant CreateVariantModel(NormalizedItem normalizedItem, ItemVariantInput input)
    {
        var group = new NormalizedVariant();
        group.Tags = input.Tags;
        group.HiddenInManualCycle = input.HiddenInManualCycle;
        return group;
    }
}
