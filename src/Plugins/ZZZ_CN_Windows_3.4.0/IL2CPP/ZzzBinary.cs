using System.Runtime.InteropServices;
using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector;

internal sealed partial class ZzzMorax
{
    public override List<MetadataUsage> Usages { get; } = [];
    internal List<(int TypeIndex, ulong Address)> RuntimeCaches { get; } = [];
    public override IEnumerable<Plugins.AdditionalMetadataUsage> AdditionalUsages =>
        RuntimeCaches.Select(static cache => new Plugins.AdditionalMetadataUsage(
            "moraxRuntimeCaches",
            cache.TypeIndex,
            cache.Address,
            $"RuntimeCache_{cache.TypeIndex}_{cache.Address:X}",
            "void *"
        ));
    internal uint[] RawFieldOffsets { get; private set; }

    internal (int Definition, int Instance) GenericClass(ulong ordinal)
    {
        if (ordinal >= (uint)GenericClassCount)
            throw new InvalidDataException($"ZZZ generic class ordinal {ordinal} is outside [0, {GenericClassCount}).");

        var offset = checked(Slot(0x120) + (int)ordinal * 8);
        return (I32(_startup, offset + 4), I32(_startup, offset));
    }

    // 0x1802A9110 expands eight-byte {instance, definition} startup records.
    internal int GenericClassCount => Slot(0x030) / 8;

