using System.Runtime.InteropServices;
using Il2CppInspector.Next.BinaryMetadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadBinary()
    {
        // GlobalMetadata::Initialize 0x180DDC5F0 and MetadataCache::Initialize 0x180DB1280.
        var pointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x2ED3800, 259373);
        Binary.Metadata = Metadata;
        Image.Version = Metadata.Version;
        Binary.TypeReferenceIndicesByAddress = pointers.Select(static (p, i) => (p, i)).ToDictionary(static p => p.p, static p => p.i);
        var instancePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x12D0650, 55709);
        GenericInstances = instancePointers.Select(static (p, i) => (p, i)).ToDictionary(static p => p.p, static p => p.i);
        Binary.GenericInstances =
        [
            .. instancePointers.Select(p => new Il2CppGenericInst { TypeArgc = Image.ReadMappedUInt32(p), TypeArgv = Image.ReadMappedUInt64(p + 8) }),
        ];
        foreach (var instance in Binary.GenericInstances)
        {
            if (instance.TypeArgc is 0 or > 64)
                throw new InvalidDataException("HYG OS generic instance has an invalid argument count.");
            foreach (var argument in Image.ReadMappedUWordArray(instance.TypeArgv, checked((int)instance.TypeArgc)))
                if (!Binary.TypeReferenceIndicesByAddress.ContainsKey(argument))
                    throw new InvalidDataException("HYG OS generic argument is outside the type reference table.");
        }
        GenericClasses = Image.ReadMappedUWordArray(Image.ImageBase + 0x10EAED0, 137141);
        var classIndices = new Dictionary<ulong, int>();
        for (var i = 0; i < GenericClasses.Length; i++)
            classIndices.TryAdd(GenericClasses[i], i);
        var types = new Il2CppType[pointers.Length];
        for (var i = 0; i < types.Length; i++)
        {
            var data = Image.ReadMappedBytes(pointers[i], 16);
            var bits = U32(data, 8);
            var value = U64(data, 0);
            if ((bits & 0x5F000000) != 0 || (data[12] & ~1) != 0 || (byte)(bits >> 16) is < 1 or > 0x1F)
                throw new InvalidDataException($"HYG OS type reference {i} contains unsupported flags or kind.");
            if ((Il2CppTypeEnum)(byte)(bits >> 16) == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
            {
                if (!classIndices.TryGetValue(value, out var index))
                    throw new InvalidDataException($"HYG OS generic type reference {i} is outside the generic class table.");
                value = (ulong)index;
            }
            types[i] = new()
            {
                Data = new() { Value = value },
                Value = bits,
            };
        }
        Binary.TypeReferences = ImmutableCollectionsMarshal.AsImmutableArray(types);
        // GetGenericMethodFromIndex 0x180021010: class instance, method definition, method instance.
        var specs = Image.ReadMappedBytes(Image.ImageBase + 0x133D340, 655417 * 12);
        Binary.MethodSpecs = Records(specs, 0, 655417, 12, static (d, _) =>
            new Il2CppMethodSpec
            {
                ClassIndexIndex = unchecked(I32(d, 0) - 1031064102),
                MethodDefinitionIndex = unchecked(I32(d, 4) - 1400693328),
                MethodIndexIndex = unchecked(I32(d, 8) - 449347380),
            }
        );
        // 0x180DDC5F0 registers constructed type references with their layout descriptors.
        for (var i = 0; i < 90711; i++)
        {
            var index = I32(Data, 61210044 + i * 4);
            if ((uint)index >= types.Length)
                throw new InvalidDataException("HYG OS shared layout type index is outside the type table.");
            var group = I32(Data, 1069684 + i * 4);
            if ((uint)group >= 22758)
                throw new InvalidDataException("HYG OS shared layout group is outside the descriptor table.");
            if (types[index].Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                GenericLayoutGroups.TryAdd(checked((int)types[index].Data.Value), group);
        }
        ReadUsages();
        ValidateMetadata(pointers);
        ValidateOsMetadata();
        var offsets = new uint[Metadata.Fields.Length];
        var sizes = new Il2CppTypeDefinitionSizes[Metadata.Types.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            var group = DefinitionLayoutGroup(i);
            sizes[i] = LayoutSizes(group);
            var type = Metadata.Types[i];
            for (var f = 0; f < type.FieldCount; f++)
                offsets[type.FieldIndex + f] = LayoutFieldOffset(group, f);
        }
        Binary.TypeDefinitionSizes = ImmutableCollectionsMarshal.AsImmutableArray(sizes);
        Binary.FieldOffsets = ImmutableCollectionsMarshal.AsImmutableArray(offsets);
        Binary.CodeRegistration = new();
        Binary.MetadataRegistration = new() { TypesCount = types.Length, MethodSpecsCount = Binary.MethodSpecs.Length };
        Binary.Modules = [];
        Binary.CustomAttributeGenerators = [];
        // Method construction 0x180007A80 and generic method inflation 0x180E561D0.
        Binary.MethodInvokePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x277F470, 0x1B7F1);
        var methods = Image.ReadMappedUWordArray(Image.ImageBase + 0x285B400, Metadata.Methods.Length);
        var invokers = Records(Data, 8, Metadata.Methods.Length, 2, static (d, _) => Index16(U16(d, 0)));
        if (invokers.Any(i => i >= Binary.MethodInvokePointers.Length))
            throw new InvalidDataException("HYG OS method invoker is outside the registered table.");
        var module = new Il2CppCodeGenModule { MethodPointerCount = (uint)methods.Length };
        Binary.ModuleMethodPointers.Add(module, methods);
        Binary.MethodInvokerIndices.Add(module, invokers);
        foreach (var image in Metadata.Images)
            Binary.Modules.Add(Metadata.Strings[image.NameIndex], module);
        // InitializeGenericMethodTable 0x180E82B20: specification +0, adjustor +4, invoker +8, method +12.
        var table = Image.ReadMappedBytes(Image.ImageBase + 0x1EFDC90, 557438 * 16);
        for (var i = 0; i < table.Length; i += 16)
        {
            var spec = I32(table, i);
            var pointer = U32(table, i + 12) ^ 0x587DA892u;
            var invoker = unchecked(I32(table, i + 8) - 847786778);
            if ((uint)spec >= Binary.MethodSpecs.Length || pointer > 0x880D2 || (uint)invoker >= Binary.MethodInvokePointers.Length)
                throw new InvalidDataException($"HYG OS generic method table record {i / 16} is outside its registered tables.");
            Binary.GenericMethodPointers.TryAdd(Binary.MethodSpecs[spec], Image.ReadMappedUInt64(Image.ImageBase + 0x1ABD5F0 + pointer * 8UL));
            Binary.GenericMethodInvokerIndices.TryAdd(Binary.MethodSpecs[spec], invoker);
        }
    }

    internal override int DefinitionLayoutGroup(int definition) => I32(Data, checked(2191328 + definition * 4));

    public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
    {
        // Class::FromTypeDefinition 0x18000B450: static u16+0, thread u8+2, instance u16+4.
        if ((uint)group >= 22758)
            throw new InvalidDataException($"HYG OS layout group {group} is outside its descriptor table.");
        var offset = 39926588 + group * 12;
        var native = Image.ReadMappedUInt16(Image.ImageBase + 0x2C6E4C0 + (ulong)group * 2);
        return new()
        {
            InstanceSize = U16(Data, offset + 4),
            StaticFieldsSize = U16(Data, offset),
            ThreadStaticFieldsSize = Data[offset + 2],
            NativeSize = native == ushort.MaxValue ? -1 : native,
        };
    }

    internal override int LayoutAlignment(int group)
    {
        var value = Data[checked(39926588 + group * 12 + 6)];
        return value is 1 or 2 or 4 or 8 or 16
            ? value
            : throw new InvalidDataException($"HYG OS layout group {group} has invalid alignment {value}.");
    }

    private protected override uint RawFieldOffset(int group, int local)
    {
        var index = checked(I32(Data, checked(39926596 + group * 12)) + local);
        if ((uint)index >= 147448)
            throw new InvalidDataException($"HYG OS layout group {group} field {local} is outside the field offset table.");
        return U32(Data, 4868008 + index * 4);
    }
}
