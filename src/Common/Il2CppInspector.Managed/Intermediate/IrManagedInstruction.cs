using System.Collections.Immutable;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Intermediate;

/// <summary>Managed call dispatch semantics recovered from native direct, virtual, interface or delegate calls.</summary>
public enum IrManagedCallKind
{
    Static,
    DirectInstance,
    Virtual,
    Interface,
    DelegateInvoke,
}

/// <summary>Managed runtime type-testing semantics (`isinst` vs `castclass`).</summary>
public enum IrTypeCheckKind
{
    IsInst,
    CastClass,
}

/// <summary>Predefined CLR runtime exceptions raised by IL2CPP throw helpers without an explicit exception object operand.</summary>
public enum RuntimeExceptionKind
{
    NullReference,
    IndexOutOfRange,
    InvalidCast,
    DivideByZero,
    Overflow,
    ArrayTypeMismatch,
}

/// <summary>Classifies why a native operation remained unresolved after managed semantic recovery.</summary>
public enum IrUnresolvedReason
{
    UnresolvedMemoryAccess,
    UnresolvedGlobalAccess,
    AmbiguousSharedGenericCall,
    UnresolvedNativeCall,
    UnresolvedIndirectCall,
    UnresolvedFunctionReference,
    UnresolvedStorageOperation,
    EscapedStackFrame,
    UnresolvedTrap,
}

/// <summary>Loads a typed managed <c>null</c> reference (<c>ldnull</c>).</summary>
public sealed record IrNullConstant(ulong Address, TypeInfo ReferenceType, IrValue Result) : IrInstruction(Address);

/// <summary>Loads an interned managed string literal (<c>ldstr</c>).</summary>
public sealed record IrStringLiteral(ulong Address, string Value, IrValue Result) : IrInstruction(Address);

/// <summary>Loads a runtime type handle (<c>ldtoken</c>) or <see cref="System.Type"/> object (<c>typeof(T)</c>).</summary>
public sealed record IrTypeToken(ulong Address, TypeInfo TargetType, bool AsSystemType, IrValue Result) : IrInstruction(Address);

/// <summary>Loads a runtime method handle or function pointer token (<c>ldtoken</c> / <c>ldftn</c>).</summary>
public sealed record IrMethodToken(ulong Address, MethodBase Method, IrValue Result) : IrInstruction(Address);

/// <summary>Loads a runtime field handle token (<c>ldtoken</c>), such as for <c>RuntimeHelpers.InitializeArray</c>.</summary>
public sealed record IrFieldToken(ulong Address, FieldInfo Field, IrValue Result) : IrInstruction(Address);

/// <summary>Computes the managed <c>byref</c> address of a segregated stack local slot (<c>ldloca</c>).</summary>
public sealed record IrSlotAddress(ulong Address, int SlotIndex, TypeInfo SlotType, IrValue Result) : IrInstruction(Address);

/// <summary>Reads the value of a segregated stack local slot (<c>ldloc</c>).</summary>
public sealed record IrSlotLoad(ulong Address, int SlotIndex, TypeInfo SlotType, IrValue Result) : IrInstruction(Address);

/// <summary>Writes a value into a segregated stack local slot (<c>stloc</c>).</summary>
public sealed record IrSlotStore(ulong Address, int SlotIndex, TypeInfo SlotType, IrValue Value) : IrInstruction(Address);

/// <summary>Zero-initializes the value storage addressed by a managed <c>byref</c> pointer (<c>initobj</c>).</summary>
public sealed record IrInitValue(ulong Address, IrValue TargetAddress, TypeInfo ValueType) : IrInstruction(Address);

/// <summary>Fills a byte-addressable unmanaged memory range (<c>unaligned. 1; initblk</c>).</summary>
public sealed record IrMemoryFill(ulong Address, IrValue TargetAddress, IrValue ByteValue, IrValue ByteCount) : IrInstruction(Address);

/// <summary>Copies a raw byte range, preserving the original source bytes when the ranges overlap.</summary>
public sealed record IrMemoryCopy(ulong Address, IrValue TargetAddress, IrValue SourceAddress, IrValue ByteCount) : IrInstruction(Address);

/// <summary>Loads an instance field or nested value-type subfield chain from an object or <c>byref</c> receiver (<c>ldfld</c>).</summary>
public sealed record IrFieldLoad(ulong Address, IrValue Instance, ImmutableArray<FieldInfo> FieldChain, IrValue Result) : IrInstruction(Address);

/// <summary>Stores a value into an instance field or nested value-type subfield chain (<c>stfld</c>).</summary>
public sealed record IrFieldStore(ulong Address, IrValue Instance, ImmutableArray<FieldInfo> FieldChain, IrValue Value) : IrInstruction(Address);

/// <summary>Computes the managed <c>byref</c> interior address of an instance field chain (<c>ldflda</c>).</summary>
public sealed record IrFieldAddress(ulong Address, IrValue Instance, ImmutableArray<FieldInfo> FieldChain, IrValue Result) : IrInstruction(Address);

/// <summary>Loads a static field or nested value-type subfield of a static field (<c>ldsfld</c>).</summary>
public sealed record IrStaticFieldLoad(ulong Address, ImmutableArray<FieldInfo> FieldChain, IrValue Result) : IrInstruction(Address);

/// <summary>Stores a value into a static field or nested value-type subfield of a static field (<c>stsfld</c>).</summary>
public sealed record IrStaticFieldStore(ulong Address, ImmutableArray<FieldInfo> FieldChain, IrValue Value) : IrInstruction(Address);

/// <summary>Computes the managed <c>byref</c> address of a static field chain (<c>ldsflda</c>).</summary>
public sealed record IrStaticFieldAddress(ulong Address, ImmutableArray<FieldInfo> FieldChain, IrValue Result) : IrInstruction(Address);

