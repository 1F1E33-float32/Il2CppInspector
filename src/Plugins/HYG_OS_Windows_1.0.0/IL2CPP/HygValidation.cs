using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Next.Metadata;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ValidateOsMetadata()
    {
        var types = Binary.TypeReferences;
        foreach (var image in Metadata.Images)
            ValidateOptional("image entry point", image.EntryPointIndex, Metadata.Methods.Length);
        foreach (var container in Metadata.GenericContainers)
            if (container.IsMethod is not (0 or 1))
                throw new InvalidDataException("HYG OS generic container has an invalid owner kind.");
        foreach (var parameter in Metadata.GenericParameters)
            ValidateRange("generic parameter ordinal", parameter.Num, 1, Metadata.GenericContainers[parameter.OwnerIndex].TypeArgc);
        foreach (var type in types)
        {
            switch (type.Type)
            {
                case Il2CppTypeEnum.IL2CPP_TYPE_CLASS:
                case Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE:
                    ValidateRange("native type definition", type.Data.KlassIndex, 1, Metadata.Types.Length);
                    break;
                case Il2CppTypeEnum.IL2CPP_TYPE_VAR:
                case Il2CppTypeEnum.IL2CPP_TYPE_MVAR:
                    ValidateRange("native generic parameter", type.Data.GenericParameterIndex, 1, Metadata.GenericParameters.Length);
                    break;
                case Il2CppTypeEnum.IL2CPP_TYPE_PTR:
                case Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY:
                    if (!Binary.TypeReferenceIndicesByAddress.ContainsKey(type.Data.Value))
                        throw new InvalidDataException("HYG OS native element type is outside the type reference table.");
                    break;
                case Il2CppTypeEnum.IL2CPP_TYPE_ARRAY:
                    if (!Binary.TypeReferenceIndicesByAddress.ContainsKey(Image.ReadMappedUInt64(type.Data.Value)))
                        throw new InvalidDataException("HYG OS array element type is outside the type reference table.");
                    break;
            }
        }
        foreach (var field in Metadata.FieldRefs)
        {
            ValidateRange("field reference type", field.TypeIndex, 1, types.Length);
            ValidateRange("field reference index", field.FieldIndex, 1, Metadata.Fields.Length);
        }
        foreach (var value in Metadata.FieldDefaultValues)
        {
            ValidateRange("field default owner", value.FieldIndex, 1, Metadata.Fields.Length);
            ValidateRange("field default type", value.TypeIndex, 1, types.Length);
        }
        foreach (var value in Metadata.ParameterDefaultValues)
        {
            ValidateRange("parameter default owner", value.ParameterIndex, 1, Metadata.Params.Length);
            ValidateRange("parameter default type", value.TypeIndex, 1, types.Length);
        }
        foreach (var value in Metadata.VTableMethodIndices)
        {
            var usage = Il2CppMetadataUsage.FromValue(Metadata.Version, value);
            if (usage.Type == Il2CppMetadataUsageType.MethodDef)
                ValidateRange("vtable method definition", checked((int)usage.Index), 1, Metadata.Methods.Length);
            else if (usage.Type == Il2CppMetadataUsageType.MethodRef)
                ValidateRange("vtable method reference", checked((int)usage.Index), 1, Binary.MethodSpecs.Length);
            else if (usage.Type != 0)
                throw new InvalidDataException("HYG OS vtable has an unsupported metadata usage kind.");
        }
        foreach (var usage in Usages)
        {
            var count = usage.Type switch
            {
                MetadataUsageType.TypeInfo or MetadataUsageType.Type => types.Length,
                MetadataUsageType.MethodDef => Metadata.Methods.Length,
                MetadataUsageType.FieldInfo or MetadataUsageType.FieldRva => Metadata.FieldRefs.Length,
                MetadataUsageType.StringLiteral => Metadata.StringLiterals.Length,
                MetadataUsageType.MethodRef => Binary.MethodSpecs.Length,
                _ => throw new InvalidDataException("HYG OS runtime cache has an unsupported metadata usage kind."),
            };
            ValidateRange("runtime cache reference", usage.SourceIndex, 1, count);
        }
    }

    private static void ValidateOptional(string name, int index, int total)
    {
        if (index != -1)
            ValidateRange(name, index, 1, total);
    }

    private static void ValidateRange(string name, int start, int count, int total)
    {
        if (count < 0 || (count != 0 && (start < 0 || start > total - count)))
            throw new InvalidDataException($"HYG OS {name} range ({start}, {count}) exceeds its table of {total} records.");
    }
}