    private void ReadBinary(Il2CppBinary binary)
    {
        // 0x1802C96B0 indexes contiguous 16-byte Il2CppType records at registration +0x40.
        var typesVa = Image.ReadMappedUInt64(MetadataRegistrationAddress + 0x40);
        var typeCount = checked((int)unchecked(Image.ReadMappedUInt32(MetadataRegistrationAddress + 0x08) - 0x29A3BFDCu));
        var typeBytes = Image.ReadMappedBytes(typesVa, checked(typeCount * 16));
        var types = new Il2CppType[typeCount];
        var typeAddresses = new Dictionary<ulong, int>(typeCount);
        for (var i = 0; i < typeCount; i++)
        {
            var o = i * 16;
            var bits = typeBytes[o + 11];
            // Only byref (bit 6) occurs in the 3.4.0 table; modifier/pinned encodings are not inferred.
            if ((bits & ~0x40) != 0)
                throw new InvalidDataException($"ZZZ Il2CppType {i} has flag bits 0x{bits:X2}; expected 0x00 or 0x40.");

            types[i] = new()
            {
                Data = new() { Value = U64(typeBytes, o) },
                Value = U16(typeBytes, o + 8) | (uint)typeBytes[o + 10] << 16 | (uint)(bits & 0x40) << 23,
            };
            typeAddresses.Add(typesVa + (ulong)o, i);
        }
        var instCount = checked((int)(Image.ReadMappedUInt32(MetadataRegistrationAddress + 0x84) ^ 0x38614E5Bu));
        var instsVa = Image.ReadMappedUInt64(MetadataRegistrationAddress + 0x98);
        var instBytes = Image.ReadMappedBytes(instsVa, checked(instCount * 16));
        var insts = new Il2CppGenericInst[instCount];
        for (var i = 0; i < instCount; i++)
        {
            var argc = U32(instBytes, i * 16);
            if (argc is 0 or > 64)
                throw new InvalidDataException($"ZZZ generic instance {i} has {argc} arguments; expected 1..64.");

            insts[i] = new() { TypeArgc = argc, TypeArgv = U64(instBytes, i * 16 + 8) };
        }
        var instances = ImmutableCollectionsMarshal.AsImmutableArray(insts);
        var specs = Records(
            _global,
            Base(0x168),
            Slot(0x154) / 12,
            12,
            static (d, _) =>
                new Il2CppMethodSpec
                {
                    ClassIndexIndex = I32(d, 0),
                    MethodDefinitionIndex = I32(d, 4),
                    MethodIndexIndex = I32(d, 8),
                }
        );
        // 0x1802C97B0 uses the ordinary metadata-usage encoding; zero denotes an empty slot.
        foreach (var entry in Metadata.VTableMethodIndices)
        {
            if (entry == 0)
                continue;

            var kind = entry >> 29;
            var index = entry & 0x1FFFFFFF;
            if (index == 0 || (kind != 3 && kind != 6) || (kind == 3 ? index >= Metadata.Methods.Length : index >= specs.Length))
                throw new InvalidDataException("ZZZ vtable method reference outside decoded tables.");
        }
        var sizes = new Il2CppTypeDefinitionSizes[Metadata.Types.Length];
        RawFieldOffsets = new uint[Metadata.Fields.Length];
        var normalizedOffsets = new uint[RawFieldOffsets.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            var type = Metadata.Types[i];
            var group = DefinitionLayoutGroup(i);
            sizes[i] = LayoutSizes(group);
            var offsetIndex = checked((int)U32(_global, Base(0x104) + group * 12 + 8));
            for (var f = 0; f < type.FieldCount; f++)
            {
                var fi = type.FieldIndex + f;
                var raw = U32(_global, Base(0x118) + (offsetIndex + f) * 4);
                RawFieldOffsets[fi] = raw;
                normalizedOffsets[fi] = DecodeFieldOffset(raw);
            }
        }
        // 0x1802A9110 associates constructed generic types with shared layout descriptors.
        var layoutTypes = Slot(0x084);
        var layoutGroups = Slot(0x12C);
        for (var i = 0; i < Slot(0x148) / 4; i++)
        {
            var type = types[U32(_startup, layoutTypes + i * 4)];
            if (type.Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                GenericLayoutGroups.TryAdd(checked((int)type.Data.Value), checked((int)U32(_startup, layoutGroups + i * 4)));
        }
        Attach(
            binary,
            Metadata,
            ImmutableCollectionsMarshal.AsImmutableArray(types),
            typeAddresses,
            instances,
            specs,
            ImmutableCollectionsMarshal.AsImmutableArray(normalizedOffsets),
            ImmutableCollectionsMarshal.AsImmutableArray(sizes)
        );
        var cr = CodeRegistrationAddress;
        // 0x1802C9B60: attributes; 0x1802C90D0/0x1802C93B0: generic pointers and invokers.
        binary.CodeRegistration = new()
        {
            CodeGenModules = Image.ReadMappedUInt64(cr + 0x30),
            CodeGenModulesCount = (uint)Metadata.Images.Length,
            CustomAttributeCount = checked((int)unchecked(Image.ReadMappedUInt32(cr) - 0x05A00DB3u)),
            CustomAttributeGenerators = Image.ReadMappedUInt64(cr + 0x50),
            InvokerPointersCount = Image.ReadMappedUInt32(cr + 0x68) ^ 0x21C63EAEu,
            InvokerPointers = Image.ReadMappedUInt64(cr + 0x38),
            GenericMethodPointersCount = Image.ReadMappedUInt32(cr + 0x40) ^ 0x67D222FFu,
            GenericMethodPointers = Image.ReadMappedUInt64(cr + 0x48),
            GenericAdjustorThunks = Image.ReadMappedUInt64(cr + 0x28),
            ReversePInvokeWrappers = Image.ReadMappedUInt64(cr + 0x60),
            InteropDataCount = Image.ReadMappedUInt32(cr + 0x58) ^ 0x4A669320u,
            InteropData = Image.ReadMappedUInt64(cr + 0x10),
            UnresolvedVirtualCallCount = checked((int)unchecked(Image.ReadMappedUInt32(cr + 0x88) - 0x71857A25u)),
            UnresolvedVirtualCallPointers = Image.ReadMappedUInt64(cr + 0x70),
        };
        binary.MetadataRegistration = new()
        {
            TypesCount = types.Length,
            Types = typesVa,
            GenericInstsCount = instances.Length,
            GenericInsts = instsVa,
            GenericClassesCount = GenericClassCount,
            MethodSpecsCount = specs.Length,
            FieldOffsetsCount = Metadata.Types.Length,
            TypeDefinitionsSizesCount = Metadata.Types.Length,
        };
        binary.CustomAttributeGenerators = Image.ReadMappedUWordArray(
            binary.CodeRegistration.CustomAttributeGenerators,
            binary.CodeRegistration.CustomAttributeCount
        );
        binary.MethodInvokePointers = Image.ReadMappedUWordArray(
            binary.CodeRegistration.InvokerPointers,
            checked((int)binary.CodeRegistration.InvokerPointersCount)
        );
        if (binary.CustomAttributeGenerators.Length != Metadata.AttributeTypeRanges.Length)
            throw new InvalidDataException(
                $"ZZZ has {binary.CustomAttributeGenerators.Length} attribute generators; expected {Metadata.AttributeTypeRanges.Length} ranges."
            );

        var moduleCount = checked((int)unchecked(Image.ReadMappedUInt32(cr + 0x44) - 0x4DED73AEu));
        if (moduleCount != Metadata.Images.Length)
            throw new InvalidDataException($"ZZZ code generation module count {moduleCount} does not match {Metadata.Images.Length} images.");

        var modulesVa = Image.ReadMappedUInt64(cr + 0x30);
        uint reversePInvokeCount = 0;
        for (var i = 0; i < moduleCount; i++)
        {
            var image = Metadata.Images[i];
            var count = 0;
            for (var t = (int)image.TypeStart; t < image.TypeStart + image.TypeCount; t++)
            {
                var td = Metadata.Types[t];
                for (var m = (int)td.MethodIndex; m < td.MethodIndex + td.MethodCount; m++)
                    count = Math.Max(count, checked((int)(Metadata.Methods[m].Token & 0xFFFFFF)));
            }
            var moduleVa = Image.ReadMappedUInt64(modulesVa + (ulong)i * 8);
            // The encoded count at +0x40 agrees with the largest method token RID in all 175 modules.
            if (unchecked(Image.ReadMappedUInt32(moduleVa + 0x40) - 0x72B71C28u) != count)
                throw new InvalidDataException("ZZZ module method count/token range mismatch.");

            var pointersVa = Image.ReadMappedUInt64(moduleVa + 0x08);
            var pointers =
                count == 0 ? []
                : pointersVa != 0 && Image.TryMapVATR(pointersVa, out _) ? Image.ReadMappedUWordArray(pointersVa, count)
                : new ulong[count];
            // Generic instances can occur in this table; only executable entries describe method bodies.
            for (var m = 0; m < pointers.Length; m++)
            {
                if (!IsCode(pointers[m]))
                    pointers[m] = 0;
            }
            // 0x1802A9110 uses the stored module index, not codeGenModules order, for the invoker slice.
            var moduleIndex = Image.ReadMappedUInt32(moduleVa + 0x24) ^ 0x51739CBFu;
            if (moduleIndex >= moduleCount)
                throw new InvalidDataException("ZZZ module invoker index out of range.");

            var slice = checked((int)(U32(_global, Base(0x16C) + checked((int)moduleIndex) * 4) & 0xFFFFFFFCu));
            var invokers = Records(_global, Base(0x0CC) + slice, count, 4, static (d, _) => I32(d, 0));
            if (invokers.Any(index => index < -1 || index >= binary.MethodInvokePointers.Length))
                throw new InvalidDataException("ZZZ method invoker outside registered table.");

            var name = Metadata.Strings[image.NameIndex];
            var moduleName = Image.ReadMappedUInt64(moduleVa + 0x18);
            if (Image.ReadMappedNullTerminatedString(moduleName) != name)
                throw new InvalidDataException("ZZZ code generation module name mismatch.");

            var module = new Il2CppCodeGenModule
            {
                ModuleName = moduleName,
                MethodPointerCount = (uint)count,
                MethodPointers = pointersVa,
                AdjustorThunksCount = Image.ReadMappedUInt32(moduleVa + 0x58) ^ 0x03D272CFu,
                AdjustorThunks = Image.ReadMappedUInt64(moduleVa + 0x10),
                ReversePInvokeWrapperCount = Image.ReadMappedUInt32(moduleVa + 0x44) ^ 0x656C942Au,
                ReversePInvokeWrapperIndices = Image.ReadMappedUInt64(moduleVa + 0x48),
                RgctxRangesCount = Image.ReadMappedUInt32(moduleVa + 0x20) ^ 0x0237C791u,
                RgctxRanges = Image.ReadMappedUInt64(moduleVa + 0x30),
                RgctxsCount = Image.ReadMappedUInt32(moduleVa) ^ 0x7B1F80FBu,
                Rgctxs = Image.ReadMappedUInt64(moduleVa + 0x28),
            };
            // 0x1802B7D70 consumes sorted {token, start, count} ranges; all 175 module extents agree.
            uint rgctxEnd = 0;
            for (var rangeIndex = 0u; rangeIndex < module.RgctxRangesCount; rangeIndex++)
            {
                var rangeVa = module.RgctxRanges + rangeIndex * 12UL;
                var start = Image.ReadMappedUInt32(rangeVa + 4);
                var length = Image.ReadMappedUInt32(rangeVa + 8);
                rgctxEnd = Math.Max(rgctxEnd, checked(start + length));
            }
            if (rgctxEnd != module.RgctxsCount)
                throw new InvalidDataException($"ZZZ module '{name}' has {module.RgctxsCount} RGCTX definitions; expected range end {rgctxEnd}.");

            // 0x1802CEEB0 consumes {token, wrapper index, usage index, method spec index} tuples.
            for (var wrapper = 0u; wrapper < module.ReversePInvokeWrapperCount; wrapper++)
            {
                var index = unchecked((int)Image.ReadMappedUInt32(module.ReversePInvokeWrapperIndices + wrapper * 16UL + 4));
                if (index < -1)
                    throw new InvalidDataException("ZZZ reverse P/Invoke wrapper index out of range.");
                if (index >= 0)
                    reversePInvokeCount = Math.Max(reversePInvokeCount, checked((uint)index + 1));
            }

            binary.Modules.Add(name, module);
            binary.CodeGenModulePointers.Add(name, moduleVa);
            binary.ModuleMethodPointers.Add(module, pointers);
            binary.MethodInvokerIndices.Add(module, invokers);
        }
        var registration = binary.CodeRegistration;
        registration.ReversePInvokeWrapperCount = reversePInvokeCount;
        binary.CodeRegistration = registration;

        var genericVa = binary.CodeRegistration.GenericMethodPointers;
        var genericCount = binary.CodeRegistration.GenericMethodPointersCount;
        for (var i = 0; i < Slot(0x144) / 16; i++)
        {
            // 0x1802A9110 and 0x1802C93B0: {adjustor index, invoker index, pointer index, method spec index}.
            var o = Base(0x044) + i * 16;
            var specIndex = U32(_global, o + 12);
            var invokerIndex = U32(_global, o + 4);
            var pointerIndex = U32(_global, o + 8);
            if (specIndex >= specs.Length || pointerIndex >= genericCount || invokerIndex >= binary.MethodInvokePointers.Length)
                throw new InvalidDataException("ZZZ generic method table index out of range.");

            var spec = specs[(int)specIndex];
            var pointer = Image.ReadMappedUInt64(genericVa + pointerIndex * 8UL);
            if (IsCode(pointer))
                binary.GenericMethodPointers.TryAdd(spec, pointer);

            binary.GenericMethodInvokerIndices.TryAdd(spec, (int)invokerIndex);
        }
        ReadUsages(typeCount);
    }

    public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
    {
        // 0x1A1A73388 selects the 12-byte layout descriptor and the separate uint16 native-size table.
        var o = checked(Base(0x104) + group * 12);
        var nativeSizes = Image.ReadMappedUInt64(MetadataRegistrationAddress + 0x30);
        var nativeSize = Image.ReadMappedUInt16(nativeSizes + checked((ulong)group * 2));
        return new()
        {
            InstanceSize = U16(_global, o),
            NativeSize = nativeSize == ushort.MaxValue ? -1 : nativeSize,
            StaticFieldsSize = U16(_global, o + 4),
            ThreadStaticFieldsSize = _global[o + 2],
        };
    }

    internal override int LayoutAlignment(int group)
    {
        // 0x1A1A73388 stores log2(instance alignment) from descriptor +6 using tzcnt.
        var alignment = _global[checked(Base(0x104) + group * 12 + 6)];
        if (alignment is not (1 or 2 or 4 or 8 or 16))
            throw new InvalidDataException($"Invalid ZZZ instance alignment {alignment} in layout group {group}.");

        return alignment;
    }

    private static uint DecodeFieldOffset(uint raw) =>
        (raw >> 24) switch
        {
            1 => (raw & 0xFFFFFF) | 0x80000000,
            // 0x1802C0580 selects process-wide storage for tags 2 and 4.
            2 or 4 => raw & 0xFFFFFF,
            _ => raw,
        };

    internal uint LayoutRawFieldOffset(int group, int local)
    {
        var start = checked((int)U32(_global, Base(0x104) + group * 12 + 8));
        return U32(_global, Base(0x118) + (start + local) * 4);
    }

    public override uint LayoutFieldOffset(int group, int local) => DecodeFieldOffset(LayoutRawFieldOffset(group, local));

    internal bool DefinitionHasSplitVTable(Il2CppTypeDefinition definition)
    {
        // 0x1A1A73388 adds a second inline pointer array when any slot references a constructed generic method.
        for (var i = 0; i < definition.VTableCount; i++)
        {
            var value = Metadata.VTableMethodIndices[definition.VTableIndex + i];
            if (value >> 29 == (uint)MetadataUsageType.MethodRef && (value & 0x1FFFFFFF) != 0)
                return true;
        }
        return false;
    }

    internal override int DefinitionLayoutGroup(int definition) => checked((int)U32(_global, Base(0x018) + definition * 4));

    private void ReadUsages(int typeCount)
    {
        // 0x1802A9110 skips initialization when this decoded last-list index is -1.
        var last = unchecked((int)(Image.ReadMappedUInt32(UsageAddress + 0x30) ^ 0x60DC7689u));
        if (last == -1)
        {
            Metadata.FieldRefs = [];
            return;
        }

        var sentinel = checked(last + 1);
        var listOffsets = Base(0x06C);
        CheckRange(_global, listOffsets, checked((sentinel + 1) * 4));
        var count = checked(
            (int)unchecked(((0x13C178C4u * (uint)sentinel) ^ 0xB74F352Du) + (U32(_global, listOffsets + sentinel * 4) ^ 0x72BE2049u) - 0x40589B7Du)
        );
        var pairs = Base(0x0C8);
        CheckRange(_global, pairs, checked(count * 8));
        var usages = new MetadataUsage[count];
        var fieldRefs = 0;
        // 0x1802C7EA0 chooses a separate destination table for each usage kind; kind 2 is not stored.
        ulong[] tables =
        [
            0,
            Image.ReadMappedUInt64(UsageAddress + 0x38),
            0,
            Image.ReadMappedUInt64(UsageAddress + 0x28),
            Image.ReadMappedUInt64(UsageAddress + 0x10),
            Image.ReadMappedUInt64(UsageAddress),
            Image.ReadMappedUInt64(UsageAddress + 0x28),
            Image.ReadMappedUInt64(UsageAddress + 0x48),
        ];
        for (var i = 0; i < count; i++)
        {
            var key = UsagePairKey(i);
            var o = pairs + i * 8;
            var source = unchecked(key ^ (U32(_global, o) - 0x737ED45Eu) ^ 0x427FA8F0u);
            var destination = unchecked((int)(U32(_global, o + 4) ^ key ^ 0x5C21C06Du));
            var kind = source >> 29;
            var index = checked((int)(source & 0x1FFFFFFF));
            if (destination < 0)
                throw new InvalidDataException("ZZZ metadata usage destination is negative.");
            if (kind == 7)
            {
                // 0x1802CA1B0 creates cached payloads keyed by the source type.
                if (index >= typeCount)
                    throw new InvalidDataException("ZZZ runtime cache type index out of range.");
                RuntimeCaches.Add((index, tables[7] + (ulong)destination * 8UL));
                continue;
            }
            if (kind is < 1 or > 6)
                throw new InvalidDataException("Unexpected ZZZ metadata usage kind.");

            if (kind == 4)
                fieldRefs = Math.Max(fieldRefs, index + 1);

            var table = tables[kind];
            if (table == 0)
                continue;

            usages[i] = new((MetadataUsageType)kind, index, table + (ulong)destination * 8UL);
        }
        Metadata.FieldRefs = Records(_global, Base(0x100), fieldRefs, 8, Il2CppFieldRefReader.FromZzz);
        // Lists can initialize the same slot; sort by address to de-duplicate without another large hash table.
        Array.Sort(usages, static (a, b) => a.VirtualAddress.CompareTo(b.VirtualAddress));
        Usages.EnsureCapacity(usages.Length);
        foreach (var usage in usages)
        {
            if (!usage.IsValid)
                continue;

            if (Usages.Count > 0 && Usages[^1].VirtualAddress == usage.VirtualAddress)
            {
                if (Usages[^1].Type != usage.Type || Usages[^1].SourceIndex != usage.SourceIndex)
                    throw new InvalidDataException("Conflicting ZZZ metadata usages for the same address.");
                continue;
            }
            Usages.Add(usage);
        }
    }

    private static uint UsagePairKey(int i) => unchecked(0x7B8A8198u * ((0xECAAu * (uint)i) ^ 0x7B0144B8u) + 0x533A44CCu);
}
