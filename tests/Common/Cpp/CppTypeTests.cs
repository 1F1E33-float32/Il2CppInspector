namespace Il2CppInspector.Tests.Common.Cpp
{
    internal static class CppTypeTests
    {
        internal static void Run(string clang = null)
        {
            var unionTypes = new CppTypeCollection(64);
            var unionA = unionTypes.Struct("A");
            unionA.AddField("a", unionTypes.GetType("int32_t"));
            var unionB = unionTypes.Struct("B");
            unionB.AddField("b", unionTypes.GetType("int32_t"));
            var union = unionTypes.Union("U");
            union.AddField("first", unionA);
            union.AddField("second", unionB);
            Check(
                union.Flattened["a"].OffsetBytes == 0 && union.Flattened["b"].OffsetBytes == 0,
                "Overlapping nested C++ layouts retain both fields when flattened"
            );
            var tail = unionTypes.Struct("Tail");
            tail.AddField("pointer", unionTypes.GetType("void *"));
            tail.AddField("byte", unionTypes.GetType("uint8_t"));
            Check(tail.SizeBytes == 16 && tail.Alignment == 8, "C++ structures include ABI tail padding");
            var inner = unionTypes.Struct("Inner");
            inner.AddField("byte", unionTypes.GetType("uint8_t"));
            inner.AddField("pointer", unionTypes.GetType("void *"));
            var outer = unionTypes.Struct("Outer");
            outer.AddField("byte", unionTypes.GetType("uint8_t"));
            outer.AddField("inner", inner);
            outer.AddField("tail", tail.AsArray(2));
            Check(
                outer["inner"].OffsetBytes == 8 && outer["tail"].OffsetBytes == 24 && outer.SizeBytes == 56,
                "Nested structures and arrays use complete sizes and maximum member alignment"
            );
            var bits = unionTypes.Struct("Bits");
            bits.AddField("bit", unionTypes.GetType("uint32_t"), bitfield: 1);
            Check(bits.SizeBytes == 4 && bits.Alignment == 4, "Bitfield containers preserve their storage-unit alignment");
            unionTypes.AddFromDeclarationText("struct Qualified\n{\nconst int32_t* pointee;\nint32_t* const pointer;\n};");
            var qualified = unionTypes.GetComplexType("Qualified");
            Check(
                qualified["pointee"].Type is CppPointerType { ElementType: CppConstType }
                    && qualified["pointer"].Type is CppConstType { ElementType: CppPointerType },
                "C++ parsing distinguishes const pointees from const pointers"
            );
            var unsigned = unionTypes.NewDefaultEnum("UnsignedNativeEnum");
            unsigned.AddField("AllBits", uint.MaxValue);
            Check(unsigned.UnderlyingType.Name == "uint32_t", "Default enums choose an unsigned int when their values require it");
            Check(
                CppFnPtrType.FromSignature(unionTypes, "void (*callback)(void)").Arguments.Count == 0,
                "A void parameter list is empty, not a void-valued argument"
            );
            unionTypes.AddFromDeclarationText("struct Qualifiers\n{\nunsigned int flags : 3;\nvolatile int value;\n};");
            var qualifiers = unionTypes.GetComplexType("Qualifiers");
            Check(
                qualifiers["flags"].Type.Name == "unsigned int" && qualifiers["value"].Type is CppVolatileType,
                "C++ parsing retains unsigned bitfield storage and volatile members"
            );
            var bitLayout = unionTypes.Struct("BitLayout");
            bitLayout.AddField("mantissa", unionTypes.GetType("uint32_t"), bitfield: 23);
            bitLayout.AddField("exponent", unionTypes.GetType("uint32_t"), bitfield: 8);
            bitLayout.AddField("sign", unionTypes.GetType("uint32_t"), bitfield: 1);
            Check(
                bitLayout["exponent"].Offset == 23 && bitLayout["sign"].Offset == 31 && bitLayout.SizeBytes == 4,
                "Adjacent bitfields pack inside one storage unit without per-member alignment"
            );
            bitLayout.AddField("next", unionTypes.GetType("uint32_t"), bitfield: 20);
            bitLayout.AddField("another", unionTypes.GetType("uint32_t"), bitfield: 20);
            Check(bitLayout["another"].Offset == 64, "Bitfields do not straddle an unpacked storage unit");
            foreach (var (wcharSize, tailOffset, size) in new[] { (16, 10, 12), (32, 16, 20) })
            {
                var wideTypes = new CppTypeCollection(64, 8, 32, wcharSize);
                wideTypes.AddFromDeclarationText("struct WideText\n{\nuint32_t prefix;\nwchar_t text[3];\nuint8_t tail;\n};");
                var wide = wideTypes.GetComplexType("WideText");
                Check(
                    wide["tail"].OffsetBytes == tailOffset && wide.SizeBytes == size,
                    $"{wcharSize}-bit wchar_t arrays preserve following field offsets and structure size"
                );
            }
            // Unity 6000.3: Class::FromTypeDefinition (0x1807C1520), Class::SetupFields (0x1808156A0),
            // Class::SetClassInitializationError (0x180817A20) and MetadataCache::Initialize (0x180819680).
            var unity6Headers = UnityHeaders.GetHeadersForVersion("6000.3.12f1");
            Check(unity6Headers.MetadataVersion.Major == 39, "Unity 6 patch releases select the newest applicable snapshot header");
            var unity6 = CppTypeCollection.FromUnityHeaders(unity6Headers);
            var runtimeClass = unity6.GetComplexType("Il2CppClass");
            var mergedClass = unity6.GetComplexType("Il2CppClass_Merged");
            Check(
                runtimeClass["initializationExceptionGCHandle"].Type.SizeBytes == 8
                    && runtimeClass["stack_slot_size"].OffsetBytes == 0xFC
                    && runtimeClass["vtable_count"].OffsetBytes == 0x12A
                    && runtimeClass["packingSize"].OffsetBytes == 0x134
                    && runtimeClass["vtable"].OffsetBytes == 0x138
                    && mergedClass.Flattened["vtable_count"].OffsetBytes == 0x12A,
                "Unity 6000.3 class layouts include pointer-sized GC handles and stack slot sizes"
            );
            var registration = unity6.GetComplexType("Il2CppCodeRegistration");
            Check(
                registration.SizeBytes == 0x88
                    && registration["unresolvedInstanceCallPointers"].OffsetBytes == 0x48
                    && registration["unresolvedStaticCallPointers"].OffsetBytes == 0x50
                    && registration["interopDataCount"].OffsetBytes == 0x58
                    && registration["codeGenModules"].OffsetBytes == 0x80,
                "Unity 6000.3 code registration includes all unresolved call pointer tables"
            );
            if (clang != null)
                VerifyCompilerLayouts(clang);
        }

        private static void VerifyCompilerLayouts(string clang)
        {
            var fixture = TestEnvironment.FixturePath("CppLayoutFixture.cpp");
            var types = new CppTypeCollection(64);
            var union = new CppRecordedLayoutType(
                24,
                node =>
                {
                    NativeLayoutAnalysisModel.Add(node, "wide", types.GetType("uint64_t").AsArray(3), 0);
                    NativeLayoutAnalysisModel.Add(node, "small", types.GetType("uint32_t"), 0);
                }
            )
            {
                Name = "RecordedUnion",
                AlignmentBytes = 8,
                ExplicitLayout = true,
            };
            var packed = new CppRecordedLayoutType(
                36,
                node =>
                {
                    NativeLayoutAnalysisModel.Add(node, "prefix", types.GetType("uint32_t").AsArray(3), 0);
                    NativeLayoutAnalysisModel.Add(node, "data", union, 12);
                }
            )
            {
                Name = "PackedContainer",
                AlignmentBytes = 4,
            };
            var directory = TestEnvironment.RepositoryPath("artifacts", "cpp-layout-tests");
            Directory.CreateDirectory(directory);
            var recordedFixture = Path.Combine(directory, "recorded.cpp");
            foreach (
                var (target, alignment) in new[]
                {
                    ("aarch64-linux-gnu", 8),
                    ("armv7-linux-gnueabihf", 8),
                    ("i686-linux-gnu", 4),
                    ("x86_64-pc-windows-msvc", 8),
                }
            )
            {
                types.GetType("uint64_t").AlignmentBytes = alignment;
                union.AlignmentBytes = alignment;
                File.WriteAllText(
                    recordedFixture,
                    "#include <stdint.h>\n"
                        + union
                        + packed
                        + $"static_assert(sizeof(RecordedUnion) == 24 && alignof(RecordedUnion) == {alignment});\n"
                        + "static_assert(sizeof(PackedContainer) == 36 && __builtin_offsetof(PackedContainer, data) == 12);\n"
                );
                var (exitCode, _, errors) = TestEnvironment.RunProcess(
                    clang,
                    [
                        "--target=" + target,
                        "-std=c++17",
                        "-ffreestanding",
                        "-fms-extensions",
                        "-fsyntax-only",
                        "-I" + TestEnvironment.RepositoryPath("src", "Common", "Il2CppInspector.Common"),
                        fixture,
                    ]
                );
                Check(exitCode == 0, $"clang verifies actual Unity header and nested/tail layouts for {target}: {errors}");
                var (recordedExitCode, _, recordedErrors) = TestEnvironment.RunProcess(
                    clang,
                    ["--target=" + target, "-std=c++17", "-ffreestanding", "-fms-extensions", "-fsyntax-only", recordedFixture]
                );
                Check(recordedExitCode == 0, $"clang preserves recorded union alignment inside a packed container for {target}: {recordedErrors}");
            }
        }
    }
}
