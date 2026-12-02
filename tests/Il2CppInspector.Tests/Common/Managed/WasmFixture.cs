namespace Il2CppInspector.Tests.Common.Managed;

internal sealed class WasmFixture
{
    internal List<(byte[] Parameters, byte[] Results)> Types { get; } = [];
    internal List<(uint Type, byte[] Code, byte[] Locals)> Functions { get; } = [];
    internal List<(byte Type, bool Mutable)> Globals { get; } = [];
    internal List<uint> Imports { get; } = [];
    internal List<(string Name, uint Index)> CustomExports { get; } = [];
    internal bool Memory { get; set; }
    internal List<(byte Type, uint Size)> Tables { get; } = [];
    internal uint[] Elements { get; set; } = [];
    internal bool DataSegment { get; set; }

    internal byte[] Build()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[] { 0, 0x61, 0x73, 0x6D, 1, 0, 0, 0 });
        Section(
            1,
            w =>
            {
                U(w, (uint)Types.Count);
                foreach (var (parameters, results) in Types)
                {
                    w.Write((byte)0x60);
                    U(w, (uint)parameters.Length);
                    w.Write(parameters);
                    U(w, (uint)results.Length);
                    w.Write(results);
                }
            }
        );
        if (Imports.Count != 0)
            Section(
                2,
                w =>
                {
                    U(w, (uint)Imports.Count);
                    foreach (var type in Imports)
                    {
                        Name(w, "env");
                        Name(w, "imported");
                        w.Write((byte)0);
                        U(w, type);
                    }
                }
            );
        Section(
            3,
            w =>
            {
                U(w, (uint)Functions.Count);
                foreach (var f in Functions)
                    U(w, f.Type);
            }
        );
        if (Tables.Count != 0)
            Section(
                4,
                w =>
                {
                    U(w, (uint)Tables.Count);
                    foreach (var (type, size) in Tables)
                    {
                        w.Write(type);
                        w.Write((byte)0);
                        U(w, size);
                    }
                }
            );
        if (Memory)
            Section(5, static w => w.Write(new byte[] { 1, 0, 1 }));
        if (Globals.Count != 0)
            Section(
                6,
                w =>
                {
                    U(w, (uint)Globals.Count);
                    foreach (var global in Globals)
                        w.Write(new byte[] { global.Type, (byte)(global.Mutable ? 1 : 0), 0x41, 0, 0x0B });
                }
            );
        Section(
            7,
            w =>
            {
                U(w, (uint)Functions.Count);
                for (var i = 0; i < Functions.Count; i++)
                {
                    var fnIdx = (uint)(Imports.Count + i);
                    var custom = CustomExports.FirstOrDefault(x => x.Index == fnIdx);
                    Name(w, custom.Name ?? "f" + i);
                    w.Write((byte)0);
                    U(w, fnIdx);
                }
            }
        );
        if (Elements.Length != 0)
            Section(
                9,
                w =>
                {
                    w.Write(new byte[] { 1, 0, 0x41, 0, 0x0B });
                    U(w, (uint)Elements.Length);
                    foreach (var index in Elements)
                        U(w, index);
                }
            );
        if (DataSegment)
            Section(12, static w => w.Write((byte)1));
        Section(
            10,
            w =>
            {
                U(w, (uint)Functions.Count);
                foreach (var (_, code, locals) in Functions)
                {
                    var declarations = locals ?? [0];
                    U(w, (uint)(code.Length + declarations.Length));
                    w.Write(declarations);
                    w.Write(code);
                }
            }
        );
        if (DataSegment)
            Section(11, static w => w.Write(new byte[] { 1, 0, 0x41, 0, 0x0B, 1, 0xAB }));
        return stream.ToArray();

        void Section(byte id, Action<BinaryWriter> write)
        {
            using var payload = new MemoryStream();
            using var sectionWriter = new BinaryWriter(payload);
            write(sectionWriter);
            writer.Write(id);
            U(writer, (uint)payload.Length);
            writer.Write(payload.ToArray());
        }
    }

    internal static byte[] Single(byte[] code, byte[] parameters = null, byte[] results = null, byte[] locals = null)
    {
        var module = new WasmFixture();
        module.Types.Add((parameters ?? [], results ?? []));
        module.Functions.Add((0, code, locals));
        return module.Build();
    }

    private static void Name(BinaryWriter writer, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        U(writer, (uint)bytes.Length);
        writer.Write(bytes);
    }

    private static void U(BinaryWriter writer, uint value)
    {
        do
        {
            var part = (byte)(value & 0x7F);
            value >>= 7;
            writer.Write((byte)(part | (value == 0 ? 0 : 0x80)));
        } while (value != 0);
    }
}