/// <summary>Loads a value indirectly through a managed <c>byref</c> or pointer (<c>ldind.*</c> / <c>ldobj</c>).</summary>
public sealed record IrIndirectLoad(ulong Address, IrValue AddressOperand, TypeInfo ValueType, IrValue Result) : IrInstruction(Address);

/// <summary>Stores a value indirectly through a managed <c>byref</c> or pointer (<c>stind.*</c> / <c>stobj</c>).</summary>
public sealed record IrIndirectStore(ulong Address, IrValue AddressOperand, TypeInfo ValueType, IrValue Value) : IrInstruction(Address);

/// <summary>Offsets a managed byref or unmanaged pointer by bytes or elements, retaining the element size for open generic CIL emission.</summary>
public sealed record IrPointerOffset(
    ulong Address,
    IrValue Pointer,
    IrValue Offset,
    TypeInfo ElementType,
    bool InBytes,
    bool Subtract,
    IrValue Result,
    bool Unmanaged = false
) : IrInstruction(Address);

/// <summary>Allocates a single-dimensional or multi-dimensional managed array (<c>newarr</c> / array constructor).</summary>
public sealed record IrNewArray(ulong Address, TypeInfo ArrayType, ImmutableArray<IrValue> Lengths, IrValue Result) : IrInstruction(Address);

/// <summary>Reads the element count of a single-dimensional managed array (<c>ldlen</c>).</summary>
public sealed record IrArrayLength(ulong Address, IrValue Array, IrValue Result) : IrInstruction(Address);

/// <summary>Loads an element from a single-dimensional managed array (<c>ldelem.*</c> / <c>ldelem</c>).</summary>
public sealed record IrArrayLoad(ulong Address, IrValue Array, IrValue Index, TypeInfo ElementType, IrValue Result) : IrInstruction(Address);

/// <summary>Stores an element into a single-dimensional managed array (<c>stelem.*</c> / <c>stelem</c>).</summary>
public sealed record IrArrayStore(ulong Address, IrValue Array, IrValue Index, TypeInfo ElementType, IrValue Value) : IrInstruction(Address);

/// <summary>Computes the managed <c>byref</c> address of an element in a single-dimensional array (<c>ldelema</c>).</summary>
public sealed record IrArrayElementAddress(ulong Address, IrValue Array, IrValue Index, TypeInfo ElementType, IrValue Result)
    : IrInstruction(Address);

/// <summary>Allocates a managed reference-type instance, optionally fused with its instance constructor (<c>newobj</c>).</summary>
public sealed record IrNewObject(ulong Address, TypeInfo ObjectType, ConstructorInfo Constructor, ImmutableArray<IrValue> Arguments, IrValue Result)
    : IrInstruction(Address);

/// <summary>Constructs a managed delegate binding a target object and method (<c>ldftn</c> / <c>ldvirtftn</c> + <c>newobj</c>).</summary>
public sealed record IrNewDelegate(
    ulong Address,
    TypeInfo DelegateType,
    IrValue TargetObject,
    MethodBase TargetMethod,
    bool IsVirtualTarget,
    IrValue Result
) : IrInstruction(Address);

/// <summary>Boxes a value-type operand into a managed object reference (<c>box</c>).</summary>
public sealed record IrBox(ulong Address, TypeInfo ValueType, IrValue Value, IrValue Result) : IrInstruction(Address);

/// <summary>Unboxes a managed object into a value or <c>byref</c> interior pointer (<c>unbox.any</c> / <c>unbox</c>).</summary>
public sealed record IrUnbox(ulong Address, TypeInfo ValueType, IrValue Object, bool UnboxAny, IrValue Result) : IrInstruction(Address);

/// <summary>Tests or casts an object reference against a managed target type (<c>isinst</c> / <c>castclass</c>).</summary>
public sealed record IrTypeCheck(ulong Address, IrTypeCheckKind Kind, IrValue Object, TypeInfo TargetType, IrValue Result) : IrInstruction(Address);

/// <summary>Explicitly triggers static constructor initialization when not implied by an adjacent static access.</summary>
public sealed record IrRuntimeClassInit(ulong Address, TypeInfo TargetType) : IrInstruction(Address);

/// <summary>Invokes a managed method with hidden native ABI arguments stripped.</summary>
public sealed record IrManagedCall(
    ulong Address,
    IrManagedCallKind DispatchKind,
    MethodBase Method,
    IrValue? Receiver,
    ImmutableArray<IrValue> Arguments,
    IrValue? Result,
    bool IsTailCall
) : IrInstruction(Address);

/// <summary>Retains an unrecovered native instruction and its diagnostic to block complete CIL emission without dropping data flow.</summary>
public sealed record IrUnresolvedInstruction(
    ulong Address,
    IrUnresolvedReason Reason,
    string Diagnostic,
    IrInstruction OriginalInstruction,
    ImmutableArray<IrValue> Operands,
    ImmutableArray<IrValue> Results
) : IrInstruction(Address);

/// <summary>Throws a managed exception reference (<c>throw</c>).</summary>
public sealed record IrThrow(ulong Address, IrValue Exception) : IrTerminator(Address);

/// <summary>Throws a runtime-constructed CLR exception (such as <see cref="NullReferenceException"/>) from an IL2CPP throw helper.</summary>
public sealed record IrThrowRuntimeException(ulong Address, RuntimeExceptionKind Kind) : IrTerminator(Address);

/// <summary>Retains an unrecovered control-flow trap or native terminator and its diagnostic.</summary>
public sealed record IrUnresolvedTerminator(ulong Address, IrUnresolvedReason Reason, string Diagnostic, IrTerminator OriginalTerminator)
    : IrTerminator(Address);
