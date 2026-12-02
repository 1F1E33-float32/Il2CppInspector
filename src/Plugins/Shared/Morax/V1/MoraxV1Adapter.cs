using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;
using VersionedSerialization;

namespace Il2CppInspector;

/// <summary>Metadata, layout and validation helpers shared by MHY version 1 MORAX adapters.</summary>
internal abstract class MoraxV1Adapter : MoraxAdapter
{
    private protected readonly byte[] Data;
    private readonly Dictionary<ulong, int> _strings = [];
    private protected readonly List<AdditionalMetadataUsage> AdditionalUsageList = [];
    private protected ulong[] GenericClasses;
    private protected Dictionary<ulong, int> GenericInstances;

    internal Metadata Metadata { get; }
    internal Il2CppBinary Binary { get; }
    public override List<MetadataUsage> Usages { get; } = [];
    public override IEnumerable<AdditionalMetadataUsage> AdditionalUsages => AdditionalUsageList;
    public override int VTableSlotSize => 16;

    protected MoraxV1Adapter(IFileFormatStream image, byte[] data, GamePlugin plugin, EventHandler<string> status, StructVersion? version = null)
        : base(image, plugin)
    {
        Data = data;
        Metadata = Metadata.CreateForPlugin(data, this, version ?? MetadataVersions.V290, status);
        Binary = new Il2CppBinaryX64(image, status);
    }

    private protected void VerifyBinaryMarker(ulong pointerTableRva, ulong expectedFirstTypeRva, uint expectedValue, string message)
    {
        var tableVa = Image.ImageBase + pointerTableRva;
        if (!Image.TryMapVATR(tableVa, out _))
            throw new NotSupportedException(message);
        var firstType = Image.ReadMappedUInt64(tableVa);
        if (
            firstType != Image.ImageBase + expectedFirstTypeRva
            || !Image.TryMapVATR(firstType + 8, out _)
            || Image.ReadMappedUInt32(firstType + 8) != expectedValue
        )
            throw new NotSupportedException(message);
    }

    private protected abstract string DecodeString(ulong value);

    private protected int Intern(ulong value)
    {
        if (_strings.TryGetValue(value, out var index))
            return index;
        var text = DecodeString(value);
        index = Metadata.Strings.Count;
        Metadata.Strings.Add(index, text);
        _strings.Add(value, index);
        return index;
    }

    private protected static uint NormalizeUsage(uint value)
    {
        var kind = value >> 28;
        var index = value & 0x0FFFFFFF;
        if (value is 0 or 1)
            return 0;
        return kind is 3 or 6 ? kind << 29 | index << 1 : throw new InvalidDataException($"MORAX vtable reference has unsupported kind {kind}.");
    }

    private protected abstract uint RawFieldOffset(int group, int local);

    public override uint LayoutFieldOffset(int group, int local)
    {
        var raw = RawFieldOffset(group, local);
        return (raw & 0x01000000) != 0 ? (raw & 0xFFFFFF) | 0x80000000 : raw & 0xFFFFFF;
    }

    public override int FieldStorageTag(FieldInfo field)
    {
        var type = field.DeclaringType;
        var definition = type.Definition.IsValid ? type.Definition : type.GetGenericTypeDefinition().Definition;
        return (int)(RawFieldOffset(type.GameLayoutGroup ?? DefinitionLayoutGroup(type.Index), field.Index - (int)definition.FieldIndex) >> 24);
    }

    public override string StorageBase(uint tag) =>
        tag switch
        {
            0 => "klass->static_fields",
            1 => "thread static storage",
            2 => "global static storage",
            4 => "global static storage slot",
            _ => "unknown",
        };

    public override TypeInfo ResolveGenericType(TypeModel model, Il2CppType type)
    {
        var record = GenericClasses[checked((int)type.Data.Value)];
        var definitionType = Image.ReadMappedUInt64(record);
        if (definitionType == 0)
            return null;
        var definition = checked((int)Image.ReadMappedUInt64(definitionType));
        var instance = Image.ReadMappedUInt64(record + 8);
        if ((uint)definition >= Metadata.Types.Length || !GenericInstances.TryGetValue(instance, out var index))
            throw new InvalidDataException("MORAX generic class has an invalid definition or instance.");
        var arguments = model.ResolveGenericArguments(Binary.GenericInstances[index]);
        var result = model.TypesByDefinitionIndex[definition].MakeGenericType(arguments);
        if (!result.IsEnum && GenericLayoutGroups.TryGetValue(checked((int)type.Data.Value), out var group))
            result.SetGameLayoutGroup(group);
        return result;
    }

