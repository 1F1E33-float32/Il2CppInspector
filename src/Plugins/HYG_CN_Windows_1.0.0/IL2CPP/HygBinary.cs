using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadBinary(ulong[] instancePointers)
    {
        Binary.Metadata = Metadata;
        Image.Version = MetadataVersions.V290;
        // Initialize 0x180E0ED90: stock pointer arrays, with no registration objects remaining.
        var pointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x2ED3800, 259373);
        Binary.TypeReferenceIndicesByAddress = pointers.Select(static (p, i) => (p, i)).ToDictionary(static p => p.p, static p => p.i);
        Binary.GenericInstances =
        [
            .. instancePointers.Select(p => new Il2CppGenericInst { TypeArgc = Image.ReadMappedUInt32(p), TypeArgv = Image.ReadMappedUInt64(p + 8) }),
        ];
        var classIndices = new Dictionary<ulong, int>();
        for (var i = 0; i < GenericClasses.Length; i++)
            classIndices.TryAdd(GenericClasses[i], i);
        var types = new Il2CppType[pointers.Length];
        for (var i = 0; i < types.Length; i++)
        {
            var d = Image.ReadMappedBytes(pointers[i], 16);
            var value = U32(d, 8);
            if ((value & 0x5F000000) != 0 || (d[12] & ~1) != 0)
                throw new InvalidDataException($"HYG type reference {i} contains unverified modifier flags.");
            var data = U64(d, 0);
            if ((Il2CppTypeEnum)(byte)(value >> 16) == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                data = (ulong)classIndices[data];
            types[i] = new()
            {
                Data = new() { Value = data },
                Value = value,
            };
        }
        Binary.TypeReferences = ImmutableCollectionsMarshal.AsImmutableArray(types);
        // GetGenericMethodFromIndex 0x1800200C0: class instance, method definition, method instance.
        var specs = Image.ReadMappedBytes(Image.ImageBase + 0x133D340, 655417 * 12);
        Binary.MethodSpecs = Records(
            specs,
            0,
            655417,
            12,
            static (d, _) =>
                new Il2CppMethodSpec
                {
                    ClassIndexIndex = unchecked(I32(d, 0) - 0x55310CEF),
                    MethodDefinitionIndex = unchecked(I32(d, 4) - 0x29CE0D96),
                    MethodIndexIndex = I32(d, 8) ^ 0x77B5C6DB,
                }
        );
        ValidateMetadata(pointers);
        // Initialize 0x180E0ED90: the backwards loop starts at -2 * 0x16257;
        // its type-index load at base + 2 * i + 0x162DB4 starts at 0x10A458.
        for (var i = 0; i < 0x16257; i++)
        {
            var typeIndex = I32(Data, 0x10A458 + i * 4);
            var group = I32(Data, 8 + i * 4);
            if ((uint)typeIndex >= types.Length || (uint)group >= 22758)
                throw new InvalidDataException($"HYG generic layout record {i} has an invalid type reference or layout group.");
            var type = types[typeIndex];
            if (type.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST || !GenericLayoutGroups.TryAdd(checked((int)type.Data.Value), group))
                throw new InvalidDataException($"HYG generic layout record {i} must reference a distinct constructed generic type.");
        }
        var fieldOffsets = new uint[Metadata.Fields.Length];
        var sizes = new Il2CppTypeDefinitionSizes[Metadata.Types.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            var group = DefinitionLayoutGroup(i);
            sizes[i] = LayoutSizes(group);
            var type = Metadata.Types[i];
            for (var f = 0; f < type.FieldCount; f++)
                fieldOffsets[type.FieldIndex + f] = LayoutFieldOffset(group, f);
        }
        Binary.TypeDefinitionSizes = ImmutableCollectionsMarshal.AsImmutableArray(sizes);
        Binary.FieldOffsets = ImmutableCollectionsMarshal.AsImmutableArray(fieldOffsets);
        Binary.CodeRegistration = new();
        Binary.MetadataRegistration = new() { TypesCount = types.Length, MethodSpecsCount = Binary.MethodSpecs.Length };
        Binary.Modules = [];
        Binary.CustomAttributeGenerators = [];
        Binary.MethodInvokePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x277F470, 0x1B7F1);
        var methods = Image.ReadMappedUWordArray(Image.ImageBase + 0x285B400, Metadata.Methods.Length);
        var invokers = Metadata.Methods.Select(static m => m.InvokerIndex).ToImmutableArray();
        // The fork uses one global method table. Share its normalized module across assembly names.
        var module = new Il2CppCodeGenModule { MethodPointerCount = (uint)methods.Length };
        Binary.ModuleMethodPointers.Add(module, methods);
        Binary.MethodInvokerIndices.Add(module, invokers);
        foreach (var image in Metadata.Images)
        {
            var name = Metadata.Strings[image.NameIndex];
            Binary.Modules.Add(name, module);
        }
        // InitializeGenericMethodTable 0x180E82980; inflated method pointers 0x180E56860.
        var table = Image.ReadMappedBytes(Image.ImageBase + 0x1EFDC90, 0x8817E0);
        for (var i = 0; i < table.Length; i += 16)
        {
            var specIndex = I32(table, i);
            var pointer = U32(table, i + 12) ^ 0x592952EE;
            var invoker = unchecked(I32(table, i + 4) - 0x3568DD5B);
            if ((uint)specIndex >= Binary.MethodSpecs.Length || pointer > 0x880D2 || invoker is < 0 or > 0x1B7F0)
                throw new InvalidDataException($"HYG generic method table record {i / 16} has invalid method, pointer or invoker indices.");
            var spec = Binary.MethodSpecs[specIndex];
            Binary.GenericMethodPointers.TryAdd(spec, Image.ReadMappedUInt64(Image.ImageBase + 0x1ABD5F0 + pointer * 8UL));
            Binary.GenericMethodInvokerIndices.TryAdd(spec, invoker);
        }
        ReadUsages();
    }

    internal override int DefinitionLayoutGroup(int definition) => I32(Data, 0x142B7FC + definition * 4);

    public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
    {
        // Class setup 0x180022BF0: u16 thread/static/instance sizes, u8 alignment and flags, u32 field start.
        if ((uint)group >= 22758)
            throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
        var o = 0xDF29A0 + group * 12;
        return new()
        {
            InstanceSize = U16(Data, o + 4),
            StaticFieldsSize = U16(Data, o + 2),
            ThreadStaticFieldsSize = U16(Data, o),
            NativeSize = Image.ReadMappedUInt16(Image.ImageBase + 0x2C6E4C0 + (ulong)group * 2) is var n && n != ushort.MaxValue ? n : -1,
        };
    }

    internal override int LayoutAlignment(int group)
    {
        if ((uint)group >= 22758)
            throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
        var alignment = Data[0xDF29A0 + group * 12 + 6];
        return alignment is 1 or 2 or 4 or 8 or 16
            ? alignment
            : throw new InvalidDataException($"HYG layout group {group} has invalid alignment {alignment}.");
    }

    private protected override uint RawFieldOffset(int group, int local)
    {
        if ((uint)group >= 22758)
            throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
        var index = (long)I32(Data, 0xDF29A8 + group * 12) + local;
        if (index < 0 || index >= (0x3251D84 - 0x31C1DA4) / 4)
            throw new InvalidDataException($"HYG layout group {group} field {local} exceeds the field offset table.");
        return U32(Data, 0x31C1DA4 + (int)index * 4);
    }
}
