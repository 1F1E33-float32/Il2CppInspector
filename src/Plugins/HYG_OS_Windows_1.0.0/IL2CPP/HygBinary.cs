using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Reflection;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private readonly ulong[] _genericClasses;
    private readonly Dictionary<ulong, int> _genericInstances;

    private void ReadBinary(ulong[] instancePointers)
    {
        Binary.Metadata = Metadata;
        Image.Version = MetadataVersions.V290;
        // GlobalMetadata::Initialize (0x180DDC5F0) uses a direct array of type pointers.
        var pointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x2ED3800, 0x3F52D);
        Binary.TypeReferenceIndicesByAddress = pointers.Select((p, i) => (p, i)).ToDictionary(p => p.p, p => p.i);
        Binary.GenericInstances =
        [
            .. instancePointers.Select(p => new Il2CppGenericInst { TypeArgc = Image.ReadMappedUInt32(p), TypeArgv = Image.ReadMappedUInt64(p + 8) }),
        ];
        var classIndices = new Dictionary<ulong, int>();
        for (var i = 0; i < _genericClasses.Length; i++)
            classIndices.TryAdd(_genericClasses[i], i);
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
        ValidateMetadata(pointers);
        // Generic vtable lookup (0x180E3D593): class instance, method definition, method instance.
        const int specCount = 0xA0039;
        var specs = Image.ReadMappedBytes(Image.ImageBase + 0x133D340, specCount * 12);
        Binary.MethodSpecs = Records(specs, 0, specCount, 12, static (d, _) =>
            new Il2CppMethodSpec
            {
                MethodIndexIndex = unchecked(I32(d, 8) + (int)0xE53780CC),
                ClassIndexIndex = unchecked(I32(d, 0) + (int)0xC28B35DA),
                MethodDefinitionIndex = unchecked(I32(d, 4) + (int)0xAC831DB0),
            }
        );
        for (var i = 0; i < 0x16257; i++)
        {
            var type = types[I32(_data, 0x3A5FDBC + i * 4)];
            if (type.Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                GenericLayoutGroups.TryAdd(checked((int)type.Data.Value), I32(_data, 0x105274 + i * 4));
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
        Binary.MethodInvokePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x277F470, (0x285B400 - 0x277F470) / 8);
        var methods = Image.ReadMappedUWordArray(Image.ImageBase + 0x285B400, Metadata.Methods.Length);
        var invokers = Metadata.Methods.Select(m => m.InvokerIndex).ToImmutableArray();
        // The fork uses one global method table. Share its normalized module across assembly names.
        var module = new Il2CppCodeGenModule { MethodPointerCount = (uint)methods.Length };
        Binary.ModuleMethodPointers.Add(module, methods);
        Binary.MethodInvokerIndices.Add(module, invokers);
        foreach (var image in Metadata.Images)
        {
            var name = Metadata.Strings[image.NameIndex];
            Binary.Modules.Add(name, module);
        }
        // InitializeGenericMethodTable (0x180DDCBD6) and inflated method lookup (0x180E56F80).
        var table = Image.ReadMappedBytes(Image.ImageBase + 0x1EFDC90, 0x8817E0);
        for (var i = 0; i < table.Length; i += 16)
        {
            var spec = Binary.MethodSpecs[I32(table, i)];
            var pointer = U32(table, i + 12) ^ 0x587DA892;
            var invoker = unchecked(I32(table, i + 8) + (int)0xCD77CCE6);
            if (pointer > 0x880D2 || invoker is < 0 or > 0x1B7F0)
                throw new InvalidDataException($"HYG generic method table record {i / 16} has invalid pointer or invoker indices.");
            Binary.GenericMethodPointers.TryAdd(spec, Image.ReadMappedUInt64(Image.ImageBase + 0x1ABD5F0 + pointer * 8UL));
            Binary.GenericMethodInvokerIndices.TryAdd(spec, invoker);
        }
        ReadUsages();
    }

    internal override int DefinitionLayoutGroup(int definition) => I32(_data, 0x216FE0 + definition * 4);

    public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
    {
        // Class::FromTypeDefinition (0x18000B450) uses the same 12-byte descriptors as generic classes.
        var o = checked(0x2613B3C + group * 12);
        if ((uint)group >= (0x2656604 - 0x2613B3C) / 12)
            throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
        return new()
        {
            InstanceSize = U16(_data, o + 4),
            StaticFieldsSize = U16(_data, o),
            ThreadStaticFieldsSize = _data[o + 2],
            NativeSize = Image.ReadMappedUInt16(Image.ImageBase + 0x2C6E4C0 + (ulong)group * 2) is var n && n != ushort.MaxValue ? n : -1,
        };
    }

    internal override int LayoutAlignment(int group)
    {
        var alignment = _data[checked(0x2613B3C + group * 12 + 6)];
        return alignment is 1 or 2 or 4 or 8 or 16
            ? alignment
            : throw new InvalidDataException($"HYG layout group {group} has invalid alignment {alignment}.");
    }

    private uint RawFieldOffset(int group, int local) => U32(_data, checked(0x4A47A8 + (I32(_data, 0x2613B44 + group * 12) + local) * 4));

    public override uint LayoutFieldOffset(int group, int local)
    {
        var raw = RawFieldOffset(group, local);
        return (raw & 0x01000000) != 0 ? (raw & 0xFFFFFF) | 0x80000000 : raw & 0xFFFFFF;
    }

    public override int FieldStorageTag(Reflection.FieldInfo field)
    {
        var type = field.DeclaringType;
        var definition = type.Definition.IsValid ? type.Definition : type.GetGenericTypeDefinition().Definition;
        return (int)(RawFieldOffset(type.GameLayoutGroup ?? DefinitionLayoutGroup(type.Index), field.Index - (int)definition.FieldIndex) >> 24);
    }

    // Static field reads at 0x180DDC277 select two global bases or the class storage.
    public override string StorageBase(uint tag) =>
        tag switch
        {
            0 => "global static storage (RVA 0x530BA80)",
            1 => "thread static storage",
            2 => "global static storage (RVA 0x5338E70)",
            4 => "klass->static_fields",
            _ => "unknown",
        };

    public override Reflection.TypeInfo ResolveGenericType(TypeModel model, Il2CppType type)
    {
        var record = _genericClasses[checked((int)type.Data.Value)];
        var definitionType = Image.ReadMappedUInt64(record);
        if (definitionType == 0)
            return null;
        var definition = checked((int)Image.ReadMappedUInt64(definitionType));
        var arguments = model.ResolveGenericArguments(Binary.GenericInstances[_genericInstances[Image.ReadMappedUInt64(record + 8)]]);
        var result = model.TypesByDefinitionIndex[definition].MakeGenericType(arguments);
        if (!result.IsEnum && GenericLayoutGroups.TryGetValue(checked((int)type.Data.Value), out var group))
            result.SetGameLayoutGroup(group);
        return result;
    }
}
