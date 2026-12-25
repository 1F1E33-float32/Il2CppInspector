using Cecil = Mono.Cecil;

namespace Il2CppInspector.Tests.Plugin;

// Every game plugin runs the same checks against its local sample directory.
internal static class GameSampleTests
{
    // Decoded table sizes and runtime layouts measured on the shipped samples. Field storage and
    // constructed generic layouts are also checked below. A null baseline prints the measured values.
    // Multiple lines record independent snapshots for plugins supporting more than one game version.
    private static readonly Dictionary<string, (string Binary, string Baseline)> Samples = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ABC_CN_Windows_0.75.2"] = (
            "GameAssembly.dll",
            "types=30988 methods=221780 fields=147223 params=188602 literals=33254 typeRefs=116105 methodSpecs=279786 usages=135812 attributes=0 Il2CppClass=0x138 Il2CppClass.static_fields=0xD0 Il2CppClass.vtable_count=0x10A MethodInfo=0x40 MethodInfo.flags=0x32 Il2CppCodeRegistration=0x1 Il2CppMetadataRegistration=0x1"
        ),
        ["Arknights_CN_Windows_2.7.91"] = (
            "GameAssembly.dll",
            "types=51811 methods=326501 fields=380278 params=285223 literals=38145 typeRefs=133233 methodSpecs=310291 usages=200130 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x126 MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80"
        ),
        ["AzurPromilia_xx_Windows_x.x.x"] = (
            "GameAssembly.dll",
            "types=52660 methods=435369 fields=291206 params=383754 literals=87088 typeRefs=160602 methodSpecs=789750 usages=498448 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x126 MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80"
        ),
        ["BH3_CN_Windows_9.1.0"] = (
            "UserAssembly.dll",
            "types=77799 methods=561798 fields=362445 params=460434 literals=104856 typeRefs=469900 methodSpecs=251755 usages=348209 attributes=41122 Il2CppClass=0xD8 Il2CppClass.static_fields=0x30 Il2CppClass.vtable_count=0xCE MethodInfo=0x40 MethodInfo.flags=0x30 Il2CppCodeRegistration=0x98 Il2CppMetadataRegistration=0xA8"
        ),
        // 0x7947CD8 (VGAME 0.1.32.5) checks the 0x148-byte container header and decrypts its payload through the block routine at 0x794E6AC.
        ["CODEPHIL_xx_Android_x.x.x"] = (
            "libil2cpp.so",
            "types=46199 methods=372874 fields=248516 params=398200 literals=62362 typeRefs=187934 methodSpecs=505126 usages=399466 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80"
        ),
        ["Cy_JP_Windows_x.x.x"] = (
            "GameAssembly.dll",
            """
            types=36207 methods=460513 fields=210293 params=334893 literals=34384 typeRefs=97468 methodSpecs=200242 usages=148047 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            types=33829 methods=438125 fields=200288 params=301865 literals=29258 typeRefs=92707 methodSpecs=193327 usages=135535 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            types=56802 methods=353832 fields=275245 params=321692 literals=52776 typeRefs=143621 methodSpecs=257342 usages=219686 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            types=56835 methods=354090 fields=275499 params=321902 literals=52815 typeRefs=143677 methodSpecs=257389 usages=219795 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            """
        ),
        ["Endfield_CN_Windows_1.6.3"] = (
            "GameAssembly.dll",
            "types=91478 methods=574771 fields=323675 params=789641 literals=52412 typeRefs=251351 methodSpecs=665889 usages=312697 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x126 MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80"
        ),
        ["Generic_xx_All_x.x.x"] = ("GameAssembly.dll", null),
        ["Genshin_CN_Windows_7.1.0"] = (
            "YuanShen.exe",
            "types=88902 methods=733442 fields=440172 params=548400 literals=86108 typeRefs=683568 methodSpecs=570843 usages=378720 attributes=74864 Il2CppClass=0xD8 Il2CppClass.static_fields=0x78 Il2CppClass.vtable_count=0xBE MethodInfo=0x38 MethodInfo.flags=0x28 Il2CppCodeRegistration=0xA8 Il2CppMetadataRegistration=0x108"
        ),
        ["Genshin_CN_Windows_7.2.0"] = (
            "YuanShen.exe",
            "types=89746 methods=741021 fields=445462 params=555919 literals=87252 typeRefs=690935 methodSpecs=581626 usages=383821 attributes=75885 Il2CppClass=0xD8 Il2CppClass.static_fields=0x38 Il2CppClass.vtable_count=0xBE MethodInfo=0x38 MethodInfo.flags=0x2C Il2CppCodeRegistration=0xA8 Il2CppMetadataRegistration=0x100"
        ),
        ["HSR_CN_Windows_4.8.51"] = (
            "GameAssembly.dll",
            "types=99618 methods=890400 fields=453854 params=806635 literals=156257 typeRefs=898805 methodSpecs=1051800 usages=738271 attributes=621303 Il2CppClass=0xC0 Il2CppClass.static_fields=0x88 Il2CppClass.vtable_count=0xB0 MethodInfo=0x1 MethodInfo.flags=none Il2CppCodeRegistration=0xB0 Il2CppMetadataRegistration=0x88"
        ),
        ["HSR_CN_Windows_4.6.51"] = ("GameAssembly.dll", null),
        ["HSR_OS_Windows_4.6.0"] = ("GameAssembly.dll", null),
        ["HYG_CN_Windows_1.0.0"] = (
            "GameAssembly.dll",
            "types=61782 methods=534040 fields=247048 params=486914 literals=78712 typeRefs=259373 methodSpecs=655417 usages=294041 attributes=0 Il2CppClass=0x138 Il2CppClass.static_fields=0x30 Il2CppClass.vtable_count=0x1A MethodInfo=0x40 MethodInfo.flags=0x32 Il2CppCodeRegistration=0x1 Il2CppMetadataRegistration=0x1"
        ),
        ["HYG_OS_Windows_1.0.0"] = (
            "GameAssembly.dll",
            "types=61782 methods=534040 fields=247048 params=486914 literals=78712 typeRefs=259373 methodSpecs=655417 usages=294041 attributes=0 Il2CppClass=0x138 Il2CppClass.static_fields=0x38 Il2CppClass.vtable_count=0x18 MethodInfo=0x40 MethodInfo.flags=0x32 Il2CppCodeRegistration=0x1 Il2CppMetadataRegistration=0x1"
        ),
        // 0x2472398 / 0x253E468 retain keyed metadata; 0x253E0B0 / 0x25AF024 introduce compact classes / methods.
        ["LAD_xx_Android_x.x.x"] = (
            "libil2cpp.so",
            """
            types=45515 methods=314124 fields=179776 params=402106 literals=62223 typeRefs=125923 methodSpecs=112354 usages=225701 attributes=0 Il2CppClass=0x320 Il2CppClass.static_fields=0xB0 Il2CppClass.vtable_count=0x10E MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80
            types=46211 methods=320143 fields=183872 params=412292 literals=63598 typeRefs=127973 methodSpecs=114526 usages=231051 attributes=0 Il2CppClass=0x2B8 Il2CppClass.static_fields=0x80 Il2CppClass.vtable_count=none MethodInfo=0x40 MethodInfo.flags=none Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80
            """
        ),
        ["LimbusCompany_OS_Windows_1.119.1"] = (
            "GameAssembly.dll",
            "types=52822 methods=331647 fields=218052 params=387213 literals=39569 typeRefs=126900 methodSpecs=372767 usages=147606 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80"
        ),
        // MetadataLoader::LoadMetadataFile 0x24034D0 / 0x28A730C retains stock records after descriptor normalization.
        ["LostSword_OS_Android_x.x.x"] = (
            "libil2cpp.so",
            """
            types=16580 methods=121689 fields=81905 params=112176 literals=37409 typeRefs=44397 methodSpecs=177031 usages=81793 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            types=17798 methods=134000 fields=93350 params=121578 literals=44470 typeRefs=47616 methodSpecs=206130 usages=92810 attributes=0 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x12A MethodInfo=0x58 MethodInfo.flags=0x4C Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x80
            """
        ),
        ["NSH_OS_Windows_20260731072817UTC"] = (
            "GameAssembly.dll",
            "types=21150 methods=191262 fields=160453 params=221674 literals=40372 typeRefs=60090 methodSpecs=182246 usages=148709 attributes=79763 Il2CppClass=0x338 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x126 MethodInfo=0x50 MethodInfo.flags=0x44 Il2CppCodeRegistration=0x78 Il2CppMetadataRegistration=0x80"
        ),
        ["TOT_CN_Android_6.1.0"] = (
            "libil2cpp.so",
            "types=29323 methods=227533 fields=228394 params=212861 literals=36670 typeRefs=219071 methodSpecs=155450 usages=169795 attributes=67986 Il2CppClass=0x328 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x11A MethodInfo=0x50 MethodInfo.flags=0x44 Il2CppCodeRegistration=0x80 Il2CppMetadataRegistration=0x80"
        ),
        ["TOT_OS_Android_5.8.1"] = (
            "libil2cpp.so",
            "types=29548 methods=228587 fields=228551 params=213683 literals=36922 typeRefs=219790 methodSpecs=156032 usages=170539 attributes=68312 Il2CppClass=0x328 Il2CppClass.static_fields=0xB8 Il2CppClass.vtable_count=0x11A MethodInfo=0x50 MethodInfo.flags=0x44 Il2CppCodeRegistration=0x80 Il2CppMetadataRegistration=0x80"
        ),
        ["ZZZ_CN_Windows_3.2.0"] = (
            "GameAssembly.dll",
            "types=95437 methods=829363 fields=485233 params=706463 literals=85294 typeRefs=939421 methodSpecs=864093 usages=529737 attributes=90441 Il2CppClass=0xD8 Il2CppClass.static_fields=0x20 Il2CppClass.vtable_count=0xC4 MethodInfo=0x40 MethodInfo.flags=0x2C Il2CppCodeRegistration=0x90 Il2CppMetadataRegistration=0x98"
        ),
        ["ZZZ_CN_Windows_3.3.0"] = (
            "GameAssembly.dll",
            "types=96786 methods=854677 fields=497653 params=727351 literals=87661 typeRefs=970056 methodSpecs=894410 usages=547655 attributes=93854 Il2CppClass=0xD8 Il2CppClass.static_fields=0x40 Il2CppClass.vtable_count=0xC6 MethodInfo=0x40 MethodInfo.flags=0x2E Il2CppCodeRegistration=0x88 Il2CppMetadataRegistration=0x98"
        ),
        // 0x1802A9110 decodes the tables; 0x1A1A73388 and 0x1802B91A0 establish the class/method layouts.
        // 0x1802D8900 identifies assembly tokens, making all 97479 custom-attribute entries reachable.
        ["ZZZ_CN_Windows_3.4.0"] = (
            "GameAssembly.dll",
            "types=100859 methods=889135 fields=519472 params=760228 literals=93976 typeRefs=1011968 methodSpecs=943329 usages=575770 attributes=97479 Il2CppClass=0xD8 Il2CppClass.static_fields=0x38 Il2CppClass.vtable_count=0xC4 MethodInfo=0x40 MethodInfo.flags=0x2C Il2CppCodeRegistration=0x98 Il2CppMetadataRegistration=0xA0"
        ),
    };

    private static readonly string[] LayoutMembers =
    [
        "Il2CppClass",
        "Il2CppClass.static_fields",
        "Il2CppClass.vtable_count",
        "MethodInfo",
        "MethodInfo.flags",
        "Il2CppCodeRegistration",
        "Il2CppMetadataRegistration",
    ];

    internal static void RunInstalled()
    {
        foreach (var plugin in GamePlugins.Installed)
            Check(Samples.ContainsKey(plugin.GameId), "Installed plugin has a sample entry: " + plugin.GameId);
    }

    internal static void Run(string gameId, string directory, string output)
    {
        var (binary, baseline) = Samples[gameId];
        var plugin = GamePlugins.Get(gameId);
        var metadataPath = Path.Combine(directory, "global-metadata.dat");
        bool requiresMetadata = plugin.RequiredInputs.HasFlag(GamePluginInputs.Metadata);
        byte[] metadata = requiresMetadata && File.Exists(metadataPath) ? File.ReadAllBytes(metadataPath) : [];
        using (var binaryStream = File.OpenRead(Path.Combine(directory, binary)))
        {
            Check(plugin.Matches(binaryStream, metadata), $"{gameId} matches its sample input");
        }
        var package = Inspector
            .LoadFromFile(Path.Combine(directory, binary), requiresMetadata ? metadataPath : null, new LoadOptions { Game = gameId })
            .Single();
        Check(
            package.Assemblies.All(static assembly =>
                (assembly.Token == 0 || assembly.Token >> 24 == 0x20)
                && assembly.ReferencedAssemblyCount >= 0
                && assembly.ReferencedAssemblyStart >= -1
                && (assembly.ReferencedAssemblyCount == 0 || assembly.ReferencedAssemblyStart >= 0)
            ),
            $"{gameId} assembly tokens and reference ranges retain their metadata roles"
        );
        var model = new TypeModel(package);
        var app = new AppModel(model, false).Build(plugin.DefaultUnityVersion);
        Common.Outputs.PythonScriptTests.Run(app);
        var objectHeaderSize = package.BinaryImage.Bits / 8 * 2;
        var invalidValueLayouts = model
            .TypesByDefinitionIndex.Where(t => t.IsValueType && !t.ContainsGenericParameters && t.Sizes.InstanceSize < objectHeaderSize)
            .Select(t => t.FullName)
            .ToArray();
        Check(
            invalidValueLayouts.Length == 0,
            $"{gameId} concrete value layouts include the object header {string.Join(", ", invalidValueLayouts.Take(10))}".TrimEnd()
        );
        var measured = string.Join(
            " ",
            new[]
            {
                $"types={package.TypeDefinitions.Length}",
                $"methods={package.Methods.Length}",
                $"fields={package.Fields.Length}",
                $"params={package.Params.Length}",
                $"literals={package.StringLiterals.Length}",
                $"typeRefs={package.TypeReferences.Length}",
                $"methodSpecs={package.MethodSpecs.Length}",
                $"usages={package.MetadataUsages.Count}",
                $"attributes={model.AttributesByIndices.Count}",
            }.Concat(LayoutMembers.Select(m => $"{m}={Layout(app.RuntimeCppTypes, m)}"))
        );
        if (baseline == null)
            throw new InvalidOperationException($"{gameId} has no baseline. Measured: {measured}");
        var measuredValues = measured.Split(' ').ToHashSet(StringComparer.Ordinal);
        var matches = baseline
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(expected => measuredValues.SetEquals(expected.Split(' ')));
        Check(matches, $"{gameId} decoded tables and runtime layouts match a recorded baseline: {measured}");
        var invalidFields = new List<string>();
        foreach (var type in app.DependencyOrderedCppTypes.OfType<CppComplexType>().Where(static t => t is not CppEnumType && t.Size > 0))
        {
            foreach (var field in type.Fields.Values.SelectMany(static fields => fields))
            {
                if (!IsCompleteValue(field.Type) || field.Offset < 0 || (long)field.Offset + field.Size > type.Size)
                    invalidFields.Add($"{type.Name}.{field.Name}");
            }
            type.ReleaseTransientFields();
        }
        Check(
            invalidFields.Count == 0,
            $"{gameId} C++ value fields have complete types and fit their recorded layouts {string.Join(", ", invalidFields.Take(10))}".TrimEnd()
        );

        if (output == null)
            return;
        var dlls = Path.Combine(output, "DummyDll");
        new AssemblyShims(model).Write(dlls);
        VerifyAssemblyReferences(dlls);
    }

    private static bool IsCompleteValue(CppType type) =>
        type switch
        {
            CppAlias alias => IsCompleteValue(alias.ElementType),
            CppConstType qualified => IsCompleteValue(qualified.ElementType),
            CppVolatileType qualified => IsCompleteValue(qualified.ElementType),
            CppArrayType array => IsCompleteValue(array.ElementType),
            CppComplexType complex => complex.Size > 0,
            _ => true,
        };

    // Games without a runtime header override keep the stock declarations, so a member may be absent.
    private static string Layout(CppTypeCollection headers, string member)
    {
        var parts = member.Split('.');
        var type = headers.GetComplexType(parts[0]);
        var value = parts.Length == 1 ? type?.SizeBytes : type?.Flattened[parts[1]]?.OffsetBytes;
        return value is { } v ? $"0x{v:X}" : "none";
    }

    // Load DummyDll with Mono.Cecil without search directories to verify standalone assembly resolution.
    private static void VerifyAssemblyReferences(string directory)
    {
        using var resolver = new RegisteredAssemblyResolver();
        var parameters = new Cecil.ReaderParameters { AssemblyResolver = resolver };
        // IL2CPP image names can omit the .dll suffix (for example, dynamically generated assemblies).
        var assemblies = Directory.GetFiles(directory).Select(f => Cecil.AssemblyDefinition.ReadAssembly(f, parameters)).ToList();
        foreach (var assembly in assemblies)
            resolver.Register(assembly);
        var unresolved = assemblies
            .SelectMany(a => a.MainModule.AssemblyReferences)
            .Where(r => !assemblies.Any(a => ReferenceEquals(resolver.Resolve(r), a) && a.Name.FullName == r.FullName))
            .Select(r => r.FullName)
            .Distinct()
            .ToArray();
        Check(unresolved.Length == 0, $"DummyDll references resolve to the written assemblies {string.Join(", ", unresolved)}".TrimEnd());
    }

    private sealed class RegisteredAssemblyResolver : Cecil.DefaultAssemblyResolver
    {
        internal void Register(Cecil.AssemblyDefinition assembly) => RegisterAssembly(assembly);
    }
}
