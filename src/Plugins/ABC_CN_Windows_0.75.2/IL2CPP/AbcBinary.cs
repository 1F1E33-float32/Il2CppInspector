using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.ABC;

internal sealed partial class AbcMetadata
{
    private void ReadBinary(ulong[] instancePointers)
    {
        Binary.Metadata = Metadata;
        Image.Version = MetadataVersions.V290;
        // Initialize 0x1807D0BF0: stock pointer arrays, with no registration objects remaining.
        var pointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x157CDB0, 116105);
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
                throw new InvalidDataException($"ABC type reference {i} contains unverified modifier flags.");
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
        // GetGenericMethodFromIndex 0x1807D12A0: method instance, class instance, method definition.
        var specs = Image.ReadMappedBytes(Image.ImageBase + 0xA40610, 279786 * 12);
        Binary.MethodSpecs = Records(
            specs,
            0,
            279786,
            12,
            static (d, _) =>
                new Il2CppMethodSpec
                {
                    MethodIndexIndex = unchecked(I32(d, 0) - 0x3F12D2B9),
                    ClassIndexIndex = unchecked(I32(d, 4) - 0x72A588A3),
                    MethodDefinitionIndex = I32(d, 8) ^ 0x62EAA8A1,
                }
        );
        ValidateMetadata(pointers);
        for (var i = 0; i < 0x7EE0; i++)
        {
            var typeIndex = I32(Data, 0x4173C8 + i * 4);
            var group = I32(Data, 0x59C914 + i * 4);
            if ((uint)typeIndex >= types.Length || (uint)group >= 10198)
                throw new InvalidDataException($"ABC generic layout record {i} has an invalid type reference or layout group.");
            var type = types[typeIndex];
            if (type.Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                GenericLayoutGroups.TryAdd(checked((int)type.Data.Value), group);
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
        Binary.MethodInvokePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x125E5D0, 0x8B2A);
        var methods = Image.ReadMappedUWordArray(Image.ImageBase + 0x12A3F20, Metadata.Methods.Length);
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
        // InitializeGenericMethodTable 0x1807D1A40; inflated method pointers 0x180782A90.
        var table = Image.ReadMappedBytes(Image.ImageBase + 0xEE8260, 0x376370);
        for (var i = 0; i < table.Length; i += 16)
        {
            var specIndex = I32(table, i);
            var pointer = unchecked(U32(table, i + 4) - 0x77DFADDA);
            var invoker = unchecked(I32(table, i + 12) - 0x08E050BB);
            if ((uint)specIndex >= Binary.MethodSpecs.Length || pointer > 0x2E828 || invoker is < 0 or > 0x8B29)
                throw new InvalidDataException($"ABC generic method table record {i / 16} has invalid method, pointer or invoker indices.");
            var spec = Binary.MethodSpecs[specIndex];
            Binary.GenericMethodPointers.TryAdd(spec, Image.ReadMappedUInt64(Image.ImageBase + 0xD74110 + pointer * 8UL));
            Binary.GenericMethodInvokerIndices.TryAdd(spec, invoker);
        }
        ReadUsages();
    }

    internal override int DefinitionLayoutGroup(int definition) => I32(Data, 0x3E65A0 + definition * 4);

    public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
    {
        // Class setup 0x1807D03A0: u16 instance/static/thread sizes, u8 alignment and flags, u32 field start.
        if ((uint)group >= 10198)
            throw new InvalidDataException($"ABC layout group {group} exceeds the layout descriptor table.");
        var o = 0x1654A08 + group * 12;
        return new()
        {
            InstanceSize = U16(Data, o),
            StaticFieldsSize = U16(Data, o + 2),
            ThreadStaticFieldsSize = U16(Data, o + 4),
            NativeSize = Image.ReadMappedUInt16(Image.ImageBase + 0x14551C0 + (ulong)group * 2) is var n && n != ushort.MaxValue ? n : -1,
        };
    }

    internal override int LayoutAlignment(int group)
    {
        if ((uint)group >= 10198)
            throw new InvalidDataException($"ABC layout group {group} exceeds the layout descriptor table.");
        var alignment = Data[0x1654A08 + group * 12 + 6];
        return alignment is 1 or 2 or 4 or 8 or 16
            ? alignment
            : throw new InvalidDataException($"ABC layout group {group} has invalid alignment {alignment}.");
    }

    private protected override uint RawFieldOffset(int group, int local)
    {
        if ((uint)group >= 10198)
            throw new InvalidDataException($"ABC layout group {group} exceeds the layout descriptor table.");
        return U32(Data, checked(0x17981F8 + (I32(Data, 0x1654A10 + group * 12) + local) * 4));
    }
}