    private protected void ValidateMetadata(ulong[] pointers)
    {
        var types = Binary.TypeReferences;
        var nextType = 0;
        foreach (var image in Metadata.Images)
        {
            if (image.TypeStart != nextType || (uint)image.AssemblyIndex >= Metadata.Assemblies.Length)
                throw new InvalidDataException("MORAX image definitions have invalid assembly indices or noncontiguous type ranges.");
            nextType = checked(nextType + (int)image.TypeCount);
        }
        if (nextType != Metadata.Types.Length)
            throw new InvalidDataException("MORAX image type ranges do not cover the type definition table.");
        foreach (var type in Metadata.Types)
        {
            Range("type fields", type.FieldIndex, type.FieldCount, Metadata.Fields.Length);
            Range("type methods", type.MethodIndex, type.MethodCount, Metadata.Methods.Length);
            Range("type properties", type.PropertyIndex, type.PropertyCount, Metadata.Properties.Length);
            Range("type events", type.EventIndex, type.EventCount, Metadata.Events.Length);
            Range("type interfaces", type.InterfacesIndex, type.InterfacesCount, Metadata.InterfaceUsageIndices.Length);
            Range("type interface offsets", type.InterfaceOffsetsStart, type.InterfaceOffsetsCount, Metadata.InterfaceOffsets.Length);
            Range("type nested types", type.NestedTypeIndex, type.NestedTypeCount, Metadata.NestedTypeIndices.Length);
            Range("type vtable", type.VTableIndex, type.VTableCount, Metadata.VTableMethodIndices.Length);
            Range("type by-value reference", type.ByValTypeIndex, 1, types.Length);
            Optional("type parent", type.ParentIndex, types.Length);
            Optional("type declaring type", type.DeclaringTypeIndex, types.Length);
            Optional("type element", type.ElementTypeIndex, types.Length);
            Optional("type generic container", type.GenericContainerIndex, Metadata.GenericContainers.Length);
            for (var p = 0; p < type.PropertyCount; p++)
            {
                var property = Metadata.Properties[type.PropertyIndex + p];
                Optional("property getter", property.Get, type.MethodCount);
                Optional("property setter", property.Set, type.MethodCount);
            }
            for (var e = 0; e < type.EventCount; e++)
            {
                var evt = Metadata.Events[type.EventIndex + e];
                Range("event type", evt.TypeIndex, 1, types.Length);
                Optional("event add", evt.Add, type.MethodCount);
                Optional("event remove", evt.Remove, type.MethodCount);
                Optional("event raise", evt.Raise, type.MethodCount);
            }
            var native = types[type.ByValTypeIndex];
            var enumType = Image.ReadMappedByte(pointers[type.ByValTypeIndex] + 12);
            if (type.Bitfield.ValueType != ((native.Value & 0x80000000) != 0) || type.Bitfield.EnumType != (enumType != 0))
                throw new InvalidDataException("MORAX type definition flags disagree with their native type references.");
        }
        foreach (var method in Metadata.Methods)
        {
            Range("method declaring type", method.DeclaringType, 1, Metadata.Types.Length);
            Range("method return type", method.ReturnType, 1, types.Length);
            Range("method parameters", method.ParameterStart, method.ParameterCount, Metadata.Params.Length);
            Optional("method generic container", method.GenericContainerIndex, Metadata.GenericContainers.Length);
        }
        foreach (var field in Metadata.Fields)
            Range("field type", field.TypeIndex, 1, types.Length);
        foreach (var parameter in Metadata.Params)
            Range("parameter type", parameter.TypeIndex, 1, types.Length);
        foreach (var container in Metadata.GenericContainers)
        {
            Range("generic container owner", container.OwnerIndex, 1, container.IsMethod != 0 ? Metadata.Methods.Length : Metadata.Types.Length);
            Range("generic parameters", container.GenericParameterStart, container.TypeArgc, Metadata.GenericParameters.Length);
        }
        foreach (var parameter in Metadata.GenericParameters)
        {
            Range("generic parameter owner", parameter.OwnerIndex, 1, Metadata.GenericContainers.Length);
            Range("generic parameter constraints", parameter.ConstraintsStart, parameter.ConstraintsCount, Metadata.GenericConstraintIndices.Length);
        }
        foreach (var index in Metadata.NestedTypeIndices)
            Range("nested type", index, 1, Metadata.Types.Length);
        foreach (var index in Metadata.InterfaceUsageIndices.Concat(Metadata.GenericConstraintIndices))
            Range("interface or constraint type", index, 1, types.Length);
        foreach (var pair in Metadata.InterfaceOffsets)
            Range("interface offset type", pair.InterfaceTypeIndex, 1, types.Length);
        foreach (var spec in Binary.MethodSpecs)
        {
            Range("method specification", spec.MethodDefinitionIndex, 1, Metadata.Methods.Length);
            Optional("method class arguments", spec.ClassIndexIndex, Binary.GenericInstances.Length);
            Optional("method generic arguments", spec.MethodIndexIndex, Binary.GenericInstances.Length);
        }
    }

    private static void Optional(string name, int index, int total)
    {
        if (index != -1)
            Range(name, index, 1, total);
    }

    private static void Range(string name, int start, int count, int total)
    {
        if (count < 0 || (count != 0 && (start < 0 || start > total - count)))
            throw new InvalidDataException($"MORAX {name} range ({start}, {count}) exceeds its table of {total} records.");
    }
}
