namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static byte[] AssembleWasmModule(
        byte[] initializedData,
        uint staticFieldsOff,
        uint threadStaticFieldsOff,
        uint cctorFinishedOff,
        uint instanceSizeOff,
        uint elementSizeOff,
        uint vtableOff,
        uint methodRgctxOff,
        uint strNullRefEx,
        uint strInvalidCastEx,
        bool internalCallFixture,
        bool directInternalCall,
        bool noreturnAcceptFieldToken,
        bool memoryMoveFixture,
        int classInitPattern,
        bool nativeCloneFixture
    )
    {
        // Function type signatures in section 1:
        //  0: () -> ()
        //  1: (i32) -> ()
        //  2: (i32) -> (i32)
        //  3: (i32, i32) -> ()
        //  4: (i32, i32) -> (i32)
        //  5: (i32, i32, i32) -> ()
        //  6: (i32, i32, i32) -> (i32)
        //  7: (i32, i32, i32, i32) -> ()
        //  8: (i32, i32, i32, i32) -> (i32)
        //  9: () -> (i32)
        var typeSection = Bytes(static w =>
        {
            U(w, 10);
            Sig(w, [], []); // 0
            Sig(w, [0x7F], []); // 1
            Sig(w, [0x7F], [0x7F]); // 2
            Sig(w, [0x7F, 0x7F], []); // 3
            Sig(w, [0x7F, 0x7F], [0x7F]); // 4
            Sig(w, [0x7F, 0x7F, 0x7F], []); // 5
            Sig(w, [0x7F, 0x7F, 0x7F], [0x7F]); // 6
            Sig(w, [0x7F, 0x7F, 0x7F, 0x7F], []); // 7
            Sig(w, [0x7F, 0x7F, 0x7F, 0x7F], [0x7F]); // 8
            Sig(w, [], [0x7F]); // 9
        });

        // Imports (0..2):
        var importSection = Bytes(static w =>
        {
            U(w, 3);
            ImportFunc(w, "env", "il2cpp_codegen_register", 5); // fn#0
            ImportFunc(w, "env", "__cxa_throw", 5); // fn#1
            ImportFunc(w, "env", "ext_unknown", 1); // fn#2
        });

        // Defined functions (3..39 => 37 functions):
        uint[] definedTypes =
        [
            1, //  3: InitMetaVoid (p0) -> ()
            2, //  4: InitMetaInline (p0) -> (i32)
            1, //  5: RuntimeClassInit (p0) -> ()
            2, //  6: ObjectNew (p0) -> (i32)
            4, //  7: SZArrayNew (p0, p1) -> (i32)
            6, //  8: MemoryCopy (dst, src, len) -> (i32)
            6, //  9: MemoryZero (dst, val, len) -> (i32)
            4, // 10: ValueBox (klass, dataPtr) -> (i32)
            2, // 11: ObjectUnbox (obj) -> (i32)
            4, // 12: IsInst (obj, klass) -> (i32)
            4, // 13: CastClass (obj, klass) -> (i32)
            2, // 14: GetTypeObject (typePtr) -> (i32)
            5, // 15: GcWriteBarrier (obj, dstPtr, val) -> ()
            6, // 16: InterfaceLookup (obj, ifaceKlass, slot) -> (i32)
            1, // 17: RaiseException (ex) -> ()
            0, // 18: RaiseNullRef () -> ()
            7, // 19: InvokerStub
            0, // 20: RegistrationInit
            5, // 21: Exception..ctor (this, msg, method) -> ()
            7, // 22: IntCallback..ctor (this, obj, methodPtr, method) -> ()
            6, // 23: IntCallback.Invoke (this, x, method) -> (i32)
            6, // 24: BaseWidget.Eval (this, x, method) -> (i32)
            5, // 25: Widget..ctor (this, count, method) -> ()
            6, // 26: Widget.Eval (this, x, method) -> (i32)
            6, // 27: Widget.Compute (this, x, method) -> (i32)
            3, // 28: Widget.AcceptFieldToken (handle, method) -> ()
            4, // 29: Widget.GuardStaticsAndTokens (delta, method) -> (i32)
            2, // 30: Widget.StandaloneClassInit (method) -> (i32)
            6, // 31: Widget.MutateFieldsAndBarriers (this, label, method) -> (i32)
            8, // 32: Widget.ConstructAndDispatch (baseW, compute, cb, method) -> (i32)
            8, // 33: Widget.ArraysBoxingCastsAndThrows (len, pairs, rawObj, method) -> (i32)
            7, // 34: Widget.MakePair (retBuf, x, y, method) -> ()
            6, // 35: Widget.SumPairViaStack (a, b, method) -> (i32)
            4, // 36: Widget.CallResolvedGeneric (v, method) -> (i32)
            4, // 37: Widget.CallAmbiguousGeneric (v, method) -> (i32)
            4, // 38: Widget.EscapedStackAndTrap (flag, method) -> (i32)
            4, // 39: GenericUtil.Identity_Shared (value, method) -> (i32)
            2, // 40: ThreadStaticDataGetData (offset) -> (i32)
            2, // 41: GetThreadStaticData (klass) -> (i32)
            6, // 42: il2cpp_array_new_full (klass, lengths, lowerBounds)
            4, // 43: wrapper supplying null lower bounds
        ];

        var funcSection = Bytes(w =>
        {
            U(w, (uint)definedTypes.Length);
            foreach (var t in definedTypes)
                U(w, t);
        });

        // Table 0: funcref, min 32
        var tableSection = new byte[] { 1, 0x70, 0, 32 };
        // Memory 0: 2 pages (128 KiB, covers 0x00000..0x1FFFF including BSS)
        var memorySection = new byte[] { 1, 0, 2 };
        // Global 0: mutable i32 __stack_pointer initialized to 0x1F000
        var globalSection = Bytes(w =>
        {
            U(w, 1);
            w.Write(new byte[] { 0x7F, 1, 0x41 });
            S(w, 0x1F000);
            w.Write((byte)0x0B);
        });

        var exportSection = Bytes(w =>
        {
            U(w, memoryMoveFixture ? 4u : 3u);
            if (memoryMoveFixture)
            {
                Name(w, "memmove");
                w.Write((byte)0);
                U(w, 8);
            }
            Name(w, "il2cpp_type_get_object");
            w.Write((byte)0);
            U(w, 14);
            Name(w, "il2cpp_init");
            w.Write((byte)0);
            U(w, 20);
            Name(w, "il2cpp_array_new_full");
            w.Write((byte)0);
            U(w, 42);
        });

        // Element segment mapping table slots 1..20 -> [fn#19, fn#21..fn#39]
        uint[] tableTargets = [19, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39];
        var elementSection = Bytes(w =>
        {
            U(w, 1);
            w.Write(new byte[] { 0, 0x41, 1, 0x0B });
            U(w, (uint)tableTargets.Length);
            foreach (var fn in tableTargets)
                U(w, fn);
        });

        var bodies = new List<byte[]>
        {
            // fn#3: InitMetaVoid (p0) -> () : if (*p0 & 1) { *p0 = *p0 >>u 29; }
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, 0);
                    I32Const(w, 1);
                    w.Write(new byte[] { 0x71, 0x04, 0x40 }); // and, if
                    LocalGet(w, 0);
                    LocalGet(w, 0);
                    Load32(w, 0);
                    I32Const(w, 29);
                    w.Write((byte)0x76); // shr_u
                    Store32(w, 0);
                    w.Write((byte)0x0B); // end
                }
            ),
            // fn#4: InitMetaInline (p0) -> (i32) : if (*p0 & 1) { *p0 = *p0 >>u 29; }; return *p0
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, 0);
                    I32Const(w, 1);
                    w.Write(new byte[] { 0x71, 0x04, 0x40 }); // and, if
                    LocalGet(w, 0);
                    LocalGet(w, 0);
                    Load32(w, 0);
                    I32Const(w, 29);
                    w.Write((byte)0x76); // shr_u
                    Store32(w, 0);
                    w.Write((byte)0x0B); // end
                    LocalGet(w, 0);
                    Load32(w, 0);
                }
            ),
            // fn#5: RuntimeClassInit (p0) -> () : if (*(p0 + cctorFinishedOff) == 0) { *(p0 + cctorFinishedOff) = 1; }
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, cctorFinishedOff);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 }); // eqz, if
                    LocalGet(w, 0);
                    I32Const(w, 1);
                    Store32(w, cctorFinishedOff);
                    w.Write((byte)0x0B);
                }
            ),
            // fn#6: ObjectNew (p0) -> (i32) : *(p0 + instanceSizeOff)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, instanceSizeOff);
                }
            ),
            // fn#7: SZArrayNew (p0, p1) -> (i32) : *(p0 + elementSizeOff) * p1 + 16
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, elementSizeOff);
                    LocalGet(w, 1);
                    w.Write((byte)0x6C); // mul
                    I32Const(w, 16);
                    w.Write((byte)0x6A); // add
                }
            ),
            // fn#8: MemoryCopy (dst, src, len) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    LocalGet(w, 2);
                    w.Write(new byte[] { 0xFC, 0x0A, 0x00, 0x00 });
                    LocalGet(w, 0);
                }
            ),
            // fn#9: MemoryZero (dst, val, len) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    LocalGet(w, 2);
                    w.Write(new byte[] { 0xFC, 0x0B, 0x00 });
                    LocalGet(w, 0);
                }
            ),
            // fn#10: ValueBox (klass, dataPtr) -> (i32)
            Code(
                [(1, 0x7F)],
                w =>
                {
                    LocalGet(w, 0);
                    Call(w, 6); // ObjectNew
                    LocalTee(w, 2);
                    I32Const(w, 8);
                    w.Write((byte)0x6A);
                    LocalGet(w, 1);
                    I32Const(w, 4);
                    Call(w, 8); // MemoryCopy
                    w.Write((byte)0x1A);
                    LocalGet(w, 2);
                }
            ),
            // fn#11: ObjectUnbox (obj) -> (i32) : obj + 8
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    I32Const(w, 8);
                    w.Write((byte)0x6A);
                }
            ),
            // fn#12: IsInst (obj, klass) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    w.Write(new byte[] { 0x04, 0x7F }); // if (result i32)
                    LocalGet(w, 0);
                    I32Const(w, 0);
                    LocalGet(w, 0);
                    Load32(w, 0);
                    LocalGet(w, 1);
                    w.Write(new byte[] { 0x46, 0x1B }); // eq, select
                    w.Write((byte)0x05); // else
                    I32Const(w, 0);
                    w.Write((byte)0x0B);
                }
            ),
            // fn#13: CastClass (obj, klass) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    w.Write(new byte[] { 0x04, 0x7F }); // if (result i32)
                    LocalGet(w, 0);
                    Load32(w, 0);
                    LocalGet(w, 1);
                    w.Write(new byte[] { 0x47, 0x04, 0x40 }); // ne, if
                    I32Const(w, (int)strInvalidCastEx);
                    Call(w, 17); // RaiseException
                    w.Write(new byte[] { 0x00, 0x0B }); // unreachable, end
                    LocalGet(w, 0);
                    w.Write((byte)0x05);
                    I32Const(w, 0);
                    w.Write((byte)0x0B);
                }
            ),
            // fn#14: GetTypeObject (typePtr) -> (i32)
            Code([], w => LocalGet(w, 0)),
            // fn#15: GcWriteBarrier (obj, dstPtr, val) -> () : *dstPtr = val
            Code(
                [],
                w =>
                {
                    LocalGet(w, 1);
                    LocalGet(w, 2);
                    Store32(w, 0);
                }
            ),
            // fn#16: InterfaceLookup (obj, ifaceKlass, slot) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, 0);
                    I32Const(w, 0);
                    LocalGet(w, 2);
                    I32Const(w, 8);
                    w.Write(new byte[] { 0x4D, 0x1B }); // le_u, select
                }
            ),
            // fn#17: RaiseException (ex) -> ()
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    I32Const(w, 0);
                    I32Const(w, 0);
                    Call(w, 1); // __cxa_throw
                    w.Write((byte)0x00); // unreachable
                }
            ),
            // fn#18: RaiseNullRef () -> ()
            Code(
                [],
                w =>
                {
                    I32Const(w, (int)strNullRefEx);
                    I32Const(w, 0);
                    I32Const(w, 0);
                    Call(w, 1); // __cxa_throw
                    w.Write((byte)0x00);
                }
            ),
            // fn#19: InvokerStub
            Code([], static _ => { }),
            // fn#20: RegistrationInit () -> () : call register(0x11300, 0x11400, 0x11500)
            Code(
                [],
                w =>
                {
                    I32Const(w, 0x11300);
                    I32Const(w, 0x11400);
                    I32Const(w, 0x11500);
                    Call(w, 0);
                }
            ),
            // fn#21: Exception..ctor (this, msg, method) -> ()
            Code([], static _ => { }),
            // fn#22: IntCallback..ctor (this, obj, methodPtr, method) -> ()
            Code([], static _ => { }),
            // fn#23: IntCallback.Invoke (this, x, method) -> (i32)
            Code([], w => LocalGet(w, 1)),
            // fn#24: BaseWidget.Eval (this, x, method) -> (i32)
            Code([], w => LocalGet(w, 1)),
            // fn#25: Widget..ctor (this, count, method) -> () : this.Count = count
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    Store32(w, 12);
                }
            ),
            // fn#26: Widget.Eval (this, x, method) -> (i32) : this.Count + x
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, 12);
                    LocalGet(w, 1);
                    w.Write((byte)0x6A);
                }
            ),
            // fn#27: Widget.Compute (this, x, method) -> (i32) : x * 2
            Code(
                [],
                w =>
                {
                    LocalGet(w, 1);
                    I32Const(w, 2);
                    w.Write((byte)0x6C);
                }
            ),
            // fn#28: Widget.AcceptFieldToken (handle, method) -> ()
            Code([], static _ => { }),
            // fn#29: Widget.GuardStaticsAndTokens (delta, method) -> (string):
            //   if (*(u8*)BssInitFlagA == 0) { InitMetaVoid(UsageTypeWidget); InitMetaVoid(UsageStringHello); *(u8*)BssInitFlagA = 1; }
            //   klass = *UsageTypeWidget;
            //   if (*(klass + cctorFinishedOff) == 0) RuntimeClassInit(klass);
            //   statics = *(klass + staticFieldsOff);
            //   *(statics + 0) = *(statics + 0) + delta;
            //   AcceptFieldToken(*UsageFieldWidgetSharedTotal, 0);
            //   return InitMetaInline(UsageStringHello);
            Code(
                [(2, 0x7F)],
                w =>
                {
                    I32Const(w, (int)BssInitFlagA);
                    Load8U(w, 0);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 }); // if (*flag == 0)
                    I32Const(w, (int)UsageTypeWidget);
                    Call(w, 3);
                    I32Const(w, (int)UsageStringHello);
                    Call(w, 3);
                    I32Const(w, (int)BssInitFlagA);
                    I32Const(w, 1);
                    Store8(w, 0);
                    w.Write((byte)0x0B);

                    I32Const(w, (int)UsageTypeWidget);
                    Load32(w, 0);
                    LocalTee(w, 2);
                    Load32(w, cctorFinishedOff);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 }); // if (!cctor_finished)
                    LocalGet(w, 2);
                    Call(w, 5); // RuntimeClassInit
                    w.Write((byte)0x0B);

                    LocalGet(w, 2);
                    Load32(w, staticFieldsOff);
                    LocalTee(w, 3);
                    LocalGet(w, 3);
                    Load32(w, 0);
                    LocalGet(w, 0); // delta
                    w.Write((byte)0x6A);
                    Store32(w, 0);

                    I32Const(w, (int)UsageFieldWidgetSharedTotal);
                    Load32(w, 0);
                    I32Const(w, 0);
                    Call(w, 28); // AcceptFieldToken

                    I32Const(w, (int)UsageStringHello);
                    Call(w, 4); // InitMetaInline -> StringLiteral
                }
            ),
            // fn#30: Widget.StandaloneClassInit (method) -> (int):
            //   klass = *UsageTypeWidget;
            //   if (*(klass + cctorFinishedOff) == 0) RuntimeClassInit(klass);
            //   return 1;  (No static member access follows -> IrRuntimeClassInit MUST be preserved!)
            Code(
                [(1, 0x7F)],
                w =>
                {
                    I32Const(w, (int)UsageTypeWidget);
                    Load32(w, 0);
                    LocalTee(w, 1);
                    Load32(w, cctorFinishedOff);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 });
                    LocalGet(w, 1);
                    Call(w, 5);
                    w.Write((byte)0x0B);
                    I32Const(w, 1);
                }
            ),
            // fn#31: Widget.MutateFieldsAndBarriers (this, label, method) -> (int):
            //   *(i64*)(this + 12) = 0L;   // Coalesced zero store clearing Count (+12) and Label (+16)!
            //   GcWriteBarrier(this, this + 16, label);
            //   this.Coords.Y (+24) = this.BaseId (+8) + 10;
            //   return this.Coords.Y (+24);
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    w.Write(new byte[] { 0x42, 0x00 }); // i64.const 0
                    Store64(w, 12);

                    LocalGet(w, 0);
                    LocalGet(w, 0);
                    I32Const(w, 16);
                    w.Write((byte)0x6A);
                    LocalGet(w, 1);
                    Call(w, 15); // GcWriteBarrier

                    LocalGet(w, 0);
                    LocalGet(w, 0);
                    Load32(w, 8); // BaseWidget.BaseId
                    I32Const(w, 10);
                    w.Write((byte)0x6A);
                    Store32(w, 24); // Widget.Coords.Y (20 + 4)

                    LocalGet(w, 0);
                    Load32(w, 24);
                }
            ),
            // fn#32: Widget.ConstructAndDispatch (baseW, compute, cb, method) -> (int):
            //   w = ObjectNew(*UsageTypeWidget); Widget..ctor(w, 42, 0);
            //   del = ObjectNew(*UsageTypeIntCallback); IntCallback..ctor(del, w, *UsageMethodWidgetEval, 0);
            //   vRes = (*(baseW->klass + vtableOff))(baseW, 7, *(baseW->klass + vtableOff + 4));
            //   vid = InterfaceLookup(compute, *UsageTypeICompute, 0);
            //   iRes = (*(vid + 0))(compute, vRes, *(vid + 4));
            //   return IntCallback.Invoke(del, iRes, 0);
            Code(
                [(4, 0x7F)],
                w =>
                {
                    // w = new Widget(42)
                    I32Const(w, (int)UsageTypeWidget);
                    Load32(w, 0);
                    Call(w, 6);
                    LocalTee(w, 4);
                    I32Const(w, 42);
                    I32Const(w, 0);
                    Call(w, 25); // Widget..ctor

                    // del = new IntCallback(w, Widget.Eval)
                    I32Const(w, (int)UsageTypeIntCallback);
                    Load32(w, 0);
                    Call(w, 6);
                    LocalTee(w, 5);
                    LocalGet(w, 4);
                    I32Const(w, (int)UsageMethodWidgetEval);
                    Load32(w, 0);
                    I32Const(w, 0);
                    Call(w, 22); // IntCallback..ctor

                    // vRes = baseW.Eval(7) via vtable slot 0
                    LocalGet(w, 0);
                    Load32(w, 0);
                    LocalSet(w, 6); // klass
                    LocalGet(w, 0); // arg0 = baseW
                    I32Const(w, 7); // arg1 = 7
                    LocalGet(w, 6);
                    Load32(w, vtableOff + 4); // arg2 = methodInfo
                    LocalGet(w, 6);
                    Load32(w, vtableOff); // callee table slot
                    w.Write(new byte[] { 0x11, 0x06, 0x00 }); // call_indirect (type 6: (i32,i32,i32)->i32)
                    LocalSet(w, 7);

                    // iRes = compute.Compute(vRes) via InterfaceLookup
                    LocalGet(w, 1);
                    I32Const(w, (int)UsageTypeICompute);
                    Load32(w, 0);
                    I32Const(w, 0);
                    Call(w, 16); // InterfaceLookup -> vid
                    LocalSet(w, 6);

                    LocalGet(w, 1); // compute
                    LocalGet(w, 7); // vRes
                    LocalGet(w, 6);
                    Load32(w, 4); // vid->method
                    LocalGet(w, 6);
                    Load32(w, 0); // vid->methodPtr
                    w.Write(new byte[] { 0x11, 0x06, 0x00 }); // call_indirect
                    LocalSet(w, 7);

                    // return del.Invoke(iRes)
                    LocalGet(w, 5);
                    LocalGet(w, 7);
                    I32Const(w, 0);
                    Call(w, 23);
                }
            ),
            // fn#33: Widget.ArraysBoxingCastsAndThrows (len, pairs, rawObj, method) -> (System.Type):
            //   if (pairs == 0) { RaiseNullRef(); unreachable; }
            //   arr = SZArrayNew(*UsageTypeIntArray, len);
            //   arr[0] = arr.Length + pairs[1].Y;
            //   sp = __stack_pointer - 16; __stack_pointer = sp;
            //   *(sp + 12) = arr[0];
            //   boxed = ValueBox(*BssUnindexedIntClass, sp + 12);
            //   checkedBox = CastClass(IsInst(rawObj, *UsageTypeInt32), *UsageTypeInt32);
            //   unboxedVal = *(ObjectUnbox(checkedBox));
            //   if (unboxedVal < 0) { ex = ObjectNew(*UsageTypeException); Exception..ctor(ex, null, 0); RaiseException(ex); unreachable; }
            //   __stack_pointer = sp + 16;
            //   return GetTypeObject(*UsageIl2CppTypeWidget);
            Code(
                [(5, 0x7F)],
                w =>
                {
                    // Shadow stack prologue
                    w.Write(new byte[] { 0x23, 0x00 }); // global.get 0
                    LocalTee(w, 4);
                    I32Const(w, 16);
                    w.Write((byte)0x6B);
                    LocalTee(w, 5);
                    w.Write(new byte[] { 0x24, 0x00 }); // global.set 0

                    // if (pairs == 0) RaiseNullRef()
                    LocalGet(w, 1);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 });
                    Call(w, 18);
                    w.Write(new byte[] { 0x00, 0x0B });

                    // arr = new int[len]
                    I32Const(w, (int)UsageTypeIntArray);
                    Load32(w, 0);
                    LocalGet(w, 0);
                    Call(w, 7); // SZArrayNew
                    LocalSet(w, 6);

                    // arr[len - 1] = arr.Length + pairs[len].Y
                    // Index is runtime `local 0` so scaled array addressing (arr + 16 + idx*4, pairs + 16 + idx*8 + 4) is exercised!
                    LocalGet(w, 6);
                    LocalGet(w, 0);
                    I32Const(w, 2);
                    w.Write((byte)0x74); // idx << 2
                    w.Write((byte)0x6A); // arr + idx*4
                    LocalGet(w, 6);
                    Load32(w, 12); // arr.Length
                    LocalGet(w, 1);
                    LocalGet(w, 0);
                    I32Const(w, 3);
                    w.Write((byte)0x74); // idx << 3 (stride 8 for InnerPair)
                    w.Write((byte)0x6A);
                    Load32(w, 20); // 16 (ArrayHeaderSize) + 4 (InnerPair.Y)
                    w.Write((byte)0x6A);
                    Store32(w, 16); // store at +16 (ArrayHeaderSize)

                    // *(sp + 12) = *(arr + idx*4 + 16); boxed = ValueBox(*BssUnindexedIntClass, sp + 12)
                    LocalGet(w, 5);
                    LocalGet(w, 6);
                    LocalGet(w, 0);
                    I32Const(w, 2);
                    w.Write((byte)0x74);
                    w.Write((byte)0x6A);
                    Load32(w, 16);
                    Store32(w, 12);

                    I32Const(w, (int)BssUnindexedIntClass);
                    Load32(w, 0);
                    LocalGet(w, 5);
                    I32Const(w, 12);
                    w.Write((byte)0x6A);
                    Call(w, 10); // ValueBox
                    w.Write((byte)0x1A); // drop boxed

                    // checkedBox = CastClass(IsInst(rawObj, Int32), Int32); unboxed = *ObjectUnbox(checkedBox)
                    LocalGet(w, 2);
                    I32Const(w, (int)UsageTypeInt32);
                    Load32(w, 0);
                    Call(w, 12); // IsInst
                    I32Const(w, (int)UsageTypeInt32);
                    Load32(w, 0);
                    Call(w, 13); // CastClass
                    Call(w, 11); // ObjectUnbox
                    Load32(w, 0);
                    I32Const(w, 0);
                    w.Write(new byte[] { 0x46, 0x04, 0x40 }); // if (unboxed == 0) { throw new Exception(null); }
                    I32Const(w, (int)UsageTypeException);
                    Load32(w, 0);
                    Call(w, 6); // ObjectNew
                    LocalTee(w, 7);
                    I32Const(w, 0); // null message
                    I32Const(w, 0);
                    Call(w, 21); // Exception..ctor
                    LocalGet(w, 7);
                    Call(w, 17); // RaiseException
                    w.Write(new byte[] { 0x00, 0x0B });

                    // Shadow stack epilogue + typeof(Widget)
                    LocalGet(w, 4);
                    w.Write(new byte[] { 0x24, 0x00 }); // global.set 0
                    I32Const(w, (int)UsageIl2CppTypeWidget);
                    Load32(w, 0);
                    Call(w, 14); // GetTypeObject
                }
            ),
            // fn#34: Widget.MakePair (retBuf, x, y, method) -> () : retBuf->X = x; retBuf->Y = y;
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    Store32(w, 0);
                    LocalGet(w, 0);
                    LocalGet(w, 2);
                    Store32(w, 4);
                }
            ),
            // fn#35: Widget.SumPairViaStack (a, b, method) -> (int):
            //   sp = __stack_pointer - 16; __stack_pointer = sp;
            //   MemoryZero(sp, 0, 8);
            //   MakePair(sp, a, b, 0);
            //   res = *(sp + 0) + *(sp + 4);
            //   __stack_pointer = sp + 16;
            //   return res;
            Code(
                [(3, 0x7F)],
                w =>
                {
                    w.Write(new byte[] { 0x23, 0x00 });
                    LocalTee(w, 3);
                    I32Const(w, 16);
                    w.Write((byte)0x6B);
                    LocalTee(w, 4);
                    w.Write(new byte[] { 0x24, 0x00 });

                    LocalGet(w, 4);
                    I32Const(w, 0);
                    I32Const(w, 8);
                    Call(w, 9); // MemoryZero
                    w.Write((byte)0x1A);

                    LocalGet(w, 4);
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    I32Const(w, 0);
                    Call(w, 34); // MakePair

                    LocalGet(w, 4);
                    Load32(w, 0);
                    LocalGet(w, 4);
                    Load32(w, 4);
                    w.Write((byte)0x6A);
                    LocalSet(w, 5);

                    LocalGet(w, 3);
                    w.Write(new byte[] { 0x24, 0x00 });
                    LocalGet(w, 5);
                }
            ),
            // fn#36: Widget.CallResolvedGeneric (v, method) -> (int):
            //   return Identity_Shared(v, *UsageMethodGenericInt);
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    I32Const(w, (int)UsageMethodGenericInt);
                    Load32(w, 0);
                    Call(w, 39);
                }
            ),
            // fn#37: Widget.CallAmbiguousGeneric (v, method) -> (int):
            //   return Identity_Shared(v, 0);  // Null MethodInfo* -> ambiguous shared generic call!
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    I32Const(w, 0);
                    Call(w, 39);
                }
            ),
            // fn#38: Widget.EscapedStackAndTrap (flag, method) -> (int):
            //   sp = __stack_pointer - 16; __stack_pointer = sp;
            //   if (flag == 0) unreachable;
            //   ext_unknown(sp);  // Escapes shadow stack pointer!
            //   __stack_pointer = sp + 16;
            //   return flag;
            Code(
                [(2, 0x7F)],
                w =>
                {
                    w.Write(new byte[] { 0x23, 0x00 });
                    LocalTee(w, 2);
                    I32Const(w, 16);
                    w.Write((byte)0x6B);
                    LocalTee(w, 3);
                    w.Write(new byte[] { 0x24, 0x00 });

                    LocalGet(w, 0);
                    w.Write(new byte[] { 0x45, 0x04, 0x40, 0x00, 0x0B }); // if (flag == 0) unreachable

                    LocalGet(w, 3);
                    Call(w, 2); // ext_unknown(sp)

                    LocalGet(w, 2);
                    w.Write(new byte[] { 0x24, 0x00 });
                    LocalGet(w, 0);
                }
            ),
            // fn#39: GenericUtil.Identity_Shared (value, method) -> (int):
            //   klass = *(*(method + methodRgctxOff) + 0);
            //   if (*(klass + cctorFinishedOff) == 0) RuntimeClassInit(klass);
            //   return value;
            Code(
                [(1, 0x7F)],
                w =>
                {
                    LocalGet(w, 1);
                    Load32(w, methodRgctxOff);
                    Load32(w, 0); // rgctx[0] -> T class
                    LocalTee(w, 2);
                    Load32(w, cctorFinishedOff);
                    w.Write(new byte[] { 0x45, 0x04, 0x40 });
                    LocalGet(w, 2);
                    Call(w, 5); // RuntimeClassInit(T)
                    w.Write((byte)0x0B);
                    LocalGet(w, 0);
                }
            ),
            // fn#40: ThreadStaticDataGetData (offset) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    I32Const(w, 0x18800);
                    w.Write((byte)0x6A);
                }
            ),
            // fn#41: GetThreadStaticData (klass) -> (i32)
            Code(
                [],
                w =>
                {
                    LocalGet(w, 0);
                    Load32(w, threadStaticFieldsOff);
                    Call(w, 40);
                }
            ),
            Code([], static w => I32Const(w, 0)),
            Code(
                [],
                static w =>
                {
                    LocalGet(w, 0);
                    LocalGet(w, 1);
                    I32Const(w, 0);
                    Call(w, 42);
                }
            ),
        };

        if (nativeCloneFixture)
        {
            definedTypes = [.. definedTypes, 4];
            bodies.Add(
                Code(
                    [],
                    static w =>
                    {
                        LocalGet(w, 0);
                        Load32(w, 12);
                        LocalGet(w, 1);
                        w.Write((byte)0x6A);
                    }
                )
            );
            funcSection = Bytes(w =>
            {
                U(w, (uint)definedTypes.Length);
                foreach (var type in definedTypes)
                    U(w, type);
            });
        }
        if (classInitPattern is 3 or 4)
        {
            definedTypes = [.. definedTypes, 1];
            bodies.Add(
                Code(
                    [],
                    w =>
                    {
                        LocalGet(w, 0);
                        Load32(w, cctorFinishedOff);
                        w.Write(new byte[] { 0x45, 0x04, 0x40 });
                        if (classInitPattern == 3)
                            LocalGet(w, 0);
                        else
                            I32Const(w, 0);
                        Call(w, 5);
                        w.Write((byte)0x0B);
                    }
                )
            );
            funcSection = Bytes(w =>
            {
                U(w, (uint)definedTypes.Length);
                foreach (var type in definedTypes)
                    U(w, type);
            });
        }
        if (classInitPattern is 1 or 2)
            bodies[5 - 3] = Code(
                [],
                w =>
                {
                    if (classInitPattern == 1)
                    {
                        LocalGet(w, 0);
                        I32Const(w, 77);
                        Store32(w, 0);
                        I32Const(w, (int)UsageTypeWidget);
                        Load32(w, 0);
                    }
                    else
                        LocalGet(w, 0);
                    Load32(w, cctorFinishedOff);
                    w.Write((byte)0x1A);
                }
            );
        if (classInitPattern == 5)
        {
            definedTypes = [.. definedTypes, 4];
            bodies.Add(
                Code(
                    [],
                    w =>
                    {
                        LocalGet(w, 0);
                        Load32(w, staticFieldsOff);
                        Load32(w, 0);
                        LocalGet(w, 1);
                        w.Write((byte)0x6A);
                    }
                )
            );
            funcSection = Bytes(w =>
            {
                U(w, (uint)definedTypes.Length);
                foreach (var type in definedTypes)
                    U(w, type);
            });
        }

        if (noreturnAcceptFieldToken)
            bodies[28 - 3] = Code(
                [],
                w =>
                {
                    Call(w, 18);
                    w.Write((byte)0x00);
                }
            );

        if (internalCallFixture)
            bodies[30 - 3] = Code(
                [(1, 0x7F)],
                w =>
                {
                    I32Const(w, 0x18400);
                    Load32(w, 0);
                    LocalTee(w, 1);
                    w.Write(new byte[] { 0x04, 0x7F });
                    LocalGet(w, 1);
                    w.Write((byte)0x05);
                    I32Const(w, 0x18400);
                    I32Const(w, 0x10160);
                    Call(w, 4);
                    LocalTee(w, 1);
                    Store32(w, 0);
                    LocalGet(w, 1);
                    w.Write((byte)0x0B);
                    w.Write(new byte[] { 0x11, 0x09, 0x00 });
                }
            );

        if (directInternalCall)
        {
            bodies[30 - 3] = Code([], w => Call(w, 18));
            bodies[18 - 3] = Code(
                [],
                w =>
                {
                    w.Write((byte)0x00);
                }
            );
            definedTypes[18 - 3] = 9;
            funcSection = Bytes(w =>
            {
                U(w, (uint)definedTypes.Length);
                foreach (var t in definedTypes)
                    U(w, t);
            });
        }

        var codeSection = Bytes(w =>
        {
            U(w, (uint)bodies.Count);
            foreach (var b in bodies)
            {
                U(w, (uint)b.Length);
                w.Write(b);
            }
        });

        var dataSection = Bytes(w =>
        {
            U(w, 1);
            w.Write(new byte[] { 0, 0x41 });
            S(w, (int)DataBase);
            w.Write((byte)0x0B);
            U(w, (uint)initializedData.Length);
            w.Write(initializedData);
        });

        return Bytes(w =>
        {
            w.Write(new byte[] { 0, 0x61, 0x73, 0x6D, 1, 0, 0, 0 });
            foreach (
                var (id, sec) in new (byte, byte[])[]
                {
                    (1, typeSection),
                    (2, importSection),
                    (3, funcSection),
                    (4, tableSection),
                    (5, memorySection),
                    (6, globalSection),
                    (7, exportSection),
                    (9, elementSection),
                    (10, codeSection),
                    (11, dataSection),
                }
            )
            {
                w.Write(id);
                U(w, (uint)sec.Length);
                w.Write(sec);
            }
        });
    }

    private static byte[] Code((uint Count, byte Type)[] locals, Action<BinaryWriter> emit) =>
        Bytes(w =>
        {
            U(w, (uint)locals.Length);
            foreach (var (count, type) in locals)
            {
                U(w, count);
                w.Write(type);
            }
            emit(w);
            w.Write((byte)0x0B);
        });

    private static void Sig(BinaryWriter w, byte[] parameters, byte[] results)
    {
        w.Write((byte)0x60);
        U(w, (uint)parameters.Length);
        w.Write(parameters);
        U(w, (uint)results.Length);
        w.Write(results);
    }

    private static void ImportFunc(BinaryWriter w, string mod, string name, uint sigIdx)
    {
        Name(w, mod);
        Name(w, name);
        w.Write((byte)0);
        U(w, sigIdx);
    }

    private static void LocalGet(BinaryWriter w, uint idx)
    {
        w.Write((byte)0x20);
        U(w, idx);
    }

    private static void LocalSet(BinaryWriter w, uint idx)
    {
        w.Write((byte)0x21);
        U(w, idx);
    }

    private static void LocalTee(BinaryWriter w, uint idx)
    {
        w.Write((byte)0x22);
        U(w, idx);
    }

    private static void I32Const(BinaryWriter w, int val)
    {
        w.Write((byte)0x41);
        S(w, val);
    }

    private static void Call(BinaryWriter w, uint fnIdx)
    {
        w.Write((byte)0x10);
        U(w, fnIdx);
    }

    private static void Load32(BinaryWriter w, uint offset)
    {
        w.Write(new byte[] { 0x28, 0x02 });
        U(w, offset);
    }

    private static void Load8U(BinaryWriter w, uint offset)
    {
        w.Write(new byte[] { 0x2D, 0x00 });
        U(w, offset);
    }

    private static void Store32(BinaryWriter w, uint offset)
    {
        w.Write(new byte[] { 0x36, 0x02 });
        U(w, offset);
    }

    private static void Store64(BinaryWriter w, uint offset)
    {
        w.Write(new byte[] { 0x37, 0x03 });
        U(w, offset);
    }

    private static void Store8(BinaryWriter w, uint offset)
    {
        w.Write(new byte[] { 0x3A, 0x00 });
        U(w, offset);
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        write(writer);
        return stream.ToArray();
    }

    private static void Name(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        U(w, (uint)bytes.Length);
        w.Write(bytes);
    }

    private static void U(BinaryWriter w, uint value)
    {
        do
        {
            var part = (byte)(value & 0x7F);
            value >>= 7;
            w.Write(value == 0 ? part : (byte)(part | 0x80));
        } while (value != 0);
    }

    private static void S(BinaryWriter w, int value)
    {
        var more = true;
        while (more)
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            var signBit = (b & 0x40) != 0;
            if ((value == 0 && !signBit) || (value == -1 && signBit))
                more = false;
            else
                b |= 0x80;
            w.Write(b);
        }
    }
}
